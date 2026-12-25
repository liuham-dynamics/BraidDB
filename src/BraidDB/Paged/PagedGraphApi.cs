#pragma warning disable RS0026 // Pre-release API: Restore/ReEncrypt overloads accept optional-parameter option objects.
using System.Collections.ObjectModel;
using BraidDB.Internal;
using BraidDB.Internal.Storage.Paged;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Paged;

/// <summary>Configuration for the opt-in paged larger-than-memory graph engine.</summary>
public sealed class PagedGraphOptions
{
    /// <summary>Gets the page-cache memory budget in bytes. Defaults to 16 MiB; minimum is one 4 KiB page.</summary>
    public long MemoryBudgetBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>Gets the durability mode for paged WAL publication. Defaults to <see cref="DurabilityMode.Full"/>.</summary>
    public DurabilityMode Durability { get; init; } = DurabilityMode.Full;

    /// <summary>Gets the paged WAL size threshold that triggers an automatic WAL reset checkpoint. Defaults to 16 MiB.</summary>
    public long WalCheckpointThresholdBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>Gets optional at-rest encryption settings. When omitted, paged databases are stored unencrypted.</summary>
    public BraidEncryptionOptions? Encryption { get; init; }

    internal Internal.Storage.Paged.PagedGraphOptions ToInternal()
        => new()
        {
            MemoryBudgetBytes = MemoryBudgetBytes,
            Durability = Durability,
            WalCheckpointThresholdBytes = WalCheckpointThresholdBytes,
            Encryption = Encryption
        };
}

/// <summary>Public read-only view of a node stored by the paged graph engine.</summary>
/// <param name="Id">Dense node identifier.</param>
/// <param name="VersionLsn">Commit LSN/version of the record.</param>
/// <param name="LabelIds">Dictionary-encoded label ids.</param>
/// <param name="Properties">Dictionary-encoded typed property values.</param>
/// <param name="PrimaryLabelId">Primary label id, or zero for untyped records.</param>
public sealed record PagedNode(
    ulong Id,
    long VersionLsn,
    IReadOnlyList<int> LabelIds,
    IReadOnlyDictionary<int, GraphValue> Properties,
    int PrimaryLabelId);

/// <summary>Public read-only view of a relationship stored by the paged graph engine.</summary>
/// <param name="Id">Dense relationship identifier.</param>
/// <param name="VersionLsn">Commit LSN/version of the record.</param>
/// <param name="TypeId">Dictionary-encoded relationship type id.</param>
/// <param name="SourceId">Source node id.</param>
/// <param name="TargetId">Target node id.</param>
/// <param name="Properties">Dictionary-encoded typed property values.</param>
public sealed record PagedRelationship(
    ulong Id,
    long VersionLsn,
    int TypeId,
    ulong SourceId,
    ulong TargetId,
    IReadOnlyDictionary<int, GraphValue> Properties);

/// <summary>
/// Public API for the opt-in paged larger-than-memory graph engine: bounded page cache, checksummed COW
/// pages, B+tree indexes, paged WAL recovery, incremental checkpointing, compaction, and streaming backup/restore.
/// </summary>
public sealed class PagedGraphDatabase : IAsyncDisposable
{
    private readonly Internal.Storage.Paged.PagedGraphDatabase _inner;

    private PagedGraphDatabase(Internal.Storage.Paged.PagedGraphDatabase inner) => _inner = inner;

    /// <summary>Gets the full database file path.</summary>
    public string FilePath => _inner.FilePath;

    /// <summary>Gets whether the database was opened read-only.</summary>
    public bool ReadOnly => _inner.ReadOnly;

    /// <summary>Gets the latest committed version LSN.</summary>
    public long VisibleVersion => _inner.VisibleVersion;

    /// <summary>Gets the configured page-cache capacity in 4 KiB pages.</summary>
    public int CacheCapacityPages => _inner.CacheCapacityPages;

    /// <summary>Gets the number of page-cache evictions since open.</summary>
    public long CacheEvictions => _inner.CacheEvictions;

