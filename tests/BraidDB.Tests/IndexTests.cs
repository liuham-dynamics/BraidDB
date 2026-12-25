using BraidDB.Internal;
using BraidDB.Internal.Storage;
using BraidDB.Mapping;
using BraidDB.Model;
using BraidDB.Tests.Infrastructure;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class IndexTests
{
    private sealed record Fixture(
        BraidDatabase Database,
        Guid AliceId,
        Guid BobId,
        Guid CarolId,
        Guid DaveId,
        Guid EveId,
        Guid GinaId,
        IReadOnlyList<RelationshipHandle<IndexedLink>> Links);

    [Test]
    public async Task LabelTypeAndAdjacencyIndexesStayConsistentAcrossWritesRollbackAndLabels()
    {
        await using var db = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = CreateModel() });
        var fixture = await PopulateAsync(db);
        var snapshot = db.CurrentSnapshot;
        var personType = db.Runtime.GetNodeType(typeof(IndexedPerson));
        var linkType = db.Runtime.GetRelationshipType(typeof(IndexedLink));

        Assert.That(snapshot.CountNodesWithLabel(personType.PrimaryLabelId), Is.EqualTo(6));
        Assert.That(snapshot.CountRelationshipsOfType(linkType.TypeId), Is.EqualTo(4));
        Assert.That(snapshot.GetNodesWithLabel(personType.PrimaryLabelId).Select(node => node.Id.Value), Is.EqualTo(new ulong[] { 1, 2, 3, 4, 5, 6 }));
        Assert.That(snapshot.GetRelationshipsOfType(linkType.TypeId).Select(rel => rel.Id.Value), Is.EqualTo(new ulong[] { 1, 2, 3, 4 }));
        var aliceNode = NodeIdOf(db, fixture.AliceId);
        var bobNode = NodeIdOf(db, fixture.BobId);
        Assert.That(snapshot.GetOutgoing(aliceNode, linkType.TypeId), Has.Length.EqualTo(3));
        Assert.That(snapshot.GetIncoming(bobNode, linkType.TypeId), Has.Length.EqualTo(2));
        Assert.That(snapshot.GetIncident(bobNode, linkType.TypeId), Has.Length.EqualTo(3));

        await using (var tx = await db.BeginWriteAsync())
        {
            await tx.AddLabelAsync<IndexedPerson>(fixture.AliceId, "Special");
            await tx.CommitAsync();
        }

        var specialLabel = LabelId(db, "Special");
        Assert.That(db.CurrentSnapshot.CountNodesWithLabel(specialLabel), Is.EqualTo(1));
        Assert.That(db.CurrentSnapshot.GetNodesWithLabel(specialLabel).Single().Id, Is.EqualTo(aliceNode));

        await using (var tx = await db.BeginWriteAsync())
        {
            await tx.RemoveLabelAsync<IndexedPerson>(fixture.AliceId, "Special");
            await tx.DeleteAsync(fixture.Links[3]);
            await tx.DeleteAsync<IndexedPerson>(fixture.DaveId);
            await tx.CommitAsync();
        }

        Assert.That(db.CurrentSnapshot.CountNodesWithLabel(specialLabel), Is.EqualTo(0));
        Assert.That(db.CurrentSnapshot.CountNodesWithLabel(personType.PrimaryLabelId), Is.EqualTo(5));
        Assert.That(db.CurrentSnapshot.CountRelationshipsOfType(linkType.TypeId), Is.EqualTo(3));
        Assert.That(db.CurrentSnapshot.GetOutgoing(aliceNode, linkType.TypeId), Has.Length.EqualTo(2));

        var beforeRollback = db.CurrentSnapshot.Clone();
        await using (var tx = await db.BeginWriteAsync())
        {
            await tx.DeleteAsync<IndexedPerson>(fixture.EveId);
            await tx.RollbackAsync();
        }

        Assert.That(db.CurrentSnapshot.CountNodesWithLabel(personType.PrimaryLabelId), Is.EqualTo(5));
        Assert.That(db.CurrentSnapshot.ValidateIndexes(), Is.Empty);
        Assert.That(beforeRollback.ValidateIndexes(), Is.Empty);
        Assert.That((await db.CheckAsync()).IsHealthy, Is.True);
    }

    [Test]
    public async Task PropertyRangePrefixCompositeAndRelationshipIndexesSupportTypedOrderingAndRollback()
    {
        await using var db = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = CreateModel() });
        var fixture = await PopulateAsync(db);
        var snapshot = db.CurrentSnapshot;
        var personType = db.Runtime.GetNodeType(typeof(IndexedPerson));
        var linkType = db.Runtime.GetRelationshipType(typeof(IndexedLink));
        var age = personType.Properties.ByName["age"];
        var name = personType.Properties.ByName["name"];
        var score = personType.Properties.ByName["score"];
        var joined = personType.Properties.ByName["joined"];
        var since = linkType.Properties.ByName["since"];
        var personCompositeOrdinal = IndexOrdinal(personType.Definition.Indexes, "ix_IndexedPerson_category_rank");
        var linkCompositeOrdinal = IndexOrdinal(linkType.Definition.Indexes, "ix_INDEXED_LINK_since_weight");

        var aliceNode = NodeIdOf(db, fixture.AliceId);
        var bobNode = NodeIdOf(db, fixture.BobId);
        var carolNode = NodeIdOf(db, fixture.CarolId);
        var daveNode = NodeIdOf(db, fixture.DaveId);
        var eveNode = NodeIdOf(db, fixture.EveId);
        var ginaNode = NodeIdOf(db, fixture.GinaId);

        Assert.That(
            snapshot.GetNodeIdsByIndex(personType.PrimaryLabelId, age, true, new IndexTuple(GraphValue.From(28L)), true, true, new IndexTuple(GraphValue.From(35L)), true),
            Is.EqualTo(new[] { aliceNode, carolNode, eveNode }.OrderBy(id => id.Value)));
        Assert.That(snapshot.CountNodeIndexEntries(personType.PrimaryLabelId, age), Is.EqualTo(4));
        Assert.That(
            snapshot.GetNodeIdsByIndex(personType.PrimaryLabelId, name, true, new IndexTuple(GraphValue.From("Al")), true, true, new IndexTuple(GraphValue.From("Am")), false),
            Is.EqualTo(new[] { aliceNode, ginaNode }.OrderBy(id => id.Value)));
        Assert.That(
            snapshot.GetNodeIdsByIndex(personType.PrimaryLabelId, joined, true, new IndexTuple(GraphValue.From(new DateOnly(2020, 1, 1))), true, false, default, false),
            Is.EqualTo(new[] { aliceNode, bobNode, eveNode, ginaNode }.OrderBy(id => id.Value)));

        // Shared GraphValue ordering places NaN below every finite number; range index and filter agree.
        Assert.That(
            snapshot.GetNodeIdsByIndex(personType.PrimaryLabelId, score, false, default, false, true, new IndexTuple(GraphValue.From(7.0)), false),
            Is.EqualTo(new[] { carolNode, daveNode }.OrderBy(id => id.Value)));
        Assert.That(
            snapshot.GetNodeIdsByIndex(personType.PrimaryLabelId, score, false, default, false, true, new IndexTuple(GraphValue.From(double.PositiveInfinity)), true),
            Is.EqualTo(new[] { aliceNode, bobNode, carolNode, daveNode, eveNode, ginaNode }.OrderBy(id => id.Value)));

        // Composite leftmost prefix includes rows whose trailing indexed property is absent (Gina has no Age).
        var categoryPrefix = snapshot.GetNodeIdsByIndex(
            personType.PrimaryLabelId,
            -(personCompositeOrdinal + 1),
            true,
            new IndexTuple(GraphValue.From("A"), default),
            true,
            true,
            new IndexTuple(GraphValue.From("A"), GraphValue.IndexMaximumSentinel),
            true);
        Assert.That(categoryPrefix, Is.EqualTo(new[] { aliceNode, bobNode, eveNode }.OrderBy(id => id.Value)));
        Assert.That(
            snapshot.GetNodeIdsByIndex(
                personType.PrimaryLabelId,
                -(personCompositeOrdinal + 1),
                true,
                new IndexTuple(GraphValue.From("A"), GraphValue.From(2L)),
                true,
                true,
                new IndexTuple(GraphValue.From("A"), GraphValue.From(2L)),
                true),
            Is.EqualTo(new[] { bobNode, eveNode }.OrderBy(id => id.Value)));
        Assert.That(
            snapshot.GetNodeIdsByIndex(
                personType.PrimaryLabelId,
                -(personCompositeOrdinal + 1),
                true,
                new IndexTuple(GraphValue.From("A"), GraphValue.From(2L)),
                true,
                true,
                new IndexTuple(GraphValue.From("A"), GraphValue.From(2L)),
                true),
            Does.Not.Contain(ginaNode));

        var link1 = fixture.Links[0].Id;
        var link2 = fixture.Links[1].Id;
        var link3 = fixture.Links[2].Id;
        var link4 = fixture.Links[3].Id;
        Assert.That(
            snapshot.GetRelationshipIdsByIndex(linkType.TypeId, since, true, new IndexTuple(GraphValue.From(2010L)), true, true, new IndexTuple(GraphValue.From(2012L)), true),
            Is.EqualTo(new[] { link1, link3, link4 }.OrderBy(id => id.Value)));
        Assert.That(
            snapshot.GetRelationshipIdsByIndex(
                linkType.TypeId,
                -(linkCompositeOrdinal + 1),
                true,
                new IndexTuple(GraphValue.From(2012L), default),
                true,
                true,
                new IndexTuple(GraphValue.From(2012L), GraphValue.IndexMaximumSentinel),
                true),
            Is.EqualTo(new[] { link3 }));

        // Rollback removes draft index entries; commit moves them transactionally.
        await using (var tx = await db.BeginWriteAsync())
        {
            await tx.UpdateAsync(new IndexedPerson { Id = fixture.AliceId, Name = "Alice", Age = 40, Score = 9.5, Joined = new DateOnly(2020, 1, 1) });
            Assert.That(
                await tx.From<IndexedPerson>().Where(person => person.Age == 40).CountAsync(),
                Is.EqualTo(1));
            await tx.RollbackAsync();
        }

        Assert.That(await db.From<IndexedPerson>().Where(person => person.Age == 40).CountAsync(), Is.EqualTo(0));
        Assert.That(await db.From<IndexedPerson>().Where(person => person.Age == 30).CountAsync(), Is.EqualTo(1));
        Assert.That(db.CurrentSnapshot.ValidateIndexes(), Is.Empty);

        await using (var tx = await db.BeginWriteAsync())
        {
            await tx.UpdateAsync(new IndexedPerson { Id = fixture.AliceId, Name = "Alice", Age = 40, Score = 9.5, Joined = new DateOnly(2020, 1, 1) });
            await tx.CommitAsync();
        }

        Assert.That(await db.From<IndexedPerson>().Where(person => person.Age == 40).Select(person => person.Id).ToListAsync(), Is.EqualTo(new[] { fixture.AliceId }));
        Assert.That(await db.From<IndexedPerson>().Where(person => person.Age == 30).CountAsync(), Is.EqualTo(0));
        Assert.That(
            db.CurrentSnapshot.GetNodeIdsByIndex(personType.PrimaryLabelId, age, true, new IndexTuple(GraphValue.From(30L)), true, true, new IndexTuple(GraphValue.From(30L)), true),
            Is.Empty);
        Assert.That(db.CurrentSnapshot.ValidateIndexes(), Is.Empty);
        Assert.That((await db.CheckAsync()).IsHealthy, Is.True);
        Assert.That(link2, Is.Not.EqualTo(link1));
    }

    [Test]
    public async Task PlannerUsesKeyPropertyRangePrefixCompositeAndAdjacencyIndexes()
    {
        await using var db = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = CreateModel() });
        var fixture = await PopulateAsync(db);

        var nameQuery = db.From<IndexedPerson>().Where(person => person.Name == "Alice");
        var namePlan = await nameQuery.ExplainAsync();
        Assert.That(namePlan.Root.Kind, Is.EqualTo("NodeIndexSeek"));
        Assert.That(namePlan.Root.IndexName, Is.EqualTo("ix_IndexedPerson_name"));
        Assert.That(namePlan.Root.EstimatedRows, Is.EqualTo(2));
        Assert.That(namePlan.Text, Does.Not.Contain("NodeLabelScan"));
        Assert.That((await nameQuery.ToListAsync()).Select(person => person.Id), Is.EqualTo(new[] { fixture.AliceId, fixture.GinaId }));

        var rangeQuery = db.From<IndexedPerson>().Where(person => person.Age >= 28 && person.Age <= 35);
        var rangePlan = await rangeQuery.ExplainAsync();
        Assert.That(rangePlan.Root.Kind, Is.EqualTo("Filter"));
        Assert.That(rangePlan.Root.Children.Single().Kind, Is.EqualTo("NodeIndexSeek"));
        Assert.That(rangePlan.Root.Children.Single().IndexName, Is.EqualTo("ix_IndexedPerson_age"));
        Assert.That(rangePlan.Text, Does.Not.Contain("NodeLabelScan"));
        Assert.That((await rangeQuery.Select(person => person.Name).ToListAsync()), Is.EqualTo(new[] { "Alice", "Carol", "Eve" }));

        var prefixQuery = db.From<IndexedPerson>().Where(person => person.Name.StartsWith("Al"));
        var prefixPlan = await prefixQuery.ExplainAsync();
        Assert.That(prefixPlan.Root.Kind, Is.EqualTo("NodeIndexSeek"));
        Assert.That(prefixPlan.Root.IndexName, Is.EqualTo("ix_IndexedPerson_name"));
        Assert.That(prefixPlan.Text, Does.Contain("prefix"));
        Assert.That((await prefixQuery.Select(person => person.Name).ToListAsync()), Is.EqualTo(new[] { "Alice", "Alice" }));

        var scoreQuery = db.From<IndexedPerson>().Where(person => person.Score < 7.0);
        var scorePlan = await scoreQuery.ExplainAsync();
        Assert.That(scorePlan.Root.Kind, Is.EqualTo("NodeIndexSeek"));
        Assert.That(scorePlan.Root.IndexName, Is.EqualTo("ix_IndexedPerson_score"));
        Assert.That((await scoreQuery.Select(person => person.Name).ToListAsync()), Is.EqualTo(new[] { "Carol", "Dave" }));

        var compositeQuery = db.From<IndexedPerson>().Where(person => person.Category == "A" && person.Rank == 2);
        var compositePlan = await compositeQuery.ExplainAsync();
        Assert.That(compositePlan.Root.Kind, Is.EqualTo("Filter"));
        Assert.That(compositePlan.Root.Children.Single().Kind, Is.EqualTo("NodeIndexSeek"));
        Assert.That(compositePlan.Root.Children.Single().IndexName, Is.EqualTo("ix_IndexedPerson_category_rank"));
        Assert.That(compositePlan.Text, Does.Contain("leftmost-prefix"));
        Assert.That(compositePlan.Text, Does.Not.Contain("NodeLabelScan"));
        Assert.That((await compositeQuery.Select(person => person.Name).ToListAsync()), Is.EqualTo(new[] { "Bob", "Eve" }));

        var compositePrefixQuery = db.From<IndexedPerson>().Where(person => person.Category == "A");
        var compositePrefixPlan = await compositePrefixQuery.ExplainAsync();
        Assert.That(compositePrefixPlan.Root.Children.Single().Kind, Is.EqualTo("NodeIndexSeek"));
        Assert.That(compositePrefixPlan.Root.Children.Single().IndexName, Is.EqualTo("ix_IndexedPerson_category_rank"));
        Assert.That((await compositePrefixQuery.Select(person => person.Name).ToListAsync()), Is.EqualTo(new[] { "Alice", "Bob", "Eve" }));

        var compositeRangeQuery = db.From<IndexedPerson>().Where(person => person.Category == "A" && person.Rank >= 2);
        var compositeRangePlan = await compositeRangeQuery.ExplainAsync();
        Assert.That(compositeRangePlan.Text, Does.Not.Contain("NodeLabelScan"));
        Assert.That(compositeRangePlan.Root.Children.Single().IndexName, Is.EqualTo("ix_IndexedPerson_category_rank"));
        Assert.That((await compositeRangeQuery.Select(person => person.Name).ToListAsync()), Is.EqualTo(new[] { "Bob", "Eve" }));

        var nullAgeQuery = db.From<IndexedPerson>().Where(person => person.Age == null);
        var nullAgePlan = await nullAgeQuery.ExplainAsync();
        Assert.That(nullAgePlan.Root.Kind, Is.EqualTo("Filter"));
        Assert.That(nullAgePlan.Root.Children.Single().Kind, Is.EqualTo("NodeLabelScan"));
        Assert.That((await nullAgeQuery.Select(person => person.Name).ToListAsync()), Is.EqualTo(new[] { "Dave", "Alice" }));

        var nonIndexedQuery = db.From<IndexedPerson>().Where(person => person.Nickname == "none");
        var nonIndexedPlan = await nonIndexedQuery.ExplainAsync();
        Assert.That(nonIndexedPlan.Root.Kind, Is.EqualTo("Filter"));
        Assert.That(nonIndexedPlan.Root.Children.Single().Kind, Is.EqualTo("NodeLabelScan"));
        Assert.That(nonIndexedPlan.Root.Children.Single().IndexName, Is.EqualTo("label:IndexedPerson"));

        var keyQuery = db.From<IndexedPerson>().Where(person => person.Id == fixture.AliceId);
        var keyPlan = await keyQuery.ExplainAsync();
        Assert.That(keyPlan.Root.Kind, Is.EqualTo("NodeByKey"));
        Assert.That(keyPlan.Root.IndexName, Is.EqualTo("key:IndexedPerson:id"));

        var adjacencyQuery = db.From<IndexedPerson>().Where(person => person.Id == fixture.AliceId).Out<IndexedLink, IndexedPerson>();
        var adjacencyPlan = await adjacencyQuery.ExplainAsync();
        Assert.That(adjacencyPlan.Root.Kind, Is.EqualTo("Expand"));
        Assert.That(adjacencyPlan.Root.IndexName, Is.EqualTo("adjacency:Out:INDEXED_LINK"));
        Assert.That(adjacencyPlan.Root.Children.Single().Kind, Is.EqualTo("NodeByKey"));
        Assert.That((await adjacencyQuery.ToListAsync()).Select(person => person.Id), Is.EqualTo(new[] { fixture.BobId, fixture.BobId, fixture.EveId }));
        Assert.That((await db.CheckAsync()).IsHealthy, Is.True);
    }

    [Test]
    public async Task ConstraintMatrixCoversRequiredUniqueCompositeAbsentVsEmptyParallelEdgesAndClosedMode()
    {
        await using var db = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = CreateModel() });
        var firstId = Guid.NewGuid();
        var duplicateId = Guid.NewGuid();
        await using (var tx = await db.BeginWriteAsync())
        {
            await tx.AddAsync(new IndexedPerson { Id = firstId, Name = "One", Email = "same@test", Category = "A", Code = "x", Nickname = "N" });
            await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "EmptyEmailAllowedOnce", Email = string.Empty });
            await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "AbsentEmail1" });
            await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "AbsentEmail2" });
            await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "NullCode1", Category = "A" });
            await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "NullCode2", Category = "A" });
            await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "ParallelHost" });
            await tx.CommitAsync();
        }

        await using (var tx = await db.BeginWriteAsync())
        {
            var missingRequired = await Assert.ThrowsAsync<ConstraintViolationException>(async () =>
                await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = null! }));
            Assert.That(missingRequired!.Code, Is.EqualTo("BRAID-CONSTRAINT-003"));
            Assert.That(missingRequired.Message, Does.Contain("name"));
            Assert.That(missingRequired.Message, Does.Not.Contain("IndexedPerson:"));

            var duplicateEmail = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                await tx.AddAsync(new IndexedPerson { Id = duplicateId, Name = "DupEmail", Email = "same@test" }));
            Assert.That(duplicateEmail!.Code, Is.EqualTo("BRAID-CONSTRAINT-012"));
            Assert.That(duplicateEmail.Message, Does.Contain("email"));
            Assert.That(duplicateEmail.Message, Does.Not.Contain("same@test"));

            var duplicateEmptyEmail = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "EmptyDup", Email = string.Empty }));
            Assert.That(duplicateEmptyEmail!.Code, Is.EqualTo("BRAID-CONSTRAINT-012"));

            var duplicateComposite = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "DupComposite", Category = "A", Code = "x" }));
            Assert.That(duplicateComposite!.Code, Is.EqualTo("BRAID-CONSTRAINT-013"));
            Assert.That(duplicateComposite.Message, Does.Contain("ux_IndexedPerson_category_code"));

            var partialComposite = await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "PartialAllowed", Category = "A", Code = null });
            Assert.That(partialComposite.IsNone, Is.False);

            // Parallel relationships are distinct entities; absent unique tags are allowed but duplicate tags violate.
            var host = new IndexedPerson { Id = Guid.NewGuid(), Name = "Host" };
            await tx.AddAsync(host);
            var peer = new IndexedPerson { Id = Guid.NewGuid(), Name = "Peer" };
            await tx.AddAsync(peer);
            await tx.RelateAsync(host, peer, new IndexedLink { Since = 1, Tag = null });
            await tx.RelateAsync(host, peer, new IndexedLink { Since = 2, Tag = null });
            await tx.RelateAsync(host, peer, new IndexedLink { Since = 3, Tag = "tag-1" });
            var duplicateTag = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                await tx.RelateAsync(host, peer, new IndexedLink { Since = 4, Tag = "tag-1" }));
            Assert.That(duplicateTag!.Code, Is.EqualTo("BRAID-CONSTRAINT-012"));
            Assert.That(duplicateTag.Message, Does.Contain("tag"));
            await tx.CommitAsync();
        }

        // Atomic AddRange rollback: no node, label/unique/property index entry survives a duplicate failure.
        var rangeCountBefore = await db.From<IndexedPerson>().CountAsync();
        await using (var tx = await db.BeginWriteAsync())
        {
            var failure = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
            {
                await tx.AddRangeAsync(
                [
                    new IndexedPerson { Id = Guid.NewGuid(), Name = "RangeValid", Category = "R", Code = "one", Email = "range@test" },
                    new IndexedPerson { Id = Guid.NewGuid(), Name = "RangeValid2", Category = "R", Code = "one", Email = "range2@test" }
                ]);
            });
            Assert.That(failure!.Code, Is.EqualTo("BRAID-CONSTRAINT-013"));
            Assert.That(await tx.From<IndexedPerson>().CountAsync(), Is.EqualTo(rangeCountBefore));
            await tx.CommitAsync();
        }

        Assert.That(await db.From<IndexedPerson>().CountAsync(), Is.EqualTo(rangeCountBefore));
        Assert.That(db.CurrentSnapshot.ValidateIndexes(), Is.Empty);
        Assert.That((await db.CheckAsync()).IsHealthy, Is.True);

        // Closed schema rejects undeclared labels/relabel operations; declared additional labels stay allowed.
        await using var closedDb = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = CreateModel(schemaMode: SchemaMode.Closed) });
        await using (var tx = await closedDb.BeginWriteAsync())
        {
            var undeclared = await Assert.ThrowsAsync<ConstraintViolationException>(async () =>
                await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "Closed", Category = "A", Code = "c" }, "Unknown"));
            Assert.That(undeclared!.Code, Is.EqualTo("BRAID-CONSTRAINT-004"));
        }

        Assert.That(closedDb.CurrentSnapshot.ValidateIndexes(), Is.Empty);

        // Declared graph type validation rejects wrong GraphValue kinds atomically without index drift.
        var runtime = new ModelRuntime(CreateModel());
        var snapshot = GraphSnapshot.Empty(runtime);
        var personType = runtime.GetNodeType(typeof(IndexedPerson));
        var wrongType = new NodeRecord(new NodeId(1), 1, personType.StaticLabelIds, new Dictionary<int, GraphValue>
        {
            [personType.KeyProperty.Id] = GraphValue.From(Guid.NewGuid()),
            [personType.Properties.ByName["name"]] = GraphValue.From("WrongType"),
            [personType.Properties.ByName["age"]] = GraphValue.From("not-an-integer")
        }, personType.PrimaryLabelId);
        var typeFailure = Assert.Throws<GraphMappingException>(() => snapshot.AddNode(wrongType));
        Assert.That(typeFailure!.Code, Is.EqualTo("BRAID-MAP-051"));
        Assert.That(snapshot.NodeCount, Is.EqualTo(0));
        Assert.That(snapshot.ValidateIndexes(), Is.Empty);
        await Task.CompletedTask;
    }

    [Test]
    public async Task ModelAndIndexLifecycleBuildsAdditiveIndexesAndRejectsIncompatibleModelWithoutFileChanges()
    {
        using var directory = new TempDirectory("index-lifecycle");
        var path = directory.Combine("lifecycle.braid");
        var baseModel = CreateModel(includeCompositeIndexes: false, includeCompositeUnique: false, categoryIndexed: false);
        var candidateModel = CreateModel(includeCompositeIndexes: true, includeCompositeUnique: false, categoryIndexed: true);
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        await using (var db = await BraidDatabase.OpenAsync(path, new BraidOptions { Model = baseModel }))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(new IndexedPerson { Id = p1, Name = "Life1", Category = "A", Rank = 1 });
            await tx.AddAsync(new IndexedPerson { Id = p2, Name = "Life2", Category = "B", Rank = 2 });
            await tx.CommitAsync();
        }

        await using (var db = await BraidDatabase.OpenAsync(path, new BraidOptions { Model = candidateModel }))
        {
            var personType = db.Runtime.GetNodeType(typeof(IndexedPerson));
            var category = personType.Properties.ByName["category"];
            var compositeOrdinal = IndexOrdinal(personType.Definition.Indexes, "ix_IndexedPerson_category_rank");
            Assert.That(db.CurrentSnapshot.CountNodeIndexEntries(personType.PrimaryLabelId, category), Is.EqualTo(2));
            Assert.That(db.CurrentSnapshot.CountNodeIndexEntries(personType.PrimaryLabelId, -(compositeOrdinal + 1)), Is.EqualTo(2));
            Assert.That(db.CurrentSnapshot.ValidateIndexes(), Is.Empty);

            var query = db.From<IndexedPerson>().Where(person => person.Category == "A" && person.Rank == 1);
            var plan = await query.ExplainAsync();
            Assert.That(plan.Root.Children.Single().IndexName, Is.EqualTo("ix_IndexedPerson_category"));
            Assert.That(await query.Select(person => person.Id).ToListAsync(), Is.EqualTo(new[] { p1 }));
            Assert.That((await db.CheckAsync()).IsHealthy, Is.True);
        }

        var mainBefore = File.ReadAllBytes(path);
        var walBefore = File.ReadAllBytes(path + "-wal");
        var incompatibles = new[]
        {
            CreateModel(includeCompositeIndexes: true, includeCompositeUnique: false, categoryIndexed: true, nicknameUnique: true),
            CreateModel(includeCompositeIndexes: true, includeCompositeUnique: false, categoryIndexed: true, nicknameRequired: true),
            CreateModel(includeCompositeIndexes: true, includeCompositeUnique: false, categoryIndexed: true, includeNickname: false)
        };
        foreach (var incompatible in incompatibles)
        {
            var failure = await Assert.ThrowsAsync<ModelMismatchException>(async () =>
                await BraidDatabase.OpenAsync(path, new BraidOptions { Model = incompatible }));
            Assert.That(failure!.Code, Is.EqualTo("BRAID-MODEL-031"));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(mainBefore));
            Assert.That(File.ReadAllBytes(path + "-wal"), Is.EqualTo(walBefore));
        }

        await using (var verify = await BraidDatabase.OpenAsync(path, new BraidOptions { Model = candidateModel }))
        {
            Assert.That(await verify.From<IndexedPerson>().CountAsync(), Is.EqualTo(2));
            Assert.That((await verify.CheckAsync()).IsHealthy, Is.True);
        }
    }

    [Test]
    public async Task IndexAndCatalogFaultMatrixRebuildsConsistentIndexesAtEveryBoundary()
    {
        using var directory = new TempDirectory("index-fault-matrix");
        var path = directory.Combine("matrix.braid");
        var options = new BraidOptions { Model = CreateModel(), Durability = DurabilityMode.Full, MaxBatchTxns = 1, MaxBatchDelayMs = 1, CheckpointOnClose = false };
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var seedIo = new FaultInjectingStorageIo();
        await using (var seed = await BraidDatabase.OpenWithStorageAsync(path, options, seedIo))
        {
            await using var tx = await seed.BeginWriteAsync();
            await tx.AddAsync(new IndexedPerson { Id = aliceId, Name = "MatrixAlice", Age = 30, Score = 9.5, Category = "A", Rank = 1, Email = "matrix.alice@test" });
            await tx.AddAsync(new IndexedPerson { Id = bobId, Name = "MatrixBob", Age = 25, Score = 7.0, Category = "A", Rank = 2, Email = "matrix.bob@test" });
            await tx.CommitAsync();
        }

        var seedFiles = seedIo.ExportFiles();

        // Measure WAL commit mutations and inject every boundary/timing/fault kind.
        var measureIo = new FaultInjectingStorageIo(seedFiles);
        var measureDb = await BraidDatabase.OpenWithStorageAsync(path, options, measureIo);
        measureIo.Arm(int.MaxValue, FaultKind.ProcessCrash, FaultTiming.Before);
        await RunMatrixCommitAsync(measureDb, aliceId);
        var commitMutations = measureIo.MutationCount;
        measureIo.ClearFault();
        await measureDb.DisposeAsync();
        Assert.That(commitMutations, Is.GreaterThanOrEqualTo(2));

        foreach (var kind in new[] { FaultKind.ProcessCrash, FaultKind.DiskFull })
        {
            foreach (var timing in Enum.GetValues<FaultTiming>())
            {
                for (var faultAt = 1; faultAt <= commitMutations; faultAt++)
                {
                    var label = $"indexed WAL {kind}/{timing}/op{faultAt}";
                    var io = new FaultInjectingStorageIo(seedFiles);
                    var db = await BraidDatabase.OpenWithStorageAsync(path, options, io);
                    io.Arm(faultAt, kind, timing);
                    await using (var tx = await db.BeginWriteAsync())
                    {
                        await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "MatrixCarol", Age = 41, Score = 3.5, Category = "M", Rank = 7, Code = "m7", Email = "matrix.carol@test" });
                        await tx.UpdateAsync(new IndexedPerson { Id = aliceId, Name = "MatrixAlice2", Age = 45, Score = 9.5, Category = "M", Rank = 8, Code = "m8", Email = "matrix.alice2@test" });
                        var bob = new IndexedPerson { Id = bobId, Name = "MatrixBob", Age = 25, Score = 7.0, Category = "A", Rank = 2, Email = "matrix.bob@test" };
                        await tx.RelateAsync(bob, new IndexedPerson { Id = aliceId, Name = "MatrixAlice2", Age = 45, Score = 9.5, Category = "M", Rank = 8, Code = "m8", Email = "matrix.alice2@test" }, new IndexedLink { Since = 2030, Weight = 4.5 });
                        var failure = await Assert.ThrowsAsync<DurabilityException>(async () => await tx.CommitAsync(), label);
                        Assert.That(failure!.Code, Is.EqualTo("BRAID-STOR-020"), label);
                    }

                    Assert.That(io.FaultTriggered, Is.True, $"fault not reached: {label}");
                    io.ClearFault();
                    await db.DisposeAsync();
                    var crashed = io.ExportFiles();
                    var first = await VerifyIndexedMatrixStateAsync(path, options, crashed, aliceId, bobId, label);
                    var secondIo = new FaultInjectingStorageIo(first);
                    await using (var second = await BraidDatabase.OpenWithStorageAsync(path, options, secondIo))
                    {
                        Assert.That(second.CurrentSnapshot.ValidateIndexes(), Is.Empty, label);
                    }

                    Assert.That(secondIo.ExportFiles().Count, Is.EqualTo(first.Count), label);
                }
            }
        }

        // Measure checkpoint mutations and inject every checkpoint snapshot/manifest/WAL/reset/reopen boundary.
        var checkpointMeasureIo = new FaultInjectingStorageIo(seedFiles);
        var checkpointMeasureDb = await BraidDatabase.OpenWithStorageAsync(path, options, checkpointMeasureIo);
        checkpointMeasureIo.Arm(int.MaxValue, FaultKind.ProcessCrash, FaultTiming.Before);
        await checkpointMeasureDb.CheckpointAsync();
        var checkpointMutations = checkpointMeasureIo.MutationCount;
        checkpointMeasureIo.ClearFault();
        await checkpointMeasureDb.DisposeAsync();
        Assert.That(checkpointMutations, Is.GreaterThanOrEqualTo(8));

        foreach (var kind in new[] { FaultKind.ProcessCrash, FaultKind.DiskFull })
        {
            foreach (var timing in Enum.GetValues<FaultTiming>())
            {
                for (var faultAt = 1; faultAt <= checkpointMutations; faultAt++)
                {
                    var label = $"indexed checkpoint {kind}/{timing}/op{faultAt}";
                    var io = new FaultInjectingStorageIo(seedFiles);
                    var db = await BraidDatabase.OpenWithStorageAsync(path, options, io);
                    io.Arm(faultAt, kind, timing);
                    var failure = await Assert.ThrowsAsync<DurabilityException>(async () => await db.CheckpointAsync(), label);
                    Assert.That(failure!.Code, Is.EqualTo("BRAID-STOR-022"), label);
                    Assert.That(io.FaultTriggered, Is.True, $"fault not reached: {label}");
                    io.ClearFault();
                    await db.DisposeAsync();

                    var recoveryIo = new FaultInjectingStorageIo(io.ExportFiles());
                    await using (var recovered = await BraidDatabase.OpenWithStorageAsync(path, options, recoveryIo))
                    {
                        Assert.That(recovered.VisibleVersion, Is.EqualTo(1), label);
                        Assert.That(await recovered.From<IndexedPerson>().CountAsync(), Is.EqualTo(2), label);
                        Assert.That(await recovered.From<IndexedPerson>().Where(person => person.Name == "MatrixAlice").CountAsync(), Is.EqualTo(1), label);
                        Assert.That(await recovered.From<IndexedPerson>().Where(person => person.Age >= 25 && person.Age <= 30).CountAsync(), Is.EqualTo(2), label);
                        Assert.That(recovered.CurrentSnapshot.ValidateIndexes(), Is.Empty, label);
                        var report = await recovered.CheckAsync();
                        Assert.That(
                            report.IsHealthy || report.Issues.All(issue => issue.Contains("manifest slot", StringComparison.OrdinalIgnoreCase)),
                            Is.True,
                            $"{label}: {string.Join("; ", report.Issues)}");
                        await recovered.CheckpointAsync();
                        Assert.That((await recovered.CheckAsync()).IsHealthy, Is.True, label);
                        Assert.That(await recovered.From<IndexedPerson>().CountAsync(), Is.EqualTo(2), label);
                    }
                }
            }
        }
    }

    [Test]
    public async Task IndexCrashRecoveryRebuildsConsistentlyAndDriftIsDetectedWithoutSilentOverwrite()
    {
        using var directory = new TempDirectory("index-crash");
        var path = directory.Combine("crash.braid");
        var options = new BraidOptions { Model = CreateModel(), Durability = DurabilityMode.Full, MaxBatchTxns = 1, MaxBatchDelayMs = 1, CheckpointOnClose = false };
        var seedIo = new FaultInjectingStorageIo();
        await using (var seed = await BraidDatabase.OpenWithStorageAsync(path, options, seedIo))
        {
            await using var tx = await seed.BeginWriteAsync();
            await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "CrashAlice", Age = 30, Score = 9.5, Category = "A", Rank = 1 });
            await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "CrashBob", Age = 25, Score = 7.0, Category = "A", Rank = 2 });
            await tx.CommitAsync();
        }

        var seedFiles = seedIo.ExportFiles();

        // Torn WAL flush during commit: recover committed prefix; indexes rebuilt from recovered records.
        var walIo = new FaultInjectingStorageIo(seedFiles);
        var walDb = await BraidDatabase.OpenWithStorageAsync(path, options, walIo);
        walIo.Arm(faultAtMutation: 2, FaultKind.ProcessCrash, FaultTiming.Torn);
        await using (var tx = await walDb.BeginWriteAsync())
        {
            await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "CrashCarol", Age = 35, Category = "B", Rank = 1 });
            var failure = await Assert.ThrowsAsync<DurabilityException>(async () => await tx.CommitAsync());
            Assert.That(failure!.Code, Is.EqualTo("BRAID-STOR-020"));
        }

        walIo.ClearFault();
        await walDb.DisposeAsync();
        var recoveryIo = new FaultInjectingStorageIo(walIo.ExportFiles());
        await using (var recovered = await BraidDatabase.OpenWithStorageAsync(path, options, recoveryIo))
        {
            Assert.That(recovered.VisibleVersion, Is.EqualTo(1));
            Assert.That(recovered.CurrentSnapshot.ValidateIndexes(), Is.Empty);
            Assert.That((await recovered.CheckAsync()).IsHealthy, Is.True);
            var personType = recovered.Runtime.GetNodeType(typeof(IndexedPerson));
            var age = personType.Properties.ByName["age"];
            var compositeOrdinal = IndexOrdinal(personType.Definition.Indexes, "ix_IndexedPerson_category_rank");
            Assert.That(
                recovered.CurrentSnapshot.GetNodeIdsByIndex(personType.PrimaryLabelId, age, true, new IndexTuple(GraphValue.From(28L)), true, false, default, false),
                Has.Length.EqualTo(1));
            Assert.That(
                recovered.CurrentSnapshot.GetNodeIdsByIndex(personType.PrimaryLabelId, -(compositeOrdinal + 1), true, new IndexTuple(GraphValue.From("A"), default), true, true, new IndexTuple(GraphValue.From("A"), GraphValue.IndexMaximumSentinel), true),
                Has.Length.EqualTo(2));
            Assert.That(await recovered.From<IndexedPerson>().Where(person => person.Name == "CrashAlice").CountAsync(), Is.EqualTo(1));
            Assert.That(await recovered.From<IndexedPerson>().Where(person => person.Age >= 25).CountAsync(), Is.EqualTo(2));
        }

        // Torn checkpoint manifest: all committed data and rebuilt indexes survive and a later checkpoint repairs health.
        var checkpointIo = new FaultInjectingStorageIo(seedFiles);
        var checkpointDb = await BraidDatabase.OpenWithStorageAsync(path, options, checkpointIo);
        checkpointIo.Arm(faultAtMutation: 2, FaultKind.ProcessCrash, FaultTiming.Torn);
        var checkpointFailure = await Assert.ThrowsAsync<DurabilityException>(async () => await checkpointDb.CheckpointAsync());
        Assert.That(checkpointFailure!.Code, Is.EqualTo("BRAID-STOR-022"));
        checkpointIo.ClearFault();
        await checkpointDb.DisposeAsync();
        var afterCheckpointCrash = new FaultInjectingStorageIo(checkpointIo.ExportFiles());
        await using (var recovered = await BraidDatabase.OpenWithStorageAsync(path, options, afterCheckpointCrash))
        {
            Assert.That(await recovered.From<IndexedPerson>().CountAsync(), Is.EqualTo(2));
            Assert.That(recovered.CurrentSnapshot.ValidateIndexes(), Is.Empty);
            Assert.That(await recovered.From<IndexedPerson>().Where(person => person.Category == "A" && person.Rank == 2).Select(person => person.Name).ToListAsync(), Is.EqualTo(new[] { "CrashBob" }));
            await recovered.CheckpointAsync();
            Assert.That((await recovered.CheckAsync()).IsHealthy, Is.True);
        }

        // Drift injection on a persistent database is detected by CheckAsync and refuses silent RepairAsync overwrite;
        // reopening rebuilds clean indexes from committed snapshot/WAL records.
        using var driftDirectory = new TempDirectory("index-drift");
        var driftPath = driftDirectory.Combine("drift.braid");
        string aliceName;
        NodeId aliceNodeId;
        Guid aliceId;
        await using (var driftDb = await BraidDatabase.OpenAsync(driftPath, new BraidOptions { Model = CreateModel() }))
        {
            aliceId = Guid.NewGuid();
            await using (var tx = await driftDb.BeginWriteAsync())
            {
                await tx.AddAsync(new IndexedPerson { Id = aliceId, Name = "DriftAlice", Age = 30, Category = "A", Rank = 1 });
                await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "DriftBob", Age = 25, Category = "A", Rank = 2 });
                await tx.CommitAsync();
            }

            aliceName = "DriftAlice";
            var personType = driftDb.Runtime.GetNodeType(typeof(IndexedPerson));
            aliceNodeId = NodeIdOf(driftDb, aliceId);
            var age = personType.Properties.ByName["age"];
            driftDb.CurrentSnapshot.RemoveNodeFromPropertyIndexForTests(personType.PrimaryLabelId, age, aliceNodeId);
            var driftReport = await driftDb.CheckAsync();
            Assert.That(driftReport.IsHealthy, Is.False);
            Assert.That(driftReport.Issues.Any(issue => issue.Contains("ix_IndexedPerson_age", StringComparison.Ordinal) && issue.Contains("missing", StringComparison.OrdinalIgnoreCase)), Is.True, string.Join("; ", driftReport.Issues));
            var repairFailure = await Assert.ThrowsAsync<CorruptDatabaseException>(async () => await driftDb.RepairAsync());
            Assert.That(repairFailure!.Code, Is.EqualTo("BRAID-STOR-040"));
            Assert.That(repairFailure.Message, Does.Contain("index drift"));
        }

        await using (var reopened = await BraidDatabase.OpenAsync(driftPath, new BraidOptions { Model = CreateModel() }))
        {
            Assert.That(reopened.CurrentSnapshot.ValidateIndexes(), Is.Empty);
            Assert.That((await reopened.CheckAsync()).IsHealthy, Is.True);
            Assert.That(await reopened.From<IndexedPerson>().Where(person => person.Name == aliceName).CountAsync(), Is.EqualTo(1));
            Assert.That(await reopened.GetAsync<IndexedPerson>(aliceId), Is.Not.Null);
            Assert.That(aliceNodeId, Is.Not.EqualTo(NodeId.None));
        }

        // Label posting drift is detected too.
        await using var labelDb = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = CreateModel() });
        var labelPerson = new IndexedPerson { Id = Guid.NewGuid(), Name = "LabelDrift", Age = 20 };
        await using (var tx = await labelDb.BeginWriteAsync())
        {
            await tx.AddAsync(labelPerson);
            await tx.CommitAsync();
        }

        var labelType = labelDb.Runtime.GetNodeType(typeof(IndexedPerson));
        var labelNode = NodeIdOf(labelDb, labelPerson.Id);
        labelDb.CurrentSnapshot.RemoveNodeFromLabelIndexForTests(labelType.PrimaryLabelId, labelNode);
        var labelReport = await labelDb.CheckAsync();
        Assert.That(labelReport.IsHealthy, Is.False);
        Assert.That(labelReport.Issues.Any(issue => issue.Contains("label index", StringComparison.OrdinalIgnoreCase) && issue.Contains("missing", StringComparison.OrdinalIgnoreCase)), Is.True, string.Join("; ", labelReport.Issues));
        await Assert.ThrowsAsync<CorruptDatabaseException>(async () => await labelDb.RepairAsync());
    }

    private static async Task RunMatrixCommitAsync(BraidDatabase db, Guid aliceId)
    {
        await using var tx = await db.BeginWriteAsync();
        await tx.AddAsync(new IndexedPerson { Id = Guid.NewGuid(), Name = "MatrixCarol", Age = 41, Score = 3.5, Category = "M", Rank = 7, Code = "m7", Email = "matrix.carol@test" });
        await tx.UpdateAsync(new IndexedPerson { Id = aliceId, Name = "MatrixAlice2", Age = 45, Score = 9.5, Category = "M", Rank = 8, Code = "m8", Email = "matrix.alice2@test" });
        await tx.CommitAsync();
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> VerifyIndexedMatrixStateAsync(
        string path,
        BraidOptions options,
        IReadOnlyDictionary<string, byte[]> crashedFiles,
        Guid aliceId,
        Guid bobId,
        string label)
    {
        var firstIo = new FaultInjectingStorageIo(crashedFiles);
        await using (var recovered = await BraidDatabase.OpenWithStorageAsync(path, options, firstIo))
        {
            Assert.That(recovered.CurrentSnapshot.ValidateIndexes(), Is.Empty, label);
            var report = await recovered.CheckAsync();
            Assert.That(report.IsHealthy, Is.True, $"{label}: {string.Join("; ", report.Issues)}");
            var version = recovered.VisibleVersion;
            Assert.That(version, Is.AnyOf(1L, 2L), label);
            var people = await recovered.From<IndexedPerson>().ToListAsync();
            if (version == 2)
            {
                Assert.That(people, Has.Count.EqualTo(3), label);
                Assert.That(people.Any(person => person.Name == "MatrixCarol" && person.Age == 41), Is.True, label);
                Assert.That((await recovered.GetAsync<IndexedPerson>(aliceId))!.Name, Is.EqualTo("MatrixAlice2"), label);
                Assert.That(await recovered.From<IndexedPerson>().Where(person => person.Age >= 40).CountAsync(), Is.EqualTo(2), label);
                Assert.That(await recovered.From<IndexedPerson>().Where(person => person.Category == "M" && person.Rank == 7).CountAsync(), Is.EqualTo(1), label);
                Assert.That(recovered.CurrentSnapshot.CountRelationshipsOfType(recovered.Runtime.GetRelationshipType(typeof(IndexedLink)).TypeId), Is.EqualTo(1), label);
            }
            else
            {
                Assert.That(people, Has.Count.EqualTo(2), label);
                Assert.That(people.Any(person => person.Name == "MatrixCarol"), Is.False, label);
                Assert.That((await recovered.GetAsync<IndexedPerson>(aliceId))!.Name, Is.EqualTo("MatrixAlice"), label);
                Assert.That((await recovered.GetAsync<IndexedPerson>(bobId))!.Name, Is.EqualTo("MatrixBob"), label);
                Assert.That(await recovered.From<IndexedPerson>().Where(person => person.Age >= 25 && person.Age <= 30).CountAsync(), Is.EqualTo(2), label);
            }
        }

        var afterFirst = firstIo.ExportFiles();
        var secondIo = new FaultInjectingStorageIo(afterFirst);
        await using (var second = await BraidDatabase.OpenWithStorageAsync(path, options, secondIo))
        {
            Assert.That(second.CurrentSnapshot.ValidateIndexes(), Is.Empty, label);
            Assert.That(second.VisibleVersion, Is.AnyOf(1L, 2L), label);
        }

        Assert.That(secondIo.ExportFiles().Count, Is.EqualTo(afterFirst.Count), label);
        foreach (var (file, bytes) in afterFirst)
            Assert.That(secondIo.ExportFiles()[file], Is.EqualTo(bytes), label);
        return afterFirst;
    }

    private static async Task<Fixture> PopulateAsync(BraidDatabase db)
    {
        var alice = new IndexedPerson
        {
            Id = Guid.NewGuid(),
            Name = "Alice",
            Age = 30,
            Score = 9.5,
            Joined = new DateOnly(2020, 1, 1),
            Email = "alice@index.test",
            Category = "A",
            Rank = 1,
            Code = "c1"
        };
        var bob = new IndexedPerson
        {
            Id = Guid.NewGuid(),
            Name = "Bob",
            Age = 25,
            Score = 7.0,
            Joined = new DateOnly(2021, 2, 1),
            Email = "bob@index.test",
            Category = "A",
            Rank = 2,
            Code = "c2"
        };
        var carol = new IndexedPerson
        {
            Id = Guid.NewGuid(),
            Name = "Carol",
            Age = 35,
            Score = double.NaN,
            Joined = new DateOnly(2019, 3, 1),
            Category = "B",
            Code = "c3"
        };
        var dave = new IndexedPerson
        {
            Id = Guid.NewGuid(),
            Name = "Dave",
            Score = 5.5
        };
        var eve = new IndexedPerson
        {
            Id = Guid.NewGuid(),
            Name = "Eve",
            Age = 28,
            Score = double.PositiveInfinity,
            Joined = new DateOnly(2022, 4, 1),
            Email = "eve@index.test",
            Category = "A",
            Rank = 2
        };
        var gina = new IndexedPerson
        {
            Id = Guid.NewGuid(),
            Name = "Alice",
            Score = 8.0,
            Joined = new DateOnly(2020, 6, 1),
            Category = "B",
            Rank = 1
        };

        var links = new RelationshipHandle<IndexedLink>[4];
        await using var tx = await db.BeginWriteAsync();
        await tx.AddAsync(alice);
        await tx.AddAsync(bob);
        await tx.AddAsync(carol);
        await tx.AddAsync(dave);
        await tx.AddAsync(eve);
        await tx.AddAsync(gina);
        links[0] = await tx.RelateAsync(alice, bob, new IndexedLink { Since = 2010, Weight = 1.0 });
        links[1] = await tx.RelateAsync(alice, bob, new IndexedLink { Since = 2015, Weight = 2.0, Tag = "t1" });
        links[2] = await tx.RelateAsync(bob, carol, new IndexedLink { Since = 2012 });
        links[3] = await tx.RelateAsync(alice, eve, new IndexedLink { Since = 2011, Weight = 0.5 });
        await tx.CommitAsync();
        return new Fixture(db, alice.Id, bob.Id, carol.Id, dave.Id, eve.Id, gina.Id, links);
    }

    private static int IndexOrdinal(IReadOnlyList<IndexDefinition> indexes, string indexName)
    {
        for (var i = 0; i < indexes.Count; i++)
        {
            if (string.Equals(indexes[i].Name, indexName, StringComparison.Ordinal)) return i;
        }

        throw new InvalidOperationException($"Composite index '{indexName}' was not declared.");
    }

    private static int LabelId(BraidDatabase db, string label)
        => db.Runtime.TryGetLabelId(label, out var id) ? id : 0;

    private static NodeId NodeIdOf(BraidDatabase db, Guid key)
    {
        var type = db.Runtime.GetNodeType(typeof(IndexedPerson));
        return db.CurrentSnapshot.TryGetNodeIdByKey(type.PrimaryLabelId, GraphValue.From(key), out var nodeId)
            ? nodeId
            : throw new InvalidOperationException($"Node {key} was not found.");
    }

    private static GraphModel CreateModel(
        bool includeCompositeIndexes = true,
        bool includeCompositeUnique = true,
        bool categoryIndexed = false,
        bool nicknameUnique = false,
        bool nicknameRequired = false,
        bool includeNickname = true,
        SchemaMode schemaMode = SchemaMode.Open)
        => new GraphModelBuilder()
            .SchemaMode(schemaMode)
            .Node<IndexedPerson>("IndexedPerson", n =>
            {
                n.Id(person => person.Id, "id");
                n.Property(person => person.Name, "name", required: true, indexed: true);
                n.Property(person => person.Age, "age", indexed: true);
                n.Property(person => person.Score, "score", indexed: true);
                n.Property(person => person.Joined, "joined", indexed: true);
                n.Property(person => person.Email, "email", unique: true);
                if (includeNickname)
                    n.Property(person => person.Nickname, "nickname", required: nicknameRequired, unique: nicknameUnique);
                n.Property(person => person.Category, "category", indexed: categoryIndexed);
                n.Property(person => person.Rank, "rank");
                n.Property(person => person.Code, "code");
                if (includeCompositeIndexes)
                    n.CompositeIndex(person => person.Category, person => person.Rank);
                if (includeCompositeUnique)
                    n.CompositeUnique(person => person.Category, person => person.Code);
                n.Mapper(new IndexedPersonMapper());
            })
            .Relationship<IndexedLink, IndexedPerson, IndexedPerson>("INDEXED_LINK", r =>
            {
                r.Property(link => link.Since, "since", indexed: true);
                r.Property(link => link.Weight, "weight", indexed: true);
                r.Property(link => link.Note, "note");
                r.Property(link => link.Tag, "tag", unique: true);
                r.CompositeIndex(link => link.Since, link => link.Weight);
                r.Mapper(new IndexedLinkMapper());
            })
            .Build();
}

