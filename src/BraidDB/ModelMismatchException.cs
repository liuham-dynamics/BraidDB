using System.Collections.ObjectModel;

namespace BraidDB;

/// <summary>
/// Thrown when a compiled graph model is incompatible with the model catalog stored in a database. The database
/// is left unchanged; differences describe the incompatible changes without exposing stored property values.
/// </summary>
public sealed class ModelMismatchException : BraidException
{
    private readonly IReadOnlyList<string> _differences;

    /// <summary>Initializes a model-mismatch exception with the stable generic model-mismatch code.</summary>
    /// <param name="message">Actionable description of the incompatibility.</param>
    public ModelMismatchException(string message)
        : this("BRAID-MODEL-030", message, null)
    {
    }

    /// <summary>Initializes a model-mismatch exception with an explicit code and optional difference details.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the incompatibility.</param>
    /// <param name="differences">Human-readable list of incompatible changes, or null when none are itemised.</param>
    public ModelMismatchException(string code, string message, IReadOnlyList<string>? differences = null)
        : base(code, message)
    {
        _differences = differences is null || differences.Count == 0
            ? ReadOnlyCollection<string>.Empty
            : new ReadOnlyCollection<string>(differences.ToArray());
    }

    /// <summary>Gets the read-only list of incompatible model changes, or an empty list.</summary>
    public IReadOnlyList<string> Differences => _differences;
}
