# openCypher TCK-derived scenario notes

BraidDB does not redistribute upstream openCypher TCK files in this repository. The adapted scenarios in
`tests/BraidDB.Tests/TckDerivedTests.cs` are independently written against BraidDB's **Cypher-compatible,
GQL-aligned subset**, using public openCypher TCK feature concepts as a compatibility checklist.

Attribution: openCypher TCK (The openCypher project, <https://github.com/opencypher/openCypher/tree/master/tck>) is
published under the Apache License, Version 2.0. No upstream files or datasets are copied; see the project licence
notices when adapting actual TCK feature files in the future.

| Adapted scenario | POCO surface | Text surface | Expected agreement |
|---|---|---|---|
| Null predicate filtering / 3VL | `Where(p => p.Age != null)` | `WHERE p.age IS NOT NULL` | Same count; null/UNKNOWN excluded from predicates |
| Ordering + pagination | `OrderBy(...).Skip(1).Take(2)` | `ORDER BY ... SKIP 1 LIMIT 2` | Same ordered rows |
| Optional match with unmatched row | `OptionalOut<WorksAt, Company>()` | `OPTIONAL MATCH (p)-[:WORKS_AT]->(c)` | Same matched/unmatched shape; null target |
| Variable-length TRAIL default | `Out<Knows, Person>(1, 4, PathMode.Trail)` | `-[:KNOWS*1..4 TRAIL]->` | Same trail path count |
| Explicit WALK | `Out<Knows, Person>(1, 4, PathMode.Walk)` | `-[:KNOWS*1..4 WALK]->` | Same walk path count; greater than TRAIL on cycles |
| Distinct aggregate | `Select(p => p.Age).Distinct().CountAsync()` | `RETURN count(DISTINCT p.age)` | Same count |
| Shortest path length | `ShortestPathAsync<Person, Knows>(...)` | `MATCH ANY SHORTEST p = ... RETURN path_length(p)` | Same unweighted hop count |

Negative/unsupported TCK-derived checks: `MERGE`, `CALL`, `UNION`, and unbounded variable expansion without a
`SHORTEST` prefix return deterministic BraidDB errors (`QuerySyntaxException`/`QueryBindException`) and never hang or
silently accept unsupported syntax.
