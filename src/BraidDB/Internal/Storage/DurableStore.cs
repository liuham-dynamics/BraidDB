using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.ExceptionServices;
using BraidDB.Mapping;

namespace BraidDB.Internal.Storage;

internal sealed class DurableOpenResult
{
    public required DurableStore Store { get; init; }
    public required GraphSnapshot Snapshot { get; init; }
    public bool HadTornWalTail { get; init; }
    public int ReplayedTransactions { get; init; }
    public bool CatalogDirty { get; init; }
}

/// <summary>
/// Durable single-file storage engine: BRAID header + A/B manifest + append-only snapshot regions in the
/// main file, CRC32-framed WAL transactions with prev-LSN chaining, recovery/truncation of torn tails, checkpointing,
/// WAL reclamation, process lock, backup/restore/integrity inspection.
/// </summary>
internal sealed class CommitTicket
{
    private readonly TaskCompletionSource<long> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CommitTicket(IReadOnlyList<WalRecord> records, long? expectedLsn, long enqueuedAt, Func<bool>? tryCancelBeforeStart, Action? onFailed)
    {
        Records = records;
        ExpectedLsn = expectedLsn;
        EnqueuedAt = enqueuedAt;
        TryCancelBeforeStart = tryCancelBeforeStart;
        OnFailed = onFailed;
    }

    public IReadOnlyList<WalRecord> Records { get; }
    public long? ExpectedLsn { get; }
    public long EnqueuedAt { get; }
    public Func<bool>? TryCancelBeforeStart { get; }
    public Action? OnFailed { get; }
    public bool Started { get; set; }
    public bool Done { get; set; }
    public long Lsn { get; set; }
    public Exception? Error { get; set; }
    public Task<long> Completion => _completion.Task;

    internal void Complete(long lsn)
    {
        Lsn = lsn;
        Done = true;
        _completion.TrySetResult(lsn);
    }

    internal void Fail(Exception error)
    {
        var first = !Done;
        Error ??= error;
        Done = true;
        if (first)
        {
            try { OnFailed?.Invoke(); }
            catch { /* Failure notification must never break the WAL writer loop. */ }
        }

        _completion.TrySetException(Error);
    }
}


internal sealed class DurableStore : IStorageEngine
{
    private const string TempSuffix = ".tmp";
    private const string RestoreMarkerSuffix = "-restore";
    private readonly object _sync = new();
    private readonly object _commitSync = new();
    private readonly object _ioLock = new();
    private readonly LinkedList<CommitTicket> _pendingCommits = new();
    private readonly int _maxPendingCommits;
    private Thread? _writerThread;
    private bool _stopWriter;
    private readonly IStorageIo _io;
    private readonly string _mainPath;
    private readonly string _walPath;
    private readonly string _lockPath;
    private readonly BraidOptions _options;
    private readonly ModelRuntime _runtime;
    private readonly bool _readOnly;
    private readonly Guid _databaseUuid;
    private readonly StorageLayout _layout;
    private readonly StorageCrypto? _crypto;
    private readonly FileStream _lockStream;
    private IWriteHandle? _walHandle;
    private ulong _highestGeneration;
    private long _walLastLsn;
    private long _walBytesSinceCheckpoint;
    private Exception? _failure;
    private bool _disposed;
    private Action<long>? _commitObserver;

    private DurableStore(
        IStorageIo io,
        string mainPath,
        BraidOptions options,
        ModelRuntime runtime,
        bool readOnly,
        Guid databaseUuid,
        StorageLayout layout,
        StorageCrypto? crypto,
        FileStream lockStream,
        ulong highestGeneration,
        long walLastLsn,
        long walBytesSinceCheckpoint)
    {
        _io = io;
        _mainPath = mainPath;
        _walPath = mainPath + "-wal";
        _lockPath = mainPath + "-lock";
        _options = options;
        _runtime = runtime;
        _readOnly = readOnly;
        _databaseUuid = databaseUuid;
        _layout = layout;
        _crypto = crypto;
        _lockStream = lockStream;
        _highestGeneration = highestGeneration;
        _walLastLsn = walLastLsn;
        _walBytesSinceCheckpoint = walBytesSinceCheckpoint;
        _maxPendingCommits = Math.Max(1, options.MaxBatchTxns);
    }

    public bool ReadOnly => _readOnly;
    internal StorageCrypto? Crypto => _crypto;
    public long VisibleLsn => _walLastLsn;
    public string MainPath => _mainPath;
    public bool ShouldCheckpoint => _walBytesSinceCheckpoint >= _options.CheckpointThresholdBytes;
    public bool HasUncheckpointedWal => _walBytesSinceCheckpoint > 0;