    /// <summary>Opens or creates a paged graph database.</summary>
    /// <param name="path">Database file path.</param>
    /// <param name="options">Optional paged engine options.</param>
    /// <param name="readOnly">Whether to open read-only (requires no uncheckpointed WAL).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<PagedGraphDatabase> OpenAsync(
        string path,
        PagedGraphOptions? options = null,
        bool readOnly = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var inner = Internal.Storage.Paged.PagedGraphDatabase.Open(path, options?.ToInternal() ?? new Internal.Storage.Paged.PagedGraphOptions(), readOnly);
        return new ValueTask<PagedGraphDatabase>(new PagedGraphDatabase(inner));
    }

    /// <summary>Validates a paged backup file and atomically restores it to a closed destination path.</summary>
    /// <param name="backupPath">Self-contained paged backup file.</param>
    /// <param name="destinationPath">Destination database path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask RestoreAsync(string backupPath, string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Internal.Storage.Paged.PagedGraphDatabase.RestoreAsync(backupPath, destinationPath, cancellationToken);
    }

    /// <summary>Validates a paged backup using encryption options when needed and atomically restores it to a closed destination path.</summary>
    /// <param name="backupPath">Self-contained paged backup file.</param>
    /// <param name="destinationPath">Destination database path.</param>
    /// <param name="options">Options including the encryption key/passphrase for an encrypted backup.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask RestoreAsync(string backupPath, string destinationPath, PagedGraphOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);
        return Internal.Storage.Paged.PagedGraphDatabase.RestoreAsync(backupPath, destinationPath, options.ToInternal(), cancellationToken);
    }

    /// <summary>Explicitly re-encrypts or changes encryption keys for a closed paged database, writing a new destination file.</summary>
    /// <param name="sourcePath">Existing source database path (must not have uncheckpointed WAL frames).</param>
    /// <param name="destinationPath">New destination database path; must not already exist.</param>
    /// <param name="sourceOptions">Source options including encryption when the source is encrypted.</param>
    /// <param name="destinationOptions">Destination options; omit Encryption to write plaintext.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask ReEncryptAsync(string sourcePath, string destinationPath, PagedGraphOptions? sourceOptions, PagedGraphOptions? destinationOptions, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Internal.Storage.Paged.PagedGraphDatabase.ReEncryptAsync(
            sourcePath,
            destinationPath,
            sourceOptions?.ToInternal(),
            destinationOptions?.ToInternal(),
            cancellationToken);
    }

    /// <summary>Looks up a node by dense identifier.</summary>
    /// <param name="id">Node identifier.</param>
    /// <param name="node">The node when found.</param>
    public bool TryGetNode(ulong id, out PagedNode? node)
    {
        if (_inner.TryGetNode(new NodeId(id), out var record) && record is not null)
        {
            node = ToPublic(record);
            return true;
        }

        node = null;
        return false;
    }

    /// <summary>Looks up a relationship by dense identifier.</summary>
    /// <param name="id">Relationship identifier.</param>
    /// <param name="relationship">The relationship when found.</param>
    public bool TryGetRelationship(ulong id, out PagedRelationship? relationship)
    {
        if (_inner.TryGetRelationship(new RelationshipId(id), out var record) && record is not null)
        {
            relationship = ToPublic(record);
            return true;
        }

        relationship = null;
        return false;
    }

    /// <summary>Streams nodes carrying a label id using the paged label B+tree index.</summary>
    /// <param name="labelId">Dictionary-encoded label id.</param>
    /// <param name="limit">Optional maximum result count.</param>
    public IEnumerable<PagedNode> ScanNodesByLabel(int labelId, int? limit = null)
    {
        foreach (var record in _inner.ScanNodesByLabel(labelId, limit)) yield return ToPublic(record);
    }

    /// <summary>Streams relationships of a type using the paged type B+tree index.</summary>
    /// <param name="typeId">Dictionary-encoded relationship type id.</param>
    /// <param name="limit">Optional maximum result count.</param>
    public IEnumerable<PagedRelationship> ScanRelationshipsByType(int typeId, int? limit = null)
    {
        foreach (var record in _inner.ScanRelationshipsByType(typeId, limit)) yield return ToPublic(record);
    }

    /// <summary>Streams outgoing relationships of a node using the paged adjacency index.</summary>
    /// <param name="sourceId">Source node identifier.</param>
    public IEnumerable<PagedRelationship> GetOutgoing(ulong sourceId)
    {
        foreach (var record in _inner.GetOutgoing(new NodeId(sourceId))) yield return ToPublic(record);
    }

    /// <summary>Streams incoming relationships of a node using the paged adjacency index.</summary>
    /// <param name="targetId">Target node identifier.</param>
    public IEnumerable<PagedRelationship> GetIncoming(ulong targetId)
    {
        foreach (var record in _inner.GetIncoming(new NodeId(targetId))) yield return ToPublic(record);
    }

    /// <summary>Begins a serialised paged write transaction.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask<PagedWriteTransaction> BeginWriteAsync(CancellationToken cancellationToken = default)
        => new(await _inner.BeginWriteAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>Flushes/reclaims the paged WAL via incremental checkpoint (pages are flushed per commit).</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask CheckpointAsync(CancellationToken cancellationToken = default)
        => _inner.CheckpointAsync(cancellationToken);

    /// <summary>Rewrites live trees into a compact paged file and removes orphaned COW pages.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask CompactAsync(CancellationToken cancellationToken = default)
        => _inner.CompactAsync(cancellationToken);

    /// <summary>Writes a validated self-contained paged backup file.</summary>
    /// <param name="destinationPath">Backup file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask BackupAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _inner.BackupAsync(destinationPath, cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    internal static PagedNode ToPublic(NodeRecord record)
        => new(
            record.Id.Value,
            record.VersionLsn,
            Array.AsReadOnly(record.LabelIds.ToArray()),
            new ReadOnlyDictionary<int, GraphValue>(new Dictionary<int, GraphValue>(record.Properties)),
            record.PrimaryLabelId);

    internal static PagedRelationship ToPublic(RelationshipRecord record)
        => new(
            record.Id.Value,
            record.VersionLsn,
            record.TypeId,
            record.Source.Value,
            record.Target.Value,
            new ReadOnlyDictionary<int, GraphValue>(new Dictionary<int, GraphValue>(record.Properties)));

    internal static NodeRecord ToInternal(PagedNode node)
        => new(
            new NodeId(node.Id),
            node.VersionLsn,
            node.LabelIds,
            new Dictionary<int, GraphValue>(node.Properties),
            node.PrimaryLabelId);

    internal static RelationshipRecord ToInternal(PagedRelationship relationship)
        => new(
            new RelationshipId(relationship.Id),
            relationship.VersionLsn,
            relationship.TypeId,
            new NodeId(relationship.SourceId),
            new NodeId(relationship.TargetId),
            new Dictionary<int, GraphValue>(relationship.Properties));
}

