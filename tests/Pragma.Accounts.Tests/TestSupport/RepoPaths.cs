namespace Pragma.Accounts.Tests.TestSupport;

/// <summary>Locates the repository root (the folder with the solution file) so tests can read committed docs and contracts.</summary>
internal static class RepoPaths
{
    private static readonly Lazy<string> RootPath = new(FindRoot);

    public static string Root => RootPath.Value;

    public static string Combine(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>True when UPDATE_CONTRACTS=1: contract tests rewrite the committed file instead of failing.</summary>
    public static bool UpdateContracts => Environment.GetEnvironmentVariable("UPDATE_CONTRACTS") == "1";

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && directory.GetFiles("*.slnx").Length == 0)
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root (*.slnx) not found");
    }
}
