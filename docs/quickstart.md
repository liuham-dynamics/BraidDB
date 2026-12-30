# BraidDB Quickstart

> **BraidDB 1.0.1 documentation.** This quickstart covers the default persistent `.braid` API (`BraidDatabase`), optional text queries (`BraidDB.Query`), optional paged storage (`BraidDB.Paged`), and optional at-rest encryption (`BraidEncryptionOptions`). See the [Encryption Guide](encryption-guide.md), [Paged Storage](paged-storage.md), [CLI Reference](cli-reference.md), and [SliccDB Migration Guide](migration-sliccdb.md) for the other surfaces.
>
> The optional text surface is a **Cypher-compatible, GQL-aligned subset**; no GQL/SQL-PGQ certification is claimed (see [conformance matrix](../conformance/matrix.yaml) and [report](../conformance/report.md)).

## 1. Prerequisites and reference the packages

- **Runtime/SDK:** core targets `net10.0` (runs on .NET 10 and .NET 11). In a source checkout, the repository pins SDK `11.0.101` with .NET 10 and .NET 11 runtimes for building/testing multi-target projects. A consumer app can target `net10.0` (or `net11.0` with .NET 11 installed).
- **Required package:** `BraidDB` (core, MIT).
- **Recommended for POCO mapping classes/records:** `BraidDB.Mapping.Generator` (Roslyn incremental generator, build-time only, MIT). Not needed if you only use `GraphModelBuilder` manually or untyped text queries.
- **Optional packages:** `BraidDB.Query` (text surface), `BraidDB.Cli` (`braid` dotnet tool), `BraidDB.Legacy.SliccDb` (one-way `.sliccdb`/`.siccdb` importer).

For a new console project using the `1.0.1` NuGet packages:

```powershell
dotnet new console -n MyGraphApp
cd MyGraphApp
dotnet add package BraidDB --version 1.0.1
dotnet add package BraidDB.Mapping.Generator --version 1.0.1
# Optional text query package used in section 5:
dotnet add package BraidDB.Query --version 1.0.1
```

The equivalent project file is:

```xml
<!-- MyGraphApp.csproj -->
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <LangVersion>14.0</LangVersion>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="BraidDB" Version="1.0.1" />
    <PackageReference Include="BraidDB.Mapping.Generator" Version="1.0.1" PrivateAssets="all" />
    <!-- Optional: <PackageReference Include="BraidDB.Query" Version="1.0.1" /> -->
  </ItemGroup>
</Project>
```

If you are working from a local/offline package folder before NuGet.org indexing is available, add it as an additional NuGet source in your consumer `NuGet.config` (with `nuget.org` for transitive dependencies such as `System.IO.Hashing` and `System.CommandLine`), then run `dotnet restore`.

Alternatively, in a checkout of this repository, reference the projects directly (the sample uses this form; the generator reference is an analyzer and build-time only):

```xml
<ItemGroup>
  <ProjectReference Include="..\..\src\BraidDB\BraidDB.csproj" />
  <ProjectReference Include="..\..\src\BraidDB.Mapping.Generator\BraidDB.Mapping.Generator.csproj"
                    OutputItemType="Analyzer" ReferenceOutputAssembly="false"
                    GlobalPropertiesToRemove="PublishAot;PublishTrimmed;SelfContained;RuntimeIdentifier;RuntimeIdentifiers" />
</ItemGroup>
```

`BraidDB.Mapping.Generator` must be referenced when using the mapping attributes below; it generates `BraidDB.Generated.GeneratedGraphModel` and AOT-safe mappers at compile time. If you prefer manual `GraphModelBuilder` configuration, `BraidDB` alone is sufficient.

## 2. Define plain C# objects (`Model.cs`)

Place mapped types in a separate file (for example `Model.cs`) so they are declared before top-level statements in `Program.cs`. Code generation runs at compile time and exposes `BraidDB.Generated.GeneratedGraphModel`.

```csharp
// Model.cs
namespace QuickstartApp;

using BraidDB;

[GraphNode("Person")]
public sealed class Person
{
    [GraphId] public Guid Id { get; init; }
    [GraphProperty("name", Required = true, Indexed = true)] public string Name { get; init; } = "";
    [GraphProperty("age")] public int? Age { get; init; }
}

[GraphRelationship("KNOWS")]
public sealed class Knows : IRelationship<Person, Person>
{
    [GraphProperty("since")] public int? Since { get; init; }
}
```

## 3. Open the database, add objects, and commit (`Program.cs`)

