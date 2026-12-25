using System.Buffers.Binary;
using System.IO.Hashing;

namespace BraidDB.Internal.Storage.Paged;

internal sealed class PagedWalFrame
{
    public required long Lsn { get; init; }
    public required long PrevLsn { get; init; }
    public required long RootPageId { get; init; }
    public required long Generation { get; init; }
    public required IReadOnlyList<(long PageId, byte[] Bytes)> Pages { get; init; }
}

/// <summary>Page-redo WAL for the paged engine: header + CRC-framed commit frames carrying dirty page images and the new catalog root.</summary>
internal static class PagedWal
{
    public const int WalHeaderSize = 32;
    public const int FrameHeaderSize = 32;
    public const int MaxFramePayloadBytes = 64 * 1024 * 1024;
    private const byte FormatVersion = 1;
    private static readonly byte[] HeaderMagic = [(byte)'B', (byte)'P', (byte)'W', (byte)'L'];
    private static readonly byte[] FrameMagic = [(byte)'B', (byte)'P', (byte)'W', (byte)'1'];

    public static byte[] HeaderBytes(Guid uuid, StorageCrypto? crypto = null)
    {
        var bytes = new byte[WalHeaderSize];
        HeaderMagic.CopyTo(bytes, 0);
        bytes[4] = crypto is null ? FormatVersion : (byte)(FormatVersion + 1);
        uuid.TryWriteBytes(bytes.AsSpan(8, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), Crc32.HashToUInt32(bytes.AsSpan(0, 28)));
        return bytes;
    }

    public static void EnsureHeader(IStorageIo io, string path, Guid uuid, StorageCrypto? crypto = null)
    {
        if (!io.FileExists(path) || io.GetFileLength(path) < WalHeaderSize)
        {
            Reset(io, path, uuid, crypto);
            return;
        }

        var header = io.ReadRange(path, 0, WalHeaderSize);
        _ = DecodeHeader(header, uuid, crypto);
    }

