# BraidDB

**A POCO-first, SQLite-class embedded graph database for .NET — no query syntax required.**

BraidDB embeds a property graph in your .NET application using one `.braid` database file (or in-memory storage), typed fluent C# queries, optional text queries, indexes and constraints, backup/restore, opt-in paged larger-than-memory storage, and optional at-rest encryption.

- **POCO-first API:** map plain classes/records with attributes or `GraphModelBuilder`, then query with typed fluent C# and lambdas.
- **Embedded and durable:** WAL + group commit, checkpoints, crash recovery, single-file backup/restore, indexes, constraints, read-only/in-memory modes.
- **Pure managed, AOT-friendly, MIT:** core targets `net10.0` and runs on .NET 10 and .NET 11 with an MIT-only runtime dependency closure.
- **Optional surfaces:** text queries (`BraidDB.Query`), larger-than-memory paged storage (`BraidDB.Paged` in `BraidDB`), at-rest encryption (`BraidEncryptionOptions`), CLI (`braid`), and one-way legacy SliccDB import (`BraidDB.Legacy.SliccDb`).

## Packages

| Package | When to use |
|---|---|
| **`BraidDB`** | Required core library: model/mapping contracts, sessions/transactions, CRUD, fluent queries, durable/in-memory storage, indexes/constraints, backup/restore, paged storage, optional encryption. |
| **`BraidDB.Mapping.Generator`** | Build-time Roslyn generator for attribute-mapped POCOs (`[GraphNode]`, `[GraphRelationship]`, `[GraphProperty]`) and AOT-safe mappers. Use `PrivateAssets="all"`. |
| **`BraidDB.Query`** | Optional **Cypher-compatible, GQL-aligned subset** text query surface for tools and ad-hoc analysis. Not required for POCO-first application code. |
| **`BraidDB.Cli`** | `braid` dotnet tool: create, inspect, check, checkpoint, backup, restore, import, query, shell. |
| **`BraidDB.Legacy.SliccDb`** | One-way bounded importer for legacy `.sliccdb`/`.siccdb` snapshots. |

```powershell
dotnet add package BraidDB --version 1.0.1
dotnet add package BraidDB.Mapping.Generator --version 1.0.1
# Optional:
dotnet add package BraidDB.Query --version 1.0.1
dotnet tool install --global BraidDB.Cli --version 1.0.1
```

## Quick start

Add `BraidDB` and `BraidDB.Mapping.Generator` to a .NET 10 (or .NET 11) project.

**`Model.cs`**

```csharp
using BraidDB;

namespace MyApp;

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

**`Program.cs`**

```csharp
using BraidDB;
using BraidDB.Generated;
using MyApp;

var model = GeneratedGraphModel.Build();
await using var db = await BraidDatabase.OpenAsync("app.braid", new BraidOptions { Model = model });

var alice = new Person { Id = Guid.NewGuid(), Name = "Alice", Age = 30 };
var bob = new Person { Id = Guid.NewGuid(), Name = "Bob", Age = 32 };

await using (var tx = await db.BeginWriteAsync())
{
    await tx.AddAsync(alice);
    await tx.AddAsync(bob);
    await tx.RelateAsync(alice, bob, new Knows { Since = 2020 });
    await tx.CommitAsync();
}

var friends = await db.From<Person>()
    .Where(p => p.Name == "Alice")
    .Out<Knows, Person>()
    .OrderBy(p => p.Name)
    .ToListAsync();
```

Use `BraidDatabase.CreateInMemoryAsync(options)` for in-memory storage, `BraidDatabase.OpenReadOnlyAsync(path, options)` for read-only opens, and `CheckAsync`/`CheckpointAsync`/`BackupAsync`/`RestoreAsync` for integrity and operations. Dispose the read-write database before opening another instance on the same file.

## Optional text queries (`BraidDB.Query`)

```csharp
using BraidDB.Query;

await using var result = await db.QueryAsync(
    "MATCH (p:Person WHERE p.name = $name)-[:KNOWS]->(f:Person) RETURN f.name AS name ORDER BY name",
    new { name = "Alice" });

var people = await db.QueryAsync<Person>(
    "MATCH (p:Person) WHERE p.name = $name RETURN p", new { name = "Alice" });
```

The text surface is a **Cypher-compatible, GQL-aligned subset** (read/paths/data modification). Variable-length expansion defaults to `TRAIL`; `WALK` is selectable. Resource limits are available through `QueryExecutionOptions`. No GQL or SQL/PGQ certification is claimed.

## Optional paged larger-than-memory storage (`BraidDB.Paged`)

`BraidDB.Paged` is an opt-in bounded-cache, copy-on-write paged engine in the `BraidDB` package for datasets larger than a configured memory budget. It uses a separate format and an untyped dictionary-encoded API (positive `int` label/property ids and dense 32-bit-range node/relationship ids); it does not overlap POCO mapping or text queries.

```csharp
using BraidDB;
using BraidDB.Paged;
using BraidDB.Values;

