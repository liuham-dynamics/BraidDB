# Paged Larger-Than-Memory Storage (`BraidDB.Paged`)

| | |
|---|---|
| **Status** | Public opt-in API in `BraidDB` 1.0.0; format major 2 paged engine; reference-hardware >12 GiB W6 run not performed/claimed |
| **Date** | 25 December 2026 |
| **Related** | [Encryption Guide](encryption-guide.md), [File Format v1](file-format-v1.md), [Bench Harnesses](../bench/README.md) |

## When to use it

`BraidDatabase` (v1 format, format major 1) loads a snapshot into memory and is the default for model-mapped POCO/fluent workloads. `BraidDB.Paged.PagedGraphDatabase` is the opt-in engine for databases whose live data should exceed the configured page-cache memory budget: it stores 4 KiB checksummed copy-on-write pages, keeps a bounded LRU page cache, and streams records/indexes from disk.

The paged API is currently untyped/dictionary-encoded (label ids, property ids, `GraphValue`), using a separate format major 2 file. It does not implicitly convert v1 `.braid` files; choose the engine at file creation.

## Optional at-rest encryption

Set `PagedGraphOptions.Encryption = new BraidEncryptionOptions { Passphrase = "...", KdfIterations = 600_000 }` (or `Key` 32-byte raw key / `KeyProvider`) when creating or opening a paged database. Plaintext remains the default. Encrypted paged files use format major 2/minor 1 + encrypted feature flag; plaintext files remain byte-compatible minor 0. Wrong/missing key or tamper fails closed with `BraidCryptoException` (`BRAID-CRYPTO-001`…`006`).

- **Crypto profile:** BCL AES-256-GCM; fresh per-file 256-bit DEK wrapped under a KEK (PBKDF2-HMAC-SHA256 with per-file salt, or external key/provider); keyed header HMAC; authenticated manifests; deterministic 12-byte nonces (domain + page id/LSN) with per-file DEKs; AAD binds UUID, domain, page/frame identity/header.
- **Layout:** 256-byte `BRCE` metadata at offset 576 of header page 0 (after the two 256-byte manifests at 64/320); manifests keep their fields and add a 32-byte keyed HMAC in reserved bytes 36..67 plus CRC32; WAL header version is 2 for encrypted files; WAL frame payloads are AEAD ciphertext+tag.
- **Pages:** each data page stores the plaintext 32-byte page header plus `ciphertext || 16-byte tag` for the payload (page 16-byte tag overhead reduces authenticated page payload capacity from 4064 to **4048 bytes**); page header fields are authenticated via AAD. Page reads/writes decrypt/encrypt within the bounded page cache; no whole-database decryption.
- **Backups/rotation:** backups of encrypted databases remain encrypted with fresh DEK/metadata; encrypted backups require options on `RestoreAsync(backup, destination, options)`. `PagedGraphDatabase.ReEncryptAsync(source, destination, sourceOptions, destinationOptions)` explicitly converts plaintext↔encrypted or rotates passphrase/key into a new destination (refuses existing destination); no implicit conversion/downgrade.
- **Limits:** key/passphrase loss is unrecoverable; wrong key/tamper/plaintext downgrade fail closed; whole-file rollback to an older valid encrypted copy is not distinguishable without an external anchor; no TLS/server auth/RBAC/FIPS claim. Encrypted mode is supported for pages, WAL, backup/restore, compaction, and re-encryption (see the [Encryption Guide](encryption-guide.md)).

### Example (encrypted paged database)

```csharp
using BraidDB;
using BraidDB.Paged;
using BraidDB.Values;

var encryption = new BraidEncryptionOptions { Passphrase = "use-a-strong-passphrase" };
var options = new PagedGraphOptions { MemoryBudgetBytes = 16L * 1024 * 1024, Encryption = encryption };
await using (var db = await PagedGraphDatabase.OpenAsync("large.braid", options))
{
    await using var tx = await db.BeginWriteAsync();
    var id = tx.AllocateNodeId();
    tx.PutNode(new PagedNode(id, 1, [1], new Dictionary<int, GraphValue> { [1] = GraphValue.From("Alice") }, 1));
    await tx.CommitAsync();
    await db.CheckpointAsync();
}
// Writer is closed and checkpointed; a read-only open succeeds with the same options.
await using var ro = await PagedGraphDatabase.OpenAsync("large.braid", options, readOnly: true);
// Wrong or missing key: BraidCryptoException BRAID-CRYPTO-001/002.
// Backup stays encrypted; restore requires options: PagedGraphDatabase.RestoreAsync("backup.braid", "dest.braid", options).
```

## Quick example

```csharp
using BraidDB;
using BraidDB.Paged;
using BraidDB.Values;

var options = new PagedGraphOptions
{
    MemoryBudgetBytes = 16L * 1024 * 1024, // 16 MiB => 4096 pages
    Durability = DurabilityMode.Full,
    WalCheckpointThresholdBytes = 16L * 1024 * 1024,
};

await using var db = await PagedGraphDatabase.OpenAsync("large.braid", options);
await using (var tx = await db.BeginWriteAsync())
{
    var alice = tx.AllocateNodeId();
    tx.PutNode(new PagedNode(alice, 1, [1],
        new Dictionary<int, GraphValue> { [1] = GraphValue.From("Alice") }, 1));
    await tx.CommitAsync();
}

foreach (var node in db.ScanNodesByLabel(1))
    Console.WriteLine(node.Id);

await db.CheckpointAsync();              // manifest checkpoint + WAL reset
await db.CompactAsync();                 // rebuild live trees; reclaim COW pages
await db.BackupAsync("large.backup.braid");
await PagedGraphDatabase.RestoreAsync("large.backup.braid", "restored.braid");
```

