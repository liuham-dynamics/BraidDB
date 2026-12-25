namespace BraidDB.Tests.Infrastructure;

/// <summary>Creates an isolated temporary directory per test and removes it on dispose (best effort).</summary>
public sealed class TempDirectory : IDisposable
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "BraidDB.Tests");

    public TempDirectory(string prefix = "test")
    {
        Directory.CreateDirectory(Root);
        FullPath = Path.Combine(Root, $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(FullPath);
    }

    public string FullPath { get; }

    public string Combine(params string[] parts) => Path.Combine([FullPath, .. parts]);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(FullPath)) Directory.Delete(FullPath, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup; OS may still hold a handle briefly.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }
}
