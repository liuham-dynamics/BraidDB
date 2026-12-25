using BraidDB.Internal;
using BraidDB.Internal.Storage.Paged;
using BraidDB.Model;
using BraidDB.Tests.Infrastructure;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

/// <summary>Paged graph store tests: CRUD, WAL recovery, checkpoint/compaction, backup/restore, bounded cache.</summary>
public sealed class PagedGraphDatabaseTests
{
    [Test]
    public async Task PagedGraphCrudIndexesWalRecoveryCompactionBackupRestoreAndReopenWork()
    {
        using var directory = new TempDirectory("paged-graph");
        var path = directory.Combine("graph.braid");
        var options = new PagedGraphOptions { MemoryBudgetBytes = 32 * 1024, Durability = DurabilityMode.Full };
        var personLabel = 1;
        var companyLabel = 2;
        var knowsType = 1;

        ulong aliceId;
        ulong bobId;
        ulong companyId;
        ulong aliceKnowsBobId;
        await using (var db = PagedGraphDatabase.Open(path, options))
        {
            await using (var tx = await db.BeginWriteAsync())
            {
                var alice = tx.AllocateNodeId();
                var bob = tx.AllocateNodeId();
                var company = tx.AllocateNodeId();
                aliceId = alice.Value;
                bobId = bob.Value;
                companyId = company.Value;
                tx.PutNode(new NodeRecord(alice, 1, [personLabel], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Alice"), [2] = GraphValue.From(30L) }, personLabel));
                tx.PutNode(new NodeRecord(bob, 1, [personLabel], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Bob") }, personLabel));
                tx.PutNode(new NodeRecord(company, 1, [companyLabel], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Acme") }, companyLabel));
                var relId = tx.AllocateRelationshipId();
                aliceKnowsBobId = relId.Value;
                tx.PutRelationship(new RelationshipRecord(relId, 1, knowsType, alice, bob, new Dictionary<int, GraphValue> { [3] = GraphValue.From(2020L) }));
                await tx.CommitAsync();
            }

            Assert.That(db.VisibleVersion, Is.GreaterThan(0));
            Assert.That(db.ScanNodesByLabel(personLabel).Select(node => node.Id.Value), Is.EquivalentTo(new[] { aliceId, bobId }));
            Assert.That(db.ScanNodesByLabel(personLabel, limit: 1).Count(), Is.EqualTo(1));
            Assert.That(db.GetOutgoing(new NodeId(aliceId)).Single().Id.Value, Is.EqualTo(aliceKnowsBobId));
            Assert.That(db.GetIncoming(new NodeId(bobId)).Single().Id.Value, Is.EqualTo(aliceKnowsBobId));
            Assert.That(db.ScanRelationshipsByType(knowsType).Single().Source.Value, Is.EqualTo(aliceId));

            await using (var tx = await db.BeginWriteAsync())
            {
                Assert.Throws<ConstraintViolationException>(() => tx.DeleteNode(new NodeId(aliceId)));
            }

            await using (var tx = await db.BeginWriteAsync())
            {
                // Delete relationship then node, update bob's properties and labels.
                Assert.That(tx.DeleteRelationship(new RelationshipId(aliceKnowsBobId)), Is.True);
                Assert.That(tx.DeleteNode(new NodeId(aliceId)), Is.True);
                Assert.That(tx.DeleteNode(new NodeId(companyId)), Is.True);
                tx.PutNode(new NodeRecord(new NodeId(bobId), 2, [personLabel, companyLabel], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Bobby") }, personLabel));
                await tx.CommitAsync();
            }

            Assert.That(db.ScanNodesByLabel(companyLabel).Select(node => node.Id.Value), Is.EqualTo(new[] { bobId }));
            Assert.That(db.TryGetNode(new NodeId(bobId), out var updated) && updated!.Properties[1].AsString() == "Bobby", Is.True);
            await db.CheckpointAsync();
            var sizeBeforeCompact = new FileInfo(path).Length;
            await db.CompactAsync();
            var sizeAfterCompact = new FileInfo(path).Length;
            Assert.That(sizeAfterCompact, Is.LessThanOrEqualTo(sizeBeforeCompact));
            Assert.That(db.VisibleVersion, Is.GreaterThan(0));
            Assert.That(db.ScanNodesByLabel(personLabel).Select(node => node.Id.Value), Is.EqualTo(new[] { bobId }));

            var backupPath = directory.Combine("backup.braid");
            await db.BackupAsync(backupPath);
            Assert.That(File.Exists(backupPath), Is.True);
            var restoredPath = directory.Combine("restored.braid");
            await PagedGraphDatabase.RestoreAsync(backupPath, restoredPath);
            await using var restored = PagedGraphDatabase.Open(restoredPath, options, readOnly: true);
            Assert.That(restored.ScanNodesByLabel(personLabel).Select(node => node.Id.Value), Is.EqualTo(new[] { bobId }));
            Assert.That(restored.TryGetNode(new NodeId(bobId), out var restoredBob) && restoredBob!.Properties[1].AsString() == "Bobby", Is.True);
            Assert.That(restored.ReadOnly, Is.True);
        }

        await using var reopened = PagedGraphDatabase.Open(path, options, readOnly: true);
        Assert.That(reopened.ScanNodesByLabel(companyLabel).Select(node => node.Id.Value), Is.EqualTo(new[] { bobId }));
        Assert.That(reopened.TryGetNode(new NodeId(aliceId), out _), Is.False);
    }

    [Test]
    public async Task WalRecoveryReplaysCommittedFrameIfIncrementalManifestWriteFails()
    {
        using var directory = new TempDirectory("paged-graph-wal");
        var path = directory.Combine("wal.braid");
        var options = new PagedGraphOptions { MemoryBudgetBytes = 1024 * 1024, Durability = DurabilityMode.Full };
        var seedIo = new FaultInjectingStorageIo();
        ulong nodeId;
        await using (var seed = PagedGraphDatabase.Open(path, options, io: seedIo))
        {
            await using var tx = await seed.BeginWriteAsync();
            var id = tx.AllocateNodeId();
            nodeId = id.Value;
            tx.PutNode(new NodeRecord(id, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Seed") }, 1));
            await tx.CommitAsync();
        }

        var seedFiles = seedIo.ExportFiles();
        var io = new FaultInjectingStorageIo(seedFiles);
        await using (var db = PagedGraphDatabase.Open(path, options, io: io))
        {
            // Fault the first main-file page write after the WAL frame is flushed, before the manifest is updated.
            await using var tx = await db.BeginWriteAsync();
            var next = tx.AllocateNodeId();
            tx.PutNode(new NodeRecord(next, 2, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Second") }, 1));
            // WAL OpenWrite + Write + Flush = 3 mutations; fault the first main-file page write after the WAL is durable.
            io.Arm(4, FaultKind.ProcessCrash, FaultTiming.Before);
            _ = await Assert.CatchAsync<Exception>(async () => await tx.CommitAsync());
            io.ClearFault();
        }

        var crashed = io.ExportFiles();
        await using var recovered = PagedGraphDatabase.Open(path, options, io: new FaultInjectingStorageIo(crashed));
        Assert.That(recovered.ScanNodesByLabel(1).Count(), Is.EqualTo(2), "committed WAL frame must be replayed after failed manifest publication");
    }

    [Test]
    public async Task ManyRecordsStayWithinBoundedCacheAndCompactionReclaimsOrphanPages()
    {
        using var directory = new TempDirectory("paged-graph-scale");
        var path = directory.Combine("scale.braid");
        var options = new PagedGraphOptions { MemoryBudgetBytes = 32 * 1024, Durability = DurabilityMode.Normal, WalCheckpointThresholdBytes = 64 * 1024 };
        await using var db = PagedGraphDatabase.Open(path, options);
        const int nodeCount = 300;
        await using (var tx = await db.BeginWriteAsync())
        {
            for (var i = 0; i < nodeCount; i++)
            {
                var id = tx.AllocateNodeId();
                tx.PutNode(new NodeRecord(id, 1, [1], new Dictionary<int, GraphValue>
                {
                    [1] = GraphValue.From("Node-" + i),
                    [2] = GraphValue.From(new string('x', 80))
                }, 1));
            }

            await tx.CommitAsync();
        }

        Assert.That(db.CacheCapacityPages, Is.EqualTo(8));
        Assert.That(db.CacheEvictions, Is.GreaterThan(0));
        var count = 0;
        foreach (var node in db.ScanNodesByLabel(1))
        {
            _ = node.Properties.Count;
            count++;
        }

        Assert.That(count, Is.EqualTo(nodeCount));
        var firstPassPages = db.Pager.HighestPageId;
        // Rewrite a subset many times; append-only COW pages accumulate until compaction.
        for (var round = 0; round < 5; round++)
        {
            await using var tx = await db.BeginWriteAsync();
            foreach (var node in db.ScanNodesByLabel(1, limit: 20).ToList())
            {
                tx.PutNode(node.WithVersion(round + 2).WithProperty(1, GraphValue.From("Node-r" + round)));
            }

            await tx.CommitAsync();
        }

        var pagesBeforeCompact = db.Pager.HighestPageId;
        Assert.That(pagesBeforeCompact, Is.GreaterThan(firstPassPages));
        await db.CheckpointAsync();
        await db.CompactAsync();
        var compactedFileBytes = new FileInfo(path).Length;
        var compactedPages = compactedFileBytes / PagedStorageFormat.PageSize;
        Assert.That(compactedPages, Is.LessThan(pagesBeforeCompact + 1), "compaction should remove orphaned pages");
        Assert.That(db.ScanNodesByLabel(1).Count(), Is.EqualTo(nodeCount));
    }
}
