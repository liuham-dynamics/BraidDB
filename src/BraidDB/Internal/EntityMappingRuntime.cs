using BraidDB.Mapping;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Internal;

internal static class GraphValueValidator
{
    public static void Validate(PropertyRuntime property, GraphValue value)
    {
        if (!Matches(property.GraphType, property.ElementGraphType, value))
        {
            throw new GraphMappingException(
                "BRAID-MAP-051",
                $"Property '{property.OwnerDisplay}.{property.Name}' has graph value kind '{value.Kind}', which does not match declared type '{property.Definition.TypeDisplay}'.");
        }
    }

    public static bool Matches(GraphType graphType, GraphType? elementType, GraphValue value)
    {
        switch (graphType)
        {
            case GraphType.Boolean: return value.Kind == GraphValueKind.Boolean;
            case GraphType.Integer: return value.Kind == GraphValueKind.Integer;
            case GraphType.Float: return value.Kind == GraphValueKind.Float;
            case GraphType.Decimal: return value.Kind == GraphValueKind.Decimal;
            case GraphType.String: return value.Kind == GraphValueKind.String;
            case GraphType.Uuid: return value.Kind == GraphValueKind.Uuid;
            case GraphType.Bytes: return value.Kind == GraphValueKind.Bytes;
            case GraphType.Date: return value.Kind == GraphValueKind.Date;
            case GraphType.LocalTime: return value.Kind == GraphValueKind.LocalTime;
            case GraphType.LocalDateTime: return value.Kind == GraphValueKind.LocalDateTime;
            case GraphType.ZonedDateTime: return value.Kind == GraphValueKind.ZonedDateTime;
            case GraphType.Duration: return value.Kind == GraphValueKind.Duration;
            case GraphType.DateTime:
                return value.Kind is GraphValueKind.LocalDateTime or GraphValueKind.ZonedDateTime;
            case GraphType.List:
                if (value.Kind != GraphValueKind.List || elementType is null) return false;
                foreach (var item in value.AsList())
                {
                    if (!Matches(elementType.Value, null, item)) return false;
                }

                return true;
            default:
                return false;
        }
    }
}

