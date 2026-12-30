# BraidDB Versioning and Support Policy

| | |
|---|---|
| **Status** | Effective for BraidDB 1.0.x (current release 1.0.1) |
| **Date** | 25 December 2026 |
| **Related** | [`file-format-v1.md`](file-format-v1.md), [`paged-storage.md`](paged-storage.md), [`encryption-guide.md`](encryption-guide.md), [`SECURITY.md`](../SECURITY.md) |

## 1. Package versioning

- BraidDB packages follow **Semantic Versioning 2.0** (`MAJOR.MINOR.PATCH`, optional prerelease suffix for previews).
- **From v1.0:** additive public API and behavior-preserving fixes in minor/patch releases; breaking public API changes require a new major version and a migration guide. Public API is tracked by `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`.
- Package IDs: `BraidDB` (core), `BraidDB.Query`, `BraidDB.Mapping.Generator`, `BraidDB.Cli`, and `BraidDB.Legacy.SliccDb`. The CLI command is `braid`; the tool package is `BraidDB.Cli` because the NuGet ID `braid` is already taken.
- All five packages are released as version `1.0.1`.

## 2. File format versioning

- The `.braid` file format has its own **format major/minor** version, independent of package SemVer (see [`file-format-v1.md`](file-format-v1.md) for v1 snapshot/WAL and [`paged-storage.md`](paged-storage.md) for opt-in paged format major 2).
- `BraidDatabase` writes format major 1 by default. The opt-in `BraidDB.Paged` API uses format major 2; v1 and v2 files are distinct and are not implicitly converted. Within a major, newer minor formats are readable where documented; older engines must not silently open a newer format read-write.
- **Encrypted variants:** opt-in at-rest encryption writes format minor 1 with the encrypted feature flag for v1 and v2 (and a 256-byte crypto metadata block on v1 / metadata in the v2 header page). Plaintext minor-0 files remain byte-compatible; older engines reject encrypted minor-1 files (`UnsupportedFormatException`/corrupt failure, never plaintext fallback). Explicit `ReEncryptAsync` converts plaintext/encrypted files or rotates keys/passphrases; there is no implicit conversion.
- **Encryption keys:** losing the passphrase/key makes encrypted data unrecoverable by design; there is no backdoor. No FIPS 140, hardware-keystore, or network/TLS/auth claim is made; `IBraidKeyProvider` can delegate to an external keystore.
- Unknown newer major versions fail closed with `UnsupportedFormatException`; corrupt files fail closed with `CorruptDatabaseException`.
- Backup files carry the same header/version/checksum validation; restore validates before replacing anything.
- Downgrading a database file is unsupported unless a documented export/import path is used.

## 3. Supported platforms

| Item | Policy |
|---|---|
| **.NET** | Core `net10.0` floor; runs on .NET 10 and .NET 11. Optional `net11.0` target only for measured benefits; never required for v1.0 capability. |
| **OS/architecture** | Windows x64 and Linux x64 are tested for 1.0.x. macOS and arm64 are not verified/claimed. Other platforms only as explicitly documented. |
| **Storage** | Durable v1 and paged v2 modes require a writable local filesystem with OS advisory locks and flush semantics. Network filesystems and folder-sync directories are unsupported. Browser/WASM is in-memory only (if offered); mobile is not release-gating for 1.0. |
| **Runtime dependency** | Core runtime closure is MIT-only (BCL + `System.IO.Hashing` 11.0.1 for 1.0.1). Encryption uses BCL cryptography only. |

## 4. Support and servicing

- Supported releases receive security fixes and high-severity correctness fixes; previous major versions are supported for a documented window after a new major ships.
- Security advisories are triaged when disclosed; High/Critical advisories in shipped dependencies block releases until fixed.
- Security reports follow [`SECURITY.md`](../SECURITY.md).
- Legacy **SliccDB** is a frozen security-only line (0.1.2); it is not the forward product and has no feature roadmap. New work targets BraidDB.

## 5. Deprecation

- Public APIs are marked `[Obsolete]` with a replacement and diagnostic ID for at least one minor release before removal in a major release (post-1.0).
- Package/feature deprecations are documented in release notes; NuGet deprecation points to the replacement package.
- No silent data-format removal; legacy SliccDB import remains a one-way, explicit, read-only path.

## 6. Claims and conformance

- “Cypher-compatible, GQL-aligned subset; see conformance matrix” is the allowed description of the optional text surface. “GQL certified”, “SQL/PGQ compliant”, and “full Cypher” are not claimed.
- Performance claims must reference published benchmark hardware/workloads and methodology; “LadybugDB-class” performance is not claimed for 1.0.x.
