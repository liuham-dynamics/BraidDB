using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using BraidDB.Internal;
using BraidDB.Internal.Storage;
using BraidDB.Mapping;
using BraidDB.Tests.Infrastructure;
using NUnit.Framework;

namespace BraidDB.Tests;

/// <summary>
/// Audit regression tests: options validation, clean-close and background checkpoints, passive diagnostics,
/// serialised staging with pending overlay/group commit, and concurrent reader/writer/checkpoint isolation.
/// </summary>
public sealed class Phase06AuditTests
{
    private static BraidOptions Options(
        DurabilityMode durability = DurabilityMode.Full,
        long checkpointThreshold = 16L * 1024 * 1024,
        int maxBatchTxns = 64,
        int maxBatchDelayMs = 1,
        bool checkpointOnClose = true,
        IBraidInstrumentation? instrumentation = null)
        => new()
        {
            Model = Phase3TestModel.CreateModel(),
            Durability = durability,
            CheckpointThresholdBytes = checkpointThreshold,
            MaxBatchTxns = maxBatchTxns,
            MaxBatchDelayMs = maxBatchDelayMs,
            CheckpointOnClose = checkpointOnClose,
            Instrumentation = instrumentation ?? BraidMetrics.Instance
        };

    [Test]
    public void ShippedProjectsEnablePublicApiAnalyzerBaseline()
    {
        var root = RepositoryPaths.FindRoot();
        foreach (var projectName in new[] { "BraidDB", "BraidDB.Query", "BraidDB.Cli", "BraidDB.Legacy.SliccDb" })
        {
            var directory = Path.Combine(root, "src", projectName);
            var project = File.ReadAllText(Path.Combine(directory, projectName + ".csproj"));
            Assert.That(project, Does.Contain("Microsoft.CodeAnalysis.PublicApiAnalyzers"), projectName);
            Assert.That(project, Does.Contain("PublicAPI.Shipped.txt"), projectName);
            Assert.That(project, Does.Contain("PublicAPI.Unshipped.txt"), projectName);
            Assert.That(File.Exists(Path.Combine(directory, "PublicAPI.Shipped.txt")), Is.True, projectName);
            Assert.That(File.Exists(Path.Combine(directory, "PublicAPI.Unshipped.txt")), Is.True, projectName);
        }

        var queryBaseline = File.ReadAllText(Path.Combine(root, "src", "BraidDB.Query", "PublicAPI.Unshipped.txt"));
        Assert.That(queryBaseline, Does.Contain("BraidDB.Query.QueryExecutionOptions.MaxIntermediateRows.get"));
        Assert.That(queryBaseline, Does.Contain("BraidDB.Query.BraidQueryExtensions.QueryAsync<TResult>"));
    }

    [Test]
    public void BraidOptionsValidationRejectsInvalidValuesWithStableConfigCodes()
    {
        var cases = new (BraidOptions Options, string Code)[]
        {
            (new BraidOptions { MaxBatchTxns = 0 }, "BRAID-CONFIG-001"),
            (new BraidOptions { MaxBatchBytes = 0 }, "BRAID-CONFIG-002"),
            (new BraidOptions { MaxBatchDelayMs = 0 }, "BRAID-CONFIG-003"),
            (new BraidOptions { CheckpointThresholdBytes = 0 }, "BRAID-CONFIG-004"),
            (new BraidOptions { BusyTimeoutMs = 0 }, "BRAID-CONFIG-005"),
            (new BraidOptions { MaxExpansionDepth = 0 }, "BRAID-CONFIG-006"),
            (new BraidOptions { TimeProvider = null! }, "BRAID-CONFIG-007"),
            (new BraidOptions { Durability = (DurabilityMode)99 }, "BRAID-CONFIG-008")
        };
        foreach (var (options, code) in cases)
        {
            var inMemory = Assert.Throws<BraidException>(() => BraidDatabase.CreateInMemoryAsync(options).AsTask().GetAwaiter().GetResult());
            Assert.That(inMemory!.Code, Is.EqualTo(code), code);
        }

        using var directory = new TempDirectory("options");
        var path = directory.Combine("invalid.braid");
        var persistent = Assert.Throws<BraidException>(() =>
            BraidDatabase.OpenAsync(path, new BraidOptions { Model = Phase3TestModel.CreateModel(), MaxBatchDelayMs = 0 }).AsTask().GetAwaiter().GetResult());
        Assert.That(persistent!.Code, Is.EqualTo("BRAID-CONFIG-003"));
        Assert.That(File.Exists(path), Is.False);
    }

