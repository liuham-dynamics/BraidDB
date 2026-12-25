namespace BraidDB.Internal.Storage;

/// <summary>Default filesystem implementation of the storage I/O seam using FileStream with explicit flush control.</summary>
internal sealed class FileStorageIo : IStorageIo
{
    public static FileStorageIo Instance { get; } = new();

    public bool FileExists(string path) => File.Exists(path);

    public byte[] ReadAllBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    public byte[] ReadRange(string path, long offset, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (offset > stream.Length) throw new InvalidDataException($"Offset {offset} is beyond the file length {stream.Length}.");
        var length = (int)Math.Min(count, stream.Length - offset);
        var buffer = new byte[length];
        stream.Seek(offset, SeekOrigin.Begin);
        var read = 0;
        while (read < length)
        {
            var chunk = stream.Read(buffer, read, length - read);
            if (chunk == 0) break;
            read += chunk;
        }

        if (read != length) Array.Resize(ref buffer, read);
        return buffer;
    }

    public long GetFileLength(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return stream.Length;
    }

    public IWriteHandle OpenWrite(string path, bool append)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var stream = new FileStream(
            path,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        return new FileWriteHandle(stream);
    }

    public void WriteAt(string path, long offset, ReadOnlySpan<byte> data, bool flushToDisk)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(offset, SeekOrigin.Begin);
        stream.Write(data);
        stream.Flush(flushToDisk);
    }

    public void MoveReplace(string source, string destination) => File.Move(source, destination, overwrite: true);

    public void Truncate(string path, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.SetLength(length);
        stream.Flush(flushToDisk: true);
    }

    public void Delete(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private sealed class FileWriteHandle : IWriteHandle
    {
        private readonly FileStream _stream;

        public FileWriteHandle(FileStream stream) => _stream = stream;

        public void Write(ReadOnlySpan<byte> data) => _stream.Write(data);

        public void Flush(bool flushToDisk) => _stream.Flush(flushToDisk);

        public void Dispose() => _stream.Dispose();
    }
}
