# BraidDB Indexes, Constraints, and Model Lifecycle

| Field | Value |
|---|---|
| Status | Implemented in BraidDB 1.0.0 |
| Scope | In-memory indexes, constraint enforcement, additive model/index lifecycle, planner index use, drift/check and crash rebuild |
| Related | `src/BraidDB/Internal/GraphSnapshot.cs`, `PersistentOrderedMap.cs`, `Internal/Query/PropertyIndexPlanner.cs`; [`paged-storage.md`](paged-storage.md) |

## 1. Maintained structures

`GraphSnapshot` stores immutable persistent maps/sets shared copy-on-write across read snapshots and writer drafts (`Clone()` is O(1)):

| Structure | Purpose | Maintenance |
|---|---|---|
| Label postings (`_nodesByLabel`) | label scans / `CountNodesWithLabel` | add/replace/remove node labels, dynamic labels, rollback |
| Relationship-type postings (`_relationshipsByType`) | type scans | add/replace/remove relationship type |
| Outgoing/incoming adjacency (`_outgoing`, `_incoming`) | typed/untyped traversals (`Out`/`In`/`Both`) without scanning all relationships | add/replace/remove endpoints/type |
| External key maps (`_nodeKeysByPrimaryLabel`, `_relationshipKeysByType`) | `GetAsync`/key anchor (`NodeByKey`) | unique key property add/replace/remove |
| Unique property/composite maps | unique non-key properties and composite unique constraints | O(log N) validation + maintained entries; partial/absent tuples excluded |
| Ordered property indexes | single-property `Indexed`/`Unique`/key properties and relationship properties | persistent immutable treap keyed by ordered `IndexTuple` |
| Ordered composite indexes | builder `CompositeIndex`/`CompositeUnique` leftmost-prefix scans | persistent immutable treap; entries start at the leftmost property, missing trailing values use a low null sentinel |

Property/composite index updates are transactional: `AddRangeAsync` validates on a cloned draft, failed operations roll back, and committed changes move all index entries with the snapshot. Reopen/recovery/snapshot load rebuilds every in-memory index from committed records (format v1 persists records/catalog, not derived index pages).

## 2. Typed ordering and scan semantics

- **Ordering** uses the shared `GraphValue` comparison: numeric kinds (`Integer`/`Float`/`Decimal`) compare numerically and equal across kinds; strings compare ordinally; UUIDs, dates/times, durations, and bytes have deterministic order; `NaN` sorts below all non-NaN floats and equals `NaN` (consistent with predicates and unique checks). No index-specific second ordering is used.
- **Single-property indexes** include present properties only (absent/null properties are not keys). Equality, range (`<`, `<=`, `>`, `>=`, AND-combined bounds), and ordinal `StartsWith` prefix ranges map to bounded treap scans plus the residual `Filter` where needed.
- **Composite indexes** match equality constraints on leading properties (leftmost prefix). Missing trailing values are indexed with the low null sentinel so a leftmost-equality query still finds rows whose later indexed properties are absent; a high internal sentinel provides the inclusive prefix upper bound. Full tuples can match exactly.
- **Relationship property indexes** are maintained identically (single and composite), exposed through `GraphSnapshot.GetRelationshipIdsByIndex`/diagnostics, and verified in tests; planner selection currently targets node property/composite indexes and adjacency for traversal.
- **Unique semantics** (FR-IDX-003): at most one entity of the type per non-absent tuple; missing/null properties do not participate; empty string is a present value; parallel relationships are distinct entities; violations throw `UniqueConstraintViolationException` with constraint/property names (`BRAID-CONSTRAINT-012`/`013`) and never raw values.
- **Existence/type/closed rules**: `Required` missing fails `BRAID-CONSTRAINT-003`; mapped values are validated against declared graph types (`BRAID-MAP-051`, also enforced when loading snapshot/WAL records); `SchemaMode.Closed` rejects undeclared labels/types/properties (`BRAID-CONSTRAINT-004`). All changed entities are validated before commit; failed batches leave no nodes, relationships, or index entries.

## 3. Planner index selection

`ExplainAsync` / `PropertyIndexAnalyzer` select the anchor operator:

