using BraidDB.Internal;
using BraidDB.Model;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class GraphSnapshotTests
{
    [Test]
    public void SnapshotIndexesKeysLabelsAndAdjacencyAndCloneIsIsolated()
    {
        var runtime = new ModelRuntime(Phase3TestModel.CreateModel());
        var personType = runtime.GetNodeType(typeof(Person));
        var companyType = runtime.GetNodeType(typeof(Company));
        var worksType = runtime.GetRelationshipType(typeof(WorksAt));
        var snapshot = GraphSnapshot.Empty(runtime);

        var aliceId = snapshot.AllocateNodeId();
        var bobId = snapshot.AllocateNodeId();
        var aliceKey = Guid.NewGuid();
        var alice = new NodeRecord(aliceId, 1, [personType.PrimaryLabelId, .. personType.StaticLabelIds], new Dictionary<int, GraphValue>
        {
            [personType.KeyProperty.Id] = GraphValue.From(aliceKey),
            [personType.Properties.ByName["name"]] = GraphValue.From("Alice")
        }, personType.PrimaryLabelId);
        var bobKey = Guid.NewGuid();
        var bob = new NodeRecord(bobId, 1, personType.StaticLabelIds, new Dictionary<int, GraphValue>
        {
            [personType.KeyProperty.Id] = GraphValue.From(bobKey)
        }, personType.PrimaryLabelId);
        snapshot.AddNode(alice);
        snapshot.AddNode(bob);
        snapshot.SetVersion(7);

        Assert.That(snapshot.Version, Is.EqualTo(7));
        Assert.That(snapshot.NodeCount, Is.EqualTo(2));
        Assert.That(snapshot.TryGetNodeIdByKey(personType.PrimaryLabelId, GraphValue.From(aliceKey), out var foundId) && foundId == aliceId, Is.True);
        Assert.That(snapshot.GetNodesWithLabel(personType.PrimaryLabelId).Select(node => node.Id), Is.EqualTo(new[] { aliceId, bobId }));
        var labelArray = snapshot.GetNodesWithLabel(personType.PrimaryLabelId);
        labelArray[0] = bob!;
        Assert.That(snapshot.GetNodesWithLabel(personType.PrimaryLabelId)[0].Id, Is.EqualTo(aliceId));

        var relationshipId = snapshot.AllocateRelationshipId();
        snapshot.AddRelationship(new RelationshipRecord(relationshipId, 1, worksType.TypeId, aliceId, bobId, new Dictionary<int, GraphValue>
        {
            [worksType.Properties.ByName["role"]] = GraphValue.From("Engineer")
        }));
        Assert.That(snapshot.GetRelationshipsOfType(worksType.TypeId).Select(rel => rel.Id), Is.EqualTo(new[] { relationshipId }));
        Assert.That(snapshot.GetOutgoing(aliceId, worksType.TypeId), Is.EqualTo(new[] { relationshipId }));
        Assert.That(snapshot.GetIncoming(bobId, worksType.TypeId), Is.EqualTo(new[] { relationshipId }));

        var clone = snapshot.Clone();
        Assert.That(clone.Version, Is.EqualTo(7));
        clone.SetVersion(8);
        var cloneCarolId = clone.AllocateNodeId();
        Assert.That(cloneCarolId.Value, Is.EqualTo(bobId.Value + 1));
        clone.AddNode(new NodeRecord(cloneCarolId, 2, personType.StaticLabelIds, new Dictionary<int, GraphValue>
        {
            [personType.KeyProperty.Id] = GraphValue.From(Guid.NewGuid())
        }, personType.PrimaryLabelId));
        clone.RemoveRelationship(relationshipId);
        clone.RemoveNode(bobId);

        Assert.That(clone.NodeCount, Is.EqualTo(2));
        Assert.That(clone.RelationshipCount, Is.EqualTo(0));
        Assert.That(snapshot.NodeCount, Is.EqualTo(2));
        Assert.That(snapshot.RelationshipCount, Is.EqualTo(1));
        Assert.That(snapshot.Version, Is.EqualTo(7));
        Assert.That(snapshot.TryGetNodeIdByKey(personType.PrimaryLabelId, GraphValue.From(aliceKey), out _), Is.True);
        Assert.That(snapshot.GetOutgoing(aliceId, worksType.TypeId), Is.EqualTo(new[] { relationshipId }));

        Assert.Throws<InvalidOperationException>(() => snapshot.RemoveNode(aliceId));
        Assert.Throws<InvalidOperationException>(() => snapshot.AddNode(alice));
        Assert.Throws<InvalidOperationException>(() => snapshot.AddRelationship(new RelationshipRecord(snapshot.AllocateRelationshipId(), 1, worksType.TypeId, aliceId, new NodeId(999))));
    }

    [Test]
    public void SnapshotRejectsDuplicateKeysAndMissingRelationshipEndpoints()
    {
        var runtime = new ModelRuntime(Phase3TestModel.CreateModel());
        var companyType = runtime.GetNodeType(typeof(Company));
        var worksType = runtime.GetRelationshipType(typeof(WorksAt));
        var snapshot = GraphSnapshot.Empty(runtime);
        var firstId = snapshot.AllocateNodeId();
        snapshot.AddNode(new NodeRecord(firstId, 1, companyType.StaticLabelIds, new Dictionary<int, GraphValue>
        {
            [companyType.KeyProperty.Id] = GraphValue.From("acme")
        }, companyType.PrimaryLabelId));

        var duplicateId = snapshot.AllocateNodeId();
        Assert.Throws<UniqueConstraintViolationException>(() => snapshot.AddNode(new NodeRecord(duplicateId, 1, companyType.StaticLabelIds, new Dictionary<int, GraphValue>
        {
            [companyType.KeyProperty.Id] = GraphValue.From("acme")
        }, companyType.PrimaryLabelId)));
        Assert.That(snapshot.NodeCount, Is.EqualTo(1));
        Assert.That(snapshot.TryGetNode(duplicateId, out _), Is.False);

        Assert.Throws<InvalidOperationException>(() => snapshot.AddRelationship(new RelationshipRecord(snapshot.AllocateRelationshipId(), 1, worksType.TypeId, firstId, new NodeId(999))));
        Assert.That(snapshot.RelationshipCount, Is.EqualTo(0));
    }
}
