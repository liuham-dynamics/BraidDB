using System.Buffers.Binary;

namespace BraidDB.Internal.Storage.Paged;

/// <summary>
/// Slotted record-page payload codec for the paged storage foundation: var-sized records addressed by reusable slot
/// ids, packed compactly on encode, tombstones for deleted slots, bounded by <see cref="PagedStorageFormat.PagePayloadMax"/>.
/// </summary>
internal sealed class PagedRecordPage
{
    public const int HeaderSize = 8;
    public const int SlotSize = 4;
    public const ushort TombstoneOffset = ushort.MaxValue;
    private const byte FormatVersion = 1;
    private readonly List<byte[]?> _slots;

    public PagedRecordPage()
    {
        _slots = [];
    }

    private PagedRecordPage(List<byte[]?> slots)
    {
        _slots = slots;
    }

    public int SlotCount => _slots.Count;
    public int LiveCount => _slots.Count(slot => slot is not null);
    public int FreeBytes
    {
        get
        {
            var used = HeaderSize + (_slots.Count * SlotSize);
            foreach (var slot in _slots) if (slot is not null) used += slot.Length;
            return PagedStorageFormat.PagePayloadMax - used;
        }
    }

    public bool TryGet(int slot, out byte[] payload)
    {
        if (slot < 0 || slot >= _slots.Count || _slots[slot] is not { } value)
        {
            payload = [];
            return false;
        }

        payload = (byte[])value.Clone();
        return true;
    }

    public bool TryInsert(ReadOnlySpan<byte> payload, out int slot)
    {
        if (payload.Length > ushort.MaxValue) throw new ArgumentException("Record payload exceeds slot length limit.", nameof(payload));
        var emptySlot = -1;
        for (var i = 0; i < _slots.Count; i++)
        {
            if (_slots[i] is null)
            {
                emptySlot = i;
                break;
            }
        }

        var addsSlot = emptySlot < 0;
        var required = payload.Length + (addsSlot ? SlotSize : 0);
        if (required > FreeBytes)
        {
            slot = -1;
            return false;
        }

        slot = addsSlot ? _slots.Count : emptySlot;
        var copy = payload.ToArray();
        if (addsSlot) _slots.Add(copy);
        else _slots[emptySlot] = copy;
        return true;
    }

    public bool Contains(int slot) => slot >= 0 && slot < _slots.Count && _slots[slot] is not null;

    public bool TryUpdate(int slot, ReadOnlySpan<byte> payload)
    {
        if (!Contains(slot)) return false;
        var extra = payload.Length - _slots[slot]!.Length;
        if (extra > FreeBytes) return false;
        _slots[slot] = payload.ToArray();
        return true;
    }

    public bool Delete(int slot)
    {
        if (!Contains(slot)) return false;
        _slots[slot] = null;
        return true;
    }

    public byte[] Encode()
    {
        var payload = new byte[PagedStorageFormat.PagePayloadMax];
        payload[0] = FormatVersion;
        payload[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2, 2), checked((ushort)_slots.Count));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(6, 2), 0);
        var cursor = PagedStorageFormat.PagePayloadMax;
        for (var i = 0; i < _slots.Count; i++)
        {
            var slotOffset = HeaderSize + (i * SlotSize);
            if (_slots[i] is not { } record)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(slotOffset, 2), TombstoneOffset);
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(slotOffset + 2, 2), 0);
                continue;
            }

            if (record.Length > ushort.MaxValue) throw new InvalidOperationException("Record payload exceeds slot length limit.");
            cursor -= record.Length;
            if (cursor < HeaderSize + (_slots.Count * SlotSize))
                throw new InvalidOperationException("Slotted record page exceeds page payload capacity.");
            record.CopyTo(payload, cursor);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(slotOffset, 2), checked((ushort)cursor));
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(slotOffset + 2, 2), checked((ushort)record.Length));
        }

        return payload;
    }

    public static PagedRecordPage Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != PagedStorageFormat.PagePayloadMax)
            throw new CorruptDatabaseException($"Slotted record page payload length {payload.Length} is invalid (expected {PagedStorageFormat.PagePayloadMax}).");
        if (payload[0] != FormatVersion)
            throw new CorruptDatabaseException($"Unsupported slotted record page version {payload[0]}.");
        if (payload[1] != 0)
            throw new CorruptDatabaseException("Slotted record page reserved flags must be zero.");
        var slotCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
        if (HeaderSize + (slotCount * SlotSize) > PagedStorageFormat.PagePayloadMax)
            throw new CorruptDatabaseException($"Slotted record page slot count {slotCount} exceeds page capacity.");
        var slots = new List<byte[]?>(slotCount);
        for (var i = 0; i < slotCount; i++)
        {
            var slotOffset = HeaderSize + (i * SlotSize);
            var offset = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(slotOffset, 2));
            var length = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(slotOffset + 2, 2));
            if (offset == TombstoneOffset)
            {
                if (length != 0) throw new CorruptDatabaseException("Slotted record page tombstone has non-zero length.");
                slots.Add(null);
                continue;
            }

            if (offset < HeaderSize + (slotCount * SlotSize) || offset + length > PagedStorageFormat.PagePayloadMax)
                throw new CorruptDatabaseException("Slotted record page slot range is outside the page payload.");
            slots.Add(payload.Slice(offset, length).ToArray());
        }

        return new PagedRecordPage(slots);
    }
}
