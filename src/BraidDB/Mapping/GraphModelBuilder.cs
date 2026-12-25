using System.Linq.Expressions;
using System.Reflection;
using BraidDB.Mapping;
using BraidDB.Values;

namespace BraidDB;

/// <summary>
/// Fluent builder for a BraidDB <see cref="GraphModel"/>. It is reflection-free at runtime: all metadata comes
/// from the generic method arguments and property-selector expressions (or from generated registration code).
/// </summary>
public sealed class GraphModelBuilder
{
    private readonly List<NodeTypeDefinition> _nodeTypes = [];
    private readonly List<RelationshipTypeDefinition> _relationshipTypes = [];
    private BraidDB.SchemaMode _schemaMode = BraidDB.SchemaMode.Open;

    /// <summary>Sets the schema enforcement mode (default <see cref="BraidDB.SchemaMode.Open"/>).</summary>
    /// <param name="mode">Schema mode.</param>
    public GraphModelBuilder SchemaMode(BraidDB.SchemaMode mode)
    {
        _schemaMode = mode;
        return this;
    }

    /// <summary>Declares a node POCO type, its primary label, and its mapped properties/key.</summary>
    /// <typeparam name="TNode">Node POCO class or record.</typeparam>
    /// <param name="label">Primary node label (non-empty).</param>
    /// <param name="configure">Optional configuration callback.</param>
    public GraphModelBuilder Node<TNode>(string label, Action<NodeTypeBuilder<TNode>>? configure = null)
        where TNode : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var builder = new NodeTypeBuilder<TNode>(label);
        configure?.Invoke(builder);
        _nodeTypes.Add(builder.BuildDefinition());
        return this;
    }

    /// <summary>Declares a relationship POCO type connecting <typeparamref name="TFrom"/> to <typeparamref name="TTo"/>.</summary>
    /// <typeparam name="TEdge">Relationship POCO implementing <see cref="IRelationship{TFrom, TTo}"/>.</typeparam>
    /// <typeparam name="TFrom">Source node POCO type.</typeparam>
    /// <typeparam name="TTo">Target node POCO type.</typeparam>
    /// <param name="type">Relationship type (non-empty).</param>
    /// <param name="configure">Optional configuration callback.</param>
    public GraphModelBuilder Relationship<TEdge, TFrom, TTo>(string type, Action<RelationshipTypeBuilder<TEdge>>? configure = null)
        where TEdge : class, IRelationship<TFrom, TTo>
        where TFrom : class
        where TTo : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var builder = new RelationshipTypeBuilder<TEdge>(type);
        configure?.Invoke(builder);
        _relationshipTypes.Add(builder.BuildDefinition(typeof(TFrom), typeof(TTo)));
        return this;
    }

    /// <summary>Validates the declarations and builds an immutable <see cref="GraphModel"/>.</summary>
    /// <exception cref="ModelValidationException">The model contains duplicate/conflicting labels, types, endpoints, or unsupported properties.</exception>
    public GraphModel Build()
    {
        var nodeByLabel = new Dictionary<string, NodeTypeDefinition>(StringComparer.Ordinal);
        var nodeByClr = new Dictionary<Type, NodeTypeDefinition>();
        foreach (var node in _nodeTypes)
        {
            if (!nodeByClr.TryAdd(node.ClrType, node))
                throw new ModelValidationException("BRAID-MODEL-020", $"Node CLR type '{node.ClrType.FullName}' is declared more than once.");
            foreach (var label in node.AllStaticLabels)
            {
                if (!nodeByLabel.TryAdd(label, node))
                    throw new ModelValidationException("BRAID-MODEL-021", $"Node label '{label}' is declared by more than one node type (or duplicated).");
            }
        }

        var relationshipByType = new Dictionary<string, RelationshipTypeDefinition>(StringComparer.Ordinal);
        var relationshipByClr = new Dictionary<Type, RelationshipTypeDefinition>();
        foreach (var relationship in _relationshipTypes)
        {
            if (!relationshipByType.TryAdd(relationship.Type, relationship))
                throw new ModelValidationException("BRAID-MODEL-022", $"Relationship type '{relationship.Type}' is declared more than once.");
            if (!relationshipByClr.TryAdd(relationship.ClrType, relationship))
                throw new ModelValidationException("BRAID-MODEL-023", $"Relationship CLR type '{relationship.ClrType.FullName}' is declared more than once.");
            if (!nodeByClr.ContainsKey(relationship.SourceClrType))
                throw new ModelValidationException("BRAID-MODEL-024", $"Relationship '{relationship.Type}' source type '{relationship.SourceClrType.FullName}' is not a declared node type.");
            if (!nodeByClr.ContainsKey(relationship.TargetClrType))
                throw new ModelValidationException("BRAID-MODEL-025", $"Relationship '{relationship.Type}' target type '{relationship.TargetClrType.FullName}' is not a declared node type.");
        }

        var nodes = _nodeTypes.ToArray();
        var relationships = _relationshipTypes.ToArray();
        var fingerprint = ModelFingerprint.Compute(_schemaMode, nodes, relationships);
        return new GraphModel(_schemaMode, nodes, relationships, fingerprint);
    }
}

