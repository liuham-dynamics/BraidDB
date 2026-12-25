using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;

namespace BraidDB.Values;

/// <summary>Engine-level typed value kinds. Null/absent is represented by the absence of a <see cref="GraphValue"/>.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1720:Identifier contains type name",
    Justification = "Value kind names follow the graph type vocabulary.")]
public enum GraphValueKind : byte
{
    /// <summary>Boolean value.</summary>
    Boolean = 1,

    /// <summary>Signed 64-bit integer value.</summary>
    Integer = 2,

    /// <summary>IEEE-754 binary64 floating-point value.</summary>
    Float = 3,

    /// <summary>Exact decimal value (Decimal128-compatible coefficient and scale).</summary>
    Decimal = 4,

    /// <summary>UTF-8 string value compared ordinally.</summary>
    String = 5,

    /// <summary>128-bit UUID value.</summary>
    Uuid = 6,

    /// <summary>Immutable byte sequence value.</summary>
    Bytes = 7,

    /// <summary>Calendar date value.</summary>
    Date = 8,

    /// <summary>Local time-of-day value.</summary>
    LocalTime = 9,

    /// <summary>Local date-time value without a zone or offset.</summary>
    LocalDateTime = 10,

    /// <summary>Zoned date-time value preserving an instant and offset.</summary>
    ZonedDateTime = 11,

    /// <summary>Duration value.</summary>
    Duration = 12,

    /// <summary>Homogeneous list of scalar graph values. Nested lists are not valid property values.</summary>
    List = 13
}

