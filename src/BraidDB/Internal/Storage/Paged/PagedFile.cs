using System.Buffers.Binary;

namespace BraidDB.Internal.Storage.Paged;

/// <summary>
/// Bounded-cache paged COW storage engine: a page pager over the storage I/O seam with checksummed
/// pages, append-only COW page allocation, dual-generation manifests, and crash-safe manifest publication order.
/// </summary>
internal sealed class PagedFile
{
    private readonly object _sync = new();
    private readonly IStorageIo _io;
    private readonly string _path;
    private readonly bool _readOnly;
    private readonly PagedHeader _header;
    private readonly StorageCrypto? _crypto;
    private readonly PagedPageCache _cache;
    private ulong _generation;
    private ulong _rootPageId;
    private ulong _highestPageId;
    private long _checkpointLsn;
    private readonly List<long> _uncommittedPages = new();

    private PagedFile(IStorageIo io, string path, bool readOnly, PagedHeader header, PagedManifest manifest, ulong highestAllocatedPageId, PagedStorageOptions options, StorageCrypto? crypto)
    {
        _io = io;
        _path = path;
        _readOnly = readOnly;
        _header = header;
        _crypto = crypto;
        _generation = manifest.Generation;
        _rootPageId = manifest.RootPageId;
        _highestPageId = highestAllocatedPageId;
        _checkpointLsn = manifest.CheckpointLsn;
        _cache = new PagedPageCache(options.CacheCapacityPages, WriteBackPage);
    }

    public string FilePath => _path;
    public bool ReadOnly => _readOnly;
    public Guid DatabaseUuid => _header.DatabaseUuid;
    internal StorageCrypto? Crypto => _crypto;
    public static int PageSize => PagedStorageFormat.PageSize;
    public int PagePayloadMax => _crypto is null ? PagedStorageFormat.PagePayloadMax : PagedStorageFormat.EncryptedPagePayloadMax;
    public int CacheCapacityPages => _cache.CapacityPages;

    public long Generation
    {
        get { lock (_sync) return (long)_generation; }
    }

    public long RootPageId
    {
        get { lock (_sync) return (long)_rootPageId; }
    }

    public long CheckpointLsn
    {
        get { lock (_sync) return _checkpointLsn; }
    }

    public long HighestPageId
    {
        get { lock (_sync) return (long)_highestPageId; }
    }

    public int CachedPageCount
    {
        get { lock (_sync) return _cache.Count; }
    }

    public long CacheHits
    {
        get { lock (_sync) return _cache.Hits; }
    }

    public long CacheMisses
    {
        get { lock (_sync) return _cache.Misses; }
    }

    public long CacheEvictions
    {
        get { lock (_sync) return _cache.Evictions; }
    }

    public static PagedFile Create(IStorageIo io, string path, PagedStorageOptions? options = null, Guid? databaseUuid = null, StorageCrypto? deriveFrom = null)
    {
        ArgumentNullException.ThrowIfNull(io);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var resolved = options ?? new PagedStorageOptions();
        resolved.Validate();
        var fullPath = System.IO.Path.GetFullPath(path);
        if (io.FileExists(fullPath)) throw new IOException($"Paged database file '{fullPath}' already exists.");
        var uuid = databaseUuid ?? Guid.NewGuid();
        StorageCrypto? crypto;
        byte[]? metadata;
        if (deriveFrom is not null)
        {
            var provisionalHeader = new PagedHeader
            {
                DatabaseUuid = uuid,
                FormatMinor = PagedStorageFormat.EncryptedFormatMinor,
                FeatureFlags = (byte)(PagedStorageFormat.FeatureFlagsPaged | PagedStorageFormat.FeatureFlagsEncrypted)
            };
            var headerPage = PagedStorageFormat.EncodeHeaderPage(provisionalHeader);
            crypto = deriveFrom.DeriveForNewFile(uuid, headerPage.AsSpan(0, PagedStorageFormat.HeaderSize), out var derivedMetadata);
            metadata = derivedMetadata;
        }
        else if (resolved.Encryption is not null)
        {
            var provisionalHeader = new PagedHeader
            {
                DatabaseUuid = uuid,
                FormatMinor = PagedStorageFormat.EncryptedFormatMinor,
                FeatureFlags = (byte)(PagedStorageFormat.FeatureFlagsPaged | PagedStorageFormat.FeatureFlagsEncrypted)
            };
            var headerPage = PagedStorageFormat.EncodeHeaderPage(provisionalHeader);
            crypto = StorageCrypto.Create(uuid, headerPage.AsSpan(0, PagedStorageFormat.HeaderSize), resolved.Encryption, out var createdMetadata);
            metadata = createdMetadata;
        }
        else
        {
            crypto = null;
            metadata = null;
        }

        var header = new PagedHeader
        {
            DatabaseUuid = uuid,
            FormatMinor = crypto is null ? PagedStorageFormat.FormatMinor : PagedStorageFormat.EncryptedFormatMinor,
            FeatureFlags = (byte)(PagedStorageFormat.FeatureFlagsPaged | (crypto is null ? 0 : PagedStorageFormat.FeatureFlagsEncrypted))
        };
        var page = PagedStorageFormat.EncodeHeaderPage(header);
        if (metadata is not null) metadata.CopyTo(page, PagedStorageFormat.CryptoOffset);
        var manifest = new PagedManifest { SlotIndex = 0, Generation = 1, RootPageId = 0, HighestPageId = 0, CheckpointLsn = 0 };
        var manifestBytes = PagedStorageFormat.EncodeManifest(manifest, crypto);
        manifestBytes.CopyTo(page, PagedStorageFormat.ManifestOffset);
        manifestBytes.CopyTo(page, PagedStorageFormat.ManifestOffset + PagedStorageFormat.ManifestSlotSize);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        io.WriteAt(fullPath, 0, page, flushToDisk: true);
        return new PagedFile(io, fullPath, readOnly: false, header, manifest, highestAllocatedPageId: 0, resolved, crypto);
    }

