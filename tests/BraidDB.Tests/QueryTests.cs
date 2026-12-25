using System.Linq.Expressions;
using BraidDB.Mapping;
using NUnit.Framework;

#pragma warning disable CS8629 // Predicate table intentionally exercises Nullable<T>.Value without flow narrowing.

namespace BraidDB.Tests;

internal sealed record PersonSummary(Guid Id, string Name, int Age);

public sealed class QueryTests
{
    private sealed record Fixture(
        BraidDatabase Database,
        Guid AliceId,
        Guid BobId,
        Guid CarolId,
        Guid DaveId,
        Guid EveId);

    private static async Task<Fixture> CreateFixtureAsync(SchemaMode mode = SchemaMode.Open)
    {
        var db = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = Phase3TestModel.CreateModel(mode) });
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice", 30, active: true, email: "alice@example.test");
        alice.Score = 9.5;
        alice.Tags = ["friend", "dev"];
        alice.Joined = new DateOnly(2020, 1, 1);
        alice.Status = PersonStatus.Active;
        var bob = Phase3TestModel.P(Guid.NewGuid(), "Bob", 25, email: "bob@example.test");
        bob.Score = 7.0;
        bob.Tags = ["friend"];
        bob.Joined = new DateOnly(2021, 1, 1);
        bob.Status = PersonStatus.Pending;
        var carol = Phase3TestModel.P(Guid.NewGuid(), "Carol", 35);
        carol.Joined = new DateOnly(2019, 5, 5);
        carol.Status = PersonStatus.Inactive;
        var dave = Phase3TestModel.P(Guid.NewGuid(), "Dave");
        dave.Score = 5.5;
        dave.Tags = [];
        dave.Status = PersonStatus.Inactive;
        var eve = Phase3TestModel.P(Guid.NewGuid(), "Eve", 28, active: true);
        eve.Score = 9.5;
        eve.Tags = ["dev"];
        eve.Status = PersonStatus.Active;

        var acme = new Company { Code = "acme", Name = "Acme", Size = 100 };
        var beta = new Company { Code = "beta", Name = "Beta", Size = 50 };
        var gamma = new Company { Code = "gamma", Name = "Gamma" };
        var springfield = new City { Code = 1, Name = "Springfield" };
        var shelbyville = new City { Code = 2, Name = "Shelbyville" };

        await using (var tx = await db.BeginWriteAsync())
        {
            await tx.AddAsync(alice);
            await tx.AddAsync(bob);
            await tx.AddAsync(carol);
            await tx.AddAsync(dave);
            await tx.AddAsync(eve);
            await tx.AddAsync(acme);
            await tx.AddAsync(beta);
            await tx.AddAsync(gamma);
            await tx.AddAsync(springfield);
            await tx.AddAsync(shelbyville);

            await tx.RelateAsync(alice, bob, new Knows { Since = 2010, Note = "college", Weight = 1.0 });
            await tx.RelateAsync(alice, bob, new Knows { Since = 2015, Note = "work", Weight = 2.0 });
            await tx.RelateAsync(bob, carol, new Knows { Since = 2012, Note = "friends" });
            await tx.RelateAsync(carol, alice, new Knows { Since = 2018 });
            await tx.RelateAsync(carol, dave, new Knows { Since = 2019 });
            await tx.RelateAsync(alice, eve, new Knows { Since = 2020, Note = "dev", Weight = 3.0 });
            await tx.RelateAsync(eve, alice, new Knows { Since = 2021 });
            await tx.RelateAsync(dave, dave, new Knows { Since = 2022 });
            await tx.RelateAsync(bob, eve, new Knows { Since = 2016 });
            await tx.RelateAsync(eve, carol, new Knows { Since = 2017 });

            await tx.RelateAsync(alice, acme, new WorksAt { Role = "Engineer", Since = 2018 });
            await tx.RelateAsync(bob, acme, new WorksAt { Role = "Designer", Since = 2020 });
            await tx.RelateAsync(carol, beta, new WorksAt { Role = "Manager", Since = 2017 });
            await tx.RelateAsync(dave, gamma, new WorksAt());

            await tx.RelateAsync(alice, acme, new Employment { Id = Guid.NewGuid(), Role = "Engineer" });
            await tx.RelateAsync(acme, springfield, new LocatedIn { SinceYear = 1990 });
            await tx.RelateAsync(beta, shelbyville, new LocatedIn { SinceYear = 2000 });
            await tx.RelateAsync(gamma, springfield, new LocatedIn { SinceYear = 2010 });
            await tx.CommitAsync();
        }

        return new Fixture(db, alice.Id, bob.Id, carol.Id, dave.Id, eve.Id);
    }

    private static string[] Names(IEnumerable<Person> people) => people.Select(p => p.Name).ToArray();

    [Test]
    public async Task ExpressionTranslatorSupportsDocumentedPredicateForms()
    {
        var fixture = await CreateFixtureAsync();
        await using var db = fixture.Database;
        var capturedName = "Alice";
        var capturedNames = new[] { "Carol", "Dave" };
        var capturedStatus = PersonStatus.Active;
        var minAge = 30;

        var cases = new (Expression<Func<Person, bool>> Predicate, string[] Expected)[]
        {
            (p => p.Name == capturedName, ["Alice"]),
            (p => p.Name != capturedName, ["Bob", "Carol", "Dave", "Eve"]),
            (p => p.Age >= minAge, ["Alice", "Carol"]),
            (p => p.Age > 28 && p.Active, ["Alice"]),
            (p => p.Name.StartsWith("A") || p.Name.EndsWith("e"), ["Alice", "Dave", "Eve"]),
            (p => p.Name.Contains("a"), ["Carol", "Dave"]),
            (p => p.Name.Contains("o", StringComparison.Ordinal), ["Bob", "Carol"]),
            (p => p.Name.Contains("O"), []),
            (p => p.Active, ["Alice", "Eve"]),
            (p => !p.Active, ["Bob", "Carol", "Dave"]),
            (p => p.Age == null, ["Dave"]),
            (p => p.Age != null, ["Alice", "Bob", "Carol", "Eve"]),
            (p => p.Age.HasValue && p.Age.Value >= 30, ["Alice", "Carol"]),
            (p => p.Age.Value == 30, ["Alice"]),
            (p => p.Email == null, ["Carol", "Dave", "Eve"]),
            (p => p.Email != null, ["Alice", "Bob"]),
            (p => p.Email != null && p.Email.Contains("@example"), ["Alice", "Bob"]),
            (p => string.IsNullOrEmpty(p.Email), ["Carol", "Dave", "Eve"]),
            (p => p.Joined >= new DateOnly(2020, 1, 1), ["Alice", "Bob"]),
            (p => p.Joined == null, ["Dave", "Eve"]),
            (p => p.Status == PersonStatus.Active, ["Alice", "Eve"]),
            (p => p.Status != capturedStatus, ["Bob", "Carol", "Dave"]),
            (p => p.Status == PersonStatus.Pending, ["Bob"]),
            (p => p.Score > 8.0, ["Alice", "Eve"]),
            (p => p.Score >= 7.0 && p.Score <= 9.5, ["Alice", "Bob", "Eve"]),
            (p => p.Age + 5 >= 35, ["Alice", "Carol"]),
            (p => p.Age * 2 - 10 == 40, ["Bob"]),
            (p => (p.Age ?? 0) >= 28, ["Alice", "Carol", "Eve"]),
            (p => (long)(p.Age ?? 0) >= 30L, ["Alice", "Carol"]),
            (p => p.Name + "!" == "Alice!", ["Alice"]),
            (p => p.Tags != null && p.Tags.Contains("dev"), ["Alice", "Eve"]),
            (p => p.Tags != null && p.Tags.Contains("friend"), ["Alice", "Bob"]),
            (p => p.Tags == null, ["Carol"]),
            (p => capturedNames.Contains(p.Name), ["Carol", "Dave"]),
            (p => (p.Age > 20) ? p.Active : false, ["Alice", "Eve"]),
            (p => p.Email == null ? true : p.Name.StartsWith("B"), ["Bob", "Carol", "Dave", "Eve"]),
            (p => p.Age > 25 && (p.Name == "Alice" || p.Email == null), ["Alice", "Carol", "Eve"]),
            (p => p.Name == "Nobody", [])
        };

        foreach (var (predicate, expected) in cases)
        {
            var people = await db.From<Person>().Where(predicate).ToListAsync();
            Assert.That(Names(people), Is.EqualTo(expected), $"Predicate failed: {predicate}");
        }
    }

    [Test]
    public async Task UnsupportedExpressionsThrowTranslationExceptionWithPathBeforeExecution()
    {
        var fixture = await CreateFixtureAsync();
        await using var db = fixture.Database;

        var failures = new (Action Action, string Reason)[]
        {
            (() => _ = db.From<Person>().Where(p => p.Name.ToLower() == "alice"), "ToLower"),
            (() => _ = db.From<Person>().Where(p => p.Name.StartsWith("a", StringComparison.CurrentCulture)), "Ordinal"),
            (() => _ = db.From<Person>().Where(p => p.Name.Length > 3), "nested"),
            (() => _ = db.From<Person>().Where(p => p.Tags!.Count > 0), "nested"),
            (() => _ = db.From<Person>().Where(p => p.Manager != null), "Manager"),
            (() => _ = db.From<Person>().Where(p => p.Status.ToString() == "Active"), "ToString"),
            (() => _ = db.From<Person>().OrderBy(p => p.Name.ToLower()), "ToLower")
        };

        foreach (var (action, reason) in failures)
        {
            var exception = Assert.Throws<QueryTranslationException>(() => action());
            Assert.That(exception!.Code, Is.EqualTo("BRAID-QUERY-010"));
            Assert.That(exception.Message, Does.Contain("Unsupported expression at"));
            Assert.That(exception.Message, Does.Contain("Supported forms"));
            Assert.That(exception.Message, Does.Contain(reason).IgnoreCase);
        }

        var parameter = Expression.Parameter(typeof(Person), "p");
        var invoked = Expression.Invoke(Expression.Lambda<Func<Person, bool>>(Expression.Equal(Expression.Property(parameter, nameof(Person.Name)), Expression.Constant("Alice")), parameter), parameter);
        var lambda = Expression.Lambda<Func<Person, bool>>(invoked, parameter);
        var invokeError = Assert.Throws<QueryTranslationException>(() => _ = db.From<Person>().Where(lambda));
        Assert.That(invokeError!.Message, Does.Contain("Invoke"));
        await Task.CompletedTask;
    }

    [Test]
    public async Task TraversalUsesAdjacencyDirectionsMultiplicityAndEdgeFilters()
    {
        var fixture = await CreateFixtureAsync();
        await using var db = fixture.Database;

        var fromAlice = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>().ToListAsync();
        Assert.That(Names(fromAlice), Is.EqualTo(new[] { "Bob", "Bob", "Eve" }));

        var filtered = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>(k => k.Since >= 2015).ToListAsync();
        Assert.That(Names(filtered), Is.EqualTo(new[] { "Bob", "Eve" }));

        var filteredEndpoint = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>().Where(p => p.Name == "Bob").ToListAsync();
        Assert.That(Names(filteredEndpoint), Is.EqualTo(new[] { "Bob", "Bob" }));

        var incoming = await db.From<Person>().Where(p => p.Name == "Bob").In<Knows, Person>().ToListAsync();
        Assert.That(Names(incoming), Is.EqualTo(new[] { "Alice", "Alice" }));

        var bothBob = await db.From<Person>().Where(p => p.Name == "Bob").Both<Knows, Person>().ToListAsync();
        Assert.That(Names(bothBob), Is.EqualTo(new[] { "Alice", "Alice", "Carol", "Eve" }));

        var bothDave = await db.From<Person>().Where(p => p.Name == "Dave").Both<Knows, Person>().ToListAsync();
        Assert.That(Names(bothDave), Is.EqualTo(new[] { "Carol", "Dave" }));

        var aliceWorks = await db.From<Person>().Where(p => p.Name == "Alice").Out<WorksAt, Company>().ToListAsync();
        Assert.That(aliceWorks.Select(c => c.Code), Is.EqualTo(new[] { "acme" }));

        var acmeWorkers = await db.From<Company>().Where(c => c.Code == "acme").In<WorksAt, Person>().ToListAsync();
        Assert.That(Names(acmeWorkers), Is.EqualTo(new[] { "Alice", "Bob" }));

        var acmeBoth = await db.From<Company>().Where(c => c.Code == "acme").Both<WorksAt, Person>().ToListAsync();
        Assert.That(Names(acmeBoth), Is.EqualTo(new[] { "Alice", "Bob" }));

        var locations = await db.From<Company>().Where(c => c.Code == "acme").Out<LocatedIn, City>().ToListAsync();
        Assert.That(locations.Select(c => c.Code), Is.EqualTo(new[] { 1 }));

        Assert.Throws<QueryTranslationException>(() => _ = db.From<Person>().Out<WorksAt, City>());
        Assert.Throws<QueryTranslationException>(() => _ = db.From<Company>().Out<WorksAt, Person>());
        Assert.Throws<QueryTranslationException>(() => _ = db.From<Company>().In<WorksAt, Company>());
        await Task.CompletedTask;
    }

    [Test]
    public async Task MultiHopPathsTrailWalkAndLimits()
    {
        var fixture = await CreateFixtureAsync();
        await using var db = fixture.Database;

        var twoHops = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>(minHops: 2, maxHops: 2).ToListAsync();
        Assert.That(Names(twoHops), Is.EqualTo(new[] { "Carol", "Eve", "Carol", "Eve", "Alice", "Carol" }));

        var oneToTwo = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>(minHops: 1, maxHops: 2).ToListAsync();
        Assert.That(oneToTwo, Has.Count.EqualTo(9));
        Assert.That(oneToTwo.Take(3).Select(p => p.Name), Is.EqualTo(new[] { "Bob", "Bob", "Eve" }));

        var paths = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>(minHops: 1, maxHops: 2).PathsAsync();
        Assert.That(paths, Has.Count.EqualTo(9));
        Assert.That(paths.All(path => path.Start.Name == "Alice" && path.End.Name == path.Nodes[^1].Name && path.Length is 1 or 2), Is.True);
        Assert.That(paths.All(path => path.Nodes.Count == path.Edges.Count + 1), Is.True);
        Assert.That(paths[0].Edges[0].Since, Is.EqualTo(2010));
        Assert.That(paths[1].Edges[0].Since, Is.EqualTo(2015));
        Assert.That(paths[0].Nodes.Select(p => p.Name), Is.EqualTo(new[] { "Alice", "Bob" }));
        Assert.That(paths.SelectMany(path => path.Nodes).Select(node => node).All(node => node is not null), Is.True);

        var trail3 = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>(minHops: 3, maxHops: 3, PathMode.Trail).ToListAsync();
        var walk3 = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>(minHops: 3, maxHops: 3, PathMode.Walk).ToListAsync();
        Assert.That(trail3, Has.Count.GreaterThan(0));
        Assert.That(walk3.Count, Is.GreaterThan(trail3.Count));
        var walk4 = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>(minHops: 4, maxHops: 4, PathMode.Walk).PathsAsync();
        Assert.That(walk4.Any(path => path.Length == 4 && path.Edges[0].Since == path.Edges[2].Since && path.Edges[1].Since == path.Edges[3].Since), Is.True);
        var trail4 = await db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>(minHops: 4, maxHops: 4, PathMode.Trail).PathsAsync();
        Assert.That(trail4.Any(path => path.Edges[0].Since == path.Edges[2].Since), Is.False);

        Assert.Throws<QueryLimitException>(() => _ = db.From<Person>().Out<Knows, Person>(1, 17));
        Assert.Throws<QueryLimitException>(() => _ = db.From<Person>().Out<Knows, Person>(0, 1));
        Assert.Throws<QueryLimitException>(() => _ = db.From<Person>().Out<Knows, Person>(3, 2));
        Assert.Throws<QueryTranslationException>(() => _ = db.From<Person>().Out<Knows, Person>(1, 2, (PathMode)99));
        await Task.CompletedTask;
    }

    [Test]
    public async Task OptionalHopsPreserveLeftRowAndMustBeLast()
    {
        var fixture = await CreateFixtureAsync();
        await using var db = fixture.Database;

        var matches = await db.From<Person>().Where(p => p.Name == "Alice").OptionalOut<Knows, Person>(k => k.Since > 2010).ToListAsync();
        Assert.That(matches, Has.Count.EqualTo(2));
        Assert.That(matches.All(row => row.HasMatch && row.Source.Name == "Alice"), Is.True);
        Assert.That(matches.Select(row => row.Target!.Name), Is.EqualTo(new[] { "Bob", "Eve" }));
        Assert.That(matches.Select(row => row.Edge!.Since), Is.EqualTo(new[] { 2015, 2020 }));

        var unmatched = await db.From<Person>().Where(p => p.Name == "Alice").OptionalOut<Knows, Person>(k => k.Note == "missing").ToListAsync();
        Assert.That(unmatched, Has.Count.EqualTo(1));
        Assert.That(unmatched[0].HasMatch, Is.False);
        Assert.That(unmatched[0].Source.Name, Is.EqualTo("Alice"));
        Assert.That(unmatched[0].Target, Is.Null);
        Assert.That(unmatched[0].Edge, Is.Null);
        Assert.That(unmatched[0].Left.Name, Is.EqualTo("Alice"));

        var optionalIn = await db.From<Person>().Where(p => p.Name == "Bob").OptionalIn<Knows, Person>().ToListAsync();
        Assert.That(optionalIn.Select(row => row.Target!.Name), Is.EqualTo(new[] { "Alice", "Alice" }));

        var optionalBoth = await db.From<Person>().Where(p => p.Name == "Dave").OptionalBoth<Knows, Person>().ToListAsync();
        Assert.That(optionalBoth.Select(row => row.Target!.Name), Is.EqualTo(new[] { "Carol", "Dave" }));

        var optionalBothUnmatched = await db.From<Person>().Where(p => p.Name == "Alice").OptionalBoth<WorksAt, Company>(w => w.Role == "None").ToListAsync();
        Assert.That(optionalBothUnmatched, Has.Count.EqualTo(1));
        Assert.That(optionalBothUnmatched[0].HasMatch, Is.False);

        var chained = db.From<Person>().Where(p => p.Name == "Alice").OptionalOut<Knows, Person>();
        Assert.Throws<QueryTranslationException>(() => _ = chained.Where(row => row.HasMatch));
        Assert.Throws<QueryTranslationException>(() => _ = chained.OrderBy(row => row.HasMatch));
        Assert.Throws<QueryTranslationException>(() => _ = chained.Select(row => row.Target));
        Assert.Throws<QueryTranslationException>(() => _ = chained.Out<Knows, Person>());
        await Task.CompletedTask;
    }

    [Test]
    public async Task ShortestPathsAreDeterministicBoundedAndSupportAnyAndAll()
    {
        var fixture = await CreateFixtureAsync();
        await using var db = fixture.Database;

        GraphPath<Person, Knows>? direct = await db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.BobId, maxHops: 6, ShortestPathKind.Any);
        Assert.That(direct, Is.Not.Null);
        Assert.That(direct!.Length, Is.EqualTo(1));
        Assert.That(direct.Start.Name, Is.EqualTo("Alice"));
        Assert.That(direct.End.Name, Is.EqualTo("Bob"));
        Assert.That(direct.Edges[0].Since, Is.EqualTo(2010));
        Assert.That(direct.Nodes.Select(p => p.Name), Is.EqualTo(new[] { "Alice", "Bob" }));

        var parallelAny = await db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.BobId, maxHops: 6, ShortestPathKind.All);
        Assert.That(parallelAny.Paths, Has.Count.EqualTo(2));
        Assert.That(parallelAny.HasPath, Is.True);
        Assert.That(parallelAny.Path, Is.SameAs(parallelAny.Paths[0]));
        Assert.That(parallelAny.Select(path => path.Edges[0].Since), Is.EqualTo(new[] { 2010, 2015 }));

        IReadOnlyList<GraphPath<Person, Knows>> allToCarol = await db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.CarolId, maxHops: 6, ShortestPathKind.All);
        Assert.That(allToCarol, Has.Count.EqualTo(3));
        Assert.That(allToCarol.All(path => path.Length == 2), Is.True);
        Assert.That(allToCarol.Select(path => string.Join(">", path.Nodes.Select(p => p.Name))), Is.EqualTo(new[]
        {
            "Alice>Bob>Carol", "Alice>Bob>Carol", "Alice>Eve>Carol"
        }));

        var capped = await db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.CarolId, maxHops: 6, ShortestPathKind.All, maxResults: 2);
        Assert.That(capped.Paths, Has.Count.EqualTo(2));

        GraphPath<Person, Knows>? bobToDave = await db.ShortestPathAsync<Person, Knows>(fixture.BobId, fixture.DaveId, maxHops: 6, ShortestPathKind.Any);
        Assert.That(bobToDave!.Nodes.Select(p => p.Name), Is.EqualTo(new[] { "Bob", "Carol", "Dave" }));

        GraphPath<Person, Knows>? self = await db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.AliceId, maxHops: 6, ShortestPathKind.Any);
        Assert.That(self!.Length, Is.EqualTo(0));
        Assert.That(self.Nodes.Select(p => p.Name), Is.EqualTo(new[] { "Alice" }));
        Assert.That(self.Edges, Is.Empty);

        var unreachable = await db.ShortestPathAsync<Person, Knows>(fixture.DaveId, fixture.AliceId, maxHops: 6, ShortestPathKind.All);
        Assert.That(unreachable.HasPath, Is.False);
        Assert.That(unreachable.Path, Is.Null);
        GraphPath<Person, Knows>? oneHop = await db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.CarolId, maxHops: 1, ShortestPathKind.Any);
        Assert.That(oneHop, Is.Null);

        Assert.Throws<QueryLimitException>(() => _ = db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.CarolId, maxHops: 17));
        Assert.Throws<QueryLimitException>(() => _ = db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.CarolId, maxHops: 0));
        Assert.Throws<QueryLimitException>(() => _ = db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.CarolId, maxHops: 2, ShortestPathKind.Any, maxResults: 0));
        Assert.Throws<QueryTranslationException>(() => _ = db.ShortestPathAsync<Person, Knows>(fixture.AliceId, fixture.CarolId, maxHops: 2, (ShortestPathKind)99));
        Assert.Throws<QueryTranslationException>(() => _ = db.ShortestPathAsync<Person, WorksAt>(fixture.AliceId, fixture.BobId, maxHops: 2));
        await Task.CompletedTask;
    }

    [Test]
    public async Task ProjectionDistinctOrderingPagingAndTerminalsWorkInTheEngine()
    {
        var fixture = await CreateFixtureAsync();
        await using var db = fixture.Database;

        var ordered = await db.From<Person>().OrderBy(p => p.Name).Select(p => p.Name).ToListAsync();
        Assert.That(ordered, Is.EqualTo(new[] { "Alice", "Bob", "Carol", "Dave", "Eve" }));

        var summaries = await db.From<Person>().OrderBy(p => p.Name).Select(p => new PersonSummary(p.Id, p.Name, p.Age ?? 0)).ToListAsync();
        Assert.That(summaries.Select(s => s.Name), Is.EqualTo(new[] { "Alice", "Bob", "Carol", "Dave", "Eve" }));
        Assert.That(summaries[0].Age, Is.EqualTo(30));
        Assert.That(summaries[3].Age, Is.EqualTo(0));

        var ascendingWithNull = await db.From<Person>().OrderBy(p => p.Age).Select(p => p.Name).ToListAsync();
        Assert.That(ascendingWithNull, Is.EqualTo(new[] { "Dave", "Bob", "Eve", "Alice", "Carol" }));
        var descendingWithNull = await db.From<Person>().OrderByDescending(p => p.Age).Select(p => p.Name).ToListAsync();
        Assert.That(descendingWithNull, Is.EqualTo(new[] { "Carol", "Alice", "Eve", "Bob", "Dave" }));

        var thenBy = await db.From<Person>().Where(p => p.Name != "Dave").OrderBy(p => p.Active).ThenByDescending(p => p.Age).Select(p => p.Name).ToListAsync();
        Assert.That(thenBy, Is.EqualTo(new[] { "Carol", "Bob", "Alice", "Eve" }));

        var arithmeticOrder = await db.From<Person>().Where(p => p.Age != null).OrderBy(p => p.Age * -1).Skip(1).Take(2).Select(p => p.Name).ToListAsync();
        Assert.That(arithmeticOrder, Is.EqualTo(new[] { "Alice", "Eve" }));

        var traversal = db.From<Person>().Where(p => p.Name == "Alice").Out<Knows, Person>();
        Assert.That(Names(await traversal.ToListAsync()), Is.EqualTo(new[] { "Bob", "Bob", "Eve" }));
        Assert.That(Names(await traversal.Distinct().OrderBy(p => p.Name).ToListAsync()), Is.EqualTo(new[] { "Bob", "Eve" }));

        var projectedDistinct = await traversal.Select(p => p.Name).Distinct().ToListAsync();
        Assert.That(projectedDistinct, Is.EquivalentTo(new[] { "Bob", "Eve" }));
        Assert.That(projectedDistinct, Has.Count.EqualTo(2));

        var valueDistinct = await db.From<Person>().Select(p => p.Active).Distinct().ToListAsync();
        Assert.That(valueDistinct, Is.EqualTo(new[] { true, false }));

        var paged = await db.From<Person>().OrderBy(p => p.Name).Skip(1).Take(2).Select(p => p.Name).ToListAsync();
        Assert.That(paged, Is.EqualTo(new[] { "Bob", "Carol" }));

        Assert.That((await db.From<Person>().Where(p => p.Name == "Alice").FirstOrDefaultAsync())!.Name, Is.EqualTo("Alice"));
        Assert.That(await db.From<Person>().Where(p => p.Name == "Nobody").FirstOrDefaultAsync(), Is.Null);
        Assert.That((await db.From<Person>().Where(p => p.Name == "Alice").SingleOrDefaultAsync())!.Name, Is.EqualTo("Alice"));
        Assert.That(await db.From<Person>().Where(p => p.Name == "Nobody").SingleOrDefaultAsync(), Is.Null);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => { await db.From<Person>().SingleOrDefaultAsync(); });

        Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(5));
        Assert.That(await db.From<Person>().LongCountAsync(), Is.EqualTo(5L));
        Assert.That(await db.From<Person>().Where(p => p.Name == "Nobody").AnyAsync(), Is.False);
        Assert.That(await db.From<Person>().AnyAsync(p => p.Name == "Eve"), Is.True);
        Assert.That(await db.From<Person>().AnyAsync(p => p.Name == "Nobody"), Is.False);
        Assert.That(await db.From<Person>().AllAsync(p => p.Name.Length > 0), Is.True);
        Assert.That(await db.From<Person>().AllAsync(p => p.Age != null), Is.False);

        var streamed = new List<string>();
        await foreach (var person in db.From<Person>().OrderBy(p => p.Name).AsAsyncEnumerable())
            streamed.Add(person.Name);
        Assert.That(streamed, Is.EqualTo(new[] { "Alice", "Bob", "Carol", "Dave", "Eve" }));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => { await db.From<Person>().ToListAsync(cancelled.Token); });

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = db.From<Person>().Skip(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = db.From<Person>().Take(-1));
        Assert.Throws<QueryTranslationException>(() => _ = db.From<Person>().ThenBy(p => p.Name));
        Assert.Throws<QueryTranslationException>(() => _ = db.From<Person>().Select(p => p.Name).Where(name => name == "Alice"));
        Assert.Throws<QueryTranslationException>(() => _ = db.From<Person>().Select(p => p.Name).OrderBy(name => name));
    }

    [Test]
    public async Task ExplainPlanReportsOperatorsIndexesBoundsAndStableCacheKeys()
    {
        var fixture = await CreateFixtureAsync();
        await using var db = fixture.Database;

        var keyQuery = db.From<Person>().Where(p => p.Id == fixture.AliceId);
        var keyPlan = await keyQuery.ExplainAsync();
        Assert.That(keyPlan.Root.Kind, Is.EqualTo("NodeByKey"));
        Assert.That(keyPlan.Root.IndexName, Does.Contain("key:Person:id"));
        Assert.That(keyPlan.Root.EstimatedRows, Is.EqualTo(1));
        Assert.That(keyPlan.Text, Does.Contain("NodeByKey"));
        Assert.That(keyPlan.Text, Does.Not.Contain("Filter"));
        Assert.That(keyPlan.Root.Children, Is.Empty);
        Assert.That(keyPlan.CacheKey, Does.Contain("model=" + db.Model!.Fingerprint));

        var sameShapeDifferentValue = await db.From<Person>().Where(p => p.Id == fixture.BobId).ExplainAsync();
        Assert.That(sameShapeDifferentValue.CacheKey, Is.EqualTo(keyPlan.CacheKey));
        var sameShapeAgain = await db.From<Person>().Where(p => p.Age > 30).ExplainAsync();
        var sameShapeAnotherValue = await db.From<Person>().Where(p => p.Age > 20).ExplainAsync();
        Assert.That(sameShapeAgain.CacheKey, Is.EqualTo(sameShapeAnotherValue.CacheKey));
        var differentShape = await db.From<Person>().Where(p => p.Name.StartsWith("A")).ExplainAsync();
        Assert.That(differentShape.CacheKey, Is.Not.EqualTo(sameShapeAgain.CacheKey));

        var indexPlan = await db.From<Person>().Where(p => p.Name == "Alice").ExplainAsync();
        Assert.That(indexPlan.Root.Kind, Is.EqualTo("NodeIndexSeek"));
        Assert.That(indexPlan.Root.IndexName, Is.EqualTo("ix_Person_name"));
        Assert.That(indexPlan.Root.EstimatedRows, Is.EqualTo(1));
        Assert.That(indexPlan.Text, Does.Contain("NodeIndexSeek"));
        Assert.That(indexPlan.Text, Does.Not.Contain("NodeLabelScan"));
        Assert.That(indexPlan.Text, Does.Not.Contain("Filter"));
        Assert.That(indexPlan.Root.Children, Is.Empty);

        var compositePlan = await db.From<Person>().Where(p => p.Name.StartsWith("A")).ExplainAsync();
        Assert.That(compositePlan.Root.Kind, Is.EqualTo("NodeIndexSeek"));
        Assert.That(compositePlan.Root.IndexName, Is.EqualTo("ix_Person_name"));
        Assert.That(compositePlan.Text, Does.Contain("prefix"));
        Assert.That(compositePlan.Text, Does.Not.Contain("NodeLabelScan"));

        var traversalPlan = await db.From<Person>()
            .Where(p => p.Name == "Alice")
            .Out<Knows, Person>(k => k.Since >= 2010)
            .Out<WorksAt, Company>()
            .OrderBy(c => c.Name)
            .Distinct()
            .Skip(1)
            .Take(2)
            .ExplainAsync();
        var kinds = new List<string>();
        for (var current = traversalPlan.Root; current is not null; current = current.Children.Count > 0 ? current.Children[0] : null) kinds.Add(current.Kind);
        Assert.That(kinds, Is.EqualTo(new[] { "Limit", "Limit", "Distinct", "Sort", "Expand", "Expand", "NodeIndexSeek" }));
        var outerExpand = traversalPlan.Root.Children[0].Children[0].Children[0].Children[0];
        Assert.That(outerExpand.Kind, Is.EqualTo("Expand"));
        Assert.That(outerExpand.IndexName, Is.EqualTo("adjacency:Out:WORKS_AT"));
        Assert.That(outerExpand.Children.Single().IndexName, Is.EqualTo("adjacency:Out:KNOWS"));

        var optionalPlan = await db.From<Person>().OptionalOut<Knows, Person>().ExplainAsync();
        Assert.That(optionalPlan.Root.Kind, Is.EqualTo("OptionalExpand"));
        Assert.That(optionalPlan.Root.IndexName, Is.EqualTo("adjacency:Out:KNOWS"));

        var projectionPlan = await db.From<Person>().OrderBy(p => p.Name).Select(p => p.Name).ExplainAsync();
        Assert.That(projectionPlan.Root.Kind, Is.EqualTo("Project"));
        Assert.That(projectionPlan.Root.Children.Single().Kind, Is.EqualTo("Sort"));
        Assert.That(projectionPlan.CacheKey, Does.Contain("proj:"));

        var shortest = await db.ExplainShortestPathAsync<Person, Knows>(maxHops: 4, ShortestPathKind.All, maxResults: 5);
        Assert.That(shortest.Root.Kind, Is.EqualTo("ShortestPath"));
        Assert.That(shortest.Root.IndexName, Is.EqualTo("adjacency:Out:KNOWS"));
        Assert.That(shortest.CacheKey, Does.Contain("shortest:Person:KNOWS:4:All:5"));
        Assert.Throws<QueryLimitException>(() => _ = db.ExplainShortestPathAsync<Person, Knows>(maxHops: 17));
        Assert.Throws<QueryLimitException>(() => _ = db.ExplainShortestPathAsync<Person, Knows>(maxHops: 2, maxResults: 0));
        await Task.CompletedTask;
    }
}
