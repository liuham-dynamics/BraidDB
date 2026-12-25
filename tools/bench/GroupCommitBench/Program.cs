using System.Diagnostics;
using BraidDB;
using BraidDB.Internal;
using BraidDB.Internal.Storage;

// W4-style local group-commit measurement: sequential Full commits vs 32 concurrent writer threads through the
// DurableStore WAL commit queue (one fsync per collected batch).
const int sequentialTransactions = 200;
const int writerThreads = 32;
const int perWriter = 20;
var directory = Path.Combine(Path.GetTempPath(), "braid-groupcommit-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var sequential = Run(Path.Combine(directory, "sequential.braid"), sequentialTransactions, writerCount: 1);
    var parallel = Run(Path.Combine(directory, "parallel.braid"), writerThreads * perWriter, writerCount: writerThreads, perWriter: perWriter);
    Console.WriteLine($"Sequential: {sequential.Transactions} txns, {sequential.Batches} batches, {sequential.ElapsedMs:F1} ms, {sequential.Transactions / (sequential.ElapsedMs / 1000.0):F1} commits/s");
    Console.WriteLine($"Parallel({writerThreads}): {parallel.Transactions} txns, {parallel.Batches} batches, maxBatch={parallel.MaxBatch}, {parallel.ElapsedMs:F1} ms, {parallel.Transactions / (parallel.ElapsedMs / 1000.0):F1} commits/s");
    Console.WriteLine($"Scaling: {(parallel.Transactions / (parallel.ElapsedMs / 1000.0)) / (sequential.Transactions / (sequential.ElapsedMs / 1000.0)):F2}x");
    return 0;
}
finally
{
    try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

static Result Run(string path, int transactions, int writerCount, int? perWriter = null)
{
    var instrumentation = new Counter();
    var options = new BraidOptions
    {
        Durability = DurabilityMode.Full,
        MaxBatchTxns = 64,
        MaxBatchBytes = 1024 * 1024,
        MaxBatchDelayMs = 1,
        Instrumentation = instrumentation
    };
    var runtime = new ModelRuntime(null);
    var store = DurableStore.Open(FileStorageIo.Instance, path, options, runtime, new IdentifierAllocator(), readOnly: false).Store;
    var stopwatch = Stopwatch.StartNew();
    if (writerCount == 1)
    {
        for (var i = 0; i < transactions; i++) _ = store.AppendCommit(Array.Empty<WalRecord>());
    }
    else
    {
        var threads = new Thread[writerCount];
        var start = new Barrier(writerCount);
        var errors = new Exception?[writerCount];
        for (var index = 0; index < writerCount; index++)
        {
            var threadIndex = index;
            threads[index] = new Thread(() =>
            {
                try
                {
                    start.SignalAndWait();
                    for (var i = 0; i < (perWriter ?? 1); i++) _ = store.AppendCommit(Array.Empty<WalRecord>());
                }
                catch (Exception ex)
                {
                    errors[threadIndex] = ex;
                }
            });
            threads[index].Start();
        }

        foreach (var thread in threads) thread.Join();
        if (errors.Any(error => error is not null)) throw new AggregateException(errors.Where(error => error is not null)!);
    }

    stopwatch.Stop();
    store.DisposeAsync().AsTask().GetAwaiter().GetResult();
    return new Result(transactions, instrumentation.Batches, instrumentation.MaxBatch, stopwatch.Elapsed.TotalMilliseconds);
}

internal sealed class Counter : IBraidInstrumentation
{
    private int _batches;
    private int _maxBatch;

    public int Batches => Volatile.Read(ref _batches);
    public int MaxBatch => Volatile.Read(ref _maxBatch);

    public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration)
    {
        Interlocked.Increment(ref _batches);
        int current;
        while (transactionCount > (current = Volatile.Read(ref _maxBatch)) && Interlocked.CompareExchange(ref _maxBatch, transactionCount, current) != current) { }
    }

    public void OnCheckpoint(long lsn, long snapshotBytes, TimeSpan duration) { }
    public void OnRecovery(long lsn, int replayedTransactions, TimeSpan duration) { }
}

internal sealed record Result(int Transactions, int Batches, int MaxBatch, double ElapsedMs);
