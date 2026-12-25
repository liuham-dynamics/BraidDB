using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BraidDB.Internal.Storage;

/// <summary>
/// Authenticated at-rest encryption support: AES-256-GCM envelope with a fresh per-file DEK wrapped by a
/// PBKDF2 passphrase-derived KEK or caller-supplied/provider key. Deterministic domain + unique-id nonces avoid reuse;
/// AAD binds database UUID and artifact identity. This type is internal; public options live in BraidDB.Encryption.
/// </summary>
internal sealed class StorageCrypto
{
    public const int KeySize = 32;
    public const int SaltSize = 16;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int MetadataSize = 256;
    public const int HeaderMacOffset = 96;
    public const int KeyIdOffset = 128;
    public const int MaxKeyIdBytes = 64;
    public const byte KdfPbkdf2Sha256 = 1;
    public const byte KdfExternalKey = 2;
    private const int MetadataPrefixSize = 36; // magic..salt; excludes wrap nonce/wrapped key/header MAC/keyId
    private const int WrappedKeySize = KeySize + TagSize;
    private const byte MetadataVersion = 1;
    private static readonly byte[] MetadataMagic = [(byte)'B', (byte)'R', (byte)'C', (byte)'E'];
    private static readonly byte[] DataKeyLabel = "BraidDB data key v1"u8.ToArray();
    private static readonly byte[] MacKeyLabel = "BraidDB mac key v1"u8.ToArray();
    private static readonly byte[] HeaderMacLabel = "BraidDB header mac v1"u8.ToArray();
    private static readonly byte[] ManifestMacLabel = "BraidDB manifest mac v1"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly byte[] _dataKey;
    private readonly byte[] _macKey;
    private readonly byte[] _kek;
    private readonly byte _kdf;
    private readonly int _iterations;
    private readonly byte[] _salt;

    private StorageCrypto(Guid databaseUuid, string keyId, int keyVersion, byte kdf, int iterations, byte[] salt, byte[] kek, byte[] dek)
    {
        DatabaseUuid = databaseUuid;
        KeyId = keyId;
        KeyVersion = keyVersion;
        _kdf = kdf;
        _iterations = iterations;
        _salt = salt;
        _kek = kek;
        _dataKey = HMACSHA256.HashData(dek, DataKeyLabel);
        _macKey = HMACSHA256.HashData(dek, MacKeyLabel);
    }

    public Guid DatabaseUuid { get; }
    public string KeyId { get; }
    public int KeyVersion { get; }

