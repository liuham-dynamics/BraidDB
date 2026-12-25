using System.Net;
using System.Text.Json;
using BraidDB.Legacy.SliccDb;
using BraidDB.Query;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BraidDB.Studio;

internal sealed class StudioServerHandle(WebApplication app, string baseAddress) : IAsyncDisposable
{
    public string BaseAddress { get; } = baseAddress;
    public Task Completion => app.WaitForShutdownAsync();
    public async ValueTask DisposeAsync()
    {
        await app.StopAsync().ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>Local thin web UI over public BraidDB/Query/importer APIs; no internal mutable access.</summary>
internal static class StudioApplication
{
    internal static async Task<int> RunAsync(string[] args)
    {
        var app = BuildApp(args, configureUrls: false);
        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }

    internal static async Task<StudioServerHandle> StartAsync(string url = "http://127.0.0.1:0", CancellationToken cancellationToken = default)
    {
        var app = url.EndsWith(":0", StringComparison.Ordinal)
            ? BuildApp([], configureUrls: false, ephemeralLoopback: true)
            : BuildApp(["--urls", url], configureUrls: true);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        var bound = addresses?.FirstOrDefault() ?? app.Urls.FirstOrDefault() ?? url;
        return new StudioServerHandle(app, bound);
    }

    private static WebApplication BuildApp(string[] args, bool configureUrls, bool ephemeralLoopback = false)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.ClearProviders();
        if (ephemeralLoopback) builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        else if (configureUrls) builder.WebHost.UseUrls(args[1]);
        else if (!args.Any(argument => argument == "--urls" || argument.StartsWith("--urls=", StringComparison.Ordinal)))
            builder.WebHost.UseUrls("http://127.0.0.1:5088"); // loopback-only local Studio default

        builder.Services.AddSingleton<StudioSession>();
        var app = builder.Build();
        var session = app.Services.GetRequiredService<StudioSession>();
        app.Lifetime.ApplicationStopping.Register(() => session.Dispose());
        app.MapGet("/", () => Results.Content(StudioUi.Page, "text/html", System.Text.Encoding.UTF8));
        app.MapPost("/api/open", async (HttpRequest request, CancellationToken ct) =>
        {
            var body = await ReadJsonAsync<OpenRequest>(request, ct);
            return await GuardAsync(async () =>
            {
                var info = await session.OpenAsync(body.Path, body.Write, body.Passphrase, ct);
                return Results.Json(info, StudioJson.Options);
            });
        });
        app.MapPost("/api/close", async (CancellationToken ct) =>
        {
            await session.CloseAsync(ct);
            return Results.Json(new { closed = true }, StudioJson.Options);
        });
        app.MapGet("/api/info", async (CancellationToken ct) =>
            await GuardAsync(async () => Results.Json(await session.InfoAsync(ct), StudioJson.Options)));
        app.MapGet("/api/graph", async (HttpRequest request, CancellationToken ct) =>
        {
            var limit = int.TryParse(request.Query["limit"], out var parsed) && parsed > 0 ? Math.Min(parsed, 500) : 100;
            return await GuardAsync(async () => Results.Json(await session.GraphAsync(limit, ct), StudioJson.Options));
        });
        app.MapPost("/api/query", async (HttpRequest request, CancellationToken ct) =>
        {
            var body = await ReadJsonAsync<QueryRequest>(request, ct);
            return await GuardAsync(async () => Results.Json(await session.QueryAsync(body.Text, ct), StudioJson.Options));
        });
        app.MapPost("/api/nodes", async (HttpRequest request, CancellationToken ct) =>
        {
            var body = await ReadJsonAsync<CreateNodeRequest>(request, ct);
            return await GuardAsync(async () => Results.Json(await session.CreateNodeAsync(body.Label, body.Properties, ct), StudioJson.Options));
        });
        app.MapPost("/api/checkpoint", async (CancellationToken ct) =>
            await GuardAsync(async () =>
            {
                await session.CheckpointAsync(ct);
                return Results.Json(new { checkpointed = true }, StudioJson.Options);
            }));
        app.MapPost("/api/backup", async (HttpRequest request, CancellationToken ct) =>
        {
            var body = await ReadJsonAsync<BackupRequest>(request, ct);
            return await GuardAsync(async () =>
            {
                await session.BackupAsync(body.Destination, ct);
                return Results.Json(new { backup = body.Destination }, StudioJson.Options);
            });
        });
        app.MapPost("/api/import/dryrun", async (HttpRequest request, CancellationToken ct) =>
        {
            var body = await ReadJsonAsync<ImportRequest>(request, ct);
            return await GuardAsync(async () =>
            {
                var report = await SliccDbImporter.InspectAsync(body.Source, cancellationToken: ct);
                return Results.Text(report.ToJson(), "application/json");
            });
        });
        app.MapPost("/api/import", async (HttpRequest request, CancellationToken ct) =>
        {
            var body = await ReadJsonAsync<ImportRequest>(request, ct);
            return await GuardAsync(async () =>
            {
                var encryption = string.IsNullOrEmpty(body.Passphrase)
                    ? null
                    : new BraidEncryptionOptions { Passphrase = body.Passphrase };
                var result = await SliccDbImporter.ImportAsync(body.Source, body.Destination ?? string.Empty,
                    new LegacyImportOptions { OverwriteExisting = body.Overwrite, Encryption = encryption }, ct);
                return Results.Json(new
                {
                    destination = result.DestinationPath,
                    backup = result.BackupPath,
                    nodes = result.ImportedNodes,
                    relationships = result.ImportedRelationships,
                    report = new
                    {
                        status = result.Report.Status.ToString(),
                        counts = result.Report.Counts,
                        issues = result.Report.Issues
                    }
                }, StudioJson.Options);
            });
        });
        return app;
    }

    private static async Task<T> ReadJsonAsync<T>(HttpRequest request, CancellationToken ct)
    {
        var value = await JsonSerializer.DeserializeAsync<T>(request.Body, StudioJson.Options, ct).ConfigureAwait(false);
        return value ?? throw new StudioException("BRAID-STUDIO-002", "Request body is required.");
    }

    private static async Task<IResult> GuardAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (StudioException ex)
        {
            return Results.Json(new { error = ex.Code, message = ex.Message }, StudioJson.Options, statusCode: 400);
        }
        catch (BraidException ex)
        {
            return Results.Json(new { error = ex.Code, message = ex.Message }, StudioJson.Options, statusCode: 400);
        }
        catch (JsonException ex)
        {
            return Results.Json(new { error = "BRAID-STUDIO-003", message = "Invalid JSON request: " + ex.Message }, StudioJson.Options, statusCode: 400);
        }
        catch (IOException ex)
        {
            return Results.Json(new { error = "BRAID-STUDIO-004", message = ex.Message }, StudioJson.Options, statusCode: 400);
        }
    }
}

