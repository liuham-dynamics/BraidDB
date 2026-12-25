using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using BraidDB.Mapping;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Internal.Storage;

internal static class StorageFormat
{
    public const int HeaderSize = 64;
    public const int ManifestOffset = HeaderSize;
    public const int ManifestSlotSize = 256;
    public const int DataOffset = HeaderSize + (ManifestSlotSize * 2);
    public const int WalHeaderSize = 32;
    public const int WalFrameHeaderSize = 32;
    public const int MaxSnapshotBytes = 256 * 1024 * 1024;
    public const int MaxWalFramePayloadBytes = 64 * 1024 * 1024;
    public const int MaxCatalogBytes = 64 * 1024 * 1024;
    public const int MaxStringBytes = 1024 * 1024;
    public const int MaxEntries = 10_000_000;
    public const int MaxPropertiesPerEntity = 1_000_000;
    public const int MaxLabelsPerNode = 1_000_000;
    public const int MaxTransactionsPerFrame = 4096;
    public const int MaxOperationsPerTransaction = 10_000_000;
    public const int MaxGraphValueBytes = 32 * 1024 * 1024;
    public const byte FormatMajor = 1;
    public const byte FormatMinor = 0;
    public const byte EncryptedFormatMinor = 1;
    public const byte FeatureFlagsWal = 1;
    public const byte FeatureFlagsEncrypted = 2;
    public const int CryptoMetadataOffset = HeaderSize;
    public const int CryptoMetadataSize = StorageCrypto.MetadataSize;
    public const int EncryptedManifestOffset = CryptoMetadataOffset + CryptoMetadataSize;
    public const int EncryptedDataOffset = EncryptedManifestOffset + (ManifestSlotSize * 2);

    public static readonly byte[] MainMagic = [(byte)'B', (byte)'R', (byte)'A', (byte)'I', (byte)'D'];
    public static readonly byte[] ManifestMagic = [(byte)'B', (byte)'R', (byte)'M', (byte)'1'];
    public static readonly byte[] SnapshotMagic = [(byte)'B', (byte)'R', (byte)'S', (byte)'1'];
    public static readonly byte[] WalMagic = [(byte)'B', (byte)'R', (byte)'W', (byte)'L'];
    public static readonly byte[] WalFrameMagic = [(byte)'B', (byte)'R', (byte)'W', (byte)'1'];
    public static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
}

internal sealed class MainHeader
{
    public Guid DatabaseUuid { get; init; }
    public byte FormatMajor { get; init; }
    public byte FormatMinor { get; init; }
    public byte FeatureFlags { get; init; }
    public bool IsEncrypted => (FeatureFlags & StorageFormat.FeatureFlagsEncrypted) != 0;
}

internal readonly record struct StorageLayout(int ManifestOffset, int DataOffset, bool Encrypted, int CryptoMetadataOffset)
{
    public static StorageLayout For(MainHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return header.IsEncrypted
            ? new StorageLayout(StorageFormat.EncryptedManifestOffset, StorageFormat.EncryptedDataOffset, true, StorageFormat.CryptoMetadataOffset)
            : new StorageLayout(StorageFormat.ManifestOffset, StorageFormat.DataOffset, false, 0);
    }
}

internal sealed class ManifestSlot
{
    public int SlotIndex { get; init; }
    public ulong Generation { get; init; }
    public long CheckpointLsn { get; init; }
    public long SnapshotOffset { get; init; }
    public int SnapshotLength { get; init; }
    public uint SnapshotCrc32 { get; init; }
}

internal static class StorageHeaderCodec
{
    public static byte[] EncodeMainHeader(MainHeader header)
    {
        var bytes = new byte[StorageFormat.HeaderSize];
        StorageFormat.MainMagic.CopyTo(bytes, 0);
        bytes[5] = header.FormatMajor;
        bytes[6] = header.FormatMinor;
        bytes[7] = header.FeatureFlags;
        header.DatabaseUuid.TryWriteBytes(bytes.AsSpan(8, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), Crc32.HashToUInt32(bytes.AsSpan(0, 28)));
        return bytes;
    }

