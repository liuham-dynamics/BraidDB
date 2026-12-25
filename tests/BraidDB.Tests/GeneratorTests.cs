using System.Collections;
using System.Reflection;
using BraidDB.Mapping;
using BraidDB.Mapping.Generator;
using BraidDB.Tests.Infrastructure;
using BraidDB.Values;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using GeneratorRunResult = BraidDB.Tests.Infrastructure.GeneratorRunResult;

namespace BraidDB.Tests;

public sealed class GeneratorTests
{
    private const string ModelSource = """
        using System;
        using System.Collections.Generic;
        using BraidDB;

        public enum Status { Pending = 0, Active = 1 }

        [Flags]
        public enum Permissions
        {
            None = 0,
            Read = 1,
            Write = 2,
            ReadWrite = Read | Write,
            Admin = 4
        }

        [GraphNode("Person", AdditionalLabels = new string[] { "Entity" })]
        public sealed class Person
        {
            [GraphId]
            [GraphProperty("id")]
            public Guid Id { get; init; }

            [GraphProperty("name", Required = true, Indexed = true)]
            public string Name { get; init; } = "";

            [GraphProperty("age")]
            public int? Age { get; init; }

            [GraphProperty("score")]
            public double Score { get; init; }

            [GraphProperty("balance")]
            public decimal Balance { get; init; }

            [GraphProperty("status")]
            public Status Status { get; init; }

            [GraphProperty("permissions")]
            public Permissions Permissions { get; init; }

            [GraphProperty("tags")]
            public List<string> Tags { get; init; } = new();

            [GraphProperty("data")]
            public byte[] Data { get; init; } = Array.Empty<byte>();

            [GraphProperty("memory")]
            public ReadOnlyMemory<byte> Memory { get; init; }

            [GraphProperty("when")]
            public DateTime When { get; init; }

            [GraphProperty("whenUtc")]
            public DateTime WhenUtc { get; init; }

            [GraphProperty("offset")]
            public DateTimeOffset Offset { get; init; }

            [GraphProperty("day")]
            public DateOnly Day { get; init; }

            [GraphProperty("time")]
            public TimeOnly Time { get; init; }

            [GraphProperty("duration")]
            public TimeSpan Duration { get; init; }

            [GraphProperty("flagList")]
            public List<Permissions> FlagList { get; init; } = new();

            public string Computed => Name;
        }

        [GraphRelationship("KNOWS")]
        public sealed class Knows : IRelationship<Person, Person>
        {
            [GraphProperty("since")]
            public int? Since { get; init; }

            [GraphProperty("note")]
            public string? Note { get; init; }
        }

        [GraphNode]
        public sealed record Company([property: GraphId] Guid Id, string Name, [property: GraphProperty("size")] long? Size);

        public sealed class NonMapped { public int Ignored { get; set; } }
        """;

    private sealed class TestPropertyBag : IGraphPropertyWriter, IGraphPropertyReader
    {
        public Dictionary<string, GraphValue> Values { get; } = new(StringComparer.Ordinal);

        public void Write(string name, GraphValue value) => Values[name] = value;

        public bool TryRead(string name, out GraphValue value) => Values.TryGetValue(name, out value);
    }

