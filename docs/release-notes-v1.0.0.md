# BraidDB 1.0.0 — Release Notes

BraidDB 1.0.0 is the first release of the POCO-first, SQLite-class embedded graph database for .NET. MIT licensed; core targets `net10.0` and runs on .NET 10 and .NET 11.

## Packages

- **`BraidDB`** — core library: typed values, POCO mapping contracts/model builder, sessions/transactions, CRUD, indexes/constraints, typed fluent queries and explain, durable v1 `.braid` storage (WAL, group commit, checkpoints, recovery, backup/restore), opt-in `BraidDB.Paged` larger-than-memory engine, and optional at-rest encryption.
- **`BraidDB.Mapping.Generator`** — Roslyn 5.12.0 incremental generator for mapped POCOs, AOT-safe mappers, and compile-time diagnostics (build-time analyzer only; use `PrivateAssets="all"`).
- **`BraidDB.Query`** — optional **Cypher-compatible, GQL-aligned subset** text query surface (reads, paths, data modification, parameters, limits/timeout/cancellation, explain, typed results).
- **`BraidDB.Cli`** — `braid` dotnet tool: create, info, check, checkpoint, backup, restore, import, query, shell.
- **`BraidDB.Legacy.SliccDb`** — bounded one-way importer for legacy `.sliccdb`/`.siccdb` snapshots (dry-run reports, conversion, optional encrypted destination).

## Highlights

- POCO-first typed fluent C# API with no query syntax required for application workflows.
- Single-file durable `.braid` v1 storage with WAL, group commit, crash-safe manifests/restore, backup/restore, indexes, constraints, and read-only/in-memory modes.
- Optional `BraidDB.Paged` public API for bounded-cache larger-than-memory storage (separate format major 2).
- Optional at-rest AES-256-GCM encryption for v1/v2 storage and backups, with passphrase (PBKDF2-HMAC-SHA256), raw key, or `IBraidKeyProvider` key sources, explicit `ReEncryptAsync` conversion/rotation, and fail-closed key/tamper errors. Plaintext remains the default; no TLS/auth/RBAC/FIPS claim; key loss is unrecoverable.
- `braid` CLI available as an installable dotnet tool, including encryption inputs via file/environment/key file.
- Legacy SliccDB one-way import with deterministic dry-run reports and redacted property values.

## Verification

- Built and tested locally on Windows x64 and Linux x64 with .NET 10 and .NET 11 test runs (183/183 tests per target framework), format verification, dependency vulnerability audit, package restore/run smoke validation, NativeAOT sample publish/run, and local encrypted/paged larger-than-memory benchmarks.
- No GQL or SQL/PGQ certification and no reference-hardware performance-class claim is made; see project documentation for the conformance matrix and measured local evidence.

## Known limitations

- Text surface is a documented subset of Cypher/GQL; see the conformance matrix/report.
- v1 supports one read-write owner per file plus shared read-only opens; multi-process writer coordination is not implemented in 1.0.
- Paged storage is opt-in, untyped, single-owner, format major 2, and limited to 32-bit-range ids.
- Encryption is at rest only; whole-file rollback to an older valid encrypted copy is not detectable without an external anchor.
- Network filesystems/folder-sync paths are unsupported for durable storage.

## Upgrading from legacy SliccDB

Use `BraidDB.Legacy.SliccDb` or `braid import` to inspect and convert `.sliccdb`/`.siccdb` snapshots one-way into `.braid`. Legacy files are never modified; review warnings and define a POCO model/constraints separately as needed.
