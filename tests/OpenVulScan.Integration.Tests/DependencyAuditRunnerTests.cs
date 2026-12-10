using System.Text.Json.Nodes;
using Xunit;

namespace OpenVulScan.Tests;

/// <summary>
/// <see cref="AnalysisRequest.DependencyAudit"/> (bead ovs-aqr): off builds nothing, report lists an incomplete check,
/// required turns it into V055. A restored project with a NU1900 entry written into its restore log.
/// </summary>
[Collection(MsBuildCollection.Name)]
public sealed class DependencyAuditRunnerTests : IDisposable
{
    private const string AuditSourceDown =
        "Error occurred while getting package vulnerability data: Unable to load the service index for source https://feed.invalid/index.json.";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ovs-audit-run-" + Guid.NewGuid().ToString("N"));

    public DependencyAuditRunnerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Lib"));
        File.WriteAllText(
            ProjectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
        File.WriteAllText(Path.Combine(_root, "Lib", "C.cs"), "namespace Lib;\n\npublic class C\n{\n}\n");
    }

    private string ProjectPath => Path.Combine(_root, "Lib", "Lib.csproj");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ReportModeListsAGapWithoutFails()
    {
        var result = await RunAsync(DependencyAuditMode.Report);

        Assert.Equal(new DependencyAuditGap(ProjectPath, AuditSourceDown), Assert.Single(result.Dependencies.Gaps));
        Assert.DoesNotContain(result.Fails, f => f.Code is "V051" or "V052" or "V055");
    }

    [Fact]
    public async Task RequiredModeTurnsAGapIntoV055()
    {
        var result = await RunAsync(DependencyAuditMode.Required);

        var fail = Assert.Single(result.Fails, f => f.Code == "V055");
        Assert.Equal($"Dependency vulnerability check did not run for '{ProjectPath}': {AuditSourceDown}", fail.Message);
        Assert.Equal(ProjectPath, fail.FilePath);
        Assert.Empty(result.Dependencies.Gaps);
    }

    [Fact]
    public async Task OffModeReportsNothing()
    {
        var result = await RunAsync(DependencyAuditMode.Off);

        Assert.Same(DependencyAuditReport.Empty, result.Dependencies);
        Assert.DoesNotContain(result.Fails, f => f.Code == "V055");
    }

    private async Task<AnalysisResult> RunAsync(DependencyAuditMode mode)
    {
        await ProjectRestore.RunAsync(_root, ProjectPath).ConfigureAwait(false);
        var assets = Path.Combine(_root, "Lib", "obj", "project.assets.json");
        var document = JsonNode.Parse(await File.ReadAllTextAsync(assets).ConfigureAwait(false))!.AsObject();
        document["logs"] = new JsonArray(new JsonObject { ["code"] = "NU1900", ["level"] = "Warning", ["message"] = AuditSourceDown });
        await File.WriteAllTextAsync(assets, document.ToJsonString()).ConfigureAwait(false);

        return await AnalysisRunner.RunAsync(new AnalysisRequest(ProjectPath) { DependencyAudit = mode }, CancellationToken.None).ConfigureAwait(false);
    }
}
