using BraidDB.Mapping;
using BraidDB.Values;

namespace BraidDB.Tests;

internal enum PersonStatus
{
    Inactive = 0,
    Active = 1,
    Pending = 2
}

internal sealed class Person
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? Age { get; set; }
    public bool Active { get; set; }
    public double? Score { get; set; }
    public string? Email { get; set; }
    public List<string>? Tags { get; set; }
    public DateOnly? Joined { get; set; }
    public PersonStatus Status { get; set; }
    public Person? Manager { get; set; }
}

internal sealed class Company
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int? Size { get; set; }
}

internal sealed class City
{
    public int Code { get; set; }
    public string Name { get; set; } = string.Empty;
}

internal sealed class Knows : IRelationship<Person, Person>
{
    public int? Since { get; set; }
    public string? Note { get; set; }
    public double? Weight { get; set; }
}

internal sealed class WorksAt : IRelationship<Person, Company>
{
    public string? Role { get; set; }
    public int? Since { get; set; }
}

internal sealed class Employment : IRelationship<Person, Company>
{
    public Guid Id { get; set; }
    public string? Role { get; set; }
}

internal sealed class LocatedIn : IRelationship<Company, City>
{
    public int? SinceYear { get; set; }
}

internal static class Phase3TestModel
{
    public static GraphModel CreateModel(SchemaMode mode = SchemaMode.Open)
        => new GraphModelBuilder()
            .SchemaMode(mode)
            .Node<Person>("Person", n =>
            {
                n.Id(p => p.Id, "id");
                n.Property(p => p.Name, "name", required: true, indexed: true);
                n.Property(p => p.Age, "age");
                n.Property(p => p.Active, "active");
                n.Property(p => p.Score, "score");
                n.Property(p => p.Email, "email", unique: true);
                n.Property(p => p.Tags, "tags");
                n.Property(p => p.Joined, "joined");
                n.Property(p => p.Status, "status");
                n.AdditionalLabel("Entity");
                n.Mapper(new PersonMapper());
            })
            .Node<Company>("Company", n =>
            {
                n.Id(c => c.Code, "code");
                n.Property(c => c.Name, "name", required: true);
                n.Property(c => c.Size, "size");
                n.AdditionalLabel("Org");
                n.Mapper(new CompanyMapper());
            })
            .Node<City>("City", n =>
            {
                n.Id(c => c.Code, "code");
                n.Property(c => c.Name, "name");
                n.Mapper(new CityMapper());
            })
            .Relationship<Knows, Person, Person>("KNOWS", r =>
            {
                r.Property(k => k.Since, "since");
                r.Property(k => k.Note, "note");
                r.Property(k => k.Weight, "weight");
                r.Mapper(new KnowsMapper());
            })
            .Relationship<WorksAt, Person, Company>("WORKS_AT", r =>
            {
                r.Property(w => w.Role, "role");
                r.Property(w => w.Since, "since");
                r.Mapper(new WorksAtMapper());
            })
            .Relationship<Employment, Person, Company>("EMPLOYMENT", r =>
            {
                r.Id(e => e.Id, "id");
                r.Property(e => e.Role, "role");
                r.Mapper(new EmploymentMapper());
            })
            .Relationship<LocatedIn, Company, City>("LOCATED_IN", r =>
            {
                r.Property(l => l.SinceYear, "sinceYear");
                r.Mapper(new LocatedInMapper());
            })
            .Build();

    public static Person P(Guid id, string name, int? age = null, bool active = false, string? email = null)
        => new() { Id = id, Name = name, Age = age, Active = active, Email = email };

    public static async ValueTask<(BraidDatabase Database, IWriteSession Session)> OpenForWriteAsync(SchemaMode mode = SchemaMode.Open, Action<BraidOptions>? configure = null)
    {
        var options = new BraidOptions { Model = CreateModel(mode) };
        configure?.Invoke(options);
        var database = await BraidDatabase.CreateInMemoryAsync(options);
        var session = await database.BeginWriteAsync();
        return (database, session);
    }

    private sealed class PersonMapper : IGraphEntityMapper<Person>
    {
        public void WriteProperties(Person entity, IGraphPropertyWriter writer)
        {
            writer.Write("id", GraphValue.From(entity.Id));
            if (entity.Name is not null) writer.Write("name", GraphValue.From(entity.Name));
            if (entity.Age is { } age) writer.Write("age", GraphValue.From((long)age));
            writer.Write("active", GraphValue.From(entity.Active));
            if (entity.Score is { } score) writer.Write("score", GraphValue.From(score));
            if (entity.Email is not null) writer.Write("email", GraphValue.From(entity.Email));
            if (entity.Tags is not null) writer.Write("tags", GraphValue.FromList(entity.Tags.Select(GraphValue.From)));
            if (entity.Joined is { } joined) writer.Write("joined", GraphValue.From(joined));
            writer.Write("status", GraphValue.From(entity.Status.ToString()));
        }