Read-only opens reject writes with `UnsupportedFeatureException`:

```csharp
// Open read-only only after the writer has closed/checkpointed the file.
await using var ro = await PagedGraphDatabase.OpenAsync("restored.braid", options, readOnly: true);
```

### Developer notes and common pitfalls

- **Untyped API:** `PagedGraphDatabase` stores caller-assigned `int` label ids and property ids with `GraphValue` values; there is no schema/catalog, POCO mapping, or `BraidDB.Query` text query over paged files. Node and relationship ids are dense 32-bit-range ids; allocate them with `AllocateNodeId`/`AllocateRelationshipId`.
- **Close/checkpoint before read-only open:** a read-only open requires no uncheckpointed paged WAL frames (`BRAID-STOR-005` if frames exist); close the writer cleanly or call `CheckpointAsync` first.
- **Concurrency in 1.0:** the paged engine does not acquire an OS file lock; open only one writer at a time and do not open readers while a writer is active. This is a single-owner contract, not a multi-process guarantee.
- **Backups/restore:** `BackupAsync` writes a compacted self-contained file with the same encryption mode as the source; `RestoreAsync(backup, destination)` is for plaintext backups and `RestoreAsync(backup, destination, options)` accepts encryption options for encrypted backups. Destination must not be open; restore atomically replaces it and removes a stale `-pwal` for the destination.
- **Encryption:** set `PagedGraphOptions.Encryption` on every create/open/restore call; see the [Encryption Guide](encryption-guide.md) for key sources, rotation, error codes, and limits.

## API surface

| Type | Members / purpose |
|---|---|
| `PagedGraphOptions` | `MemoryBudgetBytes` (default 16 MiB, rounded up to at least one 4 KiB page), `Durability` (Full/Normal/None WAL policy), `WalCheckpointThresholdBytes`, optional `Encryption` (`BraidEncryptionOptions`; plaintext default) |
| `PagedGraphDatabase` | `OpenAsync`, `RestoreAsync`, `TryGetNode`, `TryGetRelationship`, `ScanNodesByLabel`, `ScanRelationshipsByType`, `GetOutgoing`, `GetIncoming`, `BeginWriteAsync`, `CheckpointAsync`, `CompactAsync`, `BackupAsync`, `DisposeAsync`; diagnostics `FilePath`, `ReadOnly`, `VisibleVersion`, `CacheCapacityPages`, `CacheEvictions` |
| `PagedWriteTransaction` | `AllocateNodeId`, `AllocateRelationshipId`, `PutNode`, `DeleteNode`, `PutRelationship`, `DeleteRelationship`, `CommitAsync`, `RollbackAsync`, `DisposeAsync` |
| `PagedNode` / `PagedRelationship` | Read-only records with dense id, version LSN, dictionary-encoded labels/type/properties and endpoints |

## Storage and recovery semantics

- 4 KiB checksummed pages; `BRAID` v2 header and dual-slot manifest (generation/root/high-water/LSN/CRC); corruption/version checks fail closed (`CorruptDatabaseException` / `UnsupportedFormatException`).
- Commit writes page-redo WAL frames with CRC32 and publishes page/manifest ordering only after flush; reopen replays uncheckpointed WAL; torn tails truncate to the valid prefix.
- `CheckpointAsync` flushes dirty pages, publishes a manifest root, and resets WAL. `CompactAsync` bulk-loads live B+trees into fresh pages, reclaiming COW orphans. `BackupAsync` streams checkpointed pages into a self-contained backup; `RestoreAsync` validates before atomically replacing a closed destination.
- Constraint checks: relationships require both endpoint nodes to exist; deleting an incident node fails; relationship delete updates adjacency indexes.

## Limits and non-claims

- Dense node/relationship ids are guarded to the 32-bit index range (up to ~4.29 billion) by explicit validation; v1.x can lift this with a guard revision.
- Single-owner/single-process policy: open one writer at a time and avoid concurrent opens while writing. The v1 `BraidDatabase` enforces a file lock; the paged engine does **not** acquire an OS lock in this release (caller must coordinate opens), and multi-process writer/reader coordination is not claimed.
- Local W6 evidence: Windows x64 (2 MiB cache, 1,600 nodes, compacted live dataset 3.16x budget), Linux x64 Docker (0.25 MiB cache, 800 nodes, compacted dataset 1.91x budget), and encrypted W6 (0.25 MiB, 800 nodes: 565,248 B compacted = 2.16x budget, +13.1% vs plaintext), all passing read/update/checkpoint/compact/backup/restore/reopen. The full >12 GiB reference-hardware run was not performed and is not claimed; no "LadybugDB-class" or larger-than-memory performance claim is made beyond these recorded smoke runs.
- Run W6 locally:

```powershell
dotnet run --project tools/bench/W6MemoryBench/W6MemoryBench.csproj -c Release -- --budget-mb 2 --nodes 1600 --value-bytes 2500 --updates 20
```
