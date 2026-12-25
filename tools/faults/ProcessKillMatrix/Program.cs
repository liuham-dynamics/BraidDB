using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using BraidDB;
using BraidDB.Internal;
using BraidDB.Internal.Storage;
using BraidDB.Model;
using BraidDB.Values;

// Real process-kill matrix. Parent mode launches itself as a child writer, kills it after a randomized
// delay while it commits Full-durability transactions and periodically checkpoints, then reopens the .braid files
// and verifies: every logged committed transaction exists, zero partial transactions, health, and idempotent recovery.
const int defaultIterations = 40;
if (args.Length >= 2 && args[0] == "child")
{
    return RunChild(args[1], args[2], int.Parse(args[3], CultureInfo.InvariantCulture), int.Parse(args[4], CultureInfo.InvariantCulture));
}

var iterations = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : defaultIterations;
var root = Path.Combine(Path.GetTempPath(), "braid-process-kill-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var random = new Random(20261220);
long totalRecovered = 0;
long totalLogged = 0;
var maxObservedExtra = 0L;
try
{
    for (var iteration = 0; iteration < iterations; iteration++)
    {
        var iterationDirectory = Path.Combine(root, "run-" + iteration.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(iterationDirectory);
        var path = Path.Combine(iterationDirectory, "kill.braid");
        var logPath = Path.Combine(iterationDirectory, "committed.log");
        var delayMs = random.Next(5, 160);
        var checkpointThreshold = random.Next(2) == 0 ? 2048L : 16L * 1024 * 1024;

        var (exitCode, killed) = RunChildProcess(path, logPath, delayMs, checkpointThreshold);
        if (!killed)
            throw new InvalidOperationException($"Run {iteration}: child exited before being killed (exitCode={exitCode}).");
        if (exitCode == 0)
            throw new InvalidOperationException($"Run {iteration}: killed child reported success exit code.");
        var logged = ReadCompleteLogLines(logPath);
        if (logged < 1)
            throw new InvalidOperationException($"Run {iteration}: child was killed before logging any committed transaction.");
        totalLogged += logged;

        var options = CreateOptions(checkpointThreshold);
        var runtime = new ModelRuntime(null);
        var open = DurableStore.Open(FileStorageIo.Instance, path, options, runtime, new IdentifierAllocator(), readOnly: false);
        var store = open.Store;
        var snapshot = open.Snapshot;
        var recovered = snapshot.NodeCount;
        if (recovered < logged || recovered > logged + 1)
            throw new InvalidOperationException($"Run {iteration}: recovered {recovered} nodes but logged {logged} committed transactions.");
        if (recovered > logged) maxObservedExtra = Math.Max(maxObservedExtra, recovered - logged);
        if (snapshot.Version != recovered)
            throw new InvalidOperationException($"Run {iteration}: snapshot version {snapshot.Version} does not match recovered node count {recovered}.");
        for (var expected = 1L; expected <= recovered; expected++)
        {
            if (!snapshot.TryGetNode(new NodeId((ulong)expected), out var node))
                throw new InvalidOperationException($"Run {iteration}: committed node {expected} is missing after recovery.");
            if (node.VersionLsn != expected || node.LabelIds.Count != 0 || node.Properties.Count != 0)
                throw new InvalidOperationException($"Run {iteration}: committed node {expected} is partial/corrupt after recovery.");
        }

        var report = DurableStore.Inspect(FileStorageIo.Instance, path, model: null);
        if (!report.IsHealthy || report.NodeCount != recovered || report.VisibleLsn != recovered)
            throw new InvalidOperationException($"Run {iteration}: check failed: healthy={report.IsHealthy}, nodes={report.NodeCount}, lsn={report.VisibleLsn}, issues={string.Join("; ", report.Issues)}");
        store.DisposeAsync().AsTask().GetAwaiter().GetResult();
        totalRecovered += recovered;

        var beforeSecondOpen = CaptureFiles(path);
        var secondOptions = CreateOptions(checkpointThreshold);
        var second = DurableStore.Open(FileStorageIo.Instance, path, secondOptions, new ModelRuntime(null), new IdentifierAllocator(), readOnly: false);
        var secondCount = second.Snapshot.NodeCount;
        var secondVersion = second.Snapshot.Version;
        second.Store.DisposeAsync().AsTask().GetAwaiter().GetResult();
        if (secondCount != recovered || secondVersion != recovered)
            throw new InvalidOperationException($"Run {iteration}: second recovery changed state ({recovered}/{snapshot.Version} -> {secondCount}/{secondVersion}).");
        var afterSecondOpen = CaptureFiles(path);
        if (!FilesEqual(beforeSecondOpen, afterSecondOpen))
            throw new InvalidOperationException($"Run {iteration}: second recovery was not a no-op (database/WAL bytes changed).");
    }

    Console.WriteLine($"ProcessKillMatrix OK: iterations={iterations} loggedCommits={totalLogged} recoveredNodes={totalRecovered} unacknowledgedExtra={maxObservedExtra}");
    if (totalLogged < iterations)
        throw new InvalidOperationException($"Expected at least one committed transaction per killed child; logged={totalLogged}, iterations={iterations}.");
    return 0;
}
finally
{
    try { Directory.Delete(root, recursive: true); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}

static BraidOptions CreateOptions(long checkpointThreshold) => new()
{
    Durability = DurabilityMode.Full,
    MaxBatchTxns = 1,
    MaxBatchDelayMs = 1,
    CheckpointThresholdBytes = checkpointThreshold
};

static int RunChild(string path, string logPath, int maxTransactions, int checkpointThreshold)
{
    var options = CreateOptions(checkpointThreshold);
    var runtime = new ModelRuntime(null);
    var store = DurableStore.Open(FileStorageIo.Instance, path, options, runtime, new IdentifierAllocator(), readOnly: false).Store;
    var snapshot = GraphSnapshot.Empty(runtime);
    using var log = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    try
    {
        for (var seq = 1; seq <= maxTransactions; seq++)
        {
            var node = new NodeRecord(new NodeId((ulong)seq), seq, [], new Dictionary<int, GraphValue>(), 0);
            _ = store.AppendCommit([new WalPutNodeRecord(node)]);
            snapshot.AddNode(node);
            snapshot.SetVersion(seq);
            if (store.ShouldCheckpoint) store.Checkpoint(snapshot);
            var line = Encoding.ASCII.GetBytes(seq.ToString(CultureInfo.InvariantCulture) + "\n");
            log.Write(line);
            log.Flush(flushToDisk: true);
        }

        return 0;
    }
    finally
    {
        store.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static (int ExitCode, bool Killed) RunChildProcess(string path, string logPath, int delayMs, long checkpointThreshold)
{
    var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot resolve current process path.");
    var startInfo = new ProcessStartInfo(processPath)
    {
        UseShellExecute = false,
        RedirectStandardError = false,
        RedirectStandardOutput = false
    };
    if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        startInfo.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
    startInfo.ArgumentList.Add("child");
    startInfo.ArgumentList.Add(path);
    startInfo.ArgumentList.Add(logPath);
    startInfo.ArgumentList.Add(int.MaxValue.ToString(CultureInfo.InvariantCulture));
    startInfo.ArgumentList.Add(checkpointThreshold.ToString(CultureInfo.InvariantCulture));

    using var child = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start child writer process.");
    // Wait until the child has durably committed and logged its first transaction so the kill always lands during
    // active writing, independent of .NET process startup time.
    var readyDeadline = Environment.TickCount64 + 15_000;
    while (!HasCompleteLogLine(logPath))
    {
        if (child.HasExited)
            throw new InvalidOperationException($"Child writer exited before its first committed transaction (exitCode={child.ExitCode}).");
        if (Environment.TickCount64 >= readyDeadline)
        {
            try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            child.WaitForExit();
            throw new TimeoutException("Child writer did not commit its first transaction within 15 seconds.");
        }

        Thread.Sleep(5);
    }

    var killed = false;
    if (!child.WaitForExit(delayMs))
    {
        try
        {
            child.Kill(entireProcessTree: true);
            killed = true;
        }
        catch (InvalidOperationException)
        {
            // Child exited between the timeout check and kill.
        }

        child.WaitForExit();
    }

    return (child.ExitCode, killed);
}

static bool HasCompleteLogLine(string logPath)
{
    try
    {
        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[256];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (Array.IndexOf(buffer, (byte)'\n', 0, read) >= 0) return true;
        }

        return false;
    }
    catch (FileNotFoundException)
    {
        return false;
    }
    catch (DirectoryNotFoundException)
    {
        return false;
    }
}

static long ReadCompleteLogLines(string logPath)
{
    if (!File.Exists(logPath)) return 0;
    byte[] bytes;
    using (var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
    {
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        bytes = memory.ToArray();
    }

    long lastCommitted = 0;
    var start = 0;
    for (var i = 0; i < bytes.Length; i++)
    {
        if (bytes[i] != (byte)'\n') continue;
        var line = Encoding.ASCII.GetString(bytes, start, i - start).Trim();
        start = i + 1;
        if (long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) && seq > 0) lastCommitted = seq;
    }

    // A trailing line without a newline is a torn log write and is intentionally ignored.
    return lastCommitted;
}

static Dictionary<string, byte[]> CaptureFiles(string path)
{
    var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        [Path.GetFullPath(path)] = File.ReadAllBytes(path)
    };
    var wal = path + "-wal";
    if (File.Exists(wal)) files[Path.GetFullPath(wal)] = File.ReadAllBytes(wal);
    return files;
}

static bool FilesEqual(IReadOnlyDictionary<string, byte[]> left, IReadOnlyDictionary<string, byte[]> right)
{
    if (left.Count != right.Count) return false;
    foreach (var (path, bytes) in left)
    {
        if (!right.TryGetValue(path, out var other) || !bytes.AsSpan().SequenceEqual(other)) return false;
    }

    return true;
}

