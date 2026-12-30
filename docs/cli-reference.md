# `braid` CLI Reference

| | |
|---|---|
| **Package** | `BraidDB.Cli` (dotnet tool command `braid`; NuGet ID `braid` already exists) |
| **Target** | `net10.0` |
| **Dependencies** | Bundled tool assets: `BraidDB`, `BraidDB.Query`, `BraidDB.Legacy.SliccDb`, `System.CommandLine 3.0.1` (all MIT) |
| **Status** | Implemented in BraidDB 1.0.x (current package 1.0.1); covered by CLI integration tests on net10/net11 test hosts; packed as an installable dotnet tool (`PackAsTool`, command `braid`) |

## Installing and running

Install the dotnet tool globally (or into a local tool directory):

```powershell
dotnet tool install --global BraidDB.Cli --version 1.0.1
braid --help

# Or install into a local tool directory (the Windows shim is braid.exe; Linux/macOS is braid):
dotnet tool install BraidDB.Cli --version 1.0.1 --tool-path .\tools\braid
.\tools\braid\braid.exe --help

# Or run directly from a source checkout without installing:
dotnet run --project src\BraidDB.Cli\BraidDB.Cli.csproj -c Release -- --help
```

If installing from a local/offline package folder, add that folder as a source in a consumer `NuGet.config` alongside `nuget.org` (for dependencies such as `System.CommandLine`). The tool includes its runtime dependencies in the package and targets `net10.0`.

## Global behavior

- `braid --help` / `braid` prints command overview; `braid <command> --help` prints command options.
- Commands use only public BraidDB APIs (no internal mutable access).
- Read-only commands open `.braid` files with `OpenReadOnlyAsync` and never modify database/WAL files. Ensure no write command is running on the same file; read-write opens take an exclusive lock.
- Write commands require explicit `--write`/`--overwrite` where applicable. Check `braid <command> --help` for exact flags; options apply per invocation (pass encryption options on every command for an encrypted database/backup).
- Tables above list the main command options; every database/backup command also accepts the encryption options below (except `--dry-run`, which only inspects a plaintext legacy source).
- **Encryption:** `create`, `info`, `check`, `checkpoint`, `backup`, `restore`, `import` (conversion), `query`, and `shell` accept `--passphrase-file <path>` (first line used), `--passphrase-env <VAR>`, or `--key-file <path>` (32-byte raw, Base64, or 64-hex AES-256 key). Raw secrets are never accepted as command-line arguments or printed in output/errors. Encrypted databases/backups require matching options (`BraidCryptoException` codes `BRAID-CRYPTO-001`…`006`); backups of encrypted sources stay encrypted. `import` encrypts only the converted `.braid` destination; legacy source remains plaintext/unchanged.
- **Exit codes:** `0` success/healthy/importable; `1` usage, I/O, lock, crypto, parse, or runtime error; `2` negative data/policy result (unhealthy check, blocked/invalid legacy import).

## Commands

| Command | Purpose | Key options |
|---|---|---|
| `braid create <path>` | Create an empty untyped `.braid` database (clean close checkpoint). | `--overwrite` replaces an existing closed file (and sidecars). |
| `braid info <path>` | Print visible version, LSNs, node/relationship counts, model fingerprint, health. | `--json` |
| `braid check <path>` | Validate header, manifests, snapshot checksum, WAL chain, indexes; exit `2` when unhealthy/corrupt. | `--json` |
| `braid checkpoint <path>` | Write checkpoint snapshot, mirror manifest, reclaim WAL. | - |
| `braid backup <source> <destination>` | Write validated self-contained single-file backup from a read-only open. | `--overwrite` (refuses existing destination otherwise). |
| `braid restore <backup> <destination>` | Validate backup and atomically replace a closed destination database (crash-safe restore marker). | - |
| `braid import <source> <destination>` | Inspect and one-way convert `.sliccdb`/`.siccdb` to `.braid`; source is never modified. | `--dry-run` (destination optional), `--report <path>`, `--overwrite` (backs up existing destination to `<destination>.pre-import.bak`). |
| `braid query <path> <text>` | Execute one text query (Cypher-compatible, GQL-aligned subset); read-only unless `--write`. | `--param name=value` (repeatable; numbers/booleans/null coerced, otherwise string), `--write`, `--json`, `--max-rows N` (default 10000). |
| `braid shell <path>` | Interactive text-query REPL; `exit`/`quit`/`:help`; continues after query errors; read-only unless `--write`. | `--write`, `--max-rows N` (default 1000). |

## Examples

```powershell
braid create app.braid
braid query app.braid "CREATE (p:Person {id: $id, name: 'Alice', age: 30}) RETURN p.name AS name" --write --param id=11111111-1111-1111-1111-111111111111 --json
braid query app.braid "MATCH (p:Person) WHERE p.age >= $min RETURN p.name AS name ORDER BY name" --param min=18
braid info app.braid --json
braid check app.braid
braid checkpoint app.braid
braid backup app.braid app.backup.braid
braid restore app.backup.braid restored.braid

braid import legacy.sliccdb imported.braid --dry-run --report legacy.report.json
braid import legacy.sliccdb imported.braid --report legacy.report.json

braid shell app.braid

# Encrypted database: passphrase from a file (or --passphrase-env / --key-file)
braid create secret.braid --passphrase-file pass.txt
braid query secret.braid "CREATE (p:Person {name: 'Alice'}) RETURN p" --write --passphrase-file pass.txt
braid backup secret.braid secret.backup.braid --passphrase-file pass.txt
braid restore secret.backup.braid restored.braid --passphrase-file pass.txt
braid import legacy.sliccdb encrypted-import.braid --passphrase-file pass.txt
```

## Import behavior

`braid import` uses `BraidDB.Legacy.SliccDb`'s bounded MessagePack reader (`MessagePack 2.5.307`), strict shape/type validation, and explicit limits (64 MiB file, 1M nodes/relations, 10k schemas, 10k properties/entity, 1k labels/entity, 1 MiB strings). The converted destination is an **untyped** `.braid` database; use `BraidDB.Query` text queries or define a POCO model separately. See [`migration-sliccdb.md`](migration-sliccdb.md).

## Caveats

- CLI package itself targets `net10.0`; tests run from the `net10.0`/`net11.0` test project referencing the net10 CLI assembly. Requires the .NET 10 runtime (or newer compatible runtime) for the tool.
- `query` without `--write` is read-only; `CREATE`/`INSERT`/`SET`/`REMOVE`/`DELETE` statements require `--write`. Query text output defaults to tab-separated table text; add `--json` for JSON.
- `shell` reads stdin and writes query rows to stdout; scripted use can pipe lines and terminate with `exit`.
- No telemetry/network calls; errors print code and message (e.g., `BRAID-STOR-005`, `BRAID-CRYPTO-001`).
- Encryption protects data at rest only; it is not a substitute for OS access controls/full-disk encryption or TLS/auth for Studio. Losing the passphrase/key makes data unrecoverable. Passphrase/key files should be permission-restricted; environment variables may be visible to the same user/process trees.
