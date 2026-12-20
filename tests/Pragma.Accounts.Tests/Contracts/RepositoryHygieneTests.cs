using System.Text.RegularExpressions;
using Pragma.Accounts.Tests.TestSupport;

namespace Pragma.Accounts.Tests.Contracts;

/// <summary>Build and supply chain rules that live in files: pinned images, CI workflows and no AWS or deployment leftovers.</summary>
public sealed partial class RepositoryHygieneTests
{
    private static string Read(params string[] path) => File.ReadAllText(RepoPaths.Combine(path));

    [Fact]
    public void Dockerfile_PinsEveryImageToAPatchVersionAndADigest()
    {
        var images = FromLine().Matches(Read("Dockerfile")).Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(2, images.Count);
        Assert.All(images, image =>
        {
            Assert.DoesNotContain(":latest", image, StringComparison.Ordinal);
            Assert.Matches(@":\d+\.\d+\.\d+(-[a-z-]+)?@sha256:[0-9a-f]{64}$", image);
        });
    }

    [Fact]
    public void Dockerfile_RunsAsNonRoot_AndCopiesTheAnalyzerConfiguration()
    {
        var dockerfile = Read("Dockerfile");

        Assert.Contains("USER $APP_UID", dockerfile, StringComparison.Ordinal);
        Assert.Contains("BannedSymbols.txt", dockerfile, StringComparison.Ordinal);
        Assert.Contains("CodeMetricsConfig.txt", dockerfile, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData(".github/workflows/conventions.yml")]
    [InlineData(".github/workflows/load-test.yml")]
    [InlineData(".github/workflows/codeql.yml")]
    [InlineData(".github/workflows/security-weekly.yml")]
    [InlineData(".github/dependabot.yml")]
    [InlineData("scripts/check-conventions.sh")]
    [InlineData("scripts/check-domain-coverage.py")]
    public void CiAndProcessFiles_Exist(string relativePath) =>
        Assert.True(File.Exists(RepoPaths.Combine(relativePath.Split('/'))), $"{relativePath} is missing");

    [Fact]
    public void CiWorkflow_RunsFormatBuildTestsAndTheCoverageGates()
    {
        var ci = Read(".github", "workflows", "ci.yml");

        Assert.Contains("dotnet format", ci, StringComparison.Ordinal);
        Assert.Contains("--coverlet", ci, StringComparison.Ordinal);
        Assert.Contains("check-domain-coverage.py", ci, StringComparison.Ordinal);
        Assert.Contains("stryker", ci, StringComparison.Ordinal);
        Assert.Contains("gitleaks", ci, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadTest_DeclaresLatencyErrorAndThroughputThresholds()
    {
        var script = Read("tests", "load", "accounts.js");

        Assert.Contains("p(95)", script, StringComparison.Ordinal);
        Assert.Contains("p(99)", script, StringComparison.Ordinal);
        Assert.Contains("http_req_failed", script, StringComparison.Ordinal);
        Assert.Contains("http_reqs", script, StringComparison.Ordinal);
    }

    [Fact]
    public void CoverageThresholdIsNinetyPercent_ForTheWholeSolution()
    {
        var config = Read("tests", "Pragma.Accounts.Tests", "testconfig.json");

        Assert.Matches("\"Threshold\":\\s*90", config);
    }

    [Fact]
    public void Dependabot_WatchesNuGetDockerAndGitHubActions()
    {
        var dependabot = Read(".github", "dependabot.yml");

        Assert.Contains("package-ecosystem: nuget", dependabot, StringComparison.Ordinal);
        Assert.Contains("package-ecosystem: docker", dependabot, StringComparison.Ordinal);
        Assert.Contains("package-ecosystem: github-actions", dependabot, StringComparison.Ordinal);
    }

    [Fact]
    public void Packages_AreCentrallyManaged_AndHaveNoAwsDependency()
    {
        var packages = Read("Directory.Packages.props");

        Assert.Contains("ManagePackageVersionsCentrally", packages, StringComparison.Ordinal);
        Assert.DoesNotContain("AWSSDK", packages, StringComparison.Ordinal);
        Assert.Contains("Azure.Messaging.ServiceBus", packages, StringComparison.Ordinal);
    }

    [Fact]
    public void Repository_CarriesNoDeploymentArtifacts()
    {
        var forbidden = new[] { "*.bicep", "*.tf", "azure.yaml", "Chart.yaml", "kustomization.yaml" };
        var found = forbidden.SelectMany(pattern => Directory.EnumerateFiles(RepoPaths.Root, pattern, SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(found);
    }

    [GeneratedRegex(@"^FROM (\S+)", RegexOptions.Multiline, 1000)]
    private static partial Regex FromLine();
}
