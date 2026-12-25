using System.Text;
using BraidDB.Internal.Storage.Paged;
using BraidDB.Tests.Infrastructure;
using NUnit.Framework;

namespace BraidDB.Tests;

/// <summary>Paged B+tree copy-on-write index tests.</summary>
public sealed class PagedBTreeTests
{
    [Test]
    public void InsertGetUpdateDeletePersistAndKeepOldRootReadable()
    {
        using var directory = new TempDirectory("paged-btree");
        var path = directory.Combine("tree.braid");
        using var io = new FakeStorageIo();
        var pager = PagedFile.Create(io, path, new PagedStorageOptions { CacheCapacityPages = 8 });
        var tree = new PagedBTree(pager);
        var root = 0L;
        for (ulong key = 1; key <= 50; key++) root = tree.Insert(root, key, Encoding.UTF8.GetBytes("v" + key));
        Assert.That(pager.CommitRoot(root), Is.EqualTo(2));
        var originalRoot = root;

        var readPager = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 4 }, readOnly: true);
        var readTree = new PagedBTree(readPager);
        Assert.That(readTree.TryGet(originalRoot, 25, out var value), Is.True);
        Assert.That(Encoding.UTF8.GetString(value), Is.EqualTo("v25"));
        Assert.That(readTree.TryGet(originalRoot, 999, out _), Is.False);
        var scanned = readTree.Scan(originalRoot);
        Assert.That(scanned.Select(pair => pair.Key), Is.EqualTo(Enumerable.Range(1, 50).Select(index => (ulong)index)));
        Assert.That(scanned[10].Value, Is.EqualTo(Encoding.UTF8.GetBytes("v11")));
        var range = readTree.Scan(originalRoot, 10, 21);
        Assert.That(range.Select(pair => pair.Key), Is.EqualTo(Enumerable.Range(10, 11).Select(index => (ulong)index)));

        var writePager = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 4 });
        var writeTree = new PagedBTree(writePager);
        var updated = writeTree.Insert(originalRoot, 10, "updated"u8);
        var afterDelete = writeTree.Delete(updated, 20);
        Assert.That(writePager.CommitRoot(afterDelete), Is.EqualTo(3));

        var reopened = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 4 }, readOnly: true);
        var reopenedTree = new PagedBTree(reopened);
        Assert.That(reopenedTree.Scan(reopened.RootPageId), Has.Count.EqualTo(49));
        Assert.That(reopenedTree.TryGet(reopened.RootPageId, 10, out var updatedValue), Is.True);
        Assert.That(Encoding.UTF8.GetString(updatedValue), Is.EqualTo("updated"));
        Assert.That(reopenedTree.TryGet(reopened.RootPageId, 20, out _), Is.False);
        // Old root pages are copy-on-write immutable and remain readable as a snapshot.
        Assert.That(reopenedTree.TryGet(originalRoot, 10, out var oldValue), Is.True);
        Assert.That(Encoding.UTF8.GetString(oldValue), Is.EqualTo("v10"));
        Assert.That(reopenedTree.TryGet(originalRoot, 20, out _), Is.True);
        Assert.That(reopenedTree.Scan(0), Is.Empty);
    }

    [Test]
    public void ManyValuesSplitMultiLevelTreeAndSurviveReopenWithBoundedCache()
    {
        using var directory = new TempDirectory("paged-btree-split");
        var path = directory.Combine("split.braid");
        using var io = new FakeStorageIo();
        var pager = PagedFile.Create(io, path, new PagedStorageOptions { CacheCapacityPages = 8 });
        var tree = new PagedBTree(pager);
        var random = new Random(7);
        var keys = Enumerable.Range(0, 400).OrderBy(_ => random.Next()).ToArray();
        var root = 0L;
        foreach (var key in keys)
        {
            var value = Enumerable.Repeat((byte)(key % 251), 120).ToArray();
            root = tree.Insert(root, (ulong)key, value);
        }

        Assert.That(pager.HighestPageId, Is.GreaterThan(20), "large values must split the tree across many index pages");
        pager.CommitRoot(root);

        var readPager = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 2 }, readOnly: true);
        var readTree = new PagedBTree(readPager);
        var scanned = readTree.Scan(readPager.RootPageId);
        Assert.That(scanned, Has.Count.EqualTo(400));
        Assert.That(scanned.Select(pair => pair.Key), Is.EqualTo(Enumerable.Range(0, 400).Select(index => (ulong)index)));
        for (var i = 0; i < 400; i += 37)
        {
            Assert.That(readTree.TryGet(readPager.RootPageId, (ulong)i, out var value), Is.True);
            Assert.That(value, Has.Length.EqualTo(120));
            Assert.That(value[0], Is.EqualTo((byte)(i % 251)));
        }

        Assert.That(readPager.CacheEvictions, Is.GreaterThan(0), "bounded cache must evict during scan of a multi-page tree");
        Assert.That(readPager.CachedPageCount, Is.LessThanOrEqualTo(2));

        // Delete a sample of keys, persist, and verify range scans on the surviving keys.
        var writePager = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 4 });
        var writeTree = new PagedBTree(writePager);
        var changed = writePager.RootPageId;
        for (ulong key = 0; key < 400; key += 5) changed = writeTree.Delete(changed, key);
        writePager.CommitRoot(changed);
        var afterDelete = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 2 }, readOnly: true);
        var afterDeleteTree = new PagedBTree(afterDelete);
        var remaining = afterDeleteTree.Scan(afterDelete.RootPageId);
        Assert.That(remaining, Has.Count.EqualTo(320));
        Assert.That(remaining.Any(pair => pair.Key % 5 == 0), Is.False);
        var bounded = afterDeleteTree.Scan(afterDelete.RootPageId, 100, 110);
        Assert.That(bounded.Select(pair => pair.Key), Is.EqualTo(new ulong[] { 101, 102, 103, 104, 106, 107, 108, 109 }));
    }

    [Test]
    public void CorruptIndexPageFailsClosed()
    {
        using var directory = new TempDirectory("paged-btree-corrupt");
        var path = directory.Combine("corrupt.braid");
        using var io = new FakeStorageIo();
        var pager = PagedFile.Create(io, path);
        var tree = new PagedBTree(pager);
        var root = tree.Insert(0, 1, "one"u8);
        root = tree.Insert(root, 2, "two"u8);
        pager.CommitRoot(root);
        io.WriteAt(path, (root * PagedStorageFormat.PageSize) + PagedStorageFormat.PageHeaderSize + 12, [0x7F], flushToDisk: true);

        var corruptPager = PagedFile.Open(io, path, readOnly: true);
        var corruptTree = new PagedBTree(corruptPager);
        Assert.Throws<CorruptDatabaseException>(() => corruptTree.TryGet(corruptPager.RootPageId, 1, out _));
        Assert.Throws<CorruptDatabaseException>(() => corruptTree.Scan(corruptPager.RootPageId));
    }
}