    public static MainHeader DecodeMainHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < StorageFormat.HeaderSize) throw new CorruptDatabaseException("Database header is truncated.");
        if (!bytes[..5].SequenceEqual(StorageFormat.MainMagic)) throw new CorruptDatabaseException("Database magic is not 'BRAID'.");
        var storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4));
        if (Crc32.HashToUInt32(bytes[..28]) != storedCrc) throw new CorruptDatabaseException("Database header checksum mismatch.");
        var major = bytes[5];
        var minor = bytes[6];
        if (major > StorageFormat.FormatMajor)
            throw new UnsupportedFormatException($"Database format version {major}.{minor} is newer than supported version {StorageFormat.FormatMajor}.{StorageFormat.EncryptedFormatMinor}.");
        if (major != StorageFormat.FormatMajor)
            throw new UnsupportedFormatException($"Database format major version {major} is not supported (expected {StorageFormat.FormatMajor}).");
        if (minor > StorageFormat.EncryptedFormatMinor)
            throw new UnsupportedFormatException($"Database format minor version {major}.{minor} is newer than supported {StorageFormat.FormatMajor}.{StorageFormat.EncryptedFormatMinor}.");
        var flags = bytes[7];
        var encrypted = (flags & StorageFormat.FeatureFlagsEncrypted) != 0;
        if (encrypted && minor != StorageFormat.EncryptedFormatMinor)
            throw new CorruptDatabaseException("Encrypted database format minor version is invalid.");
        if (!encrypted && minor != StorageFormat.FormatMinor)
            throw new CorruptDatabaseException($"Database format minor version {minor} is invalid without the encryption feature flag.");
        return new MainHeader
        {
            FormatMajor = major,
            FormatMinor = minor,
            FeatureFlags = flags,
            DatabaseUuid = new Guid(bytes.Slice(8, 16))
        };
    }

    public static byte[] EncodeManifest(ManifestSlot slot, StorageCrypto? crypto = null)
    {
        var bytes = new byte[StorageFormat.ManifestSlotSize];
        StorageFormat.ManifestMagic.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(4, 8), slot.Generation);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(12, 8), slot.CheckpointLsn);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(20, 8), slot.SnapshotOffset);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28, 4), slot.SnapshotLength);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), slot.SnapshotCrc32);
        if (crypto is not null) crypto.ComputeManifestMac(bytes.AsSpan(0, 36)).CopyTo(bytes, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(252, 4), Crc32.HashToUInt32(bytes.AsSpan(0, 252)));
        return bytes;
    }

    public static bool TryDecodeManifest(ReadOnlySpan<byte> bytes, int slotIndex, out ManifestSlot? slot, StorageCrypto? crypto = null)
    {
        slot = null;
        if (bytes.Length < StorageFormat.ManifestSlotSize) return false;
        if (!bytes[..4].SequenceEqual(StorageFormat.ManifestMagic)) return false;
        var storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(252, 4));
        if (Crc32.HashToUInt32(bytes[..252]) != storedCrc) return false;
        if (crypto is not null && !crypto.VerifyManifestMac(bytes[..36], bytes.Slice(36, 32))) return false;
        var generation = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(4, 8));
        var checkpointLsn = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(12, 8));
        var offset = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(20, 8));
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(28, 4));
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(32, 4));
        if (generation == 0 || checkpointLsn < 0 || offset < StorageFormat.DataOffset || length <= 0 || length > StorageFormat.MaxSnapshotBytes + StorageCrypto.TagSize) return false;
        slot = new ManifestSlot
        {
            SlotIndex = slotIndex,
            Generation = generation,
            CheckpointLsn = checkpointLsn,
            SnapshotOffset = offset,
            SnapshotLength = length,
            SnapshotCrc32 = crc
        };
        return true;
    }

    public static byte[] EncodeWalHeader(Guid databaseUuid)
    {
        var bytes = new byte[StorageFormat.WalHeaderSize];
        StorageFormat.WalMagic.CopyTo(bytes, 0);
        bytes[4] = 1;
        databaseUuid.TryWriteBytes(bytes.AsSpan(8, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), Crc32.HashToUInt32(bytes.AsSpan(0, 28)));
        return bytes;
    }

    public static Guid DecodeWalHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < StorageFormat.WalHeaderSize) throw new CorruptDatabaseException("WAL header is truncated.");
        if (!bytes[..4].SequenceEqual(StorageFormat.WalMagic)) throw new CorruptDatabaseException("WAL magic is invalid.");
        if (bytes[4] != 1) throw new UnsupportedFormatException($"WAL version {bytes[4]} is not supported.");
        if (Crc32.HashToUInt32(bytes[..28]) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)))
            throw new CorruptDatabaseException("WAL header checksum mismatch.");
        return new Guid(bytes.Slice(8, 16));
    }
}

internal sealed class ByteBufferWriter
{
    private readonly ArrayBufferWriter<byte> _writer = new(256);

    public int WrittenCount => _writer.WrittenCount;
    public ReadOnlySpan<byte> WrittenSpan => _writer.WrittenSpan;

    public void WriteByte(byte value)
    {
        Span<byte> buffer = [value];
        _writer.Write(buffer);
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes) => _writer.Write(bytes);

    public void WriteInt32(int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        _writer.Write(buffer);
    }

    public void WriteUInt32(uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        _writer.Write(buffer);
    }

    public void WriteInt64(long value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        _writer.Write(buffer);
    }

    public void WriteUInt64(ulong value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        _writer.Write(buffer);
    }

    public void WriteString(string value)
    {
        byte[] bytes;
        try { bytes = StorageFormat.StrictUtf8.GetBytes(value); }
        catch (EncoderFallbackException ex) { throw new InvalidOperationException("Storage string contains invalid UTF-16.", ex); }
        if (bytes.Length > StorageFormat.MaxStringBytes) throw new InvalidOperationException($"Storage string exceeds {StorageFormat.MaxStringBytes} UTF-8 bytes.");
        WriteInt32(bytes.Length);
        WriteBytes(bytes);
    }

    public byte[] ToArray() => _writer.WrittenSpan.ToArray();
}