    private static (GraphModel Model, Assembly Assembly) BuildModelAndAssembly(GeneratorRunResult run)
    {
        var assembly = GeneratorTestHarness.EmitAssembly(run.OutputCompilation);
        var generated = assembly.GetType("BraidDB.Generated.GeneratedGraphModel", throwOnError: true)!;
        var build = generated.GetMethod("Build", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        return ((GraphModel)build.Invoke(null, null)!, assembly);
    }

    private static object GetProperty(object instance, string name)
        => instance.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!.GetValue(instance)!;

    private static void SetProperty(object instance, string name, object? value)
        => instance.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!.SetValue(instance, value);

    [Test]
    public void GeneratorEmitsModelAndMappersThatRoundTripAllSupportedShapes()
    {
        var run = GeneratorTestHarness.RunIncremental(new BraidModelGenerator(), ModelSource);

        Assert.That(run.GeneratedSources, Has.Count.EqualTo(1));
        Assert.That(run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(run.GeneratorDiagnostics.Count(d => d.Id == "BRAIDGEN006" && d.Severity == DiagnosticSeverity.Warning), Is.EqualTo(1));
        var compileErrors = run.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.That(compileErrors, Is.Empty);

        var (model, dynamicAssembly) = BuildModelAndAssembly(run);

        Assert.That(model.SchemaMode, Is.EqualTo(SchemaMode.Open));
        Assert.That(model.NodeTypes.Select(type => type.Label), Is.EqualTo(new[] { "Company", "Person" }));
        Assert.That(model.NodeTypes.Single(type => type.Label == "Person").AdditionalLabels, Is.EqualTo(new[] { "Entity" }));
        Assert.That(model.RelationshipTypes.Select(type => type.Type), Is.EqualTo(new[] { "KNOWS" }));
        Assert.That(model.Fingerprint, Has.Length.EqualTo(64));

        var personType = dynamicAssembly.GetType("Person", throwOnError: true)!;
        var statusType = dynamicAssembly.GetType("Status", throwOnError: true)!;
        var permissionsType = dynamicAssembly.GetType("Permissions", throwOnError: true)!;
        var person = Activator.CreateInstance(personType)!;
        var id = Guid.NewGuid();
        SetProperty(person, "Id", id);
        SetProperty(person, "Name", "Alice");
        SetProperty(person, "Age", 31);
        SetProperty(person, "Score", 1.5d);
        SetProperty(person, "Balance", 12.34m);
        SetProperty(person, "Status", Enum.Parse(statusType, "Active"));
        SetProperty(person, "Permissions", Enum.ToObject(permissionsType, 1 | 4));
        var tagsProperty = personType.GetProperty("Tags")!;
        var tags = (IList)Activator.CreateInstance(tagsProperty.PropertyType)!;
        tags.Add("a");
        tags.Add("b");
        SetProperty(person, "Tags", tags);
        SetProperty(person, "Data", new byte[] { 1, 2 });
        SetProperty(person, "Memory", new ReadOnlyMemory<byte>(new byte[] { 3, 4 }));
        SetProperty(person, "When", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified));
        SetProperty(person, "WhenUtc", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        SetProperty(person, "Offset", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)));
        SetProperty(person, "Day", new DateOnly(2026, 1, 2));
        SetProperty(person, "Time", new TimeOnly(3, 4, 5, 6));
        SetProperty(person, "Duration", TimeSpan.FromMinutes(90));
        var flagListProperty = personType.GetProperty("FlagList")!;
        var flagList = (IList)Activator.CreateInstance(flagListProperty.PropertyType)!;
        flagList.Add(Enum.Parse(permissionsType, "Read"));
        flagList.Add(Enum.Parse(permissionsType, "Write"));
        SetProperty(person, "FlagList", flagList);

        var mapper = model.GetNodeMapper(personType);
        Assert.That(mapper, Is.Not.Null);
        var bag = new TestPropertyBag();
        mapper!.WriteProperties(person, bag);

        Assert.That(bag.Values["id"].AsUuid(), Is.EqualTo(id));
        Assert.That(bag.Values["name"].AsString(), Is.EqualTo("Alice"));
        Assert.That(bag.Values["age"].AsInt64(), Is.EqualTo(31));
        Assert.That(bag.Values["score"].AsDouble(), Is.EqualTo(1.5d));
        Assert.That(bag.Values["balance"].AsDecimal(), Is.EqualTo(12.34m));
        Assert.That(bag.Values["status"].AsString(), Is.EqualTo("Active"));
        Assert.That(bag.Values["permissions"].AsString(), Is.EqualTo("Read, Admin"));
        Assert.That(bag.Values["tags"].AsList().Select(v => v.AsString()), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(bag.Values["data"].AsBytes().ToArray(), Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(bag.Values["memory"].AsBytes().ToArray(), Is.EqualTo(new byte[] { 3, 4 }));
        Assert.That(bag.Values["when"].Kind, Is.EqualTo(GraphValueKind.LocalDateTime));
        Assert.That(bag.Values["whenUtc"].Kind, Is.EqualTo(GraphValueKind.ZonedDateTime));
        Assert.That(bag.Values["whenUtc"].AsZonedDateTime().Offset, Is.EqualTo(TimeSpan.Zero));
        Assert.That(bag.Values["offset"].AsZonedDateTime().Offset, Is.EqualTo(TimeSpan.FromHours(2)));
        Assert.That(bag.Values["day"].AsDate(), Is.EqualTo(new DateOnly(2026, 1, 2)));
        Assert.That(bag.Values["time"].AsLocalTime(), Is.EqualTo(new TimeOnly(3, 4, 5, 6)));
        Assert.That(bag.Values["duration"].AsDuration(), Is.EqualTo(TimeSpan.FromMinutes(90)));
        Assert.That(bag.Values["flagList"].AsList().Select(v => v.AsString()), Is.EqualTo(new[] { "Read", "Write" }));

        var hydrated = mapper.ReadProperties(bag);
        Assert.That(GetProperty(hydrated, "Id"), Is.EqualTo(id));
        Assert.That(GetProperty(hydrated, "Name"), Is.EqualTo("Alice"));
        Assert.That(GetProperty(hydrated, "Age"), Is.EqualTo(31));
        Assert.That(GetProperty(hydrated, "Score"), Is.EqualTo(1.5d));
        Assert.That(GetProperty(hydrated, "Balance"), Is.EqualTo(12.34m));
        Assert.That(GetProperty(hydrated, "Status"), Is.EqualTo(Enum.Parse(statusType, "Active")));
        Assert.That(GetProperty(hydrated, "Permissions"), Is.EqualTo(Enum.ToObject(permissionsType, 1 | 4)));
        Assert.That(((IList)GetProperty(hydrated, "Tags")).Cast<string>(), Is.EqualTo(new[] { "a", "b" }));
        Assert.That((byte[])GetProperty(hydrated, "Data"), Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(((ReadOnlyMemory<byte>)GetProperty(hydrated, "Memory")).ToArray(), Is.EqualTo(new byte[] { 3, 4 }));
        Assert.That(GetProperty(hydrated, "When"), Is.EqualTo(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified)));
        Assert.That(GetProperty(hydrated, "WhenUtc"), Is.EqualTo(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)));
        Assert.That(GetProperty(hydrated, "Offset"), Is.EqualTo(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))));
        Assert.That(GetProperty(hydrated, "Day"), Is.EqualTo(new DateOnly(2026, 1, 2)));
        Assert.That(GetProperty(hydrated, "Time"), Is.EqualTo(new TimeOnly(3, 4, 5, 6)));
        Assert.That(GetProperty(hydrated, "Duration"), Is.EqualTo(TimeSpan.FromMinutes(90)));
        Assert.That(((IList)GetProperty(hydrated, "FlagList")).Cast<object>().Select(v => v.ToString()), Is.EqualTo(new[] { "Read", "Write" }));

