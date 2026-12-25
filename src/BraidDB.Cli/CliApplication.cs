using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using BraidDB.Legacy.SliccDb;
using BraidDB.Query;

namespace BraidDB.Cli;

/// <summary>Testable in-process implementation of the <c>braid</c> CLI over public BraidDB packages only.</summary>
internal static class CliApplication
{
    internal const int ExitOk = 0;
    internal const int ExitError = 1;
    internal const int ExitNegative = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        var root = BuildRoot(input, output, error);
        var parsed = root.Parse(args);
        if (parsed.Errors.Count > 0)
        {
            foreach (var parseError in parsed.Errors) error.WriteLine("braid: " + parseError.Message);
            error.WriteLine("Run 'braid --help' for usage.");
            return ExitError;
        }

        var configuration = new InvocationConfiguration
        {
            Output = output,
            Error = error,
            EnableDefaultExceptionHandler = false
        };
        try
        {
            return await parsed.InvokeAsync(configuration, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            error.WriteLine("braid: operation cancelled.");
            return ExitError;
        }
        catch (Exception ex)
        {
            WriteError(error, ex);
            return ExitError;
        }
    }

    private static RootCommand BuildRoot(TextReader input, TextWriter output, TextWriter error)
    {
        var root = new RootCommand("BraidDB command-line tooling (braid): create, inspect, check, checkpoint, backup, restore, import legacy SliccDB files, query, and shell.");
        root.SetAction((ParseResult parseResult, CancellationToken cancellationToken) =>
        {
            _ = parseResult;
            _ = cancellationToken;
            output.WriteLine("braid - BraidDB command-line tooling");
            output.WriteLine("Usage: braid <command> [arguments] [options]");
            output.WriteLine("Commands: create, info, check, checkpoint, backup, restore, import, query, shell");
            output.WriteLine("Run 'braid <command> --help' for command options.");
            return Task.FromResult(ExitOk);
        });
        root.Add(BuildCreate(output));
        root.Add(BuildInfo(output));
        root.Add(BuildCheck(output));
        root.Add(BuildCheckpoint(output));
        root.Add(BuildBackup(output));
        root.Add(BuildRestore(output));
        root.Add(BuildImport(output, error));
        root.Add(BuildQuery(output));
        root.Add(BuildShell(input, output, error));
        return root;
    }