    public static Guid DecodeHeader(ReadOnlySpan<byte> bytes, Guid expectedUuid, StorageCrypto? crypto = null)
    {
        if (bytes.Length < WalHeaderSize) throw new CorruptDatabaseException("Paged WAL header is truncated.");
        if (!bytes[..4].SequenceEqual(HeaderMagic)) throw new CorruptDatabaseException("Paged WAL header magic mismatch.");
        var expectedVersion = crypto is null ? FormatVersion : (byte)(FormatVersion + 1);
        if (bytes[4] != expectedVersion) throw new CorruptDatabaseException($"Unsupported paged WAL version {bytes[4]}.");
        if (Crc32.HashToUInt32(bytes[..28]) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)))
            throw new CorruptDatabaseException("Paged WAL header checksum mismatch.");
        var uuid = new Guid(bytes.Slice(8, 16));
        if (uuid != expectedUuid) throw new CorruptDatabaseException("Paged WAL database UUID mismatch.");
        return uuid;
    }

    public static void Reset(IStorageIo io, string path, Guid uuid, StorageCrypto? crypto = null)
    {
        var header = HeaderBytes(uuid, crypto);
        if (io.FileExists(path)) io.Truncate(path, 0);
        io.WriteAt(path, 0, header, flushToDisk: true);
    }

    public static void AppendCommit(IStorageIo io, string path, Guid uuid, PagedWalFrame frame, bool flushToDisk, StorageCrypto? crypto = null)
    {
        var payload = EncodePayload(frame);
        if (payload.Length > MaxFramePayloadBytes) throw new InvalidOperationException("Paged WAL commit frame exceeds maximum payload size.");
        var stored = crypto is null ? payload : crypto.EncryptPagedWalPayload(uuid, frame.Lsn, frame.PrevLsn, payload);
        if (stored.Length > MaxFramePayloadBytes + StorageCrypto.TagSize) throw new InvalidOperationException("Encrypted paged WAL commit frame exceeds maximum payload size.");
        var bytes = new byte[FrameHeaderSize + stored.Length];
        FrameMagic.CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), stored.Length);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8, 8), frame.Lsn);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16, 8), frame.PrevLsn);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), Crc32.HashToUInt32(stored));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), Crc32.HashToUInt32(bytes.AsSpan(0, 28)));
        stored.CopyTo(bytes, FrameHeaderSize);
        using var handle = io.OpenWrite(path, append: true);
        handle.Write(bytes);
        handle.Flush(flushToDisk);
    }

    public static IReadOnlyList<PagedWalFrame> ReadFrames(IStorageIo io, string path, Guid uuid, bool truncateTornTail, StorageCrypto? crypto = null)
    {
        if (!io.FileExists(path)) return [];
        var length = io.GetFileLength(path);
        if (length == 0)
        {
            if (truncateTornTail) Reset(io, path, uuid, crypto);
            return [];
        }

        var all = io.ReadAllBytes(path);
        _ = DecodeHeader(all, uuid, crypto);
        var frames = new List<PagedWalFrame>();
        var offset = WalHeaderSize;
        var validLength = WalHeaderSize;
        var previousLsn = 0L;
        var maxPayload = MaxFramePayloadBytes + (crypto is null ? 0 : StorageCrypto.TagSize);
        while (offset < all.Length)
        {
            if (all.Length - offset < FrameHeaderSize) break;
            var header = all.AsSpan(offset, FrameHeaderSize);
            if (!header[..4].SequenceEqual(FrameMagic)
                || Crc32.HashToUInt32(header[..28]) != BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(28, 4)))
                break;
            var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
            if (payloadLength < 0 || payloadLength > maxPayload || offset + FrameHeaderSize + payloadLength > all.Length) break;
            var payload = all.AsSpan(offset + FrameHeaderSize, payloadLength);
            if (Crc32.HashToUInt32(payload) != BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(24, 4))) break;
            var lsn = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(8, 8));
            var prev = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(16, 8));
            if (lsn <= 0 || lsn <= previousLsn || prev > lsn) throw new CorruptDatabaseException("Paged WAL frame LSN chain is invalid.");
            PagedWalFrame frame;
            try
            {
                var plain = crypto is null ? payload.ToArray() : crypto.DecryptPagedWalPayload(uuid, lsn, prev, payload);
                frame = DecodePayload(plain, lsn, prev);
            }
            catch (InvalidDataException ex) { throw new CorruptDatabaseException("BRAID-STOR-012", "Paged WAL frame payload is malformed.", ex); }
            frames.Add(frame);
            previousLsn = lsn;
            offset += FrameHeaderSize + payloadLength;
            validLength = offset;
        }

        if (truncateTornTail && validLength < all.Length) io.Truncate(path, validLength);
        return frames;
    }

    private static byte[] EncodePayload(PagedWalFrame frame)
    {
        var writer = new ByteBufferWriter();
        writer.WriteInt64(frame.Generation);
        writer.WriteInt64(frame.RootPageId);
        writer.WriteInt32(frame.Pages.Count);
        foreach (var (pageId, bytes) in frame.Pages)
        {
            if (bytes.Length != PagedStorageFormat.PageSize) throw new ArgumentException("WAL page image must be page-sized.");
            writer.WriteInt64(pageId);
            writer.WriteBytes(bytes);
        }

        return writer.ToArray();
    }

    private static PagedWalFrame DecodePayload(ReadOnlySpan<byte> payload, long lsn, long prevLsn)
    {
        var reader = new StorageByteReader(payload);
        var generation = reader.ReadInt64();
        var rootPageId = reader.ReadInt64();
        var count = reader.ReadCount(1_000_000, "WAL page image");
        var pages = new List<(long, byte[])>(count);
        for (var i = 0; i < count; i++)
        {
            var pageId = reader.ReadInt64();
            var bytes = reader.ReadBytes(PagedStorageFormat.PageSize).ToArray();
            pages.Add((pageId, bytes));
        }

        if (!reader.IsEmpty) throw new InvalidDataException("Trailing bytes in paged WAL payload.");
        return new PagedWalFrame { Lsn = lsn, PrevLsn = prevLsn, Generation = generation, RootPageId = rootPageId, Pages = pages };
    }
}
