namespace BraidDB.Sample;

[GraphNode("Person", AdditionalLabels = new[] { "Entity" })]
public sealed class Person
{
    [GraphId]
    [GraphProperty("id")]
    public Guid Id { get; init; }

    [GraphProperty("name", Required = true, Indexed = true)]
    public string Name { get; init; } = string.Empty;

    [GraphProperty("age")]
    public int? Age { get; init; }

    [GraphProperty("tags")]
    public List<string> Tags { get; init; } = [];

    [GraphProperty("createdAt")]
    public DateTime CreatedAt { get; init; }
}

[GraphRelationship("KNOWS")]
public sealed class Knows : IRelationship<Person, Person>
{
    [GraphProperty("since")]
    public int? Since { get; init; }
}