/// <summary>Fluent configuration for one node POCO type.</summary>
/// <typeparam name="TNode">Node POCO class or record.</typeparam>
public sealed class NodeTypeBuilder<TNode>
    where TNode : class
{
    private readonly string _label;
    private readonly List<string> _additionalLabels = [];
    private readonly Dictionary<string, PropertyDraft> _properties = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ignored = new(StringComparer.Ordinal);
    private readonly List<IndexDraft> _indexes = [];
    private string? _keyMemberName;
    private IGraphEntityMapper<TNode>? _mapper;

    internal NodeTypeBuilder(string label)
    {
        _label = label;
    }

    /// <summary>Declares the single required external key property for this node type.</summary>
    /// <typeparam name="TKey">Key type: Guid, string, int, or long (non-nullable).</typeparam>
    /// <param name="selector">Direct property selector, for example <c>p =&gt; p.Id</c>.</param>
    /// <param name="name">Optional graph property key; defaults to the CLR property name.</param>
    public NodeTypeBuilder<TNode> Id<TKey>(Expression<Func<TNode, TKey>> selector, string? name = null)
    {
        var property = PropertySelector.GetProperty(selector);
        Configure(property, name, required: true, indexed: true, unique: true, isKey: true);
        _ignored.Remove(property.Name);
        if (_keyMemberName is not null && !string.Equals(_keyMemberName, property.Name, StringComparison.Ordinal))
            throw new ModelValidationException("BRAID-MODEL-003", $"Node type '{typeof(TNode).Name}' already declares key '{_keyMemberName}'; multiple keys are not allowed.");
        _keyMemberName = property.Name;
        return this;
    }

    /// <summary>Maps a property and optionally declares required/indexed/unique constraints.</summary>
    /// <typeparam name="TProp">CLR property type.</typeparam>
    /// <param name="selector">Direct property selector.</param>
    /// <param name="name">Optional graph property key; defaults to the CLR property name.</param>
    /// <param name="required">Whether the property must exist on every node of this type.</param>
    /// <param name="indexed">Whether a single-property index is declared.</param>
    /// <param name="unique">Whether the property is unique within this node type (implies an index).</param>
    public NodeTypeBuilder<TNode> Property<TProp>(Expression<Func<TNode, TProp>> selector, string? name = null, bool required = false, bool indexed = false, bool unique = false)
    {
        var property = PropertySelector.GetProperty(selector);
        Configure(property, name, required, indexed, unique, isKey: false);
        _ignored.Remove(property.Name);
        return this;
    }

    /// <summary>Excludes a CLR property from this mapped type.</summary>
    /// <typeparam name="TProp">CLR property type.</typeparam>
    /// <param name="selector">Direct property selector.</param>
    public NodeTypeBuilder<TNode> Ignore<TProp>(Expression<Func<TNode, TProp>> selector)
    {
        var property = PropertySelector.GetProperty(selector);
        if (_properties.TryGetValue(property.Name, out var existing))
        {
            if (existing.IsKey) throw new ModelValidationException("BRAID-MODEL-004", $"Key property '{typeof(TNode).Name}.{property.Name}' cannot be ignored.");
            _properties.Remove(property.Name);
        }

        _ignored.Add(property.Name);
        return this;
    }

    /// <summary>Adds a static label applied to every node of this mapped type.</summary>
    /// <param name="label">Additional label (non-empty, distinct from the primary label).</param>
    public NodeTypeBuilder<TNode> AdditionalLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label))
            throw new ModelValidationException("BRAID-MODEL-019", $"Additional label for node type '{_label}' must not be empty or whitespace.");
        if (string.Equals(label, _label, StringComparison.Ordinal))
            throw new ModelValidationException("BRAID-MODEL-005", $"Node type '{_label}' cannot repeat its primary label as an additional label.");
        if (!_additionalLabels.Contains(label, StringComparer.Ordinal)) _additionalLabels.Add(label);
        return this;
    }

    /// <summary>Declares a composite (multi-property) index over two or more mapped properties.</summary>
    /// <param name="properties">Direct property selectors; duplicate properties and list properties are rejected.</param>
    public NodeTypeBuilder<TNode> CompositeIndex(params Expression<Func<TNode, object?>>[] properties)
        => AddCompositeIndex(properties, unique: false);

    /// <summary>Declares a composite unique constraint over two or more mapped properties (implies an index).</summary>
    /// <param name="properties">Direct property selectors; duplicate properties and list properties are rejected.</param>
    public NodeTypeBuilder<TNode> CompositeUnique(params Expression<Func<TNode, object?>>[] properties)
        => AddCompositeIndex(properties, unique: true);

    /// <summary>Attaches a generated or custom AOT-safe entity mapper for this node type.</summary>
    /// <param name="mapper">Mapper that extracts and hydrates this POCO type without runtime reflection.</param>
    public NodeTypeBuilder<TNode> Mapper(IGraphEntityMapper<TNode> mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        _mapper = mapper;
        return this;
    }

    internal NodeTypeDefinition BuildDefinition()
    {
        if (_keyMemberName is null)
            throw new ModelValidationException("BRAID-MODEL-006", $"Node type '{typeof(TNode).Name}' (label '{_label}') must declare a key using Id(...).");

        var properties = BuilderHelpers.BuildProperties(typeof(TNode), _properties, requireKey: true, out var keyProperty);
        var indexes = BuilderHelpers.BuildIndexes(typeof(TNode), _label, properties, _indexes);
        var mapper = _mapper is null ? null : new EntityMapperAdapter<TNode>(_mapper);
        return new NodeTypeDefinition(
            _label,
            typeof(TNode),
            _additionalLabels.OrderBy(label => label, StringComparer.Ordinal).ToArray(),
            keyProperty!,
            properties,
            indexes,
            mapper);
    }

    private NodeTypeBuilder<TNode> AddCompositeIndex(Expression<Func<TNode, object?>>[] properties, bool unique)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var names = new List<string>(properties.Length);
        foreach (var selector in properties)
        {
            ArgumentNullException.ThrowIfNull(selector);
            names.Add(PropertySelector.GetProperty(selector).Name);
        }

        _indexes.Add(new IndexDraft(names, unique));
        return this;
    }

    private void Configure(PropertyInfo property, string? name, bool required, bool indexed, bool unique, bool isKey)
    {
        BuilderHelpers.EnsurePublicGetter(typeof(TNode), property);
        var propertyName = string.IsNullOrEmpty(name) ? property.Name : name;
        if (string.IsNullOrWhiteSpace(propertyName))
            throw new ModelValidationException("BRAID-MODEL-019", $"Graph property name for '{typeof(TNode).Name}.{property.Name}' must not be empty or whitespace.");

        if (!_properties.TryGetValue(property.Name, out var draft))
        {
            draft = new PropertyDraft(property, propertyName);
            _properties.Add(property.Name, draft);
        }
        else if (!string.Equals(draft.Name, propertyName, StringComparison.Ordinal))
        {
            throw new ModelValidationException("BRAID-MODEL-007", $"Property '{typeof(TNode).Name}.{property.Name}' is already named '{draft.Name}' and cannot also be named '{propertyName}'.");
        }

        if (isKey)
        {
            draft.IsKey = true;
            draft.Required = true;
            draft.Unique = true;
            draft.Indexed = true;
        }
        else
        {
            draft.Required |= required;
            draft.Unique |= unique;
            draft.Indexed |= indexed || draft.Unique;
        }

        if (draft.Unique) draft.Indexed = true;
    }
}

