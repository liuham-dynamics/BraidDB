using System.Security.Cryptography;
using System.Text;

namespace BraidDB.Mapping;

internal readonly record struct FingerprintProperty(string Name, string TypeDisplay, bool Required, bool Indexed, bool Unique, bool IsKey);

internal readonly record struct FingerprintIndex(string Name, bool Unique, IReadOnlyList<string> PropertyNames);

/// <summary>Deterministic SHA-256 fingerprint over graph schema semantics (names, types, constraints, schema mode).</summary>
internal static class ModelFingerprint
{
    public static string Compute(GraphModel model) => Compute(model.SchemaMode, model.NodeTypes, model.RelationshipTypes);

    public static string Compute(
        SchemaMode schemaMode,
        IReadOnlyList<NodeTypeDefinition> nodes,
        IReadOnlyList<RelationshipTypeDefinition> relationships)
    {
        var nodeLabels = nodes.ToDictionary(node => node.ClrType, node => node.Label);
        var text = new StringBuilder();
        text.Append("schema=").Append(schemaMode).Append(';');
        foreach (var node in nodes.OrderBy(node => node.Label, StringComparer.Ordinal))
        {
            AppendNode(
                text,
                node.Label,
                node.AdditionalLabels,
                node.Properties.Select(ToFingerprintProperty),
                node.Indexes.Select(ToFingerprintIndex));
        }

        foreach (var relationship in relationships.OrderBy(relationship => relationship.Type, StringComparer.Ordinal))
        {
            AppendRelationship(
                text,
                relationship.Type,
                nodeLabels[relationship.SourceClrType],
                nodeLabels[relationship.TargetClrType],
                relationship.Properties.Select(ToFingerprintProperty),
                relationship.Indexes.Select(ToFingerprintIndex));
        }

        return Hash(text.ToString());
    }

    public static string Hash(string canonicalText)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalText));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static void AppendNode(
        StringBuilder text,
        string label,
        IEnumerable<string> additionalLabels,
        IEnumerable<FingerprintProperty> properties,
        IEnumerable<FingerprintIndex> indexes)
    {
        text.Append("N|").Append(label)
            .Append("|extra=").Append(string.Join(",", additionalLabels.OrderBy(value => value, StringComparer.Ordinal)))
            .Append("|props=");
        AppendProperties(text, properties);
        text.Append("|idx=");
        AppendIndexes(text, indexes);
        text.Append(';');
    }

    public static void AppendRelationship(
        StringBuilder text,
        string type,
        string sourceLabel,
        string targetLabel,
        IEnumerable<FingerprintProperty> properties,
        IEnumerable<FingerprintIndex> indexes)
    {
        text.Append("R|").Append(type)
            .Append('|').Append(sourceLabel)
            .Append("->").Append(targetLabel)
            .Append("|props=");
        AppendProperties(text, properties);
        text.Append("|idx=");
        AppendIndexes(text, indexes);
        text.Append(';');
    }

    public static FingerprintProperty ToFingerprintProperty(PropertyDefinition property)
        => new(property.Name, property.TypeDisplay, property.Required, property.Indexed, property.Unique, property.IsKey);

    public static FingerprintIndex ToFingerprintIndex(IndexDefinition index)
        => new(index.Name, index.Unique, index.PropertyNames);

    private static void AppendProperties(StringBuilder text, IEnumerable<FingerprintProperty> properties)
    {
        foreach (var property in properties.OrderBy(property => property.Name, StringComparer.Ordinal))
        {
            text.Append(property.Name).Append(':').Append(property.TypeDisplay);
            if (property.Required) text.Append('R');
            if (property.Indexed) text.Append('I');
            if (property.Unique) text.Append('U');
            if (property.IsKey) text.Append('K');
            text.Append(',');
        }
    }

    private static void AppendIndexes(StringBuilder text, IEnumerable<FingerprintIndex> indexes)
    {
        foreach (var index in indexes
            .OrderBy(index => index.Name, StringComparer.Ordinal)
            .ThenBy(index => string.Join("\u001f", index.PropertyNames), StringComparer.Ordinal))
        {
            text.Append(index.Unique ? 'U' : 'I')
                .Append(':').Append(index.Name)
                .Append(':').Append(string.Join(",", index.PropertyNames))
                .Append(',');
        }
    }
}
