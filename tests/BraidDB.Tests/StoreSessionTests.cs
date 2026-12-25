using BraidDB.Internal;
using BraidDB.Mapping;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class StoreSessionTests
{
    private static async Task<BraidDatabase> CreateDatabaseAsync(SchemaMode mode = SchemaMode.Open)
        => await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = Phase3TestModel.CreateModel(mode) });

    [Test]
    public async Task CrudRoundTripHandlesOwnWritesIsolationAndVersions()
    {
        await using var db = await CreateDatabaseAsync();
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice", 30, active: true, email: "alice@example.test");
        var company = new Company { Code = "acme", Name = "Acme", Size = 12 };
        var city = new City { Code = 42, Name = "Springfield" };
        NodeHandle aliceHandle;
        RelationshipHandle<WorksAt> worksHandle;

        await using (var tx = await db.BeginWriteAsync())
        {
            aliceHandle = await tx.AddAsync(alice, "VIP");
            await tx.AddAsync(company);
            await tx.AddAsync(city);
            worksHandle = await tx.RelateAsync(alice, company, new WorksAt { Role = "Engineer", Since = 2021 });

            Assert.That(aliceHandle.IsNone, Is.False);
            Assert.That(worksHandle.IsNone, Is.False);
            Assert.That((await tx.GetAsync<Person>(alice.Id))!.Name, Is.EqualTo("Alice"));
            Assert.That((await tx.From<Person>().ToListAsync()).Count, Is.EqualTo(1));
            Assert.That(await db.GetAsync<Person>(alice.Id), Is.Null);
            Assert.That(db.VisibleVersion, Is.EqualTo(0));

            await using var readBefore = await db.BeginReadAsync();
            Assert.That(await readBefore.GetAsync<Person>(alice.Id), Is.Null);
            await tx.CommitAsync();
            Assert.That(db.VisibleVersion, Is.EqualTo(1));
            Assert.That(await Assert.ThrowsAsync<InvalidOperationException>(async () => { await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Late")); }), Is.Not.Null);
            await using (await db.BeginReadAsync()) { }
            GC.KeepAlive(readBefore);
        }

        await using (var read = await db.BeginReadAsync())
        {
            var loaded = await read.GetAsync<Person>(alice.Id);
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded!.Name, Is.EqualTo("Alice"));
            Assert.That(loaded.Age, Is.EqualTo(30));
            Assert.That(loaded.Active, Is.True);
            Assert.That(loaded.Email, Is.EqualTo("alice@example.test"));
            Assert.That((await read.GetAsync<Company>("acme"))!.Size, Is.EqualTo(12));
            Assert.That((await read.GetAsync<City>(42))!.Name, Is.EqualTo("Springfield"));
            Assert.That(await read.GetAsync<Company>("missing"), Is.Null);
            Assert.That(read.VisibleVersion, Is.EqualTo(1));
        }

        await using (var tx = await db.BeginWriteAsync())
        {
            var updated = new Person { Id = alice.Id, Name = "Alice Updated", Age = null, Active = false, Email = null, Tags = ["x"], Joined = new DateOnly(2020, 1, 2), Status = PersonStatus.Active };
            await tx.UpdateAsync(aliceHandle, updated);
            var afterUpdate = await tx.GetAsync<Person>(alice.Id);
            Assert.That(afterUpdate!.Name, Is.EqualTo("Alice Updated"));
            Assert.That(afterUpdate.Age, Is.Null);
            Assert.That(afterUpdate.Email, Is.Null);
            Assert.That(afterUpdate.Tags, Is.EqualTo(new[] { "x" }));
            Assert.That(afterUpdate.Status, Is.EqualTo(PersonStatus.Active));
            await tx.UpdateAsync(worksHandle, new WorksAt { Role = "Lead", Since = 2024 });
            await tx.DeleteAsync(worksHandle);
            await tx.CommitAsync();
            Assert.That(db.VisibleVersion, Is.EqualTo(2));
        }

        await using (var tx = await db.BeginWriteAsync())
        {
            var people = await tx.From<Person>().ToListAsync();
            Assert.That(people, Has.Count.EqualTo(1));
            Assert.That(people[0].Name, Is.EqualTo("Alice Updated"));
            Assert.That(people[0].Joined, Is.EqualTo(new DateOnly(2020, 1, 2)));
            var roles = await tx.From<Person>().Out<WorksAt, Company>().ToListAsync();
            Assert.That(roles, Is.Empty);
            await tx.RollbackAsync();
            await tx.RollbackAsync();
        }
    }

    [Test]
    public async Task ReadSnapshotsAreIsolatedAndWritersAreSerialised()
    {
        await using var db = await CreateDatabaseAsync();
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice", 30);
        var bob = Phase3TestModel.P(Guid.NewGuid(), "Bob", 31);
        await using (var init = await db.BeginWriteAsync())
        {
            await init.AddAsync(alice);
            await init.CommitAsync();
        }

        await using var snapshot = await db.BeginReadAsync();
        Assert.That(snapshot.VisibleVersion, Is.EqualTo(1));
        var writer = await db.BeginWriteAsync();
        await writer.AddAsync(bob);

        Assert.That(await snapshot.GetAsync<Person>(bob.Id), Is.Null);
        Assert.That(await db.GetAsync<Person>(bob.Id), Is.Null);
        Assert.That(await writer.GetAsync<Person>(bob.Id), Is.Not.Null);
        Assert.That((await writer.From<Person>().ToListAsync()).Count, Is.EqualTo(2));

        var waiting = db.BeginWriteAsync().AsTask();
        Assert.That(waiting.IsCompleted, Is.False);
        await writer.CommitAsync();
        await using var secondWriter = await waiting;
        Assert.That(await snapshot.GetAsync<Person>(bob.Id), Is.Null);
        Assert.That(snapshot.VisibleVersion, Is.EqualTo(1));
        Assert.That(await secondWriter.GetAsync<Person>(bob.Id), Is.Not.Null);
        Assert.That(db.VisibleVersion, Is.EqualTo(2));
        await secondWriter.RollbackAsync();
    }

    [Test]
    public async Task CancellationRollsBackAndReleasesTheWriterTicket()
    {
        await using var db = await CreateDatabaseAsync();
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice");
        var tx = await db.BeginWriteAsync();
        await tx.AddAsync(alice);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => { await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Bob"), cts.Token); });
        await Assert.ThrowsAsync<InvalidOperationException>(async () => { await tx.GetAsync<Person>(alice.Id); });

        using var waitCts = new CancellationTokenSource();
        var next = await db.BeginWriteAsync();
        var blocked = db.BeginWriteAsync(waitCts.Token).AsTask();
        Assert.That(blocked.IsCompleted, Is.False);
        waitCts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await blocked);
        Assert.That(await next.GetAsync<Person>(alice.Id), Is.Null);
        await next.AddAsync(alice);
        await next.CommitAsync();
        Assert.That(await db.GetAsync<Person>(alice.Id), Is.Not.Null);
        Assert.That(db.VisibleVersion, Is.EqualTo(1));
    }

    [Test]
    public async Task CommitAndRollbackRejectSessionReuseAndDisposeRollsBack()
    {
        await using var db = await CreateDatabaseAsync();
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice");
        var tx = await db.BeginWriteAsync();
        await tx.AddAsync(alice);
        await tx.CommitAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => { await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Bob")); });
        await Assert.ThrowsAsync<InvalidOperationException>(async () => { await tx.CommitAsync(); });
        await tx.RollbackAsync();
        Assert.That(await db.GetAsync<Person>(alice.Id), Is.Not.Null);

        await using (var undone = await db.BeginWriteAsync())
        {
            await undone.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Ghost"));
        }

        Assert.That((await db.From<Person>().ToListAsync()).Count, Is.EqualTo(1));
        Assert.That(db.VisibleVersion, Is.EqualTo(1));

        await db.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await db.BeginReadAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await db.GetAsync<Person>(alice.Id));
    }

    [Test]
    public async Task UpdatePreservesDynamicLabelsAndRejectsKeyMutation()
    {
        Guid id = Guid.NewGuid();
        var opened = await Phase3TestModel.OpenForWriteAsync();
        await using var database = opened.Database;
        await using var session = opened.Session;
        var db = database;
        var alice = Phase3TestModel.P(id, "Alice", 30, email: "a@test");
        var handle = await session.AddAsync(alice);
        await session.AddLabelAsync<Person>(id, "VIP");
        await session.AddLabelAsync<Person>(id, "VIP");

        var updated = Phase3TestModel.P(id, "Alice 2", age: null, email: "a2@test");
        await session.UpdateAsync(handle, updated);
        Assert.That((await session.GetAsync<Person>(id))!.Email, Is.EqualTo("a2@test"));

        var mutated = new Person { Id = Guid.NewGuid(), Name = "Changed" };
        var keyMutation = await Assert.ThrowsAsync<KeyMutationException>(async () => { await session.UpdateAsync(handle, mutated); });
        Assert.That(keyMutation!.Message, Does.Contain("key"));
        var entityMutation = await Assert.ThrowsAsync<KeyMutationException>(async () => { await session.UpdateAsync(mutated); });
        Assert.That(entityMutation!.Message, Does.Contain("key"));

        await session.RemoveLabelAsync<Person>(id, "VIP");
        var primaryRemove = await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await session.RemoveLabelAsync<Person>(id, "Person"); });
        Assert.That(primaryRemove!.Code, Is.EqualTo("BRAID-CONSTRAINT-008"));
        await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await session.AddLabelAsync<Person>(Guid.NewGuid(), "VIP"); });

        await session.UpdateAsync(Phase3TestModel.P(id, "Alice 3", age: 33));
        await session.CommitAsync();
        Assert.That((await db.GetAsync<Person>(id))!.Name, Is.EqualTo("Alice 3"));
        Assert.That((await db.From<Person>().ToListAsync()).Single().Age, Is.EqualTo(33));
    }

    [Test]
    public async Task RelationshipsAllowParallelEdgesAndSelfLoopsAndRejectKeyMutation()
    {
        Guid aliceId = Guid.NewGuid();
        Guid bobId = Guid.NewGuid();
        Guid employmentId = Guid.NewGuid();
        await using var db = await CreateDatabaseAsync();
        await using var tx = await db.BeginWriteAsync();
        await tx.AddAsync(Phase3TestModel.P(aliceId, "Alice"));
        await tx.AddAsync(Phase3TestModel.P(bobId, "Bob"));
        var alice = Phase3TestModel.P(aliceId, "Alice");
        var bob = Phase3TestModel.P(bobId, "Bob");

        var first = await tx.RelateAsync(alice, bob, new Knows { Since = 2010, Note = "school" });
        var second = await tx.RelateAsync(alice, bob, new Knows { Since = 2015, Note = "work" });
        var self = await tx.RelateAsync(alice, alice, new Knows { Since = 2020, Note = "self" });
        Assert.That(first, Is.Not.EqualTo(second));
        Assert.That(self.IsNone, Is.False);

        await tx.UpdateAsync(first, new Knows { Since = 2011, Note = "best friends", Weight = 0.9 });
        var firstRows = await tx.From<Person>().Where(p => p.Id == aliceId).Out<Knows, Person>(k => k.Since == 2011).ToListAsync();
        Assert.That(firstRows.Single().Id, Is.EqualTo(bobId));
        var allHops = await tx.From<Person>().Where(p => p.Id == aliceId).Out<Knows, Person>().ToListAsync();
        Assert.That(allHops, Has.Count.EqualTo(3));

        await tx.DeleteAsync(second);
        Assert.That((await tx.From<Person>().Where(p => p.Id == aliceId).Out<Knows, Person>().ToListAsync()), Has.Count.EqualTo(2));
        await tx.DeleteAsync(second);
        await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await tx.DeleteAsync<Knows, int>(123); });

        var company = new Company { Code = "acme", Name = "Acme" };
        await tx.AddAsync(company);
        var employment = await tx.RelateAsync(alice, company, new Employment { Id = employmentId, Role = "Dev" });
        await Assert.ThrowsAsync<KeyMutationException>(async () => { await tx.UpdateAsync(employment, new Employment { Id = Guid.NewGuid(), Role = "Boss" }); });
        await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () => { await tx.RelateAsync(alice, company, new Employment { Id = employmentId, Role = "Dup" }); });
        await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await tx.RelateAsync(new Person { Id = Guid.NewGuid(), Name = "Ghost" }, bob, new Knows()); });
        await tx.DeleteAsync<Employment, Guid>(employmentId);
        await tx.CommitAsync();
    }

    [Test]
    public async Task RestrictAndDetachDeleteSemanticsAndMissingKeyIdempotency()
    {
        Guid aliceId = Guid.NewGuid();
        Guid bobId = Guid.NewGuid();
        await using var db = await CreateDatabaseAsync();
        await using var tx = await db.BeginWriteAsync();
        await tx.AddAsync(Phase3TestModel.P(aliceId, "Alice"));
        await tx.AddAsync(Phase3TestModel.P(bobId, "Bob"));
        var alice = Phase3TestModel.P(aliceId, "Alice");
        var bob = Phase3TestModel.P(bobId, "Bob");
        await tx.RelateAsync(alice, bob, new Knows());

        var restricted = await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await tx.DeleteAsync<Person>(aliceId); });
        Assert.That(restricted!.Code, Is.EqualTo("BRAID-CONSTRAINT-005"));
        Assert.That(await tx.GetAsync<Person>(aliceId), Is.Not.Null);

        await tx.DeleteAsync<Person>(aliceId, DeleteMode.Detach);
        Assert.That(await tx.GetAsync<Person>(aliceId), Is.Null);
        Assert.That(await tx.GetAsync<Person>(bobId), Is.Not.Null);
        await tx.DeleteAsync<Person>(aliceId);
        await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await tx.DeleteAsync<Person>(aliceId, DeleteMode.Restrict, throwIfMissing: true); });
        await tx.CommitAsync();

        await using var read = await db.BeginReadAsync();
        Assert.That((await read.From<Person>().ToListAsync()).Select(p => p.Name), Is.EqualTo(new[] { "Bob" }));
        Assert.That(await read.From<Person>().Where(p => p.Id == bobId).Out<Knows, Person>().CountAsync(), Is.EqualTo(0));
    }

    [Test]
    public async Task AddRangeIsAtomicAndBatchesRollBackCleanly()
    {
        await using var db = await CreateDatabaseAsync();
        var duplicateId = Guid.NewGuid();
        await using (var tx = await db.BeginWriteAsync())
        {
            var duplicate = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
            {
                await tx.AddRangeAsync([Phase3TestModel.P(duplicateId, "One"), Phase3TestModel.P(duplicateId, "Two")]);
            });
            Assert.That(duplicate!.Message, Does.Not.Contain("Two"));
            Assert.That(await tx.From<Person>().CountAsync(), Is.EqualTo(0));

            var missingRequired = await Assert.ThrowsAsync<ConstraintViolationException>(async () =>
            {
                await tx.AddRangeAsync([Phase3TestModel.P(Guid.NewGuid(), "Valid"), new Person { Id = Guid.NewGuid(), Name = null! }]);
            });
            Assert.That(missingRequired!.Code, Is.EqualTo("BRAID-CONSTRAINT-003"));
            Assert.That(await tx.GetAsync<Person>(duplicateId), Is.Null);
            Assert.That(await tx.From<Person>().CountAsync(), Is.EqualTo(0));

            var handles = await tx.AddRangeAsync([Phase3TestModel.P(Guid.NewGuid(), "A"), Phase3TestModel.P(Guid.NewGuid(), "B")], "Batch");
            Assert.That(handles, Has.Count.EqualTo(2));
            Assert.That(await tx.From<Person>().CountAsync(), Is.EqualTo(2));
            await tx.CommitAsync();
        }

        await using (var tx = await db.BeginWriteAsync())
        {
            var email = "dup@test";
            await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "E1", email: email));
            var unique = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () => { await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "E2", email: email)); });
            Assert.That(unique!.Code, Is.EqualTo("BRAID-CONSTRAINT-012"));
            await tx.CommitAsync();
        }

        Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(3));
    }

    [Test]
    public async Task RequiredUniqueAndClosedSchemaConstraintsAreEnforced()
    {
        await using var db = await CreateDatabaseAsync(SchemaMode.Closed);
        await using (var tx = await db.BeginWriteAsync())
        {
            var undeclared = await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "A"), "Unknown"); });
            Assert.That(undeclared!.Code, Is.EqualTo("BRAID-CONSTRAINT-004"));
            var missingName = await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await tx.AddAsync(new Person { Id = Guid.NewGuid(), Name = null! }); });
            Assert.That(missingName!.Code, Is.EqualTo("BRAID-CONSTRAINT-003"));
            var handle = await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Declared"), "Entity");
            Assert.That(handle.IsNone, Is.False);
            await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await tx.AddLabelAsync<Person>(Guid.NewGuid(), "Other"); });
            var key = (await tx.From<Person>().FirstOrDefaultAsync())!.Id;
            await Assert.ThrowsAsync<ConstraintViolationException>(async () => { await tx.AddLabelAsync<Person>(key, "Other"); });
            await tx.CommitAsync();
        }

        await using (var tx = await db.BeginWriteAsync())
        {
            await Assert.ThrowsAsync<GraphMappingException>(async () => { await tx.AddAsync(new Person { Id = Guid.Empty, Name = "Bad" }); });
            await Assert.ThrowsAsync<GraphMappingException>(async () => { await tx.AddAsync(new Company { Code = "", Name = "Bad" }); });
            await Assert.ThrowsAsync<GraphMappingException>(async () => { await tx.AddAsync(new City { Code = 0, Name = "Bad" }); });
            await Assert.ThrowsAsync<GraphMappingException>(async () => { await tx.GetAsync<Company>(Guid.NewGuid()); });
        }
    }

}
