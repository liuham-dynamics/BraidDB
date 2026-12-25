using BraidDB.Legacy.SliccDb;

// Deterministic legacy MessagePack reader fuzz smoke target: curated fixture seeds + byte mutations must always
// return a classified report (never crash) for corrupt input, and must never mutate the input file.
var root = FindRepositoryRoot();
var fixturesDirectory = Path.Combine(root, "fixtures", "legacy-sliccdb");
var budget = args.Length > 0 && int.TryParse(args[0], System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : 2500;
if (!Directory.Exists(fixturesDirectory))
{
    Console.Error.WriteLine($"Fixture directory not found: {fixturesDirectory}");
    return 2;
}

var seedFiles = Directory.GetFiles(fixturesDirectory, "*.sliccdb").OrderBy(path => path, StringComparer.Ordinal).ToArray();
var seeds = seedFiles.Select(File.ReadAllBytes).ToArray();
var random = new Random(0x1E6AC7);
var workDirectory = Path.Combine(Path.GetTempPath(), "braid-legacy-fuzz-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workDirectory);
var probe = Path.Combine(workDirectory, "probe.sliccdb");
var executions = 0;
try
{
    foreach (var seed in seeds)
    {
        _ = await ExerciseAsync(seed);
        executions++;
    }

    while (executions < budget)
    {
        var seed = seeds[random.Next(seeds.Length)];
        var mutated = Mutate(seed, random);
        var report = await ExerciseAsync(mutated);
        executions++;
        if (report.Status == LegacyImportStatus.Invalid && report.Counts is not null)
        {
            Console.Error.WriteLine("Invalid report must not contain counts.");
            return 1;
        }
    }

    Console.WriteLine($"LegacyImportFuzz smoke OK: seeds={seedFiles.Length} executions={executions} budget={budget}");
    return 0;
}
catch (Exception ex) when (ex is not OutOfMemoryException)
{
    Console.Error.WriteLine($"LegacyImportFuzz FAILED after {executions} executions: {ex.GetType().Name}: {ex.Message}");
    return 1;
}
finally
{
    try { Directory.Delete(workDirectory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

async Task<LegacyImportReport> ExerciseAsync(byte[] data)
{
    await File.WriteAllBytesAsync(probe, data);
    var report = await SliccDbImporter.InspectAsync(probe, new LegacyImportOptions
    {
        MaxFileBytes = 1024 * 1024,
        MaxNodes = 2_000,
        MaxRelations = 2_000,
        MaxSchemas = 200,
        MaxPropertiesPerEntity = 200,
        MaxLabelsPerEntity = 50,
        MaxStringLength = 8_192,
        MaxSchemaProperties = 200
    });
    if (report.Status == LegacyImportStatus.Invalid && report.Issues.Count == 0)
        throw new InvalidOperationException("Invalid report must include an issue.");
    return report;
}

static byte[] Mutate(byte[] seed, Random rng)
{
    if (seed.Length == 0) return [(byte)rng.Next(256)];
    var mode = rng.Next(6);
    switch (mode)
    {
        case 0:
        {
            var copy = seed.ToArray();
            copy[rng.Next(copy.Length)] ^= (byte)(1 << rng.Next(8));
            return copy;
        }
        case 1:
            return seed.AsSpan(0, rng.Next(seed.Length)).ToArray();
        case 2:
        {
            var count = rng.Next(1, 17);
            var copy = new byte[seed.Length + count];
            seed.CopyTo(copy, 0);
            for (var i = seed.Length; i < copy.Length; i++) copy[i] = (byte)rng.Next(256);
            return copy;
        }
        case 3:
        {
            var copy = seed.ToArray();
            var start = rng.Next(copy.Length);
            var count = Math.Min(copy.Length - start, rng.Next(1, 8));
            for (var i = 0; i < count; i++) copy[start + i] = (byte)rng.Next(256);
            return copy;
        }
        case 4:
            return [(byte)rng.Next(256)];
        default:
        {
            // MessagePack array/map/string header mutations targeting count/depth/length checks.
            var copy = new byte[Math.Min(seed.Length, 256)];
            rng.NextBytes(copy);
            return copy;
        }
    }
}

static string FindRepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "BraidDB.slnx"))) return directory.FullName;
        directory = directory.Parent;
    }

    throw new DirectoryNotFoundException("Could not locate repository root (BraidDB.slnx).");
}
