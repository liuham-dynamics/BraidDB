using BraidDB.Internal;

namespace BraidDB.Tests.Infrastructure;

internal enum FaultKind
{
    DiskFull,
    IoError,
    ProcessCrash
}

internal enum FaultTiming
{
    /// <summary>The failing operation throws before mutating bytes.</summary>
    Before,

    /// <summary>A byte-writing operation persists only a prefix before throwing.</summary>
    Torn,

    /// <summary>The failing operation mutates fully and then throws.</summary>
    After
}

/// <summary>Thrown by the deterministic crash simulation when a process-kill boundary is reached.</summary>
internal sealed class SimulatedCrashException : Exception
{
    public SimulatedCrashException(string message) : base(message)
    {
    }
}

/// <summary>
/// Deterministic in-memory <see cref="IStorageIo"/> with operation-counted fault injection. Unflushed handle buffers
/// are discarded on "crash" (dispose), mirroring process death; flushed bytes and direct WriteAt calls remain.
/// </summary>
internal sealed class FaultInjectingStorageIo : IStorageIo
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private int _mutationCount;
    private int? _faultAt;
    private FaultKind _faultKind;
    private FaultTiming _faultTiming;
    private bool _faultTriggered;

    public FaultInjectingStorageIo()
    {
    }

    public FaultInjectingStorageIo(IReadOnlyDictionary<string, byte[]> seed)
    {
        foreach (var (path, bytes) in seed) _files[path] = (byte[])bytes.Clone();
    }

    public int MutationCount => _mutationCount;
    public bool FaultTriggered => _faultTriggered;

    public IReadOnlyDictionary<string, byte[]> ExportFiles()
        => _files.ToDictionary(pair => pair.Key, pair => (byte[])pair.Value.Clone(), StringComparer.Ordinal);

    public void Arm(int faultAtMutation, FaultKind kind, FaultTiming timing)
    {
        _faultAt = faultAtMutation;
        _faultKind = kind;
        _faultTiming = timing;
        _mutationCount = 0;
        _faultTriggered = false;
    }

    public void ClearFault()
    {
        _faultAt = null;
        _faultTriggered = false;
    }

    public bool FileExists(string path) => _files.ContainsKey(path);

    public byte[] ReadAllBytes(string path) => (byte[])_files[path].Clone();

    public byte[] ReadRange(string path, long offset, int count)
    {
        var data = _files[path];
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > data.Length) throw new InvalidDataException("Offset is beyond the file length.");
        var length = (int)Math.Min(count, data.Length - offset);
        var result = new byte[length];
        Array.Copy(data, offset, result, 0, length);
        return result;
    }

    public long GetFileLength(string path) => _files.TryGetValue(path, out var data) ? data.Length : 0;

    public IWriteHandle OpenWrite(string path, bool append)
    {
        var initial = append && _files.TryGetValue(path, out var existing) ? (byte[])existing.Clone() : [];
        var action = EnterMutation("OpenWrite");
        if (action == FaultTiming.Before) ThrowFault(path, "OpenWrite");
        if (action is FaultTiming.Torn or FaultTiming.After) ThrowFault(path, "OpenWrite");
        return new Handle(this, path, initial);
    }

    public void WriteAt(string path, long offset, ReadOnlySpan<byte> data, bool flushToDisk)
    {
        _ = flushToDisk;
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var action = EnterMutation("WriteAt");
        if (action == FaultTiming.Before) ThrowFault(path, "WriteAt");
        var existing = _files.TryGetValue(path, out var current) ? current : [];
        var required = checked((int)Math.Max(existing.Length, offset + data.Length));
        if (required > existing.Length) Array.Resize(ref existing, required);
        if (action == FaultTiming.Torn)
        {
            var prefix = data.Length / 2;
            data[..prefix].CopyTo(existing.AsSpan((int)offset));
            _files[path] = existing;
            ThrowFault(path, "WriteAt(torn)");
        }

        data.CopyTo(existing.AsSpan((int)offset));
        _files[path] = existing;
        if (action == FaultTiming.After) ThrowFault(path, "WriteAt");
    }

    public void MoveReplace(string source, string destination)
    {
        var action = EnterMutation("MoveReplace");
        if (action == FaultTiming.Before) ThrowFault(destination, "MoveReplace");
        if (!_files.TryGetValue(source, out var bytes)) throw new IOException($"Source file '{source}' does not exist.");
        _files[destination] = bytes;
        _files.Remove(source);
        if (action is FaultTiming.After or FaultTiming.Torn) ThrowFault(destination, "MoveReplace");
    }

    public void Truncate(string path, long length)
    {
        var action = EnterMutation("Truncate");
        if (action == FaultTiming.Before) ThrowFault(path, "Truncate");
        if (_files.TryGetValue(path, out var data))
        {
            Array.Resize(ref data, (int)Math.Clamp(length, 0, data.Length));
            _files[path] = data;
        }

        if (action == FaultTiming.After) ThrowFault(path, "Truncate");
    }

    public void Delete(string path)
    {
        var action = EnterMutation("Delete");
        if (action == FaultTiming.Before) ThrowFault(path, "Delete");
        _files.Remove(path);
        if (action is FaultTiming.After or FaultTiming.Torn) ThrowFault(path, "Delete");
    }

    private FaultTiming? EnterMutation(string operation)
    {
        _mutationCount++;
        if (_faultAt is not { } target || _faultTriggered || _mutationCount != target) return null;
        _faultTriggered = true;
        _ = operation;
        return _faultTiming;
    }

    private void ThrowFault(string path, string operation)
    {
        var message = $"Simulated {_faultKind} {_faultTiming} fault at {operation} for '{Path.GetFileName(path)}'.";
        throw _faultKind switch
        {
            FaultKind.DiskFull => new IOException(message, unchecked((int)0x80070070)),
            FaultKind.IoError => new IOException(message, unchecked((int)0x8007001F)),
            _ => new SimulatedCrashException(message)
        };
    }

    private sealed class Handle : IWriteHandle
    {
        private readonly FaultInjectingStorageIo _owner;
        private readonly string _path;
        private readonly MemoryStream _buffer;
        private readonly int _initialLength;

        public Handle(FaultInjectingStorageIo owner, string path, byte[] initial)
        {
            _owner = owner;
            _path = path;
            _initialLength = initial.Length;
            _buffer = new MemoryStream();
            _buffer.Write(initial);
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            var action = _owner.EnterMutation("Write");
            if (action == FaultTiming.Before) _owner.ThrowFault(_path, "Write");
            if (action == FaultTiming.Torn)
            {
                _buffer.Write(data[..(data.Length / 2)]);
                _owner.ThrowFault(_path, "Write(torn)");
            }

            _buffer.Write(data);
            if (action == FaultTiming.After) _owner.ThrowFault(_path, "Write");
        }

        public void Flush(bool flushToDisk)
        {
            _ = flushToDisk;
            var action = _owner.EnterMutation("Flush");
            if (action == FaultTiming.Before) _owner.ThrowFault(_path, "Flush");
            var bytes = _buffer.ToArray();
            if (action == FaultTiming.Torn)
            {
                var appended = bytes.Length - _initialLength;
                var persisted = _initialLength + (appended / 2);
                _owner._files[_path] = bytes.AsSpan(0, persisted).ToArray();
                _owner.ThrowFault(_path, "Flush(torn)");
            }

            _owner._files[_path] = bytes;
            if (action == FaultTiming.After) _owner.ThrowFault(_path, "Flush");
        }

        // Process death drops unflushed buffers; Dispose only releases the in-memory stream.
        public void Dispose() => _buffer.Dispose();
    }
}
