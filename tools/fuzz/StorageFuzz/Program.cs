using System.Text;
using BraidDB;
using BraidDB.Internal;
using BraidDB.Internal.Storage;

// Deterministic storage codec smoke fuzzer. Usage:
//   dotnet run --project tools/fuzz/StorageFuzz -c Release -- --generate fixtures/storage-fuzz
//   dotnet run --project tools/fuzz/StorageFuzz -c Release -- fixtures/storage-fuzz 5000
if (args.Length > 0 && args[0] == "--generate")
{
    var directory = args.Length > 1 ? args[1] : Path.Combine("fixtures", "storage-fuzz");
    GenerateSeeds(directory);
    Console.WriteLine($"Generated storage fuzz seeds in {Path.GetFullPath(directory)}");
    return 0;
}

var seedsDirectory = args.Length > 0 ? args[0] : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "fixtures", "storage-fuzz"));
var budget = args.Length > 1 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 5000;
if (!Directory.Exists(seedsDirectory))
{
    Console.Error.WriteLine($"Seed directory not found: {seedsDirectory}");
    return 2;
}

var seedFiles = Directory.GetFiles(seedsDirectory).Where(path => path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".braid", StringComparison.OrdinalIgnoreCase)).OrderBy(path => path, StringComparer.Ordinal).ToArray();
if (seedFiles.Length == 0)
{
    Console.Error.WriteLine("No seed files found.");
    return 2;
}

var seeds = seedFiles.Select(File.ReadAllBytes).ToArray();
var random = new Random(0x5EED);
var executions = 0;
foreach (var seed in seeds)
{
    Exercise(seed);
    executions++;
}

for (var i = 0; i < budget; i++)
{
    var seed = seeds[random.Next(seeds.Length)];
    var mutated = Mutate(seed, random);
    Exercise(mutated);
    executions++;
}

Console.WriteLine($"StorageFuzz smoke OK: seeds={seedFiles.Length} executions={executions} budget={budget}");
return 0;

static void GenerateSeeds(string directory)
{
    Directory.CreateDirectory(directory);
    var runtime = new ModelRuntime(null);
    var snapshot = GraphSnapshot.Empty(runtime, new IdentifierAllocator());
    snapshot.SetVersion(0);
    DurableStore.BackupToFile(FileStorageIo.Instance, Path.Combine(directory, "valid-minimal.braid"), snapshot, runtime);

    var header = new MainHeader { DatabaseUuid = Guid.NewGuid(), FormatMajor = StorageFormat.FormatMajor, FormatMinor = StorageFormat.FormatMinor, FeatureFlags = StorageFormat.FeatureFlagsWal };
    File.WriteAllBytes(Path.Combine(directory, "valid-main-header.bin"), StorageHeaderCodec.EncodeMainHeader(header));
    File.WriteAllBytes(Path.Combine(directory, "minimal-snapshot.bin"), SnapshotCodec.Encode(snapshot, []));

    var manifest = new ManifestSlot { SlotIndex = 0, Generation = 1, CheckpointLsn = 0, SnapshotOffset = StorageFormat.DataOffset, SnapshotLength = 1, SnapshotCrc32 = 0 };
    File.WriteAllBytes(Path.Combine(directory, "valid-manifest-slot.bin"), StorageHeaderCodec.EncodeManifest(manifest));

    var walHeader = StorageHeaderCodec.EncodeWalHeader(header.DatabaseUuid);
    var transaction = new WalTransaction(1, Array.Empty<WalRecord>());
    var frame = WalCodec.EncodeFrame(new WalFrame(1, 0, [transaction]));
    var fullWal = walHeader.Concat(frame).ToArray();
    File.WriteAllBytes(Path.Combine(directory, "valid-wal-frame.bin"), fullWal);
    File.WriteAllBytes(Path.Combine(directory, "torn-wal-tail.bin"), fullWal.Concat(frame.AsSpan(0, 19).ToArray()).ToArray());
    var corruptHeader = walHeader.ToArray();
    corruptHeader[10] ^= 0xFF;
    File.WriteAllBytes(Path.Combine(directory, "corrupt-wal-header.bin"), corruptHeader.Concat(frame).ToArray());
    var corruptFrame = frame.ToArray();
    corruptFrame[StorageFormat.WalFrameHeaderSize + 5] ^= 0x7F;
    File.WriteAllBytes(Path.Combine(directory, "corrupt-wal-frame.bin"), walHeader.Concat(corruptFrame).ToArray());
}

static byte[] Mutate(byte[] seed, Random random)
{
    var mode = random.Next(5);
    if (seed.Length == 0) return [(byte)random.Next(256)];
    switch (mode)
    {
        case 0:
        {
            var copy = seed.ToArray();
            copy[random.Next(copy.Length)] ^= (byte)(1 << random.Next(8));
            return copy;
        }
        case 1:
            return seed.AsSpan(0, random.Next(seed.Length)).ToArray();
        case 2:
        {
            var copy = new byte[Math.Min(seed.Length + random.Next(1, 24), 1_048_576)];
            seed.CopyTo(copy, 0);
            for (var i = seed.Length; i < copy.Length; i++) copy[i] = (byte)random.Next(256);
            return copy;
        }
        case 3:
        {
            var copy = seed.ToArray();
            var index = random.Next(copy.Length);
            copy[index] = (byte)random.Next(256);
            return copy;
        }
        default:
        {
            var count = random.Next(1, Math.Min(seed.Length, 8) + 1);
            var copy = new byte[seed.Length + count];
            Array.Copy(seed, 0, copy, count, seed.Length);
            for (var i = 0; i < count; i++) copy[i] = (byte)random.Next(256);
            return copy;
        }
    }
}

static void Exercise(byte[] data)
{
    try { _ = StorageHeaderCodec.DecodeMainHeader(data); } catch (Exception ex) when (IsExpected(ex)) { }
    try { _ = StorageHeaderCodec.DecodeWalHeader(data); } catch (Exception ex) when (IsExpected(ex)) { }
    try { _ = WalCodec.DecodeFrames(data); } catch (Exception ex) when (IsExpected(ex)) { }
    try { _ = SnapshotCodec.Decode(data); } catch (Exception ex) when (IsExpected(ex)) { }
    try { _ = BraidDB.Mapping.ModelCatalog.FromBytes(data); } catch (Exception ex) when (IsExpected(ex)) { }
    try { _ = StorageHeaderCodec.TryDecodeManifest(data, 0, out _); } catch (Exception ex) when (IsExpected(ex)) { }
}

static bool IsExpected(Exception ex)
    => ex is CorruptDatabaseException or UnsupportedFormatException or InvalidDataException or ArgumentException
        or ArgumentOutOfRangeException or InvalidOperationException or DecoderFallbackException or OverflowException
        or ModelMismatchException or BraidDB.ModelValidationException or IOException or UnauthorizedAccessException;
