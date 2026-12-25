using BraidDB.Internal;
using BraidDB.Internal.Query;
using BraidDB.Internal.Storage;

namespace BraidDB;

#pragma warning disable RS0026 // Pre-v1.0 unshipped API: key-type overloads mirror the four supported external key CLR types.

/// <summary>
/// Thread-safe process-level owner of a BraidDB database: model runtime, immutable read snapshots, and a single
/// serialised writer ticket. Supports in-memory and persistent `.braid` databases.
/// </summary>
public sealed class BraidDatabase : IAsyncDisposable, IQuerySource
{
    private readonly SemaphoreSlim _writerGate = new(1, 1);
    private readonly object _checkpointSync = new();
    private readonly object _stagedSync = new();
    private readonly List<PendingStaged> _pendingStaged = new();
    private Task? _backgroundCheckpoint;
    private readonly DurableStore? _store;
    private readonly IStorageIo _io;
    private readonly bool _readOnly;
    private GraphSnapshot _published;
    private GraphSnapshot _staged;
    private PendingStaged? _stagedEntry;
    private int _disposed;

    private BraidDatabase(BraidOptions options)
    {
        Options = options;
        Runtime = new ModelRuntime(options.Model);
        _io = FileStorageIo.Instance;
        _published = GraphSnapshot.Empty(Runtime);
        _staged = _published;
    }

    private BraidDatabase(BraidOptions options, ModelRuntime runtime, DurableStore store, GraphSnapshot initial, bool readOnly, IStorageIo io)
    {
        Options = options;
        Runtime = runtime;
        _store = store;
        _io = io;
        _readOnly = readOnly;
        _published = initial;
        _staged = initial;
        if (!readOnly) store.SetCommitObserver(OnWalCommitted);
    }

    /// <summary>Gets the immutable options supplied when this database was created.</summary>
    public BraidOptions Options { get; }

    /// <summary>Gets the compiled graph model, or null for an untyped database.</summary>
    public GraphModel? Model => Runtime.Model;

    /// <summary>Gets the latest committed visible version (monotonic per commit).</summary>
    public long VisibleVersion => Volatile.Read(ref _published).Version;

    internal ModelRuntime Runtime { get; }

    internal GraphSnapshot CurrentSnapshot => Volatile.Read(ref _published);

