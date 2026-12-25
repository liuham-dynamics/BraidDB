using System.Text.Json.Nodes;
using BraidDB.Legacy.SliccDb;
using BraidDB.Query;
using BraidDB.Tests.Infrastructure;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class LegacyImportTests
{
    private static readonly string[] Fixtures =
    [
        "empty", "minimal-valid", "rich-valid", "edge-cases-warnings",
        "duplicate-hash", "dangling-relation", "corrupt-garbage", "corrupt-truncated"
    ];

    [Test]
    public async Task DryRunReportsMatchGoldenFixturesExactly()
    {
        foreach (var name in Fixtures)
        {
            var source = Path.Combine(RepositoryPaths.LegacyFixturesDirectory, name + ".sliccdb");
            var expectedPath = Path.Combine(RepositoryPaths.LegacyFixturesDirectory, "expected", name + ".report.json");
            var before = File.ReadAllBytes(source);
            var report = await SliccDbImporter.InspectAsync(source);
            var actualJson = report.ToJson();
            var expectedJson = await File.ReadAllTextAsync(expectedPath);
            var actualNode = JsonNode.Parse(actualJson);
            var expectedNode = JsonNode.Parse(expectedJson);
            Assert.That(JsonNode.DeepEquals(actualNode, expectedNode), Is.True, $"{name}\nActual:\n{actualJson}\nExpected:\n{expectedJson}");
            Assert.That(File.ReadAllBytes(source), Is.EqualTo(before), $"{name} source must remain untouched");
            Assert.That(report.CanImport, Is.EqualTo(name is "empty" or "minimal-valid" or "rich-valid" or "edge-cases-warnings"), name);
        }
    }

    [Test]
    public async Task ValidAndWarningFixturesConvertOneWayIntoQueryableUntypedBraidDatabase()
    {
        using var directory = new TempDirectory("legacy-import");
        var source = Path.Combine(RepositoryPaths.LegacyFixturesDirectory, "rich-valid.sliccdb");
        var sourceBytes = File.ReadAllBytes(source);
        var destination = directory.Combine("imported.braid");
        var result = await SliccDbImporter.ImportAsync(source, destination);
        Assert.That(result.Report.Status, Is.EqualTo(LegacyImportStatus.ReadyWithWarnings));
        Assert.That(result.ImportedNodes, Is.EqualTo(4));
        Assert.That(result.ImportedRelationships, Is.EqualTo(5));
        Assert.That(result.BackupPath, Is.Null);
        Assert.That(File.Exists(destination), Is.True);
        Assert.That(File.ReadAllBytes(source), Is.EqualTo(sourceBytes));

        await using (var db = await BraidDatabase.OpenReadOnlyAsync(destination))
        {
            Assert.That(db.VisibleVersion, Is.EqualTo(1));
            var people = await db.QueryAsync("MATCH (p:Person) RETURN p.Name AS name ORDER BY name");
            Assert.That(people.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Dana", "Eli", "Fay" }));
            var employees = await db.QueryAsync("MATCH (e:Employee) RETURN e.Name AS name, e.Age AS age");
            Assert.That(employees.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Dana" }));
            Assert.That(employees.Rows[0].Get<string>("age"), Is.EqualTo("41"), "Legacy string property values stay strings");
            var knows = await db.QueryAsync("MATCH (:Person)-[r:KNOWS]->(:Person) RETURN r.Since AS since, r.legacyLabels AS labels ORDER BY since");
            Assert.That(knows.Rows.Select(row => row.Get<string>("since")), Is.EqualTo(new[] { "2020", "2021" }));
            Assert.That(knows.Rows.Select(row => row.Get<object?>("labels")), Is.All.Not.Null);
            var selfLoop = await db.QueryAsync("MATCH (f:Person)-[r:MENTORS]->(f) RETURN f.Name AS name");
            Assert.That(selfLoop.Rows.Select(row => row.Get<string>("name")), Is.EqualTo(new[] { "Fay" }));
            var works = await db.QueryAsync("MATCH (p)-[:WORKS_AT]->(c:Company) RETURN count(*) AS c");
            Assert.That(works.Rows[0].Get<long>("c"), Is.EqualTo(2));
            Assert.That((await db.QueryAsync("MATCH (c:Company) RETURN c.Name AS name")).Rows, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task BlockedAndInvalidFixturesFailClosedWithoutWritingOrMutatingSource()
    {
        using var directory = new TempDirectory("legacy-blocked");
        foreach (var (name, expectedCode, expectedStatus) in new[]
        {
            ("duplicate-hash", "BRAID-LEGACY-012", LegacyImportStatus.Blocked),
            ("dangling-relation", "BRAID-LEGACY-012", LegacyImportStatus.Blocked),
            ("corrupt-garbage", "BRAID-LEGACY-011", LegacyImportStatus.Invalid),
            ("corrupt-truncated", "BRAID-LEGACY-011", LegacyImportStatus.Invalid)
        })
        {
            var source = Path.Combine(RepositoryPaths.LegacyFixturesDirectory, name + ".sliccdb");
            var sourceBytes = File.ReadAllBytes(source);
            var destination = directory.Combine(name + ".braid");
            var failure = await Assert.ThrowsAsync<LegacyImportException>(async () => await SliccDbImporter.ImportAsync(source, destination));
            Assert.That(failure!.Code, Is.EqualTo(expectedCode), name);
            Assert.That(failure.Report!.Status, Is.EqualTo(expectedStatus), name);
            Assert.That(File.Exists(destination), Is.False, name);
            Assert.That(File.Exists(destination + "-wal"), Is.False, name);
            Assert.That(File.ReadAllBytes(source), Is.EqualTo(sourceBytes), name);
        }
    }

    [Test]
    public async Task OverwriteRequiresExplicitPolicyAndBacksUpExistingDestination()
    {
        using var directory = new TempDirectory("legacy-overwrite");
        var source = Path.Combine(RepositoryPaths.LegacyFixturesDirectory, "minimal-valid.sliccdb");
        var destination = directory.Combine("existing.braid");
        File.WriteAllBytes(destination, [1, 2, 3, 4]);
        var original = File.ReadAllBytes(destination);

        var refused = await Assert.ThrowsAsync<LegacyImportException>(async () => await SliccDbImporter.ImportAsync(source, destination));
        Assert.That(refused!.Code, Is.EqualTo("BRAID-LEGACY-014"));
        Assert.That(File.ReadAllBytes(destination), Is.EqualTo(original));

        var result = await SliccDbImporter.ImportAsync(source, destination, new LegacyImportOptions { OverwriteExisting = true });
        Assert.That(result.BackupPath, Is.EqualTo(destination + ".pre-import.bak"));
        Assert.That(File.ReadAllBytes(result.BackupPath!), Is.EqualTo(original));
        await using var db = await BraidDatabase.OpenReadOnlyAsync(destination);
        Assert.That((await db.QueryAsync("MATCH (n:Person) RETURN count(*) AS c")).Rows[0].Get<long>("c"), Is.EqualTo(2));
    }

    [Test]
    public async Task ReportsRedactLegacyPropertyValues()
    {
        var source = Path.Combine(RepositoryPaths.LegacyFixturesDirectory, "minimal-valid.sliccdb");
        var report = await SliccDbImporter.InspectAsync(source);
        var json = report.ToJson();
        Assert.That(json, Does.Not.Contain("Alice"));
        Assert.That(json, Does.Not.Contain("Bob"));
        Assert.That(json, Does.Not.Contain("Very Much"));
        foreach (var issue in report.Issues)
            Assert.That(issue.Message, Does.Not.Contain("Very Much"));
    }

    [Test]
    public async Task ReaderLimitsAndEveryTruncatedPrefixFailClosed()
    {
        using var directory = new TempDirectory("legacy-limits");
        var source = Path.Combine(RepositoryPaths.LegacyFixturesDirectory, "minimal-valid.sliccdb");
        var limited = await SliccDbImporter.InspectAsync(source, new LegacyImportOptions { MaxNodes = 1 });
        Assert.That(limited.Status, Is.EqualTo(LegacyImportStatus.Invalid));
        var fileLimited = await SliccDbImporter.InspectAsync(source, new LegacyImportOptions { MaxFileBytes = 10 });
        Assert.That(fileLimited.Status, Is.EqualTo(LegacyImportStatus.Invalid));
        var optionsFailure = await Assert.ThrowsAsync<LegacyImportException>(async () =>
            await SliccDbImporter.InspectAsync(source, new LegacyImportOptions { MaxStringLength = 0 }));
        Assert.That(optionsFailure!.Code, Is.EqualTo("BRAID-LEGACY-001"));

        var bytes = File.ReadAllBytes(source);
        var probe = directory.Combine("truncated.sliccdb");
        var step = Math.Max(1, bytes.Length / 37);
        for (var length = 0; length < bytes.Length; length += step)
        {
            await File.WriteAllBytesAsync(probe, bytes.AsSpan(0, length).ToArray());
            var report = await SliccDbImporter.InspectAsync(probe);
            Assert.That(report.Status, Is.EqualTo(LegacyImportStatus.Invalid), $"truncated at {length}");
            Assert.That(report.Issues.Single().Code, Is.EqualTo("InvalidLegacyFormat"));
        }

        // Trailing bytes are rejected rather than ignored.
        await File.WriteAllBytesAsync(probe, [.. bytes, 0x00]);
        var trailing = await SliccDbImporter.InspectAsync(probe);
        Assert.That(trailing.Status, Is.EqualTo(LegacyImportStatus.Invalid));
    }
}
