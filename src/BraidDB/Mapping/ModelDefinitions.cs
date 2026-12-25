using System.Reflection;
using BraidDB.Values;

namespace BraidDB.Mapping;

/// <summary>Immutable metadata for one mapped property.</summary>
internal sealed class PropertyDefinition
{
    public PropertyDefinition(
        string name,
        string clrPropertyName,
        Type clrType,
        GraphType graphType,
        GraphType? elementGraphType,
        bool isKey,
        bool required,
        bool indexed,
        bool unique)
    {
        Name = name;
        ClrPropertyName = clrPropertyName;
        ClrType = clrType;
        GraphType = graphType;
        ElementGraphType = elementGraphType;
        IsKey = isKey;
        Required = required;
        Indexed = indexed;
        Unique = unique;
    }

    public string Name { get; }
    public string ClrPropertyName { get; }
    public Type ClrType { get; }
    public GraphType GraphType { get; }
    public GraphType? ElementGraphType { get; }
    public bool IsKey { get; }
    public bool Required { get; }
    public bool Indexed { get; }
    public bool Unique { get; }

    public string TypeDisplay => GraphTypeMapper.ToDisplay(GraphType, ElementGraphType);
}

/// <summary>Immutable metadata for one declared index or unique constraint.</summary>
internal sealed class IndexDefinition
{
    public IndexDefinition(string name, IReadOnlyList<string> propertyNames, bool unique)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(propertyNames);
        Name = name;
        PropertyNames = propertyNames.ToArray();
        Unique = unique;
    }

    public string Name { get; }
    public IReadOnlyList<string> PropertyNames { get; }
    public bool Unique { get; }
}

internal sealed class NodeTypeDefinition
{
    public NodeTypeDefinition(
        string label,
        Type clrType,
        IReadOnlyList<string> additionalLabels,
        PropertyDefinition idProperty,
        IReadOnlyList<PropertyDefinition> properties,
        IReadOnlyList<IndexDefinition> indexes,
        IEntityMapper? mapper)
    {
        Label = label;
        ClrType = clrType;
        AdditionalLabels = additionalLabels;
        IdProperty = idProperty;
        Properties = properties;
        Indexes = indexes;
        Mapper = mapper;
    }

    public string Label { get; }
    public Type ClrType { get; }
    public IReadOnlyList<string> AdditionalLabels { get; }
    public PropertyDefinition IdProperty { get; }
    public IReadOnlyList<PropertyDefinition> Properties { get; }
    public IReadOnlyList<IndexDefinition> Indexes { get; }
    public IEntityMapper? Mapper { get; }
    public IReadOnlyList<string> AllStaticLabels => AdditionalLabels.Count == 0 ? [Label] : [Label, .. AdditionalLabels];

    public PropertyDefinition? FindProperty(string clrPropertyName)
        => Properties.FirstOrDefault(property => string.Equals(property.ClrPropertyName, clrPropertyName, StringComparison.Ordinal));

    public PropertyDefinition? FindPropertyByName(string graphName)
        => Properties.FirstOrDefault(property => string.Equals(property.Name, graphName, StringComparison.Ordinal));
}

internal sealed class RelationshipTypeDefinition
{
    public RelationshipTypeDefinition(
        string type,
        Type clrType,
        Type sourceClrType,
        Type targetClrType,
        PropertyDefinition? idProperty,
        IReadOnlyList<PropertyDefinition> properties,
        IReadOnlyList<IndexDefinition> indexes,
        IEntityMapper? mapper)
    {
        Type = type;
        ClrType = clrType;
        SourceClrType = sourceClrType;
        TargetClrType = targetClrType;
        IdProperty = idProperty;
        Properties = properties;
        Indexes = indexes;
        Mapper = mapper;
    }

    public string Type { get; }
    public Type ClrType { get; }
    public Type SourceClrType { get; }
    public Type TargetClrType { get; }
    public PropertyDefinition? IdProperty { get; }
    public IReadOnlyList<PropertyDefinition> Properties { get; }
    public IReadOnlyList<IndexDefinition> Indexes { get; }
    public IEntityMapper? Mapper { get; }

    public PropertyDefinition? FindProperty(string clrPropertyName)
        => Properties.FirstOrDefault(property => string.Equals(property.ClrPropertyName, clrPropertyName, StringComparison.Ordinal));

    public PropertyDefinition? FindPropertyByName(string graphName)
        => Properties.FirstOrDefault(property => string.Equals(property.Name, graphName, StringComparison.Ordinal));
}

internal sealed class IndexDraft
{
    public IndexDraft(IReadOnlyList<string> propertyNames, bool unique)
    {
        PropertyNames = propertyNames.ToArray();
        Unique = unique;
    }

    public IReadOnlyList<string> PropertyNames { get; }
    public bool Unique { get; }
}

internal sealed class PropertyDraft
{
    public PropertyDraft(PropertyInfo property, string name)
    {
        Property = property;
        Name = name;
    }

    public PropertyInfo Property { get; }
    public string Name { get; set; }
    public bool IsKey { get; set; }
    public bool Required { get; set; }
    public bool Indexed { get; set; }
    public bool Unique { get; set; }
}

/// <summary>Non-generic runtime entity mapper wrapper used by the engine over generated mappers.</summary>
internal interface IEntityMapper
{
    Type EntityType { get; }

    void WriteProperties(object entity, IGraphPropertyWriter writer);

    object ReadProperties(IGraphPropertyReader reader);
}

internal sealed class EntityMapperAdapter<T> : IEntityMapper
    where T : class
{
    private readonly IGraphEntityMapper<T> _mapper;

    public EntityMapperAdapter(IGraphEntityMapper<T> mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        _mapper = mapper;
    }

    public Type EntityType => typeof(T);

    public void WriteProperties(object entity, IGraphPropertyWriter writer)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity is not T typed)
            throw new GraphMappingException("BRAID-MAP-010", $"Mapper for '{typeof(T).FullName}' cannot extract '{entity.GetType().FullName}'.");
        _mapper.WriteProperties(typed, writer);
    }

    public object ReadProperties(IGraphPropertyReader reader) => _mapper.ReadProperties(reader);
}
