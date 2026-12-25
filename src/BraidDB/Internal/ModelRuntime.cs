using BraidDB.Internal;
using BraidDB.Mapping;
using BraidDB.Values;

namespace BraidDB.Internal;

internal sealed class PropertyRuntime
{
    public PropertyRuntime(PropertyDefinition definition, int id, string ownerDisplay)
    {
        Definition = definition;
        Id = id;
        OwnerDisplay = ownerDisplay;
    }

    public PropertyDefinition Definition { get; }
    public int Id { get; }
    public string OwnerDisplay { get; }
    public string Name => Definition.Name;
    public GraphType GraphType => Definition.GraphType;
    public GraphType? ElementGraphType => Definition.ElementGraphType;
    public bool IsNullableClr => !Definition.ClrType.IsValueType || Nullable.GetUnderlyingType(Definition.ClrType) is not null;
    public bool IsKey => Definition.IsKey;
    public bool Required => Definition.Required;
    public bool Unique => Definition.Unique;
    public bool Indexed => Definition.Indexed;
}

internal sealed class PropertySetRuntime
{
    public PropertySetRuntime(IReadOnlyList<PropertyRuntime> properties, PropertyRuntime? keyProperty)
    {
        Properties = properties.ToArray();
        KeyProperty = keyProperty;
        ByName = Properties.ToDictionary(property => property.Name, property => property.Id, StringComparer.Ordinal);
        ById = Properties.ToDictionary(property => property.Id);
        ByClrName = Properties.ToDictionary(property => property.Definition.ClrPropertyName, property => property, StringComparer.Ordinal);
    }

    public IReadOnlyList<PropertyRuntime> Properties { get; }
    public PropertyRuntime? KeyProperty { get; }
    public Dictionary<string, int> ByName { get; }
    public Dictionary<int, PropertyRuntime> ById { get; }
    public Dictionary<string, PropertyRuntime> ByClrName { get; }

    public bool TryGetId(string graphName, out int propertyId) => ByName.TryGetValue(graphName, out propertyId);
}

internal sealed class NodeTypeRuntime
{
    public NodeTypeRuntime(NodeTypeDefinition definition, int primaryLabelId, int[] staticLabelIds, PropertySetRuntime properties)
    {
        Definition = definition;
        PrimaryLabelId = primaryLabelId;
        StaticLabelIds = staticLabelIds;
        Properties = properties;
    }

    public NodeTypeDefinition Definition { get; }
    public Type ClrType => Definition.ClrType;
    public string Label => Definition.Label;
    public string DisplayName => $"node type '{Label}'";
    public int PrimaryLabelId { get; }
    public int[] StaticLabelIds { get; }
    public PropertySetRuntime Properties { get; }
    public PropertyRuntime KeyProperty => Properties.KeyProperty ?? throw new ModelValidationException("BRAID-MODEL-060", $"Node type '{Label}' has no key property.");
    public IEntityMapper Mapper => Definition.Mapper ?? throw new ModelValidationException("BRAID-MODEL-050", $"Node type '{Label}' has no entity mapper.");
}

internal sealed class RelationshipTypeRuntime
{
    public RelationshipTypeRuntime(RelationshipTypeDefinition definition, int typeId, PropertySetRuntime properties)
    {
        Definition = definition;
        TypeId = typeId;
        Properties = properties;
    }

    public RelationshipTypeDefinition Definition { get; }
    public Type ClrType => Definition.ClrType;
    public Type SourceClrType => Definition.SourceClrType;
    public Type TargetClrType => Definition.TargetClrType;
    public string Type => Definition.Type;
    public string DisplayName => $"relationship type '{Type}'";
    public int TypeId { get; }
    public PropertySetRuntime Properties { get; }
    public PropertyRuntime? KeyProperty => Properties.KeyProperty;
    public IEntityMapper Mapper => Definition.Mapper ?? throw new ModelValidationException("BRAID-MODEL-051", $"Relationship type '{Type}' has no entity mapper.");
}

