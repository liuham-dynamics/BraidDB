using System.Collections.ObjectModel;

namespace BraidDB;

/// <summary>Result of <see cref="BraidDatabase.CheckAsync"/>: structural integrity and summary counts.</summary>
public sealed class DatabaseCheckReport
{
    internal DatabaseCheckReport(
        bool isHealthy,
        long checkpointLsn,
        long visibleLsn,
        int nodeCount,
        int relationshipCount,
        IReadOnlyList<string> issues)
    {
        IsHealthy = isHealthy;
        CheckpointLsn = checkpointLsn;
        VisibleLsn = visibleLsn;
        NodeCount = nodeCount;
        RelationshipCount = relationshipCount;
        Issues = issues.Count == 0
            ? ReadOnlyCollection<string>.Empty
            : new ReadOnlyCollection<string>([.. issues]);
    }

    /// <summary>Gets a value indicating whether header, manifest, snapshot, WAL chain, and catalog checks passed.</summary>
    public bool IsHealthy { get; }

    /// <summary>Gets the checkpoint LSN stored in the active manifest.</summary>
    public long CheckpointLsn { get; }

    /// <summary>Gets the visible LSN after replaying valid WAL frames (or the checkpoint LSN when no newer frames exist).</summary>
    public long VisibleLsn { get; }

    /// <summary>Gets the recovered node count.</summary>
    public int NodeCount { get; }

    /// <summary>Gets the recovered relationship count.</summary>
    public int RelationshipCount { get; }

    /// <summary>Gets read-only integrity issue descriptions (empty when healthy).</summary>
    public IReadOnlyList<string> Issues { get; }
}
