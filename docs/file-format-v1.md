# BraidDB Native File Format v1

| | |
|---|---|
| **Status** | Implemented in BraidDB 1.0.0, including deterministic fault-injection/process-kill matrices and tuning verification |
| **Date** | 25 December 2026 |
| **Related** | [`paged-storage.md`](paged-storage.md), [`encryption-guide.md`](encryption-guide.md); `src/BraidDB/Internal/Storage/` |

All multi-byte integers are little-endian. Checksums use **CRC32** from `System.IO.Hashing` 11.0.1 (not CRC32C). All decoders validate lengths, counts, ranges, magic, and checksums before allocation and fail closed. Network filesystems, folder-sync paths, and copying only `name.braid` while a WAL exists are unsupported.

> **Format major 2 (paged) note:** this document describes the default v1 snapshot/WAL format (major 1, `BraidDatabase`). The opt-in `BraidDB.Paged` API (`PagedGraphDatabase`) uses a separate paged COW format major 2 with its own 4 KiB pages/dual manifest/page-redo WAL; see [`paged-storage.md`](paged-storage.md). The two formats are distinct and are not implicitly converted.

> **Encrypted v1 variant (minor 1):** optional at-rest encryption adds a 256-byte authenticated crypto metadata block between the 64-byte header and the two manifest slots, sets format minor 1 and the `Encrypted` feature flag (bit 2), keeps plaintext files byte-compatible at minor 0, and encrypts snapshots/WAL payloads with AES-256-GCM. See section 9 below and [`paged-storage.md`](paged-storage.md) for the v2 encrypted layout.

## 1. Files

| File | Role |
|---|---|
| `name.braid` | Main database: 64-byte header, two 256-byte manifest slots, then one or more immutable snapshot payloads appended at 8-byte-aligned offsets. |
| `name.braid-wal` | Write-ahead log: 32-byte header followed by self-contained CRC32 transaction frames. |
| `name.braid-lock` | Local OS sharing lock: a read-write owner opens it exclusively (`FileShare.None`); read-only sessions use a shared read lock. |
| `name.braid-restore` | Transient restore marker present only while an interrupted restore may leave the new main file beside the replaced database's stale WAL; removed by read-write recovery cleanup. |
| `name.braid.tmp`, `name.braid-wal.tmp`, `name.braid-restore.tmp` | Transient atomic-creation temp files (moved into place with flush-before-replace). |

## 2. Main header (64 bytes)

| Offset | Size | Field |
|---|---|---|
| 0 | 5 | Magic ASCII `BRAID` |
| 5 | 1 | Format major (`1`) |
| 6 | 1 | Format minor (`0`) |
| 7 | 1 | Feature flags (bit 0 = WAL/snapshot v1) |
| 8 | 16 | Database UUID (`Guid` bytes) |
| 24 | 4 | Reserved zero |
| 28 | 4 | CRC32 of bytes 0..27 |
| 32 | 32 | Reserved zero padding |

A newer major or minor version fails with `UnsupportedFormatException`; invalid magic/checksum/short file fails with `CorruptDatabaseException` and never opens as an empty database.

## 3. Manifest slots (two × 256 bytes at offsets 64 and 320)

| Offset in slot | Size | Field |
|---|---|---|
| 0 | 4 | Magic ASCII `BRM1` |
| 4 | 8 | Generation (uint64, starts at 1) |
| 12 | 8 | Checkpoint LSN (int64) |
| 20 | 8 | Snapshot offset (int64, >= 576) |
| 28 | 4 | Snapshot length (int32, <= 256 MiB) |
| 32 | 4 | Snapshot CRC32 |
| 36 | 216 | Reserved zero |
| 252 | 4 | CRC32 of bytes 0..251 |

Open decodes both slots and chooses the highest valid generation (higher slot index only as tie-break). Snapshot offset/length must be within file bounds and snapshot CRC must match; otherwise open fails closed. Checkpoint writes the new snapshot, flushes it, writes the primary new-generation slot and flushes, then mirrors the same generation into the second slot and flushes. Only after both slots are durable is the WAL reset. Consequently a torn primary slot leaves the previous manifest plus the intact WAL for recovery; after WAL reset either slot can be torn without losing the checkpoint.

## 4. Snapshot payload

Snapshot starts with `BRS1`, version `1`, three reserved bytes, then:

- checkpoint LSN (int64), node/relationship high-water marks (uint64 × 2);
- catalog length (int32) + `ModelCatalog.ToBytes()` bytes (empty for untyped databases);
- label dictionary table, relationship-type dictionary table, property-key table (each: count + length-prefixed strict UTF-8 strings; IDs are 1-based positions);
- node count (int32), then each node: ID (uint64), version LSN (int64), primary label ID (int32), sorted label IDs (count + int32 each), property map (count + `(propertyID int32, byteLength int32, GraphValueCodec bytes)` each);
- relationship count (int32), then each relationship: ID (uint64), version LSN (int64), type ID (int32), source node ID (uint64), target node ID (uint64), property map.

