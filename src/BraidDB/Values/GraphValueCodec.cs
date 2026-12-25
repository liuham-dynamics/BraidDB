using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace BraidDB.Values;

/// <summary>
/// Bounds-checked binary codec for <see cref="GraphValue"/>. The encoding is internal to the engine and is
/// versioned as part of the on-disk format.
/// </summary>
internal static class GraphValueCodec
{
    public const int MaxStringBytes = 1024 * 1024;
    public const int MaxBytesLength = 16 * 1024 * 1024;
    public const int MaxListCount = 1_000_000;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static byte[] Encode(GraphValue value)
    {
        var buffer = new ArrayBufferWriter<byte>(32);
        WriteValue(buffer, value);
        return buffer.WrittenSpan.ToArray();
    }

    public static GraphValue Decode(ReadOnlySpan<byte> data)
    {
        var reader = new SpanReader(data);
        var value = ReadValue(ref reader, depth: 0);
        if (!reader.IsEmpty) throw new InvalidDataException("Trailing bytes after GraphValue payload.");
        return value;
    }

    private static void WriteValue(IBufferWriter<byte> writer, GraphValue value)
    {
        Span<byte> kind = [(byte)value.Kind];
        writer.Write(kind);

        switch (value.Kind)
        {
            case GraphValueKind.Boolean:
                WriteByte(writer, value.AsBoolean() ? (byte)1 : (byte)0);
                break;
            case GraphValueKind.Integer:
                WriteInt64(writer, value.AsInt64());
                break;
            case GraphValueKind.Float:
                WriteInt64(writer, BitConverter.DoubleToInt64Bits(value.AsDouble()));
                break;
            case GraphValueKind.Decimal:
                var bits = decimal.GetBits(value.AsDecimal());
                for (var i = 0; i < 4; i++) WriteInt32(writer, bits[i]);
                break;
            case GraphValueKind.String:
                var text = value.AsString();
                byte[] textBytes;
                try { textBytes = StrictUtf8.GetBytes(text); }
                catch (EncoderFallbackException ex) { throw new InvalidOperationException("String value contains invalid UTF-16 (unpaired surrogate).", ex); }
                if (textBytes.Length > MaxStringBytes) throw new InvalidOperationException($"String value exceeds {MaxStringBytes} UTF-8 bytes.");
                WriteInt32(writer, textBytes.Length);
                writer.Write(textBytes);
                break;
            case GraphValueKind.Uuid:
                Span<byte> guidBytes = stackalloc byte[16];
                value.AsUuid().TryWriteBytes(guidBytes);
                writer.Write(guidBytes);
                break;
            case GraphValueKind.Bytes:
                var bytes = value.AsBytes();
                if (bytes.Length > MaxBytesLength) throw new InvalidOperationException($"Bytes value exceeds {MaxBytesLength} bytes.");
                WriteInt32(writer, bytes.Length);
                writer.Write(bytes);
                break;
            case GraphValueKind.Date:
                WriteInt32(writer, value.AsDate().DayNumber);
                break;
            case GraphValueKind.LocalTime:
                WriteInt64(writer, value.AsLocalTime().Ticks);
                break;
            case GraphValueKind.LocalDateTime:
                WriteInt64(writer, value.AsLocalDateTime().Ticks);
                break;
            case GraphValueKind.ZonedDateTime:
                var zoned = value.AsZonedDateTime();
                WriteInt64(writer, zoned.UtcDateTime.Ticks);
                WriteInt32(writer, (int)zoned.Offset.TotalMinutes);
                break;
            case GraphValueKind.Duration:
                WriteInt64(writer, value.AsDuration().Ticks);
                break;
            case GraphValueKind.List:
                var list = value.AsList();
                WriteInt32(writer, list.Count);
                for (var i = 0; i < list.Count; i++) WriteValue(writer, list[i]);
                break;
            default:
                throw new InvalidOperationException($"Unsupported GraphValue kind {value.Kind}.");
        }
    }

