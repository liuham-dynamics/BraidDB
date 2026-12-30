# BraidDB Documentation Index

New to BraidDB? Start with the [Quickstart](quickstart.md).

## Developer guides

| Document | Purpose |
|---|---|
| [Quickstart](quickstart.md) | Package setup, POCO mapping, persistent/in-memory CRUD, fluent queries, optional text query, paged storage, encryption, next steps |
| [Encryption Guide](encryption-guide.md) | Optional at-rest encryption for v1/v2 storage, backups, re-encryption/rotation, CLI/Studio/importer usage, key management, error codes, limits |
| [Paged Storage (`BraidDB.Paged`)](paged-storage.md) | Opt-in larger-than-memory paged engine API, format/recovery semantics, encryption, limits, local evidence |
| [Indexes and Constraints](indexes-and-constraints.md) | Index/constraint semantics, planner index selection, model/index lifecycle, drift/repair |
| [CLI Reference](cli-reference.md) | `braid` dotnet tool install/run, commands, options, exit codes, import/query/shell behavior |
| [SliccDB Migration Guide](migration-sliccdb.md) | One-way `.sliccdb`/`.siccdb` import, report rules, mapping caveats, encrypted destination |
| [Studio](../studio/BraidDB.Studio/README.md) | Local loopback browser UI over the public packages (run from source) |
| [POCO/AOT Sample](../samples/BraidDB.Sample/README.md) | Runnable zero-query-syntax sample and NativeAOT instructions |
| [Benchmarks and Harnesses](../bench/README.md) | Local W1/W4/W6/fault/fuzz harness commands |

## Reference

| Document | Purpose |
|---|---|
| [File Format v1](file-format-v1.md) | `BRAID` header/manifest/snapshot/WAL layout, encrypted minor-1 variant, recovery/checkpoint, backup/restore, limits, compatibility |
| [Versioning and Support Policy](versioning-and-support.md) | SemVer, format versioning (v1 snapshot + v2 paged + encrypted variants), platform/support expectations |
| [Release Notes v1.0.1](release-notes-v1.0.1.md) | Package rebuild with encryption included, upgrade notes, verification |
| [Release Notes v1.0.0](release-notes-v1.0.0.md) | Initial release features, verification scope, limitations, legacy migration |
| [Conformance Matrix](../conformance/matrix.yaml) / [Report](../conformance/report.md) | Optional text surface subset, decisions, deviations, and test traceability |
| [Security Policy](../SECURITY.md) | Security model, reporting, dependency handling, encryption limits |
| [Contributing Guide](../CONTRIBUTING.md) | Build/test workflow, code/API standards, PR checklist |
| [License](../LICENSE) | MIT license |