internal ref struct StorageByteReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    public StorageByteReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
    }

    public int Remaining => _data.Length - _position;
    public bool IsEmpty => _position == _data.Length;

    public byte ReadByte()
    {
        Ensure(1);
        return _data[_position++];
    }

    public ReadOnlySpan<byte> ReadBytes(int count)
    {
        Ensure(count);
        var slice = _data.Slice(_position, count);
        _position += count;
        return slice;
    }

    public int ReadInt32()
    {
        Ensure(4);
        var value = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(_position, 4));
        _position += 4;
        return value;
    }

    public uint ReadUInt32()
    {
        Ensure(4);
        var value = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(_position, 4));
        _position += 4;
        return value;
    }

    public long ReadInt64()
    {
        Ensure(8);
        var value = BinaryPrimitives.ReadInt64LittleEndian(_data.Slice(_position, 8));
        _position += 8;
        return value;
    }

    public ulong ReadUInt64()
    {
        Ensure(8);
        var value = BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice(_position, 8));
        _position += 8;
        return value;
    }

    public int ReadCount(int max, string what)
    {
        var count = ReadInt32();
        if (count < 0 || count > max) throw new InvalidDataException($"Invalid {what} count {count} (maximum {max}).");
        return count;
    }

    public string ReadString()
    {
        var length = ReadCount(StorageFormat.MaxStringBytes, "string byte");
        try { return StorageFormat.StrictUtf8.GetString(ReadBytes(length)); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8 string.", ex); }
    }

    public GraphValue ReadGraphValue()
    {
        var length = ReadCount(StorageFormat.MaxGraphValueBytes, "graph value byte");
        try { return GraphValueCodec.Decode(ReadBytes(length)); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException("Invalid encoded graph value.", ex);
        }
    }

    private void Ensure(int count)
    {
        if (count < 0 || count > _data.Length - _position) throw new InvalidDataException("Unexpected end of storage payload.");
    }
}

internal sealed class RawNode
{
    public ulong Id { get; init; }
    public long VersionLsn { get; init; }
    public int PrimaryLabelId { get; init; }
    public int[] LabelIds { get; init; } = [];
    public Dictionary<int, GraphValue> Properties { get; init; } = new();
}

internal sealed class RawRelationship
{
    public ulong Id { get; init; }
    public long VersionLsn { get; init; }
    public int TypeId { get; init; }
    public ulong Source { get; init; }
    public ulong Target { get; init; }
    public Dictionary<int, GraphValue> Properties { get; init; } = new();
}

internal sealed class SnapshotPayload
{
    public long CheckpointLsn { get; init; }
    public ulong NodeHighWaterMark { get; init; }
    public ulong RelationshipHighWaterMark { get; init; }
    public byte[] CatalogBytes { get; init; } = [];
    public string[] Labels { get; init; } = [];
    public string[] RelationshipTypes { get; init; } = [];
    public string[] PropertyKeys { get; init; } = [];
    public List<RawNode> Nodes { get; init; } = [];
    public List<RawRelationship> Relationships { get; init; } = [];
}

internal sealed class LoadedSnapshot
{
    public required GraphSnapshot Snapshot { get; init; }
    public bool CatalogDirty { get; init; }
    public bool HadCatalog { get; init; }
}

internal static class SnapshotCodec
{
    public static byte[] Encode(GraphSnapshot snapshot, byte[] catalogBytes)
    {
        if (catalogBytes.Length > StorageFormat.MaxCatalogBytes) throw new InvalidOperationException("Model catalog exceeds snapshot limit.");
        var writer = new ByteBufferWriter();
        writer.WriteBytes(StorageFormat.SnapshotMagic);
        writer.WriteByte(1);
        writer.WriteByte(0);
        writer.WriteByte(0);
        writer.WriteByte(0);
        writer.WriteInt64(snapshot.Version);
        writer.WriteUInt64(snapshot.NodeHighWaterMark);
        writer.WriteUInt64(snapshot.RelationshipHighWaterMark);
        writer.WriteInt32(catalogBytes.Length);
        writer.WriteBytes(catalogBytes);

        var runtime = snapshot.Runtime;
        var labels = new List<string>();
        for (var id = 1; id <= runtime.Labels.Count; id++) labels.Add(runtime.GetLabelName(id));
        var relTypes = new List<string>();
        for (var id = 1; id <= runtime.RelationshipTypes.Count; id++) relTypes.Add(runtime.GetRelationshipTypeName(id));
        var propKeys = new List<string>();
        for (var id = 1; id <= runtime.PropertyKeys.Count; id++) propKeys.Add(runtime.GetPropertyName(id));

        WriteStrings(writer, labels);
        WriteStrings(writer, relTypes);
        WriteStrings(writer, propKeys);

        var nodes = snapshot.GetAllNodes();
        writer.WriteInt32(nodes.Length);
        foreach (var node in nodes)
        {
            writer.WriteUInt64(node.Id.Value);
            writer.WriteInt64(node.VersionLsn);
            writer.WriteInt32(node.PrimaryLabelId);
            writer.WriteInt32(node.LabelIds.Count);
            foreach (var label in node.LabelIds) writer.WriteInt32(label);
            WriteProperties(writer, node.Properties);
        }

        var relationships = snapshot.GetAllRelationships();
        writer.WriteInt32(relationships.Length);
        foreach (var relationship in relationships)
        {
            writer.WriteUInt64(relationship.Id.Value);
            writer.WriteInt64(relationship.VersionLsn);
            writer.WriteInt32(relationship.TypeId);
            writer.WriteUInt64(relationship.Source.Value);
            writer.WriteUInt64(relationship.Target.Value);
            WriteProperties(writer, relationship.Properties);
        }

        var result = writer.ToArray();
        if (result.Length > StorageFormat.MaxSnapshotBytes) throw new InvalidOperationException("Snapshot exceeds maximum encoded size.");
        return result;
    }

