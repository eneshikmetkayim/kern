using Xunit;

namespace SentinelDriver.Tests;

/// <summary>
/// Deterministic repository root resolver for source/XAML regression guards.
/// NEVER returns null or skips silently: fails loudly if the repository root or
/// SentinelDriver.App project directory cannot be located.
/// </summary>
internal static class TestRepositoryPath
{
    public static string ResolveRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string sln = Path.Combine(dir.FullName, "SentinelDriver.sln");
            string appDir = Path.Combine(dir.FullName, "src", "SentinelDriver.App");
            if (File.Exists(sln) && Directory.Exists(appDir))
                return dir.FullName;

            dir = dir.Parent;
        }

        Assert.Fail($"Unable to resolve repository root containing SentinelDriver.sln and src/SentinelDriver.App from '{AppContext.BaseDirectory}'.");
        throw new DirectoryNotFoundException("Repository root could not be resolved.");
    }

    public static string ResolveAppProjectDirectory()
    {
        string appDir = Path.Combine(ResolveRepositoryRoot(), "src", "SentinelDriver.App");
        Assert.True(Directory.Exists(appDir), $"Expected SentinelDriver.App directory missing: {appDir}");
        return appDir;
    }
}
