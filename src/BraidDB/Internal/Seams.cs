using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BraidDB.Internal;

/// <summary>Handle for sequential writes with an explicit durability barrier.</summary>
internal interface IWriteHandle : IDisposable
{
    void Write(ReadOnlySpan<byte> data);
    void Flush(bool flushToDisk);
}

/// <summary>Filesystem seam used by the storage engine and replaced by deterministic fakes in tests.</summary>
internal interface IStorageIo
{
    bool FileExists(string path);
    byte[] ReadAllBytes(string path);
    byte[] ReadRange(string path, long offset, int count);
    long GetFileLength(string path);
    IWriteHandle OpenWrite(string path, bool append);
    void WriteAt(string path, long offset, ReadOnlySpan<byte> data, bool flushToDisk);
    void MoveReplace(string source, string destination);
    void Truncate(string path, long length);
    void Delete(string path);
}

/// <summary>Storage-engine seam implemented by the durable storage engine.</summary>
internal interface IStorageEngine : IAsyncDisposable
{
    long VisibleLsn { get; }
    Task CheckpointAsync(CancellationToken cancellationToken = default);
}

/// <summary>Randomness seam for deterministic tests of ID/order-dependent code.</summary>
internal interface IRandomSource
{
    long NextInt64(long maxExclusive);
}

internal sealed class CryptoRandomSource : IRandomSource
{
    public long NextInt64(long maxExclusive)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxExclusive);
        if (maxExclusive == 1) return 0;

        var range = (ulong)maxExclusive;
        var limit = ulong.MaxValue - (ulong.MaxValue % range);
        Span<byte> bytes = stackalloc byte[8];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            var value = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            if (value < limit) return (long)(value % range);
        }
    }
}

/// <summary>Structured diagnostics hook for commit/checkpoint/recovery events; no telemetry is emitted by default.</summary>
internal interface IBraidInstrumentation
{
    void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration);
    void OnCheckpoint(long lsn, long snapshotBytes, TimeSpan duration);
    void OnRecovery(long lsn, int replayedTransactions, TimeSpan duration);
    void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration, TimeSpan queueWait)
        => OnCommitBatch(transactionCount, encodedBytes, flushDuration);
}

internal sealed class NullBraidInstrumentation : IBraidInstrumentation
{
    public static NullBraidInstrumentation Instance { get; } = new();

    private NullBraidInstrumentation()
    {
    }

    public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration)
    {
    }

    public void OnCheckpoint(long lsn, long snapshotBytes, TimeSpan duration)
    {
    }

    public void OnRecovery(long lsn, int replayedTransactions, TimeSpan duration)
    {
    }
}

/// <summary>
/// Default passive diagnostics: records <see cref="System.Diagnostics.Metrics.Meter"/> instruments and EventSource events.
/// No telemetry leaves the process unless a listener is attached; no third-party dependency or logging provider is used.
/// </summary>
internal sealed class BraidMetrics : IBraidInstrumentation
{
    public static BraidMetrics Instance { get; } = new();

    private static readonly System.Diagnostics.Metrics.Meter Meter = new("BraidDB", "1.0");
    private static readonly System.Diagnostics.Metrics.Counter<long> CommitTransactions = Meter.CreateCounter<long>("braiddb.commit.transactions", "transactions", "Acknowledged committed transactions");
    private static readonly System.Diagnostics.Metrics.Counter<long> CommitBatches = Meter.CreateCounter<long>("braiddb.commit.batches", "batches", "WAL commit batches written/flushed");
    private static readonly System.Diagnostics.Metrics.Histogram<int> CommitBatchSize = Meter.CreateHistogram<int>("braiddb.commit.batch_size", "transactions", "Transactions per WAL commit batch");
    private static readonly System.Diagnostics.Metrics.Histogram<int> CommitBatchBytes = Meter.CreateHistogram<int>("braiddb.commit.wal_bytes", "bytes", "Encoded WAL bytes per commit batch");
    private static readonly System.Diagnostics.Metrics.Histogram<double> CommitFlushSeconds = Meter.CreateHistogram<double>("braiddb.commit.flush_duration", "s", "Commit batch write/flush duration");
    private static readonly System.Diagnostics.Metrics.Histogram<double> CommitQueueWaitSeconds = Meter.CreateHistogram<double>("braiddb.commit.queue_wait", "s", "Time from enqueue to WAL writer batch start");
    private static readonly System.Diagnostics.Metrics.Histogram<double> CheckpointSeconds = Meter.CreateHistogram<double>("braiddb.checkpoint.duration", "s", "Checkpoint pause duration");
    private static readonly System.Diagnostics.Metrics.Histogram<long> CheckpointBytes = Meter.CreateHistogram<long>("braiddb.checkpoint.bytes", "bytes", "Snapshot bytes written by a checkpoint");
    private static readonly System.Diagnostics.Metrics.Histogram<double> RecoverySeconds = Meter.CreateHistogram<double>("braiddb.recovery.duration", "s", "Open/recovery duration");
    private static readonly System.Diagnostics.Metrics.Counter<long> RecoveryTransactions = Meter.CreateCounter<long>("braiddb.recovery.transactions", "transactions", "WAL transactions replayed during recovery");
    private static readonly BraidDbEventSource Events = new();

    private BraidMetrics()
    {
    }

    public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration)
        => OnCommitBatch(transactionCount, encodedBytes, flushDuration, TimeSpan.Zero);

    public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration, TimeSpan queueWait)
    {
        CommitBatches.Add(1);
        CommitTransactions.Add(transactionCount);
        CommitBatchSize.Record(transactionCount);
        CommitBatchBytes.Record(encodedBytes);
        CommitFlushSeconds.Record(flushDuration.TotalSeconds);
        CommitQueueWaitSeconds.Record(queueWait.TotalSeconds);
        Events.CommitBatch(transactionCount, encodedBytes, flushDuration.Ticks, queueWait.Ticks);
    }

    public void OnCheckpoint(long lsn, long snapshotBytes, TimeSpan duration)
    {
        CheckpointSeconds.Record(duration.TotalSeconds);
        CheckpointBytes.Record(snapshotBytes);
        Events.Checkpoint(lsn, snapshotBytes, duration.Ticks);
    }

    public void OnRecovery(long lsn, int replayedTransactions, TimeSpan duration)
    {
        RecoverySeconds.Record(duration.TotalSeconds);
        RecoveryTransactions.Add(replayedTransactions);
        Events.Recovery(lsn, replayedTransactions, duration.Ticks);
    }

    [System.Diagnostics.Tracing.EventSource(Name = "BraidDB")]
    private sealed class BraidDbEventSource : System.Diagnostics.Tracing.EventSource
    {
        [System.Diagnostics.Tracing.Event(1, Level = System.Diagnostics.Tracing.EventLevel.Informational)]
        public void CommitBatch(int transactionCount, int encodedBytes, long flushDurationTicks, long queueWaitTicks)
            => WriteEvent(1, transactionCount, encodedBytes, flushDurationTicks, queueWaitTicks);

        [System.Diagnostics.Tracing.Event(2, Level = System.Diagnostics.Tracing.EventLevel.Informational)]
        public void Checkpoint(long lsn, long snapshotBytes, long durationTicks)
            => WriteEvent(2, lsn, snapshotBytes, durationTicks);

        [System.Diagnostics.Tracing.Event(3, Level = System.Diagnostics.Tracing.EventLevel.Informational)]
        public void Recovery(long lsn, int replayedTransactions, long durationTicks)
            => WriteEvent(3, lsn, replayedTransactions, durationTicks);
    }
}

