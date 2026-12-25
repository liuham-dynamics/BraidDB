using MessagePack;

namespace BraidDB.Legacy.SliccDb;

internal sealed class LegacySnapshotData
{
    public List<LegacyNode> Nodes { get; } = [];
    public List<LegacyRelation> Relations { get; } = [];
    public List<LegacySchema> Schemas { get; } = [];
}

internal sealed class LegacyNode
{
    public List<KeyValuePair<string, string?>> PropertyList { get; } = [];
    public List<string> Labels { get; } = [];
    public required string Hash { get; init; }
}

internal sealed class LegacyRelation
{
    public List<KeyValuePair<string, string?>> PropertyList { get; } = [];
    public List<string> Labels { get; } = [];
    public required string Hash { get; init; }
    public required string RelationName { get; init; }
    public required string SourceHash { get; init; }
    public required string TargetHash { get; init; }
}

internal sealed class LegacySchema
{
    public required string Label { get; init; }
    public List<LegacySchemaProperty> Properties { get; } = [];
}

internal sealed class LegacySchemaProperty
{
    public required string Name { get; init; }
    public required string FullTypeName { get; init; }
}

internal sealed class LegacyDecodeException(string message, bool notReadableRoot = false) : Exception(message)
{
    public bool NotReadableRoot { get; } = notReadableRoot;
}

