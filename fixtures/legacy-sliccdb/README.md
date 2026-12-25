# Legacy SliccDB Fixture Corpus

Deterministic `.sliccdb` snapshots and golden dry-run expectations for the `BraidDB.Legacy.SliccDb` importer and its golden-report tests (`tests/BraidDB.Tests/LegacyImportTests.cs`).

## Fixtures

| Fixture | Expected status | Nodes / relations / schemas | Purpose / key expectations |
|---|---|---|---|
| `empty.sliccdb` | `ready` | 0 / 0 / 0 | Empty legacy database imports to an empty graph with no issues. |
| `minimal-valid.sliccdb` | `ready-with-warnings` | 2 / 1 / 0 | Basic nodes + a `Likes` relation with property `How Much` and legacy label `Close` → warning `LegacyRelationLabels`; `Person` preserved. |
| `rich-valid.sliccdb` | `ready-with-warnings` | 4 / 5 / 2 | Multi-label node (`Person:Employee`), two schemas, parallel `KNOWS` relations between the same pair, self-loop `MENTORS`, `WORKS_AT` relations. Warnings for schema review and relation labels; no structural errors. |
| `edge-cases-warnings.sliccdb` | `ready-with-warnings` | 3 / 1 / 2 | Null property values (node `Age`, relation `Role`), missing required schema property (`Age`), unresolved schema type (`Contoso.Money`); importer proceeds only with explicit warnings. |
| `duplicate-hash.sliccdb` | `blocked` | 2 / 0 / 0 | Two nodes share legacy hash `duplicate-hash-1` → error `DuplicateLegacyHash`; importer must not write without explicit resolution. |
| `dangling-relation.sliccdb` | `blocked` | 1 / 2 / 0 | One valid self-loop plus `BROKEN` relation targeting missing hash `bbbbbbbb-…` → error `DanglingRelationship`; importer must not write without explicit resolution. |
| `corrupt-garbage.sliccdb` | `invalid` | n/a | ASCII text, not MessagePack → error `InvalidLegacyFormat`; fail closed, no output. |
| `corrupt-truncated.sliccdb` | `invalid` | n/a | First half of `minimal-valid.sliccdb` → error `InvalidLegacyFormat`; fail closed, no output. |

All valid/edge fixtures use explicit legacy hashes for stable expected reports. `rich-valid.sliccdb` deliberately includes parallel relationships that SliccDB's public `CreateRelation` rejected but its data model/serializer can represent; the importer must preserve them as distinct target relationships. `edge-cases-warnings.sliccdb` intentionally stores `null` values in the legacy string dictionaries; the target model represents these as absent properties with a warning.

## Expected dry-run report schema

`expected/<fixture>.report.json` is the golden target for the importer's dry-run report. Fields:

| Field | Meaning |
|---|---|
| `fixture` | File name. |
| `format` | Always `legacy-sliccdb` for these files. |
| `status` | `ready`, `ready-with-warnings`, `blocked`, or `invalid`. |
| `counts` | `nodes`, `relations`, `schemas` (omitted for `invalid` files that cannot be decoded). |
| `issues` | Ordered diagnostics: `severity` (`warning`/`error`), stable `code`, affected `entity`, human-readable `message` (no sensitive values beyond fixture IDs/type names). |
| `mappingPreview` | Sorted `nodeTypes`/`relationshipTypes` with counts after label expansion (for example `Employee` and `Person` both counted for the multi-label node). |

## Required importer behaviour encoded here

1. **Fail closed** on unreadable/corrupt files; never create or overwrite `.braid` output unless `status` is `ready` or `ready-with-warnings` and the caller confirms.
2. **Blocked** fixtures require explicit resolution/mapping input; do not guess duplicate identity or invent missing endpoints.
3. Legacy string properties stay strings; null becomes absent + warning; missing schema fields produce explicit warnings (never `""` placeholders).
4. Schema types are reviewed; unresolved type names warn and remain untyped/absent until resolved.
5. Legacy relationship labels become `legacyLabels` + warning (relationship label semantics are not equivalent to target relationship types).
6. Parallel relationships and self-loops are preserved as distinct relationships; source legacy hashes map to new dense IDs via a lookup map.
7. The source file is never modified; backup/dry-run/report precede any write.

## Notes for the future importer tests

- Compare actual dry-run reports to the golden JSON semantically (order-insensitive where lists are semantically sets, except `issues` documented order); failure diagnostics should name fixture, code, and entity.
- Add fuzz cases beyond this curated corpus once `BraidDB.Legacy.SliccDb` exists (truncation at every offset, oversized counts/strings, wrong root shape, MessagePack extension types).
- `MessagePack` 4.1.1 removed `UnionAttribute` used by legacy types; do not upgrade the legacy reader without a fixture-validated contract migration.
