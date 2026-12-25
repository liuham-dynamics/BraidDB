# BraidDB Studio (local thin UI)

| | |
|---|---|
| **Status** | Local thin web UI over public BraidDB packages; run from source (not packed or published as a package) |
| **Launch** | `dotnet run --project studio/BraidDB.Studio/BraidDB.Studio.csproj -c Release -- --urls http://127.0.0.1:5088` |
| **Tests** | `tests/BraidDB.Tests/StudioTests.cs` (HTTP smoke/acceptance against real `.braid` files) |

## Run locally

Prerequisite: .NET SDK 11.0.101 / .NET 10 runtime (the repository pins the SDK in `global.json`).

```powershell
# From the repository root:
dotnet run --project studio\BraidDB.Studio\BraidDB.Studio.csproj -c Release -- --urls http://127.0.0.1:5088
# Open http://127.0.0.1:5088 in a local browser.
# Stop with Ctrl+C.
```

When `--urls` is omitted, Studio defaults to loopback `http://127.0.0.1:5088`. Only bind loopback addresses; do not use `0.0.0.0`/LAN addresses — there is no authentication or TLS.

Quick usage:

1. Create a database with the CLI/API first or open any existing untyped `.braid` file (typed model databases require their compiled model through the library API, not Studio).
2. Enter the database path (relative paths resolve against the Studio process working directory; absolute paths are safest), optionally enter the encryption passphrase, choose read-write only if you intend to modify data, and click **Open**.
3. Use **Refresh info**, **Load graph preview**, **Run query**, **Create** (simple label + JSON properties), **Checkpoint**, **Backup**, and legacy **Import** / **Dry-run import** buttons. Studio's query surface is the optional text subset; backup of an encrypted database stays encrypted and import can optionally encrypt its destination.

Run the Studio acceptance tests:

```powershell
dotnet test tests\BraidDB.Tests\BraidDB.Tests.csproj -c Release -f net10.0 --filter "FullyQualifiedName~StudioTests"
```

## Features

- Open an existing `.braid` file read-only or read-write (untyped files; typed model files require their compiled model with the public library API).
- Inspect health/counts/version/model via `CheckAsync`/public APIs.
- Load a bounded graph preview (nodes + relationships) through the optional text query surface.
- Run text queries (Cypher-compatible, GQL-aligned subset) with results and mutation summaries.
- Create a node with a simple label and JSON properties (turns into a parameterized `CREATE` statement; values bound as parameters).
- Checkpoint, self-contained backup (encrypted sources produce encrypted backups), legacy `.sliccdb`/`.siccdb` dry-run report and one-way import (with optional encrypted destination).
- Optional passphrase for encrypted databases/import destinations; the UI sends it only to the local loopback API and does not persist/log it. Wrong/missing keys fail closed with `BRAID-CRYPTO-*`.
- Uses only public `BraidDB`, `BraidDB.Query`, and `BraidDB.Legacy.SliccDb` packages; no internal mutable access.
- Local loopback web server (Kestrel from ASP.NET Core shared framework, no extra NuGet dependencies); default binding is `http://127.0.0.1:5088`, and there is **no authentication/TLS** — use only on a trusted local machine, never expose to untrusted networks.

## Encryption and secrets

- Provide the passphrase in the optional password field when opening an encrypted DB; leave blank for plaintext.
- Passphrases are not echoed in JSON/HTML responses or errors; loopback HTTP is not TLS, so avoid untrusted local processes/users on the machine.
- Data at rest is protected with AES-256-GCM (v1 snapshot/WAL and v2 paged formats); key/passphrase loss is unrecoverable; whole-file rollback to an older valid encrypted copy is not detectable without an external anchor. No TLS/server-auth/RBAC/FIPS claim is made.

## Scope

Studio is a local-only developer tool that talks to loopback. It is not a production multi-user server and is not distributed as a NuGet package.
