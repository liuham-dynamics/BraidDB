using System.Text.Json;
using System.Text.Json.Serialization;

namespace BraidDB.Legacy.SliccDb;

/// <summary>Outcome classification of a legacy SliccDB dry-run inspection</summary>
[JsonConverter(typeof(LegacyImportStatusJsonConverter))]
public enum LegacyImportStatus
{
    /// <summary>Legacy snapshot is readable with no blocking errors or warnings</summary>
    Ready,

    /// <summary>Legacy snapshot is importable but has reviewed warnings</summary>
    ReadyWithWarnings,

    /// <summary>Legacy snapshot is readable but requires explicit resolution before import</summary>
    Blocked,

    /// <summary>Legacy snapshot is corrupt, truncated, or exceeds reader safety limits</summary>
    Invalid
}

/// <summary>Limits applied to legacy SliccDB snapshot inspection and import</summary>
public sealed class LegacyImportOptions
{
    /// <summary>Gets the maximum source file size in bytes. Defaults to 64 MiB</summary>
    public long MaxFileBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Gets the maximum accepted node count. Defaults to 1,000,000</summary>
    public int MaxNodes { get; init; } = 1_000_000;

    /// <summary>Gets the maximum accepted relationship count. Defaults to 1,000,000</summary>
    public int MaxRelations { get; init; } = 1_000_000;

    /// <summary>Gets the maximum accepted schema count. Defaults to 10,000</summary>
    public int MaxSchemas { get; init; } = 10_000;

    /// <summary>Gets the maximum properties per node or relationship. Defaults to 10,000</summary>
    public int MaxPropertiesPerEntity { get; init; } = 10_000;

    /// <summary>Gets the maximum labels per node or relationship. Defaults to 1,000</summary>
    public int MaxLabelsPerEntity { get; init; } = 1_000;

    /// <summary>Gets the maximum characters per decoded legacy string. Defaults to 1,048,576</summary>
    public int MaxStringLength { get; init; } = 1_048_576;

    /// <summary>Gets the maximum properties per schema. Defaults to 10,000</summary>
    public int MaxSchemaProperties { get; init; } = 10_000;

    /// <summary>Gets whether an existing destination database may be replaced after a backup is written. Defaults to false</summary>
    public bool OverwriteExisting { get; init; }

    /// <summary>Gets optional at-rest encryption settings for the converted <c>.braid</c> destination. The legacy source is never modified.</summary>
    public BraidEncryptionOptions? Encryption { get; init; }

    /// <summary>Gets the report serializer options used by <see cref="LegacyImportReport.ToJson"/></summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal void Validate()
    {
        if (MaxFileBytes < 1) throw new LegacyImportException("BRAID-LEGACY-001", "MaxFileBytes must be at least 1.");
        if (MaxNodes < 1) throw new LegacyImportException("BRAID-LEGACY-001", "MaxNodes must be at least 1.");
        if (MaxRelations < 1) throw new LegacyImportException("BRAID-LEGACY-001", "MaxRelations must be at least 1.");
        if (MaxSchemas < 1) throw new LegacyImportException("BRAID-LEGACY-001", "MaxSchemas must be at least 1.");
        if (MaxPropertiesPerEntity < 1) throw new LegacyImportException("BRAID-LEGACY-001", "MaxPropertiesPerEntity must be at least 1.");
        if (MaxLabelsPerEntity < 1) throw new LegacyImportException("BRAID-LEGACY-001", "MaxLabelsPerEntity must be at least 1.");
        if (MaxStringLength < 1) throw new LegacyImportException("BRAID-LEGACY-001", "MaxStringLength must be at least 1.");
        if (MaxSchemaProperties < 1) throw new LegacyImportException("BRAID-LEGACY-001", "MaxSchemaProperties must be at least 1.");
        Encryption?.Validate();
    }
}

/// <summary>Entity counts decoded from a legacy SliccDB snapshot</summary>
/// <param name="Nodes">Decoded node count.</param>
/// <param name="Relations">Decoded relationship count.</param>
/// <param name="Schemas">Decoded schema count.</param>
public sealed record LegacyImportCounts(int Nodes, int Relations, int Schemas);

/// <summary>One warning or error emitted by legacy inspection</summary>
/// <param name="Severity">Warning or error.</param>
/// <param name="Code">Stable diagnostic code.</param>
/// <param name="Entity">Affected entity identifier.</param>
/// <param name="Message">Human-readable diagnostic message without raw property values.</param>
public sealed record LegacyImportIssue(string Severity, string Code, string Entity, string Message);

/// <summary>Label/type count in an import mapping preview</summary>
/// <param name="Type">Legacy label or relationship type name.</param>
/// <param name="Count">Occurrence count.</param>
public sealed record LegacyImportTypeCount(string Type, int Count);