    public static PagedFile Open(IStorageIo io, string path, PagedStorageOptions? options = null, bool readOnly = false)
    {
        ArgumentNullException.ThrowIfNull(io);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var resolved = options ?? new PagedStorageOptions();
        resolved.Validate();
        var fullPath = Path.GetFullPath(path);
        if (!io.FileExists(fullPath))
        {
            if (readOnly) throw new CorruptDatabaseException("Paged database file does not exist.");
            return Create(io, fullPath, resolved);
        }

        var fileLength = io.GetFileLength(fullPath);
        if (fileLength < PagedStorageFormat.PageSize)
            throw new CorruptDatabaseException("Paged database file is shorter than one page.");
        var headerPage = io.ReadRange(fullPath, 0, PagedStorageFormat.PageSize);
        if (headerPage.Length != PagedStorageFormat.PageSize)
            throw new CorruptDatabaseException("Paged database header page is truncated.");
        var header = PagedStorageFormat.DecodeHeader(headerPage);
        StorageCrypto? crypto;
        if (header.IsEncrypted)
        {
            if (resolved.Encryption is null)
                throw new BraidCryptoException("BRAID-CRYPTO-002", "The paged database is encrypted; encryption options with a key or passphrase are required.");
            var metadata = headerPage.AsSpan(PagedStorageFormat.CryptoOffset, PagedStorageFormat.CryptoMetadataSize);
            crypto = StorageCrypto.Open(header.DatabaseUuid, headerPage.AsSpan(0, PagedStorageFormat.HeaderSize), metadata, resolved.Encryption);
        }
        else
        {
            if (resolved.Encryption is not null)
                throw new BraidCryptoException("BRAID-CRYPTO-003", "Encryption options were supplied for an unencrypted paged database.");
            crypto = null;
        }

        var fullPages = fileLength / PagedStorageFormat.PageSize;
        if (fileLength % PagedStorageFormat.PageSize != 0)
        {
            if (readOnly)
            {
                // Ignore an uncommitted torn page tail on read-only open; committed pages/manifests are complete pages.
            }
            else
            {
                io.Truncate(fullPath, fullPages * PagedStorageFormat.PageSize);
            }
        }

        var root = fullPath;
        PagedManifest? active = null;
        for (var slot = 0; slot < PagedStorageFormat.ManifestSlotCount; slot++)
        {
            var bytes = io.ReadRange(root, PagedStorageFormat.ManifestOffset + (slot * PagedStorageFormat.ManifestSlotSize), PagedStorageFormat.ManifestSlotSize);
            if (!PagedStorageFormat.TryDecodeManifest(bytes, slot, out var candidate, crypto) || candidate is null) continue;
            if (active is null || candidate.Generation > active.Generation || (candidate.Generation == active.Generation && candidate.SlotIndex > active.SlotIndex))
                active = candidate;
        }

        if (active is null) throw new CorruptDatabaseException("No valid paged manifest slot was found; database cannot be opened safely.");
        var maxExistingPageId = (ulong)Math.Max(0, fullPages - 1);
        if (active.HighestPageId > maxExistingPageId || active.RootPageId > maxExistingPageId)
            throw new CorruptDatabaseException($"Paged manifest generation {active.Generation} references pages beyond the database file.");
        if (active.RootPageId != 0 && active.RootPageId > active.HighestPageId)
            throw new CorruptDatabaseException("Paged manifest root page exceeds highest allocated page.");

        var highestAllocated = Math.Max(active.HighestPageId, maxExistingPageId);
        return new PagedFile(io, fullPath, readOnly, header, active, highestAllocated, resolved, crypto);
    }

