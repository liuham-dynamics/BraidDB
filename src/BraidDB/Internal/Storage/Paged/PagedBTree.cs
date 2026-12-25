using System.Buffers.Binary;

namespace BraidDB.Internal.Storage.Paged;

internal readonly record struct PagedTreeSplit(long LeftPageId, long RightPageId, ulong SeparatorKey);

/// <summary>
/// Copy-on-write B+tree over <see cref="PagedFile"/> index pages, keyed by unsigned 64-bit keys. Mutations return
/// a new root page id while leaving the previous root readable (snapshot/read isolation). Deletes remove leaf entries
/// without merge; compaction rebuilds live trees and reclaims orphan pages.
/// </summary>
internal sealed class PagedBTree
{
    private const byte LeafFlag = 1;
    private const byte InternalFlag = 0;
    private const int HeaderSize = 4;
    private const int MaxDepth = 64;
    private readonly PagedFile _pager;

    public PagedBTree(PagedFile pager)
    {
        ArgumentNullException.ThrowIfNull(pager);
        _pager = pager;
    }

    public bool TryGet(long rootPageId, ulong key, out byte[] value)
    {
        value = [];
        var pageId = rootPageId;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (pageId == 0) return false;
            var node = ReadNode(pageId);
            if (node.IsLeaf)
            {
                var index = node.Keys.BinarySearch(key);
                if (index < 0) return false;
                value = node.Values[index];
                return true;
            }

            var child = 0;
            while (child < node.Keys.Count && !(key < node.Keys[child])) child++;
            pageId = node.Children[child];
        }

