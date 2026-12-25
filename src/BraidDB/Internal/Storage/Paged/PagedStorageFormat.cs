using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;

namespace BraidDB.Internal.Storage.Paged;

internal enum PagedPageKind : byte
{
    Free = 0,
    Record = 1,
    Index = 2,
    Overflow = 3,
    Catalog = 4
}

internal sealed class PagedStorageOptions
{
    public int CacheCapacityPages { get; init; } = 256;
    public BraidEncryptionOptions? Encryption { get; init; }

    internal void Validate()
    {
        if (CacheCapacityPages < 1) throw new ArgumentOutOfRangeException(nameof(CacheCapacityPages), "Page cache capacity must be at least 1 page.");
        Encryption?.Validate();
    }
}

internal sealed class PagedHeader
{
    public const int Size = 64;
    public Guid DatabaseUuid { get; init; }
    public byte FormatMajor { get; init; } = PagedStorageFormat.FormatMajor;
    public byte FormatMinor { get; init; } = PagedStorageFormat.FormatMinor;
    public byte FeatureFlags { get; init; } = PagedStorageFormat.FeatureFlagsPaged;
    public int PageSize { get; init; } = PagedStorageFormat.PageSize;
    public bool IsEncrypted => (FeatureFlags & PagedStorageFormat.FeatureFlagsEncrypted) != 0;
}

internal sealed class PagedManifest
{
    public int SlotIndex { get; init; }
    public ulong Generation { get; init; }
    public ulong RootPageId { get; init; }
    public ulong HighestPageId { get; init; }
    public long CheckpointLsn { get; init; }
}

internal readonly record struct PagedPageData(PagedPageKind Kind, byte[] Payload);

internal static class PagedStorageFormat
{
    public const int PageSize = 4096;
    public const int PageHeaderSize = 32;
    public const int PagePayloadMax = PageSize - PageHeaderSize;
    public const int ManifestOffset = 64;
    public const int ManifestSlotSize = 256;
    public const int ManifestSlotCount = 2;
    public const int HeaderSize = PagedHeader.Size;
    public const byte FormatMajor = 2;
    public const byte FormatMinor = 0;
    public const byte EncryptedFormatMinor = 1;
    public const byte FeatureFlagsPaged = 2;
    public const byte FeatureFlagsEncrypted = 4;
    public const int CryptoOffset = 576;
    public const int CryptoMetadataSize = StorageCrypto.MetadataSize;
    public const int EncryptedPagePayloadMax = PagePayloadMax - StorageCrypto.TagSize;
    private const byte PageVersion = 1;

    public static readonly byte[] HeaderMagic = [(byte)'B', (byte)'R', (byte)'A', (byte)'I', (byte)'D'];
    public static readonly byte[] PageMagic = [(byte)'B', (byte)'R', (byte)'P', (byte)'G'];
    public static readonly byte[] ManifestMagic = [(byte)'B', (byte)'R', (byte)'P', (byte)'M'];

    public static byte[] EncodeHeaderPage(PagedHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (header.PageSize != PageSize) throw new ArgumentException($"Paged storage requires page size {PageSize}.", nameof(header));
        var page = new byte[PageSize];
        EncodeHeader(header).CopyTo(page, 0);
        return page;
    }

