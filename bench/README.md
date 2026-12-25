# BraidDB Benchmarks and Harnesses

These standalone harnesses are development/verification tools (not shipped packages). Build from the repository root with .NET SDK 11.0.101 / .NET 10 runtime.

| Harness | Purpose | Local command |
|---|---|---|
| `bench/BraidDB.Benchmarks` | Public-API W1 ingest, W2 1-3 hop expansions, W3 key/indexed lookup, W4 sequential vs concurrent group commit, W7 readers+writer+checkpoint smoke; JSON + markdown report | `dotnet run --project bench/BraidDB.Benchmarks -c Release -- --nodes 1000 --edges 4000 --iterations 20 --writers 8 --out artifacts/bench-smoke.json` |
| `tools/bench/W6MemoryBench` | Paged-engine W6 larger-than-memory smoke (bounded cache, dataset >1.5x budget, read/update/checkpoint/compact/backup/restore; add `--encrypt` for AEAD at-rest mode) | `dotnet run --project tools/bench/W6MemoryBench -c Release -- --budget-mb 2 --nodes 1600 --value-bytes 2500 --updates 20 --out artifacts/w6-smoke.json` |
| `tools/bench/StorageTuningBench` | Clone/mutation allocation, reopen heap/time, bounded WAL tuning | `dotnet run --project tools/bench/StorageTuningBench -c Release` |
| `tools/bench/GroupCommitBench` | Direct WAL queue GroupCommit full-durability scaling | `dotnet run --project tools/bench/GroupCommitBench -c Release` |
| `tools/faults/ProcessKillMatrix` | Real child-process kill/reopen/idempotence matrix | `dotnet run --project tools/faults/ProcessKillMatrix -c Release -- 40` |
| `tools/fuzz/{StorageFuzz,QueryFuzz,LegacyImportFuzz}` | Deterministic codec/WAL/parser/executor/legacy-reader fuzz smoke drivers | see tool sources/arguments, e.g. `dotnet run --project tools/fuzz/StorageFuzz/StorageFuzz.csproj -c Release -- fixtures/storage-fuzz 5000` |

Example local results (for disclosure, not performance-class claims):

- Encrypted W6 comparison (`--encrypt`, 0.25 MiB budget, 800 nodes): compacted/backup 565,248 B vs 499,712 B plaintext (+13.1%).
- Reference-hardware paired baseline runs and full >12 GiB W6 runs are not performed/claimed; treat local timings as smoke evidence only.

Generated benchmark outputs under `artifacts/` or local `results/` folders are not source-controlled.
