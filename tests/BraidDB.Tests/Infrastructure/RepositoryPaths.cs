namespace BraidDB.Tests.Infrastructure;

/// <summary>Finds repository-level assets (fixtures, docs) relative to the test output directory.</summary>
public static class RepositoryPaths
{
    public static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "BraidDB.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root (BraidDB.slnx) from the test output directory.");
    }

    public static string LegacyFixturesDirectory => Path.Combine(FindRoot(), "fixtures", "legacy-sliccdb");
}
