using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Internal.Storage.Paged;

internal sealed class PagedGraphOptions
{
    public long MemoryBudgetBytes { get; init; } = 16L * 1024 * 1024;
    public DurabilityMode Durability { get; init; } = DurabilityMode.Full;
    public long WalCheckpointThresholdBytes { get; init; } = 16L * 1024 * 1024;
    public BraidEncryptionOptions? Encryption { get; init; }

    public int CacheCapacityPages
    {
        get
        {
            if (MemoryBudgetBytes < PagedStorageFormat.PageSize)
                throw new ArgumentOutOfRangeException(nameof(MemoryBudgetBytes), $"MemoryBudgetBytes must be at least {PagedStorageFormat.PageSize}.");
            return checked((int)Math.Min(int.MaxValue, MemoryBudgetBytes / PagedStorageFormat.PageSize));
        }
    }
}

/// <summary>
/// Disk-backed paged graph store: logical WAL, incremental page checkpoints, compaction copy, backup/restore,
/// bounded page cache, and optional at-rest encryption. Exposed publicly through <c>BraidDB.Paged.PagedGraphDatabase</c>.
/// </summary>
internal sealed class PagedGraphDatabase : IAsyncDisposable
{
    private readonly IStorageIo _io;
    private readonly string _path;
    private readonly string _walPath;
    private readonly PagedGraphOptions _options;
    private readonly bool _readOnly;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private PagedBTree _tree;
    private PagedFile _pager;
    private PagedCatalog _catalog;
    private int _disposed;

    private PagedGraphDatabase(IStorageIo io, string path, PagedGraphOptions options, PagedFile pager, PagedCatalog catalog, bool readOnly)
    {
        _io = io;
        _path = System.IO.Path.GetFullPath(path);
        _walPath = _path + "-pwal";
        _options = options;
        _pager = pager;
        _catalog = catalog;
        _readOnly = readOnly;
        _tree = new PagedBTree(pager);
    }

    public string FilePath => _path;
    public bool ReadOnly => _readOnly;
    public long VisibleVersion => Volatile.Read(ref _catalog).Lsn;
    public int CacheCapacityPages => _pager.CacheCapacityPages;
    public long CacheEvictions => _pager.CacheEvictions;

    public static PagedGraphDatabase Open(string path, PagedGraphOptions? options = null, bool readOnly = false, IStorageIo? io = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var resolved = options ?? new PagedGraphOptions();
        var _ = resolved.CacheCapacityPages;
        resolved.Encryption?.Validate();
        var storageIo = io ?? FileStorageIo.Instance;
        var fullPath = System.IO.Path.GetFullPath(path);
        var exists = storageIo.FileExists(fullPath);
        if (!exists && readOnly) throw new CorruptDatabaseException("Paged database file does not exist.");
        var pagedOptions = new PagedStorageOptions { CacheCapacityPages = resolved.CacheCapacityPages, Encryption = resolved.Encryption };
        var pager = PagedFile.Open(storageIo, fullPath, pagedOptions, readOnly);
        var walPath = fullPath + "-pwal";
        PagedCatalog catalog;
        if (!exists)
        {
            var initial = new PagedCatalog(2, 0, 0, 0, 0, 0, 0, 0, 0);
            var catalogPage = pager.WriteNewPage(PagedPageKind.Catalog, initial.Encode());
            pager.CommitRoot(catalogPage, checkpointLsn: initial.Lsn);
            PagedWal.Reset(storageIo, walPath, pager.DatabaseUuid, pager.Crypto);
            catalog = initial;
        }
        else
        {
            var uuid = pager.DatabaseUuid;
            if (readOnly)
            {
                if (storageIo.FileExists(walPath) && storageIo.GetFileLength(walPath) > PagedWal.WalHeaderSize)
                {
                    var frames = PagedWal.ReadFrames(storageIo, walPath, uuid, truncateTornTail: false, pager.Crypto);
                    if (frames.Any(frame => frame.Lsn > pager.CheckpointLsn))
                        throw new UnsupportedFeatureException("BRAID-STOR-005", "Paged database has uncheckpointed WAL frames; open read-write to recover before opening read-only.");
                }
            }
            else
            {
                if (!storageIo.FileExists(walPath) || storageIo.GetFileLength(walPath) == 0)
                {
                    PagedWal.Reset(storageIo, walPath, uuid, pager.Crypto);
                }
                else
                {
                    var frames = PagedWal.ReadFrames(storageIo, walPath, uuid, truncateTornTail: true, pager.Crypto);
                    var uncovered = frames.Where(frame => frame.Lsn > pager.CheckpointLsn).ToList();
                    if (uncovered.Count > 0)
                    {
                        var images = uncovered.SelectMany(frame => frame.Pages).ToList();
                        var last = uncovered[^1];
                        pager.RecoverFromWal(last.RootPageId, last.Generation, last.Lsn, images);
                        PagedWal.Reset(storageIo, walPath, pager.DatabaseUuid, pager.Crypto);
                    }
                }
            }

            if (pager.RootPageId == 0) throw new CorruptDatabaseException("Paged database has no catalog root page.");
            var page = pager.ReadRootPage();
            if (page.Kind != PagedPageKind.Catalog) throw new CorruptDatabaseException($"Paged database root page has unexpected kind {page.Kind}.");
            catalog = PagedCatalog.Decode(page.Payload);
        }

        return new PagedGraphDatabase(storageIo, fullPath, resolved, pager, catalog, readOnly);
    }

