using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using BraidDB.Values;

namespace BraidDB.Mapping;

internal sealed class CatalogProperty
{
    public CatalogProperty(string name, GraphType graphType, GraphType? elementGraphType, bool required, bool indexed, bool unique, bool isKey)
    {
        Name = name;
        GraphType = graphType;
        ElementGraphType = elementGraphType;
        Required = required;
        Indexed = indexed;
        Unique = unique;
        IsKey = isKey;
    }

    public string Name { get; }
    public GraphType GraphType { get; }
    public GraphType? ElementGraphType { get; }
    public bool Required { get; }
    public bool Indexed { get; }
    public bool Unique { get; }
    public bool IsKey { get; }
    public string TypeDisplay => GraphTypeMapper.ToDisplay(GraphType, ElementGraphType);
}

internal sealed class CatalogIndex
{
    public CatalogIndex(string name, bool unique, IReadOnlyList<string> propertyNames)
    {
        Name = name;
        Unique = unique;
        PropertyNames = propertyNames.ToArray();
    }

    public string Name { get; }
    public bool Unique { get; }
    public IReadOnlyList<string> PropertyNames { get; }
}

internal sealed class CatalogNodeType
{
    public CatalogNodeType(
        string label,
        IReadOnlyList<string> additionalLabels,
        IReadOnlyList<CatalogProperty> properties,
        IReadOnlyList<CatalogIndex> indexes)
    {
        Label = label;
        AdditionalLabels = additionalLabels.ToArray();
        Properties = properties.ToArray();
        Indexes = indexes.ToArray();
    }

    public string Label { get; }
    public IReadOnlyList<string> AdditionalLabels { get; }
    public IReadOnlyList<CatalogProperty> Properties { get; }
    public IReadOnlyList<CatalogIndex> Indexes { get; }
}

internal sealed class CatalogRelationshipType
{
    public CatalogRelationshipType(
        string type,
        string sourceLabel,
        string targetLabel,
        IReadOnlyList<CatalogProperty> properties,
        IReadOnlyList<CatalogIndex> indexes)
    {
        Type = type;
        SourceLabel = sourceLabel;
        TargetLabel = targetLabel;
        Properties = properties.ToArray();
        Indexes = indexes.ToArray();
    }

    public string Type { get; }
    public string SourceLabel { get; }
    public string TargetLabel { get; }
    public IReadOnlyList<CatalogProperty> Properties { get; }
    public IReadOnlyList<CatalogIndex> Indexes { get; }
}

/// <summary>
/// Persistable, CLR-independent snapshot of graph schema semantics: schema mode, node/relationship types,
/// mapped properties, keys, indexes, and constraints. Serialized with bounded, checksummed binary encoding.
/// </summary>
internal sealed class ModelCatalog
{
    private const byte FormatVersion = 1;
    private const int MaxCatalogBytes = 64 * 1024 * 1024;
    private const int MaxStringBytes = 1024 * 1024;
    private const int MaxTypes = 100_000;
    private const int MaxProperties = 100_000;
    private const int MaxIndexes = 100_000;
    private const int MaxIndexProperties = 1024;
    private const int MaxLabels = 100_000;
    private static readonly byte[] Magic = [(byte)'B', (byte)'R', (byte)'M', (byte)'D'];
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _fingerprint;

    public ModelCatalog(
        SchemaMode schemaMode,
        IReadOnlyList<CatalogNodeType> nodeTypes,
        IReadOnlyList<CatalogRelationshipType> relationshipTypes)
    {
        SchemaMode = schemaMode;
        NodeTypes = nodeTypes.ToArray();
        RelationshipTypes = relationshipTypes.ToArray();
        _fingerprint = ModelFingerprint.Hash(BuildCanonicalText());
    }

    public SchemaMode SchemaMode { get; }
    public IReadOnlyList<CatalogNodeType> NodeTypes { get; }
    public IReadOnlyList<CatalogRelationshipType> RelationshipTypes { get; }
    public string Fingerprint => _fingerprint;

