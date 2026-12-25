# Storage fuzz seed corpus

Deterministic seeds for the BraidDB storage codec smoke fuzzer (`tools/fuzz/StorageFuzz`):

| File | Purpose |
|---|---|
| `valid-minimal.braid` | Valid self-contained `.braid` backup file (empty graph, header + mirrored manifest + `BRS1` snapshot). |
| `valid-main-header.bin` | Valid 64-byte `BRAID` header with CRC32. |
| `valid-manifest-slot.bin` | Valid 256-byte `BRM1` manifest slot with CRC32. |
| `minimal-snapshot.bin` | Valid empty `BRS1` snapshot payload. |
| `valid-wal-frame.bin` | Valid `BRWL` WAL header + one `BRW1` committed frame. |
| `torn-wal-tail.bin` | Valid WAL plus a truncated second frame (torn tail case). |
| `corrupt-wal-header.bin` | WAL header with bad CRC followed by a frame. |
| `corrupt-wal-frame.bin` | WAL header + frame with bad payload CRC. |

Regenerate / run smoke:

```powershell
dotnet run --project tools\fuzz\StorageFuzz\StorageFuzz.csproj -c Release -- --generate fixtures\storage-fuzz
dotnet run --project tools\fuzz\StorageFuzz\StorageFuzz.csproj -c Release -- fixtures\storage-fuzz 5000
```

The smoke target decodes structural headers, manifests, snapshots, catalogs, and WAL frames for every seed and deterministic mutations (bit flips, truncation, appends, byte replacements, prefix/payload garbage); malformed inputs must fail with expected validation exceptions and never crash the process. This is a deterministic smoke budget, not a long-running libFuzzer campaign.