internal static class LegacySnapshotReader
{
    public static LegacySnapshotData Read(byte[] bytes, LegacyImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0) throw new LegacyDecodeException("Legacy snapshot is empty.", notReadableRoot: true);
        try
        {
            var reader = new MessagePackReader(new ReadOnlyMemory<byte>(bytes));
            if (reader.NextMessagePackType != MessagePackType.Array)
                throw new LegacyDecodeException("Legacy snapshot root is not a MessagePack array.", notReadableRoot: true);
            var rootLength = reader.ReadArrayHeader();
            if (rootLength != 3)
                throw new LegacyDecodeException($"Legacy snapshot root has {rootLength} fields; expected 3.");
            EnsureRemaining(reader, rootLength);
            var data = new LegacySnapshotData();
            ReadNodes(ref reader, data, options);
            ReadRelations(ref reader, data, options);
            ReadSchemas(ref reader, data, options);
            if (Remaining(reader) != 0) throw new LegacyDecodeException("Trailing bytes after the legacy snapshot root.");
            return data;
        }
        catch (LegacyDecodeException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException and not AccessViolationException and not ThreadAbortException)
        {
            throw new LegacyDecodeException("Legacy snapshot is truncated or malformed: " + ex.Message);
        }
    }

    private static void ReadNodes(ref MessagePackReader reader, LegacySnapshotData data, LegacyImportOptions options)
    {
        var count = ReadArrayHeaderBounded(ref reader, options.MaxNodes, "node");
        EnsureRemaining(reader, count);
        for (var i = 0; i < count; i++)
        {
            var node = ReadNode(ref reader, options);
            data.Nodes.Add(node);
        }
    }

    private static void ReadRelations(ref MessagePackReader reader, LegacySnapshotData data, LegacyImportOptions options)
    {
        var count = ReadArrayHeaderBounded(ref reader, options.MaxRelations, "relationship");
        EnsureRemaining(reader, count);
        for (var i = 0; i < count; i++)
        {
            var relation = ReadRelation(ref reader, options);
            data.Relations.Add(relation);
        }
    }

    private static void ReadSchemas(ref MessagePackReader reader, LegacySnapshotData data, LegacyImportOptions options)
    {
        var count = ReadArrayHeaderBounded(ref reader, options.MaxSchemas, "schema");
        EnsureRemaining(reader, count);
        for (var i = 0; i < count; i++)
            data.Schemas.Add(ReadSchema(ref reader, options));
    }

    private static LegacyNode ReadNode(ref MessagePackReader reader, LegacyImportOptions options)
    {
        ExpectArray(ref reader, 3, "node");
        var properties = ReadProperties(ref reader, options);
        var labels = ReadLabels(ref reader, options);
        var hash = ReadRequiredString(ref reader, options, "node hash");
        var node = new LegacyNode { Hash = hash };
        node.PropertyList.AddRange(properties);
        node.Labels.AddRange(labels);
        return node;
    }

    private static LegacyRelation ReadRelation(ref MessagePackReader reader, LegacyImportOptions options)
    {
        ExpectArray(ref reader, 6, "relationship");
        var properties = ReadProperties(ref reader, options);
        var labels = ReadLabels(ref reader, options);
        var hash = ReadRequiredString(ref reader, options, "relationship hash");
        var name = ReadRequiredString(ref reader, options, "relationship name");
        var source = ReadRequiredString(ref reader, options, "relationship source hash");
        var target = ReadRequiredString(ref reader, options, "relationship target hash");
        var relation = new LegacyRelation { Hash = hash, RelationName = name, SourceHash = source, TargetHash = target };
        relation.PropertyList.AddRange(properties);
        relation.Labels.AddRange(labels);
        return relation;
    }

    private static LegacySchema ReadSchema(ref MessagePackReader reader, LegacyImportOptions options)
    {
        ExpectArray(ref reader, 3, "schema");
        var label = ReadRequiredString(ref reader, options, "schema label");
        SkipNullSlot(ref reader, "schema key 1");
        var propertyCount = ReadArrayHeaderBounded(ref reader, options.MaxSchemaProperties, "schema property");
        EnsureRemaining(reader, propertyCount);
        var schema = new LegacySchema { Label = label };
        for (var i = 0; i < propertyCount; i++)
        {
            ExpectArray(ref reader, 3, "schema property");
            var name = ReadRequiredString(ref reader, options, "schema property name");
            SkipNullSlot(ref reader, "schema property key 1");
            var fullType = ReadRequiredString(ref reader, options, "schema property type");
            schema.Properties.Add(new LegacySchemaProperty { Name = name, FullTypeName = fullType });
        }

        return schema;
    }

    private static List<KeyValuePair<string, string?>> ReadProperties(ref MessagePackReader reader, LegacyImportOptions options)
    {
        if (reader.NextMessagePackType != MessagePackType.Map)
            throw new LegacyDecodeException("Expected a legacy property map.");
        var count = reader.ReadMapHeader();
        if (count > options.MaxPropertiesPerEntity)
            throw new LegacyDecodeException($"Legacy property count {count} exceeds the configured limit {options.MaxPropertiesPerEntity}.");
        EnsureRemaining(reader, count * 2L);
        var result = new List<KeyValuePair<string, string?>>(count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var key = ReadRequiredString(ref reader, options, "property key");
            if (!seen.Add(key)) throw new LegacyDecodeException($"Duplicate legacy property key '{key}'.");
            var value = reader.TryReadNil() ? null : ReadRequiredString(ref reader, options, "property value");
            result.Add(new KeyValuePair<string, string?>(key, value));
        }

        return result;
    }

    private static List<string> ReadLabels(ref MessagePackReader reader, LegacyImportOptions options)
    {
        var count = ReadArrayHeaderBounded(ref reader, options.MaxLabelsPerEntity, "label");
        EnsureRemaining(reader, count);
        var result = new List<string>(count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var label = ReadRequiredString(ref reader, options, "label");
            if (seen.Add(label)) result.Add(label);
        }

        return result;
    }

    private static int ReadArrayHeaderBounded(ref MessagePackReader reader, int max, string item)
    {
        if (reader.NextMessagePackType != MessagePackType.Array)
            throw new LegacyDecodeException($"Expected a legacy {item} array.");
        var count = reader.ReadArrayHeader();
        if (count < 0 || count > max)
            throw new LegacyDecodeException($"Legacy {item} count {count} exceeds the configured limit {max}.");
        return count;
    }

    private static void ExpectArray(ref MessagePackReader reader, int expectedLength, string kind)
    {
        if (reader.NextMessagePackType != MessagePackType.Array)
            throw new LegacyDecodeException($"Expected a legacy {kind} object array.");
        var length = reader.ReadArrayHeader();
        if (length != expectedLength)
            throw new LegacyDecodeException($"Legacy {kind} array has {length} fields; expected {expectedLength}.");
        EnsureRemaining(reader, length);
    }

    private static void SkipNullSlot(ref MessagePackReader reader, string description)
    {
        if (!reader.TryReadNil()) throw new LegacyDecodeException($"Legacy {description} must be nil.");
    }

    private static string ReadRequiredString(ref MessagePackReader reader, LegacyImportOptions options, string description)
    {
        if (reader.NextMessagePackType != MessagePackType.String)
            throw new LegacyDecodeException($"Legacy {description} must be a MessagePack string.");
        var value = reader.ReadString();
        if (value is null) throw new LegacyDecodeException($"Legacy {description} must not be nil.");
        if (value.Length > options.MaxStringLength)
            throw new LegacyDecodeException($"Legacy {description} length {value.Length} exceeds the configured limit {options.MaxStringLength}.");
        if (value.Contains('\0', StringComparison.Ordinal))
            throw new LegacyDecodeException($"Legacy {description} contains a NUL character.");
        return value;
    }

    private static void EnsureRemaining(MessagePackReader reader, long minimumItems)
    {
        if (Remaining(reader) < minimumItems)
            throw new LegacyDecodeException("Legacy snapshot is truncated.");
    }

    private static long Remaining(MessagePackReader reader) => reader.Sequence.Length - reader.Consumed;
}