    public static ModelCatalog FromModel(GraphModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var nodeByClr = model.NodeTypes.ToDictionary(node => node.ClrType, node => node.Label);
        var nodes = model.NodeTypes
            .OrderBy(node => node.Label, StringComparer.Ordinal)
            .Select(node => new CatalogNodeType(
                node.Label,
                node.AdditionalLabels.OrderBy(label => label, StringComparer.Ordinal).ToArray(),
                node.Properties.OrderBy(property => property.Name, StringComparer.Ordinal).Select(ToCatalogProperty).ToArray(),
                node.Indexes.OrderBy(index => index.Name, StringComparer.Ordinal).Select(ToCatalogIndex).ToArray()))
            .ToArray();
        var relationships = model.RelationshipTypes
            .OrderBy(relationship => relationship.Type, StringComparer.Ordinal)
            .Select(relationship => new CatalogRelationshipType(
                relationship.Type,
                nodeByClr[relationship.SourceClrType],
                nodeByClr[relationship.TargetClrType],
                relationship.Properties.OrderBy(property => property.Name, StringComparer.Ordinal).Select(ToCatalogProperty).ToArray(),
                relationship.Indexes.OrderBy(index => index.Name, StringComparer.Ordinal).Select(ToCatalogIndex).ToArray()))
            .ToArray();
        return new ModelCatalog(model.SchemaMode, nodes, relationships);
    }

