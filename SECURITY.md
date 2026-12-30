# Security Policy - BraidDB

| | |
|---|---|
| **Status** | BraidDB 1.0.x security model and local review complete; no independent external audit is claimed |
| **Date** | 25 December 2026 |
| **Related** | [`docs/encryption-guide.md`](docs/encryption-guide.md), [`docs/file-format-v1.md`](docs/file-format-v1.md), [`docs/versioning-and-support.md`](docs/versioning-and-support.md) |

## Supported versions

| Product/version | Status |
|---|---|
| **BraidDB 1.0.x** | Supported release line |
| **SliccDB 0.1.2** | Frozen legacy security-only patch (separate legacy package); do not open untrusted or corrupt `.sliccdb`/`.siccdb` files. Migrate to BraidDB via `BraidDB.Legacy.SliccDb` |
| SliccDB <= 0.1.1 | **Unsupported** - contains vulnerable `MessagePack` 2.3.85 and silent data-loss behaviour; upgrade to 0.1.2 or migrate to BraidDB |

## Reporting a vulnerability

- Use **GitHub private vulnerability reporting** (Security tab -> Report a vulnerability) for this repository. Do not open public issues containing exploit details.
- Include: affected version/commit, component, reproduction steps or proof-of-concept, impact, and any known mitigation. Do not include real user data or secrets.
- Reports are handled through coordinated disclosure; fixes are released as patch versions and credited in release notes unless you prefer to remain anonymous.

## Security model and guarantees

- **Embedded library:** no network listener, authentication, or remote surface is built into core. Do not expose database files directly to untrusted users; use a separately designed server adapter if needed.
- **Untrusted files:** `.braid`, legacy `.sliccdb`/`.siccdb`, backup, and import files are untrusted input. Core validates magic/version/lengths/counts/depths before allocation, verifies checksums, fails closed on corruption, and never silently replaces a corrupt database with an empty one. The legacy importer uses a bounded strict MessagePack 2.5.307 reader; Legacy SliccDB 0.1.2 is patched but its obsolete design still has known limitations; migrate data.
- **Local filesystem:** durable mode requires a local filesystem with working OS advisory locks and flush semantics. Network filesystems/folder-sync paths are unsupported. Read-only mode is not a filesystem sandbox.
- **At rest (optional):** opt-in `BraidEncryptionOptions` encrypts v1 snapshots/WAL/backups and v2 paged pages/WAL/backups with AES-256-GCM, per-file fresh 256-bit DEKs, PBKDF2-HMAC-SHA256 passphrase or caller-supplied key/provider, deterministic domain/id nonces, and AAD/keyed-MAC bound headers/manifests. Unencrypted storage remains the default. Key/passphrase loss is unrecoverable; there is no backdoor, no TLS/network authentication/RBAC, no FIPS 140 claim, and best-effort key zeroization only. Whole-file rollback to an older valid encrypted copy requires an external anchor to detect; use OS ACLs/full-disk encryption where protection against a live authorized process is needed. See [`docs/encryption-guide.md`](docs/encryption-guide.md).
- **Query and text surface:** parameter binding only, strict resource limits/timeouts/cancellation, no dynamic code/procedure execution, no typeless deserialization. Default variable-length expansion is bounded and edge-unique.
- **Telemetry/privacy:** no telemetry is sent anywhere by default; passive BCL `Meter`/`EventSource` emit only to attached listeners; errors/diagnostics avoid raw property values and secrets by default.
- **Supply chain:** latest stable MIT packages for core; MIT-only core runtime dependency closure; no previews in shipping packages; exact pins + lock files; CI vulnerability audit; SBOM for release 1.0.0 applies to the 1.0.1 package rebuild (same dependency set).

## Dependency and disclosure handling

- Security advisories are triaged when disclosed; High/Critical advisories in shipped dependencies block releases until fixed.
- `MessagePack` 2.3.85 is forbidden (13 advisories); the legacy importer uses `MessagePack` 2.5.307 (latest patched 2.x, MIT, audit clean). `MessagePack` 4.1.1 is not source-compatible with legacy `[Union]` contracts.

## Out of scope (v1.0)

Server authentication/authorization, multi-tenant RBAC, network protocol security (TLS), hardware key stores/HSM integration beyond `IBraidKeyProvider`, and browser/mobile sandbox hardening are out of scope. Optional at-rest encryption covers v1/v2 files, backups, and explicit re-encryption; it does not provide network/server security.