    [Test]
    public async Task CleanCloseCheckpointsWalAndNormalModeFlushesAtClose()
    {
        using var directory = new TempDirectory("clean-close");
        var path = directory.Combine("normal.braid");
        var instrumentation = new RecordingInstrumentation();
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice", 30);
        await using (var db = await BraidDatabase.OpenAsync(path, Options(DurabilityMode.Normal, instrumentation: instrumentation)))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(alice);
            await tx.CommitAsync();
            Assert.That(new FileInfo(path + "-wal").Length, Is.GreaterThan(StorageFormat.WalHeaderSize));
        }

        Assert.That(new FileInfo(path + "-wal").Length, Is.EqualTo(StorageFormat.WalHeaderSize));
        Assert.That(instrumentation.Checkpoints, Is.GreaterThanOrEqualTo(1));
        await using (var reopened = await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Model = Phase3TestModel.CreateModel() }))
        {
            Assert.That((await reopened.GetAsync<Person>(alice.Id))!.Name, Is.EqualTo("Alice"));
            Assert.That(reopened.VisibleVersion, Is.EqualTo(1));
        }

        // Internal opt-out is useful for crash simulations; Normal mode still flushes the WAL handle at close.
        var retainedPath = directory.Combine("retained.braid");
        var bob = Phase3TestModel.P(Guid.NewGuid(), "Bob", 31);
        await using (var db = await BraidDatabase.OpenAsync(retainedPath, Options(DurabilityMode.Normal, checkpointOnClose: false)))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(bob);
            await tx.CommitAsync();
        }

        Assert.That(new FileInfo(retainedPath + "-wal").Length, Is.GreaterThan(StorageFormat.WalHeaderSize));
        await using (var recovered = await BraidDatabase.OpenAsync(retainedPath, Options(checkpointOnClose: false)))
        {
            Assert.That((await recovered.GetAsync<Person>(bob.Id))!.Name, Is.EqualTo("Bob"));
            Assert.That(recovered.VisibleVersion, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task BackgroundCheckpointRunsAfterThresholdWhileDatabaseRemainsOpen()
    {
        using var directory = new TempDirectory("background-checkpoint");
        var path = directory.Combine("bg.braid");
        var instrumentation = new RecordingInstrumentation();
        var options = Options(checkpointThreshold: 64, checkpointOnClose: false, instrumentation: instrumentation);
        await using (var db = await BraidDatabase.OpenAsync(path, options))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Auto"));
            await tx.CommitAsync();
            var deadline = Environment.TickCount64 + 5000;
            while (instrumentation.Checkpoints == 0 && Environment.TickCount64 < deadline)
                await Task.Delay(10);
            Assert.That(instrumentation.Checkpoints, Is.GreaterThanOrEqualTo(1));
            Assert.That(new FileInfo(path + "-wal").Length, Is.EqualTo(StorageFormat.WalHeaderSize));
            Assert.That((await db.CheckAsync()).IsHealthy, Is.True);
        }

        await using (var reopened = await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Model = Phase3TestModel.CreateModel() }))
        {
            Assert.That(await reopened.From<Person>().CountAsync(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task DefaultMetricsAndEventSourceExposeDiagnosticsOnlyToAttachedListeners()
    {
        var measurements = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "BraidDB") listener.EnableMeasurementEvents(instrument);
        };
        void Record(string name) => measurements.AddOrUpdate(name, 1, (_, count) => count + 1);
        meterListener.SetMeasurementEventCallback<long>((instrument, _, _, _) => Record(instrument.Name));
        meterListener.SetMeasurementEventCallback<int>((instrument, _, _, _) => Record(instrument.Name));
        meterListener.SetMeasurementEventCallback<double>((instrument, _, _, _) => Record(instrument.Name));
        meterListener.Start();

        var events = new ConcurrentBag<(string Name, int Id)>();
        using var eventListener = new BraidEventListener(events);

        using var directory = new TempDirectory("metrics");
        var path = directory.Combine("metrics.braid");
        await using (var db = await BraidDatabase.OpenAsync(path, new BraidOptions { Model = Phase3TestModel.CreateModel() }))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Metrics"));
            await tx.CommitAsync();
            await db.CheckpointAsync();
        }

        // Reopen an existing database so startup recovery also emits a passive diagnostic event.
        await using (var reopened = await BraidDatabase.OpenAsync(path, new BraidOptions { Model = Phase3TestModel.CreateModel() }))
        {
            Assert.That(reopened.VisibleVersion, Is.EqualTo(1));
        }

        Assert.That(measurements.Keys, Does.Contain("braiddb.commit.transactions"));
        Assert.That(measurements.Keys, Does.Contain("braiddb.commit.batches"));
        Assert.That(measurements.Keys, Does.Contain("braiddb.commit.queue_wait"));
        Assert.That(measurements.Keys, Does.Contain("braiddb.commit.flush_duration"));
        Assert.That(measurements.Keys, Does.Contain("braiddb.checkpoint.duration"));
        Assert.That(events.Select(item => item.Id), Does.Contain(1)); // CommitBatch
        Assert.That(events.Select(item => item.Id), Does.Contain(2)); // Checkpoint
        Assert.That(events.Select(item => item.Id), Does.Contain(3)); // Recovery on open
    }

    [Test]
    public async Task PendingStagedWritersAreVisibleToNextWriterNotReadersAndGroupCommit()
    {
        using var directory = new TempDirectory("pending-overlay");
        var path = directory.Combine("overlay.braid");
        var instrumentation = new RecordingInstrumentation();
        var options = Options(DurabilityMode.Normal, maxBatchTxns: 8, maxBatchDelayMs: 400, instrumentation: instrumentation);
        await using var db = await BraidDatabase.OpenAsync(path, options);
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice", 30);
        var bob = Phase3TestModel.P(Guid.NewGuid(), "Bob", 31);

        var tx1 = await db.BeginWriteAsync();
        await tx1.AddAsync(alice);
        var commit1 = tx1.CommitAsync().AsTask(); // stages and enqueues, then releases the writer ticket
        await using (var tx2 = await db.BeginWriteAsync())
        {
            Assert.That(await tx2.GetAsync<Person>(alice.Id), Is.Not.Null); // next writer sees staged-but-not-durable head
            Assert.That(await db.GetAsync<Person>(alice.Id), Is.Null); // readers never see pending data
            await using var reader = await db.BeginReadAsync();
            Assert.That(await reader.GetAsync<Person>(alice.Id), Is.Null);
            Assert.That(db.VisibleVersion, Is.EqualTo(0));

            await tx2.AddAsync(bob);
            var commit2 = tx2.CommitAsync().AsTask();
            await Task.WhenAll(commit1, commit2);
        }

        await tx1.DisposeAsync();
        Assert.That(db.VisibleVersion, Is.EqualTo(2));
        Assert.That(await db.GetAsync<Person>(alice.Id), Is.Not.Null);
        Assert.That(await db.GetAsync<Person>(bob.Id), Is.Not.Null);
        Assert.That(instrumentation.MaxBatchTransactions, Is.GreaterThanOrEqualTo(2), "concurrent API commits should share one WAL group-commit batch");
        Assert.That(instrumentation.QueueWaitSamples, Is.GreaterThan(0));
    }

    [Test]
    public async Task CancellingQueuedCommitRollsBackStagedHeadUnlessASuccessorAlreadyStarted()
    {
        using var directory = new TempDirectory("pending-cancel");
        var path = directory.Combine("cancel.braid");
        var options = Options(DurabilityMode.Normal, maxBatchDelayMs: 350);
        await using var db = await BraidDatabase.OpenAsync(path, options);
        var ghost = Phase3TestModel.P(Guid.NewGuid(), "Ghost");

        var tx1 = await db.BeginWriteAsync();
        await tx1.AddAsync(ghost);
        using (var cts = new CancellationTokenSource())
        {
            var commit1 = tx1.CommitAsync(cts.Token).AsTask();
            cts.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await commit1);
        }

        await tx1.DisposeAsync();
        Assert.That(db.VisibleVersion, Is.EqualTo(0));
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice");
        await using (var tx2 = await db.BeginWriteAsync())
        {
            Assert.That(await tx2.GetAsync<Person>(ghost.Id), Is.Null);
            await tx2.AddAsync(alice);
            await tx2.CommitAsync();
        }

        Assert.That(db.VisibleVersion, Is.EqualTo(1));

        var bob = Phase3TestModel.P(Guid.NewGuid(), "Bob");
        var carol = Phase3TestModel.P(Guid.NewGuid(), "Carol");
        var tx3 = await db.BeginWriteAsync();
        await tx3.AddAsync(bob);
        using var dependentCts = new CancellationTokenSource();
        var commit3 = tx3.CommitAsync(dependentCts.Token).AsTask();
        var tx4 = await db.BeginWriteAsync(); // depends on the pending staged head
        Assert.That(await tx4.GetAsync<Person>(bob.Id), Is.Not.Null);
        await tx4.AddAsync(carol);
        var commit4 = tx4.CommitAsync().AsTask();
        dependentCts.Cancel();
        await Task.WhenAll(commit3, commit4);
        await tx3.DisposeAsync();
        await tx4.DisposeAsync();

        Assert.That(db.VisibleVersion, Is.EqualTo(3));
        Assert.That(await db.GetAsync<Person>(bob.Id), Is.Not.Null);
        Assert.That(await db.GetAsync<Person>(carol.Id), Is.Not.Null);
    }

    [Test]
    public async Task CheckpointDrainsInFlightCommitsAndConcurrentReadersStayIsolated()
    {
        using var directory = new TempDirectory("concurrent-checkpoint");
        var path = directory.Combine("concurrent.braid");
        var options = Options(DurabilityMode.Full, maxBatchDelayMs: 100, checkpointOnClose: false);
        await using (var db = await BraidDatabase.OpenAsync(path, options))
        {
            var tx = await db.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Initial"));
            var commit = tx.CommitAsync().AsTask();
            var checkpoint = db.CheckpointAsync().AsTask(); // must wait for in-flight commit/publication before snapshot
            await Task.WhenAll(commit, checkpoint);
            await tx.DisposeAsync();
            Assert.That(db.VisibleVersion, Is.EqualTo(1));
            Assert.That(new FileInfo(path + "-wal").Length, Is.EqualTo(StorageFormat.WalHeaderSize));
        }

        await using (var db = await BraidDatabase.OpenAsync(path, options))
        {
            const int totalCommits = 18;
            using var stop = new CancellationTokenSource();
            var errors = new ConcurrentBag<Exception>();
            var readers = Enumerable.Range(0, 3).Select(readerIndex => Task.Run(async () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await using var read = await db.BeginReadAsync();
                        var count = await read.From<Person>().CountAsync();
                        if (count != read.VisibleVersion)
                            throw new InvalidOperationException($"snapshot mismatch: count {count} vs version {read.VisibleVersion}");
                        await Task.Yield();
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
                        await Task.Delay(5);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            });

            for (var i = 0; i < totalCommits; i++)
            {
                await using var tx = await db.BeginWriteAsync();
                await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Concurrent" + i));
                await tx.CommitAsync();
            }

            stop.Cancel();
            await Task.WhenAll(readers.Append(checkpointer));
            Assert.That(errors, Is.Empty, string.Join("; ", errors.Select(error => error.Message)));
            Assert.That(db.VisibleVersion, Is.EqualTo(totalCommits + 1));
            Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(totalCommits + 1));
            var finalCheckpoint = db.CheckpointAsync().AsTask();
            await finalCheckpoint;
            Assert.That((await db.CheckAsync()).IsHealthy, Is.True);
        }
    }

    private sealed class RecordingInstrumentation : IBraidInstrumentation
    {
        private int _checkpoints;
        public int Checkpoints => Volatile.Read(ref _checkpoints);
        public int MaxBatchTransactions { get; private set; }
        public int QueueWaitSamples { get; private set; }

        public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration)
            => OnCommitBatch(transactionCount, encodedBytes, flushDuration, TimeSpan.Zero);

        public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration, TimeSpan queueWait)
        {
            lock (this)
            {
                MaxBatchTransactions = Math.Max(MaxBatchTransactions, transactionCount);
                if (queueWait >= TimeSpan.Zero) QueueWaitSamples++;
            }
        }

        public void OnCheckpoint(long lsn, long snapshotBytes, TimeSpan duration) => Interlocked.Increment(ref _checkpoints);
        public void OnRecovery(long lsn, int replayedTransactions, TimeSpan duration) { }
    }

    private sealed class BraidEventListener(ConcurrentBag<(string Name, int Id)> events) : EventListener
    {
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "BraidDB")
                EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            events.Add((eventData.EventName ?? eventData.EventId.ToString(System.Globalization.CultureInfo.InvariantCulture), eventData.EventId));
        }
    }
}