    public byte[] ToBytes()
    {
        using var stream = new MemoryStream();
        stream.Write(Magic);
        stream.WriteByte(FormatVersion);
        stream.WriteByte((byte)SchemaMode);

        WriteCount(stream, NodeTypes.Count, MaxTypes, "node type");
        foreach (var node in NodeTypes)
        {
            WriteString(stream, node.Label);
            WriteStringArray(stream, node.AdditionalLabels, MaxLabels, "additional label");
            WriteProperties(stream, node.Properties);
            WriteIndexes(stream, node.Indexes);
        }

        WriteCount(stream, RelationshipTypes.Count, MaxTypes, "relationship type");
        foreach (var relationship in RelationshipTypes)
        {
            WriteString(stream, relationship.Type);
            WriteString(stream, relationship.SourceLabel);
            WriteString(stream, relationship.TargetLabel);
            WriteProperties(stream, relationship.Properties);
            WriteIndexes(stream, relationship.Indexes);
        }

        var payload = stream.ToArray();
        if (payload.Length > MaxCatalogBytes - 4) throw new InvalidOperationException("Model catalog exceeds the maximum encoded size.");
        var result = new byte[payload.Length + 4];
        payload.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(payload.Length, 4), Crc32.HashToUInt32(payload));
        return result;
    }

    public static ModelCatalog FromBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < Magic.Length + 1 + 4 || data.Length > MaxCatalogBytes)
            throw new InvalidDataException("Model catalog payload has an invalid length.");
        var payload = data[..^4];
        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(data[^4..]);
        if (Crc32.HashToUInt32(payload) != expectedCrc)
            throw new InvalidDataException("Model catalog checksum mismatch.");

        var reader = new CatalogReader(payload);
        var magic = reader.ReadBytes(Magic.Length);
        if (!magic.SequenceEqual(Magic)) throw new InvalidDataException("Model catalog magic is invalid.");
        var version = reader.ReadByte();
        if (version != FormatVersion) throw new InvalidDataException($"Unsupported model catalog format version {version}.");
        var schemaByte = reader.ReadByte();
        if (schemaByte > (byte)SchemaMode.Closed) throw new InvalidDataException("Model catalog schema mode is invalid.");
        var schemaMode = (SchemaMode)schemaByte;

        var nodeCount = reader.ReadCount(MaxTypes, "node type");
        var nodes = new CatalogNodeType[nodeCount];
        var nodeLabels = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < nodeCount; i++)
        {
            var label = reader.ReadName("node type label");
            if (!nodeLabels.Add(label)) throw new InvalidDataException($"Duplicate node type label '{label}' in model catalog.");
            var additionalLabels = reader.ReadNameArray(MaxLabels, "additional label");
            var properties = ReadProperties(ref reader);
            var indexes = ReadIndexes(ref reader);
            nodes[i] = new CatalogNodeType(label, additionalLabels, properties, indexes);
        }

        var relationshipCount = reader.ReadCount(MaxTypes, "relationship type");
        var relationships = new CatalogRelationshipType[relationshipCount];
        var relationshipTypes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < relationshipCount; i++)
        {
            var type = reader.ReadName("relationship type");
            if (!relationshipTypes.Add(type)) throw new InvalidDataException($"Duplicate relationship type '{type}' in model catalog.");
            var sourceLabel = reader.ReadName("relationship source label");
            var targetLabel = reader.ReadName("relationship target label");
            var properties = ReadProperties(ref reader);
            var indexes = ReadIndexes(ref reader);
            relationships[i] = new CatalogRelationshipType(type, sourceLabel, targetLabel, properties, indexes);
        }

        if (!reader.IsEmpty) throw new InvalidDataException("Trailing bytes after model catalog payload.");
        return new ModelCatalog(schemaMode, nodes, relationships);
    }

    public string ComputeFingerprint() => _fingerprint;

    private string BuildCanonicalText()
    {
        var text = new StringBuilder();
        text.Append("schema=").Append(SchemaMode).Append(';');
        foreach (var node in NodeTypes.OrderBy(node => node.Label, StringComparer.Ordinal))
        {
            ModelFingerprint.AppendNode(
                text,
                node.Label,
                node.AdditionalLabels,
                node.Properties.Select(ToFingerprintProperty),
                node.Indexes.Select(ToFingerprintIndex));
        }

        foreach (var relationship in RelationshipTypes.OrderBy(relationship => relationship.Type, StringComparer.Ordinal))
        {
            ModelFingerprint.AppendRelationship(
                text,
                relationship.Type,
                relationship.SourceLabel,
                relationship.TargetLabel,
                relationship.Properties.Select(ToFingerprintProperty),
                relationship.Indexes.Select(ToFingerprintIndex));
        }

        return text.ToString();
    }

    private static CatalogProperty ToCatalogProperty(PropertyDefinition property)
        => new(property.Name, property.GraphType, property.ElementGraphType, property.Required, property.Indexed, property.Unique, property.IsKey);

    private static CatalogIndex ToCatalogIndex(IndexDefinition index)
        => new(index.Name, index.Unique, index.PropertyNames);

    private static FingerprintProperty ToFingerprintProperty(CatalogProperty property)
        => new(property.Name, property.TypeDisplay, property.Required, property.Indexed, property.Unique, property.IsKey);

    private static FingerprintIndex ToFingerprintIndex(CatalogIndex index)
        => new(index.Name, index.Unique, index.PropertyNames);

    private static void WriteProperties(MemoryStream stream, IReadOnlyList<CatalogProperty> properties)
    {
        WriteCount(stream, properties.Count, MaxProperties, "property");
        foreach (var property in properties)
        {
            WriteString(stream, property.Name);
            stream.WriteByte((byte)property.GraphType);
            stream.WriteByte(property.ElementGraphType is { } element ? (byte)element : (byte)0);
            stream.WriteByte((byte)((property.Required ? 1 : 0) | (property.Indexed ? 2 : 0) | (property.Unique ? 4 : 0) | (property.IsKey ? 8 : 0)));
        }
    }

    private static void WriteIndexes(MemoryStream stream, IReadOnlyList<CatalogIndex> indexes)
    {
        WriteCount(stream, indexes.Count, MaxIndexes, "index");
        foreach (var index in indexes)
        {
            WriteString(stream, index.Name);
            stream.WriteByte(index.Unique ? (byte)1 : (byte)0);
            WriteStringArray(stream, index.PropertyNames, MaxIndexProperties, "index property");
        }
    }

    private static void WriteStringArray(MemoryStream stream, IReadOnlyList<string> values, int maxCount, string what)
    {
        WriteCount(stream, values.Count, maxCount, what);
        foreach (var value in values) WriteString(stream, value);
    }

    private static void WriteCount(MemoryStream stream, int count, int max, string what)
    {
        if (count < 0 || count > max) throw new InvalidOperationException($"Model catalog {what} count {count} exceeds the limit {max}.");
        WriteInt32(stream, count);
    }

    private static void WriteString(MemoryStream stream, string value)
    {
        if (string.IsNullOrEmpty(value)) throw new InvalidOperationException("Model catalog names must not be empty.");
        byte[] bytes;
        try { bytes = StrictUtf8.GetBytes(value); }
        catch (EncoderFallbackException ex) { throw new InvalidOperationException("Model catalog string contains invalid UTF-16.", ex); }
        if (bytes.Length > MaxStringBytes) throw new InvalidOperationException($"Model catalog string exceeds {MaxStringBytes} UTF-8 bytes.");
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteInt32(MemoryStream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static CatalogProperty[] ReadProperties(ref CatalogReader reader)
    {
        var count = reader.ReadCount(MaxProperties, "property");
        var properties = new CatalogProperty[count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var name = reader.ReadName("property name");
            if (!names.Add(name)) throw new InvalidDataException($"Duplicate property '{name}' in model catalog entity type.");
            var typeByte = reader.ReadByte();
            var elementByte = reader.ReadByte();
            if (typeByte < (byte)GraphType.Boolean || typeByte > (byte)GraphType.DateTime)
                throw new InvalidDataException($"Invalid graph property type {typeByte} in model catalog.");
            var graphType = (GraphType)typeByte;
            GraphType? elementType = null;
            if (graphType == GraphType.List)
            {
                if (elementByte < (byte)GraphType.Boolean || elementByte > (byte)GraphType.DateTime || elementByte == (byte)GraphType.List)
                    throw new InvalidDataException("Invalid list element type in model catalog.");
                elementType = (GraphType)elementByte;
            }
            else if (elementByte != 0)
            {
                throw new InvalidDataException("Scalar property carries an element type in model catalog.");
            }

            var flags = reader.ReadByte();
            if ((flags & 0xF0) != 0) throw new InvalidDataException("Invalid property flags in model catalog.");
            properties[i] = new CatalogProperty(
                name,
                graphType,
                elementType,
                required: (flags & 1) != 0,
                indexed: (flags & 2) != 0,
                unique: (flags & 4) != 0,
                isKey: (flags & 8) != 0);
        }

        return properties;
    }

    private static CatalogIndex[] ReadIndexes(ref CatalogReader reader)
    {
        var count = reader.ReadCount(MaxIndexes, "index");
        var indexes = new CatalogIndex[count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var name = reader.ReadName("index name");
            if (!names.Add(name)) throw new InvalidDataException($"Duplicate index '{name}' in model catalog entity type.");
            var unique = reader.ReadByte();
            if (unique > 1) throw new InvalidDataException("Invalid index uniqueness flag in model catalog.");
            var propertyNames = reader.ReadNameArray(MaxIndexProperties, "index property");
            if (propertyNames.Length < 2) throw new InvalidDataException("Composite index in model catalog has fewer than two properties.");
            indexes[i] = new CatalogIndex(name, unique == 1, propertyNames);
        }

        return indexes;
    }

    private ref struct CatalogReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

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

        public int ReadCount(int max, string what)
        {
            var count = ReadInt32();
            if (count < 0 || count > max) throw new InvalidDataException($"Invalid {what} count {count} in model catalog (maximum {max}).");
            return count;
        }

        public string ReadName(string what)
        {
            var length = ReadCount(MaxStringBytes, what);
            if (length == 0) throw new InvalidDataException($"Empty {what} in model catalog.");
            try
            {
                var value = StrictUtf8.GetString(ReadBytes(length));
                return value.Length == 0 ? throw new InvalidDataException($"Empty {what} in model catalog.") : value;
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException($"Invalid UTF-8 in {what} in model catalog.", ex);
            }
        }

        public string[] ReadNameArray(int max, string what)
        {
            var count = ReadCount(max, what);
            var values = new string[count];
            for (var i = 0; i < count; i++) values[i] = ReadName(what);
            return values;
        }

        private void Ensure(int count)
        {
            if (count < 0 || count > _data.Length - _position)
                throw new InvalidDataException("Unexpected end of model catalog payload.");
        }
    }
}
