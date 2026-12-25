using System.Text;
using BraidDB.Mapping;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class ModelCatalogTests
{
    internal sealed class Item
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int? Age { get; set; }
    }

    internal sealed class ItemOptionalAdd
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int? Age { get; set; }
        public string? Note { get; set; }
    }

    internal sealed class ItemRequiredAdd
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int? Age { get; set; }
        public string Note { get; set; } = string.Empty;
    }

    internal sealed class ItemUniqueAdd
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int? Age { get; set; }
        public string? Code { get; set; }
    }

    internal sealed class ItemRemoved
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    internal sealed class ItemTypeChanged
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public double? Age { get; set; }
    }

    internal sealed class ItemKeyChanged
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int? Age { get; set; }
    }

    internal sealed class Other
    {
        public Guid Id { get; set; }
    }

    internal sealed class Third
    {
        public Guid Id { get; set; }
    }

    internal sealed class RelToOther : IRelationship<Item, Other>
    {
        public int Since { get; set; }
    }

    internal sealed class RelToThird : IRelationship<Item, Third>
    {
        public int Since { get; set; }
    }

    internal sealed class RelWithOptional : IRelationship<Item, Other>
    {
        public int Since { get; set; }
        public string? Note { get; set; }
    }

    internal sealed class RelWithRequired : IRelationship<Item, Other>
    {
        public int Since { get; set; }
        public string Note { get; set; } = string.Empty;
    }

    private static GraphModel BuildBaseModel(SchemaMode mode = SchemaMode.Open, Action<NodeTypeBuilder<Item>>? node = null, Action<RelationshipTypeBuilder<RelToOther>>? rel = null)
    {
        var builder = new GraphModelBuilder().SchemaMode(mode);
        builder.Node<Item>("Item", n =>
        {
            n.Id(p => p.Id, "id");
            n.Property(p => p.Name, "name", required: true, indexed: true);
            n.Property(p => p.Age, "age");
            node?.Invoke(n);
        });
        builder.Node<Other>("Other", n => n.Id(p => p.Id, "id"));
        builder.Relationship<RelToOther, Item, Other>("LINKS", r =>
        {
            r.Property(p => p.Since, "since", indexed: true);
            rel?.Invoke(r);
        });
        return builder.Build();
    }

    private static GraphModel BuildNodeBaseModel(SchemaMode mode = SchemaMode.Open, Action<NodeTypeBuilder<Item>>? node = null, bool includeThird = false)
    {
        var builder = new GraphModelBuilder().SchemaMode(mode);
        builder.Node<Item>("Item", n =>
        {
            n.Id(p => p.Id, "id");
            n.Property(p => p.Name, "name", required: true, indexed: true);
            n.Property(p => p.Age, "age");
            node?.Invoke(n);
        });
        builder.Node<Other>("Other", n => n.Id(p => p.Id, "id"));
        if (includeThird) builder.Node<Third>("Third", n => n.Id(p => p.Id, "id"));
        return builder.Build();
    }

    private static GraphModel BuildVariant(string kind)
    {
        switch (kind)
        {
            case "optional":
                return new GraphModelBuilder()
                    .Node<ItemOptionalAdd>("Item", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name", required: true, indexed: true); n.Property(p => p.Age, "age"); n.Property(p => p.Note, "note"); })
                    .Node<Other>("Other", n => n.Id(p => p.Id, "id"))
                    .Build();
            case "additional-label":
                return BuildNodeBaseModel(node: n => n.AdditionalLabel("Tagged"));
            case "composite-index":
                return BuildNodeBaseModel(node: n => n.CompositeIndex(p => p.Age, p => p.Name));
            case "new-node":
                return BuildNodeBaseModel(includeThird: true);
            case "closed":
                return BuildNodeBaseModel(SchemaMode.Closed);
            case "composite-unique":
                return BuildNodeBaseModel(node: n => n.CompositeUnique(p => p.Age, p => p.Name));
            case "required":
                return new GraphModelBuilder()
                    .Node<ItemRequiredAdd>("Item", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name", required: true, indexed: true); n.Property(p => p.Age, "age"); n.Property(p => p.Note, "note", required: true); })
                    .Node<Other>("Other", n => n.Id(p => p.Id, "id"))
                    .Build();
            case "unique":
                return new GraphModelBuilder()
                    .Node<ItemUniqueAdd>("Item", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name", required: true, indexed: true); n.Property(p => p.Age, "age"); n.Property(p => p.Code, "code", unique: true); })
                    .Node<Other>("Other", n => n.Id(p => p.Id, "id"))
                    .Build();
            case "removed":
                return new GraphModelBuilder()
                    .Node<ItemRemoved>("Item", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name", required: true, indexed: true); })
                    .Node<Other>("Other", n => n.Id(p => p.Id, "id"))
                    .Build();
            case "type-changed":
                return new GraphModelBuilder()
                    .Node<ItemTypeChanged>("Item", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name", required: true, indexed: true); n.Property(p => p.Age, "age"); })
                    .Node<Other>("Other", n => n.Id(p => p.Id, "id"))
                    .Build();
            case "key-changed":
                return new GraphModelBuilder()
                    .Node<ItemKeyChanged>("Item", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name", required: true, indexed: true); n.Property(p => p.Age, "age"); })
                    .Node<Other>("Other", n => n.Id(p => p.Id, "id"))
                    .Build();
            case "endpoint-changed":
                return new GraphModelBuilder()
                    .Node<Item>("Item", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name", required: true, indexed: true); n.Property(p => p.Age, "age"); })
                    .Node<Other>("Other", n => n.Id(p => p.Id, "id"))
                    .Node<Third>("Third", n => n.Id(p => p.Id, "id"))
                    .Relationship<RelToThird, Item, Third>("LINKS", r => r.Property(p => p.Since, "since", indexed: true))
                    .Build();
            case "rel-optional":
                return new GraphModelBuilder()
                    .Node<Item>("Item", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name", required: true, indexed: true); n.Property(p => p.Age, "age"); })
                    .Node<Other>("Other", n => n.Id(p => p.Id, "id"))
                    .Relationship<RelWithOptional, Item, Other>("LINKS", r => { r.Property(p => p.Since, "since", indexed: true); r.Property(p => p.Note, "note"); })
                    .Build();
            case "rel-required":
                return new GraphModelBuilder()
                    .Node<Item>("Item", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name", required: true, indexed: true); n.Property(p => p.Age, "age"); })
                    .Node<Other>("Other", n => n.Id(p => p.Id, "id"))
                    .Relationship<RelWithRequired, Item, Other>("LINKS", r => { r.Property(p => p.Since, "since", indexed: true); r.Property(p => p.Note, "note", required: true); })
                    .Build();
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }
    [Test]
    public void CatalogRoundTripsWithStableFingerprint()
    {
        var model = BuildBaseModel();
        var catalog = ModelCatalog.FromModel(model);
        var bytes = catalog.ToBytes();
        var restored = ModelCatalog.FromBytes(bytes);

        Assert.That(restored.SchemaMode, Is.EqualTo(model.SchemaMode));
        Assert.That(restored.Fingerprint, Is.EqualTo(model.Fingerprint));
        Assert.That(restored.ComputeFingerprint(), Is.EqualTo(model.Fingerprint));
        Assert.That(restored.NodeTypes, Has.Count.EqualTo(2));
        Assert.That(restored.RelationshipTypes, Has.Count.EqualTo(1));
        Assert.That(restored.NodeTypes[1].Label, Is.EqualTo("Other"));
        Assert.That(restored.RelationshipTypes[0].SourceLabel, Is.EqualTo("Item"));
        Assert.That(restored.RelationshipTypes[0].TargetLabel, Is.EqualTo("Other"));
        Assert.That(restored.NodeTypes[0].Properties.Select(p => p.Name), Is.EqualTo(new[] { "age", "id", "name" }));
        Assert.That(Encoding.UTF8.GetString(bytes), Does.Not.Contain("ItemOptionalAdd"));
        Assert.That(ModelCatalog.FromBytes(bytes).ToBytes(), Is.EqualTo(bytes));
    }

    [Test]
    public void CatalogSerializationRejectsTamperingTruncationAndJunk()
    {
        var bytes = ModelCatalog.FromModel(BuildBaseModel()).ToBytes();

        var tampered = bytes.ToArray();
        tampered[tampered.Length / 2] ^= 0x40;
        Assert.Throws<InvalidDataException>(() => ModelCatalog.FromBytes(tampered));
        Assert.Throws<InvalidDataException>(() => ModelCatalog.FromBytes(bytes.AsSpan(0, bytes.Length - 1)));
        Assert.Throws<InvalidDataException>(() => ModelCatalog.FromBytes([]));
        Assert.Throws<InvalidDataException>(() => ModelCatalog.FromBytes(new byte[bytes.Length + 1]));
        var magic = bytes.ToArray();
        magic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => ModelCatalog.FromBytes(magic));
    }

    [Test]
    public void IdenticalModelsAreCompatible()
    {
        var result = ModelCompatibilityValidator.Evaluate(BuildBaseModel(), BuildBaseModel());

        Assert.That(result.IsCompatible, Is.True);
        Assert.That(result.CompatibleChanges, Is.Empty);
        Assert.That(result.IncompatibleChanges, Is.Empty);
        ModelCompatibilityValidator.EnsureCompatible(BuildBaseModel(), BuildBaseModel());
    }

    [TestCase("optional", true)]
    [TestCase("additional-label", true)]
    [TestCase("composite-index", true)]
    [TestCase("new-node", true)]
    [TestCase("rel-optional", true)]
    [TestCase("closed", false)]
    [TestCase("composite-unique", false)]
    [TestCase("required", false)]
    [TestCase("unique", false)]
    [TestCase("removed", false)]
    [TestCase("type-changed", false)]
    [TestCase("key-changed", false)]
    [TestCase("endpoint-changed", false)]
    [TestCase("rel-required", false)]
    public void CompatibilityMatrix(string kind, bool expectedCompatible)
    {
        var relationshipCase = kind.StartsWith("rel-", StringComparison.Ordinal) || kind == "endpoint-changed";
        var existing = relationshipCase ? BuildBaseModel() : BuildNodeBaseModel();
        var candidate = BuildVariant(kind);
        var result = ModelCompatibilityValidator.Evaluate(existing, candidate);

        Assert.That(result.IsCompatible, Is.EqualTo(expectedCompatible), string.Join(" | ", result.IncompatibleChanges));
        if (expectedCompatible)
        {
            Assert.That(result.CompatibleChanges, Is.Not.Empty);
        }
        else
        {
            Assert.That(result.IncompatibleChanges, Is.Not.Empty);
            var exception = Assert.Throws<ModelMismatchException>(() => ModelCompatibilityValidator.EnsureCompatible(existing, candidate));
            Assert.That(exception!.Code, Is.EqualTo("BRAID-MODEL-031"));
            Assert.That(exception.Differences, Is.EqualTo(result.IncompatibleChanges));
            Assert.That(exception.Message, Does.Contain(result.IncompatibleChanges[0]));
        }
    }

    [Test]
    public void ClosedModelCannotReopenAsOpen()
    {
        var existing = BuildBaseModel(SchemaMode.Closed);
        var candidate = BuildBaseModel(SchemaMode.Open);
        var result = ModelCompatibilityValidator.Evaluate(existing, candidate);

        Assert.That(result.IsCompatible, Is.True);
        Assert.That(result.CompatibleChanges.Single(), Does.Contain("Closed to Open"));
        Assert.That(ModelCompatibilityValidator.Evaluate(BuildBaseModel(SchemaMode.Open), BuildBaseModel(SchemaMode.Closed)).IsCompatible, Is.False);
    }

    [Test]
    public void RemovedLabelConstraintAndModelMismatchShapes()
    {
        var existingWithLabel = BuildBaseModel(node: n => n.AdditionalLabel("Tagged"));
        var candidateWithoutLabel = BuildBaseModel();
        var result = ModelCompatibilityValidator.Evaluate(existingWithLabel, candidateWithoutLabel);
        Assert.That(result.IsCompatible, Is.False);
        Assert.That(result.IncompatibleChanges.Single(), Does.Contain("Tagged"));

        var exception = new ModelMismatchException("custom message");
        Assert.That(exception.Code, Is.EqualTo("BRAID-MODEL-030"));
        Assert.That(exception.Message, Is.EqualTo("custom message"));
        Assert.That(exception.Differences, Is.Empty);
        Assert.Throws<ArgumentException>(() => new ModelMismatchException(" ", "message"));
    }
}
