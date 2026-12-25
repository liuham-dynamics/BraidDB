using BraidDB;
using BraidDB.Generated;
using BraidDB.Sample;

// POCO-first quickstart: generated model registration, CRUD sessions, typed fluent traversal (zero query
// syntax), projection, shortest path, and update — all reflection-free on the mapping/hydration path and AOT-safe.
var model = GeneratedGraphModel.Build();
await using var db = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = model });

var alice = new Person
{
    Id = Guid.NewGuid(),
    Name = "Alice",
    Age = 30,
    Tags = ["graph", "poco"],
    CreatedAt = new DateTime(2026, 12, 20, 9, 30, 0, DateTimeKind.Utc)
};
var bob = new Person
{
    Id = Guid.NewGuid(),
    Name = "Bob",
    Age = 31,
    Tags = ["friend"],
    CreatedAt = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc)
};
var carol = new Person
{
    Id = Guid.NewGuid(),
    Name = "Carol",
    Age = 29,
    Tags = [],
    CreatedAt = new DateTime(2026, 12, 20, 11, 0, 0, DateTimeKind.Utc)
};

NodeHandle bobHandle;
await using (var tx = await db.BeginWriteAsync())
{
    await tx.AddAsync(alice);
    bobHandle = await tx.AddAsync(bob);
    await tx.AddAsync(carol);
    await tx.RelateAsync(alice, bob, new Knows { Since = 2010 });
    await tx.RelateAsync(alice, bob, new Knows { Since = 2015 });
    await tx.RelateAsync(bob, carol, new Knows { Since = 2012 });
    await tx.CommitAsync();
}

var capturedName = "Alice";
var friendNames = await db.From<Person>()
    .Where(p => p.Name == capturedName)
    .Out<Knows, Person>(k => k.Since >= 2010)
    .Distinct()
    .OrderBy(p => p.Name)
    .Select(p => p.Name)
    .ToListAsync();
if (friendNames.Count != 1 || friendNames[0] != "Bob")
{
    Console.Error.WriteLine("BraidDB traversal/projection check failed.");
    return 1;
}

GraphPath<Person, Knows>? path = await db.ShortestPathAsync<Person, Knows>(alice.Id, carol.Id, maxHops: 6, ShortestPathKind.Any);
if (path is null || path.Length != 2 || path.Start.Name != "Alice" || path.End.Name != "Carol")
{
    Console.Error.WriteLine("BraidDB shortest-path check failed.");
    return 1;
}

await using (var tx = await db.BeginWriteAsync())
{
    var loadedBob = await tx.GetAsync<Person>(bob.Id);
    if (loadedBob is null)
    {
        Console.Error.WriteLine("BraidDB key lookup failed.");
        return 1;
    }

    await tx.UpdateAsync(bobHandle, new Person
    {
        Id = loadedBob.Id,
        Name = loadedBob.Name,
        Age = 32,
        Tags = loadedBob.Tags,
        CreatedAt = loadedBob.CreatedAt
    });
    await tx.CommitAsync();
}

var updatedBob = await db.GetAsync<Person>(bob.Id);
if (updatedBob is null || updatedBob.Age != 32)
{
    Console.Error.WriteLine("BraidDB update check failed.");
    return 1;
}

Console.WriteLine($"BraidDB sample OK: friends={string.Join(",", friendNames)}; shortest={path.Length} hops; Bob age={updatedBob.Age}; version={db.VisibleVersion}");
return 0;
