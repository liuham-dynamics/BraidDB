using System.Globalization;
using BraidDB.Values;

namespace BraidDB.Internal;

/// <summary>External key CLR kinds supported for nodes and relationships in v1.0.</summary>
internal enum ExternalKeyKind : byte
{
    Guid = 1,
    String = 2,
    Int32 = 3,
    Int64 = 4
}

/// <summary>
/// Validated external key representation (FR-MOD-020/021): non-empty Guid/string and positive int/long.
/// Strings compare ordinally; keys are immutable values.
/// </summary>
internal readonly struct ExternalKey : IEquatable<ExternalKey>, IComparable<ExternalKey>
{
    private readonly long _integer;
    private readonly object? _reference;

    private ExternalKey(ExternalKeyKind kind, long integer = 0, object? reference = null)
    {
        Kind = kind;
        _integer = integer;
        _reference = reference;
    }

    public ExternalKeyKind Kind { get; }

    public static ExternalKeyKind KindFor(Type keyType)
    {
        ArgumentNullException.ThrowIfNull(keyType);
        if (keyType == typeof(Guid)) return ExternalKeyKind.Guid;
        if (keyType == typeof(string)) return ExternalKeyKind.String;
        if (keyType == typeof(int)) return ExternalKeyKind.Int32;
        if (keyType == typeof(long)) return ExternalKeyKind.Int64;
        throw new GraphMappingException("BRAID-MAP-021", $"Key CLR type '{keyType.Name}' is not supported; use Guid, string, int, or long.");
    }

    public static ExternalKey From(Guid value)
    {
        if (value == Guid.Empty) throw new GraphMappingException("BRAID-MAP-020", "Guid external key must not be Guid.Empty.");
        return new ExternalKey(ExternalKeyKind.Guid, reference: value);
    }

    public static ExternalKey From(string value)
    {
        if (string.IsNullOrEmpty(value)) throw new GraphMappingException("BRAID-MAP-020", "String external key must not be null or empty.");
        return new ExternalKey(ExternalKeyKind.String, reference: value);
    }

    public static ExternalKey From(int value)
    {
        if (value <= 0) throw new GraphMappingException("BRAID-MAP-020", "Integral external key must be greater than zero.");
        return new ExternalKey(ExternalKeyKind.Int32, integer: value);
    }

    public static ExternalKey From(long value)
    {
        if (value <= 0) throw new GraphMappingException("BRAID-MAP-020", "Integral external key must be greater than zero.");
        return new ExternalKey(ExternalKeyKind.Int64, integer: value);
    }

    public GraphValue ToGraphValue()
    {
        return Kind switch
        {
            ExternalKeyKind.Guid => GraphValue.From((Guid)_reference!),
            ExternalKeyKind.String => GraphValue.From((string)_reference!),
            ExternalKeyKind.Int32 or ExternalKeyKind.Int64 => GraphValue.From(_integer),
            _ => throw new InvalidOperationException($"Unknown external key kind {Kind}.")
        };
    }

    public static ExternalKey FromGraphValue(GraphValue value, ExternalKeyKind expectedKind)
    {
        return expectedKind switch
        {
            ExternalKeyKind.Guid => From(value.AsUuid()),
            ExternalKeyKind.String => From(value.AsString()),
            ExternalKeyKind.Int32 => From(checked((int)value.AsInt64())),
            ExternalKeyKind.Int64 => From(value.AsInt64()),
            _ => throw new InvalidOperationException($"Unknown external key kind {expectedKind}.")
        };
    }

    public bool Equals(ExternalKey other)
    {
        if (Kind != other.Kind) return false;
        return Kind switch
        {
            ExternalKeyKind.Guid => ((Guid)_reference!).Equals((Guid)other._reference!),
            ExternalKeyKind.String => string.Equals((string)_reference!, (string)other._reference!, StringComparison.Ordinal),
            _ => _integer == other._integer
        };
    }

    public override bool Equals(object? obj) => obj is ExternalKey other && Equals(other);

    public override int GetHashCode()
    {
        return Kind switch
        {
            ExternalKeyKind.Guid => HashCode.Combine(Kind, (Guid)_reference!),
            ExternalKeyKind.String => HashCode.Combine(Kind, (string)_reference!, StringComparer.Ordinal),
            _ => HashCode.Combine(Kind, _integer)
        };
    }

    public int CompareTo(ExternalKey other)
    {
        if (Kind != other.Kind) return Kind.CompareTo(other.Kind);
        return Kind switch
        {
            ExternalKeyKind.Guid => ((Guid)_reference!).CompareTo((Guid)other._reference!),
            ExternalKeyKind.String => string.CompareOrdinal((string)_reference!, (string)other._reference!),
            _ => _integer.CompareTo(other._integer)
        };
    }

    public static bool operator ==(ExternalKey left, ExternalKey right) => left.Equals(right);

    public static bool operator !=(ExternalKey left, ExternalKey right) => !left.Equals(right);

    public override string ToString()
    {
        return Kind switch
        {
            ExternalKeyKind.Guid => ((Guid)_reference!).ToString("D", CultureInfo.InvariantCulture),
            ExternalKeyKind.String => (string)_reference!,
            ExternalKeyKind.Int32 or ExternalKeyKind.Int64 => _integer.ToString(CultureInfo.InvariantCulture),
            _ => Kind.ToString()
        };
    }
}