    public static SnapshotPayload Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length > StorageFormat.MaxSnapshotBytes) throw new InvalidDataException("Snapshot exceeds maximum size.");
        var reader = new StorageByteReader(data);
        if (!reader.ReadBytes(4).SequenceEqual(StorageFormat.SnapshotMagic)) throw new InvalidDataException("Snapshot magic is invalid.");
        var version = reader.ReadByte();
        _ = reader.ReadByte();
        _ = reader.ReadByte();
        _ = reader.ReadByte();
        if (version != 1) throw new InvalidDataException($"Snapshot version {version} is not supported.");
        var checkpointLsn = reader.ReadInt64();
        if (checkpointLsn < 0) throw new InvalidDataException("Snapshot checkpoint LSN is negative.");
        var nodeHighWater = reader.ReadUInt64();
        var relHighWater = reader.ReadUInt64();
        var catalogLength = reader.ReadCount(StorageFormat.MaxCatalogBytes, "catalog byte");
        var catalogBytes = reader.ReadBytes(catalogLength).ToArray();
        var labels = ReadStrings(ref reader);
        var relTypes = ReadStrings(ref reader);
        var propKeys = ReadStrings(ref reader);

        var nodeCount = reader.ReadCount(1_000_000, "node");
        var nodes = new List<RawNode>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            var id = reader.ReadUInt64();
            var versionLsn = reader.ReadInt64();
            var primary = reader.ReadInt32();
            var labelCount = reader.ReadCount(StorageFormat.MaxLabelsPerNode, "node label");
            var labelIds = new int[labelCount];
            for (var j = 0; j < labelCount; j++)
            {
                labelIds[j] = reader.ReadInt32();
                if (labelIds[j] <= 0) throw new InvalidDataException("Node label id must be positive.");
            }

            nodes.Add(new RawNode
            {
                Id = id,
                VersionLsn = versionLsn,
                PrimaryLabelId = primary,
                LabelIds = labelIds,
                Properties = ReadProperties(ref reader)
            });
        }

        var relationshipCount = reader.ReadCount(1_000_000, "relationship");
        var relationships = new List<RawRelationship>(relationshipCount);
        for (var i = 0; i < relationshipCount; i++)
        {
            var id = reader.ReadUInt64();
            var versionLsn = reader.ReadInt64();
            var typeId = reader.ReadInt32();
            var source = reader.ReadUInt64();
            var target = reader.ReadUInt64();
            relationships.Add(new RawRelationship
            {
                Id = id,
                VersionLsn = versionLsn,
                TypeId = typeId,
                Source = source,
                Target = target,
                Properties = ReadProperties(ref reader)
            });
        }

        if (!reader.IsEmpty) throw new InvalidDataException("Trailing bytes after snapshot payload.");
        return new SnapshotPayload
        {
            CheckpointLsn = checkpointLsn,
            NodeHighWaterMark = nodeHighWater,
            RelationshipHighWaterMark = relHighWater,
            CatalogBytes = catalogBytes,
            Labels = labels,
            RelationshipTypes = relTypes,
            PropertyKeys = propKeys,
            Nodes = nodes,
            Relationships = relationships
        };
    }

    public static LoadedSnapshot Build(SnapshotPayload payload, ModelRuntime runtime, IdentifierAllocator allocator)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(allocator);
        var catalogDirty = false;
        var hadCatalog = payload.CatalogBytes.Length > 0;
        if (hadCatalog)
        {
            ModelCatalog stored;
            try { stored = ModelCatalog.FromBytes(payload.CatalogBytes); }
            catch (InvalidDataException ex) { throw new CorruptDatabaseException("BRAID-STOR-010", "Stored model catalog is corrupt.", ex); }
            if (runtime.Model is null)
                throw new ModelValidationException("BRAID-MODEL-070", "Database contains a mapped model; open it with options.Model containing the compiled GraphModel.");
            try { ModelCompatibilityValidator.EnsureCompatible(stored, runtime.Model); }
            catch (ModelMismatchException) { throw; }
            var newCatalog = ModelCatalog.FromModel(runtime.Model).ToBytes();
            catalogDirty = !payload.CatalogBytes.AsSpan().SequenceEqual(newCatalog);
        }
        else if (runtime.Model is not null)
        {
            catalogDirty = true;
        }

        var labelMap = new Dictionary<int, int>();
        for (var i = 0; i < payload.Labels.Length; i++) labelMap[i + 1] = runtime.GetOrAddLabelId(payload.Labels[i]);
        var relTypeMap = new Dictionary<int, int>();
        for (var i = 0; i < payload.RelationshipTypes.Length; i++) relTypeMap[i + 1] = runtime.GetOrAddRelationshipTypeId(payload.RelationshipTypes[i]);
        var propertyMap = new Dictionary<int, int>();
        for (var i = 0; i < payload.PropertyKeys.Length; i++) propertyMap[i + 1] = runtime.GetOrAddPropertyKeyId(payload.PropertyKeys[i]);

        var snapshot = GraphSnapshot.Empty(runtime, allocator);
        try
        {
            snapshot.AdvanceHighWaterMarks(payload.NodeHighWaterMark, payload.RelationshipHighWaterMark);
            var maxNodeId = 0UL;
            foreach (var raw in payload.Nodes)
            {
                if (raw.Id == 0) throw new InvalidDataException("Node id 0 is invalid.");
                var labels = raw.LabelIds.Select(id => Remap(labelMap, id, "label")).ToArray();
                var primary = raw.PrimaryLabelId == 0 ? 0 : Remap(labelMap, raw.PrimaryLabelId, "primary label");
                var properties = RemapProperties(raw.Properties, propertyMap);
                snapshot.AddNode(new NodeRecord(new NodeId(raw.Id), raw.VersionLsn, labels, properties, primary));
                if (raw.Id > maxNodeId) maxNodeId = raw.Id;
            }

            var maxRelId = 0UL;
            foreach (var raw in payload.Relationships)
            {
                if (raw.Id == 0 || raw.Source == 0 || raw.Target == 0) throw new InvalidDataException("Relationship id/endpoints must be nonzero.");
                var typeId = Remap(relTypeMap, raw.TypeId, "relationship type");
                var properties = RemapProperties(raw.Properties, propertyMap);
                snapshot.AddRelationship(new RelationshipRecord(new RelationshipId(raw.Id), raw.VersionLsn, typeId, new NodeId(raw.Source), new NodeId(raw.Target), properties));
                if (raw.Id > maxRelId) maxRelId = raw.Id;
            }

            snapshot.AdvanceHighWaterMarks(maxNodeId, maxRelId);
            snapshot.SetVersion(payload.CheckpointLsn);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or UniqueConstraintViolationException or GraphMappingException or ArgumentException)
        {
            throw new CorruptDatabaseException("BRAID-STOR-011", "Stored graph snapshot failed structural validation.", ex);
        }

        return new LoadedSnapshot { Snapshot = snapshot, CatalogDirty = catalogDirty, HadCatalog = hadCatalog };
    }

    private static int Remap(Dictionary<int, int> map, int oldId, string what)
        => map.TryGetValue(oldId, out var newId) ? newId : throw new InvalidDataException($"Unknown {what} dictionary id {oldId}.");

    private static Dictionary<int, GraphValue> RemapProperties(Dictionary<int, GraphValue> raw, Dictionary<int, int> map)
    {
        var result = new Dictionary<int, GraphValue>(raw.Count);
        foreach (var (oldId, value) in raw) result[Remap(map, oldId, "property")] = value;
        return result;
    }

    private static void WriteStrings(ByteBufferWriter writer, List<string> values)
    {
        writer.WriteInt32(values.Count);
        foreach (var value in values) writer.WriteString(value);
    }

    private static string[] ReadStrings(ref StorageByteReader reader)
    {
        var count = reader.ReadCount(StorageFormat.MaxEntries, "dictionary entry");
        var values = new string[count];
        for (var i = 0; i < count; i++) values[i] = reader.ReadString();
        return values;
    }

    private static void WriteProperties(ByteBufferWriter writer, IReadOnlyDictionary<int, GraphValue> properties)
    {
        writer.WriteInt32(properties.Count);
        foreach (var (id, value) in properties.OrderBy(pair => pair.Key))
        {
            writer.WriteInt32(id);
            var encoded = GraphValueCodec.Encode(value);
            if (encoded.Length > StorageFormat.MaxGraphValueBytes) throw new InvalidOperationException("Graph value exceeds storage limit.");
            writer.WriteInt32(encoded.Length);
            writer.WriteBytes(encoded);
        }
    }

    private static Dictionary<int, GraphValue> ReadProperties(ref StorageByteReader reader)
    {
        var count = reader.ReadCount(StorageFormat.MaxPropertiesPerEntity, "property");
        var properties = new Dictionary<int, GraphValue>(count);
        for (var i = 0; i < count; i++)
        {
            var id = reader.ReadInt32();
            if (id <= 0) throw new InvalidDataException("Property id must be positive.");
            var value = reader.ReadGraphValue();
            if (!properties.TryAdd(id, value)) throw new InvalidDataException($"Duplicate property id {id} in entity.");
        }

        return properties;
    }
}