    private static GraphValue ReadValue(ref SpanReader reader, int depth)
    {
        var kind = (GraphValueKind)reader.ReadByte();
        switch (kind)
        {
            case GraphValueKind.Boolean:
                var boolean = reader.ReadByte();
                if (boolean > 1) throw new InvalidDataException("Boolean GraphValue must be 0 or 1.");
                return GraphValue.From(boolean == 1);
            case GraphValueKind.Integer:
                return GraphValue.From(reader.ReadInt64());
            case GraphValueKind.Float:
                return GraphValue.From(BitConverter.Int64BitsToDouble(reader.ReadInt64()));
            case GraphValueKind.Decimal:
                var bits = new int[4];
                for (var i = 0; i < 4; i++) bits[i] = reader.ReadInt32();
                try { return GraphValue.From(new decimal(bits)); }
                catch (ArgumentException ex) { throw new InvalidDataException("Invalid decimal payload.", ex); }
            case GraphValueKind.String:
                var stringLength = reader.ReadLength(MaxStringBytes, "string");
                try { return GraphValue.From(StrictUtf8.GetString(reader.ReadBytes(stringLength))); }
                catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8 string payload.", ex); }
            case GraphValueKind.Uuid:
                return GraphValue.From(new Guid(reader.ReadBytes(16)));
            case GraphValueKind.Bytes:
                var bytesLength = reader.ReadLength(MaxBytesLength, "bytes");
                return GraphValue.FromBytes(reader.ReadBytes(bytesLength));
            case GraphValueKind.Date:
                var dayNumber = reader.ReadInt32();
                try { return GraphValue.From(DateOnly.FromDayNumber(dayNumber)); }
                catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException("Invalid date payload.", ex); }
            case GraphValueKind.LocalTime:
                var timeTicks = reader.ReadInt64();
                try { return GraphValue.From(new TimeOnly(timeTicks)); }
                catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException("Invalid LocalTime payload.", ex); }
            case GraphValueKind.LocalDateTime:
                var localTicks = reader.ReadInt64();
                try { return GraphValue.FromLocalDateTime(new DateTime(localTicks, DateTimeKind.Unspecified)); }
                catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException("Invalid LocalDateTime payload.", ex); }
            case GraphValueKind.ZonedDateTime:
                var utcTicks = reader.ReadInt64();
                var offsetMinutes = reader.ReadInt32();
                if (offsetMinutes is < -840 or > 840) throw new InvalidDataException("Invalid zoned date-time offset.");
                try
                {
                    var utc = new DateTime(utcTicks, DateTimeKind.Utc);
                    return GraphValue.FromZonedDateTime(new DateTimeOffset(utc).ToOffset(TimeSpan.FromMinutes(offsetMinutes)));
                }
                catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException("Invalid ZonedDateTime payload.", ex); }
            case GraphValueKind.Duration:
                return GraphValue.FromDuration(TimeSpan.FromTicks(reader.ReadInt64()));
            case GraphValueKind.List:
                if (depth >= 1) throw new InvalidDataException("Nested lists are not valid GraphValue payloads.");
                var count = reader.ReadLength(MaxListCount, "list count");
                var items = new GraphValue[count];
                for (var i = 0; i < count; i++) items[i] = ReadValue(ref reader, depth + 1);
                try { return GraphValue.FromList(items); }
                catch (ArgumentException ex) { throw new InvalidDataException("Invalid list payload.", ex); }
            default:
                throw new InvalidDataException($"Unknown GraphValue kind {(byte)kind}.");
        }
    }

    private static void WriteByte(IBufferWriter<byte> writer, byte value)
    {
        Span<byte> buffer = [value];
        writer.Write(buffer);
    }

    private static void WriteInt32(IBufferWriter<byte> writer, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        writer.Write(buffer);
    }

    private static void WriteInt64(IBufferWriter<byte> writer, long value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        writer.Write(buffer);
    }

    private ref struct SpanReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public bool IsEmpty => _position == _data.Length;

        public byte ReadByte()
        {
            Ensure(1);
            return _data[_position++];
        }

        public int ReadInt32()
        {
            Ensure(4);
            var value = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(_position, 4));
            _position += 4;
            return value;
        }

        public long ReadInt64()
        {
            Ensure(8);
            var value = BinaryPrimitives.ReadInt64LittleEndian(_data.Slice(_position, 8));
            _position += 8;
            return value;
        }

        public int ReadLength(int max, string what)
        {
            var length = ReadInt32();
            if (length < 0 || length > max) throw new InvalidDataException($"Invalid {what} length {length} (maximum {max}).");
            return length;
        }

        public ReadOnlySpan<byte> ReadBytes(int count)
        {
            Ensure(count);
            var slice = _data.Slice(_position, count);
            _position += count;
            return slice;
        }

        private void Ensure(int count)
        {
            if (count < 0 || count > _data.Length - _position) throw new InvalidDataException("Unexpected end of GraphValue payload.");
        }
    }
}