Limits: snapshot <= 256 MiB, catalog <= 64 MiB, one million nodes/relationships per snapshot, one million properties/labels per entity, string <= 1 MiB, graph value <= 32 MiB. On load, stored dictionary names are remapped into the current runtime dictionaries and catalog compatibility is checked with `ModelCompatibilityValidator` (identical, additive optional properties/labels/indexes/new types, Closed→Open allowed; incompatible or missing-model opens fail closed). Indexes are rebuilt from records; IDs continue from persisted high-water marks.

## 5. WAL header and frame

WAL header (32 bytes): magic `BRWL`, version `1`, reserved 3 bytes, database UUID at offset 8, reserved, CRC32 of bytes 0..27 at offset 28. UUID must match the main header.

Each frame:
- 32-byte frame header: magic `BRW1`, payload length (int32 <= 64 MiB), frame LSN (int64), previous frame LSN (int64), payload CRC32, header CRC32 (bytes 0..27);
- payload: transaction count (1…4096), label/type/property-key dictionary name tables, then per transaction: begin marker `1`, transaction LSN (int64), operation count, operations, terminator (`2` commit / `3` abort).

Operation records: `10` PutNode (full node record), `11` DeleteNode (node ID), `12` PutRelationship (full relationship record), `13` DeleteRelationship (relationship ID). `PutNode`/`PutRelationship` carry complete labels and properties, so whole-entity redo covers insert, label, and property set/remove semantics; transaction boundaries are the begin/commit/abort markers. Model catalog/index/constraint changes are model-open compatibility operations persisted through the atomic checkpoint/manifest path rather than dedicated WAL opcodes. Property values use `GraphValueCodec`. Frame LSNs are contiguous (`next == previous + 1`), `prevLsn` equals the previous frame's LSN (the checkpoint LSN for the first frame after a checkpoint). A commit with no mutations is a valid frame containing one transaction with zero operations.

## 6. Commit, recovery, checkpoint

- **Commit (serialised staging + pending overlay + group commit):** a write session clones the current staged head, stages private changes, and validates constraints/indexes. On commit it sets the next version, stages its snapshot as pending, enqueues logical WAL records into the bounded queue, releases the writer ticket, and awaits durable acknowledgement. A single background WAL writer thread batches pending transactions up to `MaxBatchTxns`/`MaxBatchBytes` after a `MaxBatchDelayMs` window, encodes one CRC32 WAL frame per transaction, writes the batch, and flushes once according to durability mode. `DurabilityMode.Full` flushes to disk before acknowledgements become visible; `Normal` flushes to the OS without per-commit disk fsync and flushes at checkpoint/close; `None` records no flush guarantee. The next serialised writer reads the staged head including earlier staged-but-not-yet-durable transactions; readers only observe durable `_published` snapshots, published in commit/LSN order after the WAL append/flush succeeds. Queue-full waits/acks time out with `DatabaseBusyException` after `BusyTimeoutMs`; I/O failures put the storage engine in a failed state (`DurabilityException`) and nothing in the failed batch is published. Cancellation before WAL start removes and rolls back a staged commit when no successor writer has begun from that staged head; once a successor depends on it, that commit proceeds to its durable outcome. Snapshots are copy-on-write persistent (`GraphSnapshot.Clone()` is O(1) and a single-entity mutation does not copy or scan the whole graph). The storage queue supports concurrent pre-assigned commits.
- **Recovery:** validate header and manifests → load/validate/remap snapshot → validate WAL header/UUID → scan frames: incomplete/invalid tail stops scanning and is truncated only after valid frames before it are applied; valid frames with `lsn > checkpointLsn` must form a contiguous prev-LSN chain and are applied (dictionaries first, then committed transactions; aborted transactions are skipped); malformed checksum-valid frames or semantic apply failures raise `CorruptDatabaseException`. If the WAL UUID does not match the main header, open fails closed unless the restore marker proves an interrupted restore (`name.braid-restore` present): in that case the new main file is self-contained and the stale WAL is ignored (read-only) or deleted/replaced with a fresh WAL header and the marker removed (read-write). Recovery is idempotent and reports replayed transaction count via instrumentation. The torn tail is never applied partially.
- **Checkpoint:** encode current visible snapshot + current model catalog, append/flush at aligned main-file offset, write/mirror alternating manifest generation with `checkpointLsn`, then atomically replace the WAL with a header-only file (`MoveReplace` of a flushed temp header). Triggered manually (`CheckpointAsync`), in a background task when encoded WAL bytes reach `CheckpointThresholdBytes`, by backup when uncheckpointed WAL exists, by non-destructive repair, or on clean close when uncheckpointed WAL exists (a no-op close does not create an empty snapshot generation). Before capturing the snapshot, the writer gate is held and in-flight staged commits are drained/durable-published. Multiple writers/readers are serialised through the database writer gate; in-memory snapshots pin state, so WAL reclamation does not affect active readers.
- **Backup/restore:** `BackupAsync(path)` writes a self-contained valid main file (header + manifest + snapshot, no WAL). `RestoreAsync(backup, destination)` validates header/manifest/snapshot CRC/catalog and atomically replaces a closed destination after acquiring the destination lock: it flushes the staged main file, flushes/moves a `-restore` marker, replaces the main file with `MoveReplace`, deletes stale destination WAL, then removes the marker. A crash between main replacement and WAL deletion is recovered by the marker rule above. `CheckAsync` reports structural/WAL-chain health and recovered counts; `RepairAsync` is non-destructive — it validates health and rebuilds/compacts via checkpoint, and refuses to discard corrupt committed data.