    public PagedPageData ReadPage(long pageId)
    {
        lock (_sync) return ReadPageLocked(pageId);
    }

    public PagedPageData ReadRootPage()
    {
        lock (_sync)
        {
            if (_rootPageId == 0) throw new InvalidOperationException("Paged database has no committed root page.");
            return ReadPageLocked((long)_rootPageId);
        }
    }

    public long WriteNewPage(PagedPageKind kind, ReadOnlySpan<byte> payload)
    {
        lock (_sync)
        {
            RequireWritable();
            if (_highestPageId == ulong.MaxValue || (long)_highestPageId >= long.MaxValue / PagedStorageFormat.PageSize)
                throw new InvalidOperationException("Paged database page identifier space is exhausted.");
            var pageId = _highestPageId + 1;
            var bytes = PagedStorageFormat.EncodePage((long)pageId, kind, payload);
            _cache.Add((long)pageId, bytes, dirty: true);
            _highestPageId = pageId;
            _uncommittedPages.Add((long)pageId);
            return (long)pageId;
        }
    }

    public long CommitRoot(long rootPageId, long checkpointLsn = 0)
    {
        lock (_sync)
        {
            RequireWritable();
            if (rootPageId < 0 || (ulong)rootPageId > _highestPageId)
                throw new ArgumentOutOfRangeException(nameof(rootPageId), "Root page must be zero (empty) or an allocated page id.");
            if (rootPageId != 0 && !_cache.Contains(rootPageId)) _ = ReadPageLocked(rootPageId);
            FlushDirtyPagesLocked();
            var generation = checked(_generation + 1);
            var manifest = new PagedManifest
            {
                Generation = generation,
                RootPageId = (ulong)rootPageId,
                HighestPageId = _highestPageId,
                CheckpointLsn = checkpointLsn
            };
            var primarySlot = (int)((generation - 1) % PagedStorageFormat.ManifestSlotCount);
            var mirrorSlot = 1 - primarySlot;
            WriteManifestDirect(_io, _path, primarySlot, manifest, flushToDisk: true, _crypto);
            _generation = generation;
            _rootPageId = (ulong)rootPageId;
            _checkpointLsn = checkpointLsn;
            WriteManifestDirect(_io, _path, mirrorSlot, manifest, flushToDisk: true, _crypto);
            _uncommittedPages.Clear();
            return (long)generation;
        }
    }

    public void FlushDirtyPages()
    {
        lock (_sync)
        {
            RequireWritable();
            FlushDirtyPagesLocked();
        }
    }

    public void PinPage(long pageId)
    {
        lock (_sync)
        {
            if (!_cache.Contains(pageId)) _ = ReadPageLocked(pageId);
            _cache.Pin(pageId);
        }
    }

    public void UnpinPage(long pageId)
    {
        lock (_sync) _cache.Unpin(pageId);
    }

    public bool IsPageCached(long pageId)
    {
        lock (_sync) return _cache.Contains(pageId);
    }

    private PagedPageData ReadPageLocked(long pageId)
    {
        if (pageId <= 0) throw new ArgumentOutOfRangeException(nameof(pageId), "Page identifiers are positive.");
        if ((ulong)pageId > _highestPageId)
            throw new CorruptDatabaseException($"Paged page {pageId} has not been allocated (highest {_highestPageId}).");
        if (!_cache.TryGet(pageId, out var bytes))
        {
            var offset = pageId * PagedStorageFormat.PageSize;
            var available = _io.GetFileLength(_path);
            if (offset + PagedStorageFormat.PageSize > available)
                throw new CorruptDatabaseException($"Paged page {pageId} extends beyond the database file.");
            bytes = _io.ReadRange(_path, offset, PagedStorageFormat.PageSize);
            if (bytes.Length != PagedStorageFormat.PageSize)
                throw new CorruptDatabaseException($"Paged page {pageId} is truncated.");
            if (_crypto is not null) bytes = _crypto.DecryptPagedPage(pageId, bytes);
            _ = PagedStorageFormat.DecodePage(bytes, pageId);
            _cache.Add(pageId, bytes, dirty: false);
        }

        return PagedStorageFormat.DecodePage(bytes, pageId);
    }

