using BraidDB.Internal;
using BraidDB.Internal.Storage.Paged;
using BraidDB.Tests.Infrastructure;
using NUnit.Framework;

namespace BraidDB.Tests;

/// <summary>Paged copy-on-write storage foundation tests.</summary>
public sealed class PagedStorageTests
{
    [Test]
    public void PagedFileRoundTripsPagesManifestsAndReadOnlyEnforcement()
    {
        using var directory = new TempDirectory("paged-roundtrip");
        var path = directory.Combine("paged.braid");
        using var io = new FakeStorageIo();
        var crafter = PagedFile.Create(io, path, new PagedStorageOptions { CacheCapacityPages = 4 });
        Assert.That(crafter.Generation, Is.EqualTo(1));
        Assert.That(crafter.RootPageId, Is.EqualTo(0));
        var first = crafter.WriteNewPage(PagedPageKind.Record, "alpha"u8);
        var second = crafter.WriteNewPage(PagedPageKind.Index, "bravo"u8);
        var root = crafter.WriteNewPage(PagedPageKind.Record, "root-one"u8);
        Assert.That(crafter.CommitRoot(root), Is.EqualTo(2));
        Assert.That(crafter.RootPageId, Is.EqualTo(root));

        var readOnly = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 2 }, readOnly: true);
        Assert.That(readOnly.ReadOnly, Is.True);
        Assert.That(readOnly.Generation, Is.EqualTo(2));
        Assert.That(readOnly.RootPageId, Is.EqualTo(root));
        var rootPage = readOnly.ReadRootPage();
        Assert.That(rootPage.Kind, Is.EqualTo(PagedPageKind.Record));
        Assert.That(rootPage.Payload, Is.EqualTo("root-one"u8.ToArray()));
        Assert.That(readOnly.ReadPage(first).Payload, Is.EqualTo("alpha"u8.ToArray()));
        Assert.That(readOnly.ReadPage(second).Kind, Is.EqualTo(PagedPageKind.Index));
        Assert.Throws<UnsupportedFeatureException>(() => readOnly.WriteNewPage(PagedPageKind.Record, "nope"u8));
        Assert.Throws<UnsupportedFeatureException>(() => readOnly.CommitRoot(root));
        Assert.That(readOnly.CacheMisses, Is.GreaterThanOrEqualTo(1));

        var writable = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 3 });
        var next = writable.WriteNewPage(PagedPageKind.Record, "root-two"u8);
        Assert.That(writable.CommitRoot(next), Is.EqualTo(3));
        var reopened = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 2 }, readOnly: true);
        Assert.That(reopened.Generation, Is.EqualTo(3));
        Assert.That(reopened.RootPageId, Is.EqualTo(next));
        Assert.That(reopened.ReadRootPage().Payload, Is.EqualTo("root-two"u8.ToArray()));
    }

    [Test]
    public void BoundedCacheEvictsLruHonorsPinsAndFailsWhenAllPinned()
    {
        using var directory = new TempDirectory("paged-cache");
        var path = directory.Combine("cache.braid");
        using var io = new FakeStorageIo();
        var writer = PagedFile.Create(io, path);
        var pages = new List<long>();
        for (var i = 0; i < 4; i++) pages.Add(writer.WriteNewPage(PagedPageKind.Record, [(byte)('A' + i)]));
        writer.CommitRoot(pages[3]);

        var pager = PagedFile.Open(io, path, new PagedStorageOptions { CacheCapacityPages = 2 }, readOnly: true);
        Assert.That(pager.ReadPage(pages[0]).Payload, Is.EqualTo(new[] { (byte)'A' }));
        Assert.That(pager.ReadPage(pages[1]).Payload, Is.EqualTo(new[] { (byte)'B' }));
        Assert.That(pager.CachedPageCount, Is.EqualTo(2));
        // Touch page 1 so page 2 becomes the LRU victim.
        Assert.That(pager.ReadPage(pages[0]).Payload, Is.EqualTo(new[] { (byte)'A' }));
        Assert.That(pager.CacheHits, Is.EqualTo(1));
        Assert.That(pager.ReadPage(pages[2]).Payload, Is.EqualTo(new[] { (byte)'C' }));
        Assert.That(pager.CacheEvictions, Is.EqualTo(1));
        Assert.That(pager.IsPageCached(pages[1]), Is.False);
        Assert.That(pager.IsPageCached(pages[0]), Is.True);
        Assert.That(pager.CachedPageCount, Is.LessThanOrEqualTo(2));

        pager.PinPage(pages[0]);
        Assert.That(pager.ReadPage(pages[3]).Payload, Is.EqualTo(new[] { (byte)'D' }));
        Assert.That(pager.IsPageCached(pages[0]), Is.True, "pinned page must not be evicted");
        Assert.That(pager.IsPageCached(pages[2]), Is.False, "unpinned LRU page should be evicted");
        pager.PinPage(pages[3]);
        Assert.Throws<PagedCacheFullException>(() => pager.ReadPage(pages[1]));
        pager.UnpinPage(pages[0]);
        pager.UnpinPage(pages[3]);
        Assert.That(pager.ReadPage(pages[1]).Payload, Is.EqualTo(new[] { (byte)'B' }));
    }

    [Test]
    public void CorruptPagesManifestsAndHeaderFailClosedOrFallback()
    {
        using var directory = new TempDirectory("paged-corrupt");
        var path = directory.Combine("corrupt.braid");
        using var io = new FakeStorageIo();
        var writer = PagedFile.Create(io, path);
        var page = writer.WriteNewPage(PagedPageKind.Record, "durable"u8);
        writer.CommitRoot(page);
        var validBytes = io.ReadAllBytes(path);

        // Corrupt active manifest slot (slot 1 for generation 2); mirror still has same generation.
        io.WriteAt(path, PagedStorageFormat.ManifestOffset + PagedStorageFormat.ManifestSlotSize + 10, [0xFF, 0xFF], flushToDisk: true);
        var mirrored = PagedFile.Open(io, path, readOnly: true);
        Assert.That(mirrored.ReadRootPage().Payload, Is.EqualTo("durable"u8.ToArray()));

        // Make slot 0 look like an older valid generation 1, then corrupt slot 1; open falls back to generation 1.
        io.WriteAt(path, 0, validBytes, flushToDisk: true);
        var oldManifest = PagedStorageFormat.EncodeManifest(new PagedManifest { SlotIndex = 0, Generation = 1, RootPageId = 0, HighestPageId = 0, CheckpointLsn = 0 });
        io.WriteAt(path, PagedStorageFormat.ManifestOffset, oldManifest, flushToDisk: true);
        io.WriteAt(path, PagedStorageFormat.ManifestOffset + PagedStorageFormat.ManifestSlotSize + 10, [0xFF, 0xFF], flushToDisk: true);
        var fallback = PagedFile.Open(io, path, readOnly: true);
        Assert.That(fallback.Generation, Is.EqualTo(1));
        Assert.That(fallback.RootPageId, Is.EqualTo(0));
        Assert.Throws<InvalidOperationException>(() => fallback.ReadRootPage());

        // Corrupt committed page payload: open succeeds, read fails closed with checksum error.
        io.WriteAt(path, 0, validBytes, flushToDisk: true);
        io.WriteAt(path, (page * PagedStorageFormat.PageSize) + PagedStorageFormat.PageHeaderSize + 1, [0x55], flushToDisk: true);
        var corruptPagePager = PagedFile.Open(io, path, readOnly: true);
        var corruptPage = Assert.Throws<CorruptDatabaseException>(() => corruptPagePager.ReadPage(page));
        Assert.That(corruptPage!.Message, Does.Contain("checksum").IgnoreCase);

        // Corrupt header checksum: open fails closed.
        io.WriteAt(path, 20, [0xFF], flushToDisk: true);
        Assert.Throws<CorruptDatabaseException>(() => PagedFile.Open(io, path, readOnly: true));
    }

    [Test]
    public void FaultsDuringPageWritesAndManifestPublicationEitherKeepPreviousRootOrPublishCompleteNewRoot()
    {
        using var directory = new TempDirectory("paged-fault");
        var path = directory.Combine("fault.braid");
        var seedIo = new FaultInjectingStorageIo();
        var seed = PagedFile.Create(seedIo, path);
        var firstRoot = seed.WriteNewPage(PagedPageKind.Record, "one"u8);
        seed.CommitRoot(firstRoot);
        var seedFiles = seedIo.ExportFiles();

        var measureIo = new FaultInjectingStorageIo(seedFiles);
        var measure = PagedFile.Open(measureIo, path);
        var secondRoot = measure.WriteNewPage(PagedPageKind.Record, "two"u8);
        measureIo.Arm(int.MaxValue, FaultKind.ProcessCrash, FaultTiming.Before);
        measure.CommitRoot(secondRoot);
        var mutations = measureIo.MutationCount;
        measureIo.ClearFault();
        Assert.That(mutations, Is.GreaterThanOrEqualTo(3), "commit must write the new page and both manifest slots");

        foreach (var kind in new[] { FaultKind.ProcessCrash, FaultKind.DiskFull })
        {
            foreach (var timing in Enum.GetValues<FaultTiming>())
            {
                for (var faultAt = 1; faultAt <= mutations; faultAt++)
                {
                    var label = $"{kind}/{timing}/op{faultAt}";
                    var io = new FaultInjectingStorageIo(seedFiles);
                    var pager = PagedFile.Open(io, path);
                    var newRoot = pager.WriteNewPage(PagedPageKind.Record, "two"u8);
                    io.Arm(faultAt, kind, timing);
                    var failed = false;
                    try
                    {
                        pager.CommitRoot(newRoot);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or SimulatedCrashException)
                    {
                        _ = ex;
                        failed = true;
                    }

                    Assert.That(io.FaultTriggered, Is.True, label);
                    _ = failed;
                    var recoveredIo = new FaultInjectingStorageIo(io.ExportFiles());
                    var recovered = PagedFile.Open(recoveredIo, path, new PagedStorageOptions { CacheCapacityPages = 2 }, readOnly: true);
                    var rootPage = recovered.ReadRootPage();
                    var payload = System.Text.Encoding.UTF8.GetString(rootPage.Payload);
                    Assert.That(payload, Is.AnyOf("one", "two"), label);
                    if (recovered.Generation == 2)
                    {
                        Assert.That(recovered.RootPageId, Is.EqualTo(firstRoot), label);
                        Assert.That(payload, Is.EqualTo("one"), label);
                    }
                    else
                    {
                        Assert.That(recovered.Generation, Is.EqualTo(3), label);
                        Assert.That(recovered.RootPageId, Is.EqualTo(newRoot), label);
                        Assert.That(payload, Is.EqualTo("two"), label);
                    }

                    var secondRead = PagedFile.Open(new FaultInjectingStorageIo(recoveredIo.ExportFiles()), path, readOnly: true);
                    Assert.That(secondRead.Generation, Is.EqualTo(recovered.Generation), label);
                    Assert.That(secondRead.ReadRootPage().Payload, Is.EqualTo(rootPage.Payload), label);
                }
            }
        }
    }
}