/// <summary>
/// Runtime view of a compiled graph model: dictionary-encoded label/type/property IDs, POCO mappers, and
/// dictionary tables shared by snapshots of one database.
/// </summary>
internal sealed class ModelRuntime
{
    private readonly object _dictionarySync = new();
    private readonly HashSet<string> _declaredNodeLabels = new(StringComparer.Ordinal);

    public ModelRuntime(GraphModel? model)
    {
        Model = model;
        if (model is null)
        {
            NodesByClr = new Dictionary<Type, NodeTypeRuntime>();
            NodesByPrimaryLabelId = new Dictionary<int, NodeTypeRuntime>();
            RelationshipsByClr = new Dictionary<Type, RelationshipTypeRuntime>();
            RelationshipsByTypeId = new Dictionary<int, RelationshipTypeRuntime>();
            PropertyNamesById = Array.Empty<string>();
            return;
        }

        foreach (var node in model.NodeTypes.OrderBy(node => node.Label, StringComparer.Ordinal))
        {
            _declaredNodeLabels.Add(node.Label);
            foreach (var label in node.AdditionalLabels) _declaredNodeLabels.Add(label);
            Labels.GetOrAdd(node.Label);
            foreach (var label in node.AdditionalLabels.OrderBy(label => label, StringComparer.Ordinal)) Labels.GetOrAdd(label);
        }

        foreach (var relationship in model.RelationshipTypes.OrderBy(rel => rel.Type, StringComparer.Ordinal))
            RelationshipTypes.GetOrAdd(relationship.Type);

        var propertyNames = model.NodeTypes.SelectMany(node => node.Properties)
            .Concat(model.RelationshipTypes.SelectMany(rel => rel.Properties))
            .Select(property => property.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        foreach (var name in propertyNames) PropertyKeys.GetOrAdd(name);
        PropertyNamesById = propertyNames;

        var nodes = new Dictionary<Type, NodeTypeRuntime>();
        var nodesByPrimaryLabel = new Dictionary<int, NodeTypeRuntime>();
        foreach (var node in model.NodeTypes.OrderBy(node => node.Label, StringComparer.Ordinal))
        {
            var primaryLabelId = Labels.GetOrAdd(node.Label);
            var labelIds = new List<int> { primaryLabelId };
            foreach (var label in node.AdditionalLabels.OrderBy(label => label, StringComparer.Ordinal)) labelIds.Add(Labels.GetOrAdd(label));
            var properties = BuildPropertySet($"node type '{node.Label}'", node.Properties);
            var runtimeNode = new NodeTypeRuntime(node, primaryLabelId, labelIds.Distinct().ToArray(), properties);
            nodes.Add(node.ClrType, runtimeNode);
            nodesByPrimaryLabel.Add(primaryLabelId, runtimeNode);
        }

        var relationships = new Dictionary<Type, RelationshipTypeRuntime>();
        var relationshipsByType = new Dictionary<int, RelationshipTypeRuntime>();
        foreach (var relationship in model.RelationshipTypes.OrderBy(rel => rel.Type, StringComparer.Ordinal))
        {
            var typeId = RelationshipTypes.GetOrAdd(relationship.Type);
            var properties = BuildPropertySet($"relationship type '{relationship.Type}'", relationship.Properties);
            var runtimeRelationship = new RelationshipTypeRuntime(relationship, typeId, properties);
            relationships.Add(relationship.ClrType, runtimeRelationship);
            relationshipsByType.Add(typeId, runtimeRelationship);
        }

        NodesByClr = nodes;
        NodesByPrimaryLabelId = nodesByPrimaryLabel;
        RelationshipsByClr = relationships;
        RelationshipsByTypeId = relationshipsByType;
    }

    public GraphModel? Model { get; }
    public DictionaryTable Labels { get; } = new();
    public DictionaryTable RelationshipTypes { get; } = new();
    public DictionaryTable PropertyKeys { get; } = new();
    public IReadOnlyDictionary<Type, NodeTypeRuntime> NodesByClr { get; }
    public IReadOnlyDictionary<int, NodeTypeRuntime> NodesByPrimaryLabelId { get; }
    public IReadOnlyDictionary<Type, RelationshipTypeRuntime> RelationshipsByClr { get; }
    public IReadOnlyDictionary<int, RelationshipTypeRuntime> RelationshipsByTypeId { get; }
    public IReadOnlyList<string> PropertyNamesById { get; }

    public IEnumerable<NodeTypeRuntime> NodeTypes => NodesByClr.Values;

    public bool TryGetNodeType(Type clrType, out NodeTypeRuntime type) => NodesByClr.TryGetValue(clrType, out type!);

    public NodeTypeRuntime GetNodeType(Type clrType)
        => NodesByClr.TryGetValue(clrType, out var type)
            ? type
            : throw new ModelValidationException("BRAID-MODEL-010", $"CLR type '{clrType.FullName}' is not a declared node type in this database model.");

    public NodeTypeRuntime? FindNodeTypeByPrimaryLabel(int labelId)
        => NodesByPrimaryLabelId.GetValueOrDefault(labelId);

    public bool TryGetRelationshipType(Type clrType, out RelationshipTypeRuntime type) => RelationshipsByClr.TryGetValue(clrType, out type!);

    public RelationshipTypeRuntime GetRelationshipType(Type clrType)
        => RelationshipsByClr.TryGetValue(clrType, out var type)
            ? type
            : throw new ModelValidationException("BRAID-MODEL-011", $"CLR type '{clrType.FullName}' is not a declared relationship type in this database model.");

    public RelationshipTypeRuntime? FindRelationshipTypeByTypeId(int typeId)
        => RelationshipsByTypeId.GetValueOrDefault(typeId);

    public int GetPropertyId(string graphName)
    {
        lock (_dictionarySync)
        {
            return PropertyKeys.TryGetId(graphName, out var id)
                ? id
                : throw new GraphMappingException("BRAID-MAP-050", $"Property name '{graphName}' is not declared in this database model.");
        }
    }

    public bool TryGetPropertyId(string graphName, out int id)
    {
        lock (_dictionarySync) return PropertyKeys.TryGetId(graphName, out id);
    }

    public string GetLabelName(int labelId)
    {
        lock (_dictionarySync) return Labels.GetString(labelId);
    }

    public string GetRelationshipTypeName(int typeId)
    {
        lock (_dictionarySync) return RelationshipTypes.GetString(typeId);
    }

    public int GetOrAddLabelId(string label)
    {
        lock (_dictionarySync) return Labels.GetOrAdd(label);
    }

    public bool TryGetLabelId(string label, out int id)
    {
        lock (_dictionarySync) return Labels.TryGetId(label, out id);
    }

    public int GetOrAddRelationshipTypeId(string typeName)
    {
        lock (_dictionarySync) return RelationshipTypes.GetOrAdd(typeName);
    }

    public int GetOrAddPropertyKeyId(string propertyName)
    {
        lock (_dictionarySync) return PropertyKeys.GetOrAdd(propertyName);
    }

    public string GetPropertyName(int propertyId)
    {
        lock (_dictionarySync) return PropertyKeys.GetString(propertyId);
    }

    public int? GetKeyPropertyIdForPrimaryLabel(int primaryLabelId)
        => NodesByPrimaryLabelId.TryGetValue(primaryLabelId, out var type) ? type.KeyProperty.Id : null;

    public int? GetKeyPropertyIdForRelationshipType(int typeId)
        => RelationshipsByTypeId.TryGetValue(typeId, out var type) ? type.KeyProperty?.Id : null;

    public bool IsDeclaredNodeLabel(string label) => _declaredNodeLabels.Contains(label);

    public bool IsClosed => Model?.SchemaMode == SchemaMode.Closed;

    private PropertySetRuntime BuildPropertySet(string ownerDisplay, IReadOnlyList<PropertyDefinition> definitions)
    {
        var properties = definitions
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .Select(property => new PropertyRuntime(property, GetPropertyId(property.Name), ownerDisplay))
            .ToArray();
        var key = properties.FirstOrDefault(property => property.IsKey);
        return new PropertySetRuntime(properties, key);
    }
}