/// <summary>
/// Typed graph value for the BraidDB v1.0 value model. Equality is value-based: numerics compare numerically across
/// integer, decimal, and float kinds using exact integer/decimal arithmetic and IEEE semantics for float; zoned
/// date-times compare by instant; strings compare ordinally. Ordering across non-numeric kinds uses the
/// <see cref="GraphValueKind"/> order for deterministic indexes.
/// </summary>
public readonly struct GraphValue : IEquatable<GraphValue>, IComparable<GraphValue>, IComparable
{
    private readonly long _int64;
    private readonly double _double;
    private readonly decimal _decimal;
    private readonly object? _ref;

    private GraphValue(GraphValueKind kind, long int64 = 0, double dbl = 0, decimal dec = 0, object? reference = null)
    {
        Kind = kind;
        _int64 = int64;
        _double = dbl;
        _decimal = dec;
        _ref = reference;
    }

    /// <summary>Gets the value kind.</summary>
    public GraphValueKind Kind { get; }

    /// <summary>Internal upper sentinel ordered above every stored/indexed value; used only for composite prefix bounds.</summary>
    internal static GraphValue IndexMaximumSentinel { get; } = new((GraphValueKind)byte.MaxValue, int64: 1);

    /// <summary>Creates a Boolean value.</summary>
    /// <param name="value">The Boolean value.</param>
    public static GraphValue From(bool value) => new(GraphValueKind.Boolean, int64: value ? 1 : 0);

    /// <summary>Creates an Integer value.</summary>
    /// <param name="value">The signed 64-bit integer value.</param>
    public static GraphValue From(long value) => new(GraphValueKind.Integer, int64: value);

    /// <summary>Creates a Float value.</summary>
    /// <param name="value">The IEEE-754 binary64 value. NaN and infinities are allowed in storage.</param>
    public static GraphValue From(double value) => new(GraphValueKind.Float, dbl: value);

    /// <summary>Creates a Decimal value.</summary>
    /// <param name="value">The exact decimal value.</param>
    public static GraphValue From(decimal value) => new(GraphValueKind.Decimal, dec: value);

    /// <summary>Creates a String value.</summary>
    /// <param name="value">The string value; must not be null.</param>
    public static GraphValue From(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(GraphValueKind.String, reference: value);
    }

    /// <summary>Creates a Uuid value.</summary>
    /// <param name="value">The UUID value.</param>
    public static GraphValue From(Guid value) => new(GraphValueKind.Uuid, reference: value);

    /// <summary>Creates a Bytes value, taking a defensive copy.</summary>
    /// <param name="value">The bytes to store.</param>
    public static GraphValue FromBytes(ReadOnlySpan<byte> value) => new(GraphValueKind.Bytes, reference: value.ToArray());

    /// <summary>Creates a Date value.</summary>
    /// <param name="value">The calendar date.</param>
    public static GraphValue From(DateOnly value) => new(GraphValueKind.Date, int64: value.DayNumber);

    /// <summary>Creates a LocalTime value.</summary>
    /// <param name="value">The local time-of-day value.</param>
    public static GraphValue From(TimeOnly value) => new(GraphValueKind.LocalTime, int64: value.Ticks);

    /// <summary>Creates a LocalDateTime value.</summary>
    /// <param name="value">A <see cref="DateTime"/> with <see cref="DateTimeKind.Unspecified"/>.</param>
    /// <exception cref="ArgumentException">The value has a time zone kind other than Unspecified.</exception>
    public static GraphValue FromLocalDateTime(DateTime value)
    {
        if (value.Kind != DateTimeKind.Unspecified)
            throw new ArgumentException("LocalDateTime requires DateTimeKind.Unspecified; use DateTimeOffset for zoned values.", nameof(value));
        return new(GraphValueKind.LocalDateTime, int64: value.Ticks);
    }

    /// <summary>Creates a ZonedDateTime value preserving the instant and offset.</summary>
    /// <param name="value">The zoned date-time value.</param>
    public static GraphValue FromZonedDateTime(DateTimeOffset value) => new(GraphValueKind.ZonedDateTime, reference: value);

    /// <summary>Creates a Duration value.</summary>
    /// <param name="value">The duration value with 100 ns tick resolution.</param>
    public static GraphValue FromDuration(TimeSpan value) => new(GraphValueKind.Duration, int64: value.Ticks);

    /// <summary>Creates a homogeneous List value.</summary>
    /// <param name="values">Scalar graph values sharing one kind; nested lists are rejected.</param>
    /// <exception cref="ArgumentException">The list is too long, nested, or mixes element kinds.</exception>
    public static GraphValue FromList(IEnumerable<GraphValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var items = values.ToArray();
        if (items.Length > GraphValueCodec.MaxListCount)
            throw new ArgumentException($"List length exceeds {GraphValueCodec.MaxListCount}.", nameof(values));
        if (items.Length == 0) return new GraphValue(GraphValueKind.List, reference: items);

        var firstKind = items[0].Kind;
        if (firstKind == GraphValueKind.List)
            throw new ArgumentException("Nested lists are not valid property values.", nameof(values));
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i].Kind != firstKind)
                throw new ArgumentException("List elements must share one graph value type.", nameof(values));
        }

        return new GraphValue(GraphValueKind.List, reference: items);
    }

    /// <summary>Returns the Boolean payload, or throws if the value has a different kind.</summary>
    public bool AsBoolean() => Kind == GraphValueKind.Boolean ? _int64 != 0 : Throw<bool>();

    /// <summary>Returns the Integer payload, or throws if the value has a different kind.</summary>
    public long AsInt64() => Kind == GraphValueKind.Integer ? _int64 : Throw<long>();

    /// <summary>Returns the Float payload, or throws if the value has a different kind.</summary>
    public double AsDouble() => Kind == GraphValueKind.Float ? _double : Throw<double>();

    /// <summary>Returns the Decimal payload, or throws if the value has a different kind.</summary>
    public decimal AsDecimal() => Kind == GraphValueKind.Decimal ? _decimal : Throw<decimal>();

    /// <summary>Returns the String payload, or throws if the value has a different kind.</summary>
    public string AsString() => Kind == GraphValueKind.String ? (string)_ref! : Throw<string>();

    /// <summary>Returns the Uuid payload, or throws if the value has a different kind.</summary>
    public Guid AsUuid() => Kind == GraphValueKind.Uuid ? (Guid)_ref! : Throw<Guid>();

    /// <summary>Returns a read-only view of the Bytes payload, or throws if the value has a different kind.</summary>
    public ReadOnlySpan<byte> AsBytes() => Kind == GraphValueKind.Bytes ? (byte[])_ref! : Throw<byte[]>();

    /// <summary>Returns the Date payload, or throws if the value has a different kind.</summary>
    public DateOnly AsDate() => Kind == GraphValueKind.Date ? DateOnly.FromDayNumber(checked((int)_int64)) : Throw<DateOnly>();

    /// <summary>Returns the LocalTime payload, or throws if the value has a different kind.</summary>
    public TimeOnly AsLocalTime() => Kind == GraphValueKind.LocalTime ? new TimeOnly(_int64) : Throw<TimeOnly>();

    /// <summary>Returns the LocalDateTime payload with <see cref="DateTimeKind.Unspecified"/>, or throws if the value has a different kind.</summary>
    public DateTime AsLocalDateTime() => Kind == GraphValueKind.LocalDateTime ? new DateTime(_int64, DateTimeKind.Unspecified) : Throw<DateTime>();

    /// <summary>Returns the ZonedDateTime payload, or throws if the value has a different kind.</summary>
    public DateTimeOffset AsZonedDateTime() => Kind == GraphValueKind.ZonedDateTime ? (DateTimeOffset)_ref! : Throw<DateTimeOffset>();

    /// <summary>Returns the Duration payload, or throws if the value has a different kind.</summary>
    public TimeSpan AsDuration() => Kind == GraphValueKind.Duration ? TimeSpan.FromTicks(_int64) : Throw<TimeSpan>();

    /// <summary>Returns the read-only List payload, or throws if the value has a different kind.</summary>
    public IReadOnlyList<GraphValue> AsList() => Kind == GraphValueKind.List
        ? new ReadOnlyCollection<GraphValue>((GraphValue[])_ref!)
        : Throw<IReadOnlyList<GraphValue>>();

    /// <inheritdoc />
    public bool Equals(GraphValue other)
    {
        if (IsNumeric(Kind) && IsNumeric(other.Kind)) return CompareNumeric(this, other) == 0;
        if (Kind != other.Kind) return false;
        return Kind switch
        {
            GraphValueKind.Boolean or GraphValueKind.Integer or GraphValueKind.Date or GraphValueKind.LocalTime
                or GraphValueKind.LocalDateTime or GraphValueKind.Duration => _int64 == other._int64,
            GraphValueKind.Float => CompareFloating(_double, other._double) == 0,
            GraphValueKind.Decimal => _decimal == other._decimal,
            GraphValueKind.String => string.Equals((string)_ref!, (string)other._ref!, StringComparison.Ordinal),
            GraphValueKind.Uuid => ((Guid)_ref!).Equals((Guid)other._ref!),
            GraphValueKind.Bytes => ((byte[])_ref!).AsSpan().SequenceEqual((byte[])other._ref!),
            GraphValueKind.ZonedDateTime => ((DateTimeOffset)_ref!).UtcDateTime.Ticks == ((DateTimeOffset)other._ref!).UtcDateTime.Ticks,
            GraphValueKind.List => ListsEqual((GraphValue[])_ref!, (GraphValue[])other._ref!),
            _ => false
        };
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is GraphValue other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        if (IsNumeric(Kind))
        {
            hash.Add(NumericHashCode(this));
            return hash.ToHashCode();
        }

        hash.Add(Kind);
        switch (Kind)
        {
            case GraphValueKind.Boolean:
            case GraphValueKind.Date:
            case GraphValueKind.LocalTime:
            case GraphValueKind.LocalDateTime:
            case GraphValueKind.Duration:
                hash.Add(_int64);
                break;
            case GraphValueKind.String:
                hash.Add((string)_ref!, StringComparer.Ordinal);
                break;
            case GraphValueKind.Uuid:
                hash.Add((Guid)_ref!);
                break;
            case GraphValueKind.Bytes:
                foreach (var b in (byte[])_ref!) hash.Add(b);
                break;
            case GraphValueKind.ZonedDateTime:
                hash.Add(((DateTimeOffset)_ref!).UtcDateTime.Ticks);
                break;
            case GraphValueKind.List:
                foreach (var item in (GraphValue[])_ref!) hash.Add(item);
                break;
        }

        return hash.ToHashCode();
    }

    /// <inheritdoc />
    public int CompareTo(GraphValue other)
    {
        if (IsNumeric(Kind) && IsNumeric(other.Kind)) return CompareNumeric(this, other);
        if (Kind == other.Kind) return CompareSameKind(other);
        return Kind.CompareTo(other.Kind);
    }

    int IComparable.CompareTo(object? obj)
    {
        if (obj is null) return 1;
        if (obj is GraphValue other) return CompareTo(other);
        throw new ArgumentException($"Object must be of type {nameof(GraphValue)}.", nameof(obj));
    }

    /// <summary>Equality operator using <see cref="Equals(GraphValue)"/>.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    public static bool operator ==(GraphValue left, GraphValue right) => left.Equals(right);

    /// <summary>Inequality operator using <see cref="Equals(GraphValue)"/>.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    public static bool operator !=(GraphValue left, GraphValue right) => !left.Equals(right);

    /// <summary>Less-than operator using <see cref="CompareTo(GraphValue)"/>.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    public static bool operator <(GraphValue left, GraphValue right) => left.CompareTo(right) < 0;

    /// <summary>Less-than-or-equal operator using <see cref="CompareTo(GraphValue)"/>.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    public static bool operator <=(GraphValue left, GraphValue right) => left.CompareTo(right) <= 0;

    /// <summary>Greater-than operator using <see cref="CompareTo(GraphValue)"/>.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    public static bool operator >(GraphValue left, GraphValue right) => left.CompareTo(right) > 0;

    /// <summary>Greater-than-or-equal operator using <see cref="CompareTo(GraphValue)"/>.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    public static bool operator >=(GraphValue left, GraphValue right) => left.CompareTo(right) >= 0;

    /// <inheritdoc />
    public override string ToString()
    {
        return Kind switch
        {
            GraphValueKind.Boolean => AsBoolean() ? "true" : "false",
            GraphValueKind.Integer => _int64.ToString(CultureInfo.InvariantCulture),
            GraphValueKind.Float => _double.ToString("R", CultureInfo.InvariantCulture),
            GraphValueKind.Decimal => _decimal.ToString(CultureInfo.InvariantCulture),
            GraphValueKind.String => (string)_ref!,
            GraphValueKind.Uuid => ((Guid)_ref!).ToString("D"),
            GraphValueKind.Bytes => Convert.ToHexString((byte[])_ref!),
            GraphValueKind.Date => AsDate().ToString("O", CultureInfo.InvariantCulture),
            GraphValueKind.LocalTime => AsLocalTime().ToString("O", CultureInfo.InvariantCulture),
            GraphValueKind.LocalDateTime => AsLocalDateTime().ToString("O", CultureInfo.InvariantCulture),
            GraphValueKind.ZonedDateTime => AsZonedDateTime().ToString("O", CultureInfo.InvariantCulture),
            GraphValueKind.Duration => AsDuration().ToString("c", CultureInfo.InvariantCulture),
            GraphValueKind.List => "[" + string.Join(", ", ((GraphValue[])_ref!).Select(v => v.ToString())) + "]",
            _ => Kind.ToString()
        };
    }

    private T Throw<T>() => throw new InvalidOperationException($"GraphValue is {Kind}, not {typeof(T).Name}.");

    private static bool IsNumeric(GraphValueKind kind)
        => kind is GraphValueKind.Integer or GraphValueKind.Float or GraphValueKind.Decimal;

    private static bool ListsEqual(GraphValue[] left, GraphValue[] right)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
            if (!left[i].Equals(right[i])) return false;
        return true;
    }

    private int CompareSameKind(GraphValue other)
    {
        return Kind switch
        {
            GraphValueKind.Boolean or GraphValueKind.Integer or GraphValueKind.Date or GraphValueKind.LocalTime
                or GraphValueKind.LocalDateTime or GraphValueKind.Duration => _int64.CompareTo(other._int64),
            GraphValueKind.Float => CompareFloating(_double, other._double),
            GraphValueKind.Decimal => _decimal.CompareTo(other._decimal),
            GraphValueKind.String => string.CompareOrdinal((string)_ref!, (string)other._ref!),
            GraphValueKind.Uuid => ((Guid)_ref!).CompareTo((Guid)other._ref!),
            GraphValueKind.Bytes => CompareBytes((byte[])_ref!, (byte[])other._ref!),
            GraphValueKind.ZonedDateTime => ((DateTimeOffset)_ref!).UtcDateTime.Ticks.CompareTo(((DateTimeOffset)other._ref!).UtcDateTime.Ticks),
            GraphValueKind.List => CompareLists((GraphValue[])_ref!, (GraphValue[])other._ref!),
            _ => 0
        };
    }

    private static int CompareNumeric(GraphValue left, GraphValue right)
    {
        if (left.Kind == GraphValueKind.Float || right.Kind == GraphValueKind.Float)
        {
            if (left.Kind == GraphValueKind.Float && right.Kind == GraphValueKind.Float)
                return CompareFloating(left._double, right._double);
            if (left.Kind == GraphValueKind.Float)
                return CompareFloatToFinite(left._double, right);
            return -CompareFloatToFinite(right._double, left);
        }

        if (left.Kind == GraphValueKind.Decimal || right.Kind == GraphValueKind.Decimal)
        {
            var leftDecimal = left.Kind == GraphValueKind.Decimal ? left._decimal : left._int64;
            var rightDecimal = right.Kind == GraphValueKind.Decimal ? right._decimal : right._int64;
            return leftDecimal.CompareTo(rightDecimal);
        }

        return left._int64.CompareTo(right._int64);
    }

    private static int CompareFloatToFinite(double left, GraphValue finite)
    {
        if (double.IsNaN(left)) return -1;
        if (double.IsPositiveInfinity(left)) return 1;
        if (double.IsNegativeInfinity(left)) return -1;

        var (leftSign, leftSignificand, leftExponent) = DecomposeDouble(left);
        var (rightSign, rightMagnitude, rightScale) = GetRationalSignAndMagnitude(finite);
        if (leftSignificand == 0) return -rightSign;

        if (leftSign != rightSign) return leftSign < rightSign ? -1 : 1;
        if (rightMagnitude.IsZero) return leftSign;

        var exponent = leftExponent + rightScale;
        BigInteger comparisonLeft;
        BigInteger comparisonRight;
        if (exponent >= 0)
        {
            comparisonLeft = (new BigInteger(leftSignificand) << exponent) * BigInteger.Pow(5, rightScale);
            comparisonRight = rightMagnitude;
        }
        else
        {
            comparisonLeft = new BigInteger(leftSignificand) * BigInteger.Pow(5, rightScale);
            comparisonRight = rightMagnitude << -exponent;
        }

        var magnitudeComparison = comparisonLeft.CompareTo(comparisonRight);
        return leftSign < 0 ? -magnitudeComparison : magnitudeComparison;
    }

    private static (int Sign, ulong Significand, int Exponent) DecomposeDouble(double value)
    {
        var bits = BitConverter.DoubleToInt64Bits(value);
        var negative = bits < 0;
        var exponentBits = (int)((bits >> 52) & 0x7FF);
        var fraction = (ulong)bits & 0xFFFFFFFFFFFFFUL;
        if (exponentBits == 0 && fraction == 0) return (0, 0, 0);
        var sign = negative ? -1 : 1;
        if (exponentBits == 0) return (sign, fraction, -1074);
        return (sign, fraction | (1UL << 52), exponentBits - 1023 - 52);
    }

    private static (int Sign, BigInteger Magnitude, int Scale) GetRationalSignAndMagnitude(GraphValue finite)
    {
        if (finite.Kind == GraphValueKind.Integer)
        {
            var integer = finite._int64;
            var integerSign = integer < 0 ? -1 : integer > 0 ? 1 : 0;
            var integerMagnitude = integerSign < 0 ? -(BigInteger)integer : integer;
            return (integerSign, integerMagnitude, 0);
        }

        var bits = decimal.GetBits(finite._decimal);
        var decimalSign = (bits[3] & int.MinValue) != 0 ? -1 : 1;
        var scale = (bits[3] >> 16) & 0x7F;
        var decimalMagnitude = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        return (decimalMagnitude.IsZero ? 0 : decimalSign, decimalMagnitude, scale);
    }

    private static int NumericHashCode(GraphValue value)
    {
        switch (value.Kind)
        {
            case GraphValueKind.Integer:
                return ((decimal)value._int64).GetHashCode();
            case GraphValueKind.Decimal:
                return value._decimal.GetHashCode();
            default:
                var d = value._double;
                if (double.IsNaN(d)) return 0x7FF80000;
                if (double.IsPositiveInfinity(d)) return 0x7FF00000;
                if (double.IsNegativeInfinity(d)) return unchecked((int)0xFFF00000);
                try
                {
                    if (d >= (double)decimal.MinValue && d <= (double)decimal.MaxValue)
                        return ((decimal)d).GetHashCode();
                }
                catch (OverflowException)
                {
                }

                return d.GetHashCode();
        }
    }

    private static int CompareFloating(double left, double right)
    {
        var leftNaN = double.IsNaN(left);
        var rightNaN = double.IsNaN(right);
        if (leftNaN || rightNaN)
        {
            if (leftNaN && rightNaN) return 0;
            return leftNaN ? -1 : 1;
        }

        return left.CompareTo(right);
    }

    private static int CompareBytes(byte[] left, byte[] right)
    {
        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            var comparison = left[i].CompareTo(right[i]);
            if (comparison != 0) return comparison;
        }

        return left.Length.CompareTo(right.Length);
    }

    private static int CompareLists(GraphValue[] left, GraphValue[] right)
    {
        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            var comparison = left[i].CompareTo(right[i]);
            if (comparison != 0) return comparison;
        }

        return left.Length.CompareTo(right.Length);
    }
}
