using BraidDB.Mapping;
using BraidDB.Query;
using BraidDB.Tests.Infrastructure;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class QueryTextTests
{
    internal static async Task<BraidDatabase> CreateAsync(bool persistent = false, string? path = null, SchemaMode mode = SchemaMode.Open)
    {
        var options = new BraidOptions { Model = CreateModel(mode) };
        var db = persistent && path is not null ? await BraidDatabase.OpenAsync(path, options) : await BraidDatabase.CreateInMemoryAsync(options);
        var alice = Phase3TestModel.P(Guid.Parse("11111111-1111-1111-1111-111111111111"), "Alice", 30, active: true, email: "alice@text.test");
        alice.Score = 9.5;
        alice.Status = PersonStatus.Active;
        var bob = Phase3TestModel.P(Guid.Parse("22222222-2222-2222-2222-222222222222"), "Bob", 25, email: "bob@text.test");
        bob.Score = 7.0;
        bob.Status = PersonStatus.Pending;
        var carol = Phase3TestModel.P(Guid.Parse("33333333-3333-3333-3333-333333333333"), "Carol", 35);
        carol.Status = PersonStatus.Inactive;
        var dave = Phase3TestModel.P(Guid.Parse("44444444-4444-4444-4444-444444444444"), "Dave");
        var eve = Phase3TestModel.P(Guid.Parse("55555555-5555-5555-5555-555555555555"), "Eve", 28, active: true);
        eve.Score = 9.5;
        var acme = new Company { Code = "acme", Name = "Acme", Size = 100 };
        var beta = new Company { Code = "beta", Name = "Beta", Size = 50 };
        await using (var tx = await db.BeginWriteAsync())
        {
            await tx.AddAsync(alice);
            await tx.AddAsync(bob);
            await tx.AddAsync(carol);
            await tx.AddAsync(dave);
            await tx.AddAsync(eve);
            await tx.AddAsync(acme);
            await tx.AddAsync(beta);
            await tx.RelateAsync(alice, bob, new Knows { Since = 2010, Note = "college" });
            await tx.RelateAsync(alice, bob, new Knows { Since = 2015, Note = "work" });
            await tx.RelateAsync(bob, carol, new Knows { Since = 2012, Note = "friends" });
            await tx.RelateAsync(carol, alice, new Knows { Since = 2018 });
            await tx.RelateAsync(alice, acme, new WorksAt { Role = "Engineer", Since = 2018 });
            await tx.RelateAsync(bob, acme, new WorksAt { Role = "Designer", Since = 2020 });
            await tx.RelateAsync(carol, beta, new WorksAt { Role = "Manager", Since = 2017 });
            await tx.CommitAsync();
        }

        return db;
    }

    internal static GraphModel CreateModel(SchemaMode mode = SchemaMode.Open)
        => new GraphModelBuilder()
            .SchemaMode(mode)
            .Node<Person>("Person", n =>
            {
                n.Id(p => p.Id, "id");
                n.Property(p => p.Name, "name", required: true, indexed: true);
                n.Property(p => p.Age, "age", indexed: true);
                n.Property(p => p.Active, "active");
                n.Property(p => p.Score, "score");
                n.Property(p => p.Email, "email", unique: true);
                n.Property(p => p.Tags, "tags");
                n.Property(p => p.Joined, "joined");
                n.Property(p => p.Status, "status");
                n.Mapper(new PersonTextMapper());
            })
            .Node<Company>("Company", n =>
            {
                n.Id(c => c.Code, "code");
                n.Property(c => c.Name, "name", required: true);
                n.Property(c => c.Size, "size");
                n.Mapper(new CompanyTextMapper());
            })
            .Relationship<Knows, Person, Person>("KNOWS", r =>
            {
                r.Property(k => k.Since, "since", indexed: true);
                r.Property(k => k.Note, "note");
                r.Property(k => k.Weight, "weight");
                r.Mapper(new KnowsTextMapper());
            })
            .Relationship<WorksAt, Person, Company>("WORKS_AT", r =>
            {
                r.Property(w => w.Role, "role");
                r.Property(w => w.Since, "since");
                r.Mapper(new WorksAtTextMapper());
            })
            .Build();

    [Test]
    public async Task MatchWhereReturnParametersAndOrderingWork()
    {
        await using var db = await CreateAsync();
        var result = await db.QueryAsync(
            "MATCH (p:Person) WHERE p.age >= $min AND p.name <> $skip RETURN p.name AS name, p.age AS age ORDER BY age DESC, name ASC LIMIT 10",
            new { min = 28, skip = "Nobody" });
        Assert.That(result.Columns, Is.EqualTo(new[] { "name", "age" }));
        Assert.That(result.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Carol", "Alice", "Eve" }));
        Assert.That(result.Rows.Select(row => row.Get<int?>("age")), Is.EqualTo(new[] { 35, 30, 28 }));

        var filtered = await db.QueryAsync("MATCH (p:Person {active: true}) RETURN p.name AS name ORDER BY name");
        Assert.That(filtered.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Alice", "Eve" }));

        var nullCheck = await db.QueryAsync("MATCH (p:Person) WHERE p.age IS NULL RETURN p.name AS name");
        Assert.That(nullCheck.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Dave" }));

        var distinct = await db.QueryAsync("MATCH (p:Person) WHERE p.active = true RETURN DISTINCT p.age AS age ORDER BY age");
        Assert.That(distinct.Rows.Select(row => row.Get<long>("age")), Is.EqualTo(new[] { 28L, 30L }));

        var missing = await Assert.ThrowsAsync<QueryBindException>(async () => await db.QueryAsync("MATCH (p:Person) WHERE p.name = $missing RETURN p"));
        Assert.That(missing!.Code, Is.EqualTo("BRAID-QUERY-110"));
    }

    [Test]
    public async Task TraversalOptionalAggregateAndPathQueriesWork()
    {
        await using var db = await CreateAsync();
        var friends = await db.QueryAsync(
            "MATCH (a:Person {name: $name})-[:KNOWS]->(f:Person) RETURN f.name AS name ORDER BY name",
            new { name = "Alice" });
        Assert.That(friends.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Bob", "Bob" }));

        var bounded = await db.QueryAsync(
            "MATCH (a:Person {name: $from})-[:KNOWS*1..2]->(b:Person {name: $to}) RETURN b.name AS target",
            new { from = "Alice", to = "Carol" });
        Assert.That(bounded.Rows, Has.Count.EqualTo(2));
        var shortest = await db.QueryAsync(
            "MATCH ANY SHORTEST p = (a:Person {name: $from})-[:KNOWS*]->(b:Person {name: $to}) RETURN p, path_length(p) AS len, b.name AS target ORDER BY len",
            new { from = "Alice", to = "Carol" });
        Assert.That(shortest.Rows, Has.Count.EqualTo(1));
        Assert.That(shortest.Rows[0].Get<long>("len"), Is.EqualTo(2));
        Assert.That(shortest.Rows[0].Get<QueryPath>("p").Length, Is.EqualTo(2));
        Assert.That(shortest.Rows[0].Get<string>("target"), Is.EqualTo("Carol"));
    }

    [Test]
    public async Task ThreeValuedLogicFunctionsListsCaseAndNullOrderingWork()
    {
        await using var db = await CreateAsync();
        var threeValued = await db.QueryAsync("MATCH (p:Person) WHERE p.age > 28 OR p.age <= 30 RETURN p.name AS name ORDER BY name");
        Assert.That(threeValued.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Alice", "Bob", "Carol", "Eve" }));

        var negated = await db.QueryAsync("MATCH (p:Person) WHERE NOT (p.age > 28) RETURN p.name AS name ORDER BY name");
        Assert.That(negated.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Bob", "Eve" }));

        var names = new[] { "Alice", "Carol" };
        var inList = await db.QueryAsync("MATCH (p:Person) WHERE p.name IN $names RETURN p.name AS name ORDER BY name", new { names });
        Assert.That(inList.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Alice", "Carol" }));

        var strings = await db.QueryAsync(
            "MATCH (p:Person) WHERE p.name STARTS WITH 'A' OR p.name ENDS WITH 'e' OR p.name CONTAINS 'o' RETURN p.name AS name ORDER BY name");
        Assert.That(strings.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Alice", "Bob", "Carol", "Dave", "Eve" }));

        var functions = await db.QueryAsync(
            "MATCH (p:Person {name: 'Alice'}) RETURN toLower(p.name) AS lower, size(p.name) AS len, coalesce(p.age, 0) AS age, nullif(p.name, 'Alice') AS n, CASE WHEN p.age >= 30 THEN 'senior' ELSE 'junior' END AS band");
        Assert.That(functions.Rows[0].Get<string>("lower"), Is.EqualTo("alice"));
        Assert.That(functions.Rows[0].Get<long>("len"), Is.EqualTo(5));
        Assert.That(functions.Rows[0].Get<long>("age"), Is.EqualTo(30));
        Assert.That(functions.Rows[0].GetValue("n"), Is.Null);
        Assert.That(functions.Rows[0].Get<string>("band"), Is.EqualTo("senior"));

        var nullsLast = await db.QueryAsync("MATCH (p:Person) RETURN p.name AS name, p.age AS age ORDER BY age ASC NULLS LAST, name ASC");
        Assert.That(nullsLast.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Bob", "Eve", "Alice", "Carol", "Dave" }));
        var nullsFirst = await db.QueryAsync("MATCH (p:Person) RETURN p.name AS name, p.age AS age ORDER BY age DESC NULLS FIRST, name ASC");
        Assert.That(nullsFirst.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Dave", "Carol", "Alice", "Eve", "Bob" }));
        var defaultNulls = await db.QueryAsync("MATCH (p:Person) RETURN p.name AS name, p.age AS age ORDER BY age ASC");
        Assert.That(defaultNulls.Rows[0].Get<string>("name"), Is.EqualTo("Dave"));

        var paged = await db.QueryAsync("MATCH (p:Person) RETURN p.name AS name ORDER BY name OFFSET 1 LIMIT 2");
        Assert.That(paged.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Bob", "Carol" }));

        var entity = await db.QueryAsync("MATCH (p:Person {name: 'Alice'}) RETURN p, labels(p) AS labels, properties(p) AS props");
        var node = entity.Rows[0].Get<QueryNode>("p");
        Assert.That(node.Labels, Does.Contain("Person"));
        Assert.That(node.Properties["name"], Is.EqualTo("Alice"));
        Assert.That(entity.Rows[0].Get<object[]>("labels").Cast<string>(), Is.EquivalentTo(new[] { "Person" }));
        Assert.That(((IReadOnlyDictionary<string, object?>)entity.Rows[0].GetValue("props")!)["age"], Is.EqualTo(30L));

        var edge = await db.QueryAsync("MATCH (:Person {name: 'Alice'})-[r:KNOWS]->(:Person {name: 'Bob'}) RETURN r ORDER BY r.since LIMIT 1");
        var relationship = edge.Rows[0].Get<QueryRelationship>("r");
        Assert.That(relationship.Type, Is.EqualTo("KNOWS"));
        Assert.That(relationship.Properties["since"], Is.EqualTo(2010L));

        var dynamicParameter = await db.QueryAsync(
            "MATCH (p:Person) WHERE p.name = $name AND p.status = $status RETURN p.name AS name",
            new Dictionary<string, object?> { ["name"] = "Alice", ["status"] = "Active" });
        Assert.That(dynamicParameter.Rows, Has.Count.EqualTo(1));

        var tagged = await db.QueryAsync("MATCH (p:Person) RETURN p.name AS name ORDER BY name SKIP 3 LIMIT 10");
        Assert.That(tagged.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Dave", "Eve" }));
    }

    [Test]
    public async Task OptionalMatchOptionalBlockEdgesAndMultiHopWork()
    {
        await using var db = await CreateAsync();
        var optional = await db.QueryAsync(
            "MATCH (p:Person) OPTIONAL MATCH (p)-[:WORKS_AT]->(c:Company) RETURN p.name AS person, c.name AS company ORDER BY person");
        Assert.That(optional.Rows.Select(row => row.Get<string>("person")), Is.EqualTo(new[] { "Alice", "Bob", "Carol", "Dave", "Eve" }));
        Assert.That(optional.Rows.Single(row => row.Get<string>("person") == "Dave").GetValue("company"), Is.Null);
        Assert.That(optional.Rows.Single(row => row.Get<string>("person") == "Alice").Get<string>("company"), Is.EqualTo("Acme"));

        var optionalBlock = await db.QueryAsync(
            "MATCH (p:Person) OPTIONAL { MATCH (p)-[:KNOWS]->(f:Person) WHERE f.name = $target } RETURN p.name AS person, f.name AS friend ORDER BY person",
            new { target = "Carol" });
        Assert.That(optionalBlock.Rows.Single(row => row.Get<string>("person") == "Bob").Get<string>("friend"), Is.EqualTo("Carol"));
        Assert.That(optionalBlock.Rows.Single(row => row.Get<string>("person") == "Dave").GetValue("friend"), Is.Null);

        var incoming = await db.QueryAsync("MATCH (:Person {name: 'Bob'})<-[:KNOWS]-(f:Person) RETURN f.name AS name ORDER BY name");
        Assert.That(incoming.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Alice", "Alice" }));
        var both = await db.QueryAsync("MATCH (:Person {name: 'Alice'})-[:KNOWS]-(f:Person) RETURN f.name AS name ORDER BY name");
        Assert.That(both.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Bob", "Bob", "Carol" }));

        var filteredEdge = await db.QueryAsync(
            "MATCH (a:Person {name: 'Alice'})-[k:KNOWS WHERE k.since >= 2015]->(f:Person) RETURN f.name AS name");
        Assert.That(filteredEdge.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Bob" }));

        var multiHop = await db.QueryAsync(
            "MATCH (a:Person {name: 'Alice'})-[:KNOWS]->(b:Person)-[:KNOWS]->(c:Person) RETURN c.name AS name ORDER BY name");
        Assert.That(multiHop.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Carol", "Carol" }));

        var commaPattern = await db.QueryAsync(
            "MATCH (a:Person {name: 'Alice'}), (b:Company {code: 'acme'}) RETURN a.name AS a, b.name AS b");
        Assert.That(commaPattern.Rows.Single().Get<string>("a"), Is.EqualTo("Alice"));
        Assert.That(commaPattern.Rows.Single().Get<string>("b"), Is.EqualTo("Acme"));
    }

    [Test]
    public async Task AggregatesGroupingDistinctCollectAndEmptyGroupsWork()
    {
        await using var db = await CreateAsync();
        var aggregates = await db.QueryAsync(
            "MATCH (p:Person) RETURN count(*) AS total, count(p.age) AS aged, sum(p.age) AS sumAge, avg(p.age) AS avgAge, min(p.age) AS minAge, max(p.age) AS maxAge");
        var row = aggregates.Rows.Single();
        Assert.That(row.Get<long>("total"), Is.EqualTo(5));
        Assert.That(row.Get<long>("aged"), Is.EqualTo(4));
        Assert.That(row.Get<long>("sumAge"), Is.EqualTo(118));
        Assert.That(row.Get<double>("avgAge"), Is.EqualTo(29.5));
        Assert.That(row.Get<long>("minAge"), Is.EqualTo(25));
        Assert.That(row.Get<long>("maxAge"), Is.EqualTo(35));

        var distinctCount = await db.QueryAsync("MATCH (p:Person) RETURN count(DISTINCT p.age) AS ages");
        Assert.That(distinctCount.Rows[0].Get<long>("ages"), Is.EqualTo(4));

        var grouped = await db.QueryAsync(
            "MATCH (p:Person) RETURN p.active AS active, count(*) AS n, collect(p.name) AS names ORDER BY active");
        Assert.That(grouped.Rows.Select(row => row.Get<bool>("active")), Is.EqualTo(new[] { false, true }));
        Assert.That(grouped.Rows.Select(row => row.Get<long>("n")), Is.EqualTo(new[] { 3L, 2L }));
        Assert.That(grouped.Rows[1].Get<object[]>("names").Length, Is.EqualTo(2));

        var empty = await db.QueryAsync("MATCH (p:Person {name: 'Nobody'}) RETURN count(*) AS total, sum(p.age) AS sumAge");
        Assert.That(empty.Rows, Has.Count.EqualTo(1));
        Assert.That(empty.Rows[0].Get<long>("total"), Is.EqualTo(0));
        Assert.That(empty.Rows[0].GetValue("sumAge"), Is.Null);

        var star = await db.QueryAsync("MATCH (p:Person {name: 'Alice'}) RETURN *");
        Assert.That(star.Columns, Is.EqualTo(new[] { "p" }));
        Assert.That(star.Rows.Single().Get<QueryNode>("p").Properties["name"], Is.EqualTo("Alice"));
        var projectedAlias = await db.QueryAsync("MATCH (p:Person {name: 'Alice'}) RETURN p.name AS name");
        Assert.That(projectedAlias.Columns, Is.EqualTo(new[] { "name" }));
    }

    [Test]
    public async Task QuantifiersModesShortestPrefixesAndPathFunctionsWork()
    {
        await using var db = await CreateAsync();
        var braces = await db.QueryAsync(
            "MATCH (a:Person {name: 'Alice'})-[:KNOWS{2}]->(c:Person) RETURN c.name AS name ORDER BY name");
        Assert.That(braces.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Carol", "Carol" }));

        var trail = await db.QueryAsync(
            "MATCH (a:Person {name: 'Alice'})-[r:KNOWS*1..4 TRAIL]->(z:Person) RETURN count(*) AS c");
        var walk = await db.QueryAsync(
            "MATCH (a:Person {name: 'Alice'})-[r:KNOWS*1..4 WALK]->(z:Person) RETURN count(*) AS c");
        Assert.That(walk.Rows[0].Get<long>("c"), Is.GreaterThan(trail.Rows[0].Get<long>("c")));
        var defaultMode = await db.QueryAsync(
            "MATCH (a:Person {name: 'Alice'})-[:KNOWS*1..4]->(z:Person) RETURN count(*) AS c");
        Assert.That(defaultMode.Rows[0].Get<long>("c"), Is.EqualTo(trail.Rows[0].Get<long>("c")));
        var clauseWalk = await db.QueryAsync(
            "MATCH WALK (a:Person {name: 'Alice'})-[:KNOWS*1..4]->(z:Person) RETURN count(*) AS c");
        Assert.That(clauseWalk.Rows[0].Get<long>("c"), Is.EqualTo(walk.Rows[0].Get<long>("c")));

        await Assert.ThrowsAsync<QueryBindException>(async () =>
            await db.QueryAsync("MATCH (a:Person)-[:KNOWS*]->(b:Person) RETURN b.name"));
        await Assert.ThrowsAsync<QueryLimitException>(async () =>
            await db.QueryAsync("MATCH (a:Person)-[:KNOWS*1..100]->(b:Person) RETURN b.name"));

        var anyShortest = await db.QueryAsync(
            "MATCH ANY SHORTEST p = (a:Person {name: 'Alice'})-[:KNOWS*]->(b:Person {name: 'Bob'}) RETURN p, path_length(p) AS len, vertices(p) AS nodes, edges(p) AS rels, length(p) AS len2");
        Assert.That(anyShortest.Rows, Has.Count.EqualTo(1));
        Assert.That(anyShortest.Rows[0].Get<long>("len"), Is.EqualTo(1));
        Assert.That(anyShortest.Rows[0].Get<long>("len2"), Is.EqualTo(1));
        Assert.That(anyShortest.Rows[0].Get<object[]>("nodes"), Has.Length.EqualTo(2));
        Assert.That(anyShortest.Rows[0].Get<object[]>("rels"), Has.Length.EqualTo(1));

        var allShortest = await db.QueryAsync(
            "MATCH ALL SHORTEST p = (a:Person {name: 'Alice'})-[:KNOWS*]->(b:Person {name: 'Bob'}) RETURN p, path_length(p) AS len");
        Assert.That(allShortest.Rows, Has.Count.EqualTo(2));

        var allShortestCapped = Assert.ThrowsAsync<QueryLimitException>(async () =>
            await db.QueryAsync(
                "MATCH ALL SHORTEST p = (a:Person {name: 'Alice'})-[:KNOWS*]->(b:Person {name: 'Bob'}) RETURN p",
                new QueryExecutionOptions { MaxPathResults = 1 }));
        Assert.That(allShortestCapped, Is.Not.Null);
    }

    [Test]
    public async Task DataModificationTransactionsConstraintsAndReadOnlyRejectionWork()
    {
        using var directory = new TempDirectory("text-dml");
        var path = directory.Combine("text-dml.braid");
        var newId = Guid.NewGuid();
        await using (var db = await CreateAsync(persistent: true, path: path))
        {
            var inserted = await db.QueryAsync(
                "INSERT (p:Person {id: $id, name: $name, age: $age}) RETURN p.name AS name, p.age AS age",
                new { id = newId, name = "Frank", age = 40 });
            Assert.That(inserted.Summary.NodesCreated, Is.EqualTo(1));
            Assert.That(inserted.Rows[0].Get<string>("name"), Is.EqualTo("Frank"));
            Assert.That(inserted.Rows[0].Get<long>("age"), Is.EqualTo(40));
            var loaded = await db.GetAsync<Person>(newId);
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded!.Name, Is.EqualTo("Frank"));

            var createdEdge = await db.QueryAsync(
                "MATCH (a:Person {name: 'Alice'}), (b:Person {name: 'Bob'}) CREATE (a)-[r:KNOWS {since:2026, note: 'new'}]->(b) RETURN type(r) AS type, r.since AS since");
            Assert.That(createdEdge.Summary.RelationshipsCreated, Is.EqualTo(1));
            Assert.That(createdEdge.Rows[0].Get<string>("type"), Is.EqualTo("KNOWS"));
            Assert.That(createdEdge.Rows[0].Get<long>("since"), Is.EqualTo(2026));

            var setResult = await db.QueryAsync(
                "MATCH (p:Person {name: 'Alice'}) SET p.age = 31, p:VIP RETURN p.age AS age, labels(p) AS labels");
            Assert.That(setResult.Summary.PropertiesSet, Is.EqualTo(1));
            Assert.That(setResult.Summary.LabelsAdded, Is.EqualTo(1));
            Assert.That(setResult.Rows[0].Get<long>("age"), Is.EqualTo(31));
            Assert.That(setResult.Rows[0].Get<object[]>("labels").Cast<string>(), Does.Contain("VIP"));
            Assert.That((await db.GetAsync<Person>(Guid.Parse("11111111-1111-1111-1111-111111111111")))!.Age, Is.EqualTo(31));
            var vipViaText = await db.QueryAsync("MATCH (p:Person:VIP) RETURN p.name AS name");
            Assert.That(vipViaText.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Alice" }));
            var viaIndex = await db.QueryAsync("MATCH (p:Person) WHERE p.age = 31 RETURN p.name AS name");
            Assert.That(viaIndex.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Alice" }));

            var removeResult = await db.QueryAsync(
                "MATCH (p:Person {name: 'Alice'}) REMOVE p.email, p:VIP RETURN labels(p) AS labels");
            Assert.That(removeResult.Summary.PropertiesRemoved, Is.EqualTo(1));
            Assert.That(removeResult.Summary.LabelsRemoved, Is.EqualTo(1));
            Assert.That(removeResult.Rows[0].Get<object[]>("labels").Cast<string>(), Does.Not.Contain("VIP"));
            Assert.That((await db.GetAsync<Person>(Guid.Parse("11111111-1111-1111-1111-111111111111")))!.Email, Is.Null);

            var restrictFailure = await Assert.ThrowsAsync<ConstraintViolationException>(async () =>
                await db.QueryAsync("MATCH (p:Person {name: 'Alice'}) DELETE p"));
            Assert.That(restrictFailure!.Code, Is.EqualTo("BRAID-CONSTRAINT-005"));
            Assert.That(await db.GetAsync<Person>(Guid.Parse("11111111-1111-1111-1111-111111111111")), Is.Not.Null);

            var detached = await db.QueryAsync("MATCH (p:Person {name: 'Dave'}) DETACH DELETE p RETURN count(p) AS c");
            Assert.That(detached.Summary.NodesDeleted, Is.EqualTo(1));
            Assert.That(detached.Summary.RelationshipsDeleted, Is.GreaterThanOrEqualTo(0));
            Assert.That(await db.GetAsync<Person>(Guid.Parse("44444444-4444-4444-4444-444444444444")), Is.Null);

            var detachAlice = await db.QueryAsync("MATCH (p:Person {name: 'Alice'}) DETACH DELETE p");
            Assert.That(detachAlice.Summary.NodesDeleted, Is.EqualTo(1));
            Assert.That(detachAlice.Summary.RelationshipsDeleted, Is.GreaterThan(0));
            Assert.That(await db.GetAsync<Person>(Guid.Parse("11111111-1111-1111-1111-111111111111")), Is.Null);

            var duplicateId = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                await db.QueryAsync("INSERT (p:Person {id: $id, name: $name}) RETURN p", new { id = Guid.Parse("22222222-2222-2222-2222-222222222222"), name = "DuplicateKey" }));
            Assert.That(duplicateId!.Code, Is.EqualTo("BRAID-CONSTRAINT-011"));

            var missingRequired = await Assert.ThrowsAsync<ConstraintViolationException>(async () =>
                await db.QueryAsync("INSERT (p:Person {id: $id}) RETURN p", new { id = Guid.NewGuid() }));
            Assert.That(missingRequired!.Code, Is.EqualTo("BRAID-CONSTRAINT-003"));

            var beforeAtomic = await db.From<Person>().CountAsync();
            var atomicFailure = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                await db.QueryAsync(
                    "CREATE (a:Person {id: $a, name: 'AtomicA'}), (b:Person {id: $b, name: 'AtomicB'})",
                    new { a = Guid.NewGuid(), b = Guid.Parse("22222222-2222-2222-2222-222222222222") }));
            Assert.That(atomicFailure!.Code, Is.EqualTo("BRAID-CONSTRAINT-011"));
            Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(beforeAtomic), "Auto-commit text write statement must roll back on failure.");

            // Session-owned transaction: staged DML is visible in the session but not outside until commit.
            await using (var writeSession = await db.BeginWriteAsync())
            {
                var sessionId = Guid.NewGuid();
                var staged = await writeSession.QueryAsync(
                    "CREATE (p:Person {id: $id, name: 'Staged'}) RETURN p.name AS name",
                    new { id = sessionId });
                Assert.That(staged.Rows[0].Get<string>("name"), Is.EqualTo("Staged"));
                var inside = await writeSession.QueryAsync("MATCH (p:Person {name: 'Staged'}) RETURN count(*) AS c");
                Assert.That(inside.Rows[0].Get<long>("c"), Is.EqualTo(1));
                Assert.That(await db.GetAsync<Person>(sessionId), Is.Null);
                await writeSession.CommitAsync();
                Assert.That(await db.GetAsync<Person>(sessionId), Is.Not.Null);
            }

            await using (var readSession = await db.BeginReadAsync())
            {
                var readFail = await Assert.ThrowsAsync<UnsupportedFeatureException>(async () =>
                    await readSession.QueryAsync("CREATE (p:Person {id: $id, name: 'Nope'})", new { id = Guid.NewGuid() }));
                Assert.That(readFail!.Code, Is.EqualTo("BRAID-STOR-005"));
            }

            var sessionRollback = await db.BeginWriteAsync();
            var rolledId = Guid.NewGuid();
            _ = await sessionRollback.QueryAsync("CREATE (p:Person {id: $id, name: 'Rolled'})", new { id = rolledId });
            await sessionRollback.DisposeAsync();
            Assert.That(await db.GetAsync<Person>(rolledId), Is.Null);
        }

        await using (var reopened = await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Model = CreateModel() }))
        {
            var readonlyWrite = await Assert.ThrowsAsync<UnsupportedFeatureException>(async () =>
                await reopened.QueryAsync("CREATE (p:Person {id: $id, name: 'Nope'})", new { id = Guid.NewGuid() }));
            Assert.That(readonlyWrite!.Code, Is.EqualTo("BRAID-STOR-005"));
            var read = await reopened.QueryAsync("MATCH (p:Person {name: 'Frank'}) RETURN p.name AS name");
            Assert.That(read.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Frank" }));
        }
    }

    [Test]
    public async Task PocoAndTextSurfacesShareSemanticsAndExplainUsesIndexes()
    {
        await using var db = await CreateAsync();
        var pocoAdults = await db.From<Person>().Where(person => person.Age >= 28).OrderBy(person => person.Id).Select(person => person.Id).ToListAsync();
        var textAdults = await db.QueryAsync("MATCH (p:Person) WHERE p.age >= 28 RETURN p.id AS id ORDER BY id");
        Assert.That(textAdults.Rows.Select(row => row.Get<Guid>("id")), Is.EqualTo(pocoAdults));

        var pocoFriends = (await db.From<Person>().Where(person => person.Name == "Alice").Out<Knows, Person>().ToListAsync()).Select(person => person.Id).OrderBy(id => id).ToArray();
        var textFriends = (await db.QueryAsync("MATCH (p:Person {name: 'Alice'})-[:KNOWS]->(f:Person) RETURN f.id AS id ORDER BY id")).Rows.Select(row => row.Get<Guid>("id")).ToArray();
        Assert.That(textFriends, Is.EqualTo(pocoFriends));

        var pocoShortest = await db.ShortestPathAsync<Person, Knows>(Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.Parse("33333333-3333-3333-3333-333333333333"), maxHops: 4);
        var textShortest = await db.QueryAsync(
            "MATCH ANY SHORTEST p = (a:Person {id: $from})-[:KNOWS*]->(b:Person {id: $to}) RETURN path_length(p) AS len",
            new { from = Guid.Parse("11111111-1111-1111-1111-111111111111"), to = Guid.Parse("33333333-3333-3333-3333-333333333333") });
        Assert.That(pocoShortest.HasPath, Is.True);
        Assert.That(textShortest.Rows[0].Get<long>("len"), Is.EqualTo(pocoShortest.Path!.Length));

        var indexedPlan = await db.ExplainQueryAsync("MATCH (p:Person) WHERE p.name = $name RETURN p.name", new { name = "Alice" });
        Assert.That(indexedPlan.Root.Kind, Is.EqualTo("Project"));
        var indexOp = Flatten(indexedPlan.Root).Single(op => op.Kind is "NodeIndexSeek" or "NodeLabelScan");
        Assert.That(indexOp.Kind, Is.EqualTo("NodeIndexSeek"));
        Assert.That(indexOp.IndexName, Is.EqualTo("ix_Person_name"));
        Assert.That(indexedPlan.Text, Does.Not.Contain("NodeLabelScan"));
        var sameShape = await db.ExplainQueryAsync("MATCH (p:Person) WHERE p.name = $name RETURN p.name", new { name = "Bob" });
        Assert.That(sameShape.CacheKey, Is.EqualTo(indexedPlan.CacheKey));
        var otherShape = await db.ExplainQueryAsync("MATCH (p:Person) WHERE p.email = $email RETURN p.name", new { email = "x" });
        Assert.That(otherShape.CacheKey, Is.Not.EqualTo(indexedPlan.CacheKey));

        var keyPlan = await db.ExplainQueryAsync("MATCH (p:Person {id: $id}) RETURN p", new { id = Guid.NewGuid() });
        Assert.That(Flatten(keyPlan.Root).Single(op => op.Kind == "NodeByKey").IndexName, Is.EqualTo("key:Person:id"));
        var scanPlan = await db.ExplainQueryAsync("MATCH (p:Person) WHERE p.status = $status RETURN p", new { status = "Active" });
        Assert.That(Flatten(scanPlan.Root).Any(op => op.Kind == "NodeLabelScan"), Is.True);
        var traversalPlan = await db.ExplainQueryAsync("MATCH (a:Person {name: $n})-[:KNOWS]->(b:Person) RETURN b", new { n = "Alice" });
        Assert.That(Flatten(traversalPlan.Root).Any(op => op.Kind == "Expand" && op.IndexName == "adjacency:Out:KNOWS"), Is.True);
        var optionalPlan = await db.ExplainQueryAsync("MATCH (p:Person) OPTIONAL MATCH (p)-[:WORKS_AT]->(c:Company) RETURN c");
        Assert.That(Flatten(optionalPlan.Root).Any(op => op.Kind == "OptionalExpand" && op.IndexName == "adjacency:Out:WORKS_AT"), Is.True);
        var aggregatePlan = await db.ExplainQueryAsync("MATCH (p:Person) RETURN DISTINCT p.active AS active, count(*) AS n ORDER BY active LIMIT 5");
        Assert.That(Flatten(aggregatePlan.Root).Select(op => op.Kind), Does.Contain("Aggregate"));
        Assert.That(Flatten(aggregatePlan.Root).Select(op => op.Kind), Does.Contain("Sort"));
        Assert.That(Flatten(aggregatePlan.Root).Select(op => op.Kind), Does.Contain("Distinct"));
        Assert.That(Flatten(aggregatePlan.Root).Select(op => op.Kind), Does.Contain("Limit"));
        var dmlPlan = await db.ExplainQueryAsync(
            "CREATE (a:Person {id: $id, name: 'X'})-[:KNOWS]->(b:Person {id: $id2, name: 'Y'})",
            new { id = Guid.NewGuid(), id2 = Guid.NewGuid() });
        Assert.That(Flatten(dmlPlan.Root).Select(op => op.Kind), Does.Contain("InsertNode"));
        Assert.That(Flatten(dmlPlan.Root).Select(op => op.Kind), Does.Contain("InsertRelationship"));
    }

    [Test]
    public async Task QueryLimitsCancellationTimeoutAndParserDiagnosticsWork()
    {
        await using var db = await CreateAsync();
        var tooLong = await Assert.ThrowsAsync<QueryLimitException>(async () =>
            await db.QueryAsync("MATCH (p:Person) RETURN p", new QueryExecutionOptions { MaxQueryLength = 10 }));
        Assert.That(tooLong!.Code, Is.EqualTo("BRAID-QUERY-102"));
        var tooManyTokens = await Assert.ThrowsAsync<QueryLimitException>(async () =>
            await db.QueryAsync("MATCH (p:Person) RETURN p", new QueryExecutionOptions { MaxTokens = 2 }));
        Assert.That(tooManyTokens!.Code, Is.EqualTo("BRAID-QUERY-102"));
        var tooDeep = await Assert.ThrowsAsync<QueryLimitException>(async () =>
            await db.QueryAsync("MATCH (p:Person) WHERE ((((p.age > 1)))) RETURN p", new QueryExecutionOptions { MaxAstDepth = 1 }));
        Assert.That(tooDeep!.Code, Is.EqualTo("BRAID-QUERY-102"));
        var tooManyPatterns = await Assert.ThrowsAsync<QueryLimitException>(async () =>
            await db.QueryAsync("MATCH (a:Person), (b:Person), (c:Person) RETURN a", new QueryExecutionOptions { MaxPatterns = 2 }));
        Assert.That(tooManyPatterns!.Code, Is.EqualTo("BRAID-QUERY-102"));
        var tooManyRows = await Assert.ThrowsAsync<QueryLimitException>(async () =>
            await db.QueryAsync("MATCH (p:Person) RETURN p", new QueryExecutionOptions { MaxRows = 2 }));
        Assert.That(tooManyRows!.Code, Is.EqualTo("BRAID-QUERY-022"));
        var lowExpansion = await Assert.ThrowsAsync<QueryLimitException>(async () =>
            await db.QueryAsync("MATCH (a:Person)-[:KNOWS*1..5]->(b:Person) RETURN b", new QueryExecutionOptions { MaxExpansionDepth = 2 }));
        Assert.That(lowExpansion!.Code, Is.EqualTo("BRAID-QUERY-020"));
        var timeout = await Assert.ThrowsAsync<QueryTimeoutException>(async () =>
            await db.QueryAsync("MATCH (p:Person) RETURN p", new QueryExecutionOptions { Timeout = TimeSpan.Zero }));
        Assert.That(timeout!.Code, Is.EqualTo("BRAID-QUERY-003"));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await db.QueryAsync("MATCH (p:Person) RETURN p", cancelled.Token));

        var badSyntax = await Assert.ThrowsAsync<QuerySyntaxException>(async () => await db.QueryAsync("MATCH (p:Person RETURN p"));
        Assert.That(badSyntax!.Code, Is.EqualTo("BRAID-QUERY-101"));
        Assert.That(badSyntax.Position, Is.GreaterThan(0));
        foreach (var unsupported in new[] { "MERGE (p:Person {name: 'X'}) RETURN p", "CALL db.labels()", "MATCH (p:Person) RETURN p UNION MATCH (p:Person) RETURN p" })
        {
            var error = await Assert.ThrowsAsync<QuerySyntaxException>(async () => await db.QueryAsync(unsupported));
            Assert.That(error!.Code, Is.EqualTo("BRAID-QUERY-101"));
        }

        var badQuantifier = await Assert.ThrowsAsync<QueryBindException>(async () =>
            await db.QueryAsync("MATCH (a:Person)-[:KNOWS*1..0]->(b:Person) RETURN b"));
        Assert.That(badQuantifier!.Code, Is.EqualTo("BRAID-QUERY-130"));
        var mutationBeforeLimit = await db.QueryAsync("MATCH (p:Person) RETURN count(*) AS c", new QueryExecutionOptions { MaxRows = 1 });
        Assert.That(mutationBeforeLimit.Rows.Count, Is.EqualTo(1));

        var intermediate = await Assert.ThrowsAsync<QueryLimitException>(async () =>
            await db.QueryAsync("MATCH (a:Person), (b:Person) RETURN a, b", new QueryExecutionOptions { MaxRows = 100, MaxIntermediateRows = 5 }));
        Assert.That(intermediate!.Code, Is.EqualTo("BRAID-QUERY-022"));
        foreach (var invalid in new[]
        {
            new QueryExecutionOptions { MaxQueryLength = 0 },
            new QueryExecutionOptions { MaxTokens = 0 },
            new QueryExecutionOptions { MaxAstDepth = 0 },
            new QueryExecutionOptions { MaxPatterns = 0 },
            new QueryExecutionOptions { MaxRows = 0 },
            new QueryExecutionOptions { MaxIntermediateRows = 0 },
            new QueryExecutionOptions { MaxExpansionDepth = 0 },
            new QueryExecutionOptions { MaxPathResults = 0 }
        })
        {
            var rejected = await Assert.ThrowsAsync<QueryLimitException>(async () => await db.QueryAsync("MATCH (p:Person) RETURN p", invalid));
            Assert.That(rejected!.Code, Does.StartWith("BRAID-QUERY-"));
        }

        await using var closed = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = CreateModel(SchemaMode.Closed) });
        var closedCreate = await Assert.ThrowsAsync<ConstraintViolationException>(async () =>
            await closed.QueryAsync("CREATE (p:Unknown {name: 'X'})"));
        Assert.That(closedCreate!.Code, Is.EqualTo("BRAID-CONSTRAINT-004"));
        var closedProp = await Assert.ThrowsAsync<ConstraintViolationException>(async () =>
            await closed.QueryAsync("CREATE (p:Person {id: $id, name: 'X', undeclared: 1})", new { id = Guid.NewGuid() }));
        Assert.That(closedProp!.Code, Is.EqualTo("BRAID-CONSTRAINT-004"));
    }

    private static IEnumerable<ExplainOperator> Flatten(ExplainOperator op)
    {
        yield return op;
        foreach (var child in op.Children)
        {
            foreach (var nested in Flatten(child)) yield return nested;
        }
    }

    [Test]
    public async Task TypedQueryAsyncMaterializesMappedNodesRelationshipsAndScalars()
    {
        await using var db = await CreateAsync();
        var aliceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var people = await db.QueryAsync<Person>(
            "MATCH (p:Person) WHERE p.name = $name RETURN p",
            new { name = "Alice" });
        Assert.That(people, Has.Count.EqualTo(1));
        Assert.That(people[0].Id, Is.EqualTo(aliceId));
        Assert.That(people[0].Name, Is.EqualTo("Alice"));
        Assert.That(people[0].Age, Is.EqualTo(30));
        Assert.That(people[0].Active, Is.True);

        var relationships = await db.QueryAsync<Knows>(
            "MATCH (:Person {name: 'Alice'})-[r:KNOWS]->(:Person {name: 'Bob'}) RETURN r ORDER BY r.since ASC");
        Assert.That(relationships, Has.Count.EqualTo(2));
        Assert.That(relationships.Select(r => r.Since), Is.EqualTo(new[] { 2010L, 2015L }));
        Assert.That(relationships[0].Note, Is.EqualTo("college"));

        var names = await db.QueryAsync<string>(
            "MATCH (p:Person) WHERE p.name = $name RETURN p.name AS name",
            new { name = "Bob" });
        Assert.That(names, Is.EqualTo(new[] { "Bob" }));

        await using var read = await db.BeginReadAsync();
        var counts = await read.QueryAsync<long>("MATCH (p:Person) RETURN count(*) AS c");
        Assert.That(counts, Is.EqualTo(new[] { 5L }));

        var multipleColumns = await Assert.ThrowsAsync<QueryBindException>(async () =>
            await db.QueryAsync<Person>("MATCH (p:Person) RETURN p, p.name AS name"));
        Assert.That(multipleColumns!.Code, Is.EqualTo("BRAID-QUERY-140"));
        var createdId = Guid.NewGuid();
        var created = await db.QueryAsync<Person>(
            "CREATE (p:Person {id: $id, name: 'Typed'}) RETURN p",
            new { id = createdId });
        Assert.That(created, Has.Count.EqualTo(1));
        Assert.That(created[0].Id, Is.EqualTo(createdId));
        Assert.That(created[0].Name, Is.EqualTo("Typed"));
        Assert.That(await db.GetAsync<Person>(createdId), Is.Not.Null);
        var noRows = await db.QueryAsync<Person>(
            "CREATE (p:Person {id: $id, name: 'Typed2'})",
            new { id = Guid.NewGuid() });
        Assert.That(noRows, Is.Empty);
    }

    [Test]
    public async Task SyntaxAndUnsupportedFeaturesFailDeterministically()
    {
        await using var db = await CreateAsync();
        var syntax = await Assert.ThrowsAsync<QuerySyntaxException>(async () => await db.QueryAsync("MATCH (p:Person RETURN p"));
        Assert.That(syntax!.Code, Is.EqualTo("BRAID-QUERY-101"));
        Assert.That(syntax.Position, Is.GreaterThanOrEqualTo(0));

        var unsupported = await Assert.ThrowsAsync<QuerySyntaxException>(async () => await db.QueryAsync("MERGE (p:Person {name: 'X'}) RETURN p"));
        Assert.That(unsupported!.Code, Is.EqualTo("BRAID-QUERY-101"));
        Assert.That(unsupported.Message, Does.Contain("MERGE"));
    }
}

internal sealed class PersonTextMapper : IGraphEntityMapper<Person>
{
    public void WriteProperties(Person entity, IGraphPropertyWriter writer)
    {
        writer.Write("id", GraphValue.From(entity.Id));
        if (entity.Name is not null) writer.Write("name", GraphValue.From(entity.Name));
        if (entity.Age is { } age) writer.Write("age", GraphValue.From((long)age));
        writer.Write("active", GraphValue.From(entity.Active));
        if (entity.Score is { } score) writer.Write("score", GraphValue.From(score));
        if (entity.Email is not null) writer.Write("email", GraphValue.From(entity.Email));
        if (entity.Tags is not null) writer.Write("tags", GraphValue.FromList(entity.Tags.Select(GraphValue.From)));
        if (entity.Joined is { } joined) writer.Write("joined", GraphValue.From(joined));
        writer.Write("status", GraphValue.From(entity.Status.ToString()));
    }

    public Person ReadProperties(IGraphPropertyReader reader)
    {
        var person = new Person();
        if (reader.TryRead("id", out var id)) person.Id = id.AsUuid();
        if (reader.TryRead("name", out var name)) person.Name = name.AsString();
        if (reader.TryRead("age", out var age)) person.Age = (int)age.AsInt64();
        if (reader.TryRead("active", out var active)) person.Active = active.AsBoolean();
        if (reader.TryRead("score", out var score)) person.Score = score.AsDouble();
        if (reader.TryRead("email", out var email)) person.Email = email.AsString();
        if (reader.TryRead("tags", out var tags)) person.Tags = tags.AsList().Select(item => item.AsString()).ToList();
        if (reader.TryRead("joined", out var joined)) person.Joined = joined.AsDate();
        if (reader.TryRead("status", out var status)) person.Status = Enum.Parse<PersonStatus>(status.AsString());
        return person;
    }
}

internal sealed class CompanyTextMapper : IGraphEntityMapper<Company>
{
    public void WriteProperties(Company entity, IGraphPropertyWriter writer)
    {
        writer.Write("code", GraphValue.From(entity.Code));
        writer.Write("name", GraphValue.From(entity.Name));
        if (entity.Size is { } size) writer.Write("size", GraphValue.From((long)size));
    }

    public Company ReadProperties(IGraphPropertyReader reader)
    {
        var company = new Company();
        if (reader.TryRead("code", out var code)) company.Code = code.AsString();
        if (reader.TryRead("name", out var name)) company.Name = name.AsString();
        if (reader.TryRead("size", out var size)) company.Size = (int)size.AsInt64();
        return company;
    }
}

internal sealed class KnowsTextMapper : IGraphEntityMapper<Knows>
{
    public void WriteProperties(Knows entity, IGraphPropertyWriter writer)
    {
        if (entity.Since is { } since) writer.Write("since", GraphValue.From((long)since));
        if (entity.Note is not null) writer.Write("note", GraphValue.From(entity.Note));
        if (entity.Weight is { } weight) writer.Write("weight", GraphValue.From(weight));
    }

    public Knows ReadProperties(IGraphPropertyReader reader)
    {
        var knows = new Knows();
        if (reader.TryRead("since", out var since)) knows.Since = (int)since.AsInt64();
        if (reader.TryRead("note", out var note)) knows.Note = note.AsString();
        if (reader.TryRead("weight", out var weight)) knows.Weight = weight.AsDouble();
        return knows;
    }
}

internal sealed class WorksAtTextMapper : IGraphEntityMapper<WorksAt>
{
    public void WriteProperties(WorksAt entity, IGraphPropertyWriter writer)
    {
        if (entity.Role is not null) writer.Write("role", GraphValue.From(entity.Role));
        if (entity.Since is { } since) writer.Write("since", GraphValue.From((long)since));
    }

    public WorksAt ReadProperties(IGraphPropertyReader reader)
    {
        var works = new WorksAt();
        if (reader.TryRead("role", out var role)) works.Role = role.AsString();
        if (reader.TryRead("since", out var since)) works.Since = (int)since.AsInt64();
        return works;
    }
}

