using BraidDB.Query;
using NUnit.Framework;

namespace BraidDB.Tests;

// Adapted scenario coverage derived from public openCypher TCK feature concepts (Apache License 2.0,
// https://github.com/opencypher/openCypher/tree/master/tck). No upstream scenario files are redistributed;
// scenarios are independently written against BraidDB's Cypher-compatible, GQL-aligned v1.0 subset.
public sealed class TckDerivedTests
{
    [Test]
    public async Task AdaptedTckScenariosAgreeAcrossPocoAndText()
    {
        await using var db = await QueryTextTests.CreateAsync();

        var pocoAged = await db.From<Person>().Where(person => person.Age != null).CountAsync();
        var textAged = await db.QueryAsync("MATCH (p:Person) WHERE p.age IS NOT NULL RETURN count(*) AS c");
        Assert.That(textAged.Rows[0].Get<long>("c"), Is.EqualTo((long)pocoAged));

        var pocoPaged = await db.From<Person>().OrderBy(person => person.Name).Skip(1).Take(2).Select(person => person.Name).ToListAsync();
        var textPaged = await db.QueryAsync("MATCH (p:Person) RETURN p.name AS name ORDER BY name SKIP 1 LIMIT 2");
        Assert.That(textPaged.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(pocoPaged));

        var pocoOptional = await db.From<Person>().Where(person => person.Name == "Dave").OptionalOut<WorksAt, Company>().ToListAsync();
        var textOptional = await db.QueryAsync("MATCH (p:Person {name: 'Dave'}) OPTIONAL MATCH (p)-[:WORKS_AT]->(c:Company) RETURN c.name AS company");
        Assert.That(textOptional.Rows, Has.Count.EqualTo(pocoOptional.Count));
        Assert.That(textOptional.Rows[0].GetValue("company"), Is.EqualTo(pocoOptional[0].Target?.Name));
        Assert.That(pocoOptional[0].HasMatch, Is.False);

        var pocoTrail = await db.From<Person>().Where(person => person.Name == "Alice").Out<Knows, Person>(1, 4, PathMode.Trail).CountAsync();
        var textTrail = await db.QueryAsync("MATCH (a:Person {name: 'Alice'})-[:KNOWS*1..4 TRAIL]->(z:Person) RETURN count(*) AS c");
        Assert.That(textTrail.Rows[0].Get<long>("c"), Is.EqualTo((long)pocoTrail));

        var pocoWalk = await db.From<Person>().Where(person => person.Name == "Alice").Out<Knows, Person>(1, 4, PathMode.Walk).CountAsync();
        var textWalk = await db.QueryAsync("MATCH (a:Person {name: 'Alice'})-[:KNOWS*1..4 WALK]->(z:Person) RETURN count(*) AS c");
        Assert.That(textWalk.Rows[0].Get<long>("c"), Is.EqualTo((long)pocoWalk));
        Assert.That(textWalk.Rows[0].Get<long>("c"), Is.GreaterThan(textTrail.Rows[0].Get<long>("c")));

        var pocoDistinctAges = await db.From<Person>().Where(person => person.Age != null).Select(person => person.Age).Distinct().CountAsync();
        var textDistinctAges = await db.QueryAsync("MATCH (p:Person) RETURN count(DISTINCT p.age) AS c");
        Assert.That(textDistinctAges.Rows[0].Get<long>("c"), Is.EqualTo((long)pocoDistinctAges));

        var textShortest = await db.QueryAsync(
            "MATCH ANY SHORTEST p = (a:Person {name: 'Alice'})-[:KNOWS*]->(b:Person {name: 'Carol'}) RETURN path_length(p) AS len");
        var pocoShortest = await db.ShortestPathAsync<Person, Knows>(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("33333333-3333-3333-3333-333333333333"),
            maxHops: 4);
        Assert.That(textShortest.Rows[0].Get<long>("len"), Is.EqualTo(pocoShortest.Path!.Length));
    }

    [Test]
    public async Task UnsupportedTckFeaturesFailDeterministically()
    {
        await using var db = await QueryTextTests.CreateAsync();
        var unsupported = new[]
        {
            "MERGE (p:Person {name: 'X'}) RETURN p",
            "MATCH (p:Person) CALL db.labels() YIELD label RETURN label",
            "MATCH (p:Person) RETURN p UNION MATCH (p:Person) RETURN p",
            "MATCH (a:Person)-[:KNOWS*]->(b:Person) RETURN b"
        };
        foreach (var query in unsupported)
        {
            var failure = await Assert.CatchAsync<BraidException>(async () => await db.QueryAsync(query));
            Assert.That(failure, Is.Not.Null, query);
            Assert.That(failure!.Code, Does.StartWith("BRAID-"));
        }
    }
}