/// <summary>Preview of target labels and relationship types that will be produced</summary>
/// <param name="NodeTypes">Node label counts sorted ordinally by label.</param>
/// <param name="RelationshipTypes">Relationship type counts sorted ordinally by type.</param>
public sealed record LegacyMappingPreview(IReadOnlyList<LegacyImportTypeCount> NodeTypes, IReadOnlyList<LegacyImportTypeCount> RelationshipTypes);

/// <summary>Dry-run inspection report for one legacy SliccDB snapshot</summary>
public sealed class LegacyImportReport
{
    /// <summary>Gets the source fixture/file name</summary>
    [JsonPropertyName("fixture")]
    public required string Fixture { get; init; }

    /// <summary>Gets the legacy format marker (always <c>legacy-sliccdb</c>)</summary>
    [JsonPropertyName("format")]
    public string Format { get; init; } = "legacy-sliccdb";

    /// <summary>Gets the inspection status</summary>
    [JsonPropertyName("status")]
    public required LegacyImportStatus Status { get; init; }

    /// <summary>Gets decoded entity counts, or null for invalid input</summary>
    [JsonPropertyName("counts")]
    public LegacyImportCounts? Counts { get; init; }

    /// <summary>Gets ordered warnings and errors</summary>
    [JsonPropertyName("issues")]
    public required IReadOnlyList<LegacyImportIssue> Issues { get; init; }

    /// <summary>Gets the mapping preview, or null for invalid input</summary>
    [JsonPropertyName("mappingPreview")]
    public LegacyMappingPreview? MappingPreview { get; init; }

    /// <summary>Gets whether the report permits conversion (<see cref="LegacyImportStatus.Ready"/> or <see cref="LegacyImportStatus.ReadyWithWarnings"/>)</summary>
    [JsonIgnore]
    public bool CanImport => Status is LegacyImportStatus.Ready or LegacyImportStatus.ReadyWithWarnings;

    /// <summary>Serializes this report to deterministic camelCase JSON</summary>
    public string ToJson() => JsonSerializer.Serialize(this, LegacyImportOptions.JsonOptions);

    /// <summary>Writes this report as JSON to a file path</summary>
    /// <param name="path">Destination report file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask WriteJsonAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(path, ToJson() + Environment.NewLine, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Result of a completed one-way legacy database conversion</summary>
public sealed class LegacyImportResult
{
    internal LegacyImportResult(LegacyImportReport report, string destinationPath, string? backupPath, int nodes, int relationships)
    {
        Report = report;
        DestinationPath = destinationPath;
        BackupPath = backupPath;
        ImportedNodes = nodes;
        ImportedRelationships = relationships;
    }

    /// <summary>Gets the dry-run report used for the import</summary>
    public LegacyImportReport Report { get; }

    /// <summary>Gets the full path of the written <c>.braid</c> destination</summary>
    public string DestinationPath { get; }

    /// <summary>Gets the backup path of an existing destination, or null when no destination existed</summary>
    public string? BackupPath { get; }

    /// <summary>Gets the number of imported nodes</summary>
    public int ImportedNodes { get; }

    /// <summary>Gets the number of imported relationships</summary>
    public int ImportedRelationships { get; }
}

/// <summary>Stable error for legacy SliccDB inspection/import failures</summary>
public sealed class LegacyImportException : BraidException
{
    /// <summary>Creates a legacy import exception</summary>
    public LegacyImportException(string code, string message, Exception? innerException = null, LegacyImportReport? report = null)
        : base(code, message, innerException)
    {
        Report = report;
    }

    /// <summary>Gets the dry-run report when the failure followed a completed inspection</summary>
    public LegacyImportReport? Report { get; }
}

internal sealed class LegacyImportStatusJsonConverter : JsonConverter<LegacyImportStatus>
{
    public override LegacyImportStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.GetString() switch
        {
            "ready" => LegacyImportStatus.Ready,
            "ready-with-warnings" => LegacyImportStatus.ReadyWithWarnings,
            "blocked" => LegacyImportStatus.Blocked,
            "invalid" => LegacyImportStatus.Invalid,
            var value => throw new JsonException($"Unknown legacy import status '{value}'.")
        };

    public override void Write(Utf8JsonWriter writer, LegacyImportStatus value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            LegacyImportStatus.Ready => "ready",
            LegacyImportStatus.ReadyWithWarnings => "ready-with-warnings",
            LegacyImportStatus.Blocked => "blocked",
            LegacyImportStatus.Invalid => "invalid",
            _ => throw new JsonException($"Unknown legacy import status '{value}'.")
        });
    }
}
