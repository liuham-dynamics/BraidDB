using System.Collections.Concurrent;
using BraidDB.Internal;
using BraidDB.Internal.Storage;
using BraidDB.Tests.Infrastructure;
using NUnit.Framework;

namespace BraidDB.Tests;

/// <summary>Concurrency/reclamation stress and starvation policy tests.</summary>
public sealed class Phase7StressTests
{
    private static BraidOptions Options(long threshold = 16L * 1024 * 1024, bool checkpointOnClose = true, IBraidInstrumentation? instrumentation = null)
        => new()
        {
            Model = Phase3TestModel.CreateModel(),
            Durability = DurabilityMode.Normal,
            CheckpointThresholdBytes = threshold,
            MaxBatchTxns = 32,
            MaxBatchDelayMs = 1,
            CheckpointOnClose = checkpointOnClose,
            Instrumentation = instrumentation ?? BraidMetrics.Instance
        };

    [Test]
    public async Task CheckpointMakesProgressUnderContinuousWriterLoadAndWalStaysBounded()
    {
        using var directory = new TempDirectory("p7-starvation");
        var path = directory.Combine("busy.braid");
        const long threshold = 2048;
        var instrumentation = new StressInstrumentation();
        await using (var db = await BraidDatabase.OpenAsync(path, Options(threshold, checkpointOnClose: false, instrumentation)))
        {
            var errors = new ConcurrentBag<Exception>();
            using var stop = new CancellationTokenSource();
            var writer = Task.Run(async () =>
            {
                try
                {
                    for (var i = 0; i < 120; i++)
                    {
                        await using var tx = await db.BeginWriteAsync(stop.Token);
                        await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Busy" + i));
                        await tx.CommitAsync(stop.Token);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
                finally
                {
                    stop.Cancel();
                }
            });

            var checkpointer = Task.Run(async () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await db.CheckpointAsync(stop.Token);
                        await Task.Yield();
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            });

            var all = Task.WhenAll(writer, checkpointer);
            await all.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(all.IsCompletedSuccessfully, Is.True, "writer/checkpoint task timed out (possible starvation/deadlock)");
            Assert.That(errors, Is.Empty, string.Join("; ", errors.Select(error => error.Message)));
            Assert.That(instrumentation.Checkpoints, Is.GreaterThanOrEqualTo(2), "explicit/background checkpoints must make progress under writer load");
            Assert.That(db.VisibleVersion, Is.EqualTo(120));
            Assert.That((await db.CheckAsync()).IsHealthy, Is.True);

            // Background threshold checkpoints should keep the WAL bounded even with continuous writes.
            var walBytes = new FileInfo(path + "-wal").Length;
            Assert.That(walBytes, Is.LessThan(threshold + (1024 * 1024)), $"WAL grew unexpectedly to {walBytes} bytes");
            await db.CheckpointAsync();
            Assert.That(new FileInfo(path + "-wal").Length, Is.EqualTo(StorageFormat.WalHeaderSize));
        }

        await using var reopened = await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Model = Phase3TestModel.CreateModel() });
        Assert.That(await reopened.From<Person>().CountAsync(), Is.EqualTo(120));
        Assert.That(reopened.VisibleVersion, Is.EqualTo(120));
    }

    [Test]
    public async Task ManyReadersWriterAndCheckpointStressKeepSnapshotsIsolatedAndRecoverCleanly()
    {
        using var directory = new TempDirectory("p7-stress");
        var path = directory.Combine("stress.braid");
        const int commits = 60;
        var options = Options(threshold: 4096, checkpointOnClose: false);
        await using (var db = await BraidDatabase.OpenAsync(path, options))
        {
            using var stop = new CancellationTokenSource();
            var errors = new ConcurrentBag<Exception>();
            var readers = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
            {
                try
                {
                    var iterations = 0;
                    while (!stop.IsCancellationRequested)
                    {
                        await using var read = await db.BeginReadAsync();
                        var count = await read.From<Person>().CountAsync();
                        if (count != read.VisibleVersion)
                            throw new InvalidOperationException($"reader {index} snapshot mismatch: count={count} version={read.VisibleVersion}");
                        iterations++;
                        if ((iterations & 7) == 0) await Task.Yield();
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            })).ToArray();

            var checkpointer = Task.Run(async () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await db.CheckpointAsync();
                        await Task.Delay(2);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            });

            for (var i = 0; i < commits; i++)
            {
                await using var tx = await db.BeginWriteAsync();
                await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Stress" + i));
                await tx.CommitAsync();
                if ((i % 10) == 0) await Task.Delay(2);
            }

            stop.Cancel();
            var workers = Task.WhenAll(readers.Append(checkpointer));
            await workers.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(workers.IsCompletedSuccessfully, Is.True);
            Assert.That(errors, Is.Empty, string.Join("; ", errors.Select(error => error.Message)));
            Assert.That(db.VisibleVersion, Is.EqualTo(commits));
            await db.CheckpointAsync();
            var check = await db.CheckAsync();
            Assert.That(check.IsHealthy, Is.True, string.Join("; ", check.Issues));
            Assert.That(check.NodeCount, Is.EqualTo(commits));
            Assert.That(new FileInfo(path + "-wal").Length, Is.EqualTo(StorageFormat.WalHeaderSize));
        }

        await using var reopened = await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Model = Phase3TestModel.CreateModel() });
        Assert.That(reopened.VisibleVersion, Is.EqualTo(commits));
        Assert.That(await reopened.From<Person>().CountAsync(), Is.EqualTo(commits));
    }

    [Test]
    public async Task ReadOnlyOpenersShareLockButConflictWithWriterOwner()
    {
        using var directory = new TempDirectory("p7-locks");
        var path = directory.Combine("shared.braid");
        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Seed"));
            await tx.CommitAsync();
        }

        var first = await BraidDatabase.OpenReadOnlyAsync(path, Options());
        var second = await BraidDatabase.OpenReadOnlyAsync(path, Options());
        try
        {
            Assert.That(first.VisibleVersion, Is.EqualTo(1));
            Assert.That(second.VisibleVersion, Is.EqualTo(1));
            var conflict = await Assert.ThrowsAsync<DatabaseInUseException>(async () => await BraidDatabase.OpenAsync(path, Options()));
            Assert.That(conflict!.Code, Is.EqualTo("BRAID-IO-001"));
        }
        finally
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
        }

        await using var owner = await BraidDatabase.OpenAsync(path, Options());
        var readWhileWriter = await Assert.ThrowsAsync<DatabaseInUseException>(async () => await BraidDatabase.OpenReadOnlyAsync(path, Options()));
        Assert.That(readWhileWriter!.Code, Is.EqualTo("BRAID-IO-001"));
    }

    private sealed class StressInstrumentation : IBraidInstrumentation
    {
        private int _checkpoints;
        public int Checkpoints => Volatile.Read(ref _checkpoints);
        public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration) { }
        public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration, TimeSpan queueWait) { }
        public void OnCheckpoint(long lsn, long snapshotBytes, TimeSpan duration) => Interlocked.Increment(ref _checkpoints);
        public void OnRecovery(long lsn, int replayedTransactions, TimeSpan duration) { }
    }
}
