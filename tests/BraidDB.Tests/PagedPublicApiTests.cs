using BraidDB.Paged;
using BraidDB.Tests.Infrastructure;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class PagedPublicApiTests
{
    [Test]
    public async Task PublicPagedApiSupportsCrudIndexesCompactionBackupAndReadOnlyOpen()
    {
        using var directory = new TempDirectory("paged-public");
        var path = directory.Combine("public.braid");
        var backup = directory.Combine("public.backup.braid");
        var restored = directory.Combine("public.restored.braid");
        var options = new PagedGraphOptions { MemoryBudgetBytes = 64 * 1024, Durability = BraidDB.DurabilityMode.Normal };
        ulong aliceId;
        ulong bobId;
        await using (var db = await PagedGraphDatabase.OpenAsync(path, options))
        {
            Assert.That(db.CacheCapacityPages, Is.EqualTo(16));
            await using (var tx = await db.BeginWriteAsync())
            {
                aliceId = tx.AllocateNodeId();
                bobId = tx.AllocateNodeId();
                tx.PutNode(new PagedNode(aliceId, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Alice") }, 1));
                tx.PutNode(new PagedNode(bobId, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Bob") }, 1));
                var relId = tx.AllocateRelationshipId();
                tx.PutRelationship(new PagedRelationship(relId, 1, 1, aliceId, bobId, new Dictionary<int, GraphValue> { [2] = GraphValue.From(2020L) }));
                await tx.CommitAsync();
            }

            Assert.That(db.TryGetNode(aliceId, out var alice), Is.True);
            Assert.That(alice!.Properties[1].AsString(), Is.EqualTo("Alice"));
            Assert.That(db.ScanNodesByLabel(1).Select(node => node.Id), Is.EquivalentTo(new[] { aliceId, bobId }));
            Assert.That(db.GetOutgoing(aliceId).Single().TargetId, Is.EqualTo(bobId));
            Assert.That(db.GetIncoming(bobId).Single().SourceId, Is.EqualTo(aliceId));
            await db.CheckpointAsync();
            await db.CompactAsync();
            await db.BackupAsync(backup);
        }

        await PagedGraphDatabase.RestoreAsync(backup, restored);
        await using var readOnly = await PagedGraphDatabase.OpenAsync(restored, options, readOnly: true);
        Assert.That(readOnly.ReadOnly, Is.True);
        Assert.That(readOnly.ScanNodesByLabel(1).Count(), Is.EqualTo(2));
        await Assert.ThrowsAsync<BraidDB.UnsupportedFeatureException>(async () =>
        {
            await using var tx = await readOnly.BeginWriteAsync();
        });
    }
}
