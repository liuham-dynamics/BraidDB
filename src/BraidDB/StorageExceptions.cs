namespace BraidDB;

/// <summary>Thrown when a database file is corrupt, truncated, or fails integrity validation. Never silently replaced with an empty database.</summary>
public sealed class CorruptDatabaseException : BraidException
{
    /// <summary>Initializes a corrupt-database exception with the stable storage error code.</summary>
    /// <param name="message">Actionable description of the failed integrity check.</param>
    public CorruptDatabaseException(string message)
        : base("BRAID-STOR-001", message)
    {
    }

    /// <summary>Initializes a corrupt-database exception with an explicit code and inner exception.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the failed integrity check.</param>
    /// <param name="innerException">Optional inner exception.</param>
    public CorruptDatabaseException(string code, string message, Exception? innerException = null)
        : base(code, message, innerException)
    {
    }
}

/// <summary>Thrown when a database file has a newer format major/minor version or unsupported feature combination.</summary>
public sealed class UnsupportedFormatException : BraidException
{
    /// <summary>Initializes an unsupported-format exception with the stable format error code.</summary>
    /// <param name="message">Actionable description of the unsupported format version/feature.</param>
    public UnsupportedFormatException(string message)
        : base("BRAID-STOR-002", message)
    {
    }

    /// <summary>Initializes an unsupported-format exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the unsupported format version/feature.</param>
    public UnsupportedFormatException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>Thrown when a database is already opened or write-locked by another owner/process.</summary>
public sealed class DatabaseInUseException : BraidException
{
    /// <summary>Initializes a database-in-use exception with the stable lock error code.</summary>
    /// <param name="message">Actionable description of the lock conflict.</param>
    public DatabaseInUseException(string message)
        : base("BRAID-IO-001", message)
    {
    }

    /// <summary>Initializes a database-in-use exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the lock conflict.</param>
    public DatabaseInUseException(string code, string message)
        : base(code, message)
    {
    }

    /// <summary>Initializes a database-in-use exception with an inner exception.</summary>
    /// <param name="message">Actionable description of the lock conflict.</param>
    /// <param name="innerException">Optional underlying exception.</param>
    public DatabaseInUseException(string message, Exception? innerException)
        : base("BRAID-IO-001", message, innerException)
    {
    }
}

/// <summary>Thrown when a durability/IO operation fails or the storage engine is in a failed state.</summary>
public sealed class DurabilityException : BraidException
{
    /// <summary>Initializes a durability exception with the stable durability error code.</summary>
    /// <param name="message">Actionable description of the durability/IO failure.</param>
    public DurabilityException(string message)
        : base("BRAID-STOR-004", message)
    {
    }

    /// <summary>Initializes a durability exception with an explicit code and inner exception.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the durability/IO failure.</param>
    /// <param name="innerException">Optional inner exception.</param>
    public DurabilityException(string code, string message, Exception? innerException = null)
        : base(code, message, innerException)
    {
    }
}

/// <summary>Thrown when a writer waits longer than the configured busy timeout for a storage resource.</summary>
public sealed class DatabaseBusyException : BraidException
{
    /// <summary>Initializes a database-busy exception with the stable busy error code.</summary>
    /// <param name="message">Actionable description of the timeout.</param>
    public DatabaseBusyException(string message)
        : base("BRAID-IO-002", message)
    {
    }

    /// <summary>Initializes a database-busy exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the timeout.</param>
    public DatabaseBusyException(string code, string message)
        : base(code, message)
    {
    }
}
