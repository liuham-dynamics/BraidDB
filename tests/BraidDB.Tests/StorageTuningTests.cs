using System.Globalization;
using BraidDB.Internal;
using BraidDB.Mapping;
using BraidDB.Model;
using BraidDB.Tests.Infrastructure;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class StorageTuningTests
{
    [Test]
    public async Task UniquePropertyAndCompositeIndexConstraintsStayEnforcedAfterReopenAndUpdates()
    {
        using var directory = new TempDirectory("unique-index");
        var path = directory.Combine("unique.braid");
        var options = new BraidOptions { Model = CreateUniqueModel() };
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var idC = Guid.NewGuid();
        await using (var db = await BraidDatabase.OpenAsync(path, options))
        {
            await using (var tx = await db.BeginWriteAsync())
            {
                await tx.AddAsync(new UniqueItem { Id = idA, Name = "A", Group = 1, Code = "x" });
                await tx.AddAsync(new UniqueItem { Id = idB, Name = "B", Group = 1, Code = "y" });
                await tx.CommitAsync();
            }

            await using (var tx = await db.BeginWriteAsync())
            {
                var duplicateName = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                    await tx.AddAsync(new UniqueItem { Id = Guid.NewGuid(), Name = "A", Group = 9, Code = "z" }));
                Assert.That(duplicateName!.Code, Is.EqualTo("BRAID-CONSTRAINT-012"));

                var duplicateComposite = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                    await tx.AddAsync(new UniqueItem { Id = Guid.NewGuid(), Name = "C", Group = 1, Code = "x" }));
                Assert.That(duplicateComposite!.Code, Is.EqualTo("BRAID-CONSTRAINT-013"));

                // Incomplete composite values are allowed and do not occupy a unique slot.
                await tx.AddAsync(new UniqueItem { Id = idC, Name = "C", Group = 1, Code = null });
                await tx.AddAsync(new UniqueItem { Id = Guid.NewGuid(), Name = "D", Group = 1, Code = null });

                // Updating a record to its own existing unique values is allowed (self excluded).
                await tx.UpdateAsync(new UniqueItem { Id = idA, Name = "A", Group = 1, Code = "x" });
                await tx.CommitAsync();
            }
        }

        await using (var reopened = await BraidDatabase.OpenAsync(path, options))
        {
            Assert.That(await reopened.From<UniqueItem>().CountAsync(), Is.EqualTo(4));
            await using var tx = await reopened.BeginWriteAsync();
            var duplicateAfterReopen = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                await tx.AddAsync(new UniqueItem { Id = Guid.NewGuid(), Name = "E", Group = 1, Code = "y" }));
            Assert.That(duplicateAfterReopen!.Code, Is.EqualTo("BRAID-CONSTRAINT-013"));

            // A failed add must not leave unique-index entries behind.
            await tx.AddAsync(new UniqueItem { Id = Guid.NewGuid(), Name = "E", Group = 2, Code = "y" });
            var duplicateNameAfterFailedAdd = await Assert.ThrowsAsync<UniqueConstraintViolationException>(async () =>
                await tx.AddAsync(new UniqueItem { Id = Guid.NewGuid(), Name = "E", Group = 3, Code = "w" }));
            Assert.That(duplicateNameAfterFailedAdd!.Code, Is.EqualTo("BRAID-CONSTRAINT-012"));
            await tx.CommitAsync();
        }

        await using (var final = await BraidDatabase.OpenAsync(path, options))
        {
            Assert.That(await final.From<UniqueItem>().CountAsync(), Is.EqualTo(5));
            Assert.That((await final.CheckAsync()).IsHealthy, Is.True);
        }
    }

    [Test]
    public void SnapshotCloneIsConstantCostAndSingleEntityMutationDoesNotScaleWithGraphSize()
    {
        const int smallSize = 100;
        const int largeSize = 20_000;
        var model = CreateUniqueModel();
        var small = BuildSnapshot(model, smallSize);
        var large = BuildSnapshot(model, largeSize);

        var smallCloneBytes = MeasureCloneAllocation(small, iterations: 500);
        var largeCloneBytes = MeasureCloneAllocation(large, iterations: 500);
        Assert.That(smallCloneBytes, Is.LessThan(256), "Clone must allocate only the snapshot wrapper.");
        Assert.That(largeCloneBytes, Is.LessThan(256), "Clone allocation must not grow with graph size.");
        Assert.That(largeCloneBytes - smallCloneBytes, Is.LessThanOrEqualTo(32), "Clone allocation must be independent of graph size.");

        var smallReplaceBytes = MeasureSingleReplaceAllocation(small);
        var largeReplaceBytes = MeasureSingleReplaceAllocation(large);
        Assert.That(smallReplaceBytes, Is.LessThan(64 * 1024));
        Assert.That(largeReplaceBytes, Is.LessThan(64 * 1024), "Single-entity mutation allocation must not copy or scan the whole graph.");
        Assert.That(largeReplaceBytes, Is.LessThan(smallReplaceBytes * 4 + 4096), "Single-entity mutation cost must not scale O(total DB size).");

        // Unique lookups on the large snapshot are still exact after the structural rewrite.
        var runtime = large.Runtime;
        var type = runtime.GetNodeType(typeof(UniqueItem));
        Assert.That(large.HasNodeWithUniqueProperty(type.PrimaryLabelId, type.Properties.ByName["name"], GraphValue.From("item-0"), new NodeId(1)), Is.False);
        Assert.That(large.HasNodeWithUniqueProperty(type.PrimaryLabelId, type.Properties.ByName["name"], GraphValue.From("item-0"), new NodeId(2)), Is.True);
        Assert.That(large.HasNodeWithUniqueIndex(type.PrimaryLabelId, 0, [GraphValue.From(0L), GraphValue.From("code-0")], new NodeId(1)), Is.False);
        Assert.That(large.HasNodeWithUniqueIndex(type.PrimaryLabelId, 0, [GraphValue.From(0L), GraphValue.From("code-0")], new NodeId(2)), Is.True);
    }

    private static long MeasureCloneAllocation(GraphSnapshot snapshot, int iterations)
    {
        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++) _ = snapshot.Clone();
        var after = GC.GetAllocatedBytesForCurrentThread();
        return (after - before) / iterations;
    }

    private static long MeasureSingleReplaceAllocation(GraphSnapshot snapshot)
    {
        var runtime = snapshot.Runtime;
        var type = runtime.GetNodeType(typeof(UniqueItem));
        var draft = snapshot.Clone();
        var node = draft.GetNodesWithLabel(type.PrimaryLabelId).First(candidate => candidate.Id == new NodeId(10));
        var updated = new NodeRecord(node.Id, node.VersionLsn + 1, node.LabelIds, new Dictionary<int, GraphValue>
        {
            [type.KeyProperty.Id] = node.Properties[type.KeyProperty.Id],
            [type.Properties.ByName["name"]] = GraphValue.From("updated"),
            [type.Properties.ByName["group"]] = GraphValue.From(3L),
            [type.Properties.ByName["code"]] = GraphValue.From("updated-code")
        }, type.PrimaryLabelId);
        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        draft.ReplaceNode(updated);
        var after = GC.GetAllocatedBytesForCurrentThread();
        return after - before;
    }

    private static GraphSnapshot BuildSnapshot(GraphModel model, int count)
    {
        var runtime = new ModelRuntime(model);
        var type = runtime.GetNodeType(typeof(UniqueItem));
        var snapshot = GraphSnapshot.Empty(runtime);
        for (var i = 0; i < count; i++)
        {
            snapshot.AddNode(new NodeRecord(new NodeId((ulong)i + 1), i + 1, type.StaticLabelIds, new Dictionary<int, GraphValue>
            {
                [type.KeyProperty.Id] = GraphValue.From(Guid.NewGuid()),
                [type.Properties.ByName["name"]] = GraphValue.From("item-" + i.ToString(CultureInfo.InvariantCulture)),
                [type.Properties.ByName["group"]] = GraphValue.From((long)(i % 7)),
                [type.Properties.ByName["code"]] = GraphValue.From("code-" + i.ToString(CultureInfo.InvariantCulture))
            }, type.PrimaryLabelId));
        }

        snapshot.SetVersion(count);
        return snapshot;
    }

    private static GraphModel CreateUniqueModel()
        => new GraphModelBuilder()
            .SchemaMode(SchemaMode.Open)
            .Node<UniqueItem>("UniqueItem", n =>
            {
                n.Id(item => item.Id, "id");
                n.Property(item => item.Name, "name", required: true, unique: true);
                n.Property(item => item.Group, "group");
                n.Property(item => item.Code, "code");
                n.CompositeUnique(item => item.Group, item => item.Code);
                n.Mapper(new UniqueItemMapper());
            })
            .Build();
}

internal sealed class UniqueItem
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? Group { get; set; }
    public string? Code { get; set; }
}

internal sealed class UniqueItemMapper : IGraphEntityMapper<UniqueItem>
{
    public void WriteProperties(UniqueItem entity, IGraphPropertyWriter writer)
    {
        writer.Write("id", GraphValue.From(entity.Id));
        if (entity.Name is not null) writer.Write("name", GraphValue.From(entity.Name));
        if (entity.Group is { } group) writer.Write("group", GraphValue.From((long)group));
        if (entity.Code is not null) writer.Write("code", GraphValue.From(entity.Code));
    }

    public UniqueItem ReadProperties(IGraphPropertyReader reader)
    {
        var item = new UniqueItem();
        if (reader.TryRead("id", out var id)) item.Id = id.AsUuid();
        if (reader.TryRead("name", out var name)) item.Name = name.AsString();
        if (reader.TryRead("group", out var group)) item.Group = (int)group.AsInt64();
        if (reader.TryRead("code", out var code)) item.Code = code.AsString();
        return item;
    }
}
