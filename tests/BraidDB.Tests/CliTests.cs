using System.Text.Json.Nodes;
using BraidDB.Cli;
using BraidDB.Tests.Infrastructure;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class CliTests
{
    private static async Task<(int Code, string Output, string Error)> RunAsync(string[] args, string input = "")
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var reader = new StringReader(input);
        var code = await CliApplication.RunAsync(args, reader, output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Test]
    public async Task HelpAndParseErrorsExposeUsageAndExitCodes()
    {
        var help = await RunAsync(["--help"]);
        Assert.That(help.Code, Is.EqualTo(0));
        Assert.That(help.Output, Does.Contain("create").And.Contain("import").And.Contain("query").And.Contain("shell"));

        var rootHelp = await RunAsync([]);
        Assert.That(rootHelp.Code, Is.EqualTo(0));
        Assert.That(rootHelp.Output, Does.Contain("Usage: braid"));

        var unknown = await RunAsync(["does-not-exist"]);
        Assert.That(unknown.Code, Is.EqualTo(1));
        Assert.That(unknown.Error, Does.Contain("braid:"));

        var missingArgument = await RunAsync(["query", "only-path"]);
        Assert.That(missingArgument.Code, Is.EqualTo(1));
        Assert.That(missingArgument.Error, Does.Contain("braid:"));
    }

    [Test]
    public async Task CreateInfoCheckCheckpointBackupRestoreAndQueryWorkEndToEnd()
    {
        using var directory = new TempDirectory("cli");
        var dbPath = directory.Combine("app.braid");
        var backupPath = directory.Combine("backup.braid");
        var restoredPath = directory.Combine("restored.braid");

        var create = await RunAsync(["create", dbPath]);
        Assert.That(create.Code, Is.EqualTo(0));
        Assert.That(File.Exists(dbPath), Is.True);
        var createAgain = await RunAsync(["create", dbPath]);
        Assert.That(createAgain.Code, Is.EqualTo(1));
        Assert.That(createAgain.Error, Does.Contain("BRAID-CLI-001"));
        Assert.That((await RunAsync(["create", dbPath, "--overwrite"])).Code, Is.EqualTo(0));

        var readWrite = await RunAsync(["query", dbPath, "CREATE (p:Person {name: 'Alice', age: 30}) RETURN p.name AS name", "--write", "--json"]);
        Assert.That(readWrite.Code, Is.EqualTo(0), readWrite.Error);
        var createdRows = JsonNode.Parse(readWrite.Output)!.AsArray();
        Assert.That(createdRows, Has.Count.EqualTo(1));
        Assert.That(createdRows[0]!["name"]!.GetValue<string>(), Is.EqualTo("Alice"));

        var readOnlyRejection = await RunAsync(["query", dbPath, "CREATE (p:Person {name: 'Blocked'})"]);
        Assert.That(readOnlyRejection.Code, Is.EqualTo(1));
        Assert.That(readOnlyRejection.Error, Does.Contain("BRAID-STOR-005"));

        var queryText = await RunAsync(["query", dbPath, "MATCH (p:Person) RETURN p.name AS name, p.age AS age"]);
        Assert.That(queryText.Code, Is.EqualTo(0), queryText.Error);
        Assert.That(queryText.Output, Does.Contain("name\tage").And.Contain("Alice\t30").And.Contain("(1 rows)"));

        var queryJson = await RunAsync(["query", dbPath, "MATCH (p:Person) WHERE p.age >= $min RETURN p.name AS name", "--param", "min=18", "--json"]);
        Assert.That(queryJson.Code, Is.EqualTo(0), queryJson.Error);
        Assert.That(JsonNode.Parse(queryJson.Output)![0]!["name"]!.GetValue<string>(), Is.EqualTo("Alice"));

        var info = await RunAsync(["info", dbPath, "--json"]);
        Assert.That(info.Code, Is.EqualTo(0), info.Error);
        var infoJson = JsonNode.Parse(info.Output)!;
        Assert.That(infoJson["nodes"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(infoJson["visibleVersion"]!.GetValue<long>(), Is.EqualTo(1));
        Assert.That(infoJson["healthy"]!.GetValue<bool>(), Is.True);

        var check = await RunAsync(["check", dbPath, "--json"]);
        Assert.That(check.Code, Is.EqualTo(0), check.Error);
        Assert.That(JsonNode.Parse(check.Output)!["healthy"]!.GetValue<bool>(), Is.True);
        var checkpoint = await RunAsync(["checkpoint", dbPath]);
        Assert.That(checkpoint.Code, Is.EqualTo(0), checkpoint.Error);

        var backup = await RunAsync(["backup", dbPath, backupPath]);
        Assert.That(backup.Code, Is.EqualTo(0), backup.Error);
        Assert.That(File.Exists(backupPath), Is.True);
        var backupAgain = await RunAsync(["backup", dbPath, backupPath]);
        Assert.That(backupAgain.Code, Is.EqualTo(1));
        Assert.That(backupAgain.Error, Does.Contain("BRAID-CLI-002"));
        Assert.That((await RunAsync(["backup", dbPath, backupPath, "--overwrite"])).Code, Is.EqualTo(0));

        var addSecond = await RunAsync(["query", dbPath, "CREATE (p:Person {name: 'Bob', age: 41})", "--write"]);
        Assert.That(addSecond.Code, Is.EqualTo(0), addSecond.Error);
        Assert.That((await RunAsync(["query", dbPath, "MATCH (p:Person) RETURN p.name AS name", "--json"])).Output, Does.Contain("Bob"));

        var restore = await RunAsync(["restore", backupPath, restoredPath]);
        Assert.That(restore.Code, Is.EqualTo(0), restore.Error);
        var restoredJson = await RunAsync(["query", restoredPath, "MATCH (p:Person) RETURN p.name AS name", "--json"]);
        Assert.That(restoredJson.Code, Is.EqualTo(0), restoredJson.Error);
        var restoredRows = JsonNode.Parse(restoredJson.Output)!.AsArray();
        Assert.That(restoredRows, Has.Count.EqualTo(1));
        Assert.That(restoredRows[0]!["name"]!.GetValue<string>(), Is.EqualTo("Alice"));

        var corruptPath = directory.Combine("corrupt.braid");
        File.WriteAllText(corruptPath, "not a braid file");
        var corruptCheck = await RunAsync(["check", corruptPath, "--json"]);
        Assert.That(corruptCheck.Code, Is.EqualTo(2));
        Assert.That(JsonNode.Parse(corruptCheck.Output)!["healthy"]!.GetValue<bool>(), Is.False);
    }

    [Test]
    public async Task ImportCommandSupportsDryRunGoldensConversionAndBlockedExitCode()
    {
        using var directory = new TempDirectory("cli-import");
        var fixtureDir = RepositoryPaths.LegacyFixturesDirectory;
        var source = Path.Combine(fixtureDir, "rich-valid.sliccdb");
        var blocked = Path.Combine(fixtureDir, "duplicate-hash.sliccdb");
        var destination = directory.Combine("imported.braid");
        var reportPath = directory.Combine("reports", "rich.json");
        var sourceBytes = File.ReadAllBytes(source);

        var dryRun = await RunAsync(["import", source, destination, "--dry-run", "--report", reportPath]);
        Assert.That(dryRun.Code, Is.EqualTo(0), dryRun.Error);
        Assert.That(File.Exists(destination), Is.False);
        Assert.That(File.Exists(reportPath), Is.True);
        var reportJson = JsonNode.Parse(await File.ReadAllTextAsync(reportPath))!;
        Assert.That(reportJson["status"]!.GetValue<string>(), Is.EqualTo("ready-with-warnings"));
        Assert.That(reportJson["counts"]!["nodes"]!.GetValue<int>(), Is.EqualTo(4));

        var blockedRun = await RunAsync(["import", blocked, directory.Combine("blocked.braid"), "--dry-run"]);
        Assert.That(blockedRun.Code, Is.EqualTo(2));
        Assert.That(blockedRun.Output, Does.Contain("duplicate-hash.sliccdb").And.Contain("\"status\": \"blocked\""));
        Assert.That(File.Exists(directory.Combine("blocked.braid")), Is.False);

        var conversion = await RunAsync(["import", source, destination, "--report", reportPath]);
        Assert.That(conversion.Code, Is.EqualTo(0), conversion.Error);
        Assert.That(File.Exists(destination), Is.True);
        Assert.That(File.ReadAllBytes(source), Is.EqualTo(sourceBytes));
        var read = await RunAsync(["query", destination, "MATCH (p:Person) RETURN count(*) AS c", "--json"]);
        Assert.That(read.Code, Is.EqualTo(0), read.Error);
        Assert.That(JsonNode.Parse(read.Output)![0]!["c"]!.GetValue<long>(), Is.EqualTo(3));

        var blockedConvert = await RunAsync(["import", blocked, directory.Combine("blocked-convert.braid")]);
        Assert.That(blockedConvert.Code, Is.EqualTo(2));
        Assert.That(File.Exists(directory.Combine("blocked-convert.braid")), Is.False);
    }

    [Test]
    public async Task ShellRunsReadQueriesContinuesAfterErrorsAndExitsCleanly()
    {
        using var directory = new TempDirectory("cli-shell");
        var dbPath = directory.Combine("shell.braid");
        Assert.That((await RunAsync(["create", dbPath])).Code, Is.EqualTo(0));
        Assert.That((await RunAsync(["query", dbPath, "CREATE (p:Person {name: 'Alice'})", "--write"])).Code, Is.EqualTo(0));
        var input = string.Join("\n", [
            "MATCH (p:Person) RETURN p.name AS name",
            "MATCH (p:Person RETURN p",
            ":help",
            "exit"
        ]) + "\n";
        var shell = await RunAsync(["shell", dbPath], input);
        Assert.That(shell.Code, Is.EqualTo(0), shell.Error);
        Assert.That(shell.Output, Does.Contain("Alice").And.Contain("Enter a text query"));
        Assert.That(shell.Error, Does.Contain("BRAID-QUERY-101"));
    }
}