internal static class EntityMapping
{
    public static Dictionary<int, GraphValue> Extract(
        IEntityMapper mapper,
        object entity,
        PropertySetRuntime properties,
        string ownerDisplay)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        ArgumentNullException.ThrowIfNull(entity);
        var bag = new ExtractingPropertyWriter(properties, ownerDisplay);
        mapper.WriteProperties(entity, bag);
        return bag.Values;
    }

    public static object Hydrate(
        IEntityMapper mapper,
        IReadOnlyDictionary<int, GraphValue> storedProperties,
        PropertySetRuntime properties)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        return mapper.ReadProperties(new PropertyBagReader(properties, storedProperties));
    }

    public static GraphValue RequireNodeKey(NodeTypeRuntime type, Dictionary<int, GraphValue> properties)
    {
        var keyProperty = type.KeyProperty;
        if (!properties.TryGetValue(keyProperty.Id, out var key))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-003", $"{type.DisplayName}: required external key property '{keyProperty.Name}' is absent.");
        ValidateKeyValue(type, keyProperty, key);
        return key;
    }

    public static GraphValue RequireRelationshipKey(RelationshipTypeRuntime type, Dictionary<int, GraphValue> properties)
    {
        var keyProperty = type.KeyProperty ?? throw new ModelValidationException("BRAID-MODEL-061", $"{type.DisplayName} does not declare an external key.");
        if (!properties.TryGetValue(keyProperty.Id, out var key))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-003", $"{type.DisplayName}: required external key property '{keyProperty.Name}' is absent.");
        ValidateKeyValueAgnostic(keyProperty, key);
        return key;
    }

    public static void ValidateRequiredAndTypes(PropertySetRuntime properties, IReadOnlyDictionary<int, GraphValue> values, string ownerDisplay)
    {
        foreach (var property in properties.Properties)
        {
            if (values.TryGetValue(property.Id, out var value))
            {
                GraphValueValidator.Validate(property, value);
            }
            else if (property.Required)
            {
                throw new ConstraintViolationException(
                    "BRAID-CONSTRAINT-003",
                    $"{ownerDisplay}: required property '{property.Name}' is absent.");
            }
        }
    }

    public static GraphValue KeyValueForNodeArgument(NodeTypeRuntime type, Guid key)
        => CoerceKey(type.KeyProperty, ExternalKey.From(key).ToGraphValue(), typeof(Guid));

    public static GraphValue KeyValueForNodeArgument(NodeTypeRuntime type, string key)
        => CoerceKey(type.KeyProperty, ExternalKey.From(key).ToGraphValue(), typeof(string));

    public static GraphValue KeyValueForNodeArgument(NodeTypeRuntime type, int key)
        => CoerceKey(type.KeyProperty, ExternalKey.From(key).ToGraphValue(), typeof(int));

    public static GraphValue KeyValueForNodeArgument(NodeTypeRuntime type, long key)
        => CoerceKey(type.KeyProperty, ExternalKey.From(key).ToGraphValue(), typeof(long));

    public static GraphValue CoerceKey(PropertyRuntime keyProperty, GraphValue value, Type argumentType)
    {
        var declared = keyProperty.Definition.ClrType;
        if (declared != argumentType)
        {
            throw new GraphMappingException(
                "BRAID-MAP-021",
                $"Key argument type '{argumentType.Name}' does not match the declared key type '{declared.Name}' for '{keyProperty.OwnerDisplay}.{keyProperty.Name}'.");
        }

        ValidateKeyValueAgnostic(keyProperty, value);
        return value;
    }

    public static GraphValue KeyValueFromObject(PropertyRuntime keyProperty, object? key)
    {
        return key switch
        {
            Guid guid => CoerceKey(keyProperty, ExternalKey.From(guid).ToGraphValue(), typeof(Guid)),
            string text => CoerceKey(keyProperty, ExternalKey.From(text).ToGraphValue(), typeof(string)),
            int integer => CoerceKey(keyProperty, ExternalKey.From(integer).ToGraphValue(), typeof(int)),
            long integer64 => CoerceKey(keyProperty, ExternalKey.From(integer64).ToGraphValue(), typeof(long)),
            _ => throw new GraphMappingException("BRAID-MAP-021", $"Unsupported key argument for '{keyProperty.OwnerDisplay}.{keyProperty.Name}'; supported key types are Guid, string, int, and long.")
        };
    }

    private static void ValidateKeyValue(NodeTypeRuntime type, PropertyRuntime keyProperty, GraphValue value)
        => ValidateKeyValueAgnostic(keyProperty, value);

    private static void ValidateKeyValueAgnostic(PropertyRuntime keyProperty, GraphValue value)
    {
        var clrType = keyProperty.Definition.ClrType;
        if (clrType == typeof(Guid))
        {
            if (value.Kind != GraphValueKind.Uuid || value.AsUuid() == Guid.Empty)
                throw new GraphMappingException("BRAID-MAP-020", $"External key '{keyProperty.OwnerDisplay}.{keyProperty.Name}' must be a non-empty Guid.");
            return;
        }

        if (clrType == typeof(string))
        {
            if (value.Kind != GraphValueKind.String || value.AsString().Length == 0)
                throw new GraphMappingException("BRAID-MAP-020", $"External key '{keyProperty.OwnerDisplay}.{keyProperty.Name}' must be a non-empty string.");
            return;
        }

        if (value.Kind != GraphValueKind.Integer)
            throw new GraphMappingException("BRAID-MAP-020", $"External key '{keyProperty.OwnerDisplay}.{keyProperty.Name}' must be a positive integer.");

        var integer = value.AsInt64();
        if (integer <= 0 || (clrType == typeof(int) && integer > int.MaxValue))
            throw new GraphMappingException("BRAID-MAP-020", $"External key '{keyProperty.OwnerDisplay}.{keyProperty.Name}' must be greater than zero within its CLR range.");
    }

    public static TNode? HydrateByKey<TNode>(GraphSnapshot view, GraphValue key) where TNode : class
    {
        var type = view.Runtime.GetNodeType(typeof(TNode));
        if (!view.TryGetNodeIdByKey(type.PrimaryLabelId, key, out var nodeId) || !view.TryGetNode(nodeId, out var node)) return null;
        return (TNode)Hydrate(type.Mapper, node.Properties, type.Properties);
    }

    public static NodeRecord[] NodesOfType(GraphSnapshot view, NodeTypeRuntime type)
        => view.GetNodesWithLabel(type.PrimaryLabelId).Where(node => node.PrimaryLabelId == type.PrimaryLabelId).ToArray();

    public static RelationshipRecord[] RelationshipsOfType(GraphSnapshot view, RelationshipTypeRuntime type)
        => view.GetRelationshipsOfType(type.TypeId);

    private sealed class ExtractingPropertyWriter : IGraphPropertyWriter
    {
        private readonly PropertySetRuntime _properties;
        private readonly string _ownerDisplay;

        public ExtractingPropertyWriter(PropertySetRuntime properties, string ownerDisplay)
        {
            _properties = properties;
            _ownerDisplay = ownerDisplay;
        }

        public Dictionary<int, GraphValue> Values { get; } = new();

        public void Write(string name, GraphValue value)
        {
            if (!_properties.ByName.TryGetValue(name, out var propertyId) || !_properties.ById.TryGetValue(propertyId, out var property))
            {
                throw new GraphMappingException(
                    "BRAID-MAP-050",
                    $"Mapper for {_ownerDisplay} wrote undeclared graph property '{name}'.");
            }

            GraphValueValidator.Validate(property, value);
            Values[propertyId] = value;
        }
    }

    private sealed class PropertyBagReader : IGraphPropertyReader
    {
        private readonly PropertySetRuntime _properties;
        private readonly IReadOnlyDictionary<int, GraphValue> _values;

        public PropertyBagReader(PropertySetRuntime properties, IReadOnlyDictionary<int, GraphValue> values)
        {
            _properties = properties;
            _values = values;
        }

        public bool TryRead(string name, out GraphValue value)
        {
            if (_properties.ByName.TryGetValue(name, out var propertyId) && _values.TryGetValue(propertyId, out value))
                return true;
            value = default;
            return false;
        }
    }
}
