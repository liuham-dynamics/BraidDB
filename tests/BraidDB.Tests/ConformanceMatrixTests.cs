using System.Text.RegularExpressions;
using BraidDB.Tests.Infrastructure;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class ConformanceMatrixTests
{
    private const string PermittedWording = "Cypher-compatible, GQL-aligned subset";

    // Expected tracked standard row IDs covered by conformance/matrix.yaml.
    private static readonly string[] ExpectedStandardIds =
    [
        "STD-GQL-000", "STD-GQL-001", "STD-GQL-002", "STD-GQL-003",
        "STD-GQL-01", "STD-GQL-010", "STD-GQL-011", "STD-GQL-012",
        "STD-GQL-02", "STD-GQL-03", "STD-GQL-04", "STD-GQL-05", "STD-GQL-06", "STD-GQL-07", "STD-GQL-08", "STD-GQL-09",
        "STD-GQL-10", "STD-GQL-11", "STD-GQL-12", "STD-GQL-13", "STD-GQL-14", "STD-GQL-15", "STD-GQL-16", "STD-GQL-17",
        "STD-GQL-18", "STD-GQL-19", "STD-GQL-20", "STD-GQL-21", "STD-GQL-22", "STD-GQL-23", "STD-GQL-24",
        "STD-PGQ-01", "STD-PGQ-02", "STD-PGQ-03", "STD-PGQ-04", "STD-PGQ-05", "STD-PGQ-06", "STD-PGQ-07", "STD-PGQ-08",
        "STD-PGQ-09", "STD-PGQ-10"
    ];

    [Test]
    public void MatrixCoversEveryStandardRowWithEvidence()
    {
        var root = RepositoryPaths.FindRoot();
        var specIds = ExpectedStandardIds.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var rows = ParseMatrix(Path.Combine(root, "conformance", "matrix.yaml"));
        Assert.That(rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(rows.Count), "Matrix row IDs must be unique.");
        Assert.That(rows.Select(row => row.Id).OrderBy(id => id, StringComparer.Ordinal), Is.EqualTo(specIds), "Matrix must contain exactly every STD-GQL-* and STD-PGQ-* row from the specification.");

        var allowedDecisions = new HashSet<string>(StringComparer.Ordinal) { "Adopt", "Align", "Defer", "Out", "Not claimed" };
        var testSources = LoadTestSources(root);
        foreach (var row in rows)
        {
            Assert.That(allowedDecisions.Contains(row.Decision), Is.True, $"{row.Id}: unknown decision '{row.Decision}'.");
            Assert.That(row.Milestone, Is.Not.Empty, $"{row.Id}: milestone is required.");
            if (row.Decision is "Adopt" or "Align")
                Assert.That(row.Tests, Is.Not.Empty, $"{row.Id}: {row.Decision} row must reference traceable test evidence.");
            foreach (var test in row.Tests)
            {
                var parts = test.Split('.', 2);
                Assert.That(parts, Has.Length.EqualTo(2), $"{row.Id}: malformed test reference '{test}'.");
                Assert.That(testSources.TryGetValue(parts[0], out var methods), Is.True, $"{row.Id}: test class '{parts[0]}' was not found.");
                Assert.That(methods!.Contains(parts[1]), Is.True, $"{row.Id}: test method '{test}' was not found.");
            }
        }

        var trailRow = rows.Single(row => row.Id == "STD-GQL-002");
        Assert.That(trailRow.Deviations, Does.Contain("TRAIL").IgnoreCase);
        Assert.That(trailRow.Deviations, Does.Contain("WALK").IgnoreCase);
    }

    [Test]
    public void ReadmeUsesPermittedWordingOnly()
    {
        var root = RepositoryPaths.FindRoot();
        var readme = File.ReadAllText(Path.Combine(root, "README.md"));
        Assert.That(readme, Does.Contain(PermittedWording));
        var report = File.ReadAllText(Path.Combine(root, "conformance", "report.md"));
        Assert.That(report, Does.Contain(PermittedWording));
        foreach (var prohibited in new[] { "GQL-compliant", "GQL certified", "GQL-certified", "full Cypher", "SQL/PGQ-compliant", "SQL/PGQ compliant" })
            Assert.That(readme, Does.Not.Contain(prohibited).IgnoreCase, $"README must not contain prohibited claim '{prohibited}'.");
        Assert.That(report, Does.Contain("must not claim").IgnoreCase.Or.Contain("must **not** claim").IgnoreCase);
        Assert.That(report, Does.Contain("ISO/IEC 39075:2024"));
        Assert.That(report, Does.Contain("paywalled").IgnoreCase);
    }

    private sealed record MatrixRow(string Id, string Decision, string Milestone, string Deviations, List<string> Tests);

    private static List<MatrixRow> ParseMatrix(string path)
    {
        var rows = new List<MatrixRow>();
        string? id = null;
        var decision = string.Empty;
        var milestone = string.Empty;
        var deviations = string.Empty;
        var tests = new List<string>();
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("- id:", StringComparison.Ordinal))
            {
                Flush();
                id = Value(line["- id:".Length..]);
                continue;
            }

            if (id is null) continue;
            var separator = line.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0) continue;
            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            switch (key)
            {
                case "decision":
                    decision = Value(value);
                    break;
                case "milestone":
                    milestone = Value(value);
                    break;
                case "deviations":
                    deviations = Value(value);
                    break;
                case "tests":
                    tests = ParseList(value);
                    break;
            }
        }

        Flush();
        return rows;

        void Flush()
        {
            if (id is null) return;
            rows.Add(new MatrixRow(id, decision, milestone, deviations, tests));
            id = null;
            decision = string.Empty;
            milestone = string.Empty;
            deviations = string.Empty;
            tests = [];
        }
    }

    private static string Value(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') return value[1..^1];
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') return value[1..^1];
        return value;
    }

    private static List<string> ParseList(string value)
    {
        value = value.Trim();
        if (!value.StartsWith('[') || !value.EndsWith(']')) return [];
        var inner = value[1..^1].Trim();
        if (inner.Length == 0) return [];
        return inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Value).Where(item => item.Length > 0).ToList();
    }

    private static Dictionary<string, HashSet<string>> LoadTestSources(string root)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var directory = Path.Combine(root, "tests", "BraidDB.Tests");
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match classMatch in Regex.Matches(text, @"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)"))
            {
                var className = classMatch.Groups[1].Value;
                if (!result.TryGetValue(className, out var methods))
                {
                    methods = new HashSet<string>(StringComparer.Ordinal);
                    result[className] = methods;
                }

                foreach (Match methodMatch in Regex.Matches(text, @"public\s+(?:async\s+Task|void)\s+([A-Za-z_][A-Za-z0-9_]*)\s*\("))
                    methods.Add(methodMatch.Groups[1].Value);
            }
        }

        return result;
    }
}