    private void FlushDirtyPagesLocked()
    {
        foreach (var (pageId, data) in _cache.DirtyPages())
        {
            WriteDiskPageLocked(pageId, data);
            _cache.MarkClean(pageId);
        }
    }

    private void WriteBackPage(long pageId, byte[] data)
    {
        WriteDiskPageLocked(pageId, data);
    }

    private void WriteDiskPageLocked(long pageId, byte[] plaintextPage)
    {
        var diskBytes = _crypto is null ? plaintextPage : _crypto.EncryptPagedPage(pageId, plaintextPage);
        _io.WriteAt(_path, pageId * PagedStorageFormat.PageSize, diskBytes, flushToDisk: true);
    }

    public IReadOnlyList<(long PageId, byte[] Bytes)> GetUncommittedPageImages()
    {
        lock (_sync)
        {
            var images = new List<(long, byte[])>(_uncommittedPages.Count);
            foreach (var pageId in _uncommittedPages)
            {
                if (_cache.TryPeek(pageId, out var cached))
                {
                    images.Add((pageId, (byte[])cached.Clone()));
                    continue;
                }

                var offset = pageId * PagedStorageFormat.PageSize;
                var bytes = _io.ReadRange(_path, offset, PagedStorageFormat.PageSize);
                if (bytes.Length != PagedStorageFormat.PageSize)
                    throw new CorruptDatabaseException($"Uncommitted paged page {pageId} is missing or truncated.");
                if (_crypto is not null) bytes = _crypto.DecryptPagedPage(pageId, bytes);
                _ = PagedStorageFormat.DecodePage(bytes, pageId);
                images.Add((pageId, bytes));
            }

            return images;
        }
    }

    public void RecoverFromWal(long rootPageId, long generation, long checkpointLsn, IReadOnlyList<(long PageId, byte[] Bytes)> pages)
    {
        lock (_sync)
        {
            RequireWritable();
            if (rootPageId < 0 || generation <= 0) throw new ArgumentOutOfRangeException(nameof(rootPageId));
            if (generation <= (long)_generation) return;
            foreach (var (pageId, bytes) in pages)
            {
                if (pageId <= 0 || bytes.Length != PagedStorageFormat.PageSize)
                    throw new CorruptDatabaseException("WAL page image is invalid.");
                _ = PagedStorageFormat.DecodePage(bytes, pageId);
                WriteDiskPageLocked(pageId, bytes);
            }

            var recoveredHighest = _highestPageId;
            foreach (var (pageId, _) in pages) recoveredHighest = Math.Max(recoveredHighest, (ulong)pageId);
            if ((ulong)rootPageId > recoveredHighest) throw new CorruptDatabaseException("WAL recovery root page exceeds recovered pages.");
            _cache.Clear();
            _generation = (ulong)generation;
            _rootPageId = (ulong)rootPageId;
            _highestPageId = recoveredHighest;
            _checkpointLsn = checkpointLsn;
            if (rootPageId != 0) _ = ReadPageLocked(rootPageId);
            var manifest = new PagedManifest
            {
                Generation = _generation,
                RootPageId = _rootPageId,
                HighestPageId = _highestPageId,
                CheckpointLsn = checkpointLsn
            };
            var primarySlot = (int)((_generation - 1) % PagedStorageFormat.ManifestSlotCount);
            WriteManifestDirect(_io, _path, primarySlot, manifest, flushToDisk: true, _crypto);
            WriteManifestDirect(_io, _path, 1 - primarySlot, manifest, flushToDisk: true, _crypto);
            _uncommittedPages.Clear();
        }
    }

    private void RequireWritable()
    {
        if (_readOnly) throw new UnsupportedFeatureException("BRAID-STOR-005", "Paged database was opened read-only; writes are not allowed.");
    }

    private static void WriteManifestDirect(IStorageIo io, string path, int slotIndex, PagedManifest manifest, bool flushToDisk, StorageCrypto? crypto = null)
    {
        var slot = new PagedManifest
        {
            SlotIndex = slotIndex,
            Generation = manifest.Generation,
            RootPageId = manifest.RootPageId,
            HighestPageId = manifest.HighestPageId,
            CheckpointLsn = manifest.CheckpointLsn
        };
        var bytes = PagedStorageFormat.EncodeManifest(slot, crypto);
        var offset = PagedStorageFormat.ManifestOffset + (slotIndex * PagedStorageFormat.ManifestSlotSize);
        io.WriteAt(path, offset, bytes, flushToDisk);
    }
}
