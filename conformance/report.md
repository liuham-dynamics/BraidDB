# BraidDB Query Conformance Report

| Field | Value |
|---|---|
| Status | Conformance report complete for BraidDB 1.0.0; optional text surface verified |
| Product wording | "Implements a **Cypher-compatible, GQL-aligned subset** of property-graph queries; see the conformance matrix." |
| Matrix | [`conformance/matrix.yaml`](matrix.yaml) - tracked `STD-GQL-*` and `STD-PGQ-*` rows and their decisions/tests |
| Traceability check | `tests/BraidDB.Tests/ConformanceMatrixTests.cs` fails when a matrix row is missing, an `Adopt`/`Align` row has no test evidence, a referenced test is absent, or prohibited compliance wording appears |
| Standards-review limitation | ISO/IEC 39075:2024 and ISO/IEC 9075-16:2023 texts are paywalled; this matrix is derived from public community GQL grammar summaries and openCypher compatibility, **not** from a purchased ISO text review and **not** a certification claim |

## 1. Claim and permitted wording

BraidDB implements an optional text query surface in the separate `BraidDB.Query` package over the same POCO engine, model, values, snapshots, constraints, indexes, and transactions. README and release notes may say:

> Implements a Cypher-compatible, GQL-aligned subset of property-graph queries; see the conformance matrix.

README/release notes and this report must **not** claim "GQL-compliant", "GQL certified", "full Cypher", or "SQL/PGQ-compliant". SQL/PGQ is aligned only through the shared property-graph pattern-matching subset described in the matrix; no SQL engine or `GRAPH_TABLE` integration is provided.

## 2. Implemented v1.0 subset

- **API:** `BraidDB.Query.BraidQueryExtensions`:
  - `db.QueryAsync(text, parameters?, options?, cancellationToken)` returns materialized `QueryResult` (`IAsyncEnumerable<GraphRow>`, columns, rows, `QuerySummary`).
  - `db.QueryAsync<TResult>(text, parameters?, cancellationToken)` and `session.QueryAsync<TResult>(...)` materialize a single result column (mapped node/relationship POCO, scalar, or `GraphRow`); multi-column typed projections fail deterministically (`BRAID-QUERY-140`).
  - `session.QueryAsync(...)` on `IReadSession`/`IWriteSession` runs inside the caller's snapshot/transaction; writes stage without committing and errors roll back the supplied write session; read-only sessions/databases reject writes with `UnsupportedFeatureException` (`BRAID-STOR-005`).
  - `db.ExplainQueryAsync(text, parameters?, options?, cancellationToken)` returns structured/text `ExplainPlan` with stable value-independent cache keys.
  - Values are bound through named `$name` parameters (anonymous object, dictionary, or key/value sequence) and never interpolated into query text; strings use escapes/doubled quotes and backtick identifiers.
- **L1 read (`MATCH`/`OPTIONAL`):**
  - node/relationship patterns, property maps, directed `->`/`<-` and undirected `-` relationships, inline `WHERE`, clause `WHERE`/`FILTER`, comma-separated patterns;
  - label conjunction `:A:B` and edge/node label disjunction `:A|B`;
  - `OPTIONAL MATCH` and `OPTIONAL { MATCH ... }` preserving left rows with null unmatched variables;
  - `RETURN` (`*`, expressions, aliases), `DISTINCT`, `GROUP BY`, aggregates `count(*)`, `count`, `sum`, `avg`, `min`, `max`, `collect` with `DISTINCT` aggregate arguments, `ORDER BY [ASC|DESC] [NULLS FIRST|LAST]`, `OFFSET`/`SKIP`, `LIMIT`;
  - 3-value logic (`TRUE`/`FALSE`/`UNKNOWN`, `IS [NOT] NULL`, `IN [NOT IN]`, null propagation), boolean/arithmetic/comparison operators, `CASE`, `coalesce`, `nullIf`, list literals/indexing, string `STARTS WITH`/`ENDS WITH`/`CONTAINS`/`startsWith`/`endsWith`/`contains`/`toString`/`toLower`/`toUpper`/`size`/`length`, entity/path functions `id`/`element_id`/`labels`/`type`/`properties`/`path_length`/`vertices`/`edges`.
- **L2 paths:**
  - path variables and path functions in `RETURN`;
  - bounded quantifiers `{n}`, `{n,m}`, `{m,}`, `*m..n`, plus `*`/`+` only with a shortest prefix;
  - `TRAIL` (default, documented deviation) and explicit `WALK`, selectable in the `MATCH` prefix or relationship bracket;
  - `ANY SHORTEST` and `ALL SHORTEST` unweighted hop-count searches capped by `MaxPathResults`/`MaxExpansionDepth`.
