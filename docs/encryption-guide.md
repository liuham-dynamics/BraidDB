# BraidDB Encryption Guide

| | |
|---|---|
| **Status** | Optional at-rest encryption (format minor 1); **not independently audited, not FIPS certified** |
| **Date** | 25 December 2026 |
| **Audience** | Application developers, CLI/Studio users, operators |
| **Related** | [Quickstart](quickstart.md), [CLI reference](cli-reference.md), [Paged storage](paged-storage.md), [File format v1](file-format-v1.md), [Security](../SECURITY.md) |

## 0. Prerequisites

Reference the `BraidDB` package, version `1.0.1` or later in the 1.0.x line (see [Quickstart section 1](quickstart.md#1-prerequisites-and-reference-the-packages) for NuGet or project-reference setup). The optional at-rest encryption API is included in the `BraidDB` 1.0.1 package. The v1 example below also uses `BraidDB.Query` for its `CREATE` statement; add that optional package or replace the query with your POCO model and `IWriteSession` calls if you only reference `BraidDB`. Paged examples use the `BraidDB.Paged` namespace included in `BraidDB`. The CLI examples require the `BraidDB.Cli` tool (install as a dotnet tool or run from source as described in the [CLI reference](cli-reference.md#installing-and-running)).

## 1. Is encryption required?

**No. Encryption is opt-in and plaintext remains the default.** Supply `BraidEncryptionOptions` only for databases, backups, or converted imports that need at-rest confidentiality. If you do not need application-level encryption, use OS file permissions/ACLs and full-disk encryption.

## 2. What is protected

With encryption enabled, BraidDB protects persistent database artifacts with AES-256-GCM:

- v1 `BraidDatabase`: snapshots, WAL frame payloads, and self-contained backups;
- v2 `BraidDB.Paged`: data/overflow/index/catalog pages, paged WAL payloads, compaction output, and backups;
- transient backup/restore/compaction/re-encryption outputs (no plaintext temporary database files);
- explicit re-encryption/key rotation output (`ReEncryptAsync`).

Visible (not confidential) metadata includes format magic/version/flags, database UUID, key ID/version, KDF salt/iteration parameters, wrapped-DEK ciphertext/tag, page/frame identities and lengths, manifest generation/LSN/offset fields, and ciphertext lengths. File names/paths and sizes are also visible to anyone with filesystem access. Property values, record contents, indexes, and transaction payloads are encrypted.

## 3. Choosing key material

`BraidEncryptionOptions` requires **exactly one** source:

| Source | Use when | Notes |
|---|---|---|
| `Passphrase` | Interactive/local application use | PBKDF2-HMAC-SHA256 with per-file random 16-byte salt; `KdfIterations` default 600,000 (accepted 10,000-10,000,000). Use a strong unique passphrase. |
| `Key` | Caller already holds a 32-byte key | Raw 256-bit AES key; copied internally on use. Store it separately from the database/backups. |
| `KeyProvider` (`IBraidKeyProvider`) | External key store/secret manager/HSM adapter | Provider receives stored `KeyId`/`KeyVersion` and returns matching 32-byte material (`BraidKey`). `KeyId` defaults to `"default"`; `KeyVersion` defaults to 1. |

Each encrypted file gets a fresh random 256-bit data-encryption key (DEK), wrapped under the key-encryption key derived from the selected source. Key/nonce reuse across files is avoided by fresh per-file DEKs and deterministic domain/unique-id nonces. Cryptographic building blocks are BCL `System.Security.Cryptography` only; no extra package is required.

## 4. v1 API (`BraidDatabase`)

```csharp
using BraidDB;
using BraidDB.Query; // optional text-query package; used only for the CREATE statement below

var encryption = new BraidEncryptionOptions { Passphrase = "use-a-strong-unique-passphrase" };

await using (var db = await BraidDatabase.OpenAsync("encrypted.braid", new BraidOptions { Encryption = encryption }))
{
    await db.QueryAsync("CREATE (p:Person {name: 'Alice'}) RETURN p");
    await db.CheckpointAsync();
    await db.BackupAsync("encrypted.backup.braid");
}

// The writer is closed; now open the same file read-only with matching options.
await using (var readOnly = await BraidDatabase.OpenReadOnlyAsync("encrypted.braid", new BraidOptions { Encryption = encryption }))
{
    _ = await readOnly.CheckAsync();
}

await BraidDatabase.RestoreAsync("encrypted.backup.braid", "restored.braid", new BraidOptions { Encryption = encryption });
```

- Creating a new file with `Encryption` writes encrypted format minor 1; opening an existing plaintext file with `Encryption` fails with `BRAID-CRYPTO-003`.
- Opening an encrypted file without `Encryption` fails with `BRAID-CRYPTO-002`; a wrong passphrase/key or tampered metadata/ciphertext fails with `BRAID-CRYPTO-001`.
- `BackupAsync` on an encrypted database writes an encrypted backup (fresh DEK/metadata). Restore requires the matching options.
- Read-only opens still verify the key/authenticated metadata and refuse writes. A read-write open holds an exclusive file lock, so dispose it before opening another instance on the same file.

### Explicit conversion, rotation, and decryption

```csharp
// Change passphrase/key or convert plaintext <-> encrypted. Destination must not exist.
await BraidDatabase.ReEncryptAsync(
    "encrypted.braid",
    "encrypted.rotated.braid",
    sourceOptions: new BraidOptions { Encryption = encryption },
    destinationOptions: new BraidOptions { Encryption = new BraidEncryptionOptions { Passphrase = "new passphrase" } });

// Explicit decrypt/convert to plaintext (destinationOptions without Encryption):
await BraidDatabase.ReEncryptAsync("encrypted.braid", "encrypted.plain.braid", new BraidOptions { Encryption = encryption }, destinationOptions: null);
```

There is no implicit encryption or decryption during normal open; conversion is explicit.

## 5. v2 paged API (`BraidDB.Paged`)

```csharp
using BraidDB;
using BraidDB.Paged;

var options = new PagedGraphOptions
{
    MemoryBudgetBytes = 16L * 1024 * 1024,
    Encryption = new BraidEncryptionOptions { Passphrase = "use-a-strong-unique-passphrase" }
};

await using (var db = await PagedGraphDatabase.OpenAsync("large.braid", options))
{
    await using (var tx = await db.BeginWriteAsync())
    {
        var id = tx.AllocateNodeId();
        tx.PutNode(new PagedNode(id, 1, [1], new Dictionary<int, BraidDB.Values.GraphValue> { [1] = BraidDB.Values.GraphValue.From("Alice") }, 1));
        await tx.CommitAsync();
    }
    await db.CheckpointAsync();
    await db.BackupAsync("large.backup.braid");
}

await PagedGraphDatabase.RestoreAsync("large.backup.braid", "large.restored.braid", options);
// Open the restored file read-only only after the writer is closed and the file is checkpointed.
await using var readOnly = await PagedGraphDatabase.OpenAsync("large.restored.braid", options, readOnly: true);
if (!readOnly.ScanNodesByLabel(1).Any()) throw new InvalidOperationException("expected restored node");
```

- Encrypted paged files use format minor 1 with a 256-byte authenticated metadata block in the header page, keyed manifest MACs, per-page AEAD (16-byte tag; authenticated payload capacity 4048 bytes instead of 4064), and authenticated paged WAL frames.
- Compaction and backup preserve encryption with fresh DEKs; read-only opens verify the key and decrypt only pages loaded into the bounded cache. Read-only open fails with `BRAID-STOR-005` when uncheckpointed paged WAL exists, so close/checkpoint the writer first. The paged engine does not take an OS file lock in this RC; do not open a writer and readers on the same file concurrently.
- `PagedGraphDatabase.ReEncryptAsync(source, destination, sourceOptions, destinationOptions)` explicitly converts or rotates keys/passphrases; destination must not exist.
- Plaintext paged files remain byte-compatible; supplying encryption options for a plaintext paged file fails with `BRAID-CRYPTO-003`.
- The paged API is untyped/dictionary-encoded: label ids, property ids, and `GraphValue` values are supplied by the caller; no POCO mapping or text query runs over paged files.

### Custom key provider example

```csharp
using BraidDB;
using BraidDB.Paged;

public sealed class MyKeyProvider : IBraidKeyProvider
{
    public BraidKey GetKey(string keyId, int keyVersion, CancellationToken cancellationToken = default)
    {
        // Load the 32-byte key from your secret manager/vault; never log the material.
        byte[] keyMaterial = LoadKeyFromSecretStore(keyId, keyVersion); // your implementation
        return new BraidKey(keyId, keyVersion, keyMaterial);
    }

    private static byte[] LoadKeyFromSecretStore(string keyId, int keyVersion) => throw new NotImplementedException();
}

var providerOptions = new PagedGraphOptions
{
    Encryption = new BraidEncryptionOptions
    {
        KeyProvider = new MyKeyProvider(),
        KeyId = "orders-db",
        KeyVersion = 1
    }
};
```

- The provider must return exactly 32 bytes and echo the requested `KeyId`/`KeyVersion`; mismatches fail with `BRAID-CRYPTO-004`. Backups/compaction retain the same key ID/version and metadata so reopening calls the provider with those values.

## 6. CLI (`braid`)

All database commands accept encryption inputs; raw secrets are never accepted as command-line arguments or printed in output/errors.

| Option | Meaning |
|---|---|
| `--passphrase-file <path>` | Use the first line of a UTF-8 file as the passphrase; restrict file permissions. |
| `--passphrase-env <VAR>` | Read the passphrase from the named environment variable (may be visible to same-user processes). |
| `--key-file <path>` | Read a 32-byte raw key, or Base64/64-hex text decoding to 32 bytes. |

```powershell
braid create secret.braid --passphrase-file pass.txt
braid query secret.braid "CREATE (p:Person {name: 'Alice'}) RETURN p" --write --passphrase-file pass.txt
braid query secret.braid "MATCH (p:Person) RETURN p.name AS name" --passphrase-env BRAID_PASSPHRASE
braid backup secret.braid secret.backup.braid --passphrase-file pass.txt
braid restore secret.backup.braid restored.braid --passphrase-file pass.txt
braid import legacy.sliccdb imported-encrypted.braid --passphrase-file pass.txt
braid create keyed.braid --key-file key.bin
```

- `braid restore` requires encryption options when the backup is encrypted.
- `braid import --dry-run` inspects only the plaintext legacy source; conversion encrypts only the destination when options are supplied. The legacy source is never modified or encrypted in place.
- `braid backup` of an encrypted database stays encrypted; of a plaintext database stays plaintext.

### CLI examples in this guide assume `braid` is on `PATH`

Install the packed tool into a local directory (`dotnet tool install BraidDB.Cli --version 1.0.1 --tool-path .\tools\braid ...`) or run from source with `dotnet run --project src\BraidDB.Cli\BraidDB.Cli.csproj -c Release -- <command>`; see [CLI Reference](cli-reference.md#installing-and-running). Pass `--passphrase-file`, `--passphrase-env`, or `--key-file` on every command that opens an encrypted database or backup.

## 7. Studio

Local BraidDB Studio (`studio/BraidDB.Studio`) has optional passphrase fields for database open and legacy import destination encryption. The passphrase is sent only to the loopback HTTP API and is not echoed or persisted. Studio is a loopback-only local tool with **no authentication/TLS**; do not expose it to untrusted interfaces. It has no restore/re-encrypt UI; use the API or CLI for rotation/restore.

## 8. Error codes and troubleshooting

| Code | Meaning / action |
|---|---|
| `BRAID-CRYPTO-001` | Wrong key/passphrase, or tampered/truncated metadata, manifest, snapshot, WAL, or page ciphertext. Verify key material and restore from a known-good encrypted backup. |
| `BRAID-CRYPTO-002` | Encrypted database/backup opened without encryption options. Supply the matching passphrase/key/provider. |
| `BRAID-CRYPTO-003` | Encryption options supplied for an unencrypted database/backup. Omit `Encryption` or explicitly convert with `ReEncryptAsync`. |
| `BRAID-CRYPTO-004` | Invalid encryption configuration (multiple/zero sources, bad key length, iterations outside 10,000-10,000,000, provider returned wrong ID/version or non-32-byte key, KDF source mismatch). |
| `BRAID-CRYPTO-006` | Re-encryption source/destination invalid (same path, destination already exists, or missing source). |
| `BRAID-CRYPTO-005` | Reserved for future unsupported encryption format revisions (not emitted by 1.0 RC). |

No backdoor or recovery key exists. If the passphrase/key is lost, the database and backups cannot be recovered; there is no plaintext fallback or silent downgrade.

### Common integration mistakes

- **Opening an encrypted file without options on a later command/open:** each CLI command and every `BraidDatabase`/`PagedGraphDatabase` open must receive the same `Encryption` options (or key source) used to create the file. Do not expect the API/CLI to remember a passphrase between processes.
- **Opening a plaintext file with `Encryption` set:** fails `BRAID-CRYPTO-003`; remove the option or convert explicitly with `ReEncryptAsync`.
- **Keeping a writer open while opening read-only:** v1 `BraidDatabase` excludes other opens via its file lock; dispose/close the writer first. Paged read-only opens require a checkpointed file with no uncheckpointed WAL frames.
- **Forgetting the optional package:** `QueryAsync` text calls require `BraidDB.Query`; POCO/fluent code requires only `BraidDB` (and `BraidDB.Mapping.Generator` for attributes/generated model).
- **Backup vs conversion:** `BackupAsync` preserves the source encryption (plaintext stays plaintext; encrypted stays encrypted). To change encryption or encrypt an existing plaintext database, use `ReEncryptAsync`.

## 9. Key management and operational rules

- Store keys/passphrases separately from the database and its backups; back up the key using your organization's secret-management process.
- Keep encrypted backups encrypted end-to-end; restoring requires the same source key unless you explicitly converted the backup.
- Rotate by creating a new destination with `ReEncryptAsync` from a checkpointed/closed source (paged sources must not have uncheckpointed WAL frames when opened read-only), verify the new file, then retire old files/backups according to your retention policy. Re-encryption does not erase old copies on disk/backups/memory.
- Use `IBraidKeyProvider` to integrate an external keystore/HSM; hardware key storage is not built into core.
- Encryption does not replace OS access controls. It does not protect data from a process running with your key/plaintext in memory, from logs you write yourself, or from someone who can read command output/input.

## 10. Compatibility, overhead, and limitations

- **Format:** encrypted v1 files use format major 1/minor 1 + encrypted feature flag (64-byte header + 256-byte crypto block + manifests at 320 + data at 832); encrypted v2 files use major 2/minor 1 + encrypted flag with crypto metadata at offset 576 in header page 0. Plaintext minor-0 files remain byte-compatible; older engines reject encrypted files (they do not silently open them as plaintext).
- **No implicit conversion/downgrade:** use `ReEncryptAsync`; encrypted files cannot be opened by engines without encryption support.
- **Performance/size:** AEAD adds 16 bytes per encrypted snapshot/WAL payload/page; v2 encrypted page payload capacity is 4048 bytes. Local W6 comparison (0.25 MiB budget, 800 nodes): compacted/backup 565,248 B encrypted vs 499,712 B plaintext (+13.1%), initial file +2.4%; single local smoke runs, not a performance-class claim.
- **Out of scope / non-claims:** no TLS/network authentication/RBAC, no hardware keystore integration, no FIPS 140 certification, no guarantee of secure erasure of old copies/media, and best-effort managed-memory zeroization only. Whole-file rollback to an older valid encrypted copy is not detectable without an external monotonic/version anchor (in-file page/frame/manifest tamper and cross-file reuse are detected).
- **Verification scope:** 10 `EncryptionTests` plus full local suite 183/183 on net10.0/net11.0 on Windows x64 and Linux x64 Docker, including fault-injection, tamper, wrong/missing key, CLI, Studio, importer, and encrypted W6 checks; no independent external audit is claimed.
