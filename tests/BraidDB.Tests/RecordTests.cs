using BraidDB.Internal;
using BraidDB.Model;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class RecordTests
{
    private static NodeRecord Node(ulong id, params int[] labels) => new(new NodeId(id), 1, labels);

    private static RelationshipRecord Edge(ulong id, NodeId source, NodeId target, int typeId = 1)
        => new(new RelationshipId(id), 1, typeId, source, target);

    [Test]
    public void NodeRecordsNormalizeLabelsAndPropertiesDefensively()
    {
        var sourceLabels = new List<int> { 3, 1, 3, 2 };
        var sourceProperties = new Dictionary<int, GraphValue> { [10] = GraphValue.From("Alice") };
        var node = new NodeRecord(new NodeId(1), 5, sourceLabels, sourceProperties);
        sourceLabels.Clear();
        sourceProperties[10] = GraphValue.From("mutated");

        Assert.That(node.LabelIds, Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(node.HasLabel(2), Is.True);
        Assert.That(node.HasLabel(4), Is.False);
        Assert.That(node.TryGetProperty(10, out var value) && value.AsString() == "Alice", Is.True);
        Assert.That(node.LabelIds, Is.Not.InstanceOf<int[]>());

        var updated = node.WithAddedLabel(4).WithRemovedLabel(2).WithProperty(11, GraphValue.From(42L));
        Assert.That(updated.LabelIds, Is.EqualTo(new[] { 1, 3, 4 }));
        Assert.That(updated.TryGetProperty(11, out var number) && number.AsInt64() == 42, Is.True);
        Assert.That(node.LabelIds, Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(updated.WithoutProperty(10).TryGetProperty(10, out _), Is.False);
        Assert.That(updated.WithVersion(9).VersionLsn, Is.EqualTo(9));
    }

    [Test]
    public void RecordsRejectInvalidIdentifiersAndReferences()
    {
        Assert.Throws<ArgumentException>(() => new NodeRecord(NodeId.None, 0, [1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NodeRecord(new NodeId(1), -1, [1]));
        Assert.Throws<ArgumentException>(() => new NodeRecord(new NodeId(1), 0, [0]));
        Assert.Throws<ArgumentException>(() => new NodeRecord(new NodeId(1), 0, [1], new Dictionary<int, GraphValue> { [0] = GraphValue.From(1L) }));

        Assert.Throws<ArgumentException>(() => new RelationshipRecord(RelationshipId.None, 0, 1, new NodeId(1), new NodeId(2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelationshipRecord(new RelationshipId(1), 0, 0, new NodeId(1), new NodeId(2)));
        Assert.Throws<ArgumentException>(() => new RelationshipRecord(new RelationshipId(1), 0, 1, NodeId.None, new NodeId(2)));
        Assert.Throws<ArgumentException>(() => new RelationshipRecord(new RelationshipId(1), 0, 1, new NodeId(1), NodeId.None));
    }

    [Test]
    public void GraphDataAllowsParallelEdgesAndSelfLoops()
    {
        var graph = new GraphData();
        graph.AddNode(Node(1, 1));
        graph.AddNode(Node(2, 1));
        graph.AddRelationship(Edge(10, new NodeId(1), new NodeId(2), typeId: 7));
        graph.AddRelationship(Edge(11, new NodeId(1), new NodeId(2), typeId: 7));
        graph.AddRelationship(Edge(12, new NodeId(1), new NodeId(2), typeId: 8));
        graph.AddRelationship(Edge(13, new NodeId(1), new NodeId(1), typeId: 7));

        Assert.That(graph.NodeCount, Is.EqualTo(2));
        Assert.That(graph.RelationshipCount, Is.EqualTo(4));
        Assert.That(graph.GetOutgoing(new NodeId(1)), Is.EqualTo(new RelationshipId[] { new(10), new(11), new(12), new(13) }));
        Assert.That(graph.GetOutgoing(new NodeId(1), typeId: 7), Is.EqualTo(new RelationshipId[] { new(10), new(11), new(13) }));
        Assert.That(graph.GetIncoming(new NodeId(2)), Is.EqualTo(new RelationshipId[] { new(10), new(11), new(12) }));
        Assert.That(graph.GetIncoming(new NodeId(2), typeId: 8), Is.EqualTo(new RelationshipId[] { new(12) }));
        Assert.That(graph.GetIncoming(new NodeId(1)), Is.EqualTo(new RelationshipId[] { new(13) }));
        Assert.That(graph.GetOutgoing(new NodeId(999)), Is.Empty);
    }

    [Test]
    public void GraphDataEnforcesUniqueIdsAndEndpointIntegrity()
    {
        var graph = new GraphData();
        graph.AddNode(Node(1, 1));
        graph.AddNode(Node(2, 1));

        Assert.Throws<InvalidOperationException>(() => graph.AddNode(Node(1, 1)));
        Assert.Throws<InvalidOperationException>(() => graph.AddRelationship(Edge(10, new NodeId(1), new NodeId(999))));
        Assert.Throws<InvalidOperationException>(() => graph.AddRelationship(Edge(10, new NodeId(999), new NodeId(1))));
        graph.AddRelationship(Edge(10, new NodeId(1), new NodeId(2)));
        Assert.Throws<InvalidOperationException>(() => graph.AddRelationship(Edge(10, new NodeId(1), new NodeId(2))));
        Assert.Throws<InvalidOperationException>(() => graph.ReplaceNode(Node(999, 1)));
        Assert.Throws<InvalidOperationException>(() => graph.ReplaceRelationship(Edge(999, new NodeId(1), new NodeId(2))));
    }

    [Test]
    public void GraphDataRestrictAndDetachNodeDeletion()
    {
        var graph = new GraphData();
        graph.AddNode(Node(1, 1));
        graph.AddNode(Node(2, 1));
        graph.AddNode(Node(3, 1));
        graph.AddRelationship(Edge(10, new NodeId(1), new NodeId(2)));
        graph.AddRelationship(Edge(11, new NodeId(2), new NodeId(1)));
        graph.AddRelationship(Edge(12, new NodeId(2), new NodeId(2)));
        graph.AddRelationship(Edge(13, new NodeId(1), new NodeId(3)));

        Assert.Throws<InvalidOperationException>(() => graph.RemoveNode(new NodeId(2)));
        Assert.That(graph.RemoveNode(new NodeId(2), detach: true), Is.True);
        Assert.That(graph.TryGetNode(new NodeId(2), out _), Is.False);
        Assert.That(graph.RelationshipCount, Is.EqualTo(1));
        Assert.That(graph.TryGetRelationship(new RelationshipId(13), out _), Is.True);
        Assert.That(graph.GetOutgoing(new NodeId(1)), Is.EqualTo(new RelationshipId[] { new(13) }));
        Assert.That(graph.RemoveNode(new NodeId(2), detach: true), Is.False);
        Assert.That(graph.RemoveRelationship(new RelationshipId(13)), Is.True);
        Assert.That(graph.RemoveRelationship(new RelationshipId(13)), Is.False);
        Assert.That(graph.RemoveNode(new NodeId(1)), Is.True);
        Assert.That(graph.NodeCount, Is.EqualTo(1));
    }

    [Test]
    public void GraphDataReplaceRelationshipUpdatesAdjacency()
    {
        var graph = new GraphData();
        graph.AddNode(Node(1, 1));
        graph.AddNode(Node(2, 1));
        graph.AddNode(Node(3, 1));
        graph.AddRelationship(Edge(10, new NodeId(1), new NodeId(2), typeId: 5));

        graph.ReplaceRelationship(new RelationshipRecord(new RelationshipId(10), 2, 6, new NodeId(2), new NodeId(3), new Dictionary<int, GraphValue> { [1] = GraphValue.From(9L) }));
        Assert.That(graph.GetOutgoing(new NodeId(1)), Is.Empty);
        Assert.That(graph.GetIncoming(new NodeId(2)), Is.Empty);
        Assert.That(graph.GetOutgoing(new NodeId(2), typeId: 6), Is.EqualTo(new RelationshipId[] { new(10) }));
        Assert.That(graph.GetIncoming(new NodeId(3)), Is.EqualTo(new RelationshipId[] { new(10) }));
        Assert.That(graph.TryGetRelationship(new RelationshipId(10), out var relationship) && relationship!.VersionLsn == 2, Is.True);
    }
}
