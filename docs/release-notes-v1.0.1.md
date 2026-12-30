# BraidDB 1.0.1 - Release Notes

BraidDB 1.0.1 is a package rebuild of 1.0.0 that ensures the NuGet packages include the optional at-rest encryption surface. There are no storage-format or public API breaks relative to the 1.0.0 source release.

## What changed

- **Rebuilt all five NuGet packages** (`BraidDB`, `BraidDB.Mapping.Generator`, `BraidDB.Query`, `BraidDB.Cli`, `BraidDB.Legacy.SliccDb`) at version `1.0.1` from the current source.
- **Encryption is included in `BraidDB` 1.0.1:** `BraidEncryptionOptions`, `IBraidKeyProvider`, `BraidKey`, and `BraidCryptoException` are present in the package, together with encryption support for v1 snapshots/WAL, v2 paged storage, backups, restore, and `ReEncryptAsync` key/passphrase rotation.
- **CLI encryption options:** the `braid` tool package `BraidDB.Cli` 1.0.1 includes `--passphrase-file`, `--passphrase-env`, and `--key-file` support for create/info/check/checkpoint/backup/restore/import/query/shell.
- **Legacy import destinations** can be encrypted when converting `.sliccdb`/`.siccdb` files, while the legacy source remains plaintext and unchanged.
- Package metadata and the embedded README were refreshed for `1.0.1`.

## Upgrade

Update all BraidDB package references and the CLI tool to `1.0.1`:

```powershell
dotnet add package BraidDB --version 1.0.1
dotnet add package BraidDB.Mapping.Generator --version 1.0.1
dotnet add package BraidDB.Query --version 1.0.1
dotnet add package BraidDB.Legacy.SliccDb --version 1.0.1
dotnet tool update --global BraidDB.Cli --version 1.0.1
```

Existing plaintext `.braid` files remain compatible. Encrypted files require the `BraidEncryptionOptions` used to create them on every open, backup, and restore. Encryption remains opt-in; losing the passphrase/key is unrecoverable, and there is no TLS/server authentication/RBAC or FIPS claim.

## Verification

- Release build, `net10.0` and `net11.0` test runs, format verification, and dependency vulnerability audit completed for the `1.0.1` source state.
- Packed packages validated from an isolated package cache, including a compile/run smoke test using `BraidEncryptionOptions` and `IBraidKeyProvider` from the `BraidDB` 1.0.1 package.
- `BraidDB.Cli` 1.0.1 installed as a dotnet tool and verified for basic command and encryption-option availability.

## Known limitations

See the [1.0.0 release notes](release-notes-v1.0.0.md) and the [Versioning and Support Policy](versioning-and-support.md). The optional text surface remains a **Cypher-compatible, GQL-aligned subset**; no GQL or SQL/PGQ certification is claimed.
