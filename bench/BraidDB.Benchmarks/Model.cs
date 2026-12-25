namespace BraidDB.Benchmarks;

[GraphNode("BenchPerson")]
public sealed class BenchPerson
{
    [GraphId]
    [GraphProperty("id")]
    public Guid Id { get; init; }

    [GraphProperty("name", Required = true, Indexed = true)]
    public string Name { get; init; } = string.Empty;

    [GraphProperty("age", Indexed = true)]
    public int? Age { get; init; }
}

[GraphRelationship("BENCH_KNOWS")]
public sealed class BenchKnows : IRelationship<BenchPerson, BenchPerson>
{
    [GraphProperty("since")]
    public int? Since { get; init; }
}
