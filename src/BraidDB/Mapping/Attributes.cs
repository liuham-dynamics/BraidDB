namespace BraidDB;

/// <summary>Marks a class or record as a node type for BraidDB mapping. The label defaults to the type name when omitted.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class GraphNodeAttribute : Attribute
{
    /// <summary>Initializes a node mapping with the type name as the label.</summary>
    public GraphNodeAttribute()
    {
    }

    /// <summary>Initializes a node mapping with an explicit label.</summary>
    /// <param name="label">Primary node label; null/empty means use the type name.</param>
    public GraphNodeAttribute(string label)
    {
        Label = label;
    }

    /// <summary>Gets the primary label, or null to default to the type name.</summary>
    public string? Label { get; }

    /// <summary>Gets or sets additional static labels applied to every node of this mapped type.</summary>
    public string[] AdditionalLabels { get; set; } = [];
}

/// <summary>Marks a class or record as a relationship type for BraidDB mapping. The type defaults to the class name when omitted.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class GraphRelationshipAttribute : Attribute
{
    /// <summary>Initializes a relationship mapping with the type name as the relationship type.</summary>
    public GraphRelationshipAttribute()
    {
    }

    /// <summary>Initializes a relationship mapping with an explicit relationship type.</summary>
    /// <param name="type">Relationship type; null/empty means use the type name.</param>
    public GraphRelationshipAttribute(string type)
    {
        Type = type;
    }

    /// <summary>Gets the relationship type, or null to default to the type name.</summary>
    public string? Type { get; }
}

/// <summary>Maps a CLR property to a graph property, optionally overriding its name and constraints.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class GraphPropertyAttribute : Attribute
{
    /// <summary>Initializes a property mapping using the CLR property name.</summary>
    public GraphPropertyAttribute()
    {
    }

    /// <summary>Initializes a property mapping with an explicit graph property key.</summary>
    /// <param name="name">Graph property key; null/empty means use the CLR property name.</param>
    public GraphPropertyAttribute(string name)
    {
        Name = name;
    }

    /// <summary>Gets the graph property key, or null to use the CLR property name.</summary>
    public string? Name { get; }

    /// <summary>Gets or sets whether the property must exist on every entity of the mapped type.</summary>
    public bool Required { get; set; }

    /// <summary>Gets or sets whether a single-property index is declared.</summary>
    public bool Indexed { get; set; }

    /// <summary>Gets or sets whether the property is unique within the mapped type (implies an index).</summary>
    public bool Unique { get; set; }
}

/// <summary>Declares the external key property of a mapped node or relationship type.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class GraphIdAttribute : Attribute
{
}

/// <summary>Excludes a CLR property from BraidDB mapping.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class GraphIgnoreAttribute : Attribute
{
}

/// <summary>Marker for a relationship POCO that connects <typeparamref name="TFrom"/> to <typeparamref name="TTo"/>.</summary>
/// <typeparam name="TFrom">Source node POCO type.</typeparam>
/// <typeparam name="TTo">Target node POCO type.</typeparam>
public interface IRelationship<TFrom, TTo>
{
}