internal abstract class WalRecord
{
}

internal sealed class WalPutNodeRecord : WalRecord
{
    public WalPutNodeRecord(NodeRecord node) => Node = node;
    public NodeRecord Node { get; }
}

internal sealed class WalDeleteNodeRecord : WalRecord
{
    public WalDeleteNodeRecord(NodeId nodeId) => NodeId = nodeId;
    public NodeId NodeId { get; }
}

internal sealed class WalPutRelationshipRecord : WalRecord
{
    public WalPutRelationshipRecord(RelationshipRecord relationship) => Relationship = relationship;
    public RelationshipRecord Relationship { get; }
}

internal sealed class WalDeleteRelationshipRecord : WalRecord
{
    public WalDeleteRelationshipRecord(RelationshipId relationshipId) => RelationshipId = relationshipId;
    public RelationshipId RelationshipId { get; }
}

internal sealed class WalTransaction
{
    public WalTransaction(long lsn, IReadOnlyList<WalRecord> records, bool aborted = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lsn);
        Lsn = lsn;
        Records = records.ToArray();
        Aborted = aborted;
    }

    public long Lsn { get; }
    public IReadOnlyList<WalRecord> Records { get; }
    public bool Aborted { get; }
}

internal sealed class WalFrame
{
    public WalFrame(
        long lsn,
        long prevLsn,
        IReadOnlyList<WalTransaction> transactions,
        IReadOnlyList<string>? labels = null,
        IReadOnlyList<string>? relationshipTypes = null,
        IReadOnlyList<string>? propertyKeys = null)
    {
        Lsn = lsn;
        PrevLsn = prevLsn;
        Transactions = transactions.ToArray();
        Labels = labels?.ToArray() ?? [];
        RelationshipTypes = relationshipTypes?.ToArray() ?? [];
        PropertyKeys = propertyKeys?.ToArray() ?? [];
    }

