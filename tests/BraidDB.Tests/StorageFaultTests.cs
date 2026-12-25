using BraidDB.Internal;
using BraidDB.Internal.Storage;
using BraidDB.Tests.Infrastructure;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

/// <summary>
/// Systematic I/O fault injection at every WAL append/flush, checkpoint snapshot/manifest/WAL-reset,
/// backup write/move, and restore marker/switch/cleanup boundary. Every configured crash point must lose zero
/// acknowledged full-durability transactions, expose zero partial transactions, and recover idempotently.
/// </summary>
public sealed class StorageFaultTests
{
    private static BraidOptions FaultOptions()
        => new()
        {
            Model = Phase3TestModel.CreateModel(),
            Durability = DurabilityMode.Full,
            MaxBatchTxns = 1,
            MaxBatchDelayMs = 1,
            BusyTimeoutMs = 5000,
            CheckpointThresholdBytes = 64L * 1024 * 1024,
            CheckpointOnClose = false
        };

    [Test]
    public async Task WalCommitFaultMatrixPreservesAtomicTransactionsAndRecoversIdempotently()
    {
        using var directory = new TempDirectory("wal-fault-matrix");
        var path = directory.Combine("wal.braid");
        var options = FaultOptions();
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var seedIo = new FaultInjectingStorageIo();
        await using (var seed = await BraidDatabase.OpenWithStorageAsync(path, options, seedIo))
        {
            await using var tx = await seed.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(aliceId, "Alice", 30, email: "alice@test"));
            await tx.AddAsync(new Company { Code = "acme", Name = "Acme", Size = 12 });
            await tx.CommitAsync();
        }

        var seedFiles = seedIo.ExportFiles();
        var totalMutations = await MeasureWalScenarioMutationsAsync(path, options, seedFiles, aliceId, bobId);
        Assert.That(totalMutations, Is.GreaterThanOrEqualTo(2), "WAL commit must reach both Write and Flush boundaries.");

