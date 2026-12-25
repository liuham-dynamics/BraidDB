using System.IO.Hashing;
using System.Text;
using BraidDB.Internal;
using BraidDB.Internal.Storage;
using BraidDB.Model;
using BraidDB.Tests.Infrastructure;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class StorageTests
{
    private static BraidOptions Options(SchemaMode mode = SchemaMode.Open, DurabilityMode durability = DurabilityMode.Full, long checkpointThreshold = 16L * 1024 * 1024, IBraidInstrumentation? instrumentation = null)
        => new()
        {
            Model = Phase3TestModel.CreateModel(mode),
            Durability = durability,
            CheckpointThresholdBytes = checkpointThreshold,
            Instrumentation = instrumentation ?? NullBraidInstrumentation.Instance
        };

    [Test]
    public async Task DurableCrudPersistsAcrossCloseReopenAndCheckpointReclaimsWal()
    {
        using var directory = new TempDirectory("durable");
        var path = directory.Combine("app.braid");
        Guid aliceId;
        Guid bobId;
        Guid employmentId;
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice", 30, active: true, email: "alice@test");
        var bob = Phase3TestModel.P(Guid.NewGuid(), "Bob", 31, email: "bob@test");
        aliceId = alice.Id;
        bobId = bob.Id;
        var company = new Company { Code = "acme", Name = "Acme", Size = 12 };
        employmentId = Guid.NewGuid();

        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(alice);
            var bobHandle = await tx.AddAsync(bob);
            await tx.AddAsync(company);
            await tx.RelateAsync(alice, bob, new Knows { Since = 2010, Note = "college" });
            await tx.RelateAsync(alice, company, new Employment { Id = employmentId, Role = "Engineer" });
            await tx.AddLabelAsync<Person>(aliceId, "VIP");
            await tx.UpdateAsync(bobHandle, new Person { Id = bobId, Name = "Bob Updated", Age = 32, Email = "bob2@test", Status = PersonStatus.Active });
            await tx.CommitAsync();
            Assert.That(db.VisibleVersion, Is.EqualTo(1));
        }

        Assert.That(File.Exists(path), Is.True);
        Assert.That(File.Exists(path + "-wal"), Is.True);
        Assert.That(new FileInfo(path + "-wal").Length, Is.EqualTo(StorageFormat.WalHeaderSize));

        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            Assert.That(db.VisibleVersion, Is.EqualTo(1));
            var loadedAlice = await db.GetAsync<Person>(aliceId);
            Assert.That(loadedAlice, Is.Not.Null);
            Assert.That(loadedAlice!.Name, Is.EqualTo("Alice"));
            Assert.That(loadedAlice.Email, Is.EqualTo("alice@test"));
            var loadedBob = await db.GetAsync<Person>(bobId);
            Assert.That(loadedBob!.Name, Is.EqualTo("Bob Updated"));
            Assert.That(loadedBob.Age, Is.EqualTo(32));
            Assert.That(loadedBob.Status, Is.EqualTo(PersonStatus.Active));
            Assert.That((await db.GetAsync<Company>("acme"))!.Size, Is.EqualTo(12));
            var friends = await db.From<Person>().Where(p => p.Id == aliceId).Out<Knows, Person>().ToListAsync();
            Assert.That(friends.Select(p => p.Id), Is.EqualTo(new[] { bobId }));
            Assert.That(await db.From<Person>().Where(p => p.Id == aliceId).Out<Employment, Company>().CountAsync(), Is.EqualTo(1));
            var check = await db.CheckAsync();
            Assert.That(check.IsHealthy, Is.True);
            Assert.That(check.NodeCount, Is.EqualTo(3));
            Assert.That(check.RelationshipCount, Is.EqualTo(2));
            Assert.That(check.VisibleLsn, Is.EqualTo(1));

            var carol = Phase3TestModel.P(Guid.NewGuid(), "Carol", 29);
            await using (var tx = await db.BeginWriteAsync())
            {
                await tx.AddAsync(carol);
                await tx.CommitAsync();
            }

            Assert.That(db.VisibleVersion, Is.EqualTo(2));
            await db.CheckpointAsync();
            Assert.That(new FileInfo(path + "-wal").Length, Is.EqualTo(StorageFormat.WalHeaderSize));
            var mainBytes = File.ReadAllBytes(path);
            for (var slot = 0; slot < 2; slot++)
            {
                var bytes = mainBytes.AsSpan(StorageFormat.ManifestOffset + (slot * StorageFormat.ManifestSlotSize), StorageFormat.ManifestSlotSize);
                Assert.That(StorageHeaderCodec.TryDecodeManifest(bytes, slot, out var manifest) && manifest!.Generation == 3 && manifest.CheckpointLsn == 2, Is.True);
            }

        }

        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            Assert.That(db.VisibleVersion, Is.EqualTo(2));
            Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(3));
            Assert.That((await db.CheckAsync()).IsHealthy, Is.True);
            var dave = Phase3TestModel.P(Guid.NewGuid(), "Dave");
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(dave);
            await tx.CommitAsync();
            Assert.That(await db.GetAsync<Person>(dave.Id), Is.Not.Null);
        }

        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            Assert.That(db.VisibleVersion, Is.EqualTo(3));
            Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(4));
        }
    }

    [Test]
    public async Task TornWalTailIsIgnoredAndTruncatedWhileCorruptCommittedFilesFailClosed()
    {
        using var directory = new TempDirectory("torn");
        var path = directory.Combine("app.braid");
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice", 30);
        var bob = Phase3TestModel.P(Guid.NewGuid(), "Bob", 31);
        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(alice);
            await tx.CommitAsync();
        }

        var validWalLength = new FileInfo(path + "-wal").Length;
        using (var stream = new FileStream(path + "-wal", FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            stream.Write(new byte[] { 0x42, 0x52, 0x57, 0x31, 0x05, 0x06, 0x07 });
        }

        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            Assert.That((await db.GetAsync<Person>(alice.Id))!.Name, Is.EqualTo("Alice"));
            Assert.That(db.VisibleVersion, Is.EqualTo(1));
            Assert.That(new FileInfo(path + "-wal").Length, Is.EqualTo(validWalLength));
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(bob);
            await tx.CommitAsync();
        }

        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(2));
        }

        // Corrupt the active snapshot bytes in the main file: open must fail closed, never yield an empty database.
        var mainBytes = File.ReadAllBytes(path);
        var activeSnapshotOffset = DataOffsetFromManifest(mainBytes);
        mainBytes[activeSnapshotOffset + 16] ^= 0x5A;
        File.WriteAllBytes(path, mainBytes);
        var corrupt = await Assert.ThrowsAsync<CorruptDatabaseException>(async () => await BraidDatabase.OpenAsync(path, Options()));
        Assert.That(corrupt!.Code, Is.EqualTo("BRAID-STOR-001"));

        // Corrupt header checksum.
        var garbagePath = directory.Combine("garbage.braid");
        File.WriteAllBytes(garbagePath, Encoding.UTF8.GetBytes("not a braid database"));
        var garbage = await Assert.ThrowsAsync<CorruptDatabaseException>(async () => await BraidDatabase.OpenAsync(garbagePath, Options()));
        Assert.That(garbage!.Code, Is.EqualTo("BRAID-STOR-001"));
        Assert.That(File.Exists(garbagePath + "-wal"), Is.False);

        // Unsupported newer format major version fails with UnsupportedFormatException rather than Corrupt.
        await using (var fresh = await BraidDatabase.OpenAsync(directory.Combine("version.braid"), Options()))
        {
            await using var tx = await fresh.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "V"));
            await tx.CommitAsync();
        }

        var versionPath = directory.Combine("version.braid");
        var versionBytes = File.ReadAllBytes(versionPath);
        versionBytes[5] = 99;
        BinaryPrimitivesWrite(versionBytes, 28, Crc32.HashToUInt32(versionBytes.AsSpan(0, 28)));
        File.WriteAllBytes(versionPath, versionBytes);
        var unsupported = await Assert.ThrowsAsync<UnsupportedFormatException>(async () => await BraidDatabase.OpenAsync(versionPath, Options()));
        Assert.That(unsupported!.Code, Is.EqualTo("BRAID-STOR-002"));
    }

    [Test]
    public async Task MirroredManifestAndTornManifestFallbackRecoverCommittedData()
    {
        using var directory = new TempDirectory("manifest");
        var path = directory.Combine("app.braid");
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice");
        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(alice);
            await tx.CommitAsync();
            await db.CheckpointAsync();
        }

        var bytes = File.ReadAllBytes(path);
        var active = ActiveManifest(bytes);
        Assert.That(active.Generation, Is.EqualTo(2));
        Assert.That(active.CheckpointLsn, Is.EqualTo(1));

        // Torn copy of the first manifest slot must still decode via the mirrored slot.
        var torn = bytes.ToArray();
        torn[StorageFormat.ManifestOffset + 100] ^= 0xFF;
        File.WriteAllBytes(path, torn);
        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            Assert.That((await db.GetAsync<Person>(alice.Id))!.Name, Is.EqualTo("Alice"));
            Assert.That(db.VisibleVersion, Is.EqualTo(1));
            Assert.That((await db.CheckAsync()).IsHealthy, Is.False); // one slot is deliberately torn while open
        }

        // A torn update of both slots is not produced by checkpoint ordering; a single torn slot falls back to the other.
        // Restore the valid file then corrupt one slot only after a later WAL commit: recovery still sees committed state.
        File.WriteAllBytes(path, bytes);
        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Bob"));
            await tx.CommitAsync();
        }

        var afterCommit = File.ReadAllBytes(path);
        afterCommit[StorageFormat.ManifestOffset + StorageFormat.ManifestSlotSize + 100] ^= 0xFF;
        File.WriteAllBytes(path, afterCommit);
        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(2));
            Assert.That(db.VisibleVersion, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task LockingPreventsSecondWriterAndReadOnlyNeverModifiesDatabaseFiles()
    {
        using var directory = new TempDirectory("locks");
        var path = directory.Combine("app.braid");
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice");
        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(alice);
            await tx.CommitAsync();

            var second = await Assert.ThrowsAsync<DatabaseInUseException>(async () => await BraidDatabase.OpenAsync(path, Options()));
            Assert.That(second!.Code, Is.EqualTo("BRAID-IO-001"));
            var readWhileWriter = await Assert.ThrowsAsync<DatabaseInUseException>(async () => await BraidDatabase.OpenReadOnlyAsync(path, Options()));
            Assert.That(readWhileWriter!.Code, Is.EqualTo("BRAID-IO-001"));
        }

        var mainBefore = File.ReadAllBytes(path);
        var walBefore = File.ReadAllBytes(path + "-wal");
        await using (var readOnly = await BraidDatabase.OpenReadOnlyAsync(path, Options()))
        {
            Assert.That((await readOnly.GetAsync<Person>(alice.Id))!.Name, Is.EqualTo("Alice"));
            await Assert.ThrowsAsync<UnsupportedFeatureException>(async () => await readOnly.BeginWriteAsync());
            await Assert.ThrowsAsync<UnsupportedFeatureException>(async () => await readOnly.CheckpointAsync());
            await Assert.ThrowsAsync<UnsupportedFeatureException>(async () => await readOnly.RepairAsync());
            await Assert.ThrowsAsync<DatabaseInUseException>(async () => await BraidDatabase.OpenAsync(path, Options()));
            var report = await readOnly.CheckAsync();
            Assert.That(report.IsHealthy, Is.True);
            await using var backup = await readOnly.BeginReadAsync();
            Assert.That(await backup.GetAsync<Person>(alice.Id), Is.Not.Null);
        }

        Assert.That(File.ReadAllBytes(path), Is.EqualTo(mainBefore));
        Assert.That(File.ReadAllBytes(path + "-wal"), Is.EqualTo(walBefore));

        var missing = directory.Combine("missing.braid");
        await Assert.ThrowsAsync<CorruptDatabaseException>(async () => await BraidDatabase.OpenReadOnlyAsync(missing, Options()));
        Assert.That(File.Exists(missing), Is.False);

        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Bob"));
            await tx.CommitAsync();
        }
    }

    [Test]
    public async Task BackupRestoreCheckAndRepairOperations()
    {
        using var directory = new TempDirectory("backup");
        var path = directory.Combine("app.braid");
        var backupPath = directory.Combine("backup.braid");
        var restoredPath = directory.Combine("restored.braid");
        var corruptBackup = directory.Combine("corrupt-backup.braid");
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice");
        var bob = Phase3TestModel.P(Guid.NewGuid(), "Bob");

        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            await using (var tx = await db.BeginWriteAsync())
            {
                await tx.AddAsync(alice);
                await tx.CommitAsync();
            }

            await db.BackupAsync(backupPath);
            Assert.That(File.Exists(backupPath), Is.True);
            var backupReport = await BraidDatabase.OpenReadOnlyAsync(backupPath, Options());
            var backupDb = backupReport;
            await backupDb.DisposeAsync();

            await using (var tx = await db.BeginWriteAsync())
            {
                await tx.AddAsync(bob);
                await tx.CommitAsync();
            }

            await db.RepairAsync();
            var report = await db.CheckAsync();
            Assert.That(report.IsHealthy, Is.True);
            Assert.That(report.NodeCount, Is.EqualTo(2));
            Assert.That(report.VisibleLsn, Is.EqualTo(2));
        }

        await BraidDatabase.RestoreAsync(backupPath, restoredPath);
        await using (var restored = await BraidDatabase.OpenAsync(restoredPath, Options()))
        {
            Assert.That(await restored.GetAsync<Person>(alice.Id), Is.Not.Null);
            Assert.That(await restored.GetAsync<Person>(bob.Id), Is.Null);
            Assert.That(restored.VisibleVersion, Is.EqualTo(1));
            var report = await restored.CheckAsync();
            Assert.That(report.IsHealthy, Is.True);
            Assert.That(report.NodeCount, Is.EqualTo(1));
        }

        await BraidDatabase.RestoreAsync(backupPath, restoredPath);
        var backupBytes = File.ReadAllBytes(backupPath);
        backupBytes[StorageFormat.DataOffset + 10] ^= 0x33;
        File.WriteAllBytes(corruptBackup, backupBytes);
        await Assert.ThrowsAsync<CorruptDatabaseException>(async () => await BraidDatabase.RestoreAsync(corruptBackup, restoredPath));
        await using (var stillRestored = await BraidDatabase.OpenAsync(restoredPath, Options()))
        {
            Assert.That(await stillRestored.GetAsync<Person>(alice.Id), Is.Not.Null);
        }
    }

    [Test]
    public async Task DurabilityModesAndAutoCheckpointCommitBehavior()
    {
        using var directory = new TempDirectory("modes");
        foreach (var mode in new[] { DurabilityMode.Full, DurabilityMode.Normal, DurabilityMode.None })
        {
            var path = directory.Combine($"mode-{mode}.braid");
            var person = Phase3TestModel.P(Guid.NewGuid(), "P-" + mode);
            await using (var db = await BraidDatabase.OpenAsync(path, Options(durability: mode)))
            {
                await using var tx = await db.BeginWriteAsync();
                await tx.AddAsync(person);
                await tx.CommitAsync();
                Assert.That(db.VisibleVersion, Is.EqualTo(1));
            }

            await using (var db = await BraidDatabase.OpenAsync(path, Options(durability: mode)))
            {
                Assert.That((await db.GetAsync<Person>(person.Id))!.Name, Is.EqualTo("P-" + mode));
            }
        }

        var autoPath = directory.Combine("auto.braid");
        var instrumentation = new RecordingInstrumentation();
        await using (var db = await BraidDatabase.OpenAsync(autoPath, Options(checkpointThreshold: 64, instrumentation: instrumentation)))
        {
            for (var i = 0; i < 4; i++)
            {
                await using var tx = await db.BeginWriteAsync();
                await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Auto" + i));
                await tx.CommitAsync();
            }
        }

        Assert.That(instrumentation.CommitBatches, Is.GreaterThanOrEqualTo(4));
        Assert.That(instrumentation.Checkpoints, Is.GreaterThanOrEqualTo(1));
        Assert.That(new FileInfo(autoPath + "-wal").Length, Is.LessThanOrEqualTo(StorageFormat.WalHeaderSize + 256));
        await using (var db = await BraidDatabase.OpenAsync(autoPath, Options()))
        {
            Assert.That(await db.From<Person>().CountAsync(), Is.EqualTo(4));
            Assert.That(await db.CheckAsync(), Is.Not.Null);
        }
    }

    [Test]
    public async Task WalCodecRoundTripsRecordsTransactionsAbortAndTornFrames()
    {
        var runtime = new ModelRuntime(Phase3TestModel.CreateModel());
        var personType = runtime.GetNodeType(typeof(Person));
        var knowsType = runtime.GetRelationshipType(typeof(Knows));
        var nodeId = new NodeId(7);
        var nodeRecord = new NodeRecord(nodeId, 5, [personType.PrimaryLabelId, .. personType.StaticLabelIds], new Dictionary<int, GraphValue>
        {
            [personType.KeyProperty.Id] = GraphValue.From(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")),
            [personType.Properties.ByName["name"]] = GraphValue.From("Alice"),
            [personType.Properties.ByName["age"]] = GraphValue.From(30L)
        }, personType.PrimaryLabelId);
        var otherNodeId = new NodeId(8);
        var relationship = new RelationshipRecord(new RelationshipId(9), 5, knowsType.TypeId, nodeId, otherNodeId, new Dictionary<int, GraphValue>
        {
            [knowsType.Properties.ByName["since"]] = GraphValue.From(2020L)
        });
        var committed = new WalTransaction(5, [new WalPutNodeRecord(nodeRecord), new WalPutRelationshipRecord(relationship), new WalDeleteRelationshipRecord(new RelationshipId(9))]);
        var aborted = new WalTransaction(6, [new WalDeleteNodeRecord(nodeId)], aborted: true);
        var frame = new WalFrame(5, 4, [committed]);
        var frameBytes = WalCodec.EncodeFrame(frame);
        var header = StorageHeaderCodec.EncodeWalHeader(Guid.NewGuid());
        var wal = new byte[StorageFormat.WalHeaderSize + frameBytes.Length];
        header.CopyTo(wal, 0);
        frameBytes.CopyTo(wal, StorageFormat.WalHeaderSize);

        var decoded = WalCodec.DecodeFrames(wal);
        Assert.That(decoded.HadTornTail, Is.False);
        Assert.That(decoded.Frames, Has.Count.EqualTo(1));
        Assert.That(decoded.Frames[0].Lsn, Is.EqualTo(5));
        Assert.That(decoded.Frames[0].PrevLsn, Is.EqualTo(4));
        Assert.That(decoded.Frames[0].Transactions[0].Records, Has.Count.EqualTo(3));
        Assert.That(((WalPutNodeRecord)decoded.Frames[0].Transactions[0].Records[0]).Node.Properties[personType.Properties.ByName["name"]].AsString(), Is.EqualTo("Alice"));
        Assert.That(((WalPutRelationshipRecord)decoded.Frames[0].Transactions[0].Records[1]).Relationship.Target, Is.EqualTo(otherNodeId));

        var abortedFrame = WalCodec.EncodeFrame(new WalFrame(6, 5, [aborted]));
        var withAbort = wal.Concat(abortedFrame).ToArray();
        var two = WalCodec.DecodeFrames(withAbort);
        Assert.That(two.Frames, Has.Count.EqualTo(2));
        Assert.That(two.Frames[1].Transactions[0].Aborted, Is.True);
        Assert.That(two.Frames[1].Transactions[0].Records[0], Is.InstanceOf<WalDeleteNodeRecord>());

        var torn = withAbort.Concat(frameBytes.AsSpan(0, 17).ToArray()).ToArray();
        var tornDecoded = WalCodec.DecodeFrames(torn);
        Assert.That(tornDecoded.HadTornTail, Is.True);
        Assert.That(tornDecoded.Frames, Has.Count.EqualTo(2));
        Assert.That(tornDecoded.ValidLength, Is.EqualTo(withAbort.Length));

        // A checksum-valid frame whose payload is structurally malformed is corrupt committed data.
        var malformedPayload = new byte[] { 1, 0, 0, 0, 99 };
        var malformed = new byte[StorageFormat.WalFrameHeaderSize + malformedPayload.Length];
        StorageFormat.WalFrameMagic.CopyTo(malformed, 0);
        BitConverter.GetBytes(malformedPayload.Length).CopyTo(malformed, 4);
        BitConverter.GetBytes(1L).CopyTo(malformed, 8);
        BitConverter.GetBytes(0L).CopyTo(malformed, 16);
        BitConverter.GetBytes(Crc32.HashToUInt32(malformedPayload)).CopyTo(malformed, 24);
        BitConverter.GetBytes(Crc32.HashToUInt32(malformed.AsSpan(0, 28))).CopyTo(malformed, 28);
        malformedPayload.CopyTo(malformed, StorageFormat.WalFrameHeaderSize);
        var malformedWal = header.Concat(malformed).ToArray();
        Assert.Throws<CorruptDatabaseException>(() => WalCodec.DecodeFrames(malformedWal));

        var corruptWalHeader = header.ToArray();
        corruptWalHeader[9] ^= 0x01;
        Assert.Throws<CorruptDatabaseException>(() => StorageHeaderCodec.DecodeWalHeader(corruptWalHeader));
        Assert.That(runtime.GetNodeType(typeof(Person)).PrimaryLabelId, Is.GreaterThan(0));
        await Task.CompletedTask;
    }

    [Test]
    public async Task SnapshotHeaderAndCatalogValidationRejectsMalformedPayloadsAndModelMismatch()
    {
        using var directory = new TempDirectory("format");
        var path = directory.Combine("app.braid");
        var alice = Phase3TestModel.P(Guid.NewGuid(), "Alice");
        await using (var db = await BraidDatabase.OpenAsync(path, Options()))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(alice);
            await tx.CommitAsync();
            await db.CheckpointAsync();
        }

        // Malformed snapshot bytes fail SnapshotCodec bounds validation.
        var runtime = new ModelRuntime(Phase3TestModel.CreateModel());
        var empty = GraphSnapshot.Empty(runtime);
        var snapshotBytes = SnapshotCodec.Encode(empty, []);
        Assert.That(snapshotBytes.Length, Is.GreaterThan(8));
        Assert.Throws<InvalidDataException>(() => SnapshotCodec.Decode(snapshotBytes.AsSpan(0, snapshotBytes.Length - 1)));
        Assert.Throws<InvalidDataException>(() => SnapshotCodec.Decode([]));

        // Header round trip.
        var header = new MainHeader { DatabaseUuid = Guid.NewGuid(), FormatMajor = 1, FormatMinor = 0, FeatureFlags = 1 };
        var encoded = StorageHeaderCodec.EncodeMainHeader(header);
        var decoded = StorageHeaderCodec.DecodeMainHeader(encoded);
        Assert.That(decoded.DatabaseUuid, Is.EqualTo(header.DatabaseUuid));

        // Opening a mapped database without options.Model fails with a model validation error, not an empty database.
        var missingModel = await Assert.ThrowsAsync<ModelValidationException>(async () => await BraidDatabase.OpenAsync(path, new BraidOptions()));
        Assert.That(missingModel!.Code, Is.EqualTo("BRAID-MODEL-070"));
        await using var reopened = await BraidDatabase.OpenAsync(path, Options());
        Assert.That((await reopened.GetAsync<Person>(alice.Id))!.Name, Is.EqualTo("Alice"));
    }

    [Test]
    public async Task WalTornPrefixMatrixRecoversCompleteTransactionsOnlyAndIsIdempotent()
    {
        using var directory = new TempDirectory("crashmatrix");
        var sourcePath = directory.Combine("source.braid");
        var options = new BraidOptions
        {
            Model = Phase3TestModel.CreateModel(),
            Durability = DurabilityMode.Full,
            MaxBatchTxns = 1,
            MaxBatchDelayMs = 1,
            CheckpointThresholdBytes = 64L * 1024 * 1024,
            CheckpointOnClose = false
        };
        await using (var db = await BraidDatabase.OpenAsync(sourcePath, options))
        {
            for (var i = 0; i < 4; i++)
            {
                await using var tx = await db.BeginWriteAsync();
                await tx.AddAsync(Phase3TestModel.P(Guid.NewGuid(), "Crash" + i));
                await tx.CommitAsync();
            }
        }

        var mainBytes = File.ReadAllBytes(sourcePath);
        var walBytes = File.ReadAllBytes(sourcePath + "-wal");
        var frameEnds = EnumerateFrameEnds(walBytes);
        Assert.That(frameEnds, Has.Count.EqualTo(4));

        var cutPoints = new SortedSet<int> { StorageFormat.WalHeaderSize };
        foreach (var end in frameEnds)
        {
            cutPoints.Add(end);
            cutPoints.Add(end - 1);
            cutPoints.Add(Math.Max(StorageFormat.WalHeaderSize, end - 12));
        }

        var workPath = directory.Combine("crash-work.braid");
        foreach (var cut in cutPoints)
        {
            foreach (var sidecar in new[] { workPath, workPath + "-wal", workPath + "-lock", workPath + ".tmp", workPath + "-wal.tmp" })
                if (File.Exists(sidecar)) File.Delete(sidecar);
            File.WriteAllBytes(workPath, mainBytes);
            File.WriteAllBytes(workPath + "-wal", walBytes.AsSpan(0, cut).ToArray());
            var expected = frameEnds.Count(end => end <= cut);

            int recovered;
            await using (var db = await BraidDatabase.OpenAsync(workPath, options))
            {
                recovered = await db.From<Person>().CountAsync();
                Assert.That(recovered, Is.EqualTo(expected), $"cut={cut}");
                Assert.That(db.VisibleVersion, Is.EqualTo(expected), $"cut={cut}");
                var check = await db.CheckAsync();
                Assert.That(check.IsHealthy, Is.True, $"cut={cut}: {string.Join("; ", check.Issues)}");
            }

            var walAfterFirstOpen = File.ReadAllBytes(workPath + "-wal");
            int reopened;
            await using (var db = await BraidDatabase.OpenAsync(workPath, options))
            {
                reopened = await db.From<Person>().CountAsync();
                Assert.That(reopened, Is.EqualTo(expected), $"second recovery cut={cut}");
            }

            Assert.That(File.ReadAllBytes(workPath + "-wal"), Is.EqualTo(walAfterFirstOpen), $"second recovery must be a no-op cut={cut}");
        }
    }

    private static List<int> EnumerateFrameEnds(byte[] wal)
    {
        var ends = new List<int>();
        var offset = StorageFormat.WalHeaderSize;
        while (offset + StorageFormat.WalFrameHeaderSize <= wal.Length)
        {
            var length = BitConverter.ToInt32(wal, offset + 4);
            var end = offset + StorageFormat.WalFrameHeaderSize + length;
            if (length < 0 || end > wal.Length) break;
            ends.Add(end);
            offset = end;
        }

        return ends;
    }

    [Test]
    public async Task WalCommitQueueBatchesConcurrentCommitsAndEnforcesBackpressure()
    {
        using var directory = new TempDirectory("groupcommit");
        var path = directory.Combine("batch.braid");
        var instrumentation = new RecordingInstrumentation();
        var batchOptions = new BraidOptions
        {
            Model = Phase3TestModel.CreateModel(),
            Durability = DurabilityMode.Normal,
            MaxBatchTxns = 32,
            MaxBatchBytes = 1024 * 1024,
            MaxBatchDelayMs = 20,
            Instrumentation = instrumentation
        };
        var runtime = new ModelRuntime(batchOptions.Model!);
        var result = DurableStore.Open(FileStorageIo.Instance, path, batchOptions, runtime, new IdentifierAllocator(), readOnly: false);
        var store = result.Store;
        const int writers = 24;
        var barrier = new Barrier(writers);
        var threads = new Thread[writers];
        var lsns = new long[writers];
        var errors = new Exception?[writers];
        for (var i = 0; i < writers; i++)
        {
            var index = i;
            threads[i] = new Thread(() =>
            {
                try
                {
                    barrier.SignalAndWait();
                    lsns[index] = store.AppendCommit(Array.Empty<WalRecord>());
                }
                catch (Exception ex)
                {
                    errors[index] = ex;
                }
            });
            threads[i].Start();
        }

        foreach (var thread in threads) thread.Join(TimeSpan.FromSeconds(10));
        Assert.That(errors, Is.All.Null);
        Assert.That(lsns.OrderBy(lsn => lsn), Is.EqualTo(Enumerable.Range(1, writers).Select(value => (long)value)));
        Assert.That(instrumentation.CommitBatches, Is.LessThan(writers));
        Assert.That(instrumentation.MaxBatchTransactions, Is.GreaterThan(1));
        Assert.That(instrumentation.CommitTransactions, Is.EqualTo(writers));
        await store.DisposeAsync();

        var wal = File.ReadAllBytes(path + "-wal");
        var decoded = WalCodec.DecodeFrames(wal);
        Assert.That(decoded.HadTornTail, Is.False);
        Assert.That(decoded.Frames, Has.Count.EqualTo(writers));
        Assert.That(decoded.Frames.Select(frame => frame.Lsn), Is.EqualTo(Enumerable.Range(1, writers).Select(value => (long)value)));
        Assert.That(decoded.Frames.Zip(decoded.Frames.Skip(1), (left, right) => right.PrevLsn == left.Lsn), Is.All.True);

        // Backpressure: queue capacity = MaxBatchTxns, writer sleeps MaxBatchDelayMs before draining.
        var busyPath = directory.Combine("busy.braid");
        var busyOptions = new BraidOptions
        {
            Model = Phase3TestModel.CreateModel(),
            Durability = DurabilityMode.Normal,
            MaxBatchTxns = 2,
            MaxBatchDelayMs = 200,
            BusyTimeoutMs = 25,
            Instrumentation = new RecordingInstrumentation()
        };
        var busyStore = DurableStore.Open(FileStorageIo.Instance, busyPath, busyOptions, new ModelRuntime(busyOptions.Model!), new IdentifierAllocator(), readOnly: false).Store;
        var start = new Barrier(3);
        var results = new Exception?[3];
        var busyThreads = new Thread[3];
        for (var i = 0; i < 3; i++)
        {
            var index = i;
            busyThreads[i] = new Thread(() =>
            {
                try
                {
                    start.SignalAndWait();
                    _ = busyStore.AppendCommit(Array.Empty<WalRecord>());
                }
                catch (Exception ex)
                {
                    results[index] = ex;
                }
            });
            busyThreads[i].Start();
        }

        foreach (var thread in busyThreads) thread.Join(TimeSpan.FromSeconds(10));
        Assert.That(results.Count(error => error is DatabaseBusyException), Is.GreaterThanOrEqualTo(1));
        Assert.That(results.Where(error => error is not null), Is.All.InstanceOf<DatabaseBusyException>());
        await busyStore.DisposeAsync();
    }

    private static int DataOffsetFromManifest(byte[] mainBytes)
    {
        var active = ActiveManifest(mainBytes);
        return (int)active.SnapshotOffset;
    }

    private static ManifestSlot ActiveManifest(byte[] mainBytes)
    {
        ManifestSlot? best = null;
        for (var slot = 0; slot < 2; slot++)
        {
            if (!StorageHeaderCodec.TryDecodeManifest(mainBytes.AsSpan(StorageFormat.ManifestOffset + (slot * StorageFormat.ManifestSlotSize), StorageFormat.ManifestSlotSize), slot, out var manifest) || manifest is null) continue;
            if (best is null || manifest.Generation > best.Generation || (manifest.Generation == best.Generation && manifest.SlotIndex > best.SlotIndex)) best = manifest;
        }

        return best ?? throw new InvalidOperationException("No manifest.");
    }

    private static void BinaryPrimitivesWrite(byte[] bytes, int offset, uint value)
        => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);

    private sealed class RecordingInstrumentation : IBraidInstrumentation
    {
        public int CommitBatches { get; private set; }
        public int Checkpoints { get; private set; }
        public int Recoveries { get; private set; }
        public int CommitTransactions { get; private set; }
        public int MaxBatchTransactions { get; private set; }

        public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration)
        {
            CommitBatches++;
            CommitTransactions += transactionCount;
            MaxBatchTransactions = Math.Max(MaxBatchTransactions, transactionCount);
        }
        public void OnCheckpoint(long lsn, long snapshotBytes, TimeSpan duration) => Checkpoints++;
        public void OnRecovery(long lsn, int replayedTransactions, TimeSpan duration) => Recoveries++;
    }
}


