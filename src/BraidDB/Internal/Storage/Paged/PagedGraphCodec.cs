using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Internal.Storage.Paged;

internal sealed record PagedCatalog(
    long Lsn,
    ulong NodeHighWaterMark,
    ulong RelationshipHighWaterMark,
    long NodeRoot,
    long RelationshipRoot,
    long LabelIndexRoot,
    long TypeIndexRoot,
    long OutgoingIndexRoot,
    long IncomingIndexRoot)
{
    public static PagedCatalog Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0);

    public byte[] Encode()
    {
        var writer = new ByteBufferWriter();
        writer.WriteInt32(1);
        writer.WriteInt64(Lsn);
        writer.WriteUInt64(NodeHighWaterMark);
        writer.WriteUInt64(RelationshipHighWaterMark);
        writer.WriteInt64(NodeRoot);
        writer.WriteInt64(RelationshipRoot);
        writer.WriteInt64(LabelIndexRoot);
        writer.WriteInt64(TypeIndexRoot);
        writer.WriteInt64(OutgoingIndexRoot);
        writer.WriteInt64(IncomingIndexRoot);
        return writer.ToArray();
    }

    public static PagedCatalog Decode(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new StorageByteReader(payload);
            var version = reader.ReadInt32();
            if (version != 1) throw new InvalidDataException($"Unsupported paged catalog version {version}.");
            var catalog = new PagedCatalog(
                reader.ReadInt64(),
                reader.ReadUInt64(),
                reader.ReadUInt64(),
                reader.ReadInt64(),
                reader.ReadInt64(),
                reader.ReadInt64(),
                reader.ReadInt64(),
                reader.ReadInt64(),
                reader.ReadInt64());
            if (!reader.IsEmpty) throw new InvalidDataException("Trailing bytes in paged catalog.");
            if (catalog.Lsn < 0 || catalog.NodeRoot < 0 || catalog.RelationshipRoot < 0 || catalog.LabelIndexRoot < 0
                || catalog.TypeIndexRoot < 0 || catalog.OutgoingIndexRoot < 0 || catalog.IncomingIndexRoot < 0)
                throw new InvalidDataException("Paged catalog contains negative fields.");
            return catalog;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
        {
            throw new CorruptDatabaseException("BRAID-STOR-011", "Paged catalog payload is corrupt.", ex);
        }
    }
}

internal static class PagedRecordCodec
{
    public static byte[] EncodeNode(NodeRecord node)
    {
        var writer = new ByteBufferWriter();
        writer.WriteUInt64(node.Id.Value);
        writer.WriteInt64(node.VersionLsn);
        writer.WriteInt32(node.PrimaryLabelId);
        writer.WriteInt32(node.LabelIds.Count);
        foreach (var label in node.LabelIds) writer.WriteInt32(label);
        WriteProperties(writer, node.Properties);
        return writer.ToArray();
    }

    public static NodeRecord DecodeNode(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new StorageByteReader(payload);
            var id = new NodeId(reader.ReadUInt64());
            var version = reader.ReadInt64();
            var primary = reader.ReadInt32();
            var labelCount = reader.ReadCount(StorageFormat.MaxLabelsPerNode, "paged node label");
            var labels = new int[labelCount];
            for (var i = 0; i < labelCount; i++) labels[i] = reader.ReadInt32();
            var properties = ReadProperties(ref reader);
            if (!reader.IsEmpty) throw new InvalidDataException("Trailing bytes in paged node record.");
            return new NodeRecord(id, version, labels, properties, primary);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new CorruptDatabaseException("BRAID-STOR-012", "Paged node record is corrupt.", ex);
        }
    }

    public static byte[] EncodeRelationship(RelationshipRecord relationship)
    {
        var writer = new ByteBufferWriter();
        writer.WriteUInt64(relationship.Id.Value);
        writer.WriteInt64(relationship.VersionLsn);
        writer.WriteInt32(relationship.TypeId);
        writer.WriteUInt64(relationship.Source.Value);
        writer.WriteUInt64(relationship.Target.Value);
        WriteProperties(writer, relationship.Properties);
        return writer.ToArray();
    }

    public static RelationshipRecord DecodeRelationship(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new StorageByteReader(payload);
            var id = new RelationshipId(reader.ReadUInt64());
            var version = reader.ReadInt64();
            var typeId = reader.ReadInt32();
            var source = new NodeId(reader.ReadUInt64());
            var target = new NodeId(reader.ReadUInt64());
            var properties = ReadProperties(ref reader);
            if (!reader.IsEmpty) throw new InvalidDataException("Trailing bytes in paged relationship record.");
            return new RelationshipRecord(id, version, typeId, source, target, properties);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new CorruptDatabaseException("BRAID-STOR-012", "Paged relationship record is corrupt.", ex);
        }
    }

    private static void WriteProperties(ByteBufferWriter writer, IReadOnlyDictionary<int, GraphValue> properties)
    {
        writer.WriteInt32(properties.Count);
        foreach (var (id, value) in properties.OrderBy(pair => pair.Key))
        {
            if (id <= 0) throw new ArgumentException("Property id must be positive.");
            writer.WriteInt32(id);
            var encoded = GraphValueCodec.Encode(value);
            writer.WriteInt32(encoded.Length);
            writer.WriteBytes(encoded);
        }
    }

    private static Dictionary<int, GraphValue> ReadProperties(ref StorageByteReader reader)
    {
        var count = reader.ReadCount(StorageFormat.MaxPropertiesPerEntity, "paged property");
        var properties = new Dictionary<int, GraphValue>(count);
        for (var i = 0; i < count; i++)
        {
            var id = reader.ReadInt32();
            if (id <= 0) throw new InvalidDataException("Property id must be positive.");
            var length = reader.ReadCount(StorageFormat.MaxGraphValueBytes, "paged graph value");
            var value = GraphValueCodec.Decode(reader.ReadBytes(length));
            if (!properties.TryAdd(id, value)) throw new InvalidDataException($"Duplicate property id {id} in paged record.");
        }

        return properties;
    }
}