        var absent = mapper.ReadProperties(new TestPropertyBag());
        Assert.That(GetProperty(absent, "Id"), Is.EqualTo(Guid.Empty));
        Assert.That(GetProperty(absent, "Name"), Is.Null);
        Assert.That(GetProperty(absent, "Age"), Is.Null);
        Assert.That(GetProperty(absent, "Tags"), Is.Null);
        Assert.That(GetProperty(absent, "Status"), Is.EqualTo(Enum.Parse(statusType, "Pending")));

        var knowsType = dynamicAssembly.GetType("Knows", throwOnError: true)!;
        var knows = Activator.CreateInstance(knowsType)!;
        SetProperty(knows, "Since", 2020);
        SetProperty(knows, "Note", "college");
        var relationshipMapper = model.GetRelationshipMapper(knowsType);
        Assert.That(relationshipMapper, Is.Not.Null);
        var edgeBag = new TestPropertyBag();
        relationshipMapper!.WriteProperties(knows, edgeBag);
        Assert.That(edgeBag.Values["since"].AsInt64(), Is.EqualTo(2020));
        Assert.That(edgeBag.Values["note"].AsString(), Is.EqualTo("college"));
        var hydratedEdge = relationshipMapper.ReadProperties(edgeBag);
        Assert.That(GetProperty(hydratedEdge, "Since"), Is.EqualTo(2020));
        Assert.That(GetProperty(hydratedEdge, "Note"), Is.EqualTo("college"));
        var absentEdge = relationshipMapper.ReadProperties(new TestPropertyBag());
        Assert.That(GetProperty(absentEdge, "Since"), Is.Null);
        Assert.That(GetProperty(absentEdge, "Note"), Is.Null);

