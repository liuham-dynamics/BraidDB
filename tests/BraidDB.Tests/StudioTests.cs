using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using BraidDB.Studio;
using BraidDB.Tests.Infrastructure;
using NUnit.Framework;

namespace BraidDB.Tests;

public sealed class StudioTests
{
    [Test]
    public async Task StudioServesUiAndSupportsOpenInspectQueryCreateNodeCheckpointBackup()
    {
        using var directory = new TempDirectory("studio");
        var dbPath = directory.Combine("studio.braid");
        await using (var seed = await BraidDatabase.OpenAsync(dbPath))
        {
            await seed.DisposeAsync();
        }

        await using var handle = await StudioApplication.StartAsync("http://127.0.0.1:0");
        using var client = new HttpClient { BaseAddress = new Uri(handle.BaseAddress) };

        var page = await client.GetStringAsync("/");
        Assert.That(page, Does.Contain("BraidDB Studio").And.Contain("dbPath").And.Contain("/api/query"));

        var noDb = await client.GetAsync("/api/info");
        Assert.That(noDb.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var noDbError = JsonNode.Parse(await noDb.Content.ReadAsStringAsync())!;
        Assert.That(noDbError["error"]!.GetValue<string>(), Is.EqualTo("BRAID-STUDIO-001"));

        var open = await PostAsync(client, "/api/open", new { path = dbPath, write = true });
        Assert.That(open.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var openJson = JsonNode.Parse(await open.Content.ReadAsStringAsync())!;
        Assert.That(openJson["healthy"]!.GetValue<bool>(), Is.True);

        var created = await PostAsync(client, "/api/nodes", new { label = "Person", properties = new { name = "Alice", age = 30 } });
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), await created.Content.ReadAsStringAsync());
        var createdJson = JsonNode.Parse(await created.Content.ReadAsStringAsync())!;
        Assert.That(createdJson["rows"]![0]!["n"]!["properties"]!["name"]!.GetValue<string>(), Is.EqualTo("Alice"));

        var info = JsonNode.Parse(await client.GetStringAsync("/api/info"))!;
        Assert.That(info["nodes"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(info["readWrite"]!.GetValue<bool>(), Is.True);

        var graph = JsonNode.Parse(await client.GetStringAsync("/api/graph?limit=10"))!;
        Assert.That(graph["nodes"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(graph["nodes"]![0]!["labels"]!.AsArray()[0]!.GetValue<string>(), Is.EqualTo("Person"));

        var query = await PostAsync(client, "/api/query", new { text = "MATCH (p:Person) WHERE p.age >= $min RETURN p.name AS name" });
        // Query endpoint uses no parameters by default; verify parameterless query and alias projection.
        Assert.That(query.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest)); // missing $min parameter
        var plain = await PostAsync(client, "/api/query", new { text = "MATCH (p:Person) RETURN p.name AS name, p.age AS age" });
        Assert.That(plain.StatusCode, Is.EqualTo(HttpStatusCode.OK), await plain.Content.ReadAsStringAsync());
        var rows = JsonNode.Parse(await plain.Content.ReadAsStringAsync())!["rows"]!.AsArray();
        Assert.That(rows[0]!["name"]!.GetValue<string>(), Is.EqualTo("Alice"));
        Assert.That(rows[0]!["age"]!.GetValue<long>(), Is.EqualTo(30));

        var badLabel = await PostAsync(client, "/api/nodes", new { label = "bad label", properties = new { } });
        Assert.That(badLabel.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(JsonNode.Parse(await badLabel.Content.ReadAsStringAsync())!["error"]!.GetValue<string>(), Is.EqualTo("BRAID-STUDIO-013"));

        var checkpoint = await PostAsync(client, "/api/checkpoint", new { });
        Assert.That(checkpoint.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var backupPath = directory.Combine("studio-backup.braid");
        var backup = await PostAsync(client, "/api/backup", new { destination = backupPath });
        Assert.That(backup.StatusCode, Is.EqualTo(HttpStatusCode.OK), await backup.Content.ReadAsStringAsync());
        Assert.That(File.Exists(backupPath), Is.True);

        Assert.That((await PostAsync(client, "/api/close", new { })).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var readOnlyOpen = await PostAsync(client, "/api/open", new { path = backupPath, write = false });
        Assert.That(readOnlyOpen.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var rejectedCreate = await PostAsync(client, "/api/nodes", new { label = "Person", properties = new { name = "Bob" } });
        Assert.That(rejectedCreate.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(JsonNode.Parse(await rejectedCreate.Content.ReadAsStringAsync())!["error"]!.GetValue<string>(), Is.EqualTo("BRAID-STUDIO-012"));
    }

    [Test]
    public async Task StudioImportDryRunConversionAndInvalidHandlingWork()
    {
        using var directory = new TempDirectory("studio-import");
        var fixtures = RepositoryPaths.LegacyFixturesDirectory;
        var source = Path.Combine(fixtures, "minimal-valid.sliccdb");
        var invalid = Path.Combine(fixtures, "corrupt-garbage.sliccdb");
        var destination = directory.Combine("imported.braid");

        await using var handle = await StudioApplication.StartAsync("http://127.0.0.1:0");
        using var client = new HttpClient { BaseAddress = new Uri(handle.BaseAddress) };

        var dryRun = await PostAsync(client, "/api/import/dryrun", new { source });
        Assert.That(dryRun.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var dryJson = JsonNode.Parse(await dryRun.Content.ReadAsStringAsync())!;
        Assert.That(dryJson["status"]!.GetValue<string>(), Is.EqualTo("ready-with-warnings"));
        Assert.That(File.Exists(destination), Is.False);

        var converted = await PostAsync(client, "/api/import", new { source, destination });
        Assert.That(converted.StatusCode, Is.EqualTo(HttpStatusCode.OK), await converted.Content.ReadAsStringAsync());
        var convertedJson = JsonNode.Parse(await converted.Content.ReadAsStringAsync())!;
        Assert.That(convertedJson["nodes"]!.GetValue<int>(), Is.EqualTo(2));
        Assert.That(convertedJson["relationships"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(File.Exists(destination), Is.True);

        var badDry = await PostAsync(client, "/api/import/dryrun", new { source = invalid });
        Assert.That(badDry.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(JsonNode.Parse(await badDry.Content.ReadAsStringAsync())!["status"]!.GetValue<string>(), Is.EqualTo("invalid"));
        var badImport = await PostAsync(client, "/api/import", new { source = invalid, destination = directory.Combine("bad.braid") });
        Assert.That(badImport.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(File.Exists(directory.Combine("bad.braid")), Is.False);

        Assert.That((await PostAsync(client, "/api/open", new { path = destination, write = false })).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var graph = JsonNode.Parse(await client.GetStringAsync("/api/graph?limit=10"))!;
        Assert.That(graph["nodes"]!.AsArray(), Has.Count.EqualTo(2));
        Assert.That(graph["relationships"]!.AsArray(), Has.Count.EqualTo(1));
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string uri, object body)
        => client.PostAsync(uri, new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
}