| Predicate / access | Plan operator | Index name |
|---|---|---|
| key equality (`p.Id == key`) | `NodeByKey` | `key:<Label>:<property>` |
| indexed single property equality/range/prefix | `NodeIndexSeek` (`Range`/`Prefix`/equality detail) | `ix_<Label>_<property>` |
| composite leading equality prefix | `NodeIndexSeek` (`leftmost-prefix`) under residual `Filter` | builder name `ix_<Label>_<p1>_<p2>` / `ux_…` |
| no applicable index / OR/NOT/arithmetic/null predicate | residual `Filter` over `NodeLabelScan` | `label:<Label>` |
| traversal | `Expand`/`OptionalExpand` | `adjacency:<Direction>:<Type>` |

Equality/range/prefix atoms are extracted only from conjunctive (`&&`) node-property comparisons with non-null constants after unwrapping nullable conversions. Exact single-atom seeks omit the residual `Filter`; AND/prefix/composite or other residual predicates keep `Filter` over the `NodeIndexSeek` candidate superset so results are always evaluated with the original predicate semantics. Cache keys use expression shapes/model fingerprint/index identity, never captured values.

## 4. Model and index lifecycle

- Model catalog is persisted in snapshot/catalog records (format v1); opening with a compatible additive model updates the stored catalog (checkpointing on open when the catalog bytes differ).
- Compatible additive changes include optional properties, additional labels, new types, and new/removed **non-unique** indexes or single-property `Indexed` flags. New indexes are built over existing snapshot/WAL records in memory during open.
- New unique/required constraints, removed/changed properties/types/keys/endpoints, and Open→Closed require explicit validated migration and fail closed with `ModelMismatchException` (`BRAID-MODEL-031`). Incompatible open attempts leave main/WAL files byte-identical and the database openable with the prior/candidate-compatible model.
- Text DDL (`CREATE INDEX`/`CREATE CONSTRAINT`) and online concurrent builds remain v1.x; blocking additive builds are supported in v1.0.

## 5. Drift detection, CheckAsync, RepairAsync, and crash verification

- `GraphSnapshot.ValidateIndexes()` recomputes expected memberships from entity records for label/type postings, adjacency, external keys, unique constraints, and property/composite indexes, reporting missing/stale entries with index names and entity IDs (no values).
- `BraidDatabase.CheckAsync()` returns disk inspection plus live snapshot validation issues; `RepairAsync` fails closed (`CorruptDatabaseException BRAID-STOR-040`) on live drift rather than silently checkpointing over it. Reopening a persistent database rebuilds clean indexes from committed snapshot/WAL records.
- `DurableStore.Inspect` validates rebuilt snapshot indexes; `StorageFaultTests` covers storage boundaries and `IndexTests` extends the matrix to an indexed model at every WAL commit and checkpoint boundary (crash/disk-full × before/torn/after), verifying committed data, index consistency, atomic transactions, health, and idempotent second recovery.

## 6. Verification summary

- `tests/BraidDB.Tests/IndexTests.cs` (7 tests): label/type/adjacency maintenance + rollback/labels; typed range/prefix/composite/relationship index scans and rollback/commit updates; planner `NodeByKey`/`NodeIndexSeek`/`Filter`/`NodeLabelScan`/`Expand` assertions and result parity; constraint matrix (required/unique/absent-vs-empty/composite/parallel edges/closed/wrong type); additive index lifecycle and incompatible-model file immutability; systematic indexed-model WAL/checkpoint fault matrix; index drift detection and non-destructive repair failure.
- Existing `QueryTests`, `StoreSessionTests`, `StorageTests`, `StorageFaultTests`, `StorageTuningTests` remain green (122/122 tests on net10.0 and net11.0).

## 7. Limits and residuals

- Index structures are in-memory and rebuilt at open/recovery for v1 `BraidDatabase`; format v1 does not persist derived index pages. The opt-in v2 `BraidDB.Paged` engine does store persistent COW B+tree indexes for label/type/adjacency lookups (see [`paged-storage.md`](paged-storage.md)).
- Composite planner seeks use leading equalities; ranges on non-leading composite components are applied by the residual `Filter` over the prefix candidate set. Relationship property indexes are maintained but not yet planner-selected.
- Reference-hardware benchmark measurement of index overhead/build times is not published/claimed for 1.0.0; local test/tuning evidence is summarized in the release notes and test harnesses.
