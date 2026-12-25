using System.Diagnostics;
using System.Globalization;
using BraidDB;
using BraidDB.Internal;
using BraidDB.Mapping;
using BraidDB.Model;
using BraidDB.Values;

// Local storage tuning harness: measures copy-on-write snapshot clone allocation, single-entity rollback
// mutation cost, committed single-entity cost, checkpoint cost, recovery time/memory, and bounded-WAL checkpointing
// across dataset sizes.
var sizes = new[] { 1_000, 10_000, 50_000 };
var root = Path.Combine(Path.GetTempPath(), "braid-tuning-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    Console.WriteLine("size,nodes,cloneBytes,rollbackUs,rollbackAllocBytes,commitMs,snapshotBytes,walBytes,openMs,openMemoryMB,recoveredNodes");
    foreach (var size in sizes)
        RunScaling(size, Path.Combine(root, $"scale-{size}.braid"));

    RunBoundedWal(Path.Combine(root, "bounded-wal.braid"));
    return 0;
}
finally
{
    try { Directory.Delete(root, recursive: true); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}

static void RunScaling(int size, string path)
{
    var model = CreateModel();
    var ids = new Guid[size];
    for (var i = 0; i < ids.Length; i++) ids[i] = Guid.NewGuid();
    var options = new BraidOptions
    {
        Model = model,
        Durability = DurabilityMode.None,
        MaxBatchTxns = 64,
        MaxBatchDelayMs = 1,
        CheckpointThresholdBytes = 256L * 1024 * 1024
    };

    double rollbackUs;
    double commitMs;
    long cloneBytes;
    long rollbackAllocBytes;
    long snapshotBytes;
    long walBytes;
    var buildWatch = Stopwatch.StartNew();
    var db = BraidDatabase.OpenAsync(path, options).AsTask().GetAwaiter().GetResult();
    try
    {
        var tx = db.BeginWriteAsync().AsTask().GetAwaiter().GetResult();
        for (var i = 0; i < size; i++)
            tx.AddAsync(NewItem(ids[i], i)).AsTask().GetAwaiter().GetResult();
        tx.CommitAsync().AsTask().GetAwaiter().GetResult();
        db.CheckpointAsync().AsTask().GetAwaiter().GetResult();

        var snapshot = db.CurrentSnapshot;
        const int cloneIterations = 2_000;
        var beforeClone = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < cloneIterations; i++) _ = snapshot.Clone();
        cloneBytes = (GC.GetAllocatedBytesForCurrentThread() - beforeClone) / cloneIterations;

        const int rollbackIterations = 300;
        var rollbackWatch = Stopwatch.StartNew();
        var beforeRollback = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < rollbackIterations; i++)
        {
            var tx2 = db.BeginWriteAsync().AsTask().GetAwaiter().GetResult();
            tx2.UpdateAsync(new Item { Id = ids[i], Name = "item-" + i.ToString(CultureInfo.InvariantCulture), Value = i + 1, Group = i % 7, Code = "code-" + i.ToString(CultureInfo.InvariantCulture) }).AsTask().GetAwaiter().GetResult();
            tx2.RollbackAsync().AsTask().GetAwaiter().GetResult();
        }

        rollbackWatch.Stop();
        rollbackUs = rollbackWatch.Elapsed.TotalMilliseconds * 1000.0 / rollbackIterations;
        rollbackAllocBytes = (GC.GetAllocatedBytesForCurrentThread() - beforeRollback) / rollbackIterations;

        const int commitIterations = 100;
        var commitWatch = Stopwatch.StartNew();
        for (var i = 0; i < commitIterations; i++)
        {
            var tx3 = db.BeginWriteAsync().AsTask().GetAwaiter().GetResult();
            tx3.UpdateAsync(new Item { Id = ids[i], Name = "item-" + i.ToString(CultureInfo.InvariantCulture), Value = i + 2, Group = i % 7, Code = "code-" + i.ToString(CultureInfo.InvariantCulture) }).AsTask().GetAwaiter().GetResult();
            tx3.CommitAsync().AsTask().GetAwaiter().GetResult();
        }

        commitWatch.Stop();
        commitMs = commitWatch.Elapsed.TotalMilliseconds / commitIterations;
        db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        db = null;
    }
    finally
    {
        db?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    snapshotBytes = new FileInfo(path).Length;
    walBytes = new FileInfo(path + "-wal").Length;
    buildWatch.Stop();

    GC.Collect();
    GC.WaitForPendingFinalizers();
    var memoryBefore = GC.GetTotalMemory(true);
    var openWatch = Stopwatch.StartNew();
    var reopened = BraidDatabase.OpenAsync(path, options).AsTask().GetAwaiter().GetResult();
    openWatch.Stop();
    var memoryAfter = GC.GetTotalMemory(true);
    var recovered = reopened.CurrentSnapshot.NodeCount;
    var openMs = openWatch.Elapsed.TotalMilliseconds;
    var openMemoryMb = (memoryAfter - memoryBefore) / (1024.0 * 1024.0);
    reopened.DisposeAsync().AsTask().GetAwaiter().GetResult();

    Console.WriteLine(string.Join(',',
        size.ToString(CultureInfo.InvariantCulture),
        recovered.ToString(CultureInfo.InvariantCulture),
        cloneBytes.ToString(CultureInfo.InvariantCulture),
        rollbackUs.ToString("F1", CultureInfo.InvariantCulture),
        rollbackAllocBytes.ToString(CultureInfo.InvariantCulture),
        commitMs.ToString("F2", CultureInfo.InvariantCulture),
        snapshotBytes.ToString(CultureInfo.InvariantCulture),
        walBytes.ToString(CultureInfo.InvariantCulture),
        openMs.ToString("F1", CultureInfo.InvariantCulture),
        openMemoryMb.ToString("F1", CultureInfo.InvariantCulture),
        recovered.ToString(CultureInfo.InvariantCulture)));
    Console.WriteLine($"  build {size} nodes + checkpoint + measurements: {buildWatch.Elapsed.TotalMilliseconds:F0} ms");
}

