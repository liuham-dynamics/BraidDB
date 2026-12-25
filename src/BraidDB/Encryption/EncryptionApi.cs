namespace BraidDB;

/// <summary>Key material returned by an <see cref="IBraidKeyProvider"/>.</summary>
public sealed class BraidKey
{
    /// <summary>Initializes a key descriptor with its key identifier, version, and raw material.</summary>
    /// <param name="keyId">Caller-defined key identifier.</param>
    /// <param name="version">Positive key version.</param>
    /// <param name="material">256-bit (32-byte) raw key material.</param>
    public BraidKey(string keyId, int version, ReadOnlyMemory<byte> material)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        KeyId = keyId;
        Version = version;
        Material = material;
    }

    /// <summary>Gets the key identifier.</summary>
    public string KeyId { get; }

    /// <summary>Gets the positive key version.</summary>
    public int Version { get; }

    /// <summary>Gets the raw key material; BraidDB requires exactly 32 bytes.</summary>
    public ReadOnlyMemory<byte> Material { get; }
}

/// <summary>Supplies a 256-bit key for an encrypted BraidDB database.</summary>
public interface IBraidKeyProvider
{
    /// <summary>Gets the key material for the requested identifier and version.</summary>
    /// <param name="keyId">Key identifier stored in the database metadata.</param>
    /// <param name="keyVersion">Key version stored in the database metadata.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The resolved key.</returns>
    BraidKey GetKey(string keyId, int keyVersion, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional at-rest encryption configuration for <see cref="BraidDatabase"/> and
/// <see cref="Paged.PagedGraphDatabase"/>. Supply exactly one of <see cref="Passphrase"/>,
/// <see cref="Key"/>, or <see cref="KeyProvider"/>.
/// </summary>
public sealed class BraidEncryptionOptions
{
    /// <summary>Gets the key identifier used for provider lookup and stored in metadata. Defaults to <c>"default"</c>.</summary>
    public string? KeyId { get; init; }

    /// <summary>Gets the positive key version. Defaults to 1.</summary>
    public int KeyVersion { get; init; } = 1;

    /// <summary>Gets a passphrase used to derive a key-encryption key with PBKDF2-HMAC-SHA256.</summary>
    public string? Passphrase { get; init; }

    /// <summary>Gets a raw 256-bit key-encryption key (32 bytes). The array is copied when the database is opened.</summary>
    public byte[]? Key { get; init; }

    /// <summary>Gets a key provider used to resolve 256-bit key material by key identifier and version.</summary>
    public IBraidKeyProvider? KeyProvider { get; init; }

    /// <summary>Gets the PBKDF2 iteration count used when creating a new passphrase-encrypted database. Defaults to 600,000.</summary>
    public int KdfIterations { get; init; } = 600_000;

    internal string EffectiveKeyId => string.IsNullOrEmpty(KeyId) ? "default" : KeyId;

    internal void Validate()
    {
        var sources = (Passphrase is not null ? 1 : 0) + (Key is not null ? 1 : 0) + (KeyProvider is not null ? 1 : 0);
        if (sources != 1)
            throw new BraidCryptoException("BRAID-CRYPTO-004", "Encryption options must supply exactly one of Passphrase, Key, or KeyProvider.");
        if (KeyVersion < 1)
            throw new BraidCryptoException("BRAID-CRYPTO-004", "Encryption KeyVersion must be at least 1.");
        if (!string.IsNullOrEmpty(KeyId) && (KeyId.Length > 64 || KeyId.Any(char.IsControl)))
            throw new BraidCryptoException("BRAID-CRYPTO-004", "Encryption KeyId must be 1-64 characters without control characters.");
        if (Passphrase is not null)
        {
            if (Passphrase.Length == 0)
                throw new BraidCryptoException("BRAID-CRYPTO-004", "Encryption Passphrase must not be empty.");
            if (KdfIterations < 10_000 || KdfIterations > 10_000_000)
                throw new BraidCryptoException("BRAID-CRYPTO-004", "KdfIterations must be between 10,000 and 10,000,000.");
        }

        if (Key is not null && Key.Length != 32)
            throw new BraidCryptoException("BRAID-CRYPTO-004", "Encryption Key must be exactly 32 bytes (AES-256).");
    }
}

/// <summary>Thrown when encryption configuration, key resolution, or authenticated decryption fails.</summary>
public class BraidCryptoException : BraidException
{
    /// <summary>Initializes a crypto exception with the default authentication error code.</summary>
    /// <param name="message">Actionable message that never contains key material or plaintext values.</param>
    public BraidCryptoException(string message)
        : base("BRAID-CRYPTO-001", message)
    {
    }

    /// <summary>Initializes a crypto exception with an explicit stable code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable message that never contains key material or plaintext values.</param>
    /// <param name="innerException">Optional inner exception.</param>
    public BraidCryptoException(string code, string message, Exception? innerException = null)
        : base(code, message, innerException)
    {
    }
}
