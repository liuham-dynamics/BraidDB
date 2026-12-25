using System.IO.Hashing;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using BraidDB.Cli;
using BraidDB.Internal.Storage;
using BraidDB.Internal.Storage.Paged;
using BraidDB.Legacy.SliccDb;
using BraidDB.Paged;
using BraidDB.Query;
using BraidDB.Studio;
using BraidDB.Tests.Infrastructure;
using BraidDB.Values;
using NUnit.Framework;
using PagedGraphDatabase = BraidDB.Paged.PagedGraphDatabase;
using PagedGraphOptions = BraidDB.Paged.PagedGraphOptions;

namespace BraidDB.Tests;

public sealed class EncryptionTests
{
    private static BraidEncryptionOptions Passphrase(string value = "correct horse battery staple", int iterations = 10_000)
        => new() { Passphrase = value, KdfIterations = iterations };

    private static byte[] KeyBytes(byte fill = 0x5A)
    {
        var key = new byte[32];
        Array.Fill(key, fill);
        return key;
    }

    private static void AssertNoPlaintext(string path, params string[] secrets)
    {
        foreach (var file in new[] { path, path + "-wal", path + "-pwal", path + "-lock" })
        {
            if (!File.Exists(file)) continue;
            var bytes = File.ReadAllBytes(file);
            foreach (var secret in secrets)
            {
                Assert.That(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)), Is.LessThan(0),
                    $"Plaintext secret leaked into {Path.GetFileName(file)}");
            }
        }
    }

    private static async Task<(int Code, string Output, string Error)> InvokeCliAsync(string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var reader = new StringReader(string.Empty);
        var code = await CliApplication.RunAsync(args, reader, output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Test]
    public async Task V1EncryptedDatabaseRoundTripsCrudCheckpointBackupRestoreReEncryptAndHidesPlaintext()
    {
        using var directory = new TempDirectory("enc-v1");
        var path = directory.Combine("secret.braid");
        var backup = directory.Combine("secret.backup.braid");
        var restored = directory.Combine("restored.braid");
        var reencrypted = directory.Combine("reencrypted.braid");
        var plaintext = directory.Combine("plaintext.braid");
        var encryption = Passphrase();
        const string secret = "TOP-SECRET-V1-TOKEN-98765";
        const string person = "Secret Alice";

        await using (var db = await BraidDatabase.OpenAsync(path, new BraidOptions { Encryption = encryption }))
        {
            await db.QueryAsync("CREATE (p:Person {name: 'Secret Alice', token: 'TOP-SECRET-V1-TOKEN-98765'}) RETURN p.name AS name");
            await db.CheckpointAsync();
            var report = await db.CheckAsync();
            Assert.That(report.IsHealthy, Is.True);
            Assert.That(report.NodeCount, Is.EqualTo(1));
            await db.BackupAsync(backup);
        }

        AssertNoPlaintext(path, secret, person);
        AssertNoPlaintext(backup, secret, person);

        var missing = await Assert.ThrowsAsync<BraidCryptoException>(async () => await BraidDatabase.OpenReadOnlyAsync(path));
        Assert.That(missing!.Code, Is.EqualTo("BRAID-CRYPTO-002"));
        var wrong = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Encryption = Passphrase("wrong passphrase") }));
        Assert.That(wrong!.Code, Is.EqualTo("BRAID-CRYPTO-001"));

        await using (var readOnly = await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Encryption = encryption }))
        {
            var rows = await readOnly.QueryAsync("MATCH (p:Person) RETURN p.name AS name, p.token AS token");
            Assert.That(rows.Rows, Has.Count.EqualTo(1));
            Assert.That(rows.Rows[0].Get<string>("name"), Is.EqualTo(person));
            Assert.That(rows.Rows[0].Get<string>("token"), Is.EqualTo(secret));
            var write = await Assert.ThrowsAsync<UnsupportedFeatureException>(async () => await readOnly.BeginWriteAsync());
            Assert.That(write!.Code, Is.EqualTo("BRAID-STOR-005"));
            Assert.That((await readOnly.CheckAsync()).IsHealthy, Is.True);
        }

        var missingBackupKey = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.RestoreAsync(backup, restored));
        Assert.That(missingBackupKey!.Code, Is.EqualTo("BRAID-CRYPTO-002"));
        var restoreOptions = new BraidOptions { Encryption = encryption };
        await BraidDatabase.RestoreAsync(backup, restored, restoreOptions);
        await using (var reopened = await BraidDatabase.OpenReadOnlyAsync(restored, new BraidOptions { Encryption = encryption }))
        {
            Assert.That((await reopened.QueryAsync("MATCH (p:Person) RETURN count(*) AS c")).Rows[0].Get<long>("c"), Is.EqualTo(1));
        }

        var newEncryption = Passphrase("new passphrase for rotation");
        await BraidDatabase.ReEncryptAsync(restored, reencrypted, restoreOptions, new BraidOptions { Encryption = newEncryption });
        await using (var rotated = await BraidDatabase.OpenReadOnlyAsync(reencrypted, new BraidOptions { Encryption = newEncryption }))
        {
            Assert.That((await rotated.QueryAsync("MATCH (p:Person) RETURN p.token AS token")).Rows[0].Get<string>("token"), Is.EqualTo(secret));
        }

        var oldKey = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.OpenReadOnlyAsync(reencrypted, restoreOptions));
        Assert.That(oldKey!.Code, Is.EqualTo("BRAID-CRYPTO-001"));
        var exists = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.ReEncryptAsync(restored, reencrypted, restoreOptions, new BraidOptions { Encryption = newEncryption }));
        Assert.That(exists!.Code, Is.EqualTo("BRAID-CRYPTO-006"));

        await BraidDatabase.ReEncryptAsync(reencrypted, plaintext, new BraidOptions { Encryption = newEncryption }, destinationOptions: null);
        await using (var decrypted = await BraidDatabase.OpenReadOnlyAsync(plaintext))
        {
            Assert.That((await decrypted.QueryAsync("MATCH (p:Person) RETURN p.name AS name")).Rows[0].Get<string>("name"), Is.EqualTo(person));
        }

        var optionsOnPlaintext = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.OpenReadOnlyAsync(plaintext, new BraidOptions { Encryption = encryption }));
        Assert.That(optionsOnPlaintext!.Code, Is.EqualTo("BRAID-CRYPTO-003"));
    }

    [Test]
    public async Task V1EncryptedWALRecoveryAndTamperFailClosed()
    {
        using var directory = new TempDirectory("enc-v1-tamper");
        var path = directory.Combine("wal.braid");
        var encryption = Passphrase();
        const string secret = "WAL-SECRET-VALUE-4242";
        var options = new BraidOptions { Encryption = encryption, CheckpointOnClose = false };
        await using (var db = await BraidDatabase.OpenAsync(path, options))
        {
            await db.QueryAsync($"CREATE (p:Person {{name: 'WalSecret', token: '{secret}'}}) RETURN p");
        }

        var walPath = path + "-wal";
        Assert.That(new FileInfo(walPath).Length, Is.GreaterThan(StorageFormat.WalHeaderSize));
        AssertNoPlaintext(path, secret, "WalSecret");
        await using (var reopened = await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Encryption = encryption }))
        {
            Assert.That((await reopened.QueryAsync("MATCH (p:Person) RETURN p.token AS token")).Rows[0].Get<string>("token"), Is.EqualTo(secret));
        }

        // Tamper WAL ciphertext while recomputing unkeyed CRC32 checksums so only AEAD can catch it.
        var wal = File.ReadAllBytes(walPath);
        var frame = StorageFormat.WalHeaderSize;
        var payloadLength = BitConverter.ToInt32(wal, frame + 4);
        wal[frame + StorageFormat.WalFrameHeaderSize + payloadLength - 1] ^= 0xFF;
        BitConverter.GetBytes(Crc32.HashToUInt32(wal.AsSpan(frame + StorageFormat.WalFrameHeaderSize, payloadLength))).CopyTo(wal, frame + 24);
        BitConverter.GetBytes(Crc32.HashToUInt32(wal.AsSpan(frame, 28))).CopyTo(wal, frame + 28);
        File.WriteAllBytes(walPath, wal);
        var aead = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Encryption = encryption }));
        Assert.That(aead!.Code, Is.EqualTo("BRAID-CRYPTO-001"));

        // Header/metadata tamper and plaintext downgrade fail closed.
        var main = File.ReadAllBytes(path);
        var metadataTampered = (byte[])main.Clone();
        metadataTampered[StorageFormat.CryptoMetadataOffset + 20] ^= 0x01;
        File.WriteAllBytes(path, metadataTampered);
        var metadataFailure = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Encryption = encryption }));
        Assert.That(metadataFailure!.Code, Is.EqualTo("BRAID-CRYPTO-001"));

        var flagTampered = (byte[])main.Clone();
        flagTampered[7] ^= (byte)StorageFormat.FeatureFlagsEncrypted;
        File.WriteAllBytes(path, flagTampered);
        await Assert.ThrowsAsync<CorruptDatabaseException>(async () =>
            await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Encryption = encryption }));

        var manifestTampered = (byte[])main.Clone();
        manifestTampered[StorageFormat.EncryptedManifestOffset + 4] ^= 0x01;
        manifestTampered[StorageFormat.EncryptedManifestOffset + StorageFormat.ManifestSlotSize + 4] ^= 0x01;
        File.WriteAllBytes(path, manifestTampered);
        await Assert.ThrowsAsync<CorruptDatabaseException>(async () =>
            await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions { Encryption = encryption }));
    }

    [Test]
    public async Task V1EncryptedFaultInjectionRecoversWithoutPartialOrLostCommittedData()
    {
        using var directory = new TempDirectory("enc-fault");
        var path = directory.Combine("fault.braid");
        var encryption = Passphrase();
        var options = new BraidOptions
        {
            Encryption = encryption,
            Durability = DurabilityMode.Full,
            MaxBatchTxns = 1,
            MaxBatchDelayMs = 1,
            CheckpointThresholdBytes = 64L * 1024 * 1024,
            CheckpointOnClose = false
        };
        var seedIo = new FaultInjectingStorageIo();
        await using (var seed = await BraidDatabase.OpenWithStorageAsync(path, options, seedIo))
        {
            await seed.QueryAsync("CREATE (p:Person {name: 'SeedNode'}) RETURN p");
            await seed.CheckpointAsync();
        }

        var seedFiles = seedIo.ExportFiles();
        var measureIo = new FaultInjectingStorageIo(seedFiles);
        var measure = await BraidDatabase.OpenWithStorageAsync(path, options, measureIo);
        var startMutations = measureIo.MutationCount;
        await measure.QueryAsync("CREATE (p:Person {name: 'FaultNode'}) RETURN p");
        await measure.CheckpointAsync();
        var totalMutations = measureIo.MutationCount - startMutations;
        await measure.DisposeAsync();
        Assert.That(totalMutations, Is.GreaterThan(0));
        foreach (var kind in new[] { FaultKind.ProcessCrash, FaultKind.DiskFull })
        {
            foreach (var timing in Enum.GetValues<FaultTiming>())
            {
                for (var faultAt = 1; faultAt <= totalMutations; faultAt++)
                {
                    var io = new FaultInjectingStorageIo(seedFiles);
                    var db = await BraidDatabase.OpenWithStorageAsync(path, options, io);
                    io.Arm(faultAt, kind, timing);
                    Exception? failure = null;
                    try
                    {
                        await db.QueryAsync("CREATE (p:Person {name: 'FaultNode'}) RETURN p");
                        await db.CheckpointAsync();
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }

                    Assert.That(io.FaultTriggered, Is.True, $"{kind}/{timing}/op{faultAt} fault not reached");
                    Assert.That(failure, Is.InstanceOf<BraidException>());
                    io.ClearFault();
                    try { await db.DisposeAsync(); } catch (BraidException) { }

                    var crashedFiles = io.ExportFiles();
                    var recoveredIo = new FaultInjectingStorageIo(crashedFiles);
                    await using (var recovered = await BraidDatabase.OpenWithStorageAsync(path, options, recoveredIo))
                    {
                        var names = await recovered.QueryAsync("MATCH (p:Person) RETURN p.name AS name ORDER BY name");
                        Assert.That(names.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "FaultNode", "SeedNode" }).Or.EqualTo(new[] { "SeedNode" }),
                            $"{kind}/{timing}/op{faultAt}");
                        if (!(await recovered.CheckAsync()).IsHealthy) await recovered.CheckpointAsync();
                        Assert.That((await recovered.CheckAsync()).IsHealthy, Is.True, $"{kind}/{timing}/op{faultAt}");
                    }

                    var secondIo = new FaultInjectingStorageIo(recoveredIo.ExportFiles());
                    await using (var second = await BraidDatabase.OpenWithStorageAsync(path, options, secondIo, readOnly: true))
                    {
                        Assert.That((await second.QueryAsync("MATCH (p:Person) RETURN count(*) AS c")).Rows[0].Get<long>("c"), Is.EqualTo(1).Or.EqualTo(2));
                        Assert.That((await second.CheckAsync()).IsHealthy, Is.True, $"{kind}/{timing}/op{faultAt}");
                    }
                }
            }
        }
    }

    [Test]
    public async Task V1EncryptedKeyProviderAndRawKeySupportRotation()
    {
        using var directory = new TempDirectory("enc-provider");
        var path = directory.Combine("provider.braid");
        var provider = new MapKeyProvider(("k1", 1, KeyBytes(0x11)), ("k1", 2, KeyBytes(0x22)));
        var optionsV1 = new BraidOptions { Encryption = new BraidEncryptionOptions { KeyProvider = provider, KeyId = "k1", KeyVersion = 1 } };
        await using (var db = await BraidDatabase.OpenAsync(path, optionsV1))
        {
            await db.QueryAsync("CREATE (p:Person {name: 'ProviderAlice'}) RETURN p");
            await db.CheckpointAsync();
        }

        var wrongProvider = new MapKeyProvider(("k1", 1, KeyBytes(0x99)));
        var wrong = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions
            {
                Encryption = new BraidEncryptionOptions { KeyProvider = wrongProvider, KeyId = "k1", KeyVersion = 1 }
            }));
        Assert.That(wrong!.Code, Is.EqualTo("BRAID-CRYPTO-001"));

        await using (var reopened = await BraidDatabase.OpenReadOnlyAsync(path, new BraidOptions
        {
            Encryption = new BraidEncryptionOptions { KeyProvider = provider, KeyId = "k1", KeyVersion = 1 }
        }))
        {
            Assert.That((await reopened.QueryAsync("MATCH (p:Person) RETURN count(*) AS c")).Rows[0].Get<long>("c"), Is.EqualTo(1));
        }

        var rotatedPath = directory.Combine("rotated.braid");
        await BraidDatabase.ReEncryptAsync(path, rotatedPath,
            new BraidOptions { Encryption = new BraidEncryptionOptions { KeyProvider = provider, KeyId = "k1", KeyVersion = 1 } },
            new BraidOptions { Encryption = new BraidEncryptionOptions { KeyProvider = provider, KeyId = "k1", KeyVersion = 2 } });
        await using (var rotated = await BraidDatabase.OpenReadOnlyAsync(rotatedPath, new BraidOptions
        {
            Encryption = new BraidEncryptionOptions { KeyProvider = provider, KeyId = "k1", KeyVersion = 2 }
        }))
        {
            Assert.That((await rotated.QueryAsync("MATCH (p:Person) RETURN count(*) AS c")).Rows[0].Get<long>("c"), Is.EqualTo(1));
        }

        var rawKeyPath = directory.Combine("rawkey.braid");
        var rawOptions = new BraidOptions { Encryption = new BraidEncryptionOptions { Key = KeyBytes(0x33) } };
        await using (var raw = await BraidDatabase.OpenAsync(rawKeyPath, rawOptions))
        {
            await raw.QueryAsync("CREATE (p:Person {name: 'RawKeyBob'}) RETURN p");
            await raw.CheckpointAsync();
        }

        await using (var rawRead = await BraidDatabase.OpenReadOnlyAsync(rawKeyPath, new BraidOptions { Encryption = new BraidEncryptionOptions { Key = KeyBytes(0x33) } }))
        {
            Assert.That((await rawRead.QueryAsync("MATCH (p:Person) RETURN count(*) AS c")).Rows[0].Get<long>("c"), Is.EqualTo(1));
        }

        var badConfig = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.OpenAsync(directory.Combine("bad.braid"), new BraidOptions { Encryption = new BraidEncryptionOptions() }));
        Assert.That(badConfig!.Code, Is.EqualTo("BRAID-CRYPTO-004"));
        var badKey = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await BraidDatabase.OpenAsync(directory.Combine("badkey.braid"), new BraidOptions { Encryption = new BraidEncryptionOptions { Key = [1, 2, 3] } }));
        Assert.That(badKey!.Code, Is.EqualTo("BRAID-CRYPTO-004"));
    }

    [Test]
    public async Task PagedEncryptedDatabaseRoundTripsBackupRestoreCompactionReEncryptAndHidesPlaintext()
    {
        using var directory = new TempDirectory("enc-paged");
        var path = directory.Combine("paged.braid");
        var backup = directory.Combine("paged.backup.braid");
        var restored = directory.Combine("paged.restored.braid");
        var rotated = directory.Combine("paged.rotated.braid");
        var plain = directory.Combine("paged.plain.braid");
        var encryption = Passphrase();
        const string secret = "PAGED-SECRET-VALUE-13579";
        var options = new PagedGraphOptions
        {
            MemoryBudgetBytes = 64 * 1024,
            Encryption = encryption,
            Durability = DurabilityMode.Normal,
            WalCheckpointThresholdBytes = 16 * 1024 * 1024
        };

        await using (var db = await PagedGraphDatabase.OpenAsync(path, options))
        {
            await using (var tx = await db.BeginWriteAsync())
            {
                var alice = tx.AllocateNodeId();
                var bob = tx.AllocateNodeId();
                tx.PutNode(new PagedNode(alice, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Alice") }, 1));
                tx.PutNode(new PagedNode(bob, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From(secret) }, 1));
                var rel = tx.AllocateRelationshipId();
                tx.PutRelationship(new PagedRelationship(rel, 1, 1, alice, bob, new Dictionary<int, GraphValue> { [2] = GraphValue.From(2024L) }));
                await tx.CommitAsync();
            }

            Assert.That(db.ScanNodesByLabel(1).Count(), Is.EqualTo(2));
            await db.CheckpointAsync();
            await db.BackupAsync(backup);
        }

        AssertNoPlaintext(path, secret, "Alice");
        AssertNoPlaintext(backup, secret, "Alice");
        Assert.That(File.Exists(path + "-pwal"), Is.True);
        AssertNoPlaintext(path + "-pwal", secret, "Alice");

        var missing = await Assert.ThrowsAsync<BraidCryptoException>(async () => await PagedGraphDatabase.OpenAsync(path, new PagedGraphOptions(), readOnly: true));
        Assert.That(missing!.Code, Is.EqualTo("BRAID-CRYPTO-002"));
        var wrong = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await PagedGraphDatabase.OpenAsync(path, new PagedGraphOptions { Encryption = Passphrase("wrong") }, readOnly: true));
        Assert.That(wrong!.Code, Is.EqualTo("BRAID-CRYPTO-001"));

        await using (var readOnly = await PagedGraphDatabase.OpenAsync(path, options, readOnly: true))
        {
            Assert.That(readOnly.ReadOnly, Is.True);
            Assert.That(readOnly.TryGetNode(2, out var node), Is.True);
            Assert.That(node!.Properties[1].AsString(), Is.EqualTo(secret));
            Assert.That(readOnly.GetOutgoing(1).Single().TargetId, Is.EqualTo(2));
            await Assert.ThrowsAsync<UnsupportedFeatureException>(async () => await readOnly.BeginWriteAsync());
        }

        await using (var writable = await PagedGraphDatabase.OpenAsync(path, options))
        {
            await writable.CompactAsync();
            Assert.That(writable.ScanNodesByLabel(1).Count(), Is.EqualTo(2));
            await writable.BackupAsync(backup);
        }

        AssertNoPlaintext(path, secret, "Alice");
        AssertNoPlaintext(backup, secret, "Alice");

        var missingBackup = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await PagedGraphDatabase.RestoreAsync(backup, restored));
        Assert.That(missingBackup!.Code, Is.EqualTo("BRAID-CRYPTO-002"));
        await PagedGraphDatabase.RestoreAsync(backup, restored, options);
        await using (var restoredDb = await PagedGraphDatabase.OpenAsync(restored, options, readOnly: true))
        {
            Assert.That(restoredDb.ScanNodesByLabel(1).Count(), Is.EqualTo(2));
        }

        var newEncryption = Passphrase("paged rotated passphrase");
        var destOptions = new PagedGraphOptions { MemoryBudgetBytes = 64 * 1024, Encryption = newEncryption };
        await PagedGraphDatabase.ReEncryptAsync(restored, rotated, options, destOptions);
        await using (var rotatedDb = await PagedGraphDatabase.OpenAsync(rotated, destOptions, readOnly: true))
        {
            Assert.That(rotatedDb.ScanNodesByLabel(1).Count(), Is.EqualTo(2));
        }

        var oldKey = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await PagedGraphDatabase.OpenAsync(rotated, options, readOnly: true));
        Assert.That(oldKey!.Code, Is.EqualTo("BRAID-CRYPTO-001"));
        var destExists = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await PagedGraphDatabase.ReEncryptAsync(restored, rotated, options, destOptions));
        Assert.That(destExists!.Code, Is.EqualTo("BRAID-CRYPTO-006"));

        await PagedGraphDatabase.ReEncryptAsync(rotated, plain, destOptions, destinationOptions: null);
        await using (var plainDb = await PagedGraphDatabase.OpenAsync(plain, new PagedGraphOptions { MemoryBudgetBytes = 64 * 1024 }, readOnly: true))
        {
            Assert.That(plainDb.ScanNodesByLabel(1).Count(), Is.EqualTo(2));
        }

        var optionsOnPlain = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await PagedGraphDatabase.OpenAsync(plain, new PagedGraphOptions { Encryption = encryption }, readOnly: true));
        Assert.That(optionsOnPlain!.Code, Is.EqualTo("BRAID-CRYPTO-003"));
    }

    [Test]
    public async Task PagedEncryptedPageManifestAndMetadataTamperingFailClosed()
    {
        using var directory = new TempDirectory("enc-paged-tamper");
        var path = directory.Combine("tamper.braid");
        var encryption = Passphrase();
        var options = new PagedGraphOptions { MemoryBudgetBytes = 64 * 1024, Encryption = encryption };
        await using (var db = await PagedGraphDatabase.OpenAsync(path, options))
        {
            await using var tx = await db.BeginWriteAsync();
            var id = tx.AllocateNodeId();
            tx.PutNode(new PagedNode(id, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("PagedTamper") }, 1));
            await tx.CommitAsync();
            await db.CheckpointAsync();
        }

        var original = File.ReadAllBytes(path);

        // Header metadata tamper.
        var metadataTampered = (byte[])original.Clone();
        metadataTampered[PagedStorageFormat.CryptoOffset + 20] ^= 0x01;
        File.WriteAllBytes(path, metadataTampered);
        var metadataFailure = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await PagedGraphDatabase.OpenAsync(path, options, readOnly: true));
        Assert.That(metadataFailure!.Code, Is.EqualTo("BRAID-CRYPTO-001"));

        // Manifest keyed MAC tamper in both slots -> no valid manifest.
        var manifestTampered = (byte[])original.Clone();
        var generation = BitConverter.ToUInt64(original, PagedStorageFormat.ManifestOffset + 4);
        var primarySlot = (int)((generation - 1) % PagedStorageFormat.ManifestSlotCount);
        manifestTampered[PagedStorageFormat.ManifestOffset + primarySlot * PagedStorageFormat.ManifestSlotSize + 4] ^= 0x01;
        manifestTampered[PagedStorageFormat.ManifestOffset + (1 - primarySlot) * PagedStorageFormat.ManifestSlotSize + 4] ^= 0x01;
        File.WriteAllBytes(path, manifestTampered);
        await Assert.ThrowsAsync<CorruptDatabaseException>(async () =>
            await PagedGraphDatabase.OpenAsync(path, options, readOnly: true));

        // Active root page ciphertext tamper must fail AEAD authentication.
        var pageTampered = (byte[])original.Clone();
        var rootPageId = BitConverter.ToUInt64(original, PagedStorageFormat.ManifestOffset + primarySlot * PagedStorageFormat.ManifestSlotSize + 12);
        var rootOffset = checked((int)(rootPageId * PagedStorageFormat.PageSize) + PagedStorageFormat.PageHeaderSize);
        pageTampered[rootOffset] ^= 0x80;
        File.WriteAllBytes(path, pageTampered);
        var pageFailure = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await PagedGraphDatabase.OpenAsync(path, options, readOnly: true));
        Assert.That(pageFailure!.Code, Is.EqualTo("BRAID-CRYPTO-001"));
    }

    [Test]
    public async Task PagedEncryptedWALReplayAndRawKeyProviderWork()
    {
        using var directory = new TempDirectory("enc-paged-wal");
        var path = directory.Combine("wal.braid");
        var provider = new MapKeyProvider(("paged-key", 1, KeyBytes(0x44)));
        var options = new PagedGraphOptions
        {
            MemoryBudgetBytes = 64 * 1024,
            Encryption = new BraidEncryptionOptions { KeyProvider = provider, KeyId = "paged-key", KeyVersion = 1 },
            Durability = DurabilityMode.Full,
            WalCheckpointThresholdBytes = 16 * 1024 * 1024
        };
        await using (var db = await PagedGraphDatabase.OpenAsync(path, options))
        {
            await using var tx = await db.BeginWriteAsync();
            var id = tx.AllocateNodeId();
            tx.PutNode(new PagedNode(id, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("WalSecretPaged") }, 1));
            await tx.CommitAsync();
        }

        AssertNoPlaintext(path, "WalSecretPaged");
        Assert.That(File.Exists(path + "-pwal"), Is.True);
        await using (var reopened = await PagedGraphDatabase.OpenAsync(path, options))
        {
            Assert.That(reopened.ScanNodesByLabel(1).Single().Properties[1].AsString(), Is.EqualTo("WalSecretPaged"));
        }

        var wrong = new MapKeyProvider(("paged-key", 1, KeyBytes(0x45)));
        var failure = await Assert.ThrowsAsync<BraidCryptoException>(async () =>
            await PagedGraphDatabase.OpenAsync(path, new PagedGraphOptions
            {
                MemoryBudgetBytes = 64 * 1024,
                Encryption = new BraidEncryptionOptions { KeyProvider = wrong, KeyId = "paged-key", KeyVersion = 1 }
            }, readOnly: true));
        Assert.That(failure!.Code, Is.EqualTo("BRAID-CRYPTO-001"));
    }

    [Test]
    public async Task CliEncryptedCommandsUsePasswordFileEnvironmentAndKeyFileWithoutLeakingSecrets()
    {
        using var directory = new TempDirectory("enc-cli");
        var passFile = directory.Combine("pass.txt");
        const string passphrase = "cli test passphrase";
        File.WriteAllText(passFile, passphrase + "\n");
        var dbPath = directory.Combine("cli.braid");
        var backupPath = directory.Combine("cli.backup.braid");
        var restoredPath = directory.Combine("cli.restored.braid");
        const string secret = "CLI-SECRET-TOKEN-2468";

        var create = await InvokeCliAsync(["create", dbPath, "--passphrase-file", passFile]);
        Assert.That(create.Code, Is.EqualTo(0), create.Error);
        var write = await InvokeCliAsync(["query", dbPath, $"CREATE (p:Person {{name: 'CliSecret', token: '{secret}'}}) RETURN p.name AS name", "--write", "--passphrase-file", passFile]);
        Assert.That(write.Code, Is.EqualTo(0), write.Error);
        AssertNoPlaintext(dbPath, secret, "CliSecret");

        var noKey = await InvokeCliAsync(["query", dbPath, "MATCH (p:Person) RETURN p.name AS name"]);
        Assert.That(noKey.Code, Is.EqualTo(1));
        Assert.That(noKey.Error, Does.Contain("BRAID-CRYPTO-002"));

        var wrongFile = directory.Combine("wrong.txt");
        File.WriteAllText(wrongFile, "wrong passphrase\n");
        var wrong = await InvokeCliAsync(["query", dbPath, "MATCH (p:Person) RETURN p.name AS name", "--passphrase-file", wrongFile]);
        Assert.That(wrong.Code, Is.EqualTo(1));
        Assert.That(wrong.Error, Does.Contain("BRAID-CRYPTO-001").And.Not.Contain(passphrase));

        var backup = await InvokeCliAsync(["backup", dbPath, backupPath, "--passphrase-file", passFile]);
        Assert.That(backup.Code, Is.EqualTo(0), backup.Error);
        AssertNoPlaintext(backupPath, secret, "CliSecret");
        var restore = await InvokeCliAsync(["restore", backupPath, restoredPath, "--passphrase-file", passFile]);
        Assert.That(restore.Code, Is.EqualTo(0), restore.Error);

        Environment.SetEnvironmentVariable("BRAID_TEST_ENCRYPTION_PASSPHRASE", passphrase);
        try
        {
            var envQuery = await InvokeCliAsync(["query", restoredPath, "MATCH (p:Person) RETURN p.token AS token", "--passphrase-env", "BRAID_TEST_ENCRYPTION_PASSPHRASE", "--json"]);
            Assert.That(envQuery.Code, Is.EqualTo(0), envQuery.Error);
            Assert.That(JsonNode.Parse(envQuery.Output)![0]!["token"]!.GetValue<string>(), Is.EqualTo(secret));
            Assert.That(envQuery.Output, Does.Not.Contain(passphrase));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BRAID_TEST_ENCRYPTION_PASSPHRASE", null);
        }

        var keyFile = directory.Combine("key.bin");
        File.WriteAllBytes(keyFile, KeyBytes(0x66));
        var keyDb = directory.Combine("keyed.braid");
        var keyCreate = await InvokeCliAsync(["create", keyDb, "--key-file", keyFile]);
        Assert.That(keyCreate.Code, Is.EqualTo(0), keyCreate.Error);
        var keyInfo = await InvokeCliAsync(["info", keyDb, "--key-file", keyFile, "--json"]);
        Assert.That(keyInfo.Code, Is.EqualTo(0), keyInfo.Error);
        Assert.That(JsonNode.Parse(keyInfo.Output)!["healthy"]!.GetValue<bool>(), Is.True);
    }

    [Test]
    public async Task LegacyImportSupportsEncryptedDestinationWithoutModifyingSource()
    {
        using var directory = new TempDirectory("enc-legacy");
        var source = Path.Combine(RepositoryPaths.LegacyFixturesDirectory, "rich-valid.sliccdb");
        var sourceBytes = File.ReadAllBytes(source);
        var destination = directory.Combine("encrypted-import.braid");
        var encryption = Passphrase();
        var result = await SliccDbImporter.ImportAsync(source, destination, new LegacyImportOptions { Encryption = encryption });
        Assert.That(result.ImportedNodes, Is.EqualTo(4));
        Assert.That(result.ImportedRelationships, Is.EqualTo(5));
        Assert.That(File.ReadAllBytes(source), Is.EqualTo(sourceBytes));
        AssertNoPlaintext(destination, "Dana", "Eli", "KNOWS");

        var missing = await Assert.ThrowsAsync<BraidCryptoException>(async () => await BraidDatabase.OpenReadOnlyAsync(destination));
        Assert.That(missing!.Code, Is.EqualTo("BRAID-CRYPTO-002"));
        await using var db = await BraidDatabase.OpenReadOnlyAsync(destination, new BraidOptions { Encryption = encryption });
        var names = await db.QueryAsync("MATCH (p:Person) RETURN p.Name AS name ORDER BY name");
        Assert.That(names.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Dana", "Eli", "Fay" }));
    }

    [Test]
    public async Task StudioOpensEncryptedDatabaseWithOptionalPassphrase()
    {
        using var directory = new TempDirectory("enc-studio");
        var dbPath = directory.Combine("studio-enc.braid");
        var encryption = Passphrase();
        await using (var db = await BraidDatabase.OpenAsync(dbPath, new BraidOptions { Encryption = encryption }))
        {
            await db.QueryAsync("CREATE (p:Person {name: 'StudioSecret'}) RETURN p");
            await db.CheckpointAsync();
        }

        await using var handle = await StudioApplication.StartAsync("http://127.0.0.1:0");
        using var client = new HttpClient { BaseAddress = new Uri(handle.BaseAddress) };
        var missing = await PostAsync(client, "/api/open", new { path = dbPath, write = false });
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(JsonNode.Parse(await missing.Content.ReadAsStringAsync())!["error"]!.GetValue<string>(), Is.EqualTo("BRAID-CRYPTO-002"));

        var wrong = await PostAsync(client, "/api/open", new { path = dbPath, write = false, passphrase = "wrong" });
        Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(JsonNode.Parse(await wrong.Content.ReadAsStringAsync())!["error"]!.GetValue<string>(), Is.EqualTo("BRAID-CRYPTO-001"));

        var open = await PostAsync(client, "/api/open", new { path = dbPath, write = false, passphrase = encryption.Passphrase });
        Assert.That(open.StatusCode, Is.EqualTo(HttpStatusCode.OK), await open.Content.ReadAsStringAsync());
        var graph = JsonNode.Parse(await client.GetStringAsync("/api/graph?limit=10"))!;
        Assert.That(graph["nodes"]!.AsArray(), Has.Count.EqualTo(1));
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string uri, object body)
        => client.PostAsync(uri, new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    private sealed class MapKeyProvider : IBraidKeyProvider
    {
        private readonly Dictionary<(string KeyId, int Version), byte[]> _keys = new();

        public MapKeyProvider(params (string KeyId, int Version, byte[] Key)[] keys)
        {
            foreach (var (keyId, version, key) in keys) _keys[(keyId, version)] = key;
        }

        public BraidKey GetKey(string keyId, int keyVersion, CancellationToken cancellationToken = default)
            => new(keyId, keyVersion, _keys[(keyId, keyVersion)]);
    }
}