static void RunBoundedWal(string path)
{
    const int transactions = 5_000;
    const long threshold = 64 * 1024;
    var instrumentation = new TuningInstrumentation();
    var options = new BraidOptions
    {
        Model = CreateModel(),
        Durability = DurabilityMode.None,
        MaxBatchTxns = 1,
        MaxBatchDelayMs = 1,
        CheckpointThresholdBytes = threshold,
        Instrumentation = instrumentation
    };
    var watch = Stopwatch.StartNew();
    var db = BraidDatabase.OpenAsync(path, options).AsTask().GetAwaiter().GetResult();
    try
    {
        for (var i = 0; i < transactions; i++)
        {
            var tx = db.BeginWriteAsync().AsTask().GetAwaiter().GetResult();
            tx.AddAsync(NewItem(Guid.NewGuid(), i)).AsTask().GetAwaiter().GetResult();
            tx.CommitAsync().AsTask().GetAwaiter().GetResult();
        }
    }
    finally
    {
        db.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    watch.Stop();
    var finalWal = new FileInfo(path + "-wal").Length;
    Console.WriteLine($"bounded-wal: transactions={transactions} threshold={threshold} checkpoints={instrumentation.Checkpoints} finalWalBytes={finalWal} elapsedMs={watch.Elapsed.TotalMilliseconds:F0} commitsPerSec={transactions / watch.Elapsed.TotalSeconds:F0}");
    if (finalWal > threshold + 64 * 1024)
        throw new InvalidOperationException($"WAL size {finalWal} exceeded threshold bound {threshold}.");
}

static Item NewItem(Guid id, int index)
    => new()
    {
        Id = id,
        Name = "item-" + index.ToString(CultureInfo.InvariantCulture),
        Value = index,
        Group = index % 7,
        Code = "code-" + index.ToString(CultureInfo.InvariantCulture)
    };

static GraphModel CreateModel()
    => new GraphModelBuilder()
        .SchemaMode(SchemaMode.Open)
        .Node<Item>("Item", n =>
        {
            n.Id(item => item.Id, "id");
            n.Property(item => item.Name, "name", required: true, unique: true);
            n.Property(item => item.Value, "value");
            n.Property(item => item.Group, "group");
            n.Property(item => item.Code, "code");
            n.CompositeUnique(item => item.Group, item => item.Code);
            n.Mapper(new ItemMapper());
        })
        .Build();

internal sealed class Item
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? Value { get; set; }
    public int? Group { get; set; }
    public string? Code { get; set; }
}

internal sealed class ItemMapper : IGraphEntityMapper<Item>
{
    public void WriteProperties(Item entity, IGraphPropertyWriter writer)
    {
        writer.Write("id", GraphValue.From(entity.Id));
        if (entity.Name is not null) writer.Write("name", GraphValue.From(entity.Name));
        if (entity.Value is { } value) writer.Write("value", GraphValue.From((long)value));
        if (entity.Group is { } group) writer.Write("group", GraphValue.From((long)group));
        if (entity.Code is not null) writer.Write("code", GraphValue.From(entity.Code));
    }

    public Item ReadProperties(IGraphPropertyReader reader)
    {
        var item = new Item();
        if (reader.TryRead("id", out var id)) item.Id = id.AsUuid();
        if (reader.TryRead("name", out var name)) item.Name = name.AsString();
        if (reader.TryRead("value", out var value)) item.Value = (int)value.AsInt64();
        if (reader.TryRead("group", out var group)) item.Group = (int)group.AsInt64();
        if (reader.TryRead("code", out var code)) item.Code = code.AsString();
        return item;
    }
}

internal sealed class TuningInstrumentation : IBraidInstrumentation
{
    public int Checkpoints { get; private set; }

    public void OnCommitBatch(int transactionCount, int encodedBytes, TimeSpan flushDuration)
    {
    }

    public void OnCheckpoint(long lsn, long snapshotBytes, TimeSpan duration) => Checkpoints++;

    public void OnRecovery(long lsn, int replayedTransactions, TimeSpan duration)
    {
    }
}

