# Contributing to BraidDB

Thank you for helping improve BraidDB.

## Repository layout

- `src/` — shipped libraries and tools: `BraidDB` (core), `BraidDB.Mapping.Generator`, `BraidDB.Query`, `BraidDB.Cli`, `BraidDB.Legacy.SliccDb`.
- `tests/` — NUnit test suite and infrastructure.
- `samples/BraidDB.Sample` — runnable POCO/fluent/AOT sample.
- `studio/BraidDB.Studio` — local browser UI (not packed).
- `bench/`, `tools/` — benchmark, fuzz, fault-injection, and paged larger-than-memory (W6) harnesses (not shipped packages).
- `conformance/` — text-query conformance matrix, report, and TCK-derived notes.
- `fixtures/` — deterministic legacy-import and fuzz seed corpora used by tests/harnesses.
- `docs/` — developer and user documentation.

## Prerequisites

- .NET SDK `11.0.101` (pinned in `global.json`) with .NET 10 and .NET 11 runtimes available for multi-target tests/samples.
- Core library target is `net10.0`; tests and sample multi-target `net10.0;net11.0`.
- Git, PowerShell 7 (`pwsh`) for helper scripts.

## Build, test, and verify

```powershell
dotnet restore BraidDB.slnx --locked-mode
dotnet build BraidDB.slnx -c Release --no-restore
dotnet test BraidDB.slnx -c Release --no-build
dotnet format BraidDB.slnx --verify-no-changes --no-restore
dotnet list BraidDB.slnx package --vulnerable --include-transitive
```

- If you intentionally change package references, update exact versions in `Directory.Packages.props` (and project files where needed), restore without `--locked-mode` to refresh `packages.lock.json`, review the changes, then confirm `dotnet restore BraidDB.slnx --locked-mode` succeeds.
- Test both target frameworks (`net10.0` and `net11.0`); the solution test command covers both.
- Run `samples/BraidDB.Sample` for a quick CRUD/fluent/AOT smoke; NativeAOT publish commands are in its README.
- Optional harnesses (see `bench/README.md`): benchmark host, W6 paged memory bench, fuzz drivers, process-kill/fault matrices.

## Code and API standards

- Nullable enabled, warnings-as-errors, analyzers enabled, C# 14 for shared `net10.0` code; no preview packages in shipped projects.
- Keep the core `BraidDB` runtime dependency closure MIT-only and minimal (`System.IO.Hashing` only; encryption uses BCL cryptography).
- XML documentation is required on public types/members. Public API changes must update `PublicAPI.Shipped.txt`/`PublicAPI.Unshipped.txt` for each affected shipped project.
- Follow stable error-code conventions (`BraidException` with `BRAID-<AREA>-<NNN>` codes), async/cancellation/disposal patterns, and immutable public result types (no public mutable collections).
- AOT/trimming-friendly design: no required runtime reflection, no `Activator.CreateInstance` on AOT paths, source-generated POCO mapping.
- Keep the text surface wording to **“Cypher-compatible, GQL-aligned subset”**; do not claim GQL or SQL/PGQ certification.
- Tests use NUnit 5 constraint assertions and isolated temporary directories; avoid fixed/shared database paths and make timing/concurrency tests deterministic where practical.
- Markdown tables should have consistent unescaped pipe counts; avoid raw `|` inside table cells unless escaped.

## Pull requests / changes

- Keep changes focused and include tests/docs for behavior and public API changes.
- Ensure build, tests (net10/net11), format, and vulnerability audit pass.
- Do not commit build outputs (`bin/`, `obj/`, `artifacts/`, test results) or local benchmark/scratch files.
- Report security issues privately as described in [`SECURITY.md`](SECURITY.md), not in public issues.
