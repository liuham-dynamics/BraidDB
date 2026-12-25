using BraidDB.Internal;

namespace BraidDB.Tests.Infrastructure;

/// <summary>Test fake for the internal storage I/O seam (no real filesystem access).</summary>
internal sealed class FakeStorageIo : IStorageIo, IDisposable
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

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

    public void WriteAt(string path, long offset, ReadOnlySpan<byte> data, bool flushToDisk)
    {
        _ = flushToDisk;
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var existing = _files.TryGetValue(path, out var current) ? current : [];
        var required = checked((int)Math.Max(existing.Length, offset + data.Length));
        if (required > existing.Length) Array.Resize(ref existing, required);
        data.CopyTo(existing.AsSpan((int)offset));
        _files[path] = existing;
    }

    public IWriteHandle OpenWrite(string path, bool append)
    {
        var baseBytes = append && _files.TryGetValue(path, out var existing) ? existing : [];
        return new Handle(this, path, baseBytes);
    }

    public void MoveReplace(string source, string destination)
    {
        _files[destination] = _files[source];
        _files.Remove(source);
    }

    public void Truncate(string path, long length)
    {
        if (!_files.TryGetValue(path, out var data)) return;
        Array.Resize(ref data, (int)Math.Clamp(length, 0, data.Length));
        _files[path] = data;
    }

    public void Delete(string path) => _files.Remove(path);

    public void Dispose()
    {
        _files.Clear();
    }

    private void Persist(string path, byte[] bytes) => _files[path] = bytes;

    private sealed class Handle : IWriteHandle
    {
        private readonly FakeStorageIo _owner;
        private readonly string _path;
        private readonly MemoryStream _buffer = new();

        public Handle(FakeStorageIo owner, string path, byte[] initial)
        {
            _owner = owner;
            _path = path;
            _buffer.Write(initial);
        }

        public void Write(ReadOnlySpan<byte> data) => _buffer.Write(data);

        public void Flush(bool flushToDisk)
        {
            _ = flushToDisk;
            _owner.Persist(_path, _buffer.ToArray());
        }

        public void Dispose() => _buffer.Dispose();
    }
}