    private static Command BuildCreate(TextWriter output)
    {
        var path = new Argument<string>("path") { Description = "Destination .braid database file." };
        var overwrite = new Option<bool>("--overwrite") { Description = "Replace an existing database file after closing it." };
        var command = new Command("create", "Create an empty .braid database file.");
        command.Add(path);
        command.Add(overwrite);
        var encryption = AddEncryptionOptions(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var target = Path.GetFullPath(parseResult.GetValue(path)!);
            var canOverwrite = parseResult.GetValue(overwrite);
            if (File.Exists(target) && !canOverwrite)
                throw new CliException("BRAID-CLI-001", $"Database file '{target}' already exists; use --overwrite to replace it.");
            if (canOverwrite)
            {
                foreach (var sidecar in new[] { target, target + "-wal", target + "-lock" })
                    if (File.Exists(sidecar)) File.Delete(sidecar);
            }

            var options = new BraidOptions { Encryption = ResolveEncryption(parseResult, encryption) };
            await using var db = await BraidDatabase.OpenAsync(target, options, cancellationToken);
            output.WriteLine($"created {target}");
            return ExitOk;
        });
        return command;
    }

    private static Command BuildInfo(TextWriter output)
    {
        var path = new Argument<string>("path") { Description = "Database .braid file." };
        var json = new Option<bool>("--json") { Description = "Emit JSON." };
        var command = new Command("info", "Show database version, counts, and model metadata.");
        command.Add(path);
        command.Add(json);
        var encryption = AddEncryptionOptions(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var target = Path.GetFullPath(parseResult.GetValue(path)!);
            var openOptions = new BraidOptions { Encryption = ResolveEncryption(parseResult, encryption) };
            await using var db = await BraidDatabase.OpenReadOnlyAsync(target, openOptions, cancellationToken: cancellationToken);
            var report = await db.CheckAsync(cancellationToken);
            var info = new
            {
                path = target,
                visibleVersion = db.VisibleVersion,
                checkpointLsn = report.CheckpointLsn,
                visibleLsn = report.VisibleLsn,
                nodes = report.NodeCount,
                relationships = report.RelationshipCount,
                model = db.Model?.Fingerprint ?? "none",
                healthy = report.IsHealthy
            };
            if (parseResult.GetValue(json)) output.WriteLine(JsonSerializer.Serialize(info, JsonOptions));
            else
            {
                output.WriteLine($"path: {info.path}");
                output.WriteLine($"visibleVersion: {info.visibleVersion}");
                output.WriteLine($"checkpointLsn: {info.checkpointLsn}");
                output.WriteLine($"visibleLsn: {info.visibleLsn}");
                output.WriteLine($"nodes: {info.nodes}");
                output.WriteLine($"relationships: {info.relationships}");
                output.WriteLine($"model: {info.model}");
                output.WriteLine($"healthy: {info.healthy}");
            }

            return report.IsHealthy ? ExitOk : ExitNegative;
        });
        return command;
    }

    private static Command BuildCheck(TextWriter output)
    {
        var path = new Argument<string>("path") { Description = "Database .braid file." };
        var json = new Option<bool>("--json") { Description = "Emit JSON." };
        var command = new Command("check", "Validate header, manifests, snapshot, WAL chain, and live index drift.");
        command.Add(path);
        command.Add(json);
        var encryption = AddEncryptionOptions(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var target = Path.GetFullPath(parseResult.GetValue(path)!);
            try
            {
                var openOptions = new BraidOptions { Encryption = ResolveEncryption(parseResult, encryption) };
                await using var db = await BraidDatabase.OpenReadOnlyAsync(target, openOptions, cancellationToken: cancellationToken);
                var report = await db.CheckAsync(cancellationToken);
                if (parseResult.GetValue(json))
                {
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        path = target,
                        healthy = report.IsHealthy,
                        checkpointLsn = report.CheckpointLsn,
                        visibleLsn = report.VisibleLsn,
                        nodes = report.NodeCount,
                        relationships = report.RelationshipCount,
                        issues = report.Issues
                    }, JsonOptions));
                }
                else
                {
                    output.WriteLine(report.IsHealthy ? "healthy" : "unhealthy");
                    output.WriteLine($"checkpointLsn={report.CheckpointLsn} visibleLsn={report.VisibleLsn} nodes={report.NodeCount} relationships={report.RelationshipCount}");
                    foreach (var issue in report.Issues) output.WriteLine("issue: " + issue);
                }

                return report.IsHealthy ? ExitOk : ExitNegative;
            }
            catch (CorruptDatabaseException ex)
            {
                if (parseResult.GetValue(json))
                {
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        path = target,
                        healthy = false,
                        issues = new[] { ex.Message },
                        code = ex.Code
                    }, JsonOptions));
                }
                else
                {
                    output.WriteLine("unhealthy");
                    output.WriteLine($"issue: {ex.Code}: {ex.Message}");
                }

                return ExitNegative;
            }
        });
        return command;
    }

    private static Command BuildCheckpoint(TextWriter output)
    {
        var path = new Argument<string>("path") { Description = "Database .braid file." };
        var command = new Command("checkpoint", "Write a checkpoint snapshot and reclaim the WAL.");
        command.Add(path);
        var encryption = AddEncryptionOptions(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var target = Path.GetFullPath(parseResult.GetValue(path)!);
            var openOptions = new BraidOptions { Encryption = ResolveEncryption(parseResult, encryption) };
            await using var db = await BraidDatabase.OpenAsync(target, openOptions, cancellationToken: cancellationToken);
            await db.CheckpointAsync(cancellationToken);
            output.WriteLine($"checkpointed {target} at version {db.VisibleVersion}");
            return ExitOk;
        });
        return command;
    }

    private static Command BuildBackup(TextWriter output)
    {
        var source = new Argument<string>("source") { Description = "Source database .braid file." };
        var destination = new Argument<string>("destination") { Description = "Self-contained backup file path." };
        var overwrite = new Option<bool>("--overwrite") { Description = "Replace an existing backup destination." };
        var command = new Command("backup", "Write a validated self-contained single-file backup.");
        command.Add(source);
        command.Add(destination);
        command.Add(overwrite);
        var encryption = AddEncryptionOptions(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var sourceFull = Path.GetFullPath(parseResult.GetValue(source)!);
            var destinationFull = Path.GetFullPath(parseResult.GetValue(destination)!);
            if (File.Exists(destinationFull) && !parseResult.GetValue(overwrite))
                throw new CliException("BRAID-CLI-002", $"Backup destination '{destinationFull}' already exists; use --overwrite to replace it.");
            var openOptions = new BraidOptions { Encryption = ResolveEncryption(parseResult, encryption) };
            await using var db = await BraidDatabase.OpenReadOnlyAsync(sourceFull, openOptions, cancellationToken: cancellationToken);
            await db.BackupAsync(destinationFull, cancellationToken);
            output.WriteLine($"backup written {destinationFull} from version {db.VisibleVersion}");
            return ExitOk;
        });
        return command;
    }

    private static Command BuildRestore(TextWriter output)
    {
        var backup = new Argument<string>("backup") { Description = "Backup .braid file." };
        var destination = new Argument<string>("destination") { Description = "Closed destination .braid file." };
        var command = new Command("restore", "Validate a backup and atomically replace a closed destination database.");
        command.Add(backup);
        command.Add(destination);
        var encryption = AddEncryptionOptions(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var backupFull = Path.GetFullPath(parseResult.GetValue(backup)!);
            var destinationFull = Path.GetFullPath(parseResult.GetValue(destination)!);
            var options = new BraidOptions { Encryption = ResolveEncryption(parseResult, encryption) };
            await BraidDatabase.RestoreAsync(backupFull, destinationFull, options, cancellationToken);
            output.WriteLine($"restored {destinationFull} from {backupFull}");
            return ExitOk;
        });
        return command;
    }

    private static Command BuildImport(TextWriter output, TextWriter error)
    {
        var source = new Argument<string>("source") { Description = "Legacy .sliccdb/.siccdb snapshot." };
        var destination = new Argument<string>("destination") { Description = "Destination .braid file (not needed for --dry-run)." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Inspect and report only; do not write a database." };
        var report = new Option<string?>("--report") { Description = "Optional path to write the dry-run JSON report." };
        var overwrite = new Option<bool>("--overwrite") { Description = "Replace an existing destination after backing it up." };
        var command = new Command("import", "Inspect and convert a legacy SliccDB snapshot one-way into .braid.");
        command.Add(source);
        command.Add(destination);
        command.Add(dryRun);
        command.Add(report);
        command.Add(overwrite);
        var encryption = AddEncryptionOptions(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var sourceFull = Path.GetFullPath(parseResult.GetValue(source)!);
            var destinationRaw = parseResult.GetValue(destination);
            if (string.IsNullOrWhiteSpace(destinationRaw) && !parseResult.GetValue(dryRun))
                throw new CliException("BRAID-CLI-003", "Destination path is required unless --dry-run is used.");
            if (parseResult.GetValue(dryRun))
            {
                var inspection = await SliccDbImporter.InspectAsync(sourceFull, cancellationToken: cancellationToken);
                await WriteImportReportAsync(inspection, parseResult.GetValue(report), cancellationToken);
                output.WriteLine(inspection.ToJson());
                return inspection.CanImport ? ExitOk : ExitNegative;
            }

            try
            {
                var result = await SliccDbImporter.ImportAsync(
                    sourceFull,
                    Path.GetFullPath(destinationRaw!),
                    new LegacyImportOptions
                    {
                        OverwriteExisting = parseResult.GetValue(overwrite),
                        Encryption = ResolveEncryption(parseResult, encryption)
                    },
                    cancellationToken);
                await WriteImportReportAsync(result.Report, parseResult.GetValue(report), cancellationToken);
                output.WriteLine($"imported {result.ImportedNodes} nodes and {result.ImportedRelationships} relationships into {result.DestinationPath}");
                if (result.BackupPath is not null) output.WriteLine($"backup {result.BackupPath}");
                return ExitOk;
            }
            catch (LegacyImportException ex) when (ex.Report is not null)
            {
                await WriteImportReportAsync(ex.Report, parseResult.GetValue(report), cancellationToken);
                output.WriteLine(ex.Report.ToJson());
                error.WriteLine($"{ex.Code}: {ex.Message}");
                return ex.Report.CanImport ? ExitError : ExitNegative;
            }
        });
        return command;
    }

    private static Command BuildQuery(TextWriter output)
    {
        var path = new Argument<string>("path") { Description = "Database .braid file." };
        var text = new Argument<string>("query") { Description = "Cypher-compatible, GQL-aligned subset text query." };
        var parameters = new Option<string[]>("--param") { Description = "Named parameter as name=value (repeatable)." };
        parameters.Arity = ArgumentArity.ZeroOrMore;
        var write = new Option<bool>("--write") { Description = "Open read-write and allow data-modification statements (auto-commit)." };
        var json = new Option<bool>("--json") { Description = "Emit rows as a JSON array of objects." };
        var maxRows = new Option<int>("--max-rows") { Description = "Maximum materialized rows (default 10000).", DefaultValueFactory = _ => 10_000 };
        var command = new Command("query", "Execute one text query against a .braid database.");
        command.Add(path);
        command.Add(text);
        command.Add(parameters);
        command.Add(write);
        command.Add(json);
        command.Add(maxRows);
        var encryption = AddEncryptionOptions(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var target = Path.GetFullPath(parseResult.GetValue(path)!);
            var query = parseResult.GetValue(text)!;
            var parameterValues = ParseParameters(parseResult.GetValue(parameters) ?? []);
            var options = new QueryExecutionOptions
            {
                Parameters = parameterValues,
                MaxRows = parseResult.GetValue(maxRows)
            };
            var writable = parseResult.GetValue(write);
            var openOptions = new BraidOptions { Encryption = ResolveEncryption(parseResult, encryption) };
            await using var db = writable
                ? await BraidDatabase.OpenAsync(target, openOptions, cancellationToken: cancellationToken)
                : await BraidDatabase.OpenReadOnlyAsync(target, openOptions, cancellationToken: cancellationToken);
            var result = await db.QueryAsync(query, options, cancellationToken);
            WriteQueryResult(result, parseResult.GetValue(json), output);
            return ExitOk;
        });
        return command;
    }

    private static Command BuildShell(TextReader input, TextWriter output, TextWriter error)
    {
        var path = new Argument<string>("path") { Description = "Database .braid file." };
        var write = new Option<bool>("--write") { Description = "Open read-write (auto-commit write statements)." };
        var maxRows = new Option<int>("--max-rows") { Description = "Maximum materialized rows per query (default 1000).", DefaultValueFactory = _ => 1_000 };
        var command = new Command("shell", "Interactive text-query shell; commands exit, quit, :help.");
        command.Add(path);
        command.Add(write);
        command.Add(maxRows);
        var encryption = AddEncryptionOptions(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var target = Path.GetFullPath(parseResult.GetValue(path)!);
            var writable = parseResult.GetValue(write);
            var openOptions = new BraidOptions { Encryption = ResolveEncryption(parseResult, encryption) };
            await using var db = writable
                ? await BraidDatabase.OpenAsync(target, openOptions, cancellationToken: cancellationToken)
                : await BraidDatabase.OpenReadOnlyAsync(target, openOptions, cancellationToken: cancellationToken);
            var interactive = ReferenceEquals(input, Console.In);
            if (interactive) output.WriteLine("braid shell (type exit/quit or :help)");
            while (true)
            {
                if (interactive) output.Write(writable ? "braid(rw)> " : "braid(ro)> ");
                var line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null) break;
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                if (trimmed is "exit" or "quit" or ":quit" or "\\q") break;
                if (trimmed is ":help" or "help" or "\\h")
                {
                    output.WriteLine("Enter a text query ending with semicolon optional; exit/quit leaves the shell.");
                    continue;
                }

                try
                {
                    var result = await db.QueryAsync(trimmed, new QueryExecutionOptions { MaxRows = parseResult.GetValue(maxRows) }, cancellationToken).ConfigureAwait(false);
                    WriteQueryResult(result, json: false, output);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (BraidException ex)
                {
                    error.WriteLine($"{ex.Code}: {ex.Message}");
                }
            }

            return ExitOk;
        });
        return command;
    }

    private static (Option<string?> PassphraseFile, Option<string?> PassphraseEnv, Option<string?> KeyFile) AddEncryptionOptions(Command command)
    {
        var passphraseFile = new Option<string?>("--passphrase-file") { Description = "Read the encryption passphrase from the first line of a file (never pass secrets on the command line)." };
        var passphraseEnv = new Option<string?>("--passphrase-env") { Description = "Read the encryption passphrase from the named environment variable." };
        var keyFile = new Option<string?>("--key-file") { Description = "Read a 32-byte raw/Base64/hex AES-256 key from a file (external-key encryption)." };
        command.Add(passphraseFile);
        command.Add(passphraseEnv);
        command.Add(keyFile);
        return (passphraseFile, passphraseEnv, keyFile);
    }

    private static BraidEncryptionOptions? ResolveEncryption(ParseResult parseResult, (Option<string?> PassphraseFile, Option<string?> PassphraseEnv, Option<string?> KeyFile) options)
    {
        var passphraseFile = parseResult.GetValue(options.PassphraseFile);
        var passphraseEnv = parseResult.GetValue(options.PassphraseEnv);
        var keyFile = parseResult.GetValue(options.KeyFile);
        var supplied = (passphraseFile is not null ? 1 : 0) + (passphraseEnv is not null ? 1 : 0) + (keyFile is not null ? 1 : 0);
        if (supplied == 0) return null;
        if (supplied > 1) throw new BraidCryptoException("BRAID-CRYPTO-004", "Specify only one of --passphrase-file, --passphrase-env, or --key-file.");
        if (passphraseFile is not null)
        {
            var text = File.ReadAllText(passphraseFile);
            var newline = text.IndexOfAny(['\r', '\n']);
            var passphrase = newline >= 0 ? text[..newline] : text;
            return ValidateEncryption(new BraidEncryptionOptions { Passphrase = passphrase });
        }

        if (passphraseEnv is not null)
        {
            var passphrase = Environment.GetEnvironmentVariable(passphraseEnv);
            if (string.IsNullOrEmpty(passphrase))
                throw new BraidCryptoException("BRAID-CRYPTO-004", $"Environment variable '{passphraseEnv}' is not set or empty.");
            return ValidateEncryption(new BraidEncryptionOptions { Passphrase = passphrase });
        }

        var bytes = File.ReadAllBytes(keyFile!);
        byte[] key;
        if (bytes.Length == 32)
        {
            key = bytes;
        }
        else
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes).Trim();
            if (text.Length == 64)
            {
                try { key = Convert.FromHexString(text); }
                catch (FormatException) { throw new BraidCryptoException("BRAID-CRYPTO-004", "Key file is not a valid 32-byte raw, Base64, or hex AES-256 key."); }
            }
            else
            {
                try { key = Convert.FromBase64String(text); }
                catch (FormatException) { throw new BraidCryptoException("BRAID-CRYPTO-004", "Key file is not a valid 32-byte raw, Base64, or hex AES-256 key."); }
            }
        }

        return ValidateEncryption(new BraidEncryptionOptions { Key = key });
    }

    private static BraidEncryptionOptions ValidateEncryption(BraidEncryptionOptions options) => options;

    private static Dictionary<string, object?> ParseParameters(string[] entries)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var equals = entry.IndexOf('=');
            if (equals <= 0) throw new CliException("BRAID-CLI-004", $"Parameter '{entry}' must use name=value syntax.");
            var name = entry[..equals];
            var value = entry[(equals + 1)..];
            if (string.IsNullOrWhiteSpace(name)) throw new CliException("BRAID-CLI-004", "Parameter name must not be empty.");
            result[name] = ParseParameterValue(value);
        }

        return result;
    }

    private static object? ParseParameterValue(string value)
    {
        if (string.Equals(value, "null", StringComparison.OrdinalIgnoreCase)) return null;
        if (bool.TryParse(value, out var boolean)) return boolean;
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) return integer;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return number;
        return value;
    }

    private static void WriteQueryResult(QueryResult result, bool json, TextWriter output)
    {
        if (json)
        {
            var rows = result.Rows.Select(row =>
            {
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var column in result.Columns) values[column] = row.GetValue(column);
                return values;
            }).ToArray();
            output.WriteLine(JsonSerializer.Serialize(rows, JsonOptions));
            return;
        }

        output.WriteLine(string.Join("\t", result.Columns));
        foreach (var row in result.Rows)
            output.WriteLine(string.Join("\t", result.Columns.Select(column => FormatValue(row.GetValue(column)))));
        output.WriteLine($"({result.Rows.Count} rows)");
    }

    private static string FormatValue(object? value)
    {
        if (value is null) return "null";
        if (value is QueryNode node) return $"node({node.Id}:{string.Join(":", node.Labels)})";
        if (value is QueryRelationship relationship) return $"relationship({relationship.Id}:{relationship.Type})";
        if (value is QueryPath path) return $"path(length={path.Length})";
        if (value is System.Collections.IEnumerable enumerable and not string)
            return "[" + string.Join(", ", enumerable.Cast<object?>().Select(FormatValue)) + "]";
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static async ValueTask WriteImportReportAsync(LegacyImportReport report, string? reportPath, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(reportPath)) await report.WriteJsonAsync(reportPath, cancellationToken).ConfigureAwait(false);
    }

    private static void WriteError(TextWriter error, Exception ex)
    {
        if (ex is BraidException braid) error.WriteLine($"{braid.Code}: {braid.Message}");
        else error.WriteLine($"braid: {ex.Message}");
    }
}

internal sealed class CliException(string code, string message) : BraidException(code, message);
