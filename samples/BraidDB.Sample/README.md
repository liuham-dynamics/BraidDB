# BraidDB.Sample — POCO-first quickstart (zero query syntax)

This sample is a runnable end-to-end demonstration of the BraidDB POCO-first API using only plain C# objects and typed fluent lambdas:

- generated model registration (`BraidDB.Mapping.Generator`) with reflection-free POCO extraction/hydration;
- `CreateInMemoryAsync`, serialised `BeginWriteAsync`/`CommitAsync`, `AddAsync`, `RelateAsync`, `GetAsync`, `UpdateAsync`;
- `From<Person>().Where(...).Out<Knows, Person>(edgeFilter).Distinct().OrderBy(...).Select(...).ToListAsync()`;
- `ShortestPathAsync(..., ShortestPathKind.Any)`;
- captured local variable in a predicate, parallel relationships, and immutable `GraphPath<Person, Knows>`.

No query string (Cypher/GQL/SQL) appears anywhere in `Program.cs` or `Model.cs`. The optional text package `BraidDB.Query` is not referenced.

The sample intentionally uses the in-memory mode for a fast, self-contained zero-query-syntax walkthrough. Persistent `.braid` files are implemented in the same core API via `BraidDatabase.OpenAsync`/`OpenReadOnlyAsync`, with optional paged storage and at-rest encryption — see the [Quickstart](../../docs/quickstart.md), [Paged Storage](../../docs/paged-storage.md), and [Encryption Guide](../../docs/encryption-guide.md).

## Run

Prerequisite: .NET SDK `11.0.101` (or compatible .NET 10/11 SDK) with the .NET 10 runtime; when running from this repository, tracking `global.json` pins the SDK.

```powershell
dotnet run --project samples\BraidDB.Sample\BraidDB.Sample.csproj -c Release -f net10.0
dotnet run --project samples\BraidDB.Sample\BraidDB.Sample.csproj -c Release -f net11.0
```

Expected output:

```text
BraidDB sample OK: friends=Bob; shortest=2 hops; Bob age=32; version=2
```

## NativeAOT publish

Verified locally on Windows x64 and Linux x64 (Docker):

```powershell
dotnet publish samples\BraidDB.Sample\BraidDB.Sample.csproj -c Release -f net10.0 -r win-x64 -o artifacts\aot
.\artifacts\aot\BraidDB.Sample.exe
# Linux x64:
dotnet publish samples\BraidDB.Sample\BraidDB.Sample.csproj -c Release -f net10.0 -r linux-x64 -o artifacts\aot-linux
./artifacts/aot-linux/BraidDB.Sample
```

Expected output is the same success line as the JIT run. Publish completes without AOT/trim warnings in the verified local environment.

## Notes

- `PublishAot` is enabled in the sample project; the generator project reference is an analyzer only (`OutputItemType="Analyzer" ReferenceOutputAssembly="false"`) and removes publish/AOT global properties so it remains a `netstandard2.0` build-time component. For package-based consumers, add `<PackageReference Include="BraidDB.Mapping.Generator" Version="1.0.1" PrivateAssets="all" />` alongside `BraidDB`.
- In this repository the sample uses project references (`../../src/BraidDB/BraidDB.csproj` and the generator project). Outside the repository, reference the `BraidDB` and `BraidDB.Mapping.Generator` `1.0.1` NuGet packages as shown in the [Quickstart](../../docs/quickstart.md#1-prerequisites-and-reference-the-packages).
- A RID-specific publish restore records the RID in referenced `packages.lock.json` files. After an AOT publish in this repository, restore RID-neutral locks with `dotnet restore BraidDB.slnx --force-evaluate` and verify `dotnet restore BraidDB.slnx --locked-mode` (or run the publish from a separate copy).
- The sample targets `net10.0;net11.0` (tests sample multi-targeting). Core library target is `net10.0`.
