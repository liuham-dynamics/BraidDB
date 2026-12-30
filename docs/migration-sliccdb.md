# Migrating from SliccDB 0.1.x to BraidDB (One-Way `.sliccdb`/`.siccdb` Import)

| | |
|---|---|
| **Status** | Implemented in BraidDB 1.0.0 |
| **Related** | [`fixtures/legacy-sliccdb/README.md`](../fixtures/legacy-sliccdb/README.md); [`cli-reference.md`](cli-reference.md); [`encryption-guide.md`](encryption-guide.md) |

## Prerequisites

- **CLI:** install/run `braid` as described in the [CLI reference](cli-reference.md#installing-and-running) (the tool bundles the importer; `BraidDB.Cli` 1.0.1).
- **Code API:** reference `BraidDB.Legacy.SliccDb` (and `BraidDB`, which it depends on) from NuGet or project references; `SliccDbImporter` is in namespace `BraidDB.Legacy.SliccDb`.
- Add `BraidDB.Query` only if you plan to query the resulting untyped database with text queries.

```csharp
using BraidDB;
using BraidDB.Legacy.SliccDb;

var report = await SliccDbImporter.InspectAsync("legacy.sliccdb");
Console.WriteLine(report.ToJson());
if (!report.CanImport)
    throw new InvalidOperationException($"Legacy snapshot is {report.Status}; resolve issues before converting.");

var result = await SliccDbImporter.ImportAsync(
    "legacy.sliccdb",
    "imported.braid",
    new LegacyImportOptions
    {
        OverwriteExisting = false,
        // Optional: encrypt the converted destination (legacy source stays plaintext/unchanged):
        Encryption = new BraidEncryptionOptions { Passphrase = "use-a-strong-unique-passphrase" }
    });
Console.WriteLine($"Imported {result.ImportedNodes} nodes and {result.ImportedRelationships} relationships into {result.DestinationPath}");
```

## What the importer does

`BraidDB.Legacy.SliccDb` reads legacy `MessagePack`-serialized SliccDB database snapshots using the pinned `MessagePack 2.5.307` reader and writes a new **untyped** `.braid` database. It is **one-way**: `.sliccdb`/`.siccdb` files are never modified and BraidDB never writes the legacy format.

- **Bounded read first:** source size <= 64 MiB, nodes <= 1,000,000, relationships <= 1,000,000, schemas <= 10,000, properties/entity <= 10,000, labels/entity <= 1,000, schema properties <= 10,000, string length <= 1,048,576 chars; strict MessagePack array shapes, nil/type checks, no NUL in strings, reject trailing bytes and truncation (configurable via `LegacyImportOptions`).
- **Dry-run report first:** `SliccDbImporter.InspectAsync(source)` / `braid import --dry-run --report report.json` produces the deterministic report schema in `fixtures/legacy-sliccdb/README.md` without writing a database.
- **Status values:** `ready` (no warnings), `ready-with-warnings` (importable after review), `blocked` (structural errors such as duplicate legacy hashes or dangling endpoints), `invalid` (unreadable/corrupt/limit-exceeded; no output).
- **Conversion:** `SliccDbImporter.ImportAsync(source, destination)` or `braid import`; the target is written to a temporary file, committed, and moved into place only after the report permits it. Existing destination requires `OverwriteExisting` / `--overwrite` and is backed up to `<destination>.pre-import.bak` first. Blocked/invalid sources throw `LegacyImportException` (`BRAID-LEGACY-011` invalid, `012` blocked, `013` same path, `014` destination exists, `015` backup exists) and never create a database. The target is **untyped**: the importer does not define a POCO model, labels/types schema, or constraints. Query the result with `BraidDB.Query` text queries on a `BraidDatabase` without a `Model`, or define a compatible POCO model/constraints separately.
- **Encrypted destination:** pass `LegacyImportOptions.Encryption` (or `--passphrase-file`/`--passphrase-env`/`--key-file` to `braid import`) to encrypt the converted `.braid` output; the legacy source is never modified or encrypted. Open/check/query the encrypted result with the same encryption options (see [Encryption Guide](encryption-guide.md)).

## Mapping rules

| Legacy data | BraidDB result |
|---|---|
| Node hash | Legacy lookup map to a new dense `NodeId`; never reused as BraidDB external key; duplicate hashes block import (`DuplicateLegacyHash`). |
| Node labels | Preserved as node labels; mapping preview counts each label (multi-label nodes counted per label, sorted ordinally). |
| Node/relationship properties | Kept as strings (no numeric/date guessing). Null values become absent with `NullPropertyValue` warning. |
| Relationship `RelationName` | Relationship type. Parallel relationships between the same endpoints and self-loops are preserved as distinct relationships. |
| Relationship labels | Preserved in relationship property `legacyLabels` as a string list, with `LegacyRelationLabels` warning; relationship label semantics are not equivalent to target types. |
| Schemas | Reviewed, not auto-created as constraints: `LegacySchemaReview` warning per schema; unresolved `FullTypeName` values warn `UnmappedSchemaType` and remain untyped/absent; missing schema property on a node warns `MissingSchemaProperty`. |
| Missing endpoint hash | `DanglingRelationship` error; status `blocked`, no output. |
| Corrupt/truncated/garbage file | `InvalidLegacyFormat` report; status `invalid`, no output, source unchanged. |

## Fixture corpus result

`LegacyImportTests.DryRunReportsMatchGoldenFixturesExactly` compares actual report JSON semantically to all 8 checked-in golden reports in `fixtures/legacy-sliccdb/expected/`:

- `ready`: `empty`
- `ready-with-warnings`: `minimal-valid`, `rich-valid`, `edge-cases-warnings`
- `blocked`: `duplicate-hash`, `dangling-relation`
- `invalid`: `corrupt-garbage`, `corrupt-truncated`

Additional tests import `rich-valid` and query the resulting untyped database through `BraidDB.Query` (labels, string properties, parallel `KNOWS`, self-loop `MENTORS`, `WORKS_AT` count, `legacyLabels`), verify blocked/invalid fixtures write nothing and leave source bytes identical, verify overwrite backup, report redaction, and every truncated prefix/limit failure.

## Manual migration workflow

1. Keep a copy of the original `.sliccdb`/`.siccdb`; BraidDB never touches it.
2. Dry-run: `braid import legacy.sliccdb out.braid --dry-run --report legacy.report.json`.
3. Review `blocked`/`invalid` issues (if blocked, resolve duplicate hashes/dangling relations in a legacy copy or mapping tool; BraidDB does not guess identity).
4. Review warnings: relationship labels are preserved in `legacyLabels`, schemas are not silently converted to typed constraints, null properties are absent, unresolved schema types are untyped.
5. Convert: `braid import legacy.sliccdb out.braid --report legacy.report.json` (add `--overwrite` only if replacing an existing closed target; a `.pre-import.bak` backup is created). Add `--passphrase-file pass.txt` (or `--passphrase-env`/`--key-file`) to encrypt the converted database.
6. Verify: `braid check out.braid`, `braid info out.braid` (add the same encryption options when `out.braid` is encrypted), and run queries; define a POCO model and migrate dynamic labels/properties into typed data when ready.

## Legacy SliccDB line

SliccDB 0.1.2 remains the final security-patch line for the legacy package (`netstandard2.0`, `MessagePack 2.5.307`). New development targets BraidDB; the one-way importer is included in the `BraidDB.Legacy.SliccDb` 1.0.1 package and bundled in `BraidDB.Cli`.