        var companyType = dynamicAssembly.GetType("Company", throwOnError: true)!;
        var companyId = Guid.NewGuid();
        var company = Activator.CreateInstance(companyType, companyId, "Acme", 5L)!;
        var companyMapper = model.GetNodeMapper(companyType);
        Assert.That(companyMapper, Is.Not.Null);
        var companyBag = new TestPropertyBag();
        companyMapper!.WriteProperties(company, companyBag);
        Assert.That(companyBag.Values["Id"].AsUuid(), Is.EqualTo(companyId));
        Assert.That(companyBag.Values["Name"].AsString(), Is.EqualTo("Acme"));
        Assert.That(companyBag.Values["size"].AsInt64(), Is.EqualTo(5));
        var hydratedCompany = companyMapper.ReadProperties(companyBag);
        Assert.That(GetProperty(hydratedCompany, "Id"), Is.EqualTo(companyId));
        Assert.That(GetProperty(hydratedCompany, "Name"), Is.EqualTo("Acme"));
        Assert.That(GetProperty(hydratedCompany, "Size"), Is.EqualTo(5L));
    }

    [Test]
    public void GeneratedMapperRejectsInvalidValuesAndHandlesFlagsAliases()
    {
        const string source = """
            using System;
            using BraidDB;

            public enum Status { Pending = 0, Active = 1 }

            [Flags]
            public enum Bits { None = 0, A = 1, B = 2, AB = 3, C = 4 }

            [GraphNode("Node")]
            public sealed class Node
            {
                [GraphId] public Guid Id { get; init; }
                [GraphProperty("status")] public Status Status { get; init; }
                [GraphProperty("bits")] public Bits Bits { get; init; }
                [GraphProperty("when")] public DateTime When { get; init; }
                [GraphProperty("big")] public ulong Big { get; init; }
            }
            """;

        var run = GeneratorTestHarness.RunIncremental(new BraidModelGenerator(), source);
        Assert.That(run.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var (model, assembly) = BuildModelAndAssembly(run);
        var nodeType = assembly.GetType("Node", throwOnError: true)!;
        var statusType = assembly.GetType("Status", throwOnError: true)!;
        var bitsType = assembly.GetType("Bits", throwOnError: true)!;
        var mapper = model.GetNodeMapper(nodeType)!;

        var node = Activator.CreateInstance(nodeType)!;
        SetProperty(node, "Id", Guid.NewGuid());
        SetProperty(node, "Status", Enum.ToObject(statusType, 99));
        var undefined = Assert.Throws<GraphMappingException>(() => mapper.WriteProperties(node, new TestPropertyBag()));
        Assert.That(undefined!.Code, Is.EqualTo("BRAID-MAP-030"));

        SetProperty(node, "Status", Enum.Parse(statusType, "Active"));
        SetProperty(node, "Bits", Enum.Parse(bitsType, "AB"));
        var definedBag = new TestPropertyBag();
        mapper.WriteProperties(node, definedBag);
        Assert.That(definedBag.Values["bits"].AsString(), Is.EqualTo("AB"));

        SetProperty(node, "Bits", Enum.ToObject(bitsType, 5));
        var combinedBag = new TestPropertyBag();
        mapper.WriteProperties(node, combinedBag);
        Assert.That(combinedBag.Values["bits"].AsString(), Is.EqualTo("A, C"));
        Assert.That(GetProperty(mapper.ReadProperties(combinedBag), "Bits"), Is.EqualTo(Enum.ToObject(bitsType, 5)));

        SetProperty(node, "When", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local));
        var local = Assert.Throws<GraphMappingException>(() => mapper.WriteProperties(node, new TestPropertyBag()));
        Assert.That(local!.Code, Is.EqualTo("BRAID-MAP-012"));

        SetProperty(node, "When", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        SetProperty(node, "Big", ulong.MaxValue);
        var overflow = Assert.Throws<GraphMappingException>(() => mapper.WriteProperties(node, new TestPropertyBag()));
        Assert.That(overflow!.Code, Is.EqualTo("BRAID-MAP-013"));

        var badStatusBag = new TestPropertyBag();
        badStatusBag.Write("status", GraphValue.From("SecretEnumValue"));
        var parse = Assert.Throws<GraphMappingException>(() => mapper.ReadProperties(badStatusBag));
        Assert.That(parse!.Code, Is.EqualTo("BRAID-MAP-031"));
        Assert.That(parse.Message, Does.Not.Contain("SecretEnumValue"));

        var badKindBag = new TestPropertyBag();
        badKindBag.Write("big", GraphValue.From("not-a-number"));
        var mismatch = Assert.Throws<GraphMappingException>(() => mapper.ReadProperties(badKindBag));
        Assert.That(mismatch!.Code, Is.EqualTo("BRAID-MAP-022"));
    }

    [Test]
    public void GeneratedMapperHandlesEveryPrimitiveClrTypeNullableAbsenceAndInvariantCulture()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using BraidDB;

            public enum Mode { Off = 0, On = 1 }

            [GraphNode("All")]
            public sealed class All
            {
                [GraphId] [GraphProperty("id")] public long Id { get; init; }
                [GraphProperty("bool")] public bool Bool { get; init; }
                [GraphProperty("sbyte")] public sbyte SByte { get; init; }
                [GraphProperty("byte")] public byte Byte { get; init; }
                [GraphProperty("short")] public short Short { get; init; }
                [GraphProperty("ushort")] public ushort UShort { get; init; }
                [GraphProperty("int")] public int Int { get; init; }
                [GraphProperty("uint")] public uint UInt { get; init; }
                [GraphProperty("long")] public long Long { get; init; }
                [GraphProperty("ulong")] public ulong ULong { get; init; }
                [GraphProperty("float")] public float Float { get; init; }
                [GraphProperty("double")] public double Double { get; init; }
                [GraphProperty("decimal")] public decimal Decimal { get; init; }
                [GraphProperty("string")] public string Text { get; init; } = "";
                [GraphProperty("guid")] public Guid Guid { get; init; }
                [GraphProperty("date")] public DateOnly Date { get; init; }
                [GraphProperty("time")] public TimeOnly Time { get; init; }
                [GraphProperty("dateTime")] public DateTime DateTime { get; init; }
                [GraphProperty("dateTimeOffset")] public DateTimeOffset DateTimeOffset { get; init; }
                [GraphProperty("duration")] public TimeSpan Duration { get; init; }
                [GraphProperty("bytes")] public byte[] Bytes { get; init; } = Array.Empty<byte>();
                [GraphProperty("memory")] public ReadOnlyMemory<byte> Memory { get; init; }
                [GraphProperty("strings")] public string[] Strings { get; init; } = Array.Empty<string>();
                [GraphProperty("ints")] public List<int> Ints { get; init; } = new();
                [GraphProperty("longs")] public IReadOnlyList<long> Longs { get; init; } = Array.Empty<long>();
                [GraphProperty("mode")] public Mode Mode { get; init; }
                [GraphProperty("nullableMode")] public Mode? NullableMode { get; init; }
                [GraphProperty("nullableInt")] public int? NullableInt { get; init; }
                [GraphProperty("nullableTags")] public List<string>? NullableTags { get; init; }
                [GraphProperty("optionalText")] public string? OptionalText { get; init; }
            }

            [GraphRelationship("LINK")]
            public sealed class Link : IRelationship<All, All> { }
            """;

        var run = GeneratorTestHarness.RunIncremental(new BraidModelGenerator(), source);
        Assert.That(run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(run.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var (model, assembly) = BuildModelAndAssembly(run);
        var type = assembly.GetType("All", throwOnError: true)!;
        var modeType = assembly.GetType("Mode", throwOnError: true)!;
        var entity = Activator.CreateInstance(type)!;
        var guid = Guid.NewGuid();
        SetProperty(entity, "Id", 9_000_000_000L);
        SetProperty(entity, "Bool", true);
        SetProperty(entity, "SByte", (sbyte)-5);
        SetProperty(entity, "Byte", (byte)200);
        SetProperty(entity, "Short", (short)-300);
        SetProperty(entity, "UShort", (ushort)40_000);
        SetProperty(entity, "Int", -50_000);
        SetProperty(entity, "UInt", 3_000_000_000u);
        SetProperty(entity, "Long", -9_000_000_000L);
        SetProperty(entity, "ULong", 9_000_000_000UL);
        SetProperty(entity, "Float", 1.25f);
        SetProperty(entity, "Double", -2.5d);
        SetProperty(entity, "Decimal", 1234.56m);
        SetProperty(entity, "Text", "hello");
        SetProperty(entity, "Guid", guid);
        SetProperty(entity, "Date", new DateOnly(2026, 2, 3));
        SetProperty(entity, "Time", new TimeOnly(4, 5, 6, 7));
        SetProperty(entity, "DateTime", new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Unspecified));
        SetProperty(entity, "DateTimeOffset", new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.FromMinutes(-90)));
        SetProperty(entity, "Duration", TimeSpan.FromTicks(123456));
        SetProperty(entity, "Bytes", new byte[] { 9, 8, 7 });
        SetProperty(entity, "Memory", new ReadOnlyMemory<byte>(new byte[] { 6, 5 }));
        SetProperty(entity, "Strings", new[] { "x", "y" });
        var ints = (IList)Activator.CreateInstance(type.GetProperty("Ints")!.PropertyType)!;
        ints.Add(1);
        ints.Add(2);
        SetProperty(entity, "Ints", ints);
        SetProperty(entity, "Longs", new long[] { 3, 4 });
        SetProperty(entity, "Mode", Enum.Parse(modeType, "On"));
        SetProperty(entity, "NullableMode", Enum.Parse(modeType, "On"));
        SetProperty(entity, "NullableInt", 42);
        var nullableTags = (IList)Activator.CreateInstance(type.GetProperty("NullableTags")!.PropertyType)!;
        nullableTags.Add("tag");
        SetProperty(entity, "NullableTags", nullableTags);
        SetProperty(entity, "OptionalText", null);

        var mapper = model.GetNodeMapper(type)!;
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            var bag = new TestPropertyBag();
            mapper.WriteProperties(entity, bag);
            Assert.That(bag.Values["decimal"].ToString(), Is.EqualTo("1234.56"));
            Assert.That(bag.Values["float"].AsDouble(), Is.EqualTo(1.25d));
            Assert.That(bag.Values["nullableMode"].AsString(), Is.EqualTo("On"));

            var hydrated = mapper.ReadProperties(bag);
            Assert.That(GetProperty(hydrated, "Id"), Is.EqualTo(9_000_000_000L));
            Assert.That(GetProperty(hydrated, "Bool"), Is.True);
            Assert.That(GetProperty(hydrated, "SByte"), Is.EqualTo((sbyte)-5));
            Assert.That(GetProperty(hydrated, "Byte"), Is.EqualTo((byte)200));
            Assert.That(GetProperty(hydrated, "Short"), Is.EqualTo((short)-300));
            Assert.That(GetProperty(hydrated, "UShort"), Is.EqualTo((ushort)40_000));
            Assert.That(GetProperty(hydrated, "Int"), Is.EqualTo(-50_000));
            Assert.That(GetProperty(hydrated, "UInt"), Is.EqualTo(3_000_000_000u));
            Assert.That(GetProperty(hydrated, "Long"), Is.EqualTo(-9_000_000_000L));
            Assert.That(GetProperty(hydrated, "ULong"), Is.EqualTo(9_000_000_000UL));
            Assert.That(GetProperty(hydrated, "Float"), Is.EqualTo(1.25f));
            Assert.That(GetProperty(hydrated, "Double"), Is.EqualTo(-2.5d));
            Assert.That(GetProperty(hydrated, "Decimal"), Is.EqualTo(1234.56m));
            Assert.That(GetProperty(hydrated, "Text"), Is.EqualTo("hello"));
            Assert.That(GetProperty(hydrated, "Guid"), Is.EqualTo(guid));
            Assert.That(GetProperty(hydrated, "Date"), Is.EqualTo(new DateOnly(2026, 2, 3)));
            Assert.That(GetProperty(hydrated, "Time"), Is.EqualTo(new TimeOnly(4, 5, 6, 7)));
            Assert.That(GetProperty(hydrated, "DateTime"), Is.EqualTo(new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Unspecified)));
            Assert.That(GetProperty(hydrated, "DateTimeOffset"), Is.EqualTo(new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.FromMinutes(-90))));
            Assert.That(GetProperty(hydrated, "Duration"), Is.EqualTo(TimeSpan.FromTicks(123456)));
            Assert.That((byte[])GetProperty(hydrated, "Bytes"), Is.EqualTo(new byte[] { 9, 8, 7 }));
            Assert.That(((ReadOnlyMemory<byte>)GetProperty(hydrated, "Memory")).ToArray(), Is.EqualTo(new byte[] { 6, 5 }));
            Assert.That((string[])GetProperty(hydrated, "Strings"), Is.EqualTo(new[] { "x", "y" }));
            Assert.That(((IList)GetProperty(hydrated, "Ints")).Cast<int>(), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(((IReadOnlyList<long>)GetProperty(hydrated, "Longs")), Is.EqualTo(new long[] { 3, 4 }));
            Assert.That(GetProperty(hydrated, "Mode"), Is.EqualTo(Enum.Parse(modeType, "On")));
            Assert.That(GetProperty(hydrated, "NullableMode"), Is.EqualTo(Enum.Parse(modeType, "On")));
            Assert.That(GetProperty(hydrated, "NullableInt"), Is.EqualTo(42));
            Assert.That(((IList)GetProperty(hydrated, "NullableTags")).Cast<string>(), Is.EqualTo(new[] { "tag" }));
            Assert.That(GetProperty(hydrated, "OptionalText"), Is.Null);

            var absent = mapper.ReadProperties(new TestPropertyBag());
            Assert.That(GetProperty(absent, "NullableMode"), Is.Null);
            Assert.That(GetProperty(absent, "NullableInt"), Is.Null);
            Assert.That(GetProperty(absent, "NullableTags"), Is.Null);
            Assert.That(GetProperty(absent, "OptionalText"), Is.Null);
            Assert.That(GetProperty(absent, "Longs"), Is.Null);
            Assert.That(GetProperty(absent, "Mode"), Is.EqualTo(Enum.Parse(modeType, "Off")));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Test]
    public void GeneratorMapsConstructorBoundGetterOnlyPropertiesAndEscapedNames()
    {
        const string source = """
            using System;
            using BraidDB;

            [GraphNode("Bound")]
            public sealed class Bound
            {
                public Bound(Guid id, string name)
                {
                    Id = id;
                    Name = name;
                }

                [GraphId] public Guid Id { get; }
                [GraphProperty("name")] public string Name { get; }
                public string Computed => Name.ToUpperInvariant();
            }

            [GraphNode("Keywords")]
            public sealed class Keywords
            {
                [GraphId] [GraphProperty("id")] public Guid Id { get; set; }
                [GraphProperty("class")] public string @class { get; set; } = "";
            }
            """;

        var run = GeneratorTestHarness.RunIncremental(new BraidModelGenerator(), source);
        Assert.That(run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(run.GeneratorDiagnostics.Any(d => d.Id == "BRAIDGEN006"), Is.True);
        Assert.That(run.OutputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var (model, assembly) = BuildModelAndAssembly(run);
        var boundType = assembly.GetType("Bound", throwOnError: true)!;
        var id = Guid.NewGuid();
        var bound = Activator.CreateInstance(boundType, id, "Ada")!;
        var mapper = model.GetNodeMapper(boundType)!;
        var bag = new TestPropertyBag();
        mapper.WriteProperties(bound, bag);
        Assert.That(bag.Values.Keys, Is.EquivalentTo(new[] { "Id", "name" }));
        var hydrated = mapper.ReadProperties(bag);
        Assert.That(GetProperty(hydrated, "Id"), Is.EqualTo(id));
        Assert.That(GetProperty(hydrated, "Name"), Is.EqualTo("Ada"));

        var keywordType = assembly.GetType("Keywords", throwOnError: true)!;
        var keywords = Activator.CreateInstance(keywordType)!;
        SetProperty(keywords, "Id", Guid.NewGuid());
        SetProperty(keywords, "class", "reserved");
        var keywordMapper = model.GetNodeMapper(keywordType)!;
        var keywordBag = new TestPropertyBag();
        keywordMapper.WriteProperties(keywords, keywordBag);
        Assert.That(keywordBag.Values["class"].AsString(), Is.EqualTo("reserved"));
    }

    [TestCase("[GraphNode] public sealed class N { public string Name { get; set; } = \"\"; }", "BRAIDGEN001", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class N { [GraphId] public Guid A { get; set; } [GraphId] public Guid B { get; set; } }", "BRAIDGEN002", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class N { [GraphId] public Guid Id { get; set; } public Dictionary<string, string> Extra { get; set; } = new(); }", "BRAIDGEN003", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class N { [GraphId] public double Id { get; set; } }", "BRAIDGEN004", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class N { [GraphId] public int? Id { get; set; } }", "BRAIDGEN004", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class N { [GraphId] public Guid Id { get; set; } [GraphProperty(\"dup\")] public string A { get; set; } = \"\"; [GraphProperty(\"dup\")] public string B { get; set; } = \"\"; }", "BRAIDGEN005", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class N { [GraphId] public Guid Id { get; set; } public string Name { get; set; } = \"\"; public string Computed => Name; }", "BRAIDGEN006", DiagnosticSeverity.Warning)]
    [TestCase("[GraphNode(\"Same\")] public sealed class A { [GraphId] public Guid Id { get; set; } } [GraphNode(\"Same\")] public sealed class B { [GraphId] public Guid Id { get; set; } }", "BRAIDGEN007", DiagnosticSeverity.Error)]
    [TestCase("[GraphRelationship(\"R\")] public sealed class R { }", "BRAIDGEN008", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class N { [GraphId] public Guid Id { get; set; } [GraphProperty(\"tags\", Indexed = true)] public List<string> Tags { get; set; } = new(); }", "BRAIDGEN009", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class N { [GraphId] public Guid Id { get; set; } private N() { } public N(int value) { } }", "BRAIDGEN010", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class Box<T> { [GraphId] public Guid Id { get; set; } }", "BRAIDGEN011", DiagnosticSeverity.Error)]
    [TestCase("[GraphRelationship(\"R\")] public sealed class R : IRelationship<A, B> { } public sealed class A { } public sealed class B { }", "BRAIDGEN013", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode(\" \")] public sealed class N { [GraphId] public Guid Id { get; set; } }", "BRAIDGEN014", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode(\"N\", AdditionalLabels = new string[] { \"N\" })] public sealed class N { [GraphId] public Guid Id { get; set; } }", "BRAIDGEN014", DiagnosticSeverity.Error)]
    [TestCase("[GraphNode] public sealed class N { [GraphId] public string? Id { get; set; } }", "BRAIDGEN004", DiagnosticSeverity.Error)]
    public void GeneratorReportsActionableDiagnostics(string declaration, string expectedId, DiagnosticSeverity expectedSeverity)
    {
        var source = "using System;\nusing System.Collections.Generic;\nusing BraidDB;\n" + declaration;
        var run = GeneratorTestHarness.RunIncremental(new BraidModelGenerator(), source);

        var diagnostic = run.GeneratorDiagnostics.FirstOrDefault(d => d.Id == expectedId);
        Assert.That(diagnostic, Is.Not.Null, "Expected " + expectedId + " but got: " + string.Join("; ", run.GeneratorDiagnostics.Select(d => d.Id + " " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))));
        Assert.That(diagnostic!.Severity, Is.EqualTo(expectedSeverity));
        Assert.That(diagnostic.Location, Is.Not.EqualTo(Location.None));
    }

    [Test]
    public void GeneratorStillEmitsValidTypesWhenAnotherTypeHasErrors()
    {
        const string source = """
            using System;
            using BraidDB;

            [GraphNode] public sealed class Invalid { public string Name { get; set; } = ""; }

            [GraphNode("Valid")]
            public sealed class Valid
            {
                [GraphId] public Guid Id { get; set; }
                [GraphProperty("name")] public string Name { get; set; } = "";
            }
            """;

        var run = GeneratorTestHarness.RunIncremental(new BraidModelGenerator(), source);
        Assert.That(run.GeneratorDiagnostics.Any(d => d.Id == "BRAIDGEN001"), Is.True);
        Assert.That(run.GeneratedSources, Has.Count.EqualTo(1));
        Assert.That(run.GeneratedSources[0], Does.Contain("Node<global::Valid>"));
        Assert.That(run.GeneratedSources[0], Does.Not.Contain("Node<global::Invalid>"));
    }

}