## 7. Compatibility policy

- Format version is independent of package SemVer. v1.0 writes format `1.0`; older engines reject newer major/minor (`UnsupportedFormatException`) rather than silently opening read-write.
- Unknown feature flags fail closed. Destructive migrations remain explicit user/tool operations; legacy SliccDB import is one-way/read-only.
- Catalog compatibility uses the same model rules as runtime compatibility: additive optional properties, additional labels, new indexes (non-unique), and new types are allowed; key/type/endpoint changes, removals, new required/unique constraints, and Open to Closed changes require a validated migration and fail with `ModelMismatchException`.

## 8. Verification notes

- Format v1 is exercised by deterministic fault injection at every WAL write/flush, checkpoint snapshot/manifest/WAL-reset/open-WAL boundary, backup temp write/flush/move, and restore marker/main-switch/WAL-delete/marker-cleanup boundary (crash, torn, disk-full, I/O error); torn WAL-prefix matrix; and a real child-process kill/reopen/idempotence harness (`tools/faults/ProcessKillMatrix`).
- Storage tuning defaults and bounded-memory characteristics are documented in the source/test defaults and release notes; long-running fuzz/soak campaigns remain CI/community work.

## 9. Encrypted v1 variant (format minor 1)

Encrypted v1 files remain format major 1 and set format minor 1 with feature flag bit 2 (`Encrypted`); plaintext files remain minor 0. Layout:

| Offset | Size | Content |
|---|---|---|
| 0 | 64 | Main header (same fields as §2; minor 1, feature flags include encrypted; CRC32 over bytes 0..27) |
| 64 | 256 | Crypto metadata block (`BRCE`, version 1) |
| 320 | 2 × 256 | Manifest slots (§3; keyed HMAC in reserved bytes 36..67 plus CRC32) |
| 832 | rest | Appended snapshot regions (AEAD ciphertext) |

Crypto metadata (256 bytes): magic `BRCE` (4), version 1 (1), KDF id (1: PBKDF2-HMAC-SHA256 passphrase or 2: external 256-bit key/provider), reserved zeros (2), key version int32 (4), KDF iteration count int32 (4; 0 for external key), key ID length uint16 (2), reserved zeros (2), per-file salt (16), wrap nonce (12), wrapped DEK (32-byte ciphertext + 16-byte AES-GCM tag = 48), header keyed HMAC-SHA256 (32), key ID UTF-8 (up to 64 bytes), reserved zero padding to 256. Reserved bytes and key-ID padding are validated.

- **Key envelope:** each encrypted file has a fresh random 256-bit DEK; it is wrapped with AES-256-GCM under a KEK (PBKDF2-HMAC-SHA256 with per-file salt and 10,000–10,000,000 iterations, default 600,000; external raw 256-bit key/provider). Wrapped-DEK AAD covers the 64-byte header, metadata prefix, and key ID. A keyed header HMAC (derived from the DEK) authenticates header + metadata prefix and detects tampering after unwrap. Wrong key/passphrase or tampered metadata/manifest fails with `BraidCryptoException BRAID-CRYPTO-001`.
- **Nonces and AAD:** deterministic 12-byte nonce = domain byte + 3 zero bytes + 64-bit unique id (domain 1 = snapshot generation, 2 = WAL frame LSN; per-file fresh DEK prevents cross-file reuse). AAD binds domain, database UUID, id, and for snapshots the checkpoint LSN, for WAL frames `prevLsn`.
- **Snapshots:** snapshot regions store `ciphertext || 16-byte tag` (length = plaintext length + 16); manifest `SnapshotLength`/`SnapshotCrc32` cover the stored ciphertext; manifest fields and a keyed HMAC identify the authenticated generation/checkpoint LSN.
- **WAL:** frame payload is `ciphertext || 16-byte tag` encrypted with domain 2/nonce from LSN; frame header payload length/CRC32 cover stored ciphertext; decryption uses AAD binding UUID/LSN/prevLsn. WAL header layout is unchanged; UUID/CRC/version checks remain.
- **Backups/restore:** encrypted backups use the same layout with a new UUID, fresh DEK, and re-wrapped metadata; encrypted backups validate only with the right encryption options. Plaintext backups remain plaintext. Explicit `ReEncryptAsync` writes a new destination (plaintext↔encrypted or key rotation); no silent conversion.
- **Limits:** snapshots ≤256 MiB plaintext (+16 bytes ciphertext); WAL frame payload ≤64 MiB plaintext (+16 bytes); header/metadata/manifest sizes fixed. Wrong/missing key, tampering, plaintext downgrade attempts fail closed; key/passphrase loss is unrecoverable.