    /// <summary>Creates an empty in-memory database. No WAL, durability, backup-to-disk, or cross-process access is provided.</summary>
    /// <param name="options">Optional database options, including a compiled <see cref="GraphModel"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<BraidDatabase> CreateInMemoryAsync(BraidOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = options ?? new BraidOptions();
        resolved.Validate();
        return new ValueTask<BraidDatabase>(new BraidDatabase(resolved));
    }

    /// <summary>Opens or creates a persistent <c>.braid</c> file, acquires the process lock, recovers WAL/snapshot, and prepares commit/checkpoint.</summary>
    /// <param name="path">Database file path.</param>
    /// <param name="options">Optional database options, including the compiled model.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<BraidDatabase> OpenAsync(string path, BraidOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var resolved = options ?? new BraidOptions();
        resolved.Validate();
        var runtime = new ModelRuntime(resolved.Model);
        var allocator = new IdentifierAllocator();
        var result = DurableStore.Open(FileStorageIo.Instance, path, resolved, runtime, allocator, readOnly: false);
        return new ValueTask<BraidDatabase>(new BraidDatabase(resolved, runtime, result.Store, result.Snapshot, readOnly: false, FileStorageIo.Instance));
    }

    internal static ValueTask<BraidDatabase> OpenWithStorageAsync(string path, BraidOptions options, IStorageIo io, bool readOnly = false)
    {
        options.Validate();
        var runtime = new ModelRuntime(options.Model);
        var allocator = new IdentifierAllocator();
        var result = DurableStore.Open(io, path, options, runtime, allocator, readOnly);
        return new ValueTask<BraidDatabase>(new BraidDatabase(options, runtime, result.Store, result.Snapshot, readOnly, io));
    }

    /// <summary>Opens or creates a persistent <c>.braid</c> file with a compiled model.</summary>
    /// <param name="path">Database file path.</param>
    /// <param name="model">Compiled graph model.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<BraidDatabase> OpenAsync(string path, GraphModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        return OpenAsync(path, new BraidOptions { Model = model }, cancellationToken);
    }

    /// <summary>Opens an existing persistent database read-only without modifying main/WAL database files.</summary>
    /// <param name="path">Database file path.</param>
    /// <param name="options">Optional database options, including the compiled model.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<BraidDatabase> OpenReadOnlyAsync(string path, BraidOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var resolved = options ?? new BraidOptions();
        resolved.Validate();
        var runtime = new ModelRuntime(resolved.Model);
        var allocator = new IdentifierAllocator();
        var result = DurableStore.Open(FileStorageIo.Instance, path, resolved, runtime, allocator, readOnly: true);
        return new ValueTask<BraidDatabase>(new BraidDatabase(resolved, runtime, result.Store, result.Snapshot, readOnly: true, FileStorageIo.Instance));
    }

    /// <summary>Validates a backup file produced by <see cref="BackupAsync"/> and atomically replaces a closed destination database file.</summary>
    /// <param name="backupPath">Self-contained backup file path.</param>
    /// <param name="destinationPath">Destination database path (must be closed).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask RestoreAsync(string backupPath, string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DurableStore.RestoreFromFile(FileStorageIo.Instance, backupPath, destinationPath);
        return default;
    }

    /// <summary>Validates an encrypted or plaintext backup file with the supplied options and atomically restores it to a closed destination path.</summary>
    /// <param name="backupPath">Self-contained backup file path.</param>
    /// <param name="destinationPath">Destination database path (must be closed).</param>
    /// <param name="options">Options including the encryption key/passphrase when the backup is encrypted.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask RestoreAsync(string backupPath, string destinationPath, BraidOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        DurableStore.RestoreFromFile(FileStorageIo.Instance, backupPath, destinationPath, options);
        return default;
    }

    /// <summary>Explicitly re-encrypts or changes encryption keys for a closed v1 database, writing a new destination file.</summary>
    /// <param name="sourcePath">Existing source database path.</param>
    /// <param name="destinationPath">New destination database path; must not already exist.</param>
    /// <param name="sourceOptions">Options including the source encryption key/passphrase when encrypted.</param>
    /// <param name="destinationOptions">Destination options; omit Encryption to write a plaintext file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask ReEncryptAsync(string sourcePath, string destinationPath, BraidOptions? sourceOptions, BraidOptions? destinationOptions, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DurableStore.ReEncryptFile(FileStorageIo.Instance, sourcePath, destinationPath, sourceOptions, destinationOptions);
        return default;
    }

    /// <summary>Starts a read session whose snapshot stays isolated from later commits.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A read session; dispose when finished.</returns>
    public ValueTask<IReadSession> BeginReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        return new ValueTask<IReadSession>(new ReadSession(this, Volatile.Read(ref _published)));
    }

    /// <summary>Starts a write session holding the database's exclusive writer ticket. Dispose without commit rolls back.</summary>
    /// <param name="cancellationToken">Cancellation token; cancels waiting for the writer ticket or the transaction.</param>
    /// <returns>A write session.</returns>
    public async ValueTask<IWriteSession> BeginWriteAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_readOnly) throw new UnsupportedFeatureException("BRAID-STOR-005", "The database was opened read-only; BeginWriteAsync is not allowed.");
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            GraphSnapshot snapshot;
            lock (_stagedSync)
            {
                snapshot = _staged;
                if (_stagedEntry is not null) _stagedEntry.HasDependentWriter = true;
            }

            var draft = snapshot.Clone();
            return new WriteSession(this, draft, snapshot.Version + 1, snapshot.Version);
        }
        catch
        {
            _writerGate.Release();
            throw;
        }
    }

    /// <summary>Looks up a node by Guid key against a convenience auto-snapshot read; never sees uncommitted writes.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<TNode?> GetAsync<TNode>(Guid key, CancellationToken cancellationToken = default) where TNode : class
        => GetDirectAsync<TNode>(key, cancellationToken);

    /// <summary>Looks up a node by string key against a convenience auto-snapshot read.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<TNode?> GetAsync<TNode>(string key, CancellationToken cancellationToken = default) where TNode : class
        => GetDirectAsync<TNode>(key, cancellationToken);

    /// <summary>Looks up a node by int key against a convenience auto-snapshot read.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<TNode?> GetAsync<TNode>(int key, CancellationToken cancellationToken = default) where TNode : class
        => GetDirectAsync<TNode>(key, cancellationToken);

    /// <summary>Looks up a node by long key against a convenience auto-snapshot read.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<TNode?> GetAsync<TNode>(long key, CancellationToken cancellationToken = default) where TNode : class
        => GetDirectAsync<TNode>(key, cancellationToken);

    /// <summary>Starts a typed immutable fluent query over a convenience auto-snapshot read.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    public GraphQuery<TNode, object> From<TNode>() where TNode : class
    {
        ThrowIfDisposed();
        return GraphQuery<TNode, object>.Start<TNode>(this);
    }

    /// <summary>Writes a checkpoint snapshot of the current visible state, updates the alternate manifest slot, and reclaims WAL.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask CheckpointAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (_store is null) return;
        if (_readOnly) throw new UnsupportedFeatureException("BRAID-STOR-005", "The database was opened read-only; checkpointing is not allowed.");
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            WaitForPendingStaged();
            _store.Checkpoint(Volatile.Read(ref _published));
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Writes a validated single-file snapshot backup of the current committed state.</summary>
    /// <param name="destinationPath">Destination backup path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask BackupAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (_store is null) throw new UnsupportedFeatureException("BRAID-STOR-030", "Backup requires a persistent .braid database.");
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            WaitForPendingStaged();
            var published = Volatile.Read(ref _published);
            if (!_readOnly && _store.HasUncheckpointedWal) _store.Checkpoint(published);
            DurableStore.BackupToFile(_io, destinationPath, published, Runtime, _store.Crypto);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Reads and validates header, manifest, snapshot checksum, WAL chain, and catalog, returning integrity issues and recovered counts.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask<DatabaseCheckReport> CheckAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (_store is null)
        {
            var snap = Volatile.Read(ref _published);
            var issues = snap.ValidateIndexes();
            return new DatabaseCheckReport(issues.Count == 0, snap.Version, snap.Version, snap.NodeCount, snap.RelationshipCount, issues);
        }

        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            WaitForPendingStaged();
            var report = _store.InspectCurrent();
            var liveIssues = Volatile.Read(ref _published).ValidateIndexes();
            if (liveIssues.Count == 0) return report;
            var combined = new List<string>(report.Issues);
            combined.AddRange(liveIssues);
            return new DatabaseCheckReport(false, report.CheckpointLsn, report.VisibleLsn, report.NodeCount, report.RelationshipCount, combined);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Non-destructive repair: validates integrity and rebuilds/compacts durable snapshot + WAL without discarding committed data; corrupt committed data fails closed.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async ValueTask RepairAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (_store is null)
        {
            var memoryIssues = Volatile.Read(ref _published).ValidateIndexes();
            if (memoryIssues.Count > 0)
                throw new CorruptDatabaseException("BRAID-STOR-040", "RepairAsync detected in-memory index drift: " + string.Join(" ", memoryIssues));
            return;
        }

        if (_readOnly) throw new UnsupportedFeatureException("BRAID-STOR-005", "The database was opened read-only; repair is not allowed.");
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            WaitForPendingStaged();
            var report = _store.InspectCurrent();
            var liveIssues = Volatile.Read(ref _published).ValidateIndexes();
            if (!report.IsHealthy || liveIssues.Count > 0)
            {
                var issues = new List<string>(report.Issues);
                issues.AddRange(liveIssues);
                throw new CorruptDatabaseException("BRAID-STOR-040", "RepairAsync is non-destructive and cannot discard corrupt committed data or silently overwrite index drift: " + string.Join(" ", issues));
            }

            _store.Checkpoint(Volatile.Read(ref _published));
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Finds a deterministic shortest path between node keys using Guid keys.</summary>
    /// <typeparam name="TNode">Node POCO type (relationship source and target).</typeparam>
    /// <typeparam name="TEdge">Relationship POCO type.</typeparam>
    /// <param name="sourceKey">Source node external key.</param>
    /// <param name="targetKey">Target node external key.</param>
    /// <param name="maxHops">Maximum hop count (bounded by MaxExpansionDepth).</param>
    /// <param name="kind">Any (one deterministic shortest path) or All (every shortest path up to maxResults).</param>
    /// <param name="maxResults">Maximum number of shortest paths for All.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<ShortestPathResult<TNode, TEdge>> ShortestPathAsync<TNode, TEdge>(
        Guid sourceKey,
        Guid targetKey,
        int maxHops = 16,
        ShortestPathKind kind = ShortestPathKind.Any,
        int maxResults = 64,
        CancellationToken cancellationToken = default)
        where TNode : class
        where TEdge : class
        => ShortestPathCoreAsync<TNode, TEdge>(sourceKey, targetKey, maxHops, kind, maxResults, cancellationToken);

    /// <summary>Finds a deterministic shortest path between node keys using string keys.</summary>
    /// <typeparam name="TNode">Node POCO type (relationship source and target).</typeparam>
    /// <typeparam name="TEdge">Relationship POCO type.</typeparam>
    /// <param name="sourceKey">Source node external key.</param>
    /// <param name="targetKey">Target node external key.</param>
    /// <param name="maxHops">Maximum hop count.</param>
    /// <param name="kind">Any or All.</param>
    /// <param name="maxResults">Maximum number of shortest paths for All.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<ShortestPathResult<TNode, TEdge>> ShortestPathAsync<TNode, TEdge>(
        string sourceKey,
        string targetKey,
        int maxHops = 16,
        ShortestPathKind kind = ShortestPathKind.Any,
        int maxResults = 64,
        CancellationToken cancellationToken = default)
        where TNode : class
        where TEdge : class
        => ShortestPathCoreAsync<TNode, TEdge>(sourceKey, targetKey, maxHops, kind, maxResults, cancellationToken);

    /// <summary>Finds a deterministic shortest path between node keys using int keys.</summary>
    /// <typeparam name="TNode">Node POCO type (relationship source and target).</typeparam>
    /// <typeparam name="TEdge">Relationship POCO type.</typeparam>
    /// <param name="sourceKey">Source node external key.</param>
    /// <param name="targetKey">Target node external key.</param>
    /// <param name="maxHops">Maximum hop count.</param>
    /// <param name="kind">Any or All.</param>
    /// <param name="maxResults">Maximum number of shortest paths for All.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<ShortestPathResult<TNode, TEdge>> ShortestPathAsync<TNode, TEdge>(
        int sourceKey,
        int targetKey,
        int maxHops = 16,
        ShortestPathKind kind = ShortestPathKind.Any,
        int maxResults = 64,
        CancellationToken cancellationToken = default)
        where TNode : class
        where TEdge : class
        => ShortestPathCoreAsync<TNode, TEdge>(sourceKey, targetKey, maxHops, kind, maxResults, cancellationToken);

    /// <summary>Finds a deterministic shortest path between node keys using long keys.</summary>
    /// <typeparam name="TNode">Node POCO type (relationship source and target).</typeparam>
    /// <typeparam name="TEdge">Relationship POCO type.</typeparam>
    /// <param name="sourceKey">Source node external key.</param>
    /// <param name="targetKey">Target node external key.</param>
    /// <param name="maxHops">Maximum hop count.</param>
    /// <param name="kind">Any or All.</param>
    /// <param name="maxResults">Maximum number of shortest paths for All.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<ShortestPathResult<TNode, TEdge>> ShortestPathAsync<TNode, TEdge>(
        long sourceKey,
        long targetKey,
        int maxHops = 16,
        ShortestPathKind kind = ShortestPathKind.Any,
        int maxResults = 64,
        CancellationToken cancellationToken = default)
        where TNode : class
        where TEdge : class
        => ShortestPathCoreAsync<TNode, TEdge>(sourceKey, targetKey, maxHops, kind, maxResults, cancellationToken);

    /// <summary>Explains the selected operator plan for a shortest-path query without executing it.</summary>
    /// <typeparam name="TNode">Node POCO type.</typeparam>
    /// <typeparam name="TEdge">Relationship POCO type.</typeparam>
    /// <param name="maxHops">Maximum hop count to validate and display.</param>
    /// <param name="kind">Any or All.</param>
    /// <param name="maxResults">Result cap for All.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<ExplainPlan> ExplainShortestPathAsync<TNode, TEdge>(
        int maxHops = 16,
        ShortestPathKind kind = ShortestPathKind.Any,
        int maxResults = 64,
        CancellationToken cancellationToken = default)
        where TNode : class
        where TEdge : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var (nodeType, relationshipType) = ResolveShortestPathTypes<TNode, TEdge>();
        if (maxHops < 1) throw new QueryLimitException("BRAID-QUERY-020", "Shortest path maxHops must be at least 1.");
        if (maxHops > Options.MaxExpansionDepth)
            throw new QueryLimitException("BRAID-QUERY-020", $"Shortest path maxHops {maxHops} exceeds configured MaxExpansionDepth {Options.MaxExpansionDepth}.");
        if (maxResults < 1) throw new QueryLimitException("BRAID-QUERY-022", "Shortest path result cap must be at least 1.");
        if (kind is not (ShortestPathKind.Any or ShortestPathKind.All))
            throw new QueryTranslationException("BRAID-QUERY-032", $"ShortestPathKind '{kind}' is not supported.");
        var detail = $"{relationshipType.Type} directed BFS maxHops={maxHops} kind={kind} maxResults={maxResults}";
        var cacheKey = $"model={Model?.Fingerprint ?? "none"};shortest:{nodeType.Label}:{relationshipType.Type}:{maxHops}:{kind}:{maxResults}";
        var root = new ExplainOperator("ShortestPath", detail, $"adjacency:Out:{relationshipType.Type}", null);
        return new ValueTask<ExplainPlan>(new ExplainPlan([root], $"ShortestPath {detail} [index=adjacency:Out:{relationshipType.Type}]", cacheKey));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var store = _store;
        if (store is null) return;
        Task? background;
        lock (_checkpointSync) background = _backgroundCheckpoint;
        if (background is not null)
        {
            try { await background.ConfigureAwait(false); }
            catch (Exception ex) when (ex is DurabilityException or ObjectDisposedException) { }
        }

        await _writerGate.WaitAsync().ConfigureAwait(false);
        try
        {
            WaitForPendingStaged();
            if (!_readOnly && Options.CheckpointOnClose && store.HasUncheckpointedWal)
            {
                try { store.Checkpoint(Volatile.Read(ref _published), markFailureOnError: false); }
                catch (Exception ex) when (ex is DurabilityException or ObjectDisposedException) { }
            }

            await store.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    private ValueTask<TNode?> GetDirectAsync<TNode>(object key, CancellationToken cancellationToken) where TNode : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var type = Runtime.GetNodeType(typeof(TNode));
        var keyValue = EntityMapping.KeyValueFromObject(type.KeyProperty, key);
        return new ValueTask<TNode?>(EntityMapping.HydrateByKey<TNode>(Volatile.Read(ref _published), keyValue));
    }

    private (NodeTypeRuntime NodeType, RelationshipTypeRuntime RelationshipType) ResolveShortestPathTypes<TNode, TEdge>()
        where TNode : class
        where TEdge : class
    {
        if (Runtime.Model is null) throw new ModelValidationException("BRAID-MODEL-010", "A graph model is required for shortest-path queries.");
        var nodeType = Runtime.GetNodeType(typeof(TNode));
        var relationshipType = Runtime.GetRelationshipType(typeof(TEdge));
        if (relationshipType.SourceClrType != typeof(TNode) || relationshipType.TargetClrType != typeof(TNode))
        {
            throw new QueryTranslationException(
                "BRAID-QUERY-050",
                $"ShortestPathAsync<{typeof(TNode).Name},{typeof(TEdge).Name}> requires relationship endpoints both to be '{typeof(TNode).Name}' (actual: '{relationshipType.SourceClrType.Name}' -> '{relationshipType.TargetClrType.Name}').");
        }

        return (nodeType, relationshipType);
    }

    private ValueTask<ShortestPathResult<TNode, TEdge>> ShortestPathCoreAsync<TNode, TEdge>(
        object sourceKey,
        object targetKey,
        int maxHops,
        ShortestPathKind kind,
        int maxResults,
        CancellationToken cancellationToken)
        where TNode : class
        where TEdge : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var (nodeType, relationshipType) = ResolveShortestPathTypes<TNode, TEdge>();
        var source = EntityMapping.KeyValueFromObject(nodeType.KeyProperty, sourceKey);
        var target = EntityMapping.KeyValueFromObject(nodeType.KeyProperty, targetKey);
        var rows = QueryExecutor.ShortestPaths(
            Volatile.Read(ref _published),
            nodeType,
            relationshipType,
            source,
            target,
            maxHops,
            maxResults,
            kind,
            Options.MaxExpansionDepth,
            cancellationToken);
        var paths = new List<GraphPath<TNode, TEdge>>(rows.Count);
        foreach (var (nodes, edges) in rows)
        {
            var nodeValues = new TNode[nodes.Length];
            for (var i = 0; i < nodes.Length; i++)
                nodeValues[i] = (TNode)EntityMapping.Hydrate(nodeType.Mapper, nodes[i].Properties, nodeType.Properties);
            var edgeValues = new TEdge[edges.Length];
            for (var i = 0; i < edges.Length; i++)
                edgeValues[i] = (TEdge)EntityMapping.Hydrate(relationshipType.Mapper, edges[i].Properties, relationshipType.Properties);
            paths.Add(new GraphPath<TNode, TEdge>(nodeValues, edgeValues));
        }

        return new ValueTask<ShortestPathResult<TNode, TEdge>>(new ShortestPathResult<TNode, TEdge>(paths));
    }

    internal async ValueTask PublishCommittedAsync(
        GraphSnapshot snapshot,
        long version,
        IReadOnlyList<WalRecord>? records,
        Action onTicketReleased,
        CancellationToken cancellationToken)
    {
        snapshot.SetVersion(version);
        if (_store is null)
        {
            lock (_stagedSync)
            {
                Volatile.Write(ref _published, snapshot);
                _staged = snapshot;
                _stagedEntry = null;
            }

            _writerGate.Release();
            onTicketReleased();
            return;
        }

        var recordList = records ?? Array.Empty<WalRecord>();
        PendingStaged entry;
        CommitTicket ticket;
        lock (_stagedSync)
        {
            entry = new PendingStaged(version, snapshot, _staged);
            _pendingStaged.Add(entry);
            _staged = snapshot;
            _stagedEntry = entry;
        }

        try
        {
            ticket = _store.EnqueueCommit(
                recordList,
                version,
                tryCancelBeforeStart: () => TryRollbackStaged(entry),
                onFailed: () => RemoveFailedStaged(entry),
                cancellationToken);
        }
        catch
        {
            RemoveFailedStaged(entry);
            throw;
        }

        _writerGate.Release();
        onTicketReleased();
        await _store.WaitForCommitAsync(ticket, cancellationToken).ConfigureAwait(false);
        if (_store.ShouldCheckpoint && _store.HasUncheckpointedWal) ScheduleBackgroundCheckpoint();
    }

    private bool TryRollbackStaged(PendingStaged entry)
    {
        lock (_stagedSync)
        {
            if (entry.Finished || entry.HasDependentWriter
                || !ReferenceEquals(_stagedEntry, entry) || !ReferenceEquals(_staged, entry.Snapshot))
                return false;
            _pendingStaged.Remove(entry);
            entry.Finished = true;
            _staged = entry.PreviousSnapshot;
            _stagedEntry = _pendingStaged.Count > 0 ? _pendingStaged[^1] : null;
            Monitor.PulseAll(_stagedSync);
            return true;
        }
    }

    private void RemoveFailedStaged(PendingStaged entry)
    {
        lock (_stagedSync)
        {
            if (entry.Finished) return;
            entry.Finished = true;
            _pendingStaged.Remove(entry);
            if (ReferenceEquals(_stagedEntry, entry))
            {
                if (_pendingStaged.Count > 0)
                {
                    _stagedEntry = _pendingStaged[^1];
                    if (ReferenceEquals(_staged, entry.Snapshot)) _staged = entry.PreviousSnapshot;
                }
                else
                {
                    _stagedEntry = null;
                    _staged = Volatile.Read(ref _published);
                }
            }
            else if (_pendingStaged.Count == 0)
            {
                _stagedEntry = null;
                _staged = Volatile.Read(ref _published);
            }

            Monitor.PulseAll(_stagedSync);
        }
    }

    private void OnWalCommitted(long durableLsn)
    {
        lock (_stagedSync)
        {
            var published = false;
            while (_pendingStaged.Count > 0 && _pendingStaged[0].Version <= durableLsn)
            {
                var entry = _pendingStaged[0];
                _pendingStaged.RemoveAt(0);
                entry.Finished = true;
                Volatile.Write(ref _published, entry.Snapshot);
                published = true;
                if (ReferenceEquals(_stagedEntry, entry)) _stagedEntry = null;
            }

            if (published || _pendingStaged.Count > 0) Monitor.PulseAll(_stagedSync);
        }
    }

    private void WaitForPendingStaged()
    {
        lock (_stagedSync)
        {
            while (_pendingStaged.Count > 0) Monitor.Wait(_stagedSync);
        }
    }

    private sealed class PendingStaged
    {
        public PendingStaged(long version, GraphSnapshot snapshot, GraphSnapshot previousSnapshot)
        {
            Version = version;
            Snapshot = snapshot;
            PreviousSnapshot = previousSnapshot;
        }

        public long Version { get; }
        public GraphSnapshot Snapshot { get; }
        public GraphSnapshot PreviousSnapshot { get; }
        public bool HasDependentWriter { get; set; }
        public bool Finished { get; set; }
    }

    private void ScheduleBackgroundCheckpoint()
    {
        if (_store is null || _readOnly) return;
        lock (_checkpointSync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_backgroundCheckpoint is { IsCompleted: false }) return;
            _backgroundCheckpoint = Task.Run(BackgroundCheckpointAsync);
        }
    }

    private async Task BackgroundCheckpointAsync()
    {
        await _writerGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _store is null) return;
            WaitForPendingStaged();
            if (!_store.ShouldCheckpoint || !_store.HasUncheckpointedWal) return;
            try { _store.Checkpoint(Volatile.Read(ref _published), markFailureOnError: false); }
            catch (Exception ex) when (ex is DurabilityException or ObjectDisposedException) { }
        }
        finally
        {
            _writerGate.Release();
        }
    }

    internal void ReleaseWriter() => _writerGate.Release();

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    GraphSnapshot IQuerySource.GetQuerySnapshot()
    {
        ThrowIfDisposed();
        return Volatile.Read(ref _published);
    }

    ModelRuntime IQuerySource.Runtime => Runtime;

    int IQuerySource.MaxExpansionDepth => Options.MaxExpansionDepth;

    string IQuerySource.ModelFingerprint => Model?.Fingerprint ?? "none";
}

#pragma warning restore RS0026