internal sealed class IndexedPerson
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? Age { get; set; }
    public double? Score { get; set; }
    public DateOnly? Joined { get; set; }
    public string? Email { get; set; }
    public string? Nickname { get; set; }
    public string? Category { get; set; }
    public int? Rank { get; set; }
    public string? Code { get; set; }
}

internal sealed class IndexedLink : IRelationship<IndexedPerson, IndexedPerson>
{
    public int? Since { get; set; }
    public double? Weight { get; set; }
    public string? Note { get; set; }
    public string? Tag { get; set; }
}

internal sealed class IndexedPersonMapper : IGraphEntityMapper<IndexedPerson>
{
    public void WriteProperties(IndexedPerson entity, IGraphPropertyWriter writer)
    {
        writer.Write("id", GraphValue.From(entity.Id));
        if (entity.Name is not null) writer.Write("name", GraphValue.From(entity.Name));
        if (entity.Age is { } age) writer.Write("age", GraphValue.From((long)age));
        if (entity.Score is { } score) writer.Write("score", GraphValue.From(score));
        if (entity.Joined is { } joined) writer.Write("joined", GraphValue.From(joined));
        if (entity.Email is not null) writer.Write("email", GraphValue.From(entity.Email));
        if (entity.Nickname is not null) writer.Write("nickname", GraphValue.From(entity.Nickname));
        if (entity.Category is not null) writer.Write("category", GraphValue.From(entity.Category));
        if (entity.Rank is { } rank) writer.Write("rank", GraphValue.From((long)rank));
        if (entity.Code is not null) writer.Write("code", GraphValue.From(entity.Code));
    }