    public static StorageCrypto Create(Guid databaseUuid, ReadOnlySpan<byte> headerBytes, BraidEncryptionOptions options, out byte[] metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        options.Validate();
        var keyId = options.EffectiveKeyId;
        ValidateKeyId(keyId, out var keyIdBytes);
        byte kdf;
        var iterations = 0;
        var salt = new byte[SaltSize];
        byte[] kek;
        if (options.Passphrase is not null)
        {
            kdf = KdfPbkdf2Sha256;
            iterations = options.KdfIterations;
            RandomNumberGenerator.Fill(salt);
            kek = DerivePassphraseKek(options.Passphrase, salt, iterations);
        }
        else if (options.Key is not null)
        {
            kdf = KdfExternalKey;
            kek = options.Key.ToArray();
        }
        else
        {
            kdf = KdfExternalKey;
            kek = ResolveProviderKek(options, keyId, options.KeyVersion, cancellationToken);
        }

        try
        {
            var dek = new byte[KeySize];
            RandomNumberGenerator.Fill(dek);
            try
            {
                metadata = BuildMetadata(headerBytes, databaseUuid, keyId, keyIdBytes, options.KeyVersion, kdf, iterations, salt, kek, dek, out _);
                return new StorageCrypto(databaseUuid, keyId, options.KeyVersion, kdf, iterations, salt.ToArray(), kek.ToArray(), dek.ToArray());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public static StorageCrypto Open(Guid databaseUuid, ReadOnlySpan<byte> headerBytes, ReadOnlySpan<byte> metadataBytes, BraidEncryptionOptions? options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options is null)
            throw new BraidCryptoException("BRAID-CRYPTO-002", "The database is encrypted; encryption options with a key or passphrase are required.");
        options.Validate();
        var parsed = ParseMetadata(databaseUuid, metadataBytes);
        byte[] kek;
        if (parsed.Kdf == KdfPbkdf2Sha256)
        {
            if (options.Passphrase is null)
                throw new BraidCryptoException("BRAID-CRYPTO-004", "The database uses passphrase encryption; supply Passphrase in BraidEncryptionOptions.");
            kek = DerivePassphraseKek(options.Passphrase, parsed.Salt, parsed.Iterations);
        }
        else
        {
            if (options.Passphrase is not null)
                throw new BraidCryptoException("BRAID-CRYPTO-004", "The database uses external key encryption; supply Key or KeyProvider, not a passphrase.");
            if (options.Key is not null)
            {
                kek = options.Key.ToArray();
            }
            else if (options.KeyProvider is not null)
            {
                kek = ResolveProviderKek(options.KeyProvider, parsed.KeyId, parsed.KeyVersion, cancellationToken);
            }
            else
            {
                throw new BraidCryptoException("BRAID-CRYPTO-002", "The database is encrypted; encryption options with a key or passphrase are required.");
            }
        }

        try
        {
            var dek = new byte[KeySize];
            try
            {
                var aad = BuildWrapAad(headerBytes, metadataBytes[..MetadataPrefixSize], parsed.KeyIdBytes);
                using var aes = new AesGcm(kek, TagSize);
                try
                {
                    aes.Decrypt(parsed.WrapNonce, parsed.WrappedKey.AsSpan(0, KeySize), parsed.WrappedKey.AsSpan(KeySize, TagSize), dek, aad);
                }
                catch (CryptographicException ex)
                {
                    throw new BraidCryptoException("BRAID-CRYPTO-001", "Encryption key/passphrase is incorrect or encrypted metadata was tampered with.", ex);
                }

                var context = new StorageCrypto(databaseUuid, parsed.KeyId, parsed.KeyVersion, parsed.Kdf, parsed.Iterations, parsed.Salt, kek.ToArray(), dek.ToArray());
                var expectedMac = context.ComputeHeaderMac(headerBytes, metadataBytes[..HeaderMacOffset]);
                if (!CryptographicOperations.FixedTimeEquals(expectedMac, metadataBytes.Slice(HeaderMacOffset, 32)))
                    throw new BraidCryptoException("BRAID-CRYPTO-001", "Encryption header authentication failed; header or metadata was tampered with.");
                return context;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public StorageCrypto DeriveForNewFile(Guid newDatabaseUuid, ReadOnlySpan<byte> newHeaderBytes, out byte[] metadata)
    {
        ValidateKeyId(KeyId, out var keyIdBytes);
        var dek = new byte[KeySize];
        RandomNumberGenerator.Fill(dek);
        try
        {
            metadata = BuildMetadata(newHeaderBytes, newDatabaseUuid, KeyId, keyIdBytes, KeyVersion, _kdf, _iterations, _salt, _kek, dek, out var wrapNonce);
            _ = wrapNonce;
            return new StorageCrypto(newDatabaseUuid, KeyId, KeyVersion, _kdf, _iterations, _salt.ToArray(), _kek.ToArray(), dek.ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    public byte[] ComputeManifestMac(ReadOnlySpan<byte> data)
        => HMACSHA256.HashData(_macKey, Concat(ManifestMacLabel, data));

    public bool VerifyManifestMac(ReadOnlySpan<byte> data, ReadOnlySpan<byte> tag)
    {
        if (tag.Length != 32) return false;
        return CryptographicOperations.FixedTimeEquals(ComputeManifestMac(data), tag);
    }

    public byte[] EncryptSnapshot(Guid databaseUuid, long generation, long checkpointLsn, ReadOnlySpan<byte> plaintext)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        ArgumentOutOfRangeException.ThrowIfNegative(checkpointLsn);
        Span<byte> extra = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(extra, checkpointLsn);
        return EncryptBlob(1, databaseUuid, (ulong)generation, plaintext, extra);
    }

    public byte[] DecryptSnapshot(Guid databaseUuid, long generation, long checkpointLsn, ReadOnlySpan<byte> ciphertext)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        ArgumentOutOfRangeException.ThrowIfNegative(checkpointLsn);
        Span<byte> extra = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(extra, checkpointLsn);
        return DecryptBlob(1, databaseUuid, (ulong)generation, ciphertext, extra);
    }

    public byte[] EncryptV1WalFrame(Guid databaseUuid, long lsn, long prevLsn, ReadOnlySpan<byte> plaintext)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lsn);
        ArgumentOutOfRangeException.ThrowIfNegative(prevLsn);
        Span<byte> extra = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(extra, prevLsn);
        return EncryptBlob(2, databaseUuid, (ulong)lsn, plaintext, extra);
    }

    public byte[] DecryptV1WalFrame(Guid databaseUuid, long lsn, long prevLsn, ReadOnlySpan<byte> ciphertext)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lsn);
        ArgumentOutOfRangeException.ThrowIfNegative(prevLsn);
        Span<byte> extra = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(extra, prevLsn);
        return DecryptBlob(2, databaseUuid, (ulong)lsn, ciphertext, extra);
    }

    public byte[] EncryptPagedPage(long pageId, ReadOnlySpan<byte> plaintextPage)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageId);
        const int pageSize = 4096;
        const int headerSize = 32;
        if (plaintextPage.Length != pageSize) throw new ArgumentException("Paged page must be 4096 bytes.", nameof(plaintextPage));
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(plaintextPage.Slice(16, 4));
        if (payloadLength < 0 || payloadLength > pageSize - headerSize)
            throw new CorruptDatabaseException($"Paged page {pageId} has invalid payload length {payloadLength}.");
        if (headerSize + payloadLength + TagSize > pageSize)
            throw new InvalidOperationException("Paged page payload exceeds encrypted page capacity.");
        var header = plaintextPage[..headerSize];
        var cipher = EncryptBlob(3, DatabaseUuid, (ulong)pageId, plaintextPage.Slice(headerSize, payloadLength), header);
        var output = new byte[pageSize];
        header.CopyTo(output);
        cipher.CopyTo(output.AsSpan(headerSize));
        return output;
    }