await using (var db = await PagedGraphDatabase.OpenAsync("large.braid",
    new PagedGraphOptions { MemoryBudgetBytes = 16L * 1024 * 1024 }))
{
    await using (var tx = await db.BeginWriteAsync())
    {
        var id = tx.AllocateNodeId();
        tx.PutNode(new PagedNode(id, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Alice") }, 1));
        await tx.CommitAsync();
    }
    await db.CheckpointAsync();
}
```

Close/checkpoint a writer before opening read-only (`PagedGraphDatabase.OpenAsync(path, options, readOnly: true)`). The paged engine does not take an OS file lock in 1.0; use one writer at a time and do not open concurrently while writing.

## Optional at-rest encryption

Encryption is opt-in; plaintext storage remains the default. Both `BraidDatabase` (v1) and `PagedGraphDatabase` (v2), including backups, support AES-256-GCM with a fresh per-file 256-bit data key protected by a passphrase (PBKDF2-HMAC-SHA256, default 600,000 iterations), a raw 32-byte key, or an `IBraidKeyProvider`.

```csharp
using BraidDB;

var encryption = new BraidEncryptionOptions { Passphrase = "use-a-strong-unique-passphrase" };
await using (var db = await BraidDatabase.OpenAsync("encrypted.braid", new BraidOptions { Encryption = encryption }))
{
    // Use the same BraidOptions.Encryption on every open of this file.
    await db.CheckpointAsync();
    await db.BackupAsync("encrypted.backup.braid");
}

// Encrypted backups require matching options on restore:
await BraidDatabase.RestoreAsync("encrypted.backup.braid", "restored.braid", new BraidOptions { Encryption = encryption });

// Explicit conversion or key/passphrase rotation (destination must not exist):
await BraidDatabase.ReEncryptAsync("encrypted.braid", "encrypted.rotated.braid",
    new BraidOptions { Encryption = encryption },
    new BraidOptions { Encryption = new BraidEncryptionOptions { Passphrase = "new passphrase" } });
```

Paged databases use `PagedGraphOptions.Encryption` and `PagedGraphDatabase.RestoreAsync`/`ReEncryptAsync` overloads. Missing/wrong keys, tampering, and plaintext downgrade attempts fail closed with `BraidCryptoException` (`BRAID-CRYPTO-*`). Encryption is at-rest only: there is no TLS/network authentication/RBAC or FIPS claim, key/passphrase loss is unrecoverable, and whole-file rollback to an older valid encrypted copy requires an external anchor to detect. See the included CLI/documentation for details.

## `braid` CLI

```powershell
braid create app.braid
braid query app.braid "CREATE (p:Person {name: 'Alice'}) RETURN p.name AS name" --write --json
braid query app.braid "MATCH (p:Person) RETURN p.name AS name"
braid info app.braid --json
braid check app.braid
braid checkpoint app.braid
braid backup app.braid app.backup.braid
braid restore app.backup.braid restored.braid

# Encrypted database: pass --passphrase-file <path>, --passphrase-env <VAR>, or --key-file <path> on each command.
braid create secret.braid --passphrase-file pass.txt
braid backup secret.braid secret.backup.braid --passphrase-file pass.txt
```

Exit codes: `0` success/healthy, `1` usage/runtime/crypto/I/O error, `2` unhealthy/blocked/invalid result.

## Migrating from legacy SliccDB

`BraidDB.Legacy.SliccDb` provides a bounded one-way importer for `.sliccdb`/`.siccdb` snapshots. Legacy files are never modified and are not written by BraidDB. The converted `.braid` database is untyped (string properties preserved; relationship labels kept in the `legacyLabels` property); review the dry-run report and warnings before/after conversion.

```powershell
braid import legacy.sliccdb imported.braid --dry-run --report legacy.report.json
braid import legacy.sliccdb imported.braid --report legacy.report.json
```

## Limitations and support

- Requires a writable local filesystem with working OS advisory locks/flush semantics for durable v1 files; network filesystems and folder-sync directories are unsupported.
- v1 supports one read-write owner per database file plus shared read-only opens (single-process policy); multi-process writer coordination is not implemented in 1.0.
- `BraidDB.Paged` is single-owner, uses a separate format major 2, and guards ids to the 32-bit range.
- Text query is a documented subset; see the project conformance matrix/report for exact supported forms and deviations. No GQL/SQL-PGQ certification is claimed.
- Reference-hardware benchmark bands and larger-than-memory reference runs are not claimed; local smoke evidence is disclosed in project documentation.
- MIT licensed. BraidDB is provided without warranty; see the license terms.

## License

MIT