    public bool TryGetNode(NodeId id, out NodeRecord? node)
        => TryGetNode(Volatile.Read(ref _catalog), id, out node);

    public bool TryGetRelationship(RelationshipId id, out RelationshipRecord? relationship)
    {
        var catalog = Volatile.Read(ref _catalog);
        if (!_tree.TryGet(catalog.RelationshipRoot, id.Value, out var payload))
        {
            relationship = null;
            return false;
        }

        relationship = PagedRecordCodec.DecodeRelationship(payload);
        return true;
    }

    public IEnumerable<NodeRecord> ScanNodesByLabel(int labelId, int? limit = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(labelId);
        if (limit is <= 0) yield break;
        var catalog = Volatile.Read(ref _catalog);
        var start = (ulong)(uint)labelId << 32;
        var end = start + 0x1_0000_0000UL;
        var returned = 0;
        foreach (var (key, _) in _tree.EnumerateRange(catalog.LabelIndexRoot, start, end))
        {
            var id = new NodeId((uint)key);
            if (TryGetNode(id, out var node) && node is not null)
            {
                yield return node;
                returned++;
                if (limit is { } max && returned >= max) yield break;
            }
        }
    }

    public IEnumerable<RelationshipRecord> ScanRelationshipsByType(int typeId, int? limit = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(typeId);
        if (limit is <= 0) yield break;
        var catalog = Volatile.Read(ref _catalog);
        var start = (ulong)(uint)typeId << 32;
        var end = start + 0x1_0000_0000UL;
        var returned = 0;
        foreach (var (key, _) in _tree.EnumerateRange(catalog.TypeIndexRoot, start, end))
        {
            var id = new RelationshipId((uint)key);
            if (TryGetRelationship(id, out var relationship) && relationship is not null)
            {
                yield return relationship;
                returned++;
                if (limit is { } max && returned >= max) yield break;
            }
        }
    }

    public IEnumerable<RelationshipRecord> GetOutgoing(NodeId source)
    {
        foreach (var relationship in ScanAdjacency(Volatile.Read(ref _catalog).OutgoingIndexRoot, source))
            yield return relationship;
    }

    public IEnumerable<RelationshipRecord> GetIncoming(NodeId target)
    {
        foreach (var relationship in ScanAdjacency(Volatile.Read(ref _catalog).IncomingIndexRoot, target))
            yield return relationship;
    }

