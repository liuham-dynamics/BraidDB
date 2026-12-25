using BraidDB.Internal.Storage.Paged;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class PagedRecordPageTests
{
    [Test]
    public void InsertUpdateDeleteTombstoneReuseAndEncodeDecodeRoundTrip()
    {
        var page = new PagedRecordPage();
        Assert.That(page.TryInsert("one"u8, out var s0), Is.True);
        Assert.That(page.TryInsert("two"u8, out var s1), Is.True);
        Assert.That(page.TryInsert("three"u8, out var s2), Is.True);
        Assert.That(s0, Is.EqualTo(0));
        Assert.That(s1, Is.EqualTo(1));
        Assert.That(s2, Is.EqualTo(2));
        Assert.That(page.LiveCount, Is.EqualTo(3));
        Assert.That(page.TryGet(s1, out var two), Is.True);
        Assert.That(two, Is.EqualTo("two"u8.ToArray()));

        Assert.That(page.Delete(s1), Is.True);
        Assert.That(page.Delete(s1), Is.False);
        Assert.That(page.LiveCount, Is.EqualTo(2));
        Assert.That(page.TryInsert("reused"u8, out var reused), Is.True);
        Assert.That(reused, Is.EqualTo(1), "tombstoned slot should be reused");
        Assert.That(page.TryUpdate(2, "bigger-three"u8), Is.True);
        Assert.That(page.TryUpdate(99, "missing"u8), Is.False);
        Assert.That(page.TryInsert(""u8, out var empty), Is.True);

        var encoded = page.Encode();
        var decoded = PagedRecordPage.Decode(encoded);
        Assert.That(decoded.SlotCount, Is.EqualTo(4));
        Assert.That(decoded.LiveCount, Is.EqualTo(4));
        Assert.That(decoded.TryGet(0, out var v0) && System.Text.Encoding.UTF8.GetString(v0) == "one", Is.True);
        Assert.That(decoded.TryGet(1, out var v1) && System.Text.Encoding.UTF8.GetString(v1) == "reused", Is.True);
        Assert.That(decoded.TryGet(2, out var v2) && System.Text.Encoding.UTF8.GetString(v2) == "bigger-three", Is.True);
        Assert.That(decoded.TryGet(3, out var v3) && v3.Length == 0, Is.True);
    }

    [Test]
    public void CapacityBoundRejectsOverflowAndCorruptPayloadFailsClosed()
    {
        var page = new PagedRecordPage();
        Assert.That(page.TryInsert(new byte[2000], out _), Is.True);
        Assert.That(page.TryInsert(new byte[2200], out _), Is.False);
        Assert.That(page.FreeBytes, Is.GreaterThanOrEqualTo(0));

        var payload = page.Encode();
        var corruptVersion = payload.ToArray();
        corruptVersion[0] = 99;
        Assert.Throws<CorruptDatabaseException>(() => PagedRecordPage.Decode(corruptVersion));
        var corruptOffset = payload.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(corruptOffset.AsSpan(PagedRecordPage.HeaderSize, 2), 2);
        Assert.Throws<CorruptDatabaseException>(() => PagedRecordPage.Decode(corruptOffset));
        Assert.Throws<CorruptDatabaseException>(() => PagedRecordPage.Decode(new byte[10]));
    }
}
