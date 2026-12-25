using BraidDB.Internal;
using BraidDB.Values;

namespace BraidDB.Legacy.SliccDb;

/// <summary>Bounded, one-way importer for legacy SliccDB (<c>.sliccdb</c>/<c>.siccdb</c>) snapshots into BraidDB <c>.braid</c> files</summary>
public static class SliccDbImporter
{
    private static readonly HashSet<string> KnownLegacyTypes = new(StringComparer.Ordinal)
    {
        "System.String", "System.Boolean", "System.Byte", "System.SByte", "System.Int16", "System.UInt16",
        "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.Single", "System.Double",
        "System.Decimal", "System.Char", "System.DateTime", "System.DateTimeOffset", "System.TimeSpan", "System.Guid"
    };

    /// <summary>Inspects a legacy snapshot without modifying the source or writing any database file (dry-run report)</summary>
    /// <param name="sourcePath">Legacy <c>.sliccdb</c>/<c>.siccdb</c> path.</param>
    /// <param name="options">Optional reader safety limits.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async ValueTask<LegacyImportReport> InspectAsync(string sourcePath, LegacyImportOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (report, _) = await AnalyzeAsync(sourcePath, options, cancellationToken).ConfigureAwait(false);
        return report;
    }

    /// <summary>Converts a legacy snapshot one-way into a new <c>.braid</c> database; source files are never modified</summary>
    /// <param name="sourcePath">Legacy <c>.sliccdb</c>/<c>.siccdb</c> path.</param>
    /// <param name="destinationPath">Destination <c>.braid</c> file path.</param>
    /// <param name="options">Optional reader safety limits and overwrite policy.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async ValueTask<LegacyImportResult> ImportAsync(
        string sourcePath,
        string destinationPath,
        LegacyImportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var resolved = options ?? new LegacyImportOptions();
        resolved.Validate();
        var (report, data) = await AnalyzeAsync(sourcePath, resolved, cancellationToken).ConfigureAwait(false);
        if (!report.CanImport || data is null)
        {
            var code = report.Status == LegacyImportStatus.Invalid ? "BRAID-LEGACY-011" : "BRAID-LEGACY-012";
            throw new LegacyImportException(code, $"Legacy snapshot '{report.Fixture}' is {report.Status}; conversion was not started and no destination file was written.", report: report);
        }

        var destinationFull = Path.GetFullPath(destinationPath);
        if (string.Equals(Path.GetFullPath(sourcePath), destinationFull, StringComparison.OrdinalIgnoreCase))
            throw new LegacyImportException("BRAID-LEGACY-013", "Source and destination paths must be different; the legacy file is read-only.", report: report);
        if (File.Exists(destinationFull) && !resolved.OverwriteExisting)
            throw new LegacyImportException("BRAID-LEGACY-014", "Destination already exists; set OverwriteExisting to replace it after an explicit backup.", report: report);

        var directory = Path.GetDirectoryName(destinationFull) ?? ".";
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, "." + Path.GetFileName(destinationFull) + ".import-" + Guid.NewGuid().ToString("N") + ".braid");
        string? backupPath = null;
        try
        {
            var nodeIds = new Dictionary<string, NodeId>(StringComparer.Ordinal);
            await using (var db = await BraidDatabase.OpenAsync(tempPath, new BraidOptions { Encryption = resolved.Encryption }, cancellationToken).ConfigureAwait(false))
            {
                await using var session = await db.BeginWriteAsync(cancellationToken).ConfigureAwait(false);
                var textSession = (ITextSession)session;
                foreach (var node in data.Nodes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var properties = new Dictionary<string, GraphValue>(StringComparer.Ordinal);
                    foreach (var (key, value) in node.PropertyList)
                    {
                        if (value is not null) properties[key] = GraphValue.From(value);
                    }

                    nodeIds.Add(node.Hash, textSession.CreateTextNode(node.Labels.ToArray(), properties));
                }

                foreach (var relation in data.Relations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var properties = new Dictionary<string, GraphValue>(StringComparer.Ordinal);
                    foreach (var (key, value) in relation.PropertyList)
                    {
                        if (value is not null) properties[key] = GraphValue.From(value);
                    }

                    if (relation.Labels.Count > 0)
                    {
                        properties["legacyLabels"] = GraphValue.FromList(relation.Labels.Select(GraphValue.From));
                    }

                    textSession.CreateTextRelationship(relation.RelationName, nodeIds[relation.SourceHash], nodeIds[relation.TargetHash], properties);
                }

                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (File.Exists(destinationFull))
            {
                backupPath = destinationFull + ".pre-import.bak";
                if (File.Exists(backupPath))
                    throw new LegacyImportException("BRAID-LEGACY-015", $"Backup destination '{backupPath}' already exists; move it before importing.", report: report);
                File.Copy(destinationFull, backupPath, overwrite: false);
            }

            File.Move(tempPath, destinationFull, overwrite: true);
            return new LegacyImportResult(report, destinationFull, backupPath, data.Nodes.Count, data.Relations.Count);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (IOException)
            {
                // Best-effort cleanup; the temporary file is never the destination.
            }

            throw;
        }
    }

    private static async ValueTask<(LegacyImportReport Report, LegacySnapshotData? Data)> AnalyzeAsync(
        string sourcePath,
        LegacyImportOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var resolved = options ?? new LegacyImportOptions();
        resolved.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("Legacy SliccDB snapshot was not found.", fullPath);
        var fixture = Path.GetFileName(fullPath);
        var length = new FileInfo(fullPath).Length;
        if (length > resolved.MaxFileBytes)
        {
            return (Invalid(fixture, $"Legacy snapshot size {length} bytes exceeds the configured limit {resolved.MaxFileBytes} bytes; fail closed and do not write output."), null);
        }

        byte[] bytes;
        await using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (stream.Length > resolved.MaxFileBytes)
                return (Invalid(fixture, $"Legacy snapshot size {stream.Length} bytes exceeds the configured limit {resolved.MaxFileBytes} bytes; fail closed and do not write output."), null);
            bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        LegacySnapshotData data;
        try
        {
            data = LegacySnapshotReader.Read(bytes, resolved);
        }
        catch (LegacyDecodeException ex)
        {
            var message = ex.NotReadableRoot
                ? "Input is not a readable SliccDB MessagePack snapshot; no output file may be written."
                : "Input is truncated/corrupt SliccDB MessagePack; fail closed and do not write output.";
            return (Invalid(fixture, message), null);
        }

        return (BuildReport(fixture, data), data);
    }

    private static LegacyImportReport Invalid(string fixture, string message)
        => new()
        {
            Fixture = fixture,
            Status = LegacyImportStatus.Invalid,
            Issues = [new LegacyImportIssue("error", "InvalidLegacyFormat", "file", message)]
        };

    private static LegacyImportReport BuildReport(string fixture, LegacySnapshotData data)
    {
        var issues = new List<LegacyImportIssue>();
        var schemasByLabel = data.Schemas.GroupBy(schema => schema.Label, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        foreach (var schema in data.Schemas.OrderBy(schema => schema.Label, StringComparer.Ordinal))
        {
            foreach (var property in schema.Properties)
            {
                if (!KnownLegacyTypes.Contains(property.FullTypeName))
                {
                    issues.Add(new LegacyImportIssue(
                        "warning",
                        "UnmappedSchemaType",
                        $"schema:{schema.Label}.{property.Name}",
                        $"Schema type '{property.FullTypeName}' cannot be resolved; property will remain untyped/absent until reviewed."));
                }
            }

            var summary = string.Join(", ", schema.Properties.Select(property => property.Name + ":" + property.FullTypeName));
            issues.Add(new LegacyImportIssue(
                "warning",
                "LegacySchemaReview",
                $"schema:{schema.Label}",
                $"Schema properties require explicit typed-mapping review ({summary})."));
        }

        var nodeHashCounts = data.Nodes.GroupBy(node => node.Hash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        foreach (var duplicate in nodeHashCounts.Where(pair => pair.Value > 1).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            issues.Add(new LegacyImportIssue(
                "error",
                "DuplicateLegacyHash",
                "node:" + duplicate.Key,
                $"{duplicate.Value} nodes share legacy hash '{duplicate.Key}'; import requires explicit resolution."));
        }

        // Deterministic issue phases: all node null-value warnings, then relation null-value warnings, then missing schema properties, then relationship errors/labels.
        foreach (var node in data.Nodes)
        {
            foreach (var (key, value) in node.PropertyList)
            {
                if (value is null)
                {
                    issues.Add(new LegacyImportIssue(
                        "warning",
                        "NullPropertyValue",
                        $"node:{node.Hash}.{key}",
                        $"Legacy property '{key}' has a null value; it will be imported as an absent property."));
                }
            }
        }

        var relationGroups = data.Relations
            .Select(relation => (Relation: relation, Key: relation.RelationName + "\0" + relation.SourceHash + "\0" + relation.TargetHash))
            .ToLookup(item => item.Key, item => item.Relation, StringComparer.Ordinal);
        var relationKeyCounts = relationGroups.ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var relationOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var relationIdentities = new List<(LegacyRelation Relation, string Identity)>(data.Relations.Count);
        foreach (var relation in data.Relations)
        {
            var key = relation.RelationName + "\0" + relation.SourceHash + "\0" + relation.TargetHash;
            relationOrdinals.TryGetValue(key, out var ordinal);
            relationOrdinals[key] = ordinal + 1;
            var identity = $"relation:{relation.RelationName}:{relation.SourceHash}->{relation.TargetHash}";
            if (relationKeyCounts[key] > 1) identity += ":" + ordinal;
            relationIdentities.Add((relation, identity));
        }

        foreach (var (relation, identity) in relationIdentities)
        {
            foreach (var (property, value) in relation.PropertyList)
            {
                if (value is null)
                {
                    issues.Add(new LegacyImportIssue(
                        "warning",
                        "NullPropertyValue",
                        identity + "." + property,
                        $"Legacy property '{property}' has a null value; it will be imported as an absent property."));
                }
            }
        }

        foreach (var node in data.Nodes)
        {
            foreach (var label in node.Labels)
            {
                if (!schemasByLabel.TryGetValue(label, out var schema)) continue;
                foreach (var property in schema.Properties)
                {
                    if (!node.PropertyList.Any(pair => string.Equals(pair.Key, property.Name, StringComparison.Ordinal)))
                    {
                        issues.Add(new LegacyImportIssue(
                            "warning",
                            "MissingSchemaProperty",
                            $"node:{node.Hash}.{property.Name}",
                            $"Node labelled {label} is missing schema property '{property.Name}'; the target model requires an explicit default/existence decision."));
                    }
                }
            }
        }

        foreach (var (relation, identity) in relationIdentities)
        {
            var sourceExists = nodeHashCounts.ContainsKey(relation.SourceHash);
            var targetExists = nodeHashCounts.ContainsKey(relation.TargetHash);
            if (!sourceExists)
            {
                issues.Add(new LegacyImportIssue(
                    "error",
                    "DanglingRelationship",
                    identity,
                    $"Source node legacy hash '{relation.SourceHash}' does not exist."));
            }

            if (!targetExists)
            {
                issues.Add(new LegacyImportIssue(
                    "error",
                    "DanglingRelationship",
                    identity,
                    $"Target node legacy hash '{relation.TargetHash}' does not exist."));
            }
        }

        foreach (var (relation, identity) in relationIdentities)
        {
            if (relation.Labels.Count > 0)
            {
                issues.Add(new LegacyImportIssue(
                    "warning",
                    "LegacyRelationLabels",
                    identity,
                    $"Legacy relation labels [{string.Join(", ", relation.Labels)}] will be preserved as legacyLabels; relationship label semantics are not part of the target model."));
            }
        }
        var nodeTypeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in data.Nodes)
        {
            foreach (var label in node.Labels)
                nodeTypeCounts[label] = nodeTypeCounts.GetValueOrDefault(label) + 1;
        }

        var relationshipTypeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var relation in data.Relations)
            relationshipTypeCounts[relation.RelationName] = relationshipTypeCounts.GetValueOrDefault(relation.RelationName) + 1;

        var status = issues.Any(issue => issue.Severity == "error")
            ? LegacyImportStatus.Blocked
            : issues.Count > 0 ? LegacyImportStatus.ReadyWithWarnings : LegacyImportStatus.Ready;
        return new LegacyImportReport
        {
            Fixture = fixture,
            Status = status,
            Counts = new LegacyImportCounts(data.Nodes.Count, data.Relations.Count, data.Schemas.Count),
            Issues = issues,
            MappingPreview = new LegacyMappingPreview(
                nodeTypeCounts.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new LegacyImportTypeCount(pair.Key, pair.Value)).ToArray(),
                relationshipTypeCounts.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new LegacyImportTypeCount(pair.Key, pair.Value)).ToArray())
        };
    }
}