    public async ValueTask<PagedGraphTransaction> BeginWriteAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_readOnly) throw new UnsupportedFeatureException("BRAID-STOR-005", "Paged database was opened read-only; writes are not allowed.");
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return new PagedGraphTransaction(this, Volatile.Read(ref _catalog));
        }
        catch
        {
            _writeGate.Release();
            throw;
        }
    }

    public async ValueTask CheckpointAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (_readOnly) throw new UnsupportedFeatureException("BRAID-STOR-005", "Paged database was opened read-only; checkpointing is not allowed.");
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            // Pages are flushed incrementally at commit and the manifest already carries the latest checkpoint LSN;
            // reclaim the WAL atomically.
            PagedWal.Reset(_io, _walPath, _pager.DatabaseUuid, _pager.Crypto);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask CompactAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (_readOnly) throw new UnsupportedFeatureException("BRAID-STOR-005", "Paged database was opened read-only; compaction is not allowed.");
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var temp = _path + ".compact.tmp";
            if (_io.FileExists(temp)) _io.Delete(temp);
            var uuid = _pager.DatabaseUuid;
            WriteCompactCopy(temp, Volatile.Read(ref _catalog), uuid, deriveFrom: _pager.Crypto);
            PagedWal.Reset(_io, _walPath, uuid, _pager.Crypto);
            _io.MoveReplace(temp, _path);
            _pager = PagedFile.Open(_io, _path, new PagedStorageOptions { CacheCapacityPages = _options.CacheCapacityPages, Encryption = _options.Encryption });
            _tree = new PagedBTree(_pager);
            var catalog = ReadCatalog(_pager);
            Volatile.Write(ref _catalog, catalog);
            PagedWal.Reset(_io, _walPath, _pager.DatabaseUuid, _pager.Crypto);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask BackupAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var destination = System.IO.Path.GetFullPath(destinationPath);
        if (string.Equals(destination, _path, StringComparison.OrdinalIgnoreCase))
            throw new BraidException("BRAID-STOR-030", "Backup destination must differ from the database path.");
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var temp = destination + ".backup.tmp";
            if (_io.FileExists(temp)) _io.Delete(temp);
            WriteCompactCopy(temp, Volatile.Read(ref _catalog), _pager.DatabaseUuid, deriveFrom: _pager.Crypto);
            _io.MoveReplace(temp, destination);
            if (_io.FileExists(destination + "-pwal")) _io.Delete(destination + "-pwal");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public static ValueTask RestoreAsync(string backupPath, string destinationPath, CancellationToken cancellationToken = default)
        => RestoreCoreAsync(backupPath, destinationPath, options: null, cancellationToken);

    public static ValueTask RestoreAsync(string backupPath, string destinationPath, PagedGraphOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return RestoreCoreAsync(backupPath, destinationPath, options, cancellationToken);
    }

    private static async ValueTask RestoreCoreAsync(string backupPath, string destinationPath, PagedGraphOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var io = FileStorageIo.Instance;
        var backupFull = System.IO.Path.GetFullPath(backupPath);
        var destinationFull = System.IO.Path.GetFullPath(destinationPath);
        if (!io.FileExists(backupFull)) throw new CorruptDatabaseException("Paged backup file does not exist.");
        options?.Encryption?.Validate();
        await Task.CompletedTask.ConfigureAwait(false);
        var pager = PagedFile.Open(io, backupFull, new PagedStorageOptions { CacheCapacityPages = 4, Encryption = options?.Encryption }, readOnly: true);
        if (pager.RootPageId == 0) throw new CorruptDatabaseException("Paged backup has no catalog root.");
        var catalogPage = pager.ReadRootPage();
        if (catalogPage.Kind != PagedPageKind.Catalog) throw new CorruptDatabaseException("Paged backup catalog page is invalid.");
        _ = PagedCatalog.Decode(catalogPage.Payload);
        var temp = destinationFull + ".restore.tmp";
        if (io.FileExists(temp)) io.Delete(temp);
        CopyFileStreaming(io, backupFull, temp);
        io.MoveReplace(temp, destinationFull);
        if (io.FileExists(destinationFull + "-pwal")) io.Delete(destinationFull + "-pwal");
    }

    public static ValueTask ReEncryptAsync(string sourcePath, string destinationPath, PagedGraphOptions? sourceOptions, PagedGraphOptions? destinationOptions, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var fullSource = System.IO.Path.GetFullPath(sourcePath);
        var fullDestination = System.IO.Path.GetFullPath(destinationPath);
        if (string.Equals(fullSource, fullDestination, StringComparison.OrdinalIgnoreCase))
            throw new BraidCryptoException("BRAID-CRYPTO-006", "Re-encryption source and destination paths must differ.");
        if (File.Exists(fullDestination))
            throw new BraidCryptoException("BRAID-CRYPTO-006", "Re-encryption destination already exists; choose a new destination path.");
        if (!File.Exists(fullSource)) throw new CorruptDatabaseException("Paged re-encryption source does not exist.");
        var resolvedSource = sourceOptions ?? new PagedGraphOptions();
        resolvedSource.Encryption?.Validate();
        var resolvedDestination = destinationOptions ?? new PagedGraphOptions();
        resolvedDestination.Encryption?.Validate();
        var source = Open(fullSource, resolvedSource, readOnly: true);
        try
        {
            var temp = fullDestination + ".reencrypt.tmp";
            if (source._io.FileExists(temp)) source._io.Delete(temp);
            var compactOptions = new PagedStorageOptions
            {
                CacheCapacityPages = source._options.CacheCapacityPages,
                Encryption = resolvedDestination.Encryption
            };
            var destinationUuid = Guid.NewGuid();
            source.WriteCompactCopy(temp, Volatile.Read(ref source._catalog), destinationUuid, encryptionOverride: compactOptions);
            source._io.MoveReplace(temp, fullDestination);
            if (source._io.FileExists(fullDestination + "-pwal")) source._io.Delete(fullDestination + "-pwal");
        }
        finally
        {
            source.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        return default;
    }

    internal PagedCatalog Catalog => Volatile.Read(ref _catalog);
    internal PagedBTree Tree => _tree;
    internal PagedFile Pager => _pager;
    internal IStorageIo Io => _io;
    internal PagedGraphOptions Options => _options;
    internal string WalPath => _walPath;
    internal object WriteGateSync { get; } = new();

    internal bool TryGetNode(PagedCatalog catalog, NodeId id, out NodeRecord? node)
    {
        if (!_tree.TryGet(catalog.NodeRoot, id.Value, out var payload))
        {
            node = null;
            return false;
        }

        node = PagedRecordCodec.DecodeNode(payload);
        return true;
    }

    internal bool TryGetRelationship(PagedCatalog catalog, RelationshipId id, out RelationshipRecord? relationship)
    {
        if (!_tree.TryGet(catalog.RelationshipRoot, id.Value, out var payload))
        {
            relationship = null;
            return false;
        }

        relationship = PagedRecordCodec.DecodeRelationship(payload);
        return true;
    }

    internal async ValueTask CommitTransactionAsync(PagedGraphTransaction transaction, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previous = Volatile.Read(ref _catalog);
        var newLsn = Math.Max(previous.Lsn, _pager.Generation) + 1;
        var state = transaction.State with { Lsn = newLsn };
        var catalogPage = _pager.WriteNewPage(PagedPageKind.Catalog, state.Encode());
        var images = _pager.GetUncommittedPageImages();
        var frame = new PagedWalFrame
        {
            Lsn = newLsn,
            PrevLsn = previous.Lsn,
            RootPageId = catalogPage,
            Generation = newLsn,
            Pages = images
        };
        PagedWal.AppendCommit(_io, _walPath, _pager.DatabaseUuid, frame, flushToDisk: _options.Durability == DurabilityMode.Full, _pager.Crypto);
        _pager.CommitRoot(catalogPage, newLsn);
        Volatile.Write(ref _catalog, state);
        transaction.SetCommitted(state);
        if (_options.WalCheckpointThresholdBytes > 0
            && _io.FileExists(_walPath)
            && _io.GetFileLength(_walPath) >= _options.WalCheckpointThresholdBytes)
        {
            PagedWal.Reset(_io, _walPath, _pager.DatabaseUuid, _pager.Crypto);
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    internal void ReleaseWriteGate() => _writeGate.Release();

    private IEnumerable<RelationshipRecord> ScanAdjacency(long root, NodeId nodeId)
    {
        if (root == 0) yield break;
        var start = (ulong)(uint)nodeId.Value << 32;
        var end = start + 0x1_0000_0000UL;
        var catalog = Volatile.Read(ref _catalog);
        foreach (var (key, _) in _tree.EnumerateRange(root, start, end))
        {
            var relationshipId = new RelationshipId((uint)key);
            if (TryGetRelationship(catalog, relationshipId, out var relationship) && relationship is not null) yield return relationship;
        }
    }

    private void WriteCompactCopy(string destinationPath, PagedCatalog source, Guid uuid, StorageCrypto? deriveFrom = null, PagedStorageOptions? encryptionOverride = null)
    {
        var compactOptions = encryptionOverride ?? new PagedStorageOptions { CacheCapacityPages = _options.CacheCapacityPages };
        var newPager = PagedFile.Create(_io, destinationPath, compactOptions, uuid, deriveFrom);
        var newTree = new PagedBTree(newPager);
        var nodeRoot = newTree.BulkLoad(_tree.EnumerateRange(source.NodeRoot));
        var relationshipRoot = newTree.BulkLoad(_tree.EnumerateRange(source.RelationshipRoot));
        var labelRoot = newTree.BulkLoad(_tree.EnumerateRange(source.LabelIndexRoot));
        var typeRoot = newTree.BulkLoad(_tree.EnumerateRange(source.TypeIndexRoot));
        var outRoot = newTree.BulkLoad(_tree.EnumerateRange(source.OutgoingIndexRoot));
        var inRoot = newTree.BulkLoad(_tree.EnumerateRange(source.IncomingIndexRoot));
        var compactCatalog = new PagedCatalog(
            source.Lsn,
            source.NodeHighWaterMark,
            source.RelationshipHighWaterMark,
            nodeRoot,
            relationshipRoot,
            labelRoot,
            typeRoot,
            outRoot,
            inRoot);
        var catalogPage = newPager.WriteNewPage(PagedPageKind.Catalog, compactCatalog.Encode());
        newPager.CommitRoot(catalogPage, checkpointLsn: source.Lsn);
    }
    private static ulong Key(uint first, uint second)
    {
        ArgumentOutOfRangeException.ThrowIfZero(first);
        return ((ulong)first << 32) | second;
    }

    private static PagedCatalog ReadCatalog(PagedFile pager)
    {
        if (pager.RootPageId == 0) throw new CorruptDatabaseException("Paged database has no catalog root page.");
        var page = pager.ReadRootPage();
        if (page.Kind != PagedPageKind.Catalog) throw new CorruptDatabaseException("Paged database root page is not a catalog.");
        return PagedCatalog.Decode(page.Payload);
    }



    private static void CopyFileStreaming(FileStorageIo io, string source, string destination)
    {
        var length = io.GetFileLength(source);
        using var handle = io.OpenWrite(destination, append: false);
        const int chunkSize = 64 * 1024;
        var buffer = new byte[chunkSize];
        long offset = 0;
        while (offset < length)
        {
            var count = (int)Math.Min(chunkSize, length - offset);
            var part = io.ReadRange(source, offset, count);
            if (part.Length != count) throw new IOException("Paged backup file is truncated during restore copy.");
            part.CopyTo(buffer, 0);
            handle.Write(buffer.AsSpan(0, count));
            offset += count;
        }

        handle.Flush(flushToDisk: true);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _writeGate.WaitAsync().ConfigureAwait(false);
        _writeGate.Release();
        await Task.CompletedTask.ConfigureAwait(false);
    }
}

internal sealed class PagedGraphTransaction : IAsyncDisposable
{
    private readonly PagedGraphDatabase _database;
    private PagedCatalog _state;
    private bool _completed;

    internal PagedGraphTransaction(PagedGraphDatabase database, PagedCatalog baseCatalog)
    {
        _database = database;
        _state = baseCatalog with { Lsn = baseCatalog.Lsn };
    }

    internal PagedCatalog State => _state;
    public long VisibleVersion => _state.Lsn;

    public NodeId AllocateNodeId()
    {
        EnsureActive();
        var next = checked(_state.NodeHighWaterMark + 1);
        if (next > uint.MaxValue) throw new InvalidOperationException("Paged graph node id exceeds the supported 32-bit index range.");
        _state = _state with { NodeHighWaterMark = next };
        return new NodeId(next);
    }

    public RelationshipId AllocateRelationshipId()
    {
        EnsureActive();
        var next = checked(_state.RelationshipHighWaterMark + 1);
        if (next > uint.MaxValue) throw new InvalidOperationException("Paged graph relationship id exceeds the supported 32-bit index range.");
        _state = _state with { RelationshipHighWaterMark = next };
        return new RelationshipId(next);
    }

    public void PutNode(NodeRecord node)
    {
        EnsureActive();
        if (node.Id.Value > uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(node), "Paged node ids must fit in 32 bits.");
        _database.TryGetNode(_state, node.Id, out var old);
        if (old is not null)
        {
            foreach (var label in old.LabelIds)
                _state = _state with { LabelIndexRoot = _database.Tree.Delete(_state.LabelIndexRoot, Key((uint)label, (uint)node.Id.Value)) };
        }

        _state = _state with { NodeRoot = _database.Tree.Insert(_state.NodeRoot, node.Id.Value, PagedRecordCodec.EncodeNode(node)) };
        foreach (var label in node.LabelIds)
            _state = _state with { LabelIndexRoot = _database.Tree.Insert(_state.LabelIndexRoot, Key((uint)label, (uint)node.Id.Value), ReadOnlySpan<byte>.Empty) };
    }

    public bool DeleteNode(NodeId id)
    {
        EnsureActive();
        if (!_database.TryGetNode(_state, id, out var old) || old is null) return false;
        var keyStart = (ulong)(uint)id.Value << 32;
        var keyEnd = keyStart + 0x1_0000_0000UL;
        if (_database.Tree.EnumerateRange(_state.OutgoingIndexRoot, keyStart, keyEnd).Any()
            || _database.Tree.EnumerateRange(_state.IncomingIndexRoot, keyStart, keyEnd).Any())
            throw new ConstraintViolationException("BRAID-CONSTRAINT-005", "Cannot delete paged node because it still has incident relationships.");
        foreach (var label in old.LabelIds)
            _state = _state with { LabelIndexRoot = _database.Tree.Delete(_state.LabelIndexRoot, Key((uint)label, (uint)id.Value)) };
        _state = _state with { NodeRoot = _database.Tree.Delete(_state.NodeRoot, id.Value) };
        return true;
    }

    public void PutRelationship(RelationshipRecord relationship)
    {
        EnsureActive();
        if (relationship.Id.Value > uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(relationship), "Paged relationship ids must fit in 32 bits.");
        if (!_database.TryGetNode(_state, relationship.Source, out _) || !_database.TryGetNode(_state, relationship.Target, out _))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-007", "Relationship endpoints must be existing nodes.");
        _database.TryGetRelationship(_state, relationship.Id, out var old);
        if (old is not null) RemoveRelationshipIndexes(old);
        _state = _state with { RelationshipRoot = _database.Tree.Insert(_state.RelationshipRoot, relationship.Id.Value, PagedRecordCodec.EncodeRelationship(relationship)) };
        AddRelationshipIndexes(relationship);
    }

    public bool DeleteRelationship(RelationshipId id)
    {
        EnsureActive();
        if (!_database.TryGetRelationship(_state, id, out var old) || old is null) return false;
        RemoveRelationshipIndexes(old);
        _state = _state with { RelationshipRoot = _database.Tree.Delete(_state.RelationshipRoot, id.Value) };
        return true;
    }

    public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        EnsureActive();
        await _database.CommitTransactionAsync(this, cancellationToken).ConfigureAwait(false);
        _completed = true;
        _database.ReleaseWriteGate();
    }

    public ValueTask RollbackAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        Complete();
        return default;
    }

    public ValueTask DisposeAsync()
    {
        Complete();
        return default;
    }

    internal void SetCommitted(PagedCatalog state) => _state = state;

    private void AddRelationshipIndexes(RelationshipRecord relationship)
    {
        _state = _state with
        {
            TypeIndexRoot = _database.Tree.Insert(_state.TypeIndexRoot, Key((uint)relationship.TypeId, (uint)relationship.Id.Value), ReadOnlySpan<byte>.Empty),
            OutgoingIndexRoot = _database.Tree.Insert(_state.OutgoingIndexRoot, Key((uint)relationship.Source.Value, (uint)relationship.Id.Value), ReadOnlySpan<byte>.Empty),
            IncomingIndexRoot = _database.Tree.Insert(_state.IncomingIndexRoot, Key((uint)relationship.Target.Value, (uint)relationship.Id.Value), ReadOnlySpan<byte>.Empty)
        };
    }

    private void RemoveRelationshipIndexes(RelationshipRecord relationship)
    {
        _state = _state with
        {
            TypeIndexRoot = _database.Tree.Delete(_state.TypeIndexRoot, Key((uint)relationship.TypeId, (uint)relationship.Id.Value)),
            OutgoingIndexRoot = _database.Tree.Delete(_state.OutgoingIndexRoot, Key((uint)relationship.Source.Value, (uint)relationship.Id.Value)),
            IncomingIndexRoot = _database.Tree.Delete(_state.IncomingIndexRoot, Key((uint)relationship.Target.Value, (uint)relationship.Id.Value))
        };
    }

    private void Complete()
    {
        if (_completed) return;
        _completed = true;
        _database.ReleaseWriteGate();
    }

    private void EnsureActive()
    {
        if (_completed) throw new InvalidOperationException("Paged transaction is already completed.");
    }

    private static ulong Key(uint first, uint second)
    {
        ArgumentOutOfRangeException.ThrowIfZero(first);
        return ((ulong)first << 32) | second;
    }
}
