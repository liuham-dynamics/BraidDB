using BraidDB.Mapping;

namespace BraidDB;

/// <summary>Schema enforcement mode for a BraidDB database.</summary>
public enum SchemaMode
{
    /// <summary>Undeclared labels, relationship types, and property keys are allowed; declared rules still apply.</summary>
    Open = 0,

    /// <summary>Only declared labels, relationship types, and property keys are accepted.</summary>
    Closed = 1
}

/// <summary>Immutable compiled mapping model for a BraidDB database.</summary>
public sealed class GraphModel
{
    private readonly Dictionary<Type, NodeTypeDefinition> _nodeTypesByClr;
    private readonly Dictionary<Type, RelationshipTypeDefinition> _relationshipTypesByClr;
    private readonly Dictionary<string, NodeTypeDefinition> _nodeTypesByLabel;
    private readonly Dictionary<string, RelationshipTypeDefinition> _relationshipTypesByName;

    internal GraphModel(
        SchemaMode schemaMode,
        IReadOnlyList<NodeTypeDefinition> nodeTypes,
        IReadOnlyList<RelationshipTypeDefinition> relationshipTypes,
        string fingerprint)
    {
        SchemaMode = schemaMode;
        NodeTypes = nodeTypes;
        RelationshipTypes = relationshipTypes;
        Fingerprint = fingerprint;
        _nodeTypesByClr = nodeTypes.ToDictionary(type => type.ClrType);
        _relationshipTypesByClr = relationshipTypes.ToDictionary(type => type.ClrType);
        _nodeTypesByLabel = nodeTypes
            .SelectMany(type => type.AllStaticLabels.Select(label => (Label: label, Type: type)))
            .ToDictionary(pair => pair.Label, pair => pair.Type, StringComparer.Ordinal);
        _relationshipTypesByName = relationshipTypes.ToDictionary(type => type.Type, StringComparer.Ordinal);
    }

    /// <summary>Gets the schema enforcement mode.</summary>
    public SchemaMode SchemaMode { get; }

    /// <summary>Gets the deterministic fingerprint of the model's graph schema semantics (names, types, constraints, schema mode).</summary>
    public string Fingerprint { get; }

    internal IReadOnlyList<NodeTypeDefinition> NodeTypes { get; }
    internal IReadOnlyList<RelationshipTypeDefinition> RelationshipTypes { get; }

    internal NodeTypeDefinition? FindNodeType(Type clrType)
        => _nodeTypesByClr.GetValueOrDefault(clrType);

    internal NodeTypeDefinition? FindNodeType(string label)
        => _nodeTypesByLabel.GetValueOrDefault(label);

    internal RelationshipTypeDefinition? FindRelationshipType(Type clrType)
        => _relationshipTypesByClr.GetValueOrDefault(clrType);

    internal RelationshipTypeDefinition? FindRelationshipType(string type)
        => _relationshipTypesByName.GetValueOrDefault(type);

    internal NodeTypeDefinition GetRequiredNodeType(Type clrType)
        => FindNodeType(clrType) ?? throw new ModelValidationException("BRAID-MODEL-010", $"CLR type '{clrType.FullName}' is not part of the graph model.");

    internal RelationshipTypeDefinition GetRequiredRelationshipType(Type clrType)
        => FindRelationshipType(clrType) ?? throw new ModelValidationException("BRAID-MODEL-011", $"Relationship CLR type '{clrType.FullName}' is not part of the graph model.");

    internal IEntityMapper? GetNodeMapper(Type clrType) => FindNodeType(clrType)?.Mapper;

    internal IEntityMapper? GetRelationshipMapper(Type clrType) => FindRelationshipType(clrType)?.Mapper;

    internal IEntityMapper? GetNodeMapperByLabel(string label) => FindNodeType(label)?.Mapper;
}
