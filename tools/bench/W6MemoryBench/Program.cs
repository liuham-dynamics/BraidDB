using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BraidDB;
using BraidDB.Internal;
using BraidDB.Internal.Storage.Paged;
using BraidDB.Model;
using BraidDB.Values;

// W6 larger-than-memory acceptance smoke: paged engine with configured page-cache memory budget, dataset >1.5x
// budget, streaming read/update/checkpoint/compaction/backup/restore/reopen, bounded cache.
var budgetMb = GetDoubleArg("--budget-mb", 0.5);
var nodeCount = GetIntArg("--nodes", 2500);
var valueBytes = GetIntArg("--value-bytes", 240);
var updates = GetIntArg("--updates", 100);
var outPath = GetArg("--out");
var encrypted = Environment.GetCommandLineArgs().Any(arg => string.Equals(arg, "--encrypt", StringComparison.OrdinalIgnoreCase));
var budgetBytes = Math.Max(PagedStorageFormat.PageSize, (long)(budgetMb * 1024 * 1024));
var workDir = Path.Combine(Path.GetTempPath(), "braid-w6-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workDir);
var dbPath = Path.Combine(workDir, "w6.braid");
var backupPath = Path.Combine(workDir, "w6.backup.braid");
var restoredPath = Path.Combine(workDir, "w6.restored.braid");
var options = new PagedGraphOptions
{
    MemoryBudgetBytes = budgetBytes,
    Durability = DurabilityMode.Full,
    WalCheckpointThresholdBytes = Math.Max(64 * 1024, budgetBytes / 2),
    Encryption = encrypted ? new BraidEncryptionOptions { Passphrase = "w6-local-benchmark-passphrase", KdfIterations = 10_000 } : null
};
var payload = new string('v', valueBytes);
try
{
    var total = Stopwatch.StartNew();
    long fileBytes;
    long backupBytes;
    long cacheEvictionsDuringRead;
    long cacheEvictionsDuringUpdate;
    int scannedCount;
    int restoredCount;

    await using (var db = PagedGraphDatabase.Open(dbPath, options))
    {
        var ingest = Stopwatch.StartNew();
        for (var start = 0; start < nodeCount; start += 250)
        {
            await using var tx = await db.BeginWriteAsync();
            var end = Math.Min(nodeCount, start + 250);
            for (var i = start; i < end; i++)
            {
                var id = tx.AllocateNodeId();
                tx.PutNode(new NodeRecord(id, 1, [1], new Dictionary<int, GraphValue>
                {
                    [1] = GraphValue.From("Node-" + i.ToString(CultureInfo.InvariantCulture)),
                    [2] = GraphValue.From(payload)
                }, 1));
            }

            await tx.CommitAsync();
        }

        ingest.Stop();
        fileBytes = new FileInfo(dbPath).Length;
        if (fileBytes < (long)(budgetBytes * 1.5))
            throw new InvalidOperationException($"W6 dataset size {fileBytes} is not >1.5x configured budget {budgetBytes}.");

        var evictionsBeforeRead = db.CacheEvictions;
        var read = Stopwatch.StartNew();
        scannedCount = 0;
        foreach (var node in db.ScanNodesByLabel(1))
        {
            if (node.Properties[1].AsString().Length == 0) throw new InvalidOperationException("empty node name");
            if (node.Properties[2].AsString().Length != valueBytes) throw new InvalidOperationException("payload length mismatch");
            scannedCount++;
        }

        read.Stop();
        cacheEvictionsDuringRead = db.CacheEvictions - evictionsBeforeRead;

        var update = Stopwatch.StartNew();
        var updateIds = Enumerable.Range(0, Math.Min(updates, nodeCount)).Select(i => new NodeId((ulong)(1 + ((i * 37) % nodeCount)))).Distinct().ToArray();
        foreach (var chunk in updateIds.Chunk(25))
        {
            await using var tx = await db.BeginWriteAsync();
            foreach (var id in chunk)
            {
                if (!db.TryGetNode(id, out var node) || node is null) throw new InvalidOperationException($"missing node {id.Value}");
                tx.PutNode(node.WithVersion(2).WithProperty(1, GraphValue.From("Updated-" + id.Value.ToString(CultureInfo.InvariantCulture))));
            }

            await tx.CommitAsync();
        }

        update.Stop();
        cacheEvictionsDuringUpdate = db.CacheEvictions - evictionsBeforeRead - cacheEvictionsDuringRead;

        await db.CheckpointAsync();
        var finalEvictions = db.CacheEvictions;
        await db.CompactAsync();
        var compactedBytes = new FileInfo(dbPath).Length;
        await db.BackupAsync(backupPath);
        backupBytes = new FileInfo(backupPath).Length;
        await PagedGraphDatabase.RestoreAsync(backupPath, restoredPath, options);
        await using (var restored = PagedGraphDatabase.Open(restoredPath, options, readOnly: true))
        {
            restoredCount = restored.ScanNodesByLabel(1).Count();
        }
        Console.WriteLine($"W6 ingest: {nodeCount} nodes in {ingest.Elapsed.TotalMilliseconds:F1} ms; file={fileBytes} B ({fileBytes / (double)budgetBytes:F2}x budget={budgetBytes} B), cachePages={db.CacheCapacityPages}, cacheEvictions={db.CacheEvictions}");
        Console.WriteLine($"W6 read: {scannedCount} nodes in {read.Elapsed.TotalMilliseconds:F1} ms; readEvictions={cacheEvictionsDuringRead}");
        Console.WriteLine($"W6 update: {updateIds.Length} nodes in {update.Elapsed.TotalMilliseconds:F1} ms; updateEvictions={cacheEvictionsDuringUpdate}");
        Console.WriteLine($"W6 checkpoint+compact+backup+restore: compacted={compactedBytes} B backup={backupBytes} B restoredCount={restoredCount}");
        total.Stop();
        if (compactedBytes < (long)(budgetBytes * 1.5))
            throw new InvalidOperationException($"W6 compacted live dataset {compactedBytes} is not >1.5x configured budget {budgetBytes}.");
        if (scannedCount != nodeCount || restoredCount != nodeCount)
            throw new InvalidOperationException($"W6 count mismatch scanned={scannedCount} restored={restoredCount} expected={nodeCount}");

        var report = new W6Report
        {
            Status = "ok",
            Encrypted = encrypted,
            BudgetBytes = budgetBytes,
            CacheCapacityPages = db.CacheCapacityPages,
            NodeCount = nodeCount,
            ValueBytes = valueBytes,
            IngestMs = Math.Round(ingest.Elapsed.TotalMilliseconds, 2),
            ReadMs = Math.Round(read.Elapsed.TotalMilliseconds, 2),
            UpdateMs = Math.Round(update.Elapsed.TotalMilliseconds, 2),
            FileBytes = fileBytes,
            CompactedBytes = compactedBytes,
            BackupBytes = backupBytes,
            DatasetToBudgetRatio = Math.Round(fileBytes / (double)budgetBytes, 2),
            CacheEvictions = finalEvictions,
            CacheEvictionsDuringRead = cacheEvictionsDuringRead,
            CacheEvictionsDuringUpdate = cacheEvictionsDuringUpdate,
            TotalMs = Math.Round(total.Elapsed.TotalMilliseconds, 2),
            PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
            ManagedHeapBytesAfterCollect = GC.GetTotalMemory(forceFullCollection: true)
        };
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var fullOut = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            await File.WriteAllTextAsync(fullOut, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }) + Environment.NewLine);
        }

        Console.WriteLine($"W6 OK: budget={budgetBytes} B cachePages={report.CacheCapacityPages} fileRatio={report.DatasetToBudgetRatio}x total={report.TotalMs} ms");
    }

    return 0;
}
finally
{
    try { Directory.Delete(workDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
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

static double GetDoubleArg(string name, double fallback)
    => double.TryParse(GetArg(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;

internal sealed class W6Report
{
    public required string Status { get; init; }
    public required bool Encrypted { get; init; }
    public required long BudgetBytes { get; init; }
    public required int CacheCapacityPages { get; init; }
    public required int NodeCount { get; init; }
    public required int ValueBytes { get; init; }
    public required double IngestMs { get; init; }
    public required double ReadMs { get; init; }
    public required double UpdateMs { get; init; }
    public required long FileBytes { get; init; }
    public required long CompactedBytes { get; init; }
    public required long BackupBytes { get; init; }
    public required double DatasetToBudgetRatio { get; init; }
    public required long CacheEvictions { get; init; }
    public required long CacheEvictionsDuringRead { get; init; }
    public required long CacheEvictionsDuringUpdate { get; init; }
    public required double TotalMs { get; init; }
    public required long PeakWorkingSetBytes { get; init; }
    public required long ManagedHeapBytesAfterCollect { get; init; }
}