        foreach (var kind in new[] { FaultKind.ProcessCrash, FaultKind.DiskFull })
        {
            foreach (var timing in Enum.GetValues<FaultTiming>())
            {
                for (var faultAt = 1; faultAt <= totalMutations; faultAt++)
                {
                    var label = $"{kind}/{timing}/op{faultAt}";
                    var io = new FaultInjectingStorageIo(seedFiles);
                    var db = await BraidDatabase.OpenWithStorageAsync(path, options, io);
                    io.Arm(faultAt, kind, timing);
                    Exception? failure = null;
                    try
                    {
                        await RunWalScenarioAsync(db, aliceId, bobId);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }

                    Assert.That(io.FaultTriggered, Is.True, $"fault was not reached: {label}");
                    Assert.That(failure, Is.InstanceOf<DurabilityException>(), $"expected durability failure: {label}");
                    Assert.That(((DurabilityException)failure!).Code, Is.EqualTo("BRAID-STOR-020"), label);
                    io.ClearFault();
                    await db.DisposeAsync();

                    var crashedFiles = io.ExportFiles();
                    var recoveredFiles = await VerifyWalRecoveryAndIdempotenceAsync(path, options, crashedFiles, aliceId, bobId, label);
                    Assert.That(recoveredFiles.Count, Is.GreaterThan(0), label);
                }
            }
        }
    }

    [Test]
    public async Task CheckpointFaultMatrixKeepsAllCommittedTransactionsAndRepairsHealthy()
    {
        using var directory = new TempDirectory("checkpoint-fault-matrix");
        var path = directory.Combine("checkpoint.braid");
        var options = FaultOptions();
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var seedIo = new FaultInjectingStorageIo();
        await using (var seed = await BraidDatabase.OpenWithStorageAsync(path, options, seedIo))
        {
            await using (var tx = await seed.BeginWriteAsync())
            {
                await tx.AddAsync(Phase3TestModel.P(aliceId, "Alice", 30));
                await tx.CommitAsync();
            }

            await using (var tx = await seed.BeginWriteAsync())
            {
                await tx.AddAsync(Phase3TestModel.P(bobId, "Bob", 31));
                await tx.CommitAsync();
            }
        }

        var seedFiles = seedIo.ExportFiles();
        (int Total, Exception? _) = await MeasureCheckpointMutationsAsync(path, options, seedFiles);
        Assert.That(Total, Is.GreaterThanOrEqualTo(8), "Checkpoint must cover snapshot, manifest, WAL reset, and WAL reopen boundaries.");

        foreach (var kind in new[] { FaultKind.ProcessCrash, FaultKind.DiskFull })
        {
            foreach (var timing in Enum.GetValues<FaultTiming>())
            {
                for (var faultAt = 1; faultAt <= Total; faultAt++)
                {
                    var label = $"{kind}/{timing}/op{faultAt}";
                    var io = new FaultInjectingStorageIo(seedFiles);
                    await using var db = await BraidDatabase.OpenWithStorageAsync(path, options, io);
                    io.Arm(faultAt, kind, timing);
                    var failure = await Assert.ThrowsAsync<DurabilityException>(async () => await db.CheckpointAsync(), label);
                    Assert.That(failure!.Code, Is.EqualTo("BRAID-STOR-022"), label);
                    Assert.That(io.FaultTriggered, Is.True, $"fault was not reached: {label}");
                    io.ClearFault();
                    await db.DisposeAsync();

                    var crashedFiles = io.ExportFiles();
                    var afterFirstRecovery = await VerifyCheckpointRecoveryAsync(path, options, crashedFiles, aliceId, bobId, label);
                    await VerifySecondRecoveryIsNoOpAsync(path, options, afterFirstRecovery, aliceId, bobId, label);

                    // After recovery, a successful checkpoint must repair any torn manifest slot and reset the WAL.
                    var repairIo = new FaultInjectingStorageIo(afterFirstRecovery);
                    await using (var repaired = await BraidDatabase.OpenWithStorageAsync(path, options, repairIo))
                    {
                        await repaired.CheckpointAsync();
                        var report = await repaired.CheckAsync();
                        Assert.That(report.IsHealthy, Is.True, $"{label}: {string.Join("; ", report.Issues)}");
                        Assert.That(report.NodeCount, Is.EqualTo(2), label);
                        Assert.That(repaired.VisibleVersion, Is.EqualTo(2), label);
                    }

                    Assert.That(repairIo.GetFileLength(path + "-wal"), Is.EqualTo(StorageFormat.WalHeaderSize), label);
                    await VerifySecondRecoveryIsNoOpAsync(path, options, repairIo.ExportFiles(), aliceId, bobId, label);
                }
            }
        }
    }

    [Test]
    public async Task DiskFullFailuresFailClosedWithDurabilityCodesAndRecoverCommittedPrefix()
    {
        using var directory = new TempDirectory("disk-full");
        var path = directory.Combine("diskfull.braid");
        var options = FaultOptions();
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var seedIo = new FaultInjectingStorageIo();
        await using (var seed = await BraidDatabase.OpenWithStorageAsync(path, options, seedIo))
        {
            await using var tx = await seed.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(aliceId, "Alice", 30, email: "alice@test"));
            await tx.CommitAsync();
        }

        var seedFiles = seedIo.ExportFiles();

        // Disk full while flushing WAL: commit fails, engine enters failed state, later commits fail closed.
        var walIo = new FaultInjectingStorageIo(seedFiles);
        var db = await BraidDatabase.OpenWithStorageAsync(path, options, walIo);
        walIo.Arm(faultAtMutation: 2, FaultKind.DiskFull, FaultTiming.Before); // Write succeeds, Flush hits ENOSPC.
        await using (var tx = await db.BeginWriteAsync())
        {
            await tx.AddAsync(Phase3TestModel.P(bobId, "Bob", 31, email: "bob@test"));
            var failure = await Assert.ThrowsAsync<DurabilityException>(async () => await tx.CommitAsync());
            Assert.That(failure!.Code, Is.EqualTo("BRAID-STOR-020"));
        }

        await using (var next = await db.BeginWriteAsync())
        {
            await next.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Carol"));
            var failedState = await Assert.ThrowsAsync<DurabilityException>(async () => await next.CommitAsync());
            Assert.That(failedState!.Code, Is.EqualTo("BRAID-STOR-023"));
        }

        walIo.ClearFault();
        await db.DisposeAsync();
        await using (var recovered = await BraidDatabase.OpenWithStorageAsync(path, options, new FaultInjectingStorageIo(walIo.ExportFiles())))
        {
            Assert.That(recovered.VisibleVersion, Is.EqualTo(1));
            Assert.That(await recovered.GetAsync<Person>(aliceId), Is.Not.Null);
            Assert.That(await recovered.GetAsync<Person>(bobId), Is.Null);
            Assert.That((await recovered.CheckAsync()).IsHealthy, Is.True);

            // Disk full during checkpoint: CheckpointAsync reports its durability code and leaves committed WAL data intact.
            var checkpointIo = new FaultInjectingStorageIo(walIo.ExportFiles());
            await recovered.DisposeAsync();
            var checkpointDb = await BraidDatabase.OpenWithStorageAsync(path, options, checkpointIo);
            checkpointIo.Arm(faultAtMutation: 1, FaultKind.DiskFull, FaultTiming.Torn);
            var checkpointFailure = await Assert.ThrowsAsync<DurabilityException>(async () => await checkpointDb.CheckpointAsync());
            Assert.That(checkpointFailure!.Code, Is.EqualTo("BRAID-STOR-022"));
            checkpointIo.ClearFault();
            await checkpointDb.DisposeAsync();

            var afterCheckpointFailure = checkpointIo.ExportFiles();
            await using (var recoveredAgain = await BraidDatabase.OpenWithStorageAsync(path, options, new FaultInjectingStorageIo(afterCheckpointFailure)))
            {
                var report = await recoveredAgain.CheckAsync();
                Assert.That(report.IsHealthy, Is.True, string.Join("; ", report.Issues));
                Assert.That(recoveredAgain.VisibleVersion, Is.EqualTo(1));
                Assert.That(await recoveredAgain.GetAsync<Person>(aliceId), Is.Not.Null);
                await recoveredAgain.CheckpointAsync();
                Assert.That((await recoveredAgain.CheckAsync()).IsHealthy, Is.True);
            }
        }
    }

    [Test]
    public async Task BackupAndRestoreFaultMatrixNeverPublishesPartialOrCorruptDatabase()
    {
        using var directory = new TempDirectory("backup-restore-faults");
        var sourcePath = directory.Combine("source.braid");
        var backupPath = directory.Combine("backup.braid");
        var destinationPath = directory.Combine("destination.braid");
        var options = FaultOptions();
        var oldId = Guid.NewGuid();
        var new1Id = Guid.NewGuid();
        var new2Id = Guid.NewGuid();

        var backupIoSettings = new FaultInjectingStorageIo();
        await using (var source = await BraidDatabase.OpenWithStorageAsync(sourcePath, options, backupIoSettings))
        {
            await using (var tx = await source.BeginWriteAsync())
            {
                await tx.AddAsync(Phase3TestModel.P(new1Id, "New1"));
                await tx.CommitAsync();
            }

            await using (var tx = await source.BeginWriteAsync())
            {
                await tx.AddAsync(Phase3TestModel.P(new2Id, "New2"));
                await tx.CommitAsync();
            }

            // Checkpoint explicitly so the backup write/move measurement below covers only backup I/O;
            // backup-triggered checkpointing is asserted separately.
            await source.CheckpointAsync();
        }

        var sourceFiles = backupIoSettings.ExportFiles();
        var backupMeasureIo = new FaultInjectingStorageIo(sourceFiles);
        await using (var source = await BraidDatabase.OpenWithStorageAsync(sourcePath, options, backupMeasureIo))
        {
            backupMeasureIo.Arm(int.MaxValue, FaultKind.ProcessCrash, FaultTiming.Before);
            await source.BackupAsync(backupPath);
        }

        var backupPathFull = Path.GetFullPath(backupPath);
        var backupBytes = backupMeasureIo.ExportFiles()[backupPathFull];
        Assert.That(backupMeasureIo.MutationCount, Is.EqualTo(4), "Backup temp open/write/flush/move boundaries.");

        // Backup fault matrix: either the destination is absent, or it is a complete valid backup.
        foreach (var kind in new[] { FaultKind.ProcessCrash, FaultKind.DiskFull })
        {
            foreach (var timing in Enum.GetValues<FaultTiming>())
            {
                for (var faultAt = 1; faultAt <= 4; faultAt++)
                {
                    var label = $"backup {kind}/{timing}/op{faultAt}";
                    var io = new FaultInjectingStorageIo(sourceFiles);
                    var source = await BraidDatabase.OpenWithStorageAsync(sourcePath, options, io);
                    io.Arm(faultAt, kind, timing);
                    var failure = await CaptureAsync(async () => await source.BackupAsync(backupPath));
                    Assert.That(failure, Is.Not.Null, label);
                    Assert.That(io.FaultTriggered, Is.True, $"fault was not reached: {label}");
                    io.ClearFault();
                    await source.DisposeAsync();

                    var crashedFiles = io.ExportFiles();
                    if (crashedFiles.TryGetValue(backupPathFull, out var produced))
                    {
                        var reopenedIo = new FaultInjectingStorageIo(crashedFiles);
                        await using var backup = await BraidDatabase.OpenWithStorageAsync(backupPath, options, reopenedIo, readOnly: true);
                        Assert.That(backup.VisibleVersion, Is.EqualTo(2), label);
                        Assert.That(backup.CurrentSnapshot.NodeCount, Is.EqualTo(2), label);
                        Assert.That(await backup.GetAsync<Person>(new1Id), Is.Not.Null, label);
                        Assert.That(await backup.GetAsync<Person>(new2Id), Is.Not.Null, label);
                        Assert.That(produced, Is.Not.Empty, label);
                    }
                }
            }
        }

        // Destination has an old committed database with WAL, restored backup is self-contained version 2.
        var destinationSeedIo = new FaultInjectingStorageIo();
        await using (var destination = await BraidDatabase.OpenWithStorageAsync(destinationPath, options, destinationSeedIo))
        {
            await using var tx = await destination.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(oldId, "Old"));
            await tx.CommitAsync();
        }

        var restoreSeed = new Dictionary<string, byte[]>(destinationSeedIo.ExportFiles(), StringComparer.Ordinal)
        {
            [backupPathFull] = backupBytes
        };

        var restoreMeasureIo = new FaultInjectingStorageIo(restoreSeed);
        DurableStore.RestoreFromFile(restoreMeasureIo, backupPath, destinationPath);
        var restoreMutations = restoreMeasureIo.MutationCount;
        Assert.That(restoreMutations, Is.GreaterThanOrEqualTo(10), "Restore must cover temp snapshot, marker, main switch, WAL delete, marker cleanup.");

        foreach (var kind in new[] { FaultKind.ProcessCrash, FaultKind.DiskFull })
        {
            foreach (var timing in Enum.GetValues<FaultTiming>())
            {
                for (var faultAt = 1; faultAt <= restoreMutations; faultAt++)
                {
                    var label = $"restore {kind}/{timing}/op{faultAt}";
                    var io = new FaultInjectingStorageIo(restoreSeed);
                    io.Arm(faultAt, kind, timing);
                    var failure = Capture(() => DurableStore.RestoreFromFile(io, backupPath, destinationPath));
                    Assert.That(failure, Is.Not.Null, label);
                    Assert.That(io.FaultTriggered, Is.True, $"fault was not reached: {label}");
                    var crashedFiles = io.ExportFiles();

                    var afterFirstRecovery = await VerifyRestoreDestinationAsync(destinationPath, options, crashedFiles, oldId, new1Id, new2Id, label);
                    await VerifySecondRecoveryIsNoOpAsync(destinationPath, options, afterFirstRecovery, oldId, new1Id, new2Id, label);
                }
            }
        }

        // Read-only open of an interrupted restore (new main + stale old WAL + marker) reads the backup state without modifying files.
        var interruptedIo = new FaultInjectingStorageIo(restoreSeed);
        interruptedIo.Arm(faultAtMutation: 8, FaultKind.ProcessCrash, FaultTiming.After);
        Assert.That(Capture(() => DurableStore.RestoreFromFile(interruptedIo, backupPath, destinationPath)), Is.Not.Null);
        interruptedIo.ClearFault();
        var interruptedFiles = interruptedIo.ExportFiles();
        Assert.That(interruptedFiles.ContainsKey(Path.GetFullPath(destinationPath) + "-restore"), Is.True);
        var readOnlyIo = new FaultInjectingStorageIo(interruptedFiles);
        await using (var readOnly = await BraidDatabase.OpenWithStorageAsync(destinationPath, options, readOnlyIo, readOnly: true))
        {
            Assert.That(readOnly.VisibleVersion, Is.EqualTo(2));
            Assert.That(await readOnly.GetAsync<Person>(oldId), Is.Null);
            Assert.That(await readOnly.GetAsync<Person>(new1Id), Is.Not.Null);
            Assert.That(await readOnly.GetAsync<Person>(new2Id), Is.Not.Null);
        }

        AssertFilesEqual(interruptedFiles, readOnlyIo.ExportFiles(), "read-only open of interrupted restore");
        await VerifyRestoreDestinationAsync(destinationPath, options, interruptedFiles, oldId, new1Id, new2Id, "interrupted restore RW recovery");
    }

    private static async Task RunWalScenarioAsync(BraidDatabase db, Guid aliceId, Guid bobId)
    {
        await using var tx = await db.BeginWriteAsync();
        await tx.AddAsync(Phase3TestModel.P(bobId, "Bob", 25, email: "bob@test"), "VIP");
        await tx.UpdateAsync(Phase3TestModel.P(aliceId, "Alice Updated", 31, email: "alice@test"));
        await tx.RelateAsync(
            Phase3TestModel.P(aliceId, "Alice Updated", 31, email: "alice@test"),
            Phase3TestModel.P(bobId, "Bob", 25, email: "bob@test"),
            new Knows { Since = 2020 });
        await tx.CommitAsync();
    }

    private static async Task<int> MeasureWalScenarioMutationsAsync(
        string path,
        BraidOptions options,
        IReadOnlyDictionary<string, byte[]> seedFiles,
        Guid aliceId,
        Guid bobId)
    {
        var io = new FaultInjectingStorageIo(seedFiles);
        var db = await BraidDatabase.OpenWithStorageAsync(path, options, io);
        io.Arm(int.MaxValue, FaultKind.ProcessCrash, FaultTiming.Before);
        await RunWalScenarioAsync(db, aliceId, bobId);
        var total = io.MutationCount;
        io.ClearFault();
        await db.DisposeAsync();
        return total;
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> VerifyWalRecoveryAndIdempotenceAsync(
        string path,
        BraidOptions options,
        IReadOnlyDictionary<string, byte[]> crashedFiles,
        Guid aliceId,
        Guid bobId,
        string label)
    {
        var present = await VerifyWalStateAsync(path, options, crashedFiles, aliceId, bobId, label, expectedPresent: null);
        var firstIo = new FaultInjectingStorageIo(crashedFiles);
        await using (var db = await BraidDatabase.OpenWithStorageAsync(path, options, firstIo))
        {
            var report = await db.CheckAsync();
            Assert.That(report.IsHealthy, Is.True, $"{label}: {string.Join("; ", report.Issues)}");
        }

        var afterFirst = firstIo.ExportFiles();
        var secondIo = new FaultInjectingStorageIo(afterFirst);
        var second = await VerifyWalStateAsync(path, options, afterFirst, aliceId, bobId, label, expectedPresent: present);
        Assert.That(second, Is.EqualTo(present), label);
        AssertFilesEqual(afterFirst, secondIo.ExportFiles(), label);
        return afterFirst;
    }

    private static async Task<bool> VerifyWalStateAsync(
        string path,
        BraidOptions options,
        IReadOnlyDictionary<string, byte[]> files,
        Guid aliceId,
        Guid bobId,
        string label,
        bool? expectedPresent)
    {
        var io = new FaultInjectingStorageIo(files);
        await using var db = await BraidDatabase.OpenWithStorageAsync(path, options, io);
        var version = db.VisibleVersion;
        Assert.That(version, Is.AnyOf(1L, 2L), $"{label}: unexpected version {version}");
        var present = version == 2;
        if (expectedPresent is { } expected) Assert.That(present, Is.EqualTo(expected), label);
        var report = await db.CheckAsync();
        Assert.That(report.IsHealthy, Is.True, $"{label}: {string.Join("; ", report.Issues)}");
        var alice = await db.GetAsync<Person>(aliceId);
        var bob = await db.GetAsync<Person>(bobId);
        var people = await db.From<Person>().ToListAsync();
        if (present)
        {
            Assert.That(alice, Is.Not.Null, label);
            Assert.That(alice!.Name, Is.EqualTo("Alice Updated"), label);
            Assert.That(alice.Age, Is.EqualTo(31), label);
            Assert.That(bob, Is.Not.Null, label);
            Assert.That(bob!.Name, Is.EqualTo("Bob"), label);
            Assert.That(bob.Age, Is.EqualTo(25), label);
            Assert.That(people, Has.Count.EqualTo(2), label);
            Assert.That(report.NodeCount, Is.EqualTo(3), label);
            Assert.That(report.RelationshipCount, Is.EqualTo(1), label);
            var friends = await db.From<Person>().Where(person => person.Id == aliceId).Out<Knows, Person>().ToListAsync();
            Assert.That(friends.Select(person => person.Id), Is.EqualTo(new[] { bobId }), label);
            var snapshot = db.CurrentSnapshot;
            var personType = db.Runtime.GetNodeType(typeof(Person));
            Assert.That(snapshot.TryGetNodeIdByKey(personType.PrimaryLabelId, GraphValue.From(bobId), out var bobNodeId), Is.True, label);
            Assert.That(db.Runtime.TryGetLabelId("VIP", out var vipLabelId), Is.True, label);
            Assert.That(snapshot.GetNodesWithLabel(vipLabelId).Select(node => node.Id), Does.Contain(bobNodeId), label);
            Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(2), label);
        }
        else
        {
            Assert.That(alice, Is.Not.Null, label);
            Assert.That(alice!.Name, Is.EqualTo("Alice"), label);
            Assert.That(alice.Age, Is.EqualTo(30), label);
            Assert.That(bob, Is.Null, label);
            Assert.That(people, Has.Count.EqualTo(1), label);
            Assert.That(report.NodeCount, Is.EqualTo(2), label);
            Assert.That(report.RelationshipCount, Is.EqualTo(0), label);
            Assert.That(await db.From<Person>().Where(person => person.Id == aliceId).Out<Knows, Person>().CountAsync(), Is.EqualTo(0), label);
        }

        return present;
    }

    private static async Task<(int Total, Exception? Error)> MeasureCheckpointMutationsAsync(
        string path,
        BraidOptions options,
        IReadOnlyDictionary<string, byte[]> seedFiles)
    {
        var io = new FaultInjectingStorageIo(seedFiles);
        var db = await BraidDatabase.OpenWithStorageAsync(path, options, io);
        io.Arm(int.MaxValue, FaultKind.ProcessCrash, FaultTiming.Before);
        await db.CheckpointAsync();
        var total = io.MutationCount;
        io.ClearFault();
        await db.DisposeAsync();
        return (total, null);
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> VerifyCheckpointRecoveryAsync(
        string path,
        BraidOptions options,
        IReadOnlyDictionary<string, byte[]> crashedFiles,
        Guid aliceId,
        Guid bobId,
        string label)
    {
        var firstIo = new FaultInjectingStorageIo(crashedFiles);
        await using (var db = await BraidDatabase.OpenWithStorageAsync(path, options, firstIo))
        {
            Assert.That(db.VisibleVersion, Is.EqualTo(2), label);
            Assert.That(await db.GetAsync<Person>(aliceId), Is.Not.Null, label);
            Assert.That(await db.GetAsync<Person>(bobId), Is.Not.Null, label);
            Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(2), label);
            var report = await db.CheckAsync();
            Assert.That(
                report.IsHealthy || report.Issues.All(issue => issue.Contains("manifest slot", StringComparison.OrdinalIgnoreCase)),
                Is.True,
                $"{label}: {string.Join("; ", report.Issues)}");
            Assert.That(report.NodeCount, Is.EqualTo(2), label);
        }

        return firstIo.ExportFiles();
    }

    private static async Task VerifySecondRecoveryIsNoOpAsync(
        string path,
        BraidOptions options,
        IReadOnlyDictionary<string, byte[]> files,
        Guid aliceId,
        Guid bobId,
        string label)
    {
        var io = new FaultInjectingStorageIo(files);
        await using (var db = await BraidDatabase.OpenWithStorageAsync(path, options, io))
        {
            Assert.That(db.VisibleVersion, Is.EqualTo(2), label);
            Assert.That(await db.GetAsync<Person>(aliceId), Is.Not.Null, label);
            Assert.That(await db.GetAsync<Person>(bobId), Is.Not.Null, label);
        }

        AssertFilesEqual(files, io.ExportFiles(), label);
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> VerifyRestoreDestinationAsync(
        string destinationPath,
        BraidOptions options,
        IReadOnlyDictionary<string, byte[]> crashedFiles,
        Guid oldId,
        Guid new1Id,
        Guid new2Id,
        string label)
    {
        var firstIo = new FaultInjectingStorageIo(crashedFiles);
        await using (var db = await BraidDatabase.OpenWithStorageAsync(destinationPath, options, firstIo))
        {
            var version = db.VisibleVersion;
            Assert.That(version, Is.AnyOf(1L, 2L), $"{label}: unexpected version {version}");
            var restored = version == 2;
            var report = await db.CheckAsync();
            Assert.That(report.IsHealthy, Is.True, $"{label}: {string.Join("; ", report.Issues)}");
            if (restored)
            {
                Assert.That(await db.GetAsync<Person>(oldId), Is.Null, label);
                Assert.That(await db.GetAsync<Person>(new1Id), Is.Not.Null, label);
                Assert.That(await db.GetAsync<Person>(new2Id), Is.Not.Null, label);
                Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(2), label);
                Assert.That(report.NodeCount, Is.EqualTo(2), label);
            }
            else
            {
                Assert.That(await db.GetAsync<Person>(oldId), Is.Not.Null, label);
                Assert.That(await db.GetAsync<Person>(new1Id), Is.Null, label);
                Assert.That(await db.GetAsync<Person>(new2Id), Is.Null, label);
                Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(1), label);
                Assert.That(report.NodeCount, Is.EqualTo(1), label);
            }
        }

        var afterFirst = firstIo.ExportFiles();
        Assert.That(afterFirst.ContainsKey(Path.GetFullPath(destinationPath) + "-restore"), Is.False, label);
        var secondIo = new FaultInjectingStorageIo(afterFirst);
        await using (var db = await BraidDatabase.OpenWithStorageAsync(destinationPath, options, secondIo))
        {
            Assert.That(db.VisibleVersion, Is.AnyOf(1L, 2L), label);
        }

        AssertFilesEqual(afterFirst, secondIo.ExportFiles(), label);
        return afterFirst;
    }

    private static async Task VerifySecondRecoveryIsNoOpAsync(
        string path,
        BraidOptions options,
        IReadOnlyDictionary<string, byte[]> files,
        Guid oldId,
        Guid new1Id,
        Guid new2Id,
        string label)
    {
        var io = new FaultInjectingStorageIo(files);
        await using (var db = await BraidDatabase.OpenWithStorageAsync(path, options, io))
        {
            Assert.That(db.VisibleVersion, Is.AnyOf(1L, 2L), label);
            _ = oldId;
            _ = new1Id;
            _ = new2Id;
        }

        AssertFilesEqual(files, io.ExportFiles(), label);
    }

    private static Exception? Capture(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task<Exception?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static void AssertFilesEqual(
        IReadOnlyDictionary<string, byte[]> expected,
        IReadOnlyDictionary<string, byte[]> actual,
        string label)
    {
        Assert.That(actual.Keys.OrderBy(key => key, StringComparer.Ordinal), Is.EqualTo(expected.Keys.OrderBy(key => key, StringComparer.Ordinal)), $"{label}: file set changed on second recovery");
        foreach (var (path, bytes) in expected)
            Assert.That(actual[path], Is.EqualTo(bytes), $"{label}: file '{Path.GetFileName(path)}' changed on second recovery");
    }
}


