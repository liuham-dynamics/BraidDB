using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using BraidDB;
using BraidDB.Benchmarks;

// Local W1-W4/W7 smoke benchmark host using only public BraidDB APIs.
// W6 larger-than-memory measurements are provided by the separate paged-engine harness (tools/bench/W6MemoryBench).
var nodesCount = GetIntArg("--nodes", 2000);
var edgesCount = GetIntArg("--edges", 8000);
var iterations = GetIntArg("--iterations", 40);
var writers = GetIntArg("--writers", 16);
var outPath = GetArg("--out");
var workDirectory = Path.Combine(Path.GetTempPath(), "braid-bench-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workDirectory);
var model = BraidDB.Generated.GeneratedGraphModel.Build();
var random = new Random(42);

var result = new BenchmarkReport
{
    Status = "local-smoke",
    Environment = new EnvironmentInfo(
        System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
        System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        Environment.ProcessorCount,
        Environment.MachineName),
    Config = new BenchmarkConfig(nodesCount, edgesCount, iterations, writers)
};

try
{
    // W1: bulk ingest (chunked transactions; computed PKs; generated AOT mapper).
    var w1Path = Path.Combine(workDirectory, "w1.braid");
    var people = new BenchPerson[nodesCount];
    for (var i = 0; i < nodesCount; i++)
        people[i] = new BenchPerson { Id = Guid.NewGuid(), Name = "Person-" + i.ToString(CultureInfo.InvariantCulture), Age = 20 + (i % 50) };
    var edges = new (int Source, int Target, int Since)[edgesCount];
    for (var i = 0; i < edgesCount; i++)
    {
        var source = random.Next(nodesCount);
        var target = random.Next(nodesCount - 1);
        if (target >= source) target++;
        edges[i] = (source, target, 2010 + (i % 10));
    }

    long w1WalBytes;
    await using (var db = await BraidDatabase.OpenAsync(w1Path, new BraidOptions { Model = model, Durability = DurabilityMode.Full }))
    {
        var stopwatch = Stopwatch.StartNew();
        foreach (var chunk in people.Chunk(500))
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddRangeAsync(chunk);
            await tx.CommitAsync();
        }

        foreach (var chunk in edges.Chunk(2000))
        {
            await using var tx = await db.BeginWriteAsync();
            foreach (var (source, target, since) in chunk)
                await tx.RelateAsync(people[source], people[target], new BenchKnows { Since = since });
            await tx.CommitAsync();
        }

        stopwatch.Stop();
        var elapsed = stopwatch.Elapsed.TotalMilliseconds;
        await db.CheckpointAsync();
        var fileBytes = new FileInfo(w1Path).Length;
        w1WalBytes = new FileInfo(w1Path + "-wal").Length;
        result.W1 = new W1Result(
            elapsed,
            nodesCount,
            edgesCount,
            Math.Round(nodesCount / (elapsed / 1000.0), 0),
            Math.Round(edgesCount / (elapsed / 1000.0), 0),
            fileBytes,
            Process.GetCurrentProcess().PeakWorkingSet64);

        // W2: 1-3 hop expansions from deterministic seeds.
        result.W2 = [];
        for (var hop = 1; hop <= 3; hop++)
        {
            var samples = new double[iterations];
            long rows = 0;
            for (var i = 0; i < iterations; i++)
            {
                var seed = people[(i * 7919) % nodesCount];
                var t0 = Stopwatch.GetTimestamp();
                rows += await CountHopsAsync(db, seed, hop);
                samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }

            result.W2.Add(DescribeLatency($"W2 {hop}-hop", samples, iterations, rows / (double)iterations));
        }

        // W3: point key and indexed property lookups.
        var keySamples = new double[iterations * 4];
        long keyHits = 0;
        for (var i = 0; i < keySamples.Length; i++)
        {
            var seed = people[(i * 104729) % nodesCount];
            var t0 = Stopwatch.GetTimestamp();
            if (await db.GetAsync<BenchPerson>(seed.Id) is not null) keyHits++;
            keySamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }

        var keyLookup = DescribeLatency("W3 key lookup", keySamples, keySamples.Length, keyHits);
        var propertySamples = new double[iterations];
        long propertyHits = 0;
        for (var i = 0; i < iterations; i++)
        {
            var seed = people[(i * 3571) % nodesCount];
            var t0 = Stopwatch.GetTimestamp();
            propertyHits += await db.From<BenchPerson>().Where(person => person.Name == seed.Name).CountAsync();
            propertySamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }

        var propertyLookup = DescribeLatency("W3 indexed property", propertySamples, iterations, propertyHits);
        result.W3 = new W3Result(keyLookup, propertyLookup);
    }

    // W4: sequential vs concurrent API writers (Full durability, default group-commit window).
    var sequentialCommits = writers * 2;
    result.W4 = new W4Result(
        await RunSequentialCommitsAsync(Path.Combine(workDirectory, "w4-seq.braid"), model, sequentialCommits),
        await RunConcurrentCommitsAsync(Path.Combine(workDirectory, "w4-par.braid"), model, writers, 2));

    // W7: readers + writer + checkpoint stress smoke.
    result.W7 = await RunStressAsync(Path.Combine(workDirectory, "w7.braid"), model, writers);
    result.W5 = new W5Result("covered-by-existing-matrices", "StorageFaultTests (WAL/checkpoint/backup/restore boundaries), IndexTests fault matrices, ProcessKillMatrix (real child-process kill/reopen idempotence).");
    result.W6 = new W6Result("separate-harness", "W6 larger-than-memory measurements are provided by tools/bench/W6MemoryBench (BraidDB.Paged engine).");
    result.W1.WalBytesAfterCheckpoint = w1WalBytes;

    var jsonOptions = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    var json = JsonSerializer.Serialize(result, jsonOptions);
    if (!string.IsNullOrWhiteSpace(outPath))
    {
        var fullOut = Path.GetFullPath(outPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
        await File.WriteAllTextAsync(fullOut, json + Environment.NewLine);
    }

    Console.WriteLine($"W1 ingest: {result.W1.Nodes:n0} nodes / {result.W1.Edges:n0} edges in {result.W1.ElapsedMs:F1} ms ({result.W1.NodesPerSec:n0} nodes/s, {result.W1.EdgesPerSec:n0} edges/s), file={result.W1.FileBytes:n0} B, wal={result.W1.WalBytesAfterCheckpoint} B, peakWS={result.W1.PeakWorkingSetBytes / 1024.0 / 1024.0:F1} MiB");
    foreach (var latency in result.W2) Console.WriteLine($"{latency.Label}: p50={latency.P50Ms:F3} ms p99={latency.P99Ms:F3} ms rows/iter={latency.AverageRows:F1}");
    Console.WriteLine($"W3 key: p50={result.W3.KeyLookup.P50Ms:F3} ms p99={result.W3.KeyLookup.P99Ms:F3} ms; indexed property: p50={result.W3.IndexedProperty.P50Ms:F3} ms p99={result.W3.IndexedProperty.P99Ms:F3} ms");
    Console.WriteLine($"W4 sequential={result.W4.Sequential.CommitsPerSec:F1} commits/s ({result.W4.Sequential.Transactions} txns); concurrent({writers})={result.W4.Concurrent.CommitsPerSec:F1} commits/s ({result.W4.Concurrent.Transactions} txns), ratio={result.W4.ScalingRatio:F2}x");
    Console.WriteLine($"W7 stress: {result.W7.ReaderOperations} reads, {result.W7.Commits} commits, avg read={result.W7.AverageReadMs:F3} ms, errors={result.W7.Errors}");
    Console.WriteLine("W6: covered by tools/bench/W6MemoryBench (paged engine). W5: covered by fault/process-kill matrices.");
    return 0;
}
finally
{
    try { Directory.Delete(workDirectory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

static async Task<long> CountHopsAsync(BraidDatabase db, BenchPerson seed, int hops)
{
    return hops switch
    {
        1 => await db.From<BenchPerson>().Where(p => p.Id == seed.Id).Out<BenchKnows, BenchPerson>().LongCountAsync(),
        2 => await db.From<BenchPerson>().Where(p => p.Id == seed.Id).Out<BenchKnows, BenchPerson>().Out<BenchKnows, BenchPerson>().LongCountAsync(),
        _ => await db.From<BenchPerson>().Where(p => p.Id == seed.Id).Out<BenchKnows, BenchPerson>().Out<BenchKnows, BenchPerson>().Out<BenchKnows, BenchPerson>().LongCountAsync()
    };
}

static LatencyResult DescribeLatency(string label, double[] samples, int count, double averageRows)
{
    Array.Sort(samples);
    return new LatencyResult(
        label,
        count,
        Math.Round(averageRows, 2),
        Math.Round(Percentile(samples, 0.50), 4),
        Math.Round(Percentile(samples, 0.95), 4),
        Math.Round(Percentile(samples, 0.99), 4));
}

static double Percentile(double[] sorted, double percentile)
{
    if (sorted.Length == 0) return 0;
    var index = (int)Math.Clamp(Math.Ceiling(percentile * sorted.Length) - 1, 0, sorted.Length - 1);
    return sorted[index];
}

static async Task<CommitResult> RunSequentialCommitsAsync(string path, GraphModel model, int transactions)
{
    var options = new BraidOptions { Model = model, Durability = DurabilityMode.Full };
    await using var db = await BraidDatabase.OpenAsync(path, options);
    var stopwatch = Stopwatch.StartNew();
    for (var i = 0; i < transactions; i++)
    {
        await using var tx = await db.BeginWriteAsync();
        await tx.AddAsync(new BenchPerson { Id = Guid.NewGuid(), Name = "Seq-" + i.ToString(CultureInfo.InvariantCulture), Age = i });
        await tx.CommitAsync();
    }

    stopwatch.Stop();
    return new CommitResult(transactions, stopwatch.Elapsed.TotalMilliseconds, transactions / (stopwatch.Elapsed.TotalMilliseconds / 1000.0));
}

static async Task<CommitResult> RunConcurrentCommitsAsync(string path, GraphModel model, int writers, int perWriter)
{
    var options = new BraidOptions { Model = model, Durability = DurabilityMode.Full, MaxBatchTxns = 64, MaxBatchDelayMs = 1 };
    await using var db = await BraidDatabase.OpenAsync(path, options);
    var total = writers * perWriter;
    var stopwatch = Stopwatch.StartNew();
    var tasks = Enumerable.Range(0, writers).Select(async writer =>
    {
        for (var i = 0; i < perWriter; i++)
        {
            await using var tx = await db.BeginWriteAsync();
            await tx.AddAsync(new BenchPerson { Id = Guid.NewGuid(), Name = $"Par-{writer}-{i}", Age = i });
            await tx.CommitAsync();
        }
    });
    await Task.WhenAll(tasks);
    stopwatch.Stop();
    return new CommitResult(total, stopwatch.Elapsed.TotalMilliseconds, total / (stopwatch.Elapsed.TotalMilliseconds / 1000.0));
}

static async Task<StressResult> RunStressAsync(string path, GraphModel model, int readers)
{
    var options = new BraidOptions { Model = model, Durability = DurabilityMode.Normal, CheckpointThresholdBytes = 4096, MaxBatchDelayMs = 1 };
    await using var db = await BraidDatabase.OpenAsync(path, options);
    var seed = new BenchPerson { Id = Guid.NewGuid(), Name = "Seed", Age = 1 };
    await using (var tx = await db.BeginWriteAsync())
    {
        await tx.AddAsync(seed);
        await tx.CommitAsync();
    }

    var errors = 0;
    long readerOps = 0;
    long readTicks = 0;
    using var stop = new CancellationTokenSource();
    var readerTasks = Enumerable.Range(0, readers).Select(_ => Task.Run(async () =>
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var t0 = Stopwatch.GetTimestamp();
                await using var read = await db.BeginReadAsync();
                await read.GetAsync<BenchPerson>(seed.Id);
                await read.From<BenchPerson>().Where(person => person.Id == seed.Id).Out<BenchKnows, BenchPerson>().LongCountAsync();
                Interlocked.Add(ref readTicks, Stopwatch.GetTimestamp() - t0);
                Interlocked.Increment(ref readerOps);
                await Task.Yield();
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref errors);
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Interlocked.Increment(ref errors);
        }
    });

    const int writes = 30;
    var writerWatch = Stopwatch.StartNew();
    for (var i = 0; i < writes; i++)
    {
        await using var tx = await db.BeginWriteAsync();
        await tx.AddAsync(new BenchPerson { Id = Guid.NewGuid(), Name = "Stress-" + i.ToString(CultureInfo.InvariantCulture), Age = i });
        await tx.CommitAsync();
    }

    writerWatch.Stop();
    stop.Cancel();
    await Task.WhenAll(readerTasks.Append(checkpointer));
    var healthy = await db.CheckAsync();
    if (!healthy.IsHealthy) errors++;
    var avgReadMs = readerOps == 0 ? 0 : Stopwatch.GetElapsedTime(0, readTicks / readerOps).TotalMilliseconds;
    return new StressResult(
        readerOps,
        writes,
        Math.Round(avgReadMs, 4),
        Math.Round(writes / (writerWatch.Elapsed.TotalMilliseconds / 1000.0), 1),
        errors,
        healthy.IsHealthy);
}

static string? GetArg(string name)
{
    var args = Environment.GetCommandLineArgs();
    for (var i = 0; i < args.Length - 1; i++)
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
    return null;
}

static int GetIntArg(string name, int fallback)
    => int.TryParse(GetArg(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;

internal sealed class BenchmarkReport
{
    public required string Status { get; init; }
    public required EnvironmentInfo Environment { get; init; }
    public required BenchmarkConfig Config { get; init; }
    public W1Result W1 { get; set; } = null!;
    public List<LatencyResult> W2 { get; set; } = [];
    public W3Result W3 { get; set; } = null!;
    public W4Result W4 { get; set; } = null!;
    public W5Result W5 { get; set; } = null!;
    public W6Result W6 { get; set; } = null!;
    public StressResult W7 { get; set; } = null!;
}

internal sealed record EnvironmentInfo(string Os, string Architecture, string Framework, int ProcessorCount, string Machine);
internal sealed record BenchmarkConfig(int Nodes, int Edges, int Iterations, int Writers);
internal sealed record W1Result(double ElapsedMs, int Nodes, int Edges, double NodesPerSec, double EdgesPerSec, long FileBytes, long PeakWorkingSetBytes)
{
    [JsonIgnore]
    public long WalBytesAfterCheckpoint { get; set; }
}
internal sealed record LatencyResult(string Label, int Iterations, double AverageRows, double P50Ms, double P95Ms, double P99Ms);
internal sealed record W3Result(LatencyResult KeyLookup, LatencyResult IndexedProperty);
internal sealed record CommitResult(int Transactions, double ElapsedMs, double CommitsPerSec);
internal sealed record W4Result(CommitResult Sequential, CommitResult Concurrent)
{
    public double ScalingRatio => Sequential.CommitsPerSec == 0 ? 0 : Math.Round(Concurrent.CommitsPerSec / Sequential.CommitsPerSec, 2);
}
internal sealed record W5Result(string Status, string Evidence);
internal sealed record W6Result(string Status, string Reason);
internal sealed record StressResult(long ReaderOperations, int Commits, double AverageReadMs, double WriterCommitsPerSec, int Errors, bool Healthy);
