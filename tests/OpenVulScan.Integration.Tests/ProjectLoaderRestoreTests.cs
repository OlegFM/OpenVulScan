using System.Text.Json.Nodes;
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

    /// <summary>
    /// The design-time build replays the restore log of <c>project.assets.json</c> and MSBuildWorkspace reports every
    /// replayed message as a Failure. NuGet audit warnings (here a vulnerable package, the case of a package kept out of
    /// the output with <c>ExcludeAssets="all"</c>) do not stop the project from loading.
    /// </summary>
    [Fact]
    public async Task ReplayedRestoreWarningsAreNotLoadFailures()
    {
        await ProjectRestore.RunAsync(_root, ProjectPath);
        AddRestoreLog(ProjectPath, Warning("NU1903", VulnerablePackage), Warning("NU1900", AuditSourceDown));

        Assert.DoesNotContain(await LoadFailsAsync(), f => f.Code is "V051" or "V052");
    }

    /// <summary>A referenced project's restore warning (NU1510 mentions a PackageReference) is not a missing reference.</summary>
    [Fact]
    public async Task ReferencedProjectRestoreWarningIsNotAMissingReference()
    {
        var app = Path.Combine(_root, "App", "App.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(app)!);
        await File.WriteAllTextAsync(app, LibProject.Replace(
            "</Project>", "  <ItemGroup>\n    <ProjectReference Include=\"..\\Lib\\Lib.csproj\" />\n  </ItemGroup>\n</Project>",
            StringComparison.Ordinal));
        await ProjectRestore.RunAsync(_root, app);
        AddRestoreLog(ProjectPath, Warning("NU1510", NotPruned));

        var loaded = await new ProjectLoader().LoadProjectAsync(app, CancellationToken.None);

        Assert.DoesNotContain(FailDetector.Detect(loaded), f => f.Code is "V051" or "V052");
    }

    /// <summary>A restore error (the package was not found) still means the project did not load completely.</summary>
    [Fact]
    public async Task ReplayedRestoreErrorStaysALoadFailure()
    {
        await ProjectRestore.RunAsync(_root, ProjectPath);
        AddRestoreLog(ProjectPath, Entry("NU1101", "Error", PackageNotFound));

        Assert.Contains(await LoadFailsAsync(), f => f.Code is "V051" or "V052" && f.Message.EndsWith(PackageNotFound, StringComparison.Ordinal));
    }

    /// <summary>
    /// <c>obj/</c> is writable by whoever edits the tree: a restore-log warning that is only part of a failure's text
    /// (here a planted fragment of the NU1101 error) must not turn that failure into a warning.
    /// </summary>
    [Fact]
    public async Task RestoreWarningThatIsOnlyPartOfAFailureDoesNotHideIt()
    {
        await ProjectRestore.RunAsync(_root, ProjectPath);
        AddRestoreLog(ProjectPath, Entry("NU1101", "Error", PackageNotFound), Warning("NU1903", "Unable to find package Ovs.Missing."));

        Assert.Contains(await LoadFailsAsync(), f => f.Code is "V051" or "V052" && f.Message.EndsWith(PackageNotFound, StringComparison.Ordinal));
    }

    /// <summary>A planted warning equal to the end of a failure's text (after the error's own colon) does not hide it.</summary>
    [Fact]
    public async Task RestoreWarningMatchingOnlyTheEndOfAFailureDoesNotHideIt()
    {
        await ProjectRestore.RunAsync(_root, ProjectPath);
        AddRestoreLog(ProjectPath, Entry("NU1101", "Error", PackageNotFound), Warning("NU1903", "offline"));

        Assert.Contains(await LoadFailsAsync(), f => f.Code is "V051" or "V052" && f.Message.EndsWith(PackageNotFound, StringComparison.Ordinal));
    }

    private const string VulnerablePackage =
        "Package 'Ovs.Fake' 1.0.4 has a known high severity vulnerability, https://github.com/advisories/GHSA-0000-0000-0000";

    private const string AuditSourceDown =
        "Error occurred while getting package vulnerability data: Unable to load the service index for source https://feed.invalid/index.json.";

    private const string NotPruned =
        "PackageReference System.Text.Json will not be pruned. This package is automatically available and does not need to be referenced explicitly. Remove the PackageReference item.";

    private const string PackageNotFound = "Unable to find package Ovs.Missing. No packages exist with this id in source(s): offline";

    private static JsonObject Warning(string code, string message) => Entry(code, "Warning", message);

    private static JsonObject Entry(string code, string level, string message) =>
        new() { ["code"] = code, ["level"] = level, ["warningLevel"] = 1, ["message"] = message };

    /// <summary>Writes the entries into the <c>logs</c> of the project's <c>obj/project.assets.json</c>, as NuGet does.</summary>
    private static void AddRestoreLog(string projectPath, params JsonObject[] entries)
    {
        var assets = Path.Combine(Path.GetDirectoryName(projectPath)!, "obj", "project.assets.json");
        var document = JsonNode.Parse(File.ReadAllText(assets))!.AsObject();
        document["logs"] = new JsonArray(entries);
        File.WriteAllText(assets, document.ToJsonString());
    }

    private async Task<IReadOnlyList<AnalysisFail>> LoadFailsAsync() =>
        FailDetector.Detect(await new ProjectLoader().LoadProjectAsync(ProjectPath, CancellationToken.None).ConfigureAwait(false));
}