/// <summary>Fluent configuration for one relationship POCO type.</summary>
/// <typeparam name="TEdge">Relationship POCO class or record.</typeparam>
public sealed class RelationshipTypeBuilder<TEdge>
    where TEdge : class
{
    private readonly string _type;
    private readonly Dictionary<string, PropertyDraft> _properties = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ignored = new(StringComparer.Ordinal);
    private readonly List<IndexDraft> _indexes = [];
    private string? _keyMemberName;
    private IGraphEntityMapper<TEdge>? _mapper;

    internal RelationshipTypeBuilder(string type)
    {
        _type = type;
    }

    /// <summary>Declares an optional external key property for this relationship type.</summary>
    /// <typeparam name="TKey">Key type: Guid, string, int, or long (non-nullable).</typeparam>
    /// <param name="selector">Direct property selector.</param>
    /// <param name="name">Optional graph property key; defaults to the CLR property name.</param>
    public RelationshipTypeBuilder<TEdge> Id<TKey>(Expression<Func<TEdge, TKey>> selector, string? name = null)
    {
        var property = PropertySelector.GetProperty(selector);
        Configure(property, name, required: true, indexed: true, unique: true, isKey: true);
        _ignored.Remove(property.Name);
        if (_keyMemberName is not null && !string.Equals(_keyMemberName, property.Name, StringComparison.Ordinal))
            throw new ModelValidationException("BRAID-MODEL-008", $"Relationship type '{typeof(TEdge).Name}' already declares key '{_keyMemberName}'; multiple keys are not allowed.");
        _keyMemberName = property.Name;
        return this;
    }

    /// <summary>Maps a relationship property and optionally declares required/indexed/unique constraints.</summary>
    /// <typeparam name="TProp">CLR property type.</typeparam>
    /// <param name="selector">Direct property selector.</param>
    /// <param name="name">Optional graph property key; defaults to the CLR property name.</param>
    /// <param name="required">Whether the property must exist on every relationship of this type.</param>
    /// <param name="indexed">Whether a single-property index is declared.</param>
    /// <param name="unique">Whether the property is unique within this relationship type (implies an index).</param>
    public RelationshipTypeBuilder<TEdge> Property<TProp>(Expression<Func<TEdge, TProp>> selector, string? name = null, bool required = false, bool indexed = false, bool unique = false)
    {
        var property = PropertySelector.GetProperty(selector);
        Configure(property, name, required, indexed, unique, isKey: false);
        _ignored.Remove(property.Name);
        return this;
    }

    /// <summary>Excludes a CLR property from this mapped relationship type.</summary>
    /// <typeparam name="TProp">CLR property type.</typeparam>
    /// <param name="selector">Direct property selector.</param>
    public RelationshipTypeBuilder<TEdge> Ignore<TProp>(Expression<Func<TEdge, TProp>> selector)
    {
        var property = PropertySelector.GetProperty(selector);
        if (_properties.TryGetValue(property.Name, out var existing))
        {
            if (existing.IsKey) throw new ModelValidationException("BRAID-MODEL-009", $"Key property '{typeof(TEdge).Name}.{property.Name}' cannot be ignored.");
            _properties.Remove(property.Name);
        }

        _ignored.Add(property.Name);
        return this;
    }

    /// <summary>Declares a composite (multi-property) index over two or more mapped relationship properties.</summary>
    /// <param name="properties">Direct property selectors; duplicate properties and list properties are rejected.</param>
    public RelationshipTypeBuilder<TEdge> CompositeIndex(params Expression<Func<TEdge, object?>>[] properties)
        => AddCompositeIndex(properties, unique: false);

    /// <summary>Declares a composite unique constraint over two or more mapped relationship properties (implies an index).</summary>
    /// <param name="properties">Direct property selectors; duplicate properties and list properties are rejected.</param>
    public RelationshipTypeBuilder<TEdge> CompositeUnique(params Expression<Func<TEdge, object?>>[] properties)
        => AddCompositeIndex(properties, unique: true);

    /// <summary>Attaches a generated or custom AOT-safe entity mapper for this relationship type.</summary>
    /// <param name="mapper">Mapper that extracts and hydrates this POCO type without runtime reflection.</param>
    public RelationshipTypeBuilder<TEdge> Mapper(IGraphEntityMapper<TEdge> mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        _mapper = mapper;
        return this;
    }

    internal RelationshipTypeDefinition BuildDefinition(Type sourceClrType, Type targetClrType)
    {
        var properties = BuilderHelpers.BuildProperties(typeof(TEdge), _properties, requireKey: false, out var keyProperty);
        var indexes = BuilderHelpers.BuildIndexes(typeof(TEdge), _type, properties, _indexes);
        var mapper = _mapper is null ? null : new EntityMapperAdapter<TEdge>(_mapper);
        return new RelationshipTypeDefinition(_type, typeof(TEdge), sourceClrType, targetClrType, keyProperty, properties, indexes, mapper);
    }

    private RelationshipTypeBuilder<TEdge> AddCompositeIndex(Expression<Func<TEdge, object?>>[] properties, bool unique)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var names = new List<string>(properties.Length);
        foreach (var selector in properties)
        {
            ArgumentNullException.ThrowIfNull(selector);
            names.Add(PropertySelector.GetProperty(selector).Name);
        }

        _indexes.Add(new IndexDraft(names, unique));
        return this;
    }

    private void Configure(PropertyInfo property, string? name, bool required, bool indexed, bool unique, bool isKey)
    {
        BuilderHelpers.EnsurePublicGetter(typeof(TEdge), property);
        var propertyName = string.IsNullOrEmpty(name) ? property.Name : name;
        if (string.IsNullOrWhiteSpace(propertyName))
            throw new ModelValidationException("BRAID-MODEL-019", $"Graph property name for '{typeof(TEdge).Name}.{property.Name}' must not be empty or whitespace.");

        if (!_properties.TryGetValue(property.Name, out var draft))
        {
            draft = new PropertyDraft(property, propertyName);
            _properties.Add(property.Name, draft);
        }
        else if (!string.Equals(draft.Name, propertyName, StringComparison.Ordinal))
        {
            throw new ModelValidationException("BRAID-MODEL-012", $"Property '{typeof(TEdge).Name}.{property.Name}' is already named '{draft.Name}' and cannot also be named '{propertyName}'.");
        }

        if (isKey)
        {
            draft.IsKey = true;
            draft.Required = true;
            draft.Unique = true;
            draft.Indexed = true;
        }
        else
        {
            draft.Required |= required;
            draft.Unique |= unique;
            draft.Indexed |= indexed || draft.Unique;
        }

        if (draft.Unique) draft.Indexed = true;
    }
}

