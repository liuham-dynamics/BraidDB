namespace BraidDB.Values;

/// <summary>Declared graph property type used by mapping metadata and validation.</summary>
internal enum GraphType : byte
{
    Boolean = 1,
    Integer = 2,
    Float = 3,
    Decimal = 4,
    String = 5,
    Uuid = 6,
    Bytes = 7,
    Date = 8,
    LocalTime = 9,
    LocalDateTime = 10,
    ZonedDateTime = 11,
    Duration = 12,
    List = 13,
    /// <summary>CLR <see cref="DateTime"/>: maps to LocalDateTime when Unspecified, ZonedDateTime (UTC) when Utc; Kind Local is rejected.</summary>
    DateTime = 14
}

internal static class GraphTypeMapper
{
    public static string ToDisplay(GraphType graphType, GraphType? elementType = null)
    {
        var name = graphType switch
        {
            GraphType.Boolean => "boolean",
            GraphType.Integer => "integer",
            GraphType.Float => "float",
            GraphType.Decimal => "decimal",
            GraphType.String => "string",
            GraphType.Uuid => "uuid",
            GraphType.Bytes => "bytes",
            GraphType.Date => "date",
            GraphType.LocalTime => "localtime",
            GraphType.LocalDateTime => "localdatetime",
            GraphType.DateTime => "datetime",
            GraphType.ZonedDateTime => "zoneddatetime",
            GraphType.Duration => "duration",
            GraphType.List => "list<" + ToDisplay(elementType ?? throw new InvalidOperationException("List element type is required.")) + ">",
            _ => throw new ArgumentOutOfRangeException(nameof(graphType), graphType, "Unknown graph type.")
        };
        return name;
    }

    public static bool TryClassify(Type propertyType, out GraphType graphType, out GraphType? elementType, out string? error)
    {
        ArgumentNullException.ThrowIfNull(propertyType);
        graphType = default;
        elementType = null;
        error = null;

        var type = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        if (type == typeof(bool)) { graphType = GraphType.Boolean; return true; }
        if (type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort)
            || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong))
        { graphType = GraphType.Integer; return true; }
        if (type == typeof(float) || type == typeof(double)) { graphType = GraphType.Float; return true; }
        if (type == typeof(decimal)) { graphType = GraphType.Decimal; return true; }
        if (type == typeof(string)) { graphType = GraphType.String; return true; }
        if (type == typeof(Guid)) { graphType = GraphType.Uuid; return true; }
        if (type == typeof(byte[]) || type == typeof(ReadOnlyMemory<byte>)) { graphType = GraphType.Bytes; return true; }
        if (type == typeof(DateOnly)) { graphType = GraphType.Date; return true; }
        if (type == typeof(TimeOnly)) { graphType = GraphType.LocalTime; return true; }
        if (type == typeof(DateTime)) { graphType = GraphType.DateTime; return true; }
        if (type == typeof(DateTimeOffset)) { graphType = GraphType.ZonedDateTime; return true; }
        if (type == typeof(TimeSpan)) { graphType = GraphType.Duration; return true; }
        if (type.IsEnum) { graphType = GraphType.String; return true; }

        Type? element = null;
        if (type.IsArray)
        {
            element = type.GetElementType();
        }
        else if (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition();
            if (definition == typeof(List<>) || definition == typeof(IReadOnlyList<>)) element = type.GetGenericArguments()[0];
        }

        if (element is not null)
        {
            if (Nullable.GetUnderlyingType(element) is not null)
            {
                error = $"Nullable list element type '{element}' is not supported; lists must contain non-null scalar values.";
                return false;
            }

            if (!TryClassify(element, out var childType, out _, out var childError))
            {
                error = $"List element type '{element}' is not supported: {childError}";
                return false;
            }

            if (childType == GraphType.List)
            {
                error = "Nested lists are not supported as property values.";
                return false;
            }

            graphType = GraphType.List;
            elementType = childType;
            return true;
        }

        error = $"CLR type '{propertyType}' is not a supported BraidDB property type.";
        return false;
    }
}