        throw new CorruptDatabaseException("Paged B+tree depth exceeds the safety limit (possible cycle).");
    }

    public IReadOnlyList<(ulong Key, byte[] Value)> Scan(long rootPageId, ulong? minInclusive = null, ulong? maxExclusive = null)
    {
        var results = new List<(ulong Key, byte[] Value)>();
        if (rootPageId != 0) ScanNode(rootPageId, minInclusive, maxExclusive, results, 0);
        return results;
    }

    public IEnumerable<(ulong Key, byte[] Value)> EnumerateRange(long rootPageId, ulong? minInclusive = null, ulong? maxExclusive = null)
    {
        if (rootPageId == 0) yield break;
        foreach (var entry in EnumerateNode(rootPageId, minInclusive, maxExclusive, 0)) yield return entry;
    }

    public long BulkLoad(IEnumerable<(ulong Key, byte[] Value)> sortedEntries)
    {
        ArgumentNullException.ThrowIfNull(sortedEntries);
        var level = new List<(long PageId, ulong FirstKey)>();
        var keys = new List<ulong>();
        var values = new List<byte[]>();
        var firstKey = 0UL;
        long leafSize = HeaderSize;
        foreach (var (key, value) in sortedEntries)
        {
            var entrySize = 8 + 4 + value.Length;
            if (HeaderSize + entrySize > _pager.PagePayloadMax)
                throw new InvalidOperationException("B+tree bulk-load entry exceeds page capacity.");
            if (keys.Count > 0 && leafSize + entrySize > _pager.PagePayloadMax)
            {
                FlushLeaf(level, keys, values, firstKey);
                keys.Clear();
                values.Clear();
                leafSize = HeaderSize;
            }

            if (keys.Count == 0) firstKey = key;
            keys.Add(key);
            values.Add(value);
            leafSize += entrySize;
        }

        if (keys.Count > 0) FlushLeaf(level, keys, values, firstKey);
        if (level.Count == 0) return 0;

        while (level.Count > 1)
        {
            var nextLevel = new List<(long PageId, ulong FirstKey)>();
            var internalKeys = new List<ulong>();
            var children = new List<long> { level[0].PageId };
            var internalFirstKey = level[0].FirstKey;
            for (var i = 1; i < level.Count; i++)
            {
                var candidateKeyCount = internalKeys.Count + 1;
                var candidateChildCount = children.Count + 1;
                if (!FitsInternal(candidateKeyCount, candidateChildCount))
                {
                    FlushInternal(nextLevel, internalKeys, children, internalFirstKey);
                    internalKeys.Clear();
                    children.Clear();
                    children.Add(level[i].PageId);
                    internalFirstKey = level[i].FirstKey;
                    continue;
                }

                internalKeys.Add(level[i].FirstKey);
                children.Add(level[i].PageId);
            }

            FlushInternal(nextLevel, internalKeys, children, internalFirstKey);
            level = nextLevel;
        }

        return level[0].PageId;
    }

    private void FlushLeaf(List<(long PageId, ulong FirstKey)> level, List<ulong> keys, List<byte[]> values, ulong firstKey)
    {
        var page = _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(new Node(true, [.. keys], [.. values], []), _pager.PagePayloadMax));
        level.Add((page, firstKey));
    }

    private void FlushInternal(List<(long PageId, ulong FirstKey)> level, List<ulong> keys, List<long> children, ulong firstKey)
    {
        var page = _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(new Node(false, [.. keys], [], [.. children]), _pager.PagePayloadMax));
        level.Add((page, firstKey));
    }

    public long Insert(long rootPageId, ulong key, ReadOnlySpan<byte> value)
    {
        if (rootPageId == 0)
        {
            var leaf = new Node(true, [key], [value.ToArray()], []);
            return _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(leaf, _pager.PagePayloadMax));
        }

        var newRoot = InsertNode(rootPageId, key, value, out var split, 0);
        if (split is null) return newRoot;
        var rootNode = new Node(false, [split.Value.SeparatorKey], [], [split.Value.LeftPageId, split.Value.RightPageId]);
        _ = newRoot;
        return _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(rootNode, _pager.PagePayloadMax));
    }

    public long Delete(long rootPageId, ulong key)
    {
        if (rootPageId == 0) return 0;
        return DeleteNode(rootPageId, key, 0);
    }

    private long InsertNode(long pageId, ulong key, ReadOnlySpan<byte> value, out PagedTreeSplit? split, int depth)
    {
        if (depth >= MaxDepth) throw new CorruptDatabaseException("Paged B+tree depth exceeds the safety limit.");
        var node = ReadNode(pageId);
        split = null;
        if (node.IsLeaf)
        {
            var index = node.Keys.BinarySearch(key);
            if (index >= 0)
            {
                node.Values[index] = value.ToArray();
            }
            else
            {
                var insertAt = ~index;
                node.Keys.Insert(insertAt, key);
                node.Values.Insert(insertAt, value.ToArray());
            }

            if (TryEncodeLeaf(node, out var leafBytes)) return _pager.WriteNewPage(PagedPageKind.Index, leafBytes);
            SplitLeaf(node, out split);
            return split!.Value.LeftPageId;
        }

        var childIndex = 0;
        while (childIndex < node.Keys.Count && !(key < node.Keys[childIndex])) childIndex++;
        var childPageId = node.Children[childIndex];
        var newChild = InsertNode(childPageId, key, value, out var childSplit, depth + 1);
        if (childSplit is null)
        {
            node.Children[childIndex] = newChild;
        }
        else
        {
            node.Children[childIndex] = childSplit.Value.LeftPageId;
            node.Keys.Insert(childIndex, childSplit.Value.SeparatorKey);
            node.Children.Insert(childIndex + 1, childSplit.Value.RightPageId);
        }

        if (TryEncodeInternal(node, out var internalBytes)) return _pager.WriteNewPage(PagedPageKind.Index, internalBytes);
        SplitInternal(node, out split);
        return split!.Value.LeftPageId;
    }

    private long DeleteNode(long pageId, ulong key, int depth)
    {
        if (depth >= MaxDepth) throw new CorruptDatabaseException("Paged B+tree depth exceeds the safety limit.");
        var node = ReadNode(pageId);
        if (node.IsLeaf)
        {
            var index = node.Keys.BinarySearch(key);
            if (index >= 0)
            {
                node.Keys.RemoveAt(index);
                node.Values.RemoveAt(index);
            }

            return _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(node, _pager.PagePayloadMax));
        }

        var childIndex = 0;
        while (childIndex < node.Keys.Count && !(key < node.Keys[childIndex])) childIndex++;
        node.Children[childIndex] = DeleteNode(node.Children[childIndex], key, depth + 1);
        return _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(node, _pager.PagePayloadMax));
    }

    private void SplitLeaf(Node node, out PagedTreeSplit? split)
    {
        if (node.Keys.Count < 2) throw new InvalidOperationException("Cannot split a leaf with fewer than two entries.");
        var midpoint = node.Keys.Count / 2;
        while (midpoint > 1 && !FitsLeaf(node, 0, midpoint)) midpoint--;
        while (midpoint < node.Keys.Count - 1 && !FitsLeaf(node, midpoint, node.Keys.Count - midpoint)) midpoint++;
        if (!FitsLeaf(node, 0, midpoint) || !FitsLeaf(node, midpoint, node.Keys.Count - midpoint))
            throw new InvalidOperationException("B+tree leaf entry exceeds page capacity.");
        var left = SliceLeaf(node, 0, midpoint);
        var right = SliceLeaf(node, midpoint, node.Keys.Count - midpoint);
        var leftPage = _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(left, _pager.PagePayloadMax));
        var rightPage = _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(right, _pager.PagePayloadMax));
        split = new PagedTreeSplit(leftPage, rightPage, right.Keys[0]);
    }

    private void SplitInternal(Node node, out PagedTreeSplit? split)
    {
        if (node.Keys.Count < 2) throw new InvalidOperationException("Cannot split an internal node with fewer than two keys.");
        var midpoint = node.Keys.Count / 2;
        while (midpoint > 1 && (!FitsInternal(midpoint, midpoint + 1) || !FitsInternal(node.Keys.Count - midpoint - 1, node.Keys.Count - midpoint)))
            midpoint--;
        while (midpoint < node.Keys.Count - 1 && (!FitsInternal(midpoint, midpoint + 1) || !FitsInternal(node.Keys.Count - midpoint - 1, node.Keys.Count - midpoint)))
            midpoint++;
        if (!FitsInternal(midpoint, midpoint + 1) || !FitsInternal(node.Keys.Count - midpoint - 1, node.Keys.Count - midpoint))
            throw new InvalidOperationException("B+tree internal node exceeds page capacity.");
        var separator = node.Keys[midpoint];
        var left = new Node(false, node.Keys.GetRange(0, midpoint), [], node.Children.GetRange(0, midpoint + 1));
        var rightKeyCount = node.Keys.Count - midpoint - 1;
        var right = new Node(false, node.Keys.GetRange(midpoint + 1, rightKeyCount), [], node.Children.GetRange(midpoint + 1, node.Children.Count - midpoint - 1));
        var leftPage = _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(left, _pager.PagePayloadMax));
        var rightPage = _pager.WriteNewPage(PagedPageKind.Index, EncodeNode(right, _pager.PagePayloadMax));
        split = new PagedTreeSplit(leftPage, rightPage, separator);
    }

    private bool FitsLeaf(Node node, int start, int count)
    {
        long size = HeaderSize;
        for (var i = start; i < start + count; i++) size += 8 + 4 + node.Values[i].Length;
        return size <= _pager.PagePayloadMax;
    }

    private bool FitsInternal(int keyCount, int childCount)
    {
        if (childCount != keyCount + 1) return false;
        long size = HeaderSize + (childCount * 8L) + (keyCount * 8L);
        return size <= _pager.PagePayloadMax;
    }

    private static Node SliceLeaf(Node node, int start, int count)
        => new(true, node.Keys.GetRange(start, count), node.Values.GetRange(start, count), []);

    private IEnumerable<(ulong Key, byte[] Value)> EnumerateNode(long pageId, ulong? min, ulong? max, int depth)
    {
        if (depth >= MaxDepth) throw new CorruptDatabaseException("Paged B+tree depth exceeds the safety limit.");
        var node = ReadNode(pageId);
        if (node.IsLeaf)
        {
            for (var i = 0; i < node.Keys.Count; i++)
            {
                var key = node.Keys[i];
                if (min is { } minimum && key < minimum) continue;
                if (max is { } maximum && key >= maximum) continue;
                yield return (key, node.Values[i]);
            }

            yield break;
        }

        foreach (var child in node.Children)
        {
            foreach (var entry in EnumerateNode(child, min, max, depth + 1)) yield return entry;
        }
    }

    private void ScanNode(long pageId, ulong? min, ulong? max, List<(ulong Key, byte[] Value)> results, int depth)
    {
        if (depth >= MaxDepth) throw new CorruptDatabaseException("Paged B+tree depth exceeds the safety limit.");
        var node = ReadNode(pageId);
        if (node.IsLeaf)
        {
            for (var i = 0; i < node.Keys.Count; i++)
            {
                var key = node.Keys[i];
                if (min is { } minimum && key < minimum) continue;
                if (max is { } maximum && key >= maximum) continue;
                results.Add((key, node.Values[i]));
            }

            return;
        }

        foreach (var child in node.Children) ScanNode(child, min, max, results, depth + 1);
    }

    private Node ReadNode(long pageId)
    {
        if (pageId <= 0) throw new CorruptDatabaseException("Paged B+tree page id must be positive.");
        var page = _pager.ReadPage(pageId);
        if (page.Kind != PagedPageKind.Index) throw new CorruptDatabaseException($"Paged B+tree page {pageId} has unexpected kind {page.Kind}.");
        return DecodeNode(page.Payload);
    }

    private static byte[] EncodeNode(Node node, int maxPayload)
    {
        var payload = new byte[HeaderSize + CalculateNodeSize(node)];
        if (payload.Length > maxPayload)
            throw new InvalidOperationException("Paged B+tree node exceeds page payload capacity.");
        payload[0] = node.IsLeaf ? LeafFlag : InternalFlag;
        payload[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2, 2), checked((ushort)node.Keys.Count));
        var offset = HeaderSize;
        if (node.IsLeaf)
        {
            for (var i = 0; i < node.Keys.Count; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(offset, 8), node.Keys[i]);
                offset += 8;
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, 4), node.Values[i].Length);
                offset += 4;
                node.Values[i].CopyTo(payload, offset);
                offset += node.Values[i].Length;
            }
        }
        else
        {
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(offset, 8), checked((ulong)node.Children[0]));
            offset += 8;
            for (var i = 0; i < node.Keys.Count; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(offset, 8), node.Keys[i]);
                offset += 8;
                BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(offset, 8), checked((ulong)node.Children[i + 1]));
                offset += 8;
            }
        }

        return payload;
    }

    private static int CalculateNodeSize(Node node)
    {
        if (node.IsLeaf)
        {
            var size = 0;
            foreach (var value in node.Values) size += 8 + 4 + value.Length;
            return size;
        }

        return ((node.Keys.Count + 1) * 8) + (node.Keys.Count * 8);
    }

    private static Node DecodeNode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HeaderSize) throw new CorruptDatabaseException("Paged B+tree node payload is truncated.");
        var flag = payload[0];
        if (flag is not (LeafFlag or InternalFlag)) throw new CorruptDatabaseException($"Paged B+tree node has invalid flag {flag}.");
        var isLeaf = flag == LeafFlag;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
        var offset = HeaderSize;
        var keys = new List<ulong>(count);
        var values = new List<byte[]>();
        var children = new List<long>();
        if (isLeaf)
        {
            if (offset + (count * 12) > payload.Length) throw new CorruptDatabaseException("Paged B+tree leaf count exceeds payload.");
            for (var i = 0; i < count; i++)
            {
                if (offset + 12 > payload.Length) throw new CorruptDatabaseException("Paged B+tree leaf entry is truncated.");
                var key = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(offset, 8));
                offset += 8;
                var length = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
                offset += 4;
                if (length < 0 || offset + length > payload.Length) throw new CorruptDatabaseException("Paged B+tree leaf value length is invalid.");
                keys.Add(key);
                values.Add(payload.Slice(offset, length).ToArray());
                offset += length;
            }
        }
        else
        {
            if (offset + ((count + 1) * 8) + (count * 8) > payload.Length)
                throw new CorruptDatabaseException("Paged B+tree internal node is truncated.");
            var firstChild = ReadChild(payload.Slice(offset, 8));
            offset += 8;
            children.Add(firstChild);
            for (var i = 0; i < count; i++)
            {
                var key = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(offset, 8));
                offset += 8;
                var child = ReadChild(payload.Slice(offset, 8));
                offset += 8;
                keys.Add(key);
                children.Add(child);
            }
        }

        if (!isLeaf && children.Count != count + 1) throw new CorruptDatabaseException("Paged B+tree internal child count mismatch.");
        return new Node(isLeaf, keys, values, children);
    }

    private static long ReadChild(ReadOnlySpan<byte> bytes)
    {
        var value = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        if (value == 0 || value > long.MaxValue) throw new CorruptDatabaseException("Paged B+tree child page id is invalid.");
        return (long)value;
    }

    private sealed class Node
    {
        public Node(bool isLeaf, List<ulong> keys, List<byte[]> values, List<long> children)
        {
            IsLeaf = isLeaf;
            Keys = keys;
            Values = values;
            Children = children;
        }

        public bool IsLeaf { get; }
        public List<ulong> Keys { get; }
        public List<byte[]> Values { get; }
        public List<long> Children { get; }
    }

    private bool TryEncodeLeaf(Node node, out byte[] bytes)
    {
        if (FitsLeaf(node, 0, node.Keys.Count))
        {
            bytes = EncodeNode(node, _pager.PagePayloadMax);
            return true;
        }

        bytes = [];
        return false;
    }

    private bool TryEncodeInternal(Node node, out byte[] bytes)
    {
        if (node.Children.Count != node.Keys.Count + 1 || !FitsInternal(node.Keys.Count, node.Children.Count))
        {
            bytes = [];
            return false;
        }

        bytes = EncodeNode(node, _pager.PagePayloadMax);
        return true;
    }
}