- **L3 data modification:** `INSERT` and `CREATE` alias, `SET` property/label, `REMOVE` property/label, `DELETE` (restrict/NODETACH), `DETACH DELETE`, `NODETACH DELETE`, `RETURN` projections/summary; auto-commit statements use one atomic write transaction; session-supplied statements stage into that transaction.
- **Planner/explain:** `NodeByKey`, `NodeIndexSeek`, `NodeLabelScan`, `Expand`, `OptionalExpand`, `ShortestPath`, `Filter`, `Aggregate`, `Project`, `Distinct`, `Sort`, `Limit`, `InsertNode`, `InsertRelationship`, `SetProperty`, `AddLabel`, `RemoveProperty`, `RemoveLabel`, `Delete`, `DetachDelete`; property-map/WHERE equality and range predicates select indexed node windows; traversal uses adjacency.
- **Resource controls:** `QueryExecutionOptions` enforces query length, token count, AST depth, pattern count, result rows (`MaxRows`), intermediate match/expansion rows (`MaxIntermediateRows`, default 1,000,000), expansion depth, shortest path cap, and timeout (`QueryTimeoutException`); non-positive limits are rejected with `QueryLimitException` (`BRAID-QUERY-020`/`022`/`102`); cancellation throws `OperationCanceledException`; parser errors are deterministic `QuerySyntaxException` with position (`BRAID-QUERY-101`).

## 3. Documented deviations and deferred/unsupported cases

| Area | v1.0 behavior / deviation |
|---|---|
| Path mode default | **`TRAIL` default deviation** (GQL default is `WALK`); `WALK` selectable in text and `PathMode.Walk` in POCO (`STD-GQL-002`). |
| Quantifiers | Unbounded `*`/`+`/`{m,}` without `ANY SHORTEST`/`ALL SHORTEST` rejected (`BRAID-QUERY-130`); counted shortest forms (`SHORTEST k`, `ANY k`) deferred. |
| Match modes/label expressions | `SIMPLE`/`ACYCLIC`, `REPEATABLE`/`DIFFERENT`, `KEEP`, label negation `!` and wildcard `%` deferred to v1.x. |
| Query clauses | `LET`, `FOR`, `NEXT`, `WITH`, `UNION`/`INTERSECT`/`EXCEPT`, `CALL`, `MERGE`, text transaction control (`START TRANSACTION`/`COMMIT`/`ROLLBACK`), `USE`/named graphs not supported; deterministic syntax rejection. |
| Optional edges | `OPTIONAL MATCH` and `OPTIONAL { MATCH }` supported; optional-edge shorthand `->?` deferred to v1.x. |
| Path expression syntax | Path search prefix precedes path variable assignment: `MATCH ANY SHORTEST p = (a)-[:R*]->(b)`; `RETURN *` cannot be mixed with extra expressions in the same `RETURN` list. |
| Functions | Documented core scalar/aggregate set above; unknown functions fail with `UnsupportedFeatureException` (`BRAID-QUERY-122`). Full standard function library is incremental (v1.x). |
| Map-valued properties | No persisted map property type; `properties(entity)` returns a read-only map value in results. |
| Shortest semantics | Unweighted hop count; `ANY SHORTEST` emits one deterministic shortest path per reachable endpoint, `ALL SHORTEST` emits all shortest paths per endpoint up to `MaxPathResults`; weighted paths deferred. |
| Composite/relationship indexes | Text planner selects key/single-property indexes and adjacency; composite/relationship property index selection remains internal/POCO-index behavior documented in `docs/indexes-and-constraints.md`. |
| SQL/PGQ | Shared GPM alignment only; no SQL engine, `GRAPH_TABLE`, relational DDL/views adapter, or SQL/PGQ compliance claim. |
| Schema DDL | Model types/labels/constraints are declared via POCO `GraphModelBuilder`; GQL graph-type DDL and text `CREATE INDEX`/`CONSTRAINT` DDL are not in v1.0. |

## 4. Test evidence

- `tests/BraidDB.Tests/QueryTextTests.cs` (11 tests): L1 filter/parameter/order/null/3VL/functions/lists/CASE/entities; optional/match blocks/edge filters/multi-hop; aggregates/grouping/distinct/collect/empty groups; quantifiers/modes/shortest/path functions; DML transactions/constraints/read-only; POCO/text shared semantics + explain/index assertions; limits/cancellation/timeout/closed-schema errors; typed `QueryAsync<TResult>` mapped/scalar results; parser diagnostics.
- `tests/BraidDB.Tests/TckDerivedTests.cs` (2 tests): adapted openCypher TCK feature scenarios compared across POCO and text, relying only on independently written queries (Apache License 2.0 attribution; no upstream files redistributed); unsupported TCK features fail deterministically. Mapping/deviations in [`conformance/tck-derived.md`](tck-derived.md).
- `tests/BraidDB.Tests/ConformanceMatrixTests.cs` (2 tests): matrix completeness against every `STD-GQL-*`/`STD-PGQ-*` spec ID, decision/test traceability, `TRAIL` deviation presence, README/report permitted wording checks.
- Parser fuzz smoke target: `tools/fuzz/QueryFuzz` runs deterministic seed/mutation parsing and query execution against an in-memory model database.
- Existing POCO suites remain green (`QueryTests`, `StoreSessionTests`, `IndexTests`, `StorageTests`, `StorageFaultTests`, `StorageTuningTests`).

## 5. Residual work

- Long-running nightly fuzz campaigns, full openCypher TCK redistribution/adaptation at scale, and reference-hardware benchmarks remain future work. Intermediate row counts are bounded by `MaxIntermediateRows`; disk spilling and broader work/cache budgeting are future hardening.
- Purchased-ISO-text standards review, text DDL, optional SQL adapter, and any conformance/certification claim beyond the permitted wording require separate validation and documented evidence.