    public byte[] DecryptPagedPage(long pageId, ReadOnlySpan<byte> encryptedPage)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageId);
        const int pageSize = 4096;
        const int headerSize = 32;
        if (encryptedPage.Length != pageSize) throw new CorruptDatabaseException($"Encrypted paged page {pageId} length is invalid.");
        var header = encryptedPage[..headerSize];
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(16, 4));
        if (payloadLength < 0 || payloadLength > pageSize - headerSize - TagSize)
            throw new CorruptDatabaseException($"Encrypted paged page {pageId} has invalid payload length {payloadLength}.");
        var plain = DecryptBlob(3, DatabaseUuid, (ulong)pageId, encryptedPage.Slice(headerSize, payloadLength + TagSize), header);
        var page = new byte[pageSize];
        header.CopyTo(page);
        plain.CopyTo(page.AsSpan(headerSize));
        return page;
    }

    public byte[] EncryptPagedWalPayload(Guid databaseUuid, long lsn, long prevLsn, ReadOnlySpan<byte> plaintext)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lsn);
        ArgumentOutOfRangeException.ThrowIfNegative(prevLsn);
        Span<byte> extra = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(extra, prevLsn);
        return EncryptBlob(4, databaseUuid, (ulong)lsn, plaintext, extra);
    }

    public byte[] DecryptPagedWalPayload(Guid databaseUuid, long lsn, long prevLsn, ReadOnlySpan<byte> ciphertext)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lsn);
        ArgumentOutOfRangeException.ThrowIfNegative(prevLsn);
        Span<byte> extra = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(extra, prevLsn);
        return DecryptBlob(4, databaseUuid, (ulong)lsn, ciphertext, extra);
    }

    private byte[] ComputeHeaderMac(ReadOnlySpan<byte> headerBytes, ReadOnlySpan<byte> metadataPrefix)
    {
        var input = new byte[HeaderMacLabel.Length + headerBytes.Length + metadataPrefix.Length];
        HeaderMacLabel.CopyTo(input, 0);
        headerBytes.CopyTo(input.AsSpan(HeaderMacLabel.Length));
        metadataPrefix.CopyTo(input.AsSpan(HeaderMacLabel.Length + headerBytes.Length));
        return HMACSHA256.HashData(_macKey, input);
    }

    private byte[] EncryptBlob(byte domain, Guid databaseUuid, ulong id, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> extraAad)
    {
        if (id == 0) throw new ArgumentOutOfRangeException(nameof(id), "Encryption unique identifier must be positive.");
        var nonce = BuildNonce(domain, id);
        var aad = BuildAad(domain, databaseUuid, id, extraAad);
        var output = new byte[plaintext.Length + TagSize];
        using var aes = new AesGcm(_dataKey, TagSize);
        aes.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length, TagSize), aad);
        return output;
    }

    private byte[] DecryptBlob(byte domain, Guid databaseUuid, ulong id, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> extraAad)
    {
        if (id == 0) throw new ArgumentOutOfRangeException(nameof(id), "Encryption unique identifier must be positive.");
        if (ciphertext.Length < TagSize)
            throw new BraidCryptoException("BRAID-CRYPTO-001", "Encrypted payload is truncated or was tampered with.");
        var nonce = BuildNonce(domain, id);
        var aad = BuildAad(domain, databaseUuid, id, extraAad);
        var plainLength = ciphertext.Length - TagSize;
        var plain = new byte[plainLength];
        using var aes = new AesGcm(_dataKey, TagSize);
        try
        {
            aes.Decrypt(nonce, ciphertext[..plainLength], ciphertext.Slice(plainLength, TagSize), plain, aad);
            return plain;
        }
        catch (CryptographicException ex)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new BraidCryptoException("BRAID-CRYPTO-001", "Encrypted payload authentication failed (wrong key or tampered data).", ex);
        }
    }

    private static byte[] BuildNonce(byte domain, ulong id)
    {
        var nonce = new byte[NonceSize];
        nonce[0] = domain;
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4, 8), id);
        return nonce;
    }

    private static byte[] BuildAad(byte domain, Guid databaseUuid, ulong id, ReadOnlySpan<byte> extra)
    {
        var aad = new byte[1 + 16 + 8 + extra.Length];
        aad[0] = domain;
        databaseUuid.TryWriteBytes(aad.AsSpan(1, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(aad.AsSpan(17, 8), id);
        extra.CopyTo(aad.AsSpan(25));
        return aad;
    }

    private static byte[] BuildMetadata(
        ReadOnlySpan<byte> headerBytes,
        Guid databaseUuid,
        string keyId,
        ReadOnlySpan<byte> keyIdBytes,
        int keyVersion,
        byte kdf,
        int iterations,
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> kek,
        ReadOnlySpan<byte> dek,
        out byte[] wrapNonce)
    {
        _ = databaseUuid;
        var metadata = new byte[MetadataSize];
        MetadataMagic.CopyTo(metadata, 0);
        metadata[4] = MetadataVersion;
        metadata[5] = kdf;
        BinaryPrimitives.WriteInt32LittleEndian(metadata.AsSpan(8, 4), keyVersion);
        BinaryPrimitives.WriteInt32LittleEndian(metadata.AsSpan(12, 4), iterations);
        BinaryPrimitives.WriteUInt16LittleEndian(metadata.AsSpan(16, 2), checked((ushort)keyIdBytes.Length));
        salt.CopyTo(metadata.AsSpan(20, SaltSize));
        wrapNonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(wrapNonce);
        wrapNonce.CopyTo(metadata, 36);
        keyIdBytes.CopyTo(metadata.AsSpan(KeyIdOffset));
        var aad = BuildWrapAad(headerBytes, metadata.AsSpan(0, MetadataPrefixSize), keyIdBytes);
        using (var aes = new AesGcm(kek, TagSize))
        {
            aes.Encrypt(wrapNonce, dek, metadata.AsSpan(48, KeySize), metadata.AsSpan(48 + KeySize, TagSize), aad);
        }

        var context = new StorageCrypto(Guid.Empty, keyId, keyVersion, kdf, iterations, salt.ToArray(), kek.ToArray(), dek.ToArray());
        var headerMac = context.ComputeHeaderMac(headerBytes, metadata.AsSpan(0, HeaderMacOffset));
        headerMac.CopyTo(metadata, HeaderMacOffset);
        return metadata;
    }

    private static ParsedMetadata ParseMetadata(Guid databaseUuid, ReadOnlySpan<byte> bytes)
    {
        _ = databaseUuid;
        if (bytes.Length != MetadataSize) throw MalformedMetadata();
        if (!bytes[..4].SequenceEqual(MetadataMagic) || bytes[4] != MetadataVersion) throw MalformedMetadata();
        var kdf = bytes[5];
        if (kdf != KdfPbkdf2Sha256 && kdf != KdfExternalKey) throw MalformedMetadata();
        if (bytes[6] != 0 || bytes[7] != 0 || bytes[18] != 0 || bytes[19] != 0) throw MalformedMetadata();
        var keyVersion = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(8, 4));
        var iterations = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(12, 4));
        if (keyVersion < 1) throw MalformedMetadata();
        var keyIdLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(16, 2));
        if (keyIdLength == 0 || keyIdLength > MaxKeyIdBytes) throw MalformedMetadata();
        var salt = bytes.Slice(20, SaltSize).ToArray();
        if (kdf == KdfPbkdf2Sha256)
        {
            if (iterations < 10_000 || iterations > 10_000_000) throw MalformedMetadata();
        }
        else
        {
            if (iterations != 0) throw MalformedMetadata();
        }

        string keyId;
        try { keyId = StrictUtf8.GetString(bytes.Slice(KeyIdOffset, keyIdLength)); }
        catch (DecoderFallbackException) { throw MalformedMetadata(); }
        if (string.IsNullOrWhiteSpace(keyId) || keyId.Any(char.IsControl)) throw MalformedMetadata();
        for (var i = KeyIdOffset + keyIdLength; i < KeyIdOffset + MaxKeyIdBytes; i++)
        {
            if (bytes[i] != 0) throw MalformedMetadata();
        }

        for (var i = 192; i < MetadataSize; i++)
        {
            if (bytes[i] != 0) throw MalformedMetadata();
        }

        var keyIdBytes = bytes.Slice(KeyIdOffset, keyIdLength).ToArray();
        return new ParsedMetadata
        {
            Kdf = kdf,
            KeyVersion = keyVersion,
            Iterations = iterations,
            KeyId = keyId,
            KeyIdBytes = keyIdBytes,
            Salt = salt,
            WrapNonce = bytes.Slice(36, NonceSize).ToArray(),
            WrappedKey = bytes.Slice(48, WrappedKeySize).ToArray()
        };
    }

    private static byte[] BuildWrapAad(ReadOnlySpan<byte> headerBytes, ReadOnlySpan<byte> metadataPrefix, ReadOnlySpan<byte> keyIdBytes)
    {
        var aad = new byte[headerBytes.Length + metadataPrefix.Length + keyIdBytes.Length];
        headerBytes.CopyTo(aad);
        metadataPrefix.CopyTo(aad.AsSpan(headerBytes.Length));
        keyIdBytes.CopyTo(aad.AsSpan(headerBytes.Length + metadataPrefix.Length));
        return aad;
    }

    private static byte[] DerivePassphraseKek(string passphrase, ReadOnlySpan<byte> salt, int iterations)
    {
        var passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(passphraseBytes, salt, iterations, HashAlgorithmName.SHA256, KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
        }
    }

    private static byte[] ResolveProviderKek(BraidEncryptionOptions options, string keyId, int keyVersion, CancellationToken cancellationToken)
        => ResolveProviderKek(options.KeyProvider!, keyId, keyVersion, cancellationToken);

    private static byte[] ResolveProviderKek(IBraidKeyProvider provider, string keyId, int keyVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = provider.GetKey(keyId, keyVersion, cancellationToken)
            ?? throw new BraidCryptoException("BRAID-CRYPTO-004", "Key provider returned no key.");
        if (!string.Equals(key.KeyId, keyId, StringComparison.Ordinal) || key.Version != keyVersion)
            throw new BraidCryptoException("BRAID-CRYPTO-004", "Key provider returned a key for a different key ID/version.");
        if (key.Material.Length != KeySize)
            throw new BraidCryptoException("BRAID-CRYPTO-004", "Key provider must return exactly 32 bytes (AES-256).");
        return key.Material.Span.ToArray();
    }

    private static void ValidateKeyId(string keyId, out byte[] keyIdBytes)
    {
        if (string.IsNullOrWhiteSpace(keyId) || keyId.Length > MaxKeyIdBytes || keyId.Any(char.IsControl))
            throw new BraidCryptoException("BRAID-CRYPTO-004", "Encryption KeyId must be 1-64 characters without control characters.");
        keyIdBytes = StrictUtf8.GetBytes(keyId);
        if (keyIdBytes.Length > MaxKeyIdBytes)
            throw new BraidCryptoException("BRAID-CRYPTO-004", "Encryption KeyId exceeds 64 UTF-8 bytes.");
    }

    private static byte[] Concat(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> data)
    {
        var buffer = new byte[prefix.Length + data.Length];
        prefix.CopyTo(buffer);
        data.CopyTo(buffer.AsSpan(prefix.Length));
        return buffer;
    }

    private static BraidCryptoException MalformedMetadata()
        => new("BRAID-CRYPTO-001", "Encrypted metadata is invalid, truncated, or was tampered with.");

    private sealed class ParsedMetadata
    {
        public required byte Kdf { get; init; }
        public required int KeyVersion { get; init; }
        public required int Iterations { get; init; }
        public required string KeyId { get; init; }
        public required byte[] KeyIdBytes { get; init; }
        public required byte[] Salt { get; init; }
        public required byte[] WrapNonce { get; init; }
        public required byte[] WrappedKey { get; init; }
    }
}
