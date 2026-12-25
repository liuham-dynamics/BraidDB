using BraidDB.Mapping;
using BraidDB.Values;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class MappingTests
{
    internal sealed class Person
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int? Age { get; set; }
        public string? DisplayCache { get; set; }
    }

    internal sealed class Knows : IRelationship<Person, Person>
    {
        public int Since { get; set; }
        public string? Note { get; set; }
    }

    internal sealed class Company
    {
        public string Id { get; set; } = string.Empty;
        public List<string> Tags { get; set; } = [];
    }

    internal sealed class CompanyKnows : IRelationship<Person, Company>
    {
    }

    internal sealed class BadKeyNode
    {
        public double Id { get; set; }
    }

    internal sealed class NullableKeyNode
    {
        public long? Id { get; set; }
    }

    internal sealed class UnsupportedPropertyNode
    {
        public Guid Id { get; set; }
        public Dictionary<string, string> Extra { get; set; } = [];
    }

    internal sealed class OtherLabelNode
    {
        public Guid Id { get; set; }
    }

    private static GraphModel BuildBasicModel()
        => new GraphModelBuilder()
            .SchemaMode(SchemaMode.Open)
            .Node<Person>("Person", node =>
            {
                node.Id(p => p.Id, "id");
                node.Property(p => p.Name, "name", required: true, indexed: true);
                node.Property(p => p.Age, "age");
                node.Ignore(p => p.DisplayCache);
                node.AdditionalLabel("Entity");
            })
            .Relationship<Knows, Person, Person>("KNOWS", rel =>
            {
                rel.Property(k => k.Since, "since", indexed: true);
                rel.Property(k => k.Note, "note");
            })
            .Build();

    private static void AssertModelError(Action action, string expectedCode)
    {
        var exception = Assert.Throws<ModelValidationException>(() => action());
        Assert.That(exception!.Code, Is.EqualTo(expectedCode));
    }

    [Test]
    public void BuilderBuildsModelMetadataAndFingerprint()
    {
        var model = BuildBasicModel();

        Assert.That(model.SchemaMode, Is.EqualTo(SchemaMode.Open));
        Assert.That(model.Fingerprint, Has.Length.EqualTo(64));
        Assert.That(model.NodeTypes, Has.Count.EqualTo(1));
        Assert.That(model.NodeTypes[0].Label, Is.EqualTo("Person"));
        Assert.That(model.NodeTypes[0].AdditionalLabels, Is.EqualTo(new[] { "Entity" }));
        Assert.That(model.NodeTypes[0].IdProperty.Name, Is.EqualTo("id"));
        Assert.That(model.NodeTypes[0].IdProperty.IsKey, Is.True);
        Assert.That(model.NodeTypes[0].IdProperty.Required && model.NodeTypes[0].IdProperty.Unique && model.NodeTypes[0].IdProperty.Indexed, Is.True);
        Assert.That(model.NodeTypes[0].Properties.Select(p => p.Name), Is.EqualTo(new[] { "age", "id", "name" }));
        Assert.That(model.RelationshipTypes, Has.Count.EqualTo(1));
        Assert.That(model.RelationshipTypes[0].Type, Is.EqualTo("KNOWS"));
        Assert.That(model.RelationshipTypes[0].SourceClrType, Is.EqualTo(typeof(Person)));
        Assert.That(model.RelationshipTypes[0].TargetClrType, Is.EqualTo(typeof(Person)));
        Assert.That(model.RelationshipTypes[0].IdProperty, Is.Null);
    }

    [Test]
    public void FingerprintIsDeterministicAndSensitiveToSemanticChanges()
    {
        var first = BuildBasicModel();
        var second = new GraphModelBuilder()
            .Node<Person>("Person", node =>
            {
                node.Ignore(p => p.DisplayCache);
                node.AdditionalLabel("Entity");
                node.Property(p => p.Age, "age");
                node.Property(p => p.Name, "name", required: true, indexed: true);
                node.Id(p => p.Id, "id");
            })
            .SchemaMode(SchemaMode.Open)
            .Relationship<Knows, Person, Person>("KNOWS", rel =>
            {
                rel.Property(k => k.Note, "note");
                rel.Property(k => k.Since, "since", indexed: true);
            })
            .Build();

        Assert.That(second.Fingerprint, Is.EqualTo(first.Fingerprint));

        var closed = new GraphModelBuilder()
            .SchemaMode(SchemaMode.Closed)
            .Node<Person>("Person", node => { node.Id(p => p.Id, "id"); node.Property(p => p.Name, "name", required: true, indexed: true); node.Property(p => p.Age, "age"); })
            .Relationship<Knows, Person, Person>("KNOWS", rel => { rel.Property(k => k.Since, "since", indexed: true); rel.Property(k => k.Note, "note"); })
            .Build();
        var renamed = new GraphModelBuilder()
            .Node<Person>("Person", node => { node.Id(p => p.Id, "id"); node.Property(p => p.Name, "fullName", required: true, indexed: true); node.Property(p => p.Age, "age"); })
            .Relationship<Knows, Person, Person>("KNOWS", rel => { rel.Property(k => k.Since, "since", indexed: true); rel.Property(k => k.Note, "note"); })
            .Build();

        Assert.That(closed.Fingerprint, Is.Not.EqualTo(first.Fingerprint));
        Assert.That(renamed.Fingerprint, Is.Not.EqualTo(first.Fingerprint));
        Assert.That(renamed.Fingerprint, Is.Not.EqualTo(closed.Fingerprint));
    }

    [Test]
    public void BuilderValidatesKeyRules()
    {
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => n.Property(p => p.Name)).Build(), "BRAID-MODEL-006");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => { n.Id(p => p.Id); n.Id(p => p.Name); }).Build(), "BRAID-MODEL-003");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => { n.Id(p => p.Id); n.Ignore(p => p.Id); }).Build(), "BRAID-MODEL-004");
        AssertModelError(() => new GraphModelBuilder().Node<NullableKeyNode>("N", n => n.Id(p => p.Id)).Build(), "BRAID-MODEL-017");
        AssertModelError(() => new GraphModelBuilder().Node<BadKeyNode>("N", n => n.Id(p => p.Id)).Build(), "BRAID-MODEL-018");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => n.Id(p => p.Id, " ")).Build(), "BRAID-MODEL-019");
    }

    [Test]
    public void BuilderValidatesPropertyAndLabelRules()
    {
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Age, "id"); }).Build(), "BRAID-MODEL-016");
        AssertModelError(() => new GraphModelBuilder().Node<UnsupportedPropertyNode>("N", n => { n.Id(p => p.Id); n.Property(p => p.Extra); }).Build(), "BRAID-MODEL-014");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => { n.Id(p => p.Id); n.AdditionalLabel("Person"); }).Build(), "BRAID-MODEL-005");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => { n.Id(p => p.Id); n.Property(p => p.Name, "name"); n.Property(p => p.Name, "other"); }).Build(), "BRAID-MODEL-007");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => { n.Id(p => p.Id); n.Property(p => p.Name, "same"); n.Property(p => p.DisplayCache, "same"); }).Build(), "BRAID-MODEL-016");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => n.Id(p => p.Id)).Node<OtherLabelNode>("Person", n => n.Id(p => p.Id)).Build(), "BRAID-MODEL-021");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => n.Id(p => p.Id)).Node<Person>("Person2", n => n.Id(p => p.Id)).Build(), "BRAID-MODEL-020");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => n.Id(p => p.Id)).Node<OtherLabelNode>("Other", n => { n.Id(p => p.Id); n.AdditionalLabel("Person"); }).Build(), "BRAID-MODEL-021");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => { n.Id(p => p.Id); n.Property(p => p.Name, " "); }).Build(), "BRAID-MODEL-019");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => { n.Id(p => p.Id); n.Property(p => p.Name.Trim()); }).Build(), "BRAID-MODEL-002");
    }

    [Test]
    public void BuilderRejectsIndexedListsAndInvalidCompositeIndexes()
    {
        AssertModelError(() => new GraphModelBuilder().Node<Company>("Company", n => { n.Id(c => c.Id); n.Property(c => c.Tags, indexed: true); }).Build(), "BRAID-MODEL-015");
        AssertModelError(() => new GraphModelBuilder().Node<Company>("Company", n => { n.Id(c => c.Id); n.CompositeIndex(c => c.Id, c => c.Id); }).Build(), "BRAID-MODEL-041");
        AssertModelError(() => new GraphModelBuilder().Node<Company>("Company", n => { n.Id(c => c.Id); n.Property(c => c.Tags); n.CompositeIndex(c => c.Id, c => c.Tags); }).Build(), "BRAID-MODEL-043");
        AssertModelError(() => new GraphModelBuilder().Node<Company>("Company", n => { n.Id(c => c.Id); n.Ignore(c => c.Tags); n.CompositeIndex(c => c.Id, c => c.Tags); }).Build(), "BRAID-MODEL-042");
        AssertModelError(() => new GraphModelBuilder().Node<Company>("Company", n => { n.Id(c => c.Id); n.Property(c => c.Tags); n.CompositeIndex(c => c.Id); }).Build(), "BRAID-MODEL-040");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => { n.Id(p => p.Id); n.Property(p => p.Name, indexed: true); n.Property(p => p.Age); n.CompositeIndex(p => p.Name, p => p.Age); n.CompositeIndex(p => p.Name, p => p.Age); }).Build(), "BRAID-MODEL-044");
    }

    [Test]
    public void BuilderBuildsCompositeIndexesAndValidatesRelationshipRules()
    {
        var model = new GraphModelBuilder()
            .Node<Person>("Person", n => { n.Id(p => p.Id); n.Property(p => p.Name); n.Property(p => p.Age); n.CompositeIndex(p => p.Age, p => p.Name); n.CompositeUnique(p => p.Name, p => p.Age); })
            .Relationship<Knows, Person, Person>("KNOWS", r => { r.Property(k => k.Since); r.Property(k => k.Note); r.CompositeIndex(k => k.Since, k => k.Note); })
            .Build();

        Assert.That(model.NodeTypes[0].Indexes, Has.Count.EqualTo(2));
        Assert.That(model.NodeTypes[0].Indexes.Select(i => i.Unique), Is.EqualTo(new[] { false, true }));
        Assert.That(model.RelationshipTypes[0].Indexes, Has.Count.EqualTo(1));

        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => n.Id(p => p.Id)).Relationship<Knows, Person, Person>("KNOWS").Relationship<Knows, Person, Person>("KNOWS").Build(), "BRAID-MODEL-022");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => n.Id(p => p.Id)).Relationship<Knows, Person, Person>("KNOWS").Relationship<CompanyKnows, Person, Company>("WORKS_AT").Build(), "BRAID-MODEL-025");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => n.Id(p => p.Id)).Node<Company>("Company", n => n.Id(c => c.Id)).Relationship<Knows, Person, Person>("KNOWS").Relationship<CompanyKnows, Person, Company>("WORKS_AT").Relationship<CompanyKnows, Person, Company>("WORKS_AT").Build(), "BRAID-MODEL-022");
        AssertModelError(() => new GraphModelBuilder().Node<Person>("Person", n => n.Id(p => p.Id)).Node<Company>("Company", n => n.Id(c => c.Id)).Relationship<Knows, Person, Person>("KNOWS").Relationship<Knows, Person, Person>("KNOWS").Build(), "BRAID-MODEL-022");
    }

    private sealed class PersonMapper : IGraphEntityMapper<Person>
    {
        public void WriteProperties(Person entity, IGraphPropertyWriter writer)
        {
            writer.Write("id", GraphValue.From(entity.Id));
            writer.Write("name", GraphValue.From(entity.Name));
            if (entity.Age is { } age) writer.Write("age", GraphValue.From((long)age));
        }

        public Person ReadProperties(IGraphPropertyReader reader)
        {
            var id = reader.TryRead("id", out var idValue) ? idValue.AsUuid() : Guid.Empty;
            var name = reader.TryRead("name", out var nameValue) ? nameValue.AsString() : string.Empty;
            int? age = reader.TryRead("age", out var ageValue) ? checked((int)ageValue.AsInt64()) : null;
            return new Person { Id = id, Name = name, Age = age };
        }
    }

    private sealed class PropertyBag : IGraphPropertyWriter, IGraphPropertyReader
    {
        private readonly Dictionary<string, GraphValue> _values = new(StringComparer.Ordinal);

        public void Write(string name, GraphValue value) => _values[name] = value;

        public bool TryRead(string name, out GraphValue value) => _values.TryGetValue(name, out value);
    }

    [Test]
    public void MapperAdapterExtractsAndHydratesThroughModel()
    {
        var model = new GraphModelBuilder()
            .Node<Person>("Person", n => { n.Id(p => p.Id, "id"); n.Property(p => p.Name, "name"); n.Property(p => p.Age, "age"); n.Mapper(new PersonMapper()); })
            .Build();
        var mapper = model.GetNodeMapper(typeof(Person));
        Assert.That(mapper, Is.Not.Null);

        var entity = new Person { Id = Guid.NewGuid(), Name = "Alice", Age = 31 };
        var bag = new PropertyBag();
        mapper!.WriteProperties(entity, bag);
        Assert.That(bag.TryRead("name", out var name), Is.True);
        Assert.That(name.AsString(), Is.EqualTo("Alice"));

        var hydrated = (Person)mapper.ReadProperties(bag);
        Assert.That(hydrated.Id, Is.EqualTo(entity.Id));
        Assert.That(hydrated.Name, Is.EqualTo("Alice"));
        Assert.That(hydrated.Age, Is.EqualTo(31));

        var empty = (Person)mapper.ReadProperties(new PropertyBag());
        Assert.That(empty.Id, Is.EqualTo(Guid.Empty));
        Assert.That(empty.Name, Is.EqualTo(string.Empty));
        Assert.That(empty.Age, Is.Null);
        Assert.Throws<GraphMappingException>(() => mapper.WriteProperties(new Knows(), bag));
    }

    [Test]
    public void IgnoredPropertyIsNotMappedButRemainingPropertiesAre()
    {
        var model = BuildBasicModel();
        Assert.That(model.NodeTypes[0].FindProperty("DisplayCache"), Is.Null);
        Assert.That(model.NodeTypes[0].FindPropertyByName("name"), Is.Not.Null);
        Assert.Throws<ModelValidationException>(() => model.GetRequiredNodeType(typeof(Knows)));
        Assert.Throws<ModelValidationException>(() => model.GetRequiredRelationshipType(typeof(Person)));
    }
}