/// <summary>Serialised public paged graph write transaction.</summary>
public sealed class PagedWriteTransaction : IAsyncDisposable
{
    private readonly Internal.Storage.Paged.PagedGraphTransaction _inner;

    internal PagedWriteTransaction(Internal.Storage.Paged.PagedGraphTransaction inner) => _inner = inner;

    /// <summary>Gets the transaction base version.</summary>
    public long VisibleVersion => _inner.VisibleVersion;

    /// <summary>Allocates the next dense node id in this transaction.</summary>
    public ulong AllocateNodeId() => _inner.AllocateNodeId().Value;

    /// <summary>Allocates the next dense relationship id in this transaction.</summary>
    public ulong AllocateRelationshipId() => _inner.AllocateRelationshipId().Value;

    /// <summary>Stages a node put (insert or replace) in the transaction.</summary>
    /// <param name="node">Node record to store.</param>
    public void PutNode(PagedNode node) => _inner.PutNode(PagedGraphDatabase.ToInternal(node));

    /// <summary>Stages a node delete; fails when incident relationships exist.</summary>
    /// <param name="id">Node identifier.</param>
    /// <returns>True when a node was removed.</returns>
    public bool DeleteNode(ulong id) => _inner.DeleteNode(new NodeId(id));

    /// <summary>Stages a relationship put; both endpoint nodes must exist.</summary>
    /// <param name="relationship">Relationship record to store.</param>
    public void PutRelationship(PagedRelationship relationship) => _inner.PutRelationship(PagedGraphDatabase.ToInternal(relationship));

    /// <summary>Stages a relationship delete.</summary>
    /// <param name="id">Relationship identifier.</param>
    /// <returns>True when a relationship was removed.</returns>
    public bool DeleteRelationship(ulong id) => _inner.DeleteRelationship(new RelationshipId(id));

    /// <summary>Atomically commits staged paged changes through the WAL and manifest checkpoint.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask CommitAsync(CancellationToken cancellationToken = default) => _inner.CommitAsync(cancellationToken);

    /// <summary>Discards staged changes and releases the write ticket.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask RollbackAsync(CancellationToken cancellationToken = default) => _inner.RollbackAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
#pragma warning restore RS0026