    public long Lsn { get; }
    public long PrevLsn { get; }
    public IReadOnlyList<WalTransaction> Transactions { get; }
    public IReadOnlyList<string> Labels { get; }
    public IReadOnlyList<string> RelationshipTypes { get; }
    public IReadOnlyList<string> PropertyKeys { get; }
}

internal sealed class WalDecodeResult
{
    public List<WalFrame> Frames { get; } = [];
    public int ValidLength { get; set; }
    public bool HadTornTail { get; set; }
}

internal static class WalCodec
{
    private const byte BeginTxn = 1;
    private const byte CommitTxn = 2;
    private const byte AbortTxn = 3;
    private const byte PutNode = 10;
    private const byte DeleteNode = 11;
    private const byte PutRelationship = 12;
    private const byte DeleteRelationship = 13;

    public static byte[] EncodeFrame(WalFrame frame, StorageCrypto? crypto = null, Guid databaseUuid = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Lsn <= 0) throw new ArgumentOutOfRangeException(nameof(frame));
        if (frame.PrevLsn < 0) throw new ArgumentOutOfRangeException(nameof(frame));
        if (frame.Transactions.Count == 0 || frame.Transactions.Count > StorageFormat.MaxTransactionsPerFrame)
            throw new ArgumentException("A WAL frame requires between 1 and MaxTransactionsPerFrame transactions.", nameof(frame));
        var payloadWriter = new ByteBufferWriter();
        payloadWriter.WriteInt32(frame.Transactions.Count);
        WriteWalStrings(payloadWriter, frame.Labels);
        WriteWalStrings(payloadWriter, frame.RelationshipTypes);
        WriteWalStrings(payloadWriter, frame.PropertyKeys);
        foreach (var transaction in frame.Transactions)
        {
            if (transaction.Lsn <= 0 || transaction.Lsn > frame.Lsn)
                throw new ArgumentException("Transaction LSN must be positive and not exceed the frame LSN.", nameof(frame));
            payloadWriter.WriteByte(BeginTxn);
            payloadWriter.WriteInt64(transaction.Lsn);
            payloadWriter.WriteInt32(transaction.Records.Count);
            foreach (var record in transaction.Records) EncodeRecord(payloadWriter, record);
            payloadWriter.WriteByte(transaction.Aborted ? AbortTxn : CommitTxn);
        }

        if (payloadWriter.WrittenCount > StorageFormat.MaxWalFramePayloadBytes)
            throw new ArgumentException($"WAL frame payload exceeds {StorageFormat.MaxWalFramePayloadBytes} bytes.", nameof(frame));
        var plainPayload = payloadWriter.WrittenSpan;
        byte[] payload;
        if (crypto is null)
        {
            payload = plainPayload.ToArray();
        }
        else
        {
            payload = crypto.EncryptV1WalFrame(databaseUuid, frame.Lsn, frame.PrevLsn, plainPayload);
        }