    public static DurableOpenResult Open(IStorageIo io, string path, BraidOptions options, ModelRuntime runtime, IdentifierAllocator allocator, bool readOnly)
    {
        ArgumentNullException.ThrowIfNull(io);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(allocator);
        options.Validate();
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ?? ".";
        var walPath = fullPath + "-wal";
        var lockPath = fullPath + "-lock";
        if (!readOnly) Directory.CreateDirectory(directory);

        FileStream? lockStream = null;
        try
        {
            if (readOnly)
            {
                if (!io.FileExists(fullPath)) throw new CorruptDatabaseException("Database file does not exist.");
                if (!Directory.Exists(directory)) throw new CorruptDatabaseException("Database directory does not exist.");
                lockStream = AcquireLock(lockPath, readOnly: true);
            }
            else
            {
                lockStream = AcquireLock(lockPath, readOnly: false);
            }

            Guid uuid;
            GraphSnapshot snapshot;
            ulong highestGeneration;
            StorageLayout layout;
            StorageCrypto? crypto;
            var recoveredTransactions = 0;
            var hadTornTail = false;
            var catalogDirty = false;

            if (!io.FileExists(fullPath))
            {
                if (readOnly) throw new CorruptDatabaseException("Database file does not exist.");
                uuid = Guid.NewGuid();
                var encryption = options.Encryption;
                var encrypted = encryption is not null;
                var header = new MainHeader
                {
                    DatabaseUuid = uuid,
                    FormatMajor = StorageFormat.FormatMajor,
                    FormatMinor = encrypted ? StorageFormat.EncryptedFormatMinor : StorageFormat.FormatMinor,
                    FeatureFlags = (byte)(StorageFormat.FeatureFlagsWal | (encrypted ? StorageFormat.FeatureFlagsEncrypted : 0))
                };
                layout = StorageLayout.For(header);
                byte[]? metadata = null;
                crypto = null;
                if (encryption is not null)
                {
                    var headerBytes = StorageHeaderCodec.EncodeMainHeader(header);
                    crypto = StorageCrypto.Create(uuid, headerBytes, encryption, out metadata);
                }

                snapshot = GraphSnapshot.Empty(runtime, allocator);
                snapshot.SetVersion(0);
                var plainSnapshot = SnapshotCodec.Encode(snapshot, CatalogBytes(runtime));
                var storedSnapshot = crypto is null ? plainSnapshot : crypto.EncryptSnapshot(uuid, 1, 0, plainSnapshot);
                var manifest = new ManifestSlot
                {
                    SlotIndex = 0,
                    Generation = 1,
                    CheckpointLsn = 0,
                    SnapshotOffset = layout.DataOffset,
                    SnapshotLength = storedSnapshot.Length,
                    SnapshotCrc32 = Crc32.HashToUInt32(storedSnapshot)
                };
                WriteNewMainFile(io, fullPath, header, layout, manifest, storedSnapshot, crypto, metadata);
                WriteWalHeaderAtomic(io, walPath, uuid);
                highestGeneration = 1;
            }
            else
            {
                var headerBytes = io.ReadRange(fullPath, 0, StorageFormat.HeaderSize);
                var header = StorageHeaderCodec.DecodeMainHeader(headerBytes);
                uuid = header.DatabaseUuid;
                layout = StorageLayout.For(header);
                if (header.IsEncrypted)
                {
                    if (options.Encryption is null)
                        throw new BraidCryptoException("BRAID-CRYPTO-002", "The database is encrypted; encryption options with a key or passphrase are required.");
                    var fileLengthForHeader = io.GetFileLength(fullPath);
                    if (fileLengthForHeader < layout.DataOffset) throw new CorruptDatabaseException("Database file is shorter than its header and manifest area.");
                    var metadataBytes = io.ReadRange(fullPath, layout.CryptoMetadataOffset, StorageFormat.CryptoMetadataSize);
                    crypto = StorageCrypto.Open(uuid, headerBytes, metadataBytes, options.Encryption);
                }
                else
                {
                    if (options.Encryption is not null)
                        throw new BraidCryptoException("BRAID-CRYPTO-003", "Encryption options were supplied for an unencrypted database.");
                    crypto = null;
                }

                var fileLength = io.GetFileLength(fullPath);
                if (fileLength < layout.DataOffset) throw new CorruptDatabaseException("Database file is shorter than its header and manifest area.");
                var validSlots = new List<ManifestSlot>();
                for (var slotIndex = 0; slotIndex < 2; slotIndex++)
                {
                    var slotBytes = io.ReadRange(fullPath, layout.ManifestOffset + (slotIndex * StorageFormat.ManifestSlotSize), StorageFormat.ManifestSlotSize);
                    if (StorageHeaderCodec.TryDecodeManifest(slotBytes, slotIndex, out var slot, crypto) && slot is not null) validSlots.Add(slot);
                }

                if (validSlots.Count == 0) throw new CorruptDatabaseException("No valid manifest slot was found; the database cannot be opened safely.");
                var active = validSlots.OrderByDescending(slot => slot.Generation).ThenByDescending(slot => slot.SlotIndex).First();
                highestGeneration = active.Generation;
                if (active.SnapshotOffset + active.SnapshotLength > fileLength) throw new CorruptDatabaseException("Manifest snapshot range extends beyond the database file.");
                var storedSnapshot = io.ReadRange(fullPath, active.SnapshotOffset, active.SnapshotLength);
                if (storedSnapshot.Length != active.SnapshotLength || Crc32.HashToUInt32(storedSnapshot) != active.SnapshotCrc32)
                    throw new CorruptDatabaseException("Snapshot checksum mismatch; committed database state is corrupt.");
                var snapshotBytes = crypto is null
                    ? storedSnapshot
                    : crypto.DecryptSnapshot(uuid, (long)active.Generation, active.CheckpointLsn, storedSnapshot);
                SnapshotPayload payload;
                try { payload = SnapshotCodec.Decode(snapshotBytes); }
                catch (InvalidDataException ex) { throw new CorruptDatabaseException("BRAID-STOR-011", "Snapshot payload is corrupt.", ex); }
                var loaded = SnapshotCodec.Build(payload, runtime, allocator);
                snapshot = loaded.Snapshot;
                catalogDirty = loaded.CatalogDirty;
                if (payload.CheckpointLsn != active.CheckpointLsn)
                    throw new CorruptDatabaseException("Manifest checkpoint LSN does not match the snapshot payload.");

                var recoveryStart = options.TimeProvider.GetTimestamp();
                var markerPath = fullPath + RestoreMarkerSuffix;
                if (io.FileExists(walPath))
                {
                    var walLength = io.GetFileLength(walPath);
                    if (walLength > 0)
                    {
                        if (walLength < StorageFormat.WalHeaderSize) throw new CorruptDatabaseException("WAL header is truncated.");
                        var walBytes = io.ReadAllBytes(walPath);
                        var walUuid = StorageHeaderCodec.DecodeWalHeader(walBytes);
                        if (walUuid != uuid)
                        {
                            // An interrupted restore leaves the newly replaced main file beside the previous
                            // database's WAL; the restore marker distinguishes that stale WAL from corruption.
                            if (!io.FileExists(markerPath)) throw new CorruptDatabaseException("WAL database UUID does not match the database header.");
                            if (!readOnly)
                            {
                                io.Delete(walPath);
                                WriteWalHeaderAtomic(io, walPath, uuid);
                            }
                        }
                        else
                        {
                            var decoded = WalCodec.DecodeFrames(walBytes, crypto, uuid);
                            hadTornTail = decoded.HadTornTail;
                            var appliedLsn = snapshot.Version;
                            foreach (var frame in decoded.Frames)
                            {
                                if (frame.Lsn <= appliedLsn) continue;
                                if (frame.Lsn != appliedLsn + 1 || frame.PrevLsn != appliedLsn)
                                    throw new CorruptDatabaseException($"WAL frame chain discontinuity at LSN {frame.Lsn} (expected {appliedLsn + 1}, prev {appliedLsn}).");
                                EnsureFrameDictionaries(runtime, frame);
                                foreach (var transaction in frame.Transactions)
                                {
                                    if (transaction.Aborted) continue;
                                    ApplyTransaction(snapshot, transaction);
                                    recoveredTransactions++;
                                }

                                snapshot.SetVersion(frame.Lsn);
                                appliedLsn = frame.Lsn;
                            }

                            if (!readOnly && decoded.ValidLength < walBytes.Length)
                            {
                                io.Truncate(walPath, decoded.ValidLength);
                            }
                        }
                    }
                    else if (!readOnly)
                    {
                        WriteWalHeaderAtomic(io, walPath, uuid);
                    }
                }
                else if (!readOnly)
                {
                    WriteWalHeaderAtomic(io, walPath, uuid);
                }

                if (!readOnly && io.FileExists(markerPath)) io.Delete(markerPath);
                options.Instrumentation.OnRecovery(snapshot.Version, recoveredTransactions, options.TimeProvider.GetElapsedTime(recoveryStart));
            }

            var store = new DurableStore(
                io,
                fullPath,
                options,
                runtime,
                readOnly,
                uuid,
                layout,
                crypto,
                lockStream!,
                highestGeneration,
                snapshot.Version,
                io.FileExists(walPath) ? Math.Max(0, io.GetFileLength(walPath) - StorageFormat.WalHeaderSize) : 0);
            lockStream = null;
            if (!readOnly)
            {
                if (catalogDirty) store.Checkpoint(snapshot, markFailureOnError: false);
                store.OpenWalForAppend();
                store.StartWriter();
            }

            return new DurableOpenResult
            {
                Store = store,
                Snapshot = snapshot,
                HadTornWalTail = hadTornTail,
                ReplayedTransactions = recoveredTransactions,
                CatalogDirty = catalogDirty
            };
        }
        catch
        {
            lockStream?.Dispose();
            throw;
        }
    }

