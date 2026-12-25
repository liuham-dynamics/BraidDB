namespace BraidDB;

/// <summary>Durability guarantee for committed transactions.</summary>
public enum DurabilityMode
{
    /// <summary>Flush the WAL batch to disk before acknowledging committed transactions.</summary>
    Full = 0,

    /// <summary>Write the WAL batch without a per-commit flush; flush at checkpoint/close.</summary>
    Normal = 1,

    /// <summary>No flush guarantee; for tests, benchmarks, and disposable data only.</summary>
    None = 2
}

/// <summary>Immutable configuration for a <c>BraidDatabase</c> instance.</summary>
/// <remarks>
/// Tuned durable defaults: <see cref="DurabilityMode.Full"/>, up to 64 transactions / 1 MiB / 1 ms per group-commit
/// batch, a 16 MiB WAL checkpoint threshold, and a 5000 ms busy timeout. Recovery work is bounded by the latest
/// snapshot plus the WAL since that checkpoint (threshold plus one in-flight batch/frame). Snapshot indexes and
/// drafts are copy-on-write persistent maps, so starting a write session clones a constant-size view and a
/// single-entity mutation does not copy or scan the whole graph. Checkpoints serialize a full snapshot and are
/// amortized over <see cref="CheckpointThresholdBytes"/>; for larger-than-memory storage see <c>BraidDB.Paged</c>.
/// </remarks>
public sealed class BraidOptions
{
    /// <summary>Gets the durability guarantee for committed transactions. Defaults to <see cref="DurabilityMode.Full"/>.</summary>
    /// <remarks>Full performs one flush-to-disk per group-commit batch; Normal flushes to the OS; None gives no crash-durability guarantee.</remarks>
    public DurabilityMode Durability { get; init; } = DurabilityMode.Full;

    /// <summary>Gets the maximum number of transactions in one WAL group-commit batch. Defaults to 64.</summary>
    /// <remarks>Also bounds the pending commit queue capacity before writers apply <see cref="BusyTimeoutMs"/> backpressure; values below 1 fail configuration validation with <c>BRAID-CONFIG-001</c>.</remarks>
    public int MaxBatchTxns { get; init; } = 64;

    /// <summary>Gets the maximum encoded WAL bytes in one group-commit batch. Defaults to 1 MiB.</summary>
    /// <remarks>A single frame larger than this cap still forms its own batch; values below 1 fail configuration validation with <c>BRAID-CONFIG-002</c>.</remarks>
    public int MaxBatchBytes { get; init; } = 1024 * 1024;

    /// <summary>Gets the group-commit batch window in milliseconds. Defaults to 1.</summary>
    /// <remarks>The background WAL writer waits at most this long (capped at 1000 ms) to collect concurrent commits into one flush; values below 1 fail configuration validation with <c>BRAID-CONFIG-003</c>.</remarks>
    public int MaxBatchDelayMs { get; init; } = 1;

    /// <summary>Gets the WAL size threshold in bytes that triggers a checkpoint. Defaults to 16 MiB.</summary>
    /// <remarks>Auto-checkpointing amortizes full-snapshot serialization over this WAL budget. Each checkpoint writes a new snapshot region in the main file and keeps both manifests mirrored.</remarks>
    public long CheckpointThresholdBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>Gets how long writers wait for a busy resource before failing, in milliseconds. Defaults to 5000.</summary>
    /// <remarks>Applies to a full WAL commit queue and commit acknowledgement timeout; failure raises <see cref="DatabaseBusyException"/>.</remarks>
    public int BusyTimeoutMs { get; init; } = 5000;

    /// <summary>Gets the maximum variable-length traversal depth allowed by the query engine. Defaults to 16.</summary>
    /// <remarks>Also bounds shortest-path expansion work; exceeding it fails closed with <see cref="QueryLimitException"/>.</remarks>
    public int MaxExpansionDepth { get; init; } = 16;

    /// <summary>Gets the time source used for timestamps, timeouts, and tests. Defaults to <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the optional compiled POCO mapping model for this database.</summary>
    public GraphModel? Model { get; init; }

    /// <summary>Gets optional at-rest encryption settings. When omitted, databases are stored unencrypted.</summary>
    public BraidEncryptionOptions? Encryption { get; init; }

    internal Internal.IBraidInstrumentation Instrumentation { get; init; } = Internal.BraidMetrics.Instance;

    internal bool CheckpointOnClose { get; init; } = true;

    internal void Validate()
    {
        if (MaxBatchTxns < 1)
            throw new BraidException("BRAID-CONFIG-001", $"MaxBatchTxns must be at least 1 (got {MaxBatchTxns}).");
        if (MaxBatchBytes < 1)
            throw new BraidException("BRAID-CONFIG-002", $"MaxBatchBytes must be at least 1 (got {MaxBatchBytes}).");
        if (MaxBatchDelayMs < 1)
            throw new BraidException("BRAID-CONFIG-003", $"MaxBatchDelayMs must be at least 1 (got {MaxBatchDelayMs}); use 1 ms for the smallest batching window.");
        if (CheckpointThresholdBytes < 1)
            throw new BraidException("BRAID-CONFIG-004", $"CheckpointThresholdBytes must be at least 1 (got {CheckpointThresholdBytes}).");
        if (BusyTimeoutMs < 1)
            throw new BraidException("BRAID-CONFIG-005", $"BusyTimeoutMs must be at least 1 (got {BusyTimeoutMs}).");
        if (MaxExpansionDepth < 1)
            throw new BraidException("BRAID-CONFIG-006", $"MaxExpansionDepth must be at least 1 (got {MaxExpansionDepth}).");
        if (TimeProvider is null)
            throw new BraidException("BRAID-CONFIG-007", "TimeProvider must not be null.");
        if (!Enum.IsDefined(Durability))
            throw new BraidException("BRAID-CONFIG-008", $"Durability value '{Durability}' is not supported.");
        Encryption?.Validate();
    }
}