    public IndexedPerson ReadProperties(IGraphPropertyReader reader)
    {
        var person = new IndexedPerson();
        if (reader.TryRead("id", out var id)) person.Id = id.AsUuid();
        if (reader.TryRead("name", out var name)) person.Name = name.AsString();
        if (reader.TryRead("age", out var age)) person.Age = (int)age.AsInt64();
        if (reader.TryRead("score", out var score)) person.Score = score.AsDouble();
        if (reader.TryRead("joined", out var joined)) person.Joined = joined.AsDate();
        if (reader.TryRead("email", out var email)) person.Email = email.AsString();
        if (reader.TryRead("nickname", out var nickname)) person.Nickname = nickname.AsString();
        if (reader.TryRead("category", out var category)) person.Category = category.AsString();
        if (reader.TryRead("rank", out var rank)) person.Rank = (int)rank.AsInt64();
        if (reader.TryRead("code", out var code)) person.Code = code.AsString();
        return person;
    }
}

internal sealed class IndexedLinkMapper : IGraphEntityMapper<IndexedLink>
{
    public void WriteProperties(IndexedLink entity, IGraphPropertyWriter writer)
    {
        if (entity.Since is { } since) writer.Write("since", GraphValue.From((long)since));
        if (entity.Weight is { } weight) writer.Write("weight", GraphValue.From(weight));
        if (entity.Note is not null) writer.Write("note", GraphValue.From(entity.Note));
        if (entity.Tag is not null) writer.Write("tag", GraphValue.From(entity.Tag));
    }

    public IndexedLink ReadProperties(IGraphPropertyReader reader)
    {
        var link = new IndexedLink();
        if (reader.TryRead("since", out var since)) link.Since = (int)since.AsInt64();
        if (reader.TryRead("weight", out var weight)) link.Weight = weight.AsDouble();
        if (reader.TryRead("note", out var note)) link.Note = note.AsString();
        if (reader.TryRead("tag", out var tag)) link.Tag = tag.AsString();
        return link;
    }
}