internal static class StudioJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
}

internal sealed class StudioException(string code, string message) : BraidException(code, message);

internal sealed class StudioSession : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private BraidDatabase? _database;
    private string? _path;
    private bool _write;
    private int _disposed;

    public async ValueTask<object> OpenAsync(string path, bool write, string? passphrase, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath)) throw new StudioException("BRAID-STUDIO-010", $"Database file '{fullPath}' does not exist.");
            BraidDatabase? next = null;
            try
            {
                var openOptions = string.IsNullOrEmpty(passphrase)
                    ? new BraidOptions()
                    : new BraidOptions { Encryption = new BraidEncryptionOptions { Passphrase = passphrase } };
                next = write
                    ? await BraidDatabase.OpenAsync(fullPath, openOptions, cancellationToken: ct)
                    : await BraidDatabase.OpenReadOnlyAsync(fullPath, openOptions, cancellationToken: ct);
                var report = await next.CheckAsync(ct);
                var previous = _database;
                _database = next;
                _path = fullPath;
                _write = write;
                if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
                return new { path = fullPath, write, healthy = report.IsHealthy, visibleVersion = next.VisibleVersion };
            }
            catch
            {
                if (next is not null) await next.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask CloseAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_database is not null) await _database.DisposeAsync().ConfigureAwait(false);
            _database = null;
            _path = null;
            _write = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<object> InfoAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (db, path, write) = RequireOpen();
            var report = await db.CheckAsync(ct).ConfigureAwait(false);
            return new
            {
                path,
                readWrite = write,
                visibleVersion = db.VisibleVersion,
                checkpointLsn = report.CheckpointLsn,
                visibleLsn = report.VisibleLsn,
                nodes = report.NodeCount,
                relationships = report.RelationshipCount,
                model = db.Model?.Fingerprint ?? "none",
                healthy = report.IsHealthy,
                issues = report.Issues
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<object> GraphAsync(int limit, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (db, _, _) = RequireOpen();
            var nodeResult = await db.QueryAsync($"MATCH (n) RETURN n LIMIT {limit}", ct).ConfigureAwait(false);
            var relationshipResult = await db.QueryAsync($"MATCH ()-[r]->() RETURN r LIMIT {limit}", ct).ConfigureAwait(false);
            var nodes = nodeResult.Rows.Select(row => row.GetValue("n")).OfType<QueryNode>().Select(node => new
            {
                id = node.Id,
                labels = node.Labels,
                properties = node.Properties
            }).ToArray();
            var relationships = relationshipResult.Rows.Select(row => row.GetValue("r")).OfType<QueryRelationship>().Select(rel => new
            {
                id = rel.Id,
                type = rel.Type,
                sourceId = rel.SourceId,
                targetId = rel.TargetId,
                properties = rel.Properties
            }).ToArray();
            return new { nodes, relationships };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<object> QueryAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new StudioException("BRAID-STUDIO-011", "Query text is required.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (db, _, _) = RequireOpen();
            return await RunQueryAsync(db, text, new QueryExecutionOptions { MaxRows = 10_000 }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<object> CreateNodeAsync(string label, Dictionary<string, object?>? properties, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(label) || !IsSimpleName(label)) throw new StudioException("BRAID-STUDIO-013", "Label must be an identifier (letters, digits, underscore).");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_write) throw new StudioException("BRAID-STUDIO-012", "Database is open read-only; reopen with Write enabled to create nodes.");
            var (db, _, _) = RequireOpen();
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            var assignments = new List<string>();
            var index = 0;
            foreach (var (key, value) in properties ?? [])
            {
                if (!IsSimpleName(key)) throw new StudioException("BRAID-STUDIO-014", $"Property name '{key}' must be an identifier.");
                values[$"p{index}"] = value is JsonElement element ? JsonToClr(element) : value;
                assignments.Add($"`{key}`: $p{index}");
                index++;
            }

            var pattern = $"CREATE (n:`{label}`" + (assignments.Count > 0 ? " {" + string.Join(", ", assignments) + "}" : string.Empty) + ") RETURN n";
            return await RunQueryAsync(db, pattern, new QueryExecutionOptions { Parameters = values, MaxRows = 1 }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async ValueTask<object> RunQueryAsync(BraidDatabase db, string text, QueryExecutionOptions options, CancellationToken ct)
    {
        var result = await db.QueryAsync(text, options, ct).ConfigureAwait(false);
        return new
        {
            columns = result.Columns,
            rows = result.Rows.Select(row =>
            {
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var column in result.Columns) values[column] = StudioValue(row.GetValue(column));
                return values;
            }).ToArray(),
            isWrite = result.IsWrite,
            summary = new
            {
                nodesCreated = result.Summary.NodesCreated,
                relationshipsCreated = result.Summary.RelationshipsCreated,
                propertiesSet = result.Summary.PropertiesSet,
                nodesDeleted = result.Summary.NodesDeleted,
                relationshipsDeleted = result.Summary.RelationshipsDeleted
            }
        };
    }
    public async ValueTask CheckpointAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (db, _, _) = RequireOpen();
            await db.CheckpointAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask BackupAsync(string destination, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(destination)) throw new StudioException("BRAID-STUDIO-015", "Backup destination is required.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (db, _, _) = RequireOpen();
            await db.BackupAsync(Path.GetFullPath(destination), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private (BraidDatabase Db, string Path, bool Write) RequireOpen()
    {
        ThrowIfDisposed();
        if (_database is null || _path is null) throw new StudioException("BRAID-STUDIO-001", "No database is open in Studio.");
        return (_database, _path, _write);
    }

    private static bool IsSimpleName(string value)
        => value.Length > 0 && (char.IsLetter(value[0]) || value[0] == '_') && value.All(ch => char.IsLetterOrDigit(ch) || ch == '_');

    private static object? StudioValue(object? value)
        => value switch
        {
            QueryNode node => new { id = node.Id, labels = node.Labels, properties = node.Properties },
            QueryRelationship rel => new { id = rel.Id, type = rel.Type, sourceId = rel.SourceId, targetId = rel.TargetId, properties = rel.Properties },
            _ => value
        };

    private static object? JsonToClr(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.GetRawText()
        };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _database?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _database = null;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}

internal sealed class OpenRequest
{
    public required string Path { get; init; }
    public bool Write { get; init; }
    public string? Passphrase { get; init; }
}

internal sealed class QueryRequest
{
    public required string Text { get; init; }
}

internal sealed class CreateNodeRequest
{
    public required string Label { get; init; }
    public Dictionary<string, object?>? Properties { get; init; }
}

internal sealed class BackupRequest
{
    public required string Destination { get; init; }
}

internal sealed class ImportRequest
{
    public required string Source { get; init; }
    public string? Destination { get; init; }
    public bool Overwrite { get; init; }
    public string? Passphrase { get; init; }
}
