using Xunit;

namespace OpenVulScan.Tests;

/// <summary>
/// Ruling R64: a design-time build skips package resolution when <c>project.assets.json</c> is missing, so the loader
/// reports every unrestored SDK-style project itself (V051 naming NETSDK1004), standard and artifacts output layout.
/// </summary>
[Collection(MsBuildCollection.Name)]
public sealed class ProjectLoaderRestoreTests : IDisposable
{
    private const string LibProject =
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n"
        + "  </PropertyGroup>\n</Project>\n";

    private const string ArtifactsProps =
        "<Project>\n  <PropertyGroup>\n    <UseArtifactsOutput>true</UseArtifactsOutput>\n  </PropertyGroup>\n</Project>\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ovs-restore-" + Guid.NewGuid().ToString("N"));

    public ProjectLoaderRestoreTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Lib"));
        File.WriteAllText(Path.Combine(_root, "Lib", "Lib.csproj"), LibProject);
        File.WriteAllText(Path.Combine(_root, "Lib", "C.cs"), "namespace Lib;\n\npublic class C\n{\n}\n");
    }

    private string ProjectPath => Path.Combine(_root, "Lib", "Lib.csproj");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task UnrestoredSdkProjectReportsNetsdk1004()
    {
        var fail = Assert.Single(await LoadFailsAsync(), f => f.Code == "V051");

        Assert.Equal($"NETSDK1004: project.assets.json not found for {ProjectPath}; run 'dotnet restore'", fail.Message);
        Assert.Equal(ProjectPath, fail.FilePath);
    }

    [Fact]
    public async Task RestoredProjectHasNoV051()
    {
        await ProjectRestore.RunAsync(_root, ProjectPath);

        Assert.DoesNotContain(await LoadFailsAsync(), f => f.Code == "V051");
    }

    [Fact]
    public async Task UnrestoredArtifactsLayoutProjectReportsNetsdk1004()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "Directory.Build.props"), ArtifactsProps);

        Assert.Single(await LoadFailsAsync(), f => f.Code == "V051" && f.Message.StartsWith("NETSDK1004", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestoredArtifactsLayoutProjectHasNoV051()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "Directory.Build.props"), ArtifactsProps);
        await ProjectRestore.RunAsync(_root, ProjectPath);
        Assert.True(File.Exists(Path.Combine(_root, "artifacts", "obj", "Lib", "project.assets.json")));

        Assert.DoesNotContain(await LoadFailsAsync(), f => f.Code == "V051");
    }

    private async Task<IReadOnlyList<AnalysisFail>> LoadFailsAsync() =>
        FailDetector.Detect(await new ProjectLoader().LoadProjectAsync(ProjectPath, CancellationToken.None).ConfigureAwait(false));
}