internal static class PropertySelector
{
    public static PropertyInfo GetProperty(LambdaExpression selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        var body = selector.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
            body = unary.Operand;

        if (body is not MemberExpression { Member: PropertyInfo property } member
            || member.Expression is not ParameterExpression parameter
            || !ReferenceEquals(parameter, selector.Parameters[0]))
        {
            throw new ModelValidationException("BRAID-MODEL-002", "Property selector must be a direct property access, for example p => p.Name.");
        }

        return property;
    }
}

internal static class BuilderHelpers
{
    public static void EnsurePublicGetter(Type clrType, PropertyInfo property)
    {
        if (property.GetMethod?.IsPublic != true)
            throw new ModelValidationException("BRAID-MODEL-013", $"Mapped property '{clrType.Name}.{property.Name}' must have a public getter.");
    }

    public static List<PropertyDefinition> BuildProperties(Type clrType, IReadOnlyDictionary<string, PropertyDraft> drafts, bool requireKey, out PropertyDefinition? keyProperty)
    {
        var definitions = new List<PropertyDefinition>(drafts.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        keyProperty = null;

        foreach (var draft in drafts.Values)
        {
            var propertyType = draft.Property.PropertyType;
            if (!GraphTypeMapper.TryClassify(propertyType, out var graphType, out var elementType, out var error))
                throw new ModelValidationException("BRAID-MODEL-014", $"Property '{clrType.Name}.{draft.Name}' cannot be mapped: {error}");

            var isKey = draft.IsKey;
            if (isKey) ValidateKeyType(clrType, draft, propertyType);

            if ((draft.Unique || draft.Indexed) && graphType == GraphType.List)
                throw new ModelValidationException("BRAID-MODEL-015", $"List property '{clrType.Name}.{draft.Name}' cannot be indexed or unique.");

            if (!names.Add(draft.Name))
                throw new ModelValidationException("BRAID-MODEL-016", $"Property name '{draft.Name}' is mapped more than once on '{clrType.Name}'.");

            var definition = new PropertyDefinition(
                draft.Name,
                draft.Property.Name,
                propertyType,
                graphType,
                elementType,
                isKey,
                draft.Required || isKey,
                draft.Indexed || draft.Unique || isKey,
                draft.Unique || isKey);
            definitions.Add(definition);
            if (isKey) keyProperty = definition;
        }

        if (requireKey && keyProperty is null)
            throw new ModelValidationException("BRAID-MODEL-006", $"Type '{clrType.Name}' must declare a key.");

        definitions.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return definitions;
    }

    public static List<IndexDefinition> BuildIndexes(
        Type clrType,
        string ownerName,
        IReadOnlyList<PropertyDefinition> properties,
        IReadOnlyList<IndexDraft> drafts)
    {
        var result = new List<IndexDefinition>(drafts.Count);
        var signatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var draft in drafts)
        {
            if (draft.PropertyNames.Count < 2)
                throw new ModelValidationException("BRAID-MODEL-040", $"Composite index on '{clrType.Name}' must name at least two properties.");

            var graphNames = new List<string>(draft.PropertyNames.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var clrPropertyName in draft.PropertyNames)
            {
                if (!seen.Add(clrPropertyName))
                    throw new ModelValidationException("BRAID-MODEL-041", $"Composite index on '{clrType.Name}' names property '{clrPropertyName}' more than once.");
                var definition = properties.FirstOrDefault(property => string.Equals(property.ClrPropertyName, clrPropertyName, StringComparison.Ordinal))
                    ?? throw new ModelValidationException("BRAID-MODEL-042", $"Composite index on '{clrType.Name}' references unmapped property '{clrPropertyName}'.");
                if (definition.GraphType == GraphType.List)
                    throw new ModelValidationException("BRAID-MODEL-043", $"Composite index on '{clrType.Name}' cannot include list property '{definition.Name}'.");
                graphNames.Add(definition.Name);
            }

            var signature = (draft.Unique ? "U|" : "I|") + string.Join("|", graphNames);
            if (!signatures.Add(signature))
                throw new ModelValidationException("BRAID-MODEL-044", $"Duplicate {(draft.Unique ? "composite unique constraint" : "composite index")} on '{clrType.Name}' over ({string.Join(", ", graphNames)}).");

            var name = (draft.Unique ? "ux_" : "ix_") + ownerName + "_" + string.Join("_", graphNames);
            result.Add(new IndexDefinition(name, graphNames, draft.Unique));
        }

        result.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return result;
    }

    public static void ValidateKeyType(Type clrType, PropertyDraft draft, Type propertyType)
    {
        if (Nullable.GetUnderlyingType(propertyType) is not null)
            throw new ModelValidationException("BRAID-MODEL-017", $"Key property '{clrType.Name}.{draft.Name}' must not be nullable; use Guid, string, int, or long.");

        if (propertyType != typeof(Guid) && propertyType != typeof(string) && propertyType != typeof(int) && propertyType != typeof(long))
            throw new ModelValidationException("BRAID-MODEL-018", $"Key property '{clrType.Name}.{draft.Name}' has unsupported type '{propertyType.Name}'; supported key types are Guid, string, int, and long.");
    }
}