        public Person ReadProperties(IGraphPropertyReader reader)
        {
            var person = new Person();
            if (reader.TryRead("id", out var id)) person.Id = id.AsUuid();
            if (reader.TryRead("name", out var name)) person.Name = name.AsString();
            if (reader.TryRead("age", out var age)) person.Age = (int)age.AsInt64();
            if (reader.TryRead("active", out var active)) person.Active = active.AsBoolean();
            if (reader.TryRead("score", out var score)) person.Score = score.AsDouble();
            if (reader.TryRead("email", out var email)) person.Email = email.AsString();
            if (reader.TryRead("tags", out var tags)) person.Tags = tags.AsList().Select(item => item.AsString()).ToList();
            if (reader.TryRead("joined", out var joined)) person.Joined = joined.AsDate();
            if (reader.TryRead("status", out var status)) person.Status = Enum.Parse<PersonStatus>(status.AsString());
            return person;
        }
    }

    private sealed class CompanyMapper : IGraphEntityMapper<Company>
    {
        public void WriteProperties(Company entity, IGraphPropertyWriter writer)
        {
            writer.Write("code", GraphValue.From(entity.Code));
            if (entity.Name is not null) writer.Write("name", GraphValue.From(entity.Name));
            if (entity.Size is { } size) writer.Write("size", GraphValue.From((long)size));
        }

        public Company ReadProperties(IGraphPropertyReader reader)
        {
            var company = new Company();
            if (reader.TryRead("code", out var code)) company.Code = code.AsString();
            if (reader.TryRead("name", out var name)) company.Name = name.AsString();
            if (reader.TryRead("size", out var size)) company.Size = (int)size.AsInt64();
            return company;
        }
    }

    private sealed class CityMapper : IGraphEntityMapper<City>
    {
        public void WriteProperties(City entity, IGraphPropertyWriter writer)
        {
            writer.Write("code", GraphValue.From((long)entity.Code));
            if (entity.Name is not null) writer.Write("name", GraphValue.From(entity.Name));
        }

        public City ReadProperties(IGraphPropertyReader reader)
        {
            var city = new City();
            if (reader.TryRead("code", out var code)) city.Code = (int)code.AsInt64();
            if (reader.TryRead("name", out var name)) city.Name = name.AsString();
            return city;
        }
    }

    private sealed class KnowsMapper : IGraphEntityMapper<Knows>
    {
        public void WriteProperties(Knows entity, IGraphPropertyWriter writer)
        {
            if (entity.Since is { } since) writer.Write("since", GraphValue.From((long)since));
            if (entity.Note is not null) writer.Write("note", GraphValue.From(entity.Note));
            if (entity.Weight is { } weight) writer.Write("weight", GraphValue.From(weight));
        }

        public Knows ReadProperties(IGraphPropertyReader reader)
        {
            var relationship = new Knows();
            if (reader.TryRead("since", out var since)) relationship.Since = (int)since.AsInt64();
            if (reader.TryRead("note", out var note)) relationship.Note = note.AsString();
            if (reader.TryRead("weight", out var weight)) relationship.Weight = weight.AsDouble();
            return relationship;
        }
    }

    private sealed class WorksAtMapper : IGraphEntityMapper<WorksAt>
    {
        public void WriteProperties(WorksAt entity, IGraphPropertyWriter writer)
        {
            if (entity.Role is not null) writer.Write("role", GraphValue.From(entity.Role));
            if (entity.Since is { } since) writer.Write("since", GraphValue.From((long)since));
        }

        public WorksAt ReadProperties(IGraphPropertyReader reader)
        {
            var relationship = new WorksAt();
            if (reader.TryRead("role", out var role)) relationship.Role = role.AsString();
            if (reader.TryRead("since", out var since)) relationship.Since = (int)since.AsInt64();
            return relationship;
        }
    }

    private sealed class EmploymentMapper : IGraphEntityMapper<Employment>
    {
        public void WriteProperties(Employment entity, IGraphPropertyWriter writer)
        {
            writer.Write("id", GraphValue.From(entity.Id));
            if (entity.Role is not null) writer.Write("role", GraphValue.From(entity.Role));
        }

        public Employment ReadProperties(IGraphPropertyReader reader)
        {
            var relationship = new Employment();
            if (reader.TryRead("id", out var id)) relationship.Id = id.AsUuid();
            if (reader.TryRead("role", out var role)) relationship.Role = role.AsString();
            return relationship;
        }
    }

    private sealed class LocatedInMapper : IGraphEntityMapper<LocatedIn>
    {
        public void WriteProperties(LocatedIn entity, IGraphPropertyWriter writer)
        {
            if (entity.SinceYear is { } year) writer.Write("sinceYear", GraphValue.From((long)year));
        }

        public LocatedIn ReadProperties(IGraphPropertyReader reader)
        {
            var relationship = new LocatedIn();
            if (reader.TryRead("sinceYear", out var year)) relationship.SinceYear = (int)year.AsInt64();
            return relationship;
        }
    }
}
