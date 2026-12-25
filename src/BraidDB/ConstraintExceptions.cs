namespace BraidDB;

/// <summary>Thrown when a node, relationship, label, or property violates a model or data-integrity constraint.</summary>
public class ConstraintViolationException : BraidException
{
    /// <summary>Initializes a constraint violation with the stable generic constraint code.</summary>
    /// <param name="message">Actionable description that does not include raw sensitive values.</param>
    public ConstraintViolationException(string message)
        : base("BRAID-CONSTRAINT-001", message)
    {
    }

    /// <summary>Initializes a constraint violation with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description that does not include raw sensitive values.</param>
    public ConstraintViolationException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>Thrown when a key, unique property, or unique constraint tuple is already used by another entity.</summary>
public sealed class UniqueConstraintViolationException : ConstraintViolationException
{
    /// <summary>Initializes a unique-constraint violation with the stable unique-violation code.</summary>
    /// <param name="message">Actionable description naming the type/property/constraint but not the raw value.</param>
    public UniqueConstraintViolationException(string message)
        : base("BRAID-CONSTRAINT-010", message)
    {
    }

    /// <summary>Initializes a unique-constraint violation with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description naming the type/property/constraint but not the raw value.</param>
    public UniqueConstraintViolationException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>Thrown when an update attempts to change an external key; delete and re-add is required.</summary>
public sealed class KeyMutationException : BraidException
{
    /// <summary>Initializes a key-mutation exception with the stable key-mutation code.</summary>
    /// <param name="message">Actionable description of the rejected key change.</param>
    public KeyMutationException(string message)
        : base("BRAID-CONSTRAINT-020", message)
    {
    }

    /// <summary>Initializes a key-mutation exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the rejected key change.</param>
    public KeyMutationException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>Thrown when a feature is recognized but not implemented in this version or mode.</summary>
public sealed class UnsupportedFeatureException : BraidException
{
    /// <summary>Initializes an unsupported-feature exception with the stable default code.</summary>
    /// <param name="message">Actionable description and supported alternative.</param>
    public UnsupportedFeatureException(string message)
        : base("BRAID-STOR-003", message)
    {
    }

    /// <summary>Initializes an unsupported-feature exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description and supported alternative.</param>
    public UnsupportedFeatureException(string code, string message)
        : base(code, message)
    {
    }
}