    public static byte[] EncodeHeader(PagedHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        var bytes = new byte[HeaderSize];
        HeaderMagic.CopyTo(bytes, 0);
        bytes[5] = header.FormatMajor;
        bytes[6] = header.FormatMinor;
        bytes[7] = header.FeatureFlags;
        header.DatabaseUuid.TryWriteBytes(bytes.AsSpan(8, 16));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24, 4), header.PageSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), Crc32.HashToUInt32(bytes.AsSpan(0, 28)));
        return bytes;
    }

    public static PagedHeader DecodeHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize) throw new CorruptDatabaseException("Paged database header is truncated.");
        if (!bytes[..5].SequenceEqual(HeaderMagic)) throw new CorruptDatabaseException("Paged database magic is not 'BRAID'.");
        if (Crc32.HashToUInt32(bytes[..28]) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)))
            throw new CorruptDatabaseException("Paged database header checksum mismatch.");
        var major = bytes[5];
        var minor = bytes[6];
        if (major > FormatMajor)
            throw new UnsupportedFormatException($"Database format version {major}.{minor} is newer than supported version {FormatMajor}.{FormatMinor}.");
        if (major != FormatMajor)
            throw new UnsupportedFormatException($"Database format major version {major} is not supported by paged storage (expected {FormatMajor}).");
        if (minor > EncryptedFormatMinor)
            throw new UnsupportedFormatException($"Database format minor version {major}.{minor} is newer than supported {FormatMajor}.{EncryptedFormatMinor}.");
        var flags = bytes[7];
        if ((flags & FeatureFlagsPaged) == 0) throw new CorruptDatabaseException("Paged database header is missing the paged-layout feature flag.");
        var encrypted = (flags & FeatureFlagsEncrypted) != 0;
        if (encrypted && minor != EncryptedFormatMinor)
            throw new CorruptDatabaseException("Encrypted paged database format minor version is invalid.");
        if (!encrypted && minor != FormatMinor)
            throw new CorruptDatabaseException($"Paged database format minor version {minor} is invalid without the encryption feature flag.");
        var pageSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(24, 4));
        if (pageSize != PageSize) throw new UnsupportedFormatException($"Paged database page size {pageSize} is not supported (expected {PageSize}).");
        return new PagedHeader
        {
            FormatMajor = major,
            FormatMinor = minor,
            FeatureFlags = flags,
            PageSize = pageSize,
            DatabaseUuid = new Guid(bytes.Slice(8, 16))
        };
    }

    public static byte[] EncodePage(long pageId, PagedPageKind kind, ReadOnlySpan<byte> payload)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageId);
        if (payload.Length > PagePayloadMax)
            throw new ArgumentException($"Page payload {payload.Length} exceeds maximum {PagePayloadMax}.", nameof(payload));
        var page = new byte[PageSize];
        PageMagic.CopyTo(page, 0);
        page[4] = PageVersion;
        page[5] = (byte)kind;
        BinaryPrimitives.WriteUInt64LittleEndian(page.AsSpan(8, 8), (ulong)pageId);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(16, 4), payload.Length);
        payload.CopyTo(page.AsSpan(PageHeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(24, 4), Crc32.HashToUInt32(page.AsSpan(PageHeaderSize)));
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(28, 4), Crc32.HashToUInt32(page.AsSpan(0, 28)));
        return page;
    }

    public static PagedPageData DecodePage(ReadOnlySpan<byte> page, long expectedPageId)
    {
        if (page.Length != PageSize) throw new CorruptDatabaseException($"Paged page length {page.Length} is invalid (expected {PageSize}).");
        if (!page[..4].SequenceEqual(PageMagic)) throw new CorruptDatabaseException("Paged page magic mismatch.");
        if (page[4] != PageVersion) throw new CorruptDatabaseException($"Unsupported paged page version {page[4]}.");
        if (Crc32.HashToUInt32(page[..28]) != BinaryPrimitives.ReadUInt32LittleEndian(page.Slice(28, 4)))
            throw new CorruptDatabaseException($"Paged page {expectedPageId} header checksum mismatch.");
        var pageId = BinaryPrimitives.ReadUInt64LittleEndian(page.Slice(8, 8));
        if (pageId != (ulong)expectedPageId)
            throw new CorruptDatabaseException($"Paged page identity mismatch: expected {expectedPageId}, got {pageId}.");
        if (Crc32.HashToUInt32(page[PageHeaderSize..]) != BinaryPrimitives.ReadUInt32LittleEndian(page.Slice(24, 4)))
            throw new CorruptDatabaseException($"Paged page {expectedPageId} payload checksum mismatch.");
        var kind = (PagedPageKind)page[5];
        if (!Enum.IsDefined(kind) || kind == PagedPageKind.Free)
            throw new CorruptDatabaseException($"Paged page {expectedPageId} has invalid kind {page[5]}.");
        var length = BinaryPrimitives.ReadInt32LittleEndian(page.Slice(16, 4));
        if (length < 0 || length > PagePayloadMax)
            throw new CorruptDatabaseException($"Paged page {expectedPageId} has invalid payload length {length}.");
        return new PagedPageData(kind, page.Slice(PageHeaderSize, length).ToArray());
    }

    public static byte[] EncodeManifest(PagedManifest manifest, StorageCrypto? crypto = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Generation == 0) throw new ArgumentOutOfRangeException(nameof(manifest), "Manifest generation must be positive.");
        if (manifest.RootPageId > manifest.HighestPageId)
            throw new ArgumentOutOfRangeException(nameof(manifest), "Root page id must not exceed highest allocated page id.");
        var bytes = new byte[ManifestSlotSize];
        ManifestMagic.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(4, 8), manifest.Generation);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(12, 8), manifest.RootPageId);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(20, 8), manifest.HighestPageId);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(28, 8), manifest.CheckpointLsn);
        if (crypto is not null) crypto.ComputeManifestMac(bytes.AsSpan(0, 36)).CopyTo(bytes, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(252, 4), Crc32.HashToUInt32(bytes.AsSpan(0, 252)));
        return bytes;
    }

    public static bool TryDecodeManifest(ReadOnlySpan<byte> bytes, int slotIndex, out PagedManifest? manifest, StorageCrypto? crypto = null)
    {
        manifest = null;
        if (bytes.Length < ManifestSlotSize) return false;
        if (!bytes[..4].SequenceEqual(ManifestMagic)) return false;
        if (Crc32.HashToUInt32(bytes[..252]) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(252, 4))) return false;
        if (crypto is not null && !crypto.VerifyManifestMac(bytes[..36], bytes.Slice(36, 32))) return false;
        var generation = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(4, 8));
        var root = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(12, 8));
        var highest = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(20, 8));
        var lsn = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(28, 8));
        if (generation == 0 || root > highest || lsn < 0) return false;
        manifest = new PagedManifest
        {
            SlotIndex = slotIndex,
            Generation = generation,
            RootPageId = root,
            HighestPageId = highest,
            CheckpointLsn = lsn
        };
        return true;
    }
}

internal static class PagedStorageText
{
    public static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
}
