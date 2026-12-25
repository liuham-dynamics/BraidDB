namespace BraidDB.Tests.Infrastructure;

/// <summary>Deterministic time source for tests; starts at a fixed UTC instant and advances only when told.</summary>
public sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    private DateTimeOffset _utcNow = utcNow;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan by) => _utcNow = _utcNow.Add(by);
}