```csharp
// Program.cs
using BraidDB;
using BraidDB.Generated;
using QuickstartApp;

// GeneratedGraphModel comes from BraidDB.Mapping.Generator (namespace BraidDB.Generated).
var model = GeneratedGraphModel.Build();
await using var db = await BraidDatabase.OpenAsync("app.braid", new BraidOptions { Model = model });
// In-memory alternative: await using var db = await BraidDatabase.CreateInMemoryAsync(new BraidOptions { Model = model });

var alice = new Person { Id = Guid.NewGuid(), Name = "Alice", Age = 30 };
var bob = new Person { Id = Guid.NewGuid(), Name = "Bob", Age = 32 };

await using (var tx = await db.BeginWriteAsync())
{
    await tx.AddAsync(alice);
    await tx.AddAsync(bob);
    await tx.RelateAsync(alice, bob, new Knows { Since = 2020 });
    await tx.CommitAsync(); // atomic; durable before return in Full mode (default)
}
```

Persistent files use the path you pass (`"app.braid"`). The default read-write open holds an exclusive lock on the file; close/dispose the database before opening another read-write instance or a read-only instance on the same path in the same process. Use `BraidDatabase.OpenReadOnlyAsync(path, options)` for read-only consumers and `BraidDatabase.CreateInMemoryAsync(options)` for disposable/in-memory use. `CheckAsync`, `CheckpointAsync`, `BackupAsync`, `RestoreAsync`, and `ReEncryptAsync` are available on the same database API; see the [Encryption Guide](encryption-guide.md) for backup/rotation details.

## 4. Traverse with typed fluent C# — no query syntax

```csharp
var friendsOfFriends = await db.From<Person>()
    .Where(p => p.Name == "Alice")
    .Out<Knows, Person>()
    .Out<Knows, Person>()
    .Where(p => p.Id != alice.Id)
    .Distinct()
    .OrderBy(p => p.Name)
    .Take(20)
    .ToListAsync();
```

Edge predicates, multi-hop bounds, `PathMode.Trail`/`Walk`, optional hops, shortest paths, `PathsAsync()`, projections, ordering/paging, and `CountAsync`/`AnyAsync` follow the same pattern.

## 5. Optional text surface (not required)

Tools/ad-hoc analysis may use the separate `BraidDB.Query` package:

```csharp
using BraidDB.Query;

await using var result = await db.QueryAsync(
    "MATCH (p:Person WHERE p.name = $name)-[:KNOWS]->(f:Person) RETURN f.name AS name ORDER BY name",
    new { name = "Alice" });

// Typed single-column result (mapped node/relationship POCO, scalar, or GraphRow):
var people = await db.QueryAsync<Person>(
    "MATCH (p:Person) WHERE p.name = $name RETURN p", new { name = "Alice" });

// Query resource limits (invalid non-positive values reject with BRAID-QUERY-*):
await using var bounded = await db.QueryAsync(
    "MATCH (p:Person) RETURN p",
    new QueryExecutionOptions { MaxRows = 100, MaxIntermediateRows = 10_000, Timeout = TimeSpan.FromSeconds(5) });
```

This is a **Cypher-compatible, GQL-aligned subset** (L1/L2/L3 text read/paths/DML); variable-length expansion defaults to `TRAIL`, with `WALK` selectable explicitly. Database options are validated (`BRAID-CONFIG-*` reject non-positive batch/timing/checkpoint/expansion limits); clean close checkpoints and reclaims uncheckpointed WAL, and threshold checkpoints run in the background. See the [conformance matrix](../conformance/matrix.yaml) and [report](../conformance/report.md) for the exact supported forms/deviations; no GQL/SQL-PGQ certification is claimed. Application quickstarts must continue to work without this package.

## 6. Optional larger-than-memory paged storage

For datasets larger than a configured memory budget, the core package exposes opt-in `BraidDB.Paged` (`PagedGraphDatabase`, `PagedGraphOptions`, `PagedWriteTransaction`, `PagedNode`, `PagedRelationship`). It uses a separate format-major-2 paged COW file with a bounded LRU page cache, paged WAL recovery, incremental checkpointing, compaction, and streaming backup/restore. The default `BraidDatabase` v1 API/format is unchanged; paged files are not implicitly converted to/from v1.

```csharp
using BraidDB;
using BraidDB.Paged;
using BraidDB.Values;

await using (var paged = await PagedGraphDatabase.OpenAsync("large.braid",
    new PagedGraphOptions { MemoryBudgetBytes = 16L * 1024 * 1024, Durability = DurabilityMode.Full }))
{
    await using (var tx = await paged.BeginWriteAsync())
    {
        var id = tx.AllocateNodeId();
        tx.PutNode(new PagedNode(id, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Alice") }, 1));
        await tx.CommitAsync();
    }
    await paged.CheckpointAsync();
}
```