    public void AppendCommit(long lsn, IReadOnlyList<WalRecord> records)
        => AppendCommitAsync(records, expectedLsn: lsn, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public void AppendCommit(long lsn, IReadOnlyList<WalRecord> records, CancellationToken cancellationToken)
        => AppendCommitAsync(records, expectedLsn: lsn, cancellationToken).AsTask().GetAwaiter().GetResult();

    internal long AppendCommit(IReadOnlyList<WalRecord> records, CancellationToken cancellationToken = default)
        => AppendCommitAsync(records, expectedLsn: null, cancellationToken).AsTask().GetAwaiter().GetResult();

    internal void SetCommitObserver(Action<long> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_commitSync) _commitObserver = observer;
    }

    internal CommitTicket EnqueueCommit(
        IReadOnlyList<WalRecord> records,
        long? expectedLsn,
        Func<bool>? tryCancelBeforeStart,
        Action? onFailed,
        CancellationToken cancellationToken)
    {
        if (_readOnly) throw new UnsupportedFeatureException("BRAID-STOR-005", "The database was opened read-only; writes are not allowed.");
        cancellationToken.ThrowIfCancellationRequested();
        using var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state =>
            {
                var store = (DurableStore)state!;
                lock (store._commitSync) Monitor.PulseAll(store._commitSync);
            }, this)
            : default;
        lock (_commitSync)
        {
            ObjectDisposedException.ThrowIf(_disposed || _stopWriter, this);
            EnsureNotFailed();
            if (_writerThread is null) throw new InvalidOperationException("The WAL writer loop is not running.");
            var queueDeadline = Environment.TickCount64 + Math.Max(1, _options.BusyTimeoutMs);
            while (_pendingCommits.Count >= _maxPendingCommits && !_stopWriter)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureNotFailed();
                var remaining = queueDeadline - Environment.TickCount64;
                if (remaining <= 0) throw new DatabaseBusyException("WAL commit queue is full; the writer is applying backpressure (BusyTimeoutMs exceeded).");
                Monitor.Wait(_commitSync, (int)Math.Min(remaining, 100));
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsureNotFailed();
            ObjectDisposedException.ThrowIf(_stopWriter, this);
            var ticket = new CommitTicket(records, expectedLsn, _options.TimeProvider.GetTimestamp(), tryCancelBeforeStart, onFailed);
            _pendingCommits.AddLast(ticket);
            Monitor.PulseAll(_commitSync);
            return ticket;
        }
    }

    internal ValueTask<long> WaitForCommitAsync(CommitTicket ticket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (ticket.Completion.IsCompleted) return new ValueTask<long>(ticket.Completion);
        return WaitForCommitSlowAsync(ticket, cancellationToken);
    }

    private async ValueTask<long> WaitForCommitSlowAsync(CommitTicket ticket, CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource();
        using var timer = _options.TimeProvider.CreateTimer(
            static state => ((CancellationTokenSource)state!).Cancel(),
            timeoutCts,
            TimeSpan.FromMilliseconds(Math.Max(1, _options.BusyTimeoutMs)),
            Timeout.InfiniteTimeSpan);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        using var registration = linked.Token.Register(static state =>
        {
            var (store, pending, callerToken) = ((DurableStore, CommitTicket, CancellationToken))state!;
            if (pending.Done || pending.Started) return;
            Exception reason = callerToken.IsCancellationRequested
                ? new OperationCanceledException(callerToken)
                : new DatabaseBusyException($"Timed out waiting for WAL commit acknowledgement (BusyTimeoutMs {store._options.BusyTimeoutMs} exceeded).");
            store.TryCancelPending(pending, reason);
        }, (this, ticket, cancellationToken));
        return await ticket.Completion.ConfigureAwait(false);
    }

    private ValueTask<long> AppendCommitAsync(IReadOnlyList<WalRecord> records, long? expectedLsn, CancellationToken cancellationToken)
    {
        var ticket = EnqueueCommit(records, expectedLsn, tryCancelBeforeStart: null, onFailed: null, cancellationToken);
        return WaitForCommitAsync(ticket, cancellationToken);
    }

    private void TryCancelPending(CommitTicket ticket, Exception reason)
    {
        lock (_commitSync)
        {
            if (ticket.Done || ticket.Started) return;
            if (ticket.TryCancelBeforeStart is { } tryCancel && !tryCancel()) return;
            if (!_pendingCommits.Remove(ticket)) return;
            ticket.Fail(reason);
            Monitor.PulseAll(_commitSync);
        }
    }

    private void StartWriter()
    {
        if (_readOnly) return;
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "BraidDB WAL writer" };
        _writerThread.Start();
    }

    private void WriterLoop()
    {
        while (true)
        {
            lock (_commitSync)
            {
                while (_pendingCommits.Count == 0 && !_stopWriter) Monitor.Wait(_commitSync);
                if (_pendingCommits.Count == 0 && _stopWriter) return;
            }

            if (_options.MaxBatchDelayMs > 0) Thread.Sleep(Math.Min(_options.MaxBatchDelayMs, 1000));

            lock (_commitSync)
            {
                if (_pendingCommits.Count == 0) continue;
                if (_failure is not null)
                {
                    FailAllPending(_failure);
                    if (_stopWriter && _pendingCommits.Count == 0) return;
                    continue;
                }

                var dequeueTimestamp = _options.TimeProvider.GetTimestamp();
                var batch = new List<CommitTicket>(Math.Min(_options.MaxBatchTxns, 64));
                var frames = new List<byte[]>(batch.Capacity);
                long batchBytes = 0;
                var maxBatchTxns = Math.Max(1, _options.MaxBatchTxns);
                var maxBatchBytes = Math.Max(1, _options.MaxBatchBytes);
                Exception? drainError = null;
                while (_pendingCommits.First is { } first && batch.Count < maxBatchTxns)
                {
                    var pending = first.Value;
                    var lsn = _walLastLsn + batch.Count + 1;
                    if (pending.ExpectedLsn is { } expected && expected != lsn)
                    {
                        _pendingCommits.RemoveFirst();
                        drainError = new DurabilityException("BRAID-STOR-021", $"WAL LSN discontinuity: expected {lsn}, got {expected}.");
                        pending.Fail(drainError);
                        break;
                    }

                    byte[] frameBytes;
                    try
                    {
                        frameBytes = BuildFrameBytes(lsn, _walLastLsn + batch.Count, pending.Records);
                    }
                    catch (Exception ex)
                    {
                        _pendingCommits.RemoveFirst();
                        drainError = new DurabilityException("BRAID-STOR-020", "WAL commit frame encoding failed; the storage engine entered a failed state.", ex);
                        pending.Fail(drainError);
                        break;
                    }

                    if (batch.Count > 0 && batchBytes + frameBytes.Length > maxBatchBytes) break;
                    _pendingCommits.RemoveFirst();
                    pending.Started = true;
                    batch.Add(pending);
                    frames.Add(frameBytes);
                    batchBytes += frameBytes.Length;
                }

                if (drainError is not null)
                {
                    _failure ??= drainError;
                    foreach (var pending in batch)
                        pending.Fail(new DurabilityException("BRAID-STOR-020", "WAL commit batch aborted before write; the storage engine entered a failed state.", drainError));
                    FailAllPending(drainError);
                    Monitor.PulseAll(_commitSync);
                    if (_stopWriter && _pendingCommits.Count == 0) return;
                    continue;
                }

                if (batch.Count == 0)
                {
                    if (_failure is not null) FailAllPending(_failure);
                    Monitor.PulseAll(_commitSync);
                    if (_stopWriter && _pendingCommits.Count == 0) return;
                    continue;
                }

                var start = _options.TimeProvider.GetTimestamp();
                try
                {
                    var combined = new byte[batchBytes];
                    var position = 0;
                    foreach (var frame in frames)
                    {
                        Buffer.BlockCopy(frame, 0, combined, position, frame.Length);
                        position += frame.Length;
                    }

                    lock (_ioLock)
                    {
                        _walHandle ??= _io.OpenWrite(_walPath, append: true);
                        _walHandle.Write(combined);
                        if (_options.Durability == DurabilityMode.Full) _walHandle.Flush(flushToDisk: true);
                        else if (_options.Durability == DurabilityMode.Normal) _walHandle.Flush(flushToDisk: false);
                    }

                    _walLastLsn += batch.Count;
                    _walBytesSinceCheckpoint += batchBytes;
                    var maxQueueWait = batch.Max(item => _options.TimeProvider.GetElapsedTime(item.EnqueuedAt, dequeueTimestamp));
                    _options.Instrumentation.OnCommitBatch(batch.Count, checked((int)Math.Min(batchBytes, int.MaxValue)), _options.TimeProvider.GetElapsedTime(start), maxQueueWait);
                    _commitObserver?.Invoke(_walLastLsn);
                    for (var i = 0; i < batch.Count; i++)
                    {
                        var lsn = _walLastLsn - batch.Count + i + 1;
                        batch[i].Complete(lsn);
                    }
                }
                catch (Exception ex)
                {
                    _failure ??= ex;
                    var batchFailure = new DurabilityException("BRAID-STOR-020", "WAL commit append failed; the storage engine entered a failed state.", ex);
                    foreach (var pending in batch) pending.Fail(batchFailure);
                    FailAllPending(ex);
                }
                finally
                {
                    Monitor.PulseAll(_commitSync);
                }

                if (_stopWriter && _pendingCommits.Count == 0 && batch.Count == 0) return;
            }
        }
    }

    private void FailAllPending(Exception ex)
    {
        while (_pendingCommits.First is { } first)
        {
            var pending = first.Value;
            _pendingCommits.RemoveFirst();
            pending.Fail(new DurabilityException("BRAID-STOR-023", "The storage engine is in a failed state after an earlier I/O failure.", ex));
        }

        Monitor.PulseAll(_commitSync);
    }

    private byte[] BuildFrameBytes(long lsn, long prevLsn, IReadOnlyList<WalRecord> records)
    {
        var frame = new WalFrame(
            lsn,
            prevLsn,
            [new WalTransaction(lsn, records)],
            DictionaryNames(_runtime.Labels, _runtime.GetLabelName),
            DictionaryNames(_runtime.RelationshipTypes, _runtime.GetRelationshipTypeName),
            DictionaryNames(_runtime.PropertyKeys, _runtime.GetPropertyName));
        return WalCodec.EncodeFrame(frame, _crypto, _databaseUuid);
    }
    public void Checkpoint(GraphSnapshot snapshot, bool markFailureOnError = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_readOnly) throw new UnsupportedFeatureException("BRAID-STOR-005", "The database was opened read-only; checkpointing is not allowed.");
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureNotFailed();
            var start = _options.TimeProvider.GetTimestamp();
            try
            {
                lock (_ioLock)
                {
                    var generation = _highestGeneration + 1;
                    var checkpointLsn = snapshot.Version;
                    var plainSnapshot = SnapshotCodec.Encode(snapshot, CatalogBytes(_runtime));
                    var snapshotBytes = _crypto is null
                        ? plainSnapshot
                        : _crypto.EncryptSnapshot(_databaseUuid, (long)generation, checkpointLsn, plainSnapshot);
                    var crc = Crc32.HashToUInt32(snapshotBytes);
                    var mainLength = _io.GetFileLength(_mainPath);
                    var offset = (Math.Max(mainLength, _layout.DataOffset) + 7) & ~7L;
                    _io.WriteAt(_mainPath, offset, snapshotBytes, flushToDisk: true);
                    var slotIndex = (int)((generation - 1) % 2);
                    var manifest = new ManifestSlot
                    {
                        SlotIndex = slotIndex,
                        Generation = generation,
                        CheckpointLsn = checkpointLsn,
                        SnapshotOffset = offset,
                        SnapshotLength = snapshotBytes.Length,
                        SnapshotCrc32 = crc
                    };
                    var slotBytes = StorageHeaderCodec.EncodeManifest(manifest, _crypto);
                    _io.WriteAt(_mainPath, _layout.ManifestOffset + (slotIndex * StorageFormat.ManifestSlotSize), slotBytes, flushToDisk: true);
                    // Mirror the new generation into the other slot only after the primary slot is durable. Until WAL reset,
                    // a torn primary slot leaves the previous generation + WAL replay intact; after reset either slot suffices.
                    var mirrorSlotIndex = 1 - slotIndex;
                    _io.WriteAt(_mainPath, _layout.ManifestOffset + (mirrorSlotIndex * StorageFormat.ManifestSlotSize), slotBytes, flushToDisk: true);
                    _highestGeneration = generation;

                    _walHandle?.Dispose();
                    _walHandle = null;
                    WriteWalHeaderAtomic(_io, _walPath, _databaseUuid);
                    _walBytesSinceCheckpoint = 0;
                    _options.Instrumentation.OnCheckpoint(snapshot.Version, snapshotBytes.Length, _options.TimeProvider.GetElapsedTime(start));
                }
            }
            catch (Exception ex)
            {
                if (markFailureOnError) _failure ??= ex;
                throw new DurabilityException("BRAID-STOR-022", "Checkpoint failed.", ex);
            }

            try
            {
                OpenWalForAppend();
            }
            catch (Exception ex)
            {
                if (markFailureOnError) _failure ??= ex;
                throw new DurabilityException("BRAID-STOR-022", "Checkpoint failed while reopening the WAL.", ex);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Thread? writer;
        lock (_commitSync)
        {
            if (_disposed) return;
            _disposed = true;
            _stopWriter = true;
            Monitor.PulseAll(_commitSync);
            writer = _writerThread;
        }

        writer?.Join(TimeSpan.FromSeconds(5));
        lock (_sync)
        {
            lock (_ioLock)
            {
                try
                {
                    if (_options.Durability == DurabilityMode.Normal && _walHandle is not null)
                        _walHandle.Flush(flushToDisk: true);
                }
                finally
                {
                    _walHandle?.Dispose();
                    _walHandle = null;
                }
            }

            _lockStream.Dispose();
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task CheckpointAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Use the BraidDatabase checkpoint path with the current published snapshot.");

    private void OpenWalForAppend()
    {
        if (_readOnly) return;
        lock (_ioLock)
        {
            _walHandle ??= _io.OpenWrite(_walPath, append: true);
        }
    }

    private void EnsureNotFailed()
    {
        if (_failure is not null)
            throw new DurabilityException("BRAID-STOR-023", "The storage engine is in a failed state after an earlier I/O failure.", _failure);
    }

    private static FileStream AcquireLock(string lockPath, bool readOnly)
    {
        try
        {
            if (readOnly)
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new DatabaseInUseException($"Database is already in use/locked by another owner or process (lock file '{Path.GetFileName(lockPath)}').") { Source = ex.Source };
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new DatabaseInUseException($"Cannot acquire database lock file '{Path.GetFileName(lockPath)}': access denied.") { Source = ex.Source };
        }
    }

    private static string[] DictionaryNames(DictionaryTable table, Func<int, string> getName)
    {
        var names = new string[table.Count];
        for (var id = 1; id <= table.Count; id++) names[id - 1] = getName(id);
        return names;
    }

    private static void EnsureFrameDictionaries(ModelRuntime runtime, WalFrame frame)
    {
        for (var i = 0; i < frame.Labels.Count; i++)
        {
            if (runtime.GetOrAddLabelId(frame.Labels[i]) != i + 1)
                throw new CorruptDatabaseException("WAL label dictionary table diverges from the recovered runtime dictionary.");
        }

        for (var i = 0; i < frame.RelationshipTypes.Count; i++)
        {
            if (runtime.GetOrAddRelationshipTypeId(frame.RelationshipTypes[i]) != i + 1)
                throw new CorruptDatabaseException("WAL relationship-type dictionary table diverges from the recovered runtime dictionary.");
        }

        for (var i = 0; i < frame.PropertyKeys.Count; i++)
        {
            if (runtime.GetOrAddPropertyKeyId(frame.PropertyKeys[i]) != i + 1)
                throw new CorruptDatabaseException("WAL property-key dictionary table diverges from the recovered runtime dictionary.");
        }
    }

    private static byte[] CatalogBytes(ModelRuntime runtime)
        => runtime.Model is null ? [] : ModelCatalog.FromModel(runtime.Model).ToBytes();

    private static void WriteNewMainFile(IStorageIo io, string path, MainHeader header, StorageLayout layout, ManifestSlot manifest, byte[] snapshotBytes, StorageCrypto? crypto, byte[]? metadata)
    {
        var bytes = new byte[layout.DataOffset + snapshotBytes.Length];
        StorageHeaderCodec.EncodeMainHeader(header).CopyTo(bytes, 0);
        if (metadata is not null) metadata.CopyTo(bytes, layout.CryptoMetadataOffset);
        var manifestBytes = StorageHeaderCodec.EncodeManifest(manifest, crypto);
        manifestBytes.CopyTo(bytes, layout.ManifestOffset);
        manifestBytes.CopyTo(bytes, layout.ManifestOffset + StorageFormat.ManifestSlotSize);
        snapshotBytes.CopyTo(bytes, layout.DataOffset);
        var temp = path + TempSuffix;
        using (var handle = io.OpenWrite(temp, append: false))
        {
            handle.Write(bytes);
            handle.Flush(flushToDisk: true);
        }

        io.MoveReplace(temp, path);
    }

    private static void WriteWalHeaderAtomic(IStorageIo io, string walPath, Guid databaseUuid)
    {
        var header = StorageHeaderCodec.EncodeWalHeader(databaseUuid);
        var temp = walPath + TempSuffix;
        using (var handle = io.OpenWrite(temp, append: false))
        {
            handle.Write(header);
            handle.Flush(flushToDisk: true);
        }

        io.MoveReplace(temp, walPath);
    }

    private static void ApplyTransaction(GraphSnapshot snapshot, WalTransaction transaction)
    {
        var maxNodeId = 0UL;
        var maxRelationshipId = 0UL;
        try
        {
            foreach (var record in transaction.Records)
            {
                switch (record)
                {
                    case WalPutNodeRecord putNode:
                        if (snapshot.TryGetNode(putNode.Node.Id, out _)) snapshot.ReplaceNode(putNode.Node);
                        else snapshot.AddNode(putNode.Node);
                        if (putNode.Node.Id.Value > maxNodeId) maxNodeId = putNode.Node.Id.Value;
                        break;
                    case WalDeleteNodeRecord deleteNode:
                        if (!snapshot.RemoveNode(deleteNode.NodeId))
                            throw new InvalidDataException($"WAL delete-node record references missing node {deleteNode.NodeId.Value}.");
                        break;
                    case WalPutRelationshipRecord putRelationship:
                        if (snapshot.TryGetRelationship(putRelationship.Relationship.Id, out _)) snapshot.ReplaceRelationship(putRelationship.Relationship);
                        else snapshot.AddRelationship(putRelationship.Relationship);
                        if (putRelationship.Relationship.Id.Value > maxRelationshipId) maxRelationshipId = putRelationship.Relationship.Id.Value;
                        break;
                    case WalDeleteRelationshipRecord deleteRelationship:
                        if (!snapshot.RemoveRelationship(deleteRelationship.RelationshipId))
                            throw new InvalidDataException($"WAL delete-relationship record references missing relationship {deleteRelationship.RelationshipId.Value}.");
                        break;
                }
            }

            snapshot.AdvanceHighWaterMarks(maxNodeId, maxRelationshipId);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or UniqueConstraintViolationException or GraphMappingException or ArgumentException)
        {
            throw new CorruptDatabaseException("BRAID-STOR-024", $"WAL transaction at LSN {transaction.Lsn} cannot be applied to the recovered database state.", ex);
        }
    }

    public static void BackupToFile(IStorageIo io, string destinationPath, GraphSnapshot snapshot, ModelRuntime runtime, StorageCrypto? sourceCrypto = null)
    {
        ArgumentNullException.ThrowIfNull(io);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(runtime);
        var fullDestination = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var plainSnapshot = SnapshotCodec.Encode(snapshot, CatalogBytes(runtime));
        var uuid = Guid.NewGuid();
        var encrypted = sourceCrypto is not null;
        var header = new MainHeader
        {
            DatabaseUuid = uuid,
            FormatMajor = StorageFormat.FormatMajor,
            FormatMinor = encrypted ? StorageFormat.EncryptedFormatMinor : StorageFormat.FormatMinor,
            FeatureFlags = (byte)(StorageFormat.FeatureFlagsWal | (encrypted ? StorageFormat.FeatureFlagsEncrypted : 0))
        };
        var layout = StorageLayout.For(header);
        byte[]? metadata = null;
        StorageCrypto? crypto = null;
        byte[] snapshotBytes;
        if (sourceCrypto is not null)
        {
            var headerBytes = StorageHeaderCodec.EncodeMainHeader(header);
            crypto = sourceCrypto.DeriveForNewFile(uuid, headerBytes, out metadata);
            snapshotBytes = crypto.EncryptSnapshot(uuid, 1, snapshot.Version, plainSnapshot);
        }
        else
        {
            snapshotBytes = plainSnapshot;
        }

        var manifest = new ManifestSlot
        {
            SlotIndex = 0,
            Generation = 1,
            CheckpointLsn = snapshot.Version,
            SnapshotOffset = layout.DataOffset,
            SnapshotLength = snapshotBytes.Length,
            SnapshotCrc32 = Crc32.HashToUInt32(snapshotBytes)
        };
        WriteNewMainFile(io, fullDestination, header, layout, manifest, snapshotBytes, crypto, metadata);
    }

    public static void RestoreFromFile(IStorageIo io, string backupPath, string destinationPath, BraidOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(io);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var fullBackup = Path.GetFullPath(backupPath);
        var fullDestination = Path.GetFullPath(destinationPath);
        if (string.Equals(fullBackup, fullDestination, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Backup path and destination path must differ.", nameof(destinationPath));
        if (!io.FileExists(fullBackup)) throw new CorruptDatabaseException("Backup file does not exist.");
        var backupBytes = io.ReadAllBytes(fullBackup);
        ValidateSelfContainedFile(backupBytes, options);
        var directory = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        FileStream? lockStream = null;
        try
        {
            var restoreMarker = fullDestination + RestoreMarkerSuffix;
            var restoreMarkerTemp = restoreMarker + TempSuffix;
            lockStream = AcquireLock(fullDestination + "-lock", readOnly: false);
            var temp = fullDestination + TempSuffix;
            using (var handle = io.OpenWrite(temp, append: false))
            {
                handle.Write(backupBytes);
                handle.Flush(flushToDisk: true);
            }

            // The marker makes a crash between main-file replacement and stale WAL removal recoverable:
            // recovery suppresses a WAL whose database UUID belongs to the replaced database.
            using (var markerHandle = io.OpenWrite(restoreMarkerTemp, append: false))
            {
                markerHandle.Write("BRAIDRESTORE1"u8);
                markerHandle.Flush(flushToDisk: true);
            }

            io.MoveReplace(restoreMarkerTemp, restoreMarker);
            io.MoveReplace(temp, fullDestination);
            if (io.FileExists(fullDestination + "-wal")) io.Delete(fullDestination + "-wal");
            io.Delete(restoreMarker);
        }
        finally
        {
            lockStream?.Dispose();
        }
    }

    public static DatabaseCheckReport Inspect(IStorageIo io, string path, GraphModel? model)
        => Inspect(io, path, model, options: null, crypto: null);

    internal DatabaseCheckReport InspectCurrent() => Inspect(_io, _mainPath, _runtime.Model, _options, _crypto);

    public static DatabaseCheckReport Inspect(IStorageIo io, string path, GraphModel? model, BraidOptions? options, StorageCrypto? crypto = null)
    {
        var issues = new List<string>();
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!io.FileExists(fullPath)) return new DatabaseCheckReport(false, 0, 0, 0, 0, ["Database file does not exist."]);
            var headerBytes = io.ReadRange(fullPath, 0, StorageFormat.HeaderSize);
            var header = StorageHeaderCodec.DecodeMainHeader(headerBytes);
            var layout = StorageLayout.For(header);
            var fileLength = io.GetFileLength(fullPath);
            if (fileLength < layout.DataOffset)
            {
                issues.Add("Database file is shorter than its header/manifest area.");
                return new DatabaseCheckReport(false, 0, 0, 0, 0, issues);
            }

            if (header.IsEncrypted)
            {
                if (crypto is null)
                {
                    if (options?.Encryption is null)
                        throw new BraidCryptoException("BRAID-CRYPTO-002", "The database is encrypted; encryption options with a key or passphrase are required.");
                    var metadataBytes = io.ReadRange(fullPath, layout.CryptoMetadataOffset, StorageFormat.CryptoMetadataSize);
                    crypto = StorageCrypto.Open(header.DatabaseUuid, headerBytes, metadataBytes, options.Encryption);
                }
            }
            else if (options?.Encryption is not null || crypto is not null)
            {
                throw new BraidCryptoException("BRAID-CRYPTO-003", "Encryption options were supplied for an unencrypted database.");
            }

            var validSlots = new List<ManifestSlot>();
            for (var slotIndex = 0; slotIndex < 2; slotIndex++)
            {
                var bytes = io.ReadRange(fullPath, layout.ManifestOffset + (slotIndex * StorageFormat.ManifestSlotSize), StorageFormat.ManifestSlotSize);
                if (StorageHeaderCodec.TryDecodeManifest(bytes, slotIndex, out var slot, crypto) && slot is not null) validSlots.Add(slot);
            }

            if (validSlots.Count == 0)
            {
                issues.Add("No valid manifest slot found.");
                return new DatabaseCheckReport(false, 0, 0, 0, 0, issues);
            }

            if (validSlots.Count < 2) issues.Add("One manifest slot is missing or invalid.");
            var active = validSlots.OrderByDescending(slot => slot.Generation).ThenByDescending(slot => slot.SlotIndex).First();
            if (active.Generation != validSlots.Max(slot => slot.Generation)) issues.Add("Highest manifest generation is not valid.");
            if (active.SnapshotOffset + active.SnapshotLength > fileLength)
            {
                issues.Add("Manifest snapshot range extends beyond the database file.");
                return new DatabaseCheckReport(false, active.CheckpointLsn, active.CheckpointLsn, 0, 0, issues);
            }

            var storedSnapshot = io.ReadRange(fullPath, active.SnapshotOffset, active.SnapshotLength);
            if (storedSnapshot.Length != active.SnapshotLength || Crc32.HashToUInt32(storedSnapshot) != active.SnapshotCrc32)
            {
                issues.Add("Snapshot checksum mismatch.");
                return new DatabaseCheckReport(false, active.CheckpointLsn, active.CheckpointLsn, 0, 0, issues);
            }

            var snapshotBytes = crypto is null
                ? storedSnapshot
                : crypto.DecryptSnapshot(header.DatabaseUuid, (long)active.Generation, active.CheckpointLsn, storedSnapshot);
            var payload = SnapshotCodec.Decode(snapshotBytes);
            var runtime = new ModelRuntime(model);
            var loaded = SnapshotCodec.Build(payload, runtime, new IdentifierAllocator());
            var snapshot = loaded.Snapshot;
            var lastLsn = snapshot.Version;
            var walPath = fullPath + "-wal";
            var restoreMarker = fullPath + RestoreMarkerSuffix;
            if (io.FileExists(walPath))
            {
                var walLength = io.GetFileLength(walPath);
                if (walLength > 0)
                {
                    var walBytes = io.ReadAllBytes(walPath);
                    var walUuid = StorageHeaderCodec.DecodeWalHeader(walBytes);
                    if (walUuid != header.DatabaseUuid)
                    {
                        if (!io.FileExists(restoreMarker))
                        {
                            issues.Add("WAL database UUID does not match the database header.");
                        }
                        else
                        {
                            issues.Add("Stale WAL from an interrupted restore awaits read-write recovery cleanup.");
                        }
                    }
                    else
                    {
                        var decoded = WalCodec.DecodeFrames(walBytes, crypto, header.DatabaseUuid);
                        if (decoded.HadTornTail) issues.Add("WAL has an invalid/incomplete tail that recovery would truncate.");
                        foreach (var frame in decoded.Frames)
                        {
                            if (frame.Lsn <= lastLsn) continue;
                            if (frame.Lsn != lastLsn + 1 || frame.PrevLsn != lastLsn)
                            {
                                issues.Add($"WAL chain discontinuity at LSN {frame.Lsn}.");
                                break;
                            }

                            EnsureFrameDictionaries(runtime, frame);
                            foreach (var transaction in frame.Transactions)
                            {
                                if (!transaction.Aborted) ApplyTransaction(snapshot, transaction);
                            }

                            snapshot.SetVersion(frame.Lsn);
                            lastLsn = frame.Lsn;
                        }
                    }
                }
            }

            if (io.FileExists(restoreMarker)) issues.Add("Interrupted restore marker is present.");
            var indexIssues = snapshot.ValidateIndexes();
            if (indexIssues.Count > 0)
            {
                issues.AddRange(indexIssues);
                return new DatabaseCheckReport(false, active.CheckpointLsn, lastLsn, snapshot.NodeCount, snapshot.RelationshipCount, issues);
            }

            return new DatabaseCheckReport(issues.Count == 0, active.CheckpointLsn, lastLsn, snapshot.NodeCount, snapshot.RelationshipCount, issues);
        }
        catch (Exception ex) when (ex is CorruptDatabaseException or UnsupportedFormatException or ModelValidationException or ModelMismatchException or BraidCryptoException or InvalidDataException or IOException)
        {
            issues.Add(ex.Message);
            return new DatabaseCheckReport(false, 0, 0, 0, 0, issues);
        }
    }

    public static void ReEncryptFile(IStorageIo io, string sourcePath, string destinationPath, BraidOptions? sourceOptions, BraidOptions? destinationOptions)
    {
        ArgumentNullException.ThrowIfNull(io);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var fullSource = Path.GetFullPath(sourcePath);
        var fullDestination = Path.GetFullPath(destinationPath);
        if (string.Equals(fullSource, fullDestination, StringComparison.OrdinalIgnoreCase))
            throw new BraidCryptoException("BRAID-CRYPTO-006", "Re-encryption source and destination paths must differ.");
        if (io.FileExists(fullDestination))
            throw new BraidCryptoException("BRAID-CRYPTO-006", "Re-encryption destination already exists; choose a new destination path.");
        if (!io.FileExists(fullSource)) throw new CorruptDatabaseException("Re-encryption source database does not exist.");
        var resolvedSource = sourceOptions ?? new BraidOptions();
        resolvedSource.Validate();
        var resolvedDestination = destinationOptions ?? new BraidOptions();
        resolvedDestination.Validate();
        var sourceRuntime = new ModelRuntime(resolvedSource.Model);
        var open = Open(io, fullSource, resolvedSource, sourceRuntime, new IdentifierAllocator(), readOnly: true);
        var snapshot = open.Snapshot;
        open.Store.DisposeAsync().AsTask().GetAwaiter().GetResult();

        var uuid = Guid.NewGuid();
        var encryption = resolvedDestination.Encryption;
        var encrypted = encryption is not null;
        var header = new MainHeader
        {
            DatabaseUuid = uuid,
            FormatMajor = StorageFormat.FormatMajor,
            FormatMinor = encrypted ? StorageFormat.EncryptedFormatMinor : StorageFormat.FormatMinor,
            FeatureFlags = (byte)(StorageFormat.FeatureFlagsWal | (encrypted ? StorageFormat.FeatureFlagsEncrypted : 0))
        };
        var layout = StorageLayout.For(header);
        byte[]? metadata = null;
        StorageCrypto? crypto = null;
        if (encryption is not null)
        {
            var headerBytes = StorageHeaderCodec.EncodeMainHeader(header);
            crypto = StorageCrypto.Create(uuid, headerBytes, encryption, out metadata);
        }

        var plainSnapshot = SnapshotCodec.Encode(snapshot, CatalogBytes(sourceRuntime));
        var storedSnapshot = crypto is null ? plainSnapshot : crypto.EncryptSnapshot(uuid, 1, snapshot.Version, plainSnapshot);
        var manifest = new ManifestSlot
        {
            SlotIndex = 0,
            Generation = 1,
            CheckpointLsn = snapshot.Version,
            SnapshotOffset = layout.DataOffset,
            SnapshotLength = storedSnapshot.Length,
            SnapshotCrc32 = Crc32.HashToUInt32(storedSnapshot)
        };
        WriteNewMainFile(io, fullDestination, header, layout, manifest, storedSnapshot, crypto, metadata);
        var staleWal = fullDestination + "-wal";
        if (io.FileExists(staleWal)) io.Delete(staleWal);
    }

    private static void ValidateSelfContainedFile(byte[] bytes, BraidOptions? options = null)
    {
        if (bytes.Length < StorageFormat.HeaderSize) throw new CorruptDatabaseException("Backup file is truncated.");
        var headerBytes = bytes.AsSpan(0, StorageFormat.HeaderSize);
        var header = StorageHeaderCodec.DecodeMainHeader(headerBytes);
        var layout = StorageLayout.For(header);
        if (bytes.Length < layout.DataOffset) throw new CorruptDatabaseException("Backup file is truncated.");
        StorageCrypto? crypto = null;
        if (header.IsEncrypted)
        {
            if (options?.Encryption is null)
                throw new BraidCryptoException("BRAID-CRYPTO-002", "The backup is encrypted; encryption options with a key or passphrase are required.");
            var metadataBytes = bytes.AsSpan(layout.CryptoMetadataOffset, StorageFormat.CryptoMetadataSize);
            crypto = StorageCrypto.Open(header.DatabaseUuid, headerBytes, metadataBytes, options.Encryption);
        }
        else if (options?.Encryption is not null)
        {
            throw new BraidCryptoException("BRAID-CRYPTO-003", "Encryption options were supplied for an unencrypted backup.");
        }

        var validSlots = new List<ManifestSlot>();
        for (var slotIndex = 0; slotIndex < 2; slotIndex++)
        {
            if (StorageHeaderCodec.TryDecodeManifest(bytes.AsSpan(layout.ManifestOffset + (slotIndex * StorageFormat.ManifestSlotSize), StorageFormat.ManifestSlotSize), slotIndex, out var slot, crypto) && slot is not null)
                validSlots.Add(slot);
        }

        if (validSlots.Count == 0) throw new CorruptDatabaseException("Backup file has no valid manifest.");
        var active = validSlots.OrderByDescending(slot => slot.Generation).ThenByDescending(slot => slot.SlotIndex).First();
        if (active.SnapshotOffset + active.SnapshotLength > bytes.Length) throw new CorruptDatabaseException("Backup snapshot range exceeds file length.");
        var storedSnapshot = bytes.AsSpan((int)active.SnapshotOffset, active.SnapshotLength);
        if (Crc32.HashToUInt32(storedSnapshot) != active.SnapshotCrc32) throw new CorruptDatabaseException("Backup snapshot checksum mismatch.");
        var snapshotBytes = crypto is null
            ? storedSnapshot.ToArray()
            : crypto.DecryptSnapshot(header.DatabaseUuid, (long)active.Generation, active.CheckpointLsn, storedSnapshot);
        var payload = SnapshotCodec.Decode(snapshotBytes);
        if (payload.CatalogBytes.Length > 0) ModelCatalog.FromBytes(payload.CatalogBytes);
        if (payload.CheckpointLsn != active.CheckpointLsn) throw new CorruptDatabaseException("Backup manifest/snapshot checkpoint mismatch.");
    }
}
