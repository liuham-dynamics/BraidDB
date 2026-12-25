using BraidDB.Internal;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class ValueTests
{
    private static IEnumerable<GraphValue> SampleValues()
    {
        yield return GraphValue.From(true);
        yield return GraphValue.From(false);
        yield return GraphValue.From(long.MinValue);
        yield return GraphValue.From(long.MaxValue);
        yield return GraphValue.From(double.NaN);
        yield return GraphValue.From(double.PositiveInfinity);
        yield return GraphValue.From(double.NegativeInfinity);
        yield return GraphValue.From(-0.25d);
        yield return GraphValue.From(decimal.MinValue);
        yield return GraphValue.From(12.50m);
        yield return GraphValue.From("hello \u4e16\u754c");
        yield return GraphValue.From(string.Empty);
        yield return GraphValue.From(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        yield return GraphValue.FromBytes(new byte[] { 1, 2, 3, 255 });
        yield return GraphValue.From(new DateOnly(2026, 12, 19));
        yield return GraphValue.From(new TimeOnly(23, 59, 59, 999).Add(TimeSpan.FromTicks(9)));
        yield return GraphValue.FromLocalDateTime(new DateTime(2026, 12, 19, 10, 11, 12, DateTimeKind.Unspecified));
        yield return GraphValue.FromZonedDateTime(new DateTimeOffset(2026, 12, 19, 10, 11, 12, TimeSpan.FromHours(5.5)));
        yield return GraphValue.FromDuration(TimeSpan.FromTicks(-123456789));
        yield return GraphValue.FromList([GraphValue.From(1L), GraphValue.From(2L), GraphValue.From(3L)]);
        yield return GraphValue.FromList([]);
    }

    [Test]
    public void EveryKindRoundTripsThroughCodec()
    {
        foreach (var value in SampleValues())
        {
            var encoded = GraphValueCodec.Encode(value);
            var decoded = GraphValueCodec.Decode(encoded);
            Assert.That(decoded.Kind, Is.EqualTo(value.Kind));
            Assert.That(decoded.Equals(value), Is.True, $"round-trip failed for {value.Kind}");
            Assert.That(decoded.GetHashCode(), Is.EqualTo(value.GetHashCode()));
        }
    }

    [Test]
    public void ZonedDateTimePreservesOffsetAndComparesByInstant()
    {
        var utc = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var shifted = utc.ToOffset(TimeSpan.FromHours(2));
        var left = GraphValue.FromZonedDateTime(utc);
        var right = GraphValue.FromZonedDateTime(shifted);

        Assert.That(left.Equals(right), Is.True);
        Assert.That(left.GetHashCode(), Is.EqualTo(right.GetHashCode()));
        Assert.That(left.CompareTo(right), Is.EqualTo(0));

        var roundTripped = GraphValueCodec.Decode(GraphValueCodec.Encode(right));
        Assert.That(roundTripped.AsZonedDateTime().Offset, Is.EqualTo(TimeSpan.FromHours(2)));
        Assert.That(roundTripped.AsZonedDateTime().UtcDateTime, Is.EqualTo(utc.UtcDateTime));
    }

    [Test]
    public void LocalDateTimeRejectsUtcAndLocalKinds()
    {
        Assert.Throws<ArgumentException>(() => GraphValue.FromLocalDateTime(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Throws<ArgumentException>(() => GraphValue.FromLocalDateTime(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local)));
    }

    [Test]
    public void NumericEqualityAndHashingAreCrossKindNumeric()
    {
        var integer = GraphValue.From(5L);
        var @decimal = GraphValue.From(5.00m);
        var @float = GraphValue.From(5.0d);

        Assert.That(integer.Equals(@decimal), Is.True);
        Assert.That(integer.Equals(@float), Is.True);
        Assert.That(@decimal.Equals(@float), Is.True);
        Assert.That(integer.GetHashCode(), Is.EqualTo(@decimal.GetHashCode()));
        Assert.That(integer.GetHashCode(), Is.EqualTo(@float.GetHashCode()));
        Assert.That(integer.CompareTo(@decimal), Is.EqualTo(0));
        Assert.That(integer.CompareTo(@float), Is.EqualTo(0));
        Assert.That(integer == @decimal, Is.True);
    }

    [Test]
    public void NumericComparisonIsExactBeyondDoublePrecision()
    {
        var largeInteger = GraphValue.From(9_007_199_254_740_993L);
        var roundedFloat = GraphValue.From(9_007_199_254_740_992d);

        Assert.That(largeInteger.Equals(roundedFloat), Is.False);
        Assert.That(largeInteger.CompareTo(roundedFloat), Is.GreaterThan(0));
        Assert.That(roundedFloat.CompareTo(largeInteger), Is.LessThan(0));

        var decimalFraction = GraphValue.From(0.1m);
        var binaryFraction = GraphValue.From(0.1d);
        Assert.That(binaryFraction.CompareTo(decimalFraction), Is.GreaterThan(0));
        Assert.That(decimalFraction.CompareTo(binaryFraction), Is.LessThan(0));
        Assert.That(binaryFraction.Equals(decimalFraction), Is.False);
    }

    [Test]
    public void NumericOrderingHandlesNaNAndInfinities()
    {
        var values = new[]
        {
            GraphValue.From(double.PositiveInfinity),
            GraphValue.From(1L),
            GraphValue.From(double.NaN),
            GraphValue.From(double.NegativeInfinity),
            GraphValue.From(-1.5m),
            GraphValue.From(0.0d)
        };

        Array.Sort(values);
        Assert.That(values.Select(value => value.Kind), Is.EqualTo(new[]
        {
            GraphValueKind.Float, GraphValueKind.Float, GraphValueKind.Decimal, GraphValueKind.Float, GraphValueKind.Integer, GraphValueKind.Float
        }));
        Assert.That(double.IsNaN(values[0].AsDouble()), Is.True);
        Assert.That(double.IsNegativeInfinity(values[1].AsDouble()), Is.True);
        Assert.That(values[2].AsDecimal(), Is.EqualTo(-1.5m));
        Assert.That(values[3].AsDouble(), Is.EqualTo(0.0d));
        Assert.That(values[4].AsInt64(), Is.EqualTo(1));
        Assert.That(double.IsPositiveInfinity(values[5].AsDouble()), Is.True);
        // NaN is less than every non-NaN value, including -Infinity.
        Assert.That(GraphValue.From(double.NaN).CompareTo(GraphValue.From(double.NegativeInfinity)), Is.LessThan(0));
        Assert.That(GraphValue.From(double.NaN).Equals(GraphValue.From(double.NaN)), Is.True);
    }

    [Test]
    public void DecimalOrderingIsNumericAndScaleIndependent()
    {
        Assert.That(GraphValue.From(1.0m).Equals(GraphValue.From(1.000m)), Is.True);
        Assert.That(GraphValue.From(1.0m).GetHashCode(), Is.EqualTo(GraphValue.From(1.000m).GetHashCode()));
        Assert.That(GraphValue.From(2m).CompareTo(GraphValue.From(1.999m)), Is.GreaterThan(0));
    }

    [Test]
    public void StringsCompareOrdinallyAndBytesLexicographically()
    {
        Assert.That(GraphValue.From("a").CompareTo(GraphValue.From("B")), Is.GreaterThan(0));
        Assert.That(GraphValue.From("a").Equals(GraphValue.From("A")), Is.False);
        Assert.That(GraphValue.FromBytes([1, 2]).CompareTo(GraphValue.FromBytes([1, 2, 0])), Is.LessThan(0));
        Assert.That(GraphValue.FromBytes([1, 2]).Equals(GraphValue.FromBytes([1, 2])), Is.True);
    }

    [Test]
    public void ListsAreHomogeneousNonNullAndReadOnly()
    {
        var list = GraphValue.FromList([GraphValue.From(1L), GraphValue.From(2L)]);
        Assert.That(list.AsList(), Has.Count.EqualTo(2));
        Assert.That(list.AsList(), Is.Not.InstanceOf<GraphValue[]>());

        Assert.Throws<ArgumentException>(() => GraphValue.FromList([GraphValue.From(1L), GraphValue.From("two")]));
        Assert.Throws<ArgumentException>(() => GraphValue.FromList([list]));
        Assert.That(GraphValue.FromList([]).AsList(), Is.Empty);
        Assert.Throws<InvalidOperationException>(() => list.AsString());
    }

    [Test]
    public void BytesAreDefensivelyCopiedOnWrite()
    {
        var source = new byte[] { 1, 2, 3 };
        var value = GraphValue.FromBytes(source);
        source[0] = 99;
        Assert.That(value.AsBytes().ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
    }

    [Test]
    public void CodecRejectsMalformedPayloads()
    {
        Assert.Throws<InvalidDataException>(() => GraphValueCodec.Decode([]));
        Assert.Throws<InvalidDataException>(() => GraphValueCodec.Decode([0]));
        Assert.Throws<InvalidDataException>(() => GraphValueCodec.Decode([255]));
        Assert.Throws<InvalidDataException>(() => GraphValueCodec.Decode([(byte)GraphValueKind.Boolean, 2]));
        Assert.Throws<InvalidDataException>(() => GraphValueCodec.Decode([(byte)GraphValueKind.Integer, 1, 2]));
        Assert.Throws<InvalidDataException>(() => GraphValueCodec.Decode([(byte)GraphValueKind.Integer, 0, 0, 0, 0, 0, 0, 0, 0, 99]));
        Assert.Throws<InvalidDataException>(() => GraphValueCodec.Decode([(byte)GraphValueKind.String, 0xFF, 0xFF, 0xFF, 0x7F]));
        Assert.Throws<InvalidDataException>(() => GraphValueCodec.Decode([(byte)GraphValueKind.String, 2, 0, 0, 0, 0xC0, 0xAF]));
        Assert.Throws<InvalidDataException>(() => GraphValueCodec.Decode([(byte)GraphValueKind.List, 0, 0, 0, 0, (byte)GraphValueKind.List, 0, 0, 0, 0]));
    }

    [Test]
    public void CodecRejectsInvalidUnicodeAtEncode()
    {
        var value = GraphValue.From("bad \ud800 surrogate");
        Assert.Throws<InvalidOperationException>(() => GraphValueCodec.Encode(value));
    }

    [Test]
    public void ExternalKeysValidateAndRoundTripThroughGraphValues()
    {
        var guid = Guid.NewGuid();
        var keys = new[]
        {
            ExternalKey.From(guid),
            ExternalKey.From("alpha"),
            ExternalKey.From(7),
            ExternalKey.From(700_000_000_000L)
        };

        foreach (var key in keys)
        {
            var value = key.ToGraphValue();
            var roundTripped = ExternalKey.FromGraphValue(value, key.Kind);
            Assert.That(roundTripped, Is.EqualTo(key));
            Assert.That(roundTripped.GetHashCode(), Is.EqualTo(key.GetHashCode()));
            Assert.That(roundTripped.CompareTo(key), Is.EqualTo(0));
        }

        Assert.That(ExternalKey.From("a").CompareTo(ExternalKey.From("B")), Is.GreaterThan(0));
        Assert.Throws<GraphMappingException>(() => ExternalKey.From(Guid.Empty));
        Assert.Throws<GraphMappingException>(() => ExternalKey.From(string.Empty));
        Assert.Throws<GraphMappingException>(() => ExternalKey.From(0));
        Assert.Throws<GraphMappingException>(() => ExternalKey.From(-5L));
        Assert.Throws<GraphMappingException>(() => ExternalKey.KindFor(typeof(double)));
    }

    [Test]
    public void IdentifierAllocationIsMonotonicAndNeverReused()
    {
        var allocator = new IdentifierAllocator();
        var firstNode = allocator.AllocateNodeId();
        var secondNode = allocator.AllocateNodeId();
        var firstRelationship = allocator.AllocateRelationshipId();

        Assert.That(firstNode.Value, Is.EqualTo(1));
        Assert.That(secondNode.Value, Is.EqualTo(2));
        Assert.That(firstRelationship.Value, Is.EqualTo(1));
        Assert.That(NodeId.None.IsNone, Is.True);
        Assert.That(allocator.NodeHighWaterMark, Is.EqualTo(2));
        Assert.That(allocator.RelationshipHighWaterMark, Is.EqualTo(1));

        allocator.AdvanceNodeHighWaterMark(10);
        Assert.That(allocator.AllocateNodeId().Value, Is.EqualTo(11));
        allocator.AdvanceNodeHighWaterMark(3);
        Assert.That(allocator.NodeHighWaterMark, Is.EqualTo(11));
        Assert.Throws<ArgumentOutOfRangeException>(() => allocator.AdvanceNodeHighWaterMark(ulong.MaxValue));
    }

    [Test]
    public void DictionaryTableInternsOrdinallyWithOneBasedIds()
    {
        var table = new DictionaryTable();
        var person = table.GetOrAdd("Person");
        var knows = table.GetOrAdd("KNOWS");
        var lower = table.GetOrAdd("person");

        Assert.That(person, Is.EqualTo(1));
        Assert.That(knows, Is.EqualTo(2));
        Assert.That(lower, Is.EqualTo(3));
        Assert.That(table.GetOrAdd("Person"), Is.EqualTo(1));
        Assert.That(table.Count, Is.EqualTo(3));
        Assert.That(table.TryGetId("KNOWS", out var found) && found == 2, Is.True);
        Assert.That(table.TryGetId("knows", out _), Is.False);
        Assert.That(table.GetString(3), Is.EqualTo("person"));
        Assert.That(table.SnapshotEntries(), Is.EqualTo(new[] { "Person", "KNOWS", "person" }));
        Assert.Throws<ArgumentException>(() => table.GetOrAdd(string.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetString(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetString(99));
    }
}