The paged API is untyped/dictionary-encoded: labels and property keys are caller-assigned positive `int` ids (`GraphValue` values), relationships reference existing dense node ids, and ids are bounded to the 32-bit index range. Close/checkpoint a writer before opening the file read-only (`PagedGraphDatabase.OpenAsync(path, options, readOnly: true)`); read-only opens reject uncheckpointed paged WAL. See [`paged-storage.md`](paged-storage.md) for limits, recovery ordering, and local evidence. The full >12 GiB reference-hardware W6 run is not performed/claimed.

## 7. Optional at-rest encryption

Both storage engines support opt-in at-rest encryption through `BraidEncryptionOptions`: supply exactly one of `Passphrase` (PBKDF2-HMAC-SHA256, default 600,000 iterations), raw 32-byte `Key`, or `KeyProvider` (`IBraidKeyProvider` keyed by ID/version). Plaintext remains the default; encrypted files use format minor 1 + encrypted flag and are not readable by older/plaintext-only engines. All snapshots, WAL frames/pages, manifests, backups, and explicit `ReEncryptAsync` outputs are protected; wrong/missing key or tampering throws `BraidCryptoException` (`BRAID-CRYPTO-001`…`006`). Losing the passphrase/key is unrecoverable; there is no server/TLS/auth/RBAC or FIPS claim.

```csharp
using BraidDB;
using BraidDB.Query; // optional text-query package; used only to create the sample node below

var encryption = new BraidEncryptionOptions { Passphrase = "use-a-strong-passphrase" };
await using (var encrypted = await BraidDatabase.OpenAsync("encrypted.braid", new BraidOptions { Encryption = encryption }))
{
    await encrypted.QueryAsync("CREATE (p:Person {name: 'Alice'}) RETURN p");
    await encrypted.BackupAsync("encrypted.backup.braid");
}

// Writer is closed; open the encrypted file read-only with the same options.
await using (var encryptedReadOnly = await BraidDatabase.OpenReadOnlyAsync("encrypted.braid", new BraidOptions { Encryption = encryption }))
{
    _ = await encryptedReadOnly.CheckAsync();
}

// Encrypted backups require options on restore.
await BraidDatabase.RestoreAsync("encrypted.backup.braid", "restored.braid", new BraidOptions { Encryption = encryption });

// Explicit conversion or key/passphrase rotation (destination must not exist).
await BraidDatabase.ReEncryptAsync("encrypted.braid", "encrypted.rotated.braid",
    new BraidOptions { Encryption = encryption },
    new BraidOptions { Encryption = new BraidEncryptionOptions { Passphrase = "new passphrase" } });
```

Paged databases accept the same options on `PagedGraphOptions.Encryption` and `PagedGraphDatabase.ReEncryptAsync`/`RestoreAsync` overloads (write a checkpoint/close the writer before opening read-only). CLI uses `--passphrase-file`, `--passphrase-env`, or `--key-file`; Studio accepts an optional passphrase. Plaintext remains the default; see the [Encryption Guide](encryption-guide.md), [`file-format-v1.md`](file-format-v1.md), and [`paged-storage.md`](paged-storage.md).

## 8. Next steps

- [Encryption Guide](encryption-guide.md) - passphrase/key/provider setup, rotation, backups, CLI/Studio usage, error codes, limits.
- [Paged Storage](paged-storage.md) - paged API details, limits, recovery semantics, encrypted mode.
- [CLI Reference](cli-reference.md) - install/run `braid` and command examples.
- [SliccDB Migration Guide](migration-sliccdb.md) - one-way `.sliccdb`/`.siccdb` import.
- [Indexes and Constraints](indexes-and-constraints.md) - index/constraint/model lifecycle behavior.
- [Sample project](../samples/BraidDB.Sample/README.md) - complete compiled POCO/fluent/AOT example.
- [Release notes](release-notes-v1.0.1.md) and [documentation index](README.md) - feature/verification summary, packaging updates, and known limitations.

## What is guaranteed at implementation

- `dotnet build` diagnostics from the mapping generator for unsupported types, missing/multiple keys, invalid relationship endpoints.
- NativeAOT publish of a sample using only mapped POCOs, fluent queries, and a `.braid` file (verified locally on Windows and Linux x64; see [sample README](../samples/BraidDB.Sample/README.md)).
- No public mutable collections; explicit sessions/transactions; stable `BraidException` codes.
- Package names/namespaces: BraidDB / `BraidDB` / `braid` CLI / `.braid` database files / `BRAID` format magic.
- The release package validation checks the packed `BraidDB`, `BraidDB.Mapping.Generator`, `BraidDB.Query`, `BraidDB.Legacy.SliccDb`, and installable `BraidDB.Cli` (`braid`) packages from a clean package cache on net10.0/net11.0.
