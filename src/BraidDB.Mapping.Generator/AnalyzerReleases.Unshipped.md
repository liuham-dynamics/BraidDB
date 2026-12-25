; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
BRAIDGEN001 | BraidDB.Mapping | Error | Node type must declare one [GraphId] key
BRAIDGEN002 | BraidDB.Mapping | Error | Type declares multiple [GraphId] keys
BRAIDGEN003 | BraidDB.Mapping | Error | Unsupported mapped property type
BRAIDGEN004 | BraidDB.Mapping | Error | Invalid key property type
BRAIDGEN005 | BraidDB.Mapping | Error | Duplicate mapped graph property name
BRAIDGEN006 | BraidDB.Mapping | Warning | Getter-only property ignored unless bound to constructor
BRAIDGEN007 | BraidDB.Mapping | Error | Duplicate node label or relationship type
BRAIDGEN008 | BraidDB.Mapping | Error | Relationship must implement IRelationship<TFrom,TTo> once
BRAIDGEN009 | BraidDB.Mapping | Error | List property cannot be indexed or unique
BRAIDGEN010 | BraidDB.Mapping | Error | Type has no reflection-free hydration constructor
BRAIDGEN011 | BraidDB.Mapping | Error | Mapped type must be non-generic class or record
BRAIDGEN012 | BraidDB.Mapping | Error | Mapped type must be accessible to generated code
BRAIDGEN013 | BraidDB.Mapping | Error | Relationship endpoint must be a mapped node type
BRAIDGEN014 | BraidDB.Mapping | Error | Invalid mapping attribute argument