        var output = new byte[StorageFormat.WalFrameHeaderSize + payload.Length];
        StorageFormat.WalFrameMagic.CopyTo(output, 0);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4, 4), payload.Length);
        BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(8, 8), frame.Lsn);
        BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(16, 8), frame.PrevLsn);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24, 4), Crc32.HashToUInt32(payload));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(28, 4), Crc32.HashToUInt32(output.AsSpan(0, 28)));
        payload.CopyTo(output.AsSpan(StorageFormat.WalFrameHeaderSize));
        return output;
    }

    public static byte[] EncodeRecordsPayload(IReadOnlyList<WalTransaction> transactions)
    {
        // Convenience for callers that only need record payload bytes inside an existing frame envelope.
        if (transactions.Count == 0 || transactions.Count > StorageFormat.MaxTransactionsPerFrame)
            throw new ArgumentException("A WAL frame requires between 1 and MaxTransactionsPerFrame transactions.", nameof(transactions));
        var writer = new ByteBufferWriter();
        writer.WriteInt32(transactions.Count);
        WriteWalStrings(writer, []);
        WriteWalStrings(writer, []);
        WriteWalStrings(writer, []);
        foreach (var transaction in transactions)
        {
            writer.WriteByte(BeginTxn);
            writer.WriteInt64(transaction.Lsn);
            writer.WriteInt32(transaction.Records.Count);
            foreach (var record in transaction.Records) EncodeRecord(writer, record);
            writer.WriteByte(transaction.Aborted ? AbortTxn : CommitTxn);
        }

        if (writer.WrittenCount > StorageFormat.MaxWalFramePayloadBytes) throw new ArgumentException("WAL payload exceeds frame limit.");
        return writer.ToArray();
    }

    public static WalDecodeResult DecodeFrames(ReadOnlySpan<byte> walBytes, StorageCrypto? crypto = null, Guid databaseUuid = default)
    {
        var result = new WalDecodeResult();
        if (walBytes.Length <= StorageFormat.WalHeaderSize)
        {
            result.ValidLength = StorageFormat.WalHeaderSize;
            result.HadTornTail = walBytes.Length < StorageFormat.WalHeaderSize;
            return result;
        }

        var offset = StorageFormat.WalHeaderSize;
        while (offset < walBytes.Length)
        {
            var remaining = walBytes.Length - offset;
            if (remaining < StorageFormat.WalFrameHeaderSize)
            {
                result.HadTornTail = true;
                break;
            }

            var header = walBytes.Slice(offset, StorageFormat.WalFrameHeaderSize);
            if (!header[..4].SequenceEqual(StorageFormat.WalFrameMagic)
                || Crc32.HashToUInt32(header[..28]) != BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(28, 4)))
            {
                result.HadTornTail = true;
                break;
            }

            var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
            var maxPayload = crypto is null ? StorageFormat.MaxWalFramePayloadBytes : StorageFormat.MaxWalFramePayloadBytes + StorageCrypto.TagSize;
            if (payloadLength < 0 || payloadLength > maxPayload)
            {
                result.HadTornTail = true;
                break;
            }

            if (remaining - StorageFormat.WalFrameHeaderSize < payloadLength)
            {
                result.HadTornTail = true;
                break;
            }

            var payload = walBytes.Slice(offset + StorageFormat.WalFrameHeaderSize, payloadLength);
            if (Crc32.HashToUInt32(payload) != BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(24, 4)))
            {
                result.HadTornTail = true;
                break;
            }

            var lsn = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(8, 8));
            var prevLsn = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(16, 8));
            if (lsn <= 0 || prevLsn < 0)
            {
                result.HadTornTail = true;
                break;
            }

            try
            {
                var plainPayload = crypto is null ? payload : crypto.DecryptV1WalFrame(databaseUuid, lsn, prevLsn, payload);
                var frame = DecodePayload(plainPayload, lsn, prevLsn);
                result.Frames.Add(frame);
                offset += StorageFormat.WalFrameHeaderSize + payloadLength;
                result.ValidLength = offset;
            }
            catch (InvalidDataException)
            {
                // A checksum-valid frame with malformed internal records is corrupt committed data.
                throw new CorruptDatabaseException("BRAID-STOR-012", $"WAL frame at LSN {lsn} has malformed logical records.");
            }
        }

        if (result.ValidLength == 0) result.ValidLength = StorageFormat.WalHeaderSize;
        return result;
    }

    private static void WriteWalStrings(ByteBufferWriter writer, IReadOnlyList<string> values)
    {
        if (values.Count > StorageFormat.MaxEntries) throw new ArgumentException("WAL dictionary table exceeds maximum entry count.");
        writer.WriteInt32(values.Count);
        foreach (var value in values) writer.WriteString(value);
    }

    private static string[] ReadWalStrings(ref StorageByteReader reader)
    {
        var count = reader.ReadCount(StorageFormat.MaxEntries, "WAL dictionary entry");
        var values = new string[count];
        for (var i = 0; i < count; i++) values[i] = reader.ReadString();
        return values;
    }

    private static WalFrame DecodePayload(ReadOnlySpan<byte> payload, long lsn, long prevLsn)
    {
        var reader = new StorageByteReader(payload);
        var txnCount = reader.ReadCount(StorageFormat.MaxTransactionsPerFrame, "transaction");
        if (txnCount == 0) throw new InvalidDataException("WAL frame has no transactions.");
        var labels = ReadWalStrings(ref reader);
        var relationshipTypes = ReadWalStrings(ref reader);
        var propertyKeys = ReadWalStrings(ref reader);
        var transactions = new List<WalTransaction>(txnCount);
        for (var t = 0; t < txnCount; t++)
        {
            if (reader.ReadByte() != BeginTxn) throw new InvalidDataException("WAL transaction missing begin marker.");
            var txnLsn = reader.ReadInt64();
            if (txnLsn <= 0) throw new InvalidDataException("WAL transaction LSN must be positive.");
            var opCount = reader.ReadCount(StorageFormat.MaxOperationsPerTransaction, "WAL operation");
            var records = new List<WalRecord>(opCount);
            for (var i = 0; i < opCount; i++) records.Add(DecodeRecord(ref reader));
            var terminator = reader.ReadByte();
            if (terminator is not (CommitTxn or AbortTxn)) throw new InvalidDataException("WAL transaction missing commit/abort marker.");
            transactions.Add(new WalTransaction(txnLsn, records, terminator == AbortTxn));
        }

        if (!reader.IsEmpty) throw new InvalidDataException("Trailing bytes in WAL payload.");
        return new WalFrame(lsn, prevLsn, transactions, labels, relationshipTypes, propertyKeys);
    }

    private static void EncodeRecord(ByteBufferWriter writer, WalRecord record)
    {
        switch (record)
        {
            case WalPutNodeRecord putNode:
                writer.WriteByte(PutNode);
                WriteNode(writer, putNode.Node);
                break;
            case WalDeleteNodeRecord deleteNode:
                if (deleteNode.NodeId.IsNone) throw new ArgumentException("DeleteNode record requires a non-none NodeId.");
                writer.WriteByte(DeleteNode);
                writer.WriteUInt64(deleteNode.NodeId.Value);
                break;
            case WalPutRelationshipRecord putRelationship:
                writer.WriteByte(PutRelationship);
                WriteRelationship(writer, putRelationship.Relationship);
                break;
            case WalDeleteRelationshipRecord deleteRelationship:
                if (deleteRelationship.RelationshipId.IsNone) throw new ArgumentException("DeleteRelationship record requires a non-none RelationshipId.");
                writer.WriteByte(DeleteRelationship);
                writer.WriteUInt64(deleteRelationship.RelationshipId.Value);
                break;
            default:
                throw new ArgumentException($"Unsupported WAL record type {record.GetType().Name}.");
        }
    }

    private static WalRecord DecodeRecord(ref StorageByteReader reader)
    {
        var kind = reader.ReadByte();
        return kind switch
        {
            PutNode => new WalPutNodeRecord(ReadNode(ref reader)),
            DeleteNode => new WalDeleteNodeRecord(new NodeId(reader.ReadUInt64())),
            PutRelationship => new WalPutRelationshipRecord(ReadRelationship(ref reader)),
            DeleteRelationship => new WalDeleteRelationshipRecord(new RelationshipId(reader.ReadUInt64())),
            _ => throw new InvalidDataException($"Unknown WAL record kind {kind}.")
        };
    }

    private static void WriteNode(ByteBufferWriter writer, NodeRecord node)
    {
        writer.WriteUInt64(node.Id.Value);
        writer.WriteInt64(node.VersionLsn);
        writer.WriteInt32(node.PrimaryLabelId);
        writer.WriteInt32(node.LabelIds.Count);
        foreach (var label in node.LabelIds) writer.WriteInt32(label);
        WriteProperties(writer, node.Properties);
    }

    private static NodeRecord ReadNode(ref StorageByteReader reader)
    {
        var id = reader.ReadUInt64();
        var versionLsn = reader.ReadInt64();
        var primary = reader.ReadInt32();
        var labelCount = reader.ReadCount(StorageFormat.MaxLabelsPerNode, "node label");
        var labels = new int[labelCount];
        for (var i = 0; i < labelCount; i++) labels[i] = reader.ReadInt32();
        var properties = ReadProperties(ref reader);
        if (id == 0 || versionLsn < 0) throw new InvalidDataException("Invalid node record header.");
        return new NodeRecord(new NodeId(id), versionLsn, labels, properties, primary);
    }

    private static void WriteRelationship(ByteBufferWriter writer, RelationshipRecord relationship)
    {
        writer.WriteUInt64(relationship.Id.Value);
        writer.WriteInt64(relationship.VersionLsn);
        writer.WriteInt32(relationship.TypeId);
        writer.WriteUInt64(relationship.Source.Value);
        writer.WriteUInt64(relationship.Target.Value);
        WriteProperties(writer, relationship.Properties);
    }

    private static RelationshipRecord ReadRelationship(ref StorageByteReader reader)
    {
        var id = reader.ReadUInt64();
        var versionLsn = reader.ReadInt64();
        var typeId = reader.ReadInt32();
        var source = reader.ReadUInt64();
        var target = reader.ReadUInt64();
        var properties = ReadProperties(ref reader);
        if (id == 0 || source == 0 || target == 0 || versionLsn < 0) throw new InvalidDataException("Invalid relationship record header.");
        return new RelationshipRecord(new RelationshipId(id), versionLsn, typeId, new NodeId(source), new NodeId(target), properties);
    }

    private static void WriteProperties(ByteBufferWriter writer, IReadOnlyDictionary<int, GraphValue> properties)
    {
        writer.WriteInt32(properties.Count);
        foreach (var (id, value) in properties.OrderBy(pair => pair.Key))
        {
            writer.WriteInt32(id);
            var encoded = GraphValueCodec.Encode(value);
            if (encoded.Length > StorageFormat.MaxGraphValueBytes) throw new InvalidOperationException("Graph value exceeds storage limit.");
            writer.WriteInt32(encoded.Length);
            writer.WriteBytes(encoded);
        }
    }

    private static Dictionary<int, GraphValue> ReadProperties(ref StorageByteReader reader)
    {
        var count = reader.ReadCount(StorageFormat.MaxPropertiesPerEntity, "property");
        var properties = new Dictionary<int, GraphValue>(count);
        for (var i = 0; i < count; i++)
        {
            var id = reader.ReadInt32();
            if (id <= 0) throw new InvalidDataException("Property id must be positive.");
            var value = reader.ReadGraphValue();
            if (!properties.TryAdd(id, value)) throw new InvalidDataException("Duplicate property id in WAL record.");
        }

        return properties;
    }
}
