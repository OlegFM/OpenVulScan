using Xunit;
using static OpenVulScan.Tests.GateSolutionFixture;

namespace OpenVulScan.Tests;

[Collection(MsBuildCollection.Name)]
public sealed class GateEnvironmentTests
{
    private static GateOptions Options(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

    private static async Task StageCleanChangeAsync(TempGitRepo temp)
    {
        temp.WriteFile(CalcPath, CalcSource.Replace("x + y", "y + x", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath).ConfigureAwait(false);
    }

    [Fact]
    public async Task NoConfigOnBranchPassesWithNotice()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("A.cs", "class A { }\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("A.cs", "class A { int x; }\n");
        await temp.GitAsync("add", "A.cs");
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal("not-adopted", report.Status);
        Assert.Contains("not adopted on this branch", GateTextFormatter.Format(report), StringComparison.Ordinal);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task DocsOnlyCommitTakesFastPath()
    {
        using var temp = await CreateAsync();
        temp.WriteFile("README.md", "# App\n");
        await temp.GitAsync("add", "README.md");
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal("fast-path", report.Status);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task UnrestoredProjectReturns2WithRestoreRemedy()
    {
        // A design-time build skips package resolution when project.assets.json is missing (the SDK's
        // ResolvePackageAssets condition); the loader reports it (ruling R64).
        using var temp = await CreateAsync();
        temp.DeleteFile("Lib/obj/project.assets.json");
        await StageCleanChangeAsync(temp);
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("did-not-run", report.Status);
        Assert.Equal("project(s) are not restored", report.Notice);
        Assert.Equal("run 'dotnet restore --force'", report.Remedy);
        var fail = Assert.Single(report.Fails);
        Assert.StartsWith("V051: NETSDK1004: project.assets.json not found for ", fail, StringComparison.Ordinal);
        Assert.Contains("Lib.csproj", fail, StringComparison.Ordinal);
        Assert.Equal(1, analysis.Calls);
    }

    [Fact]
    public async Task CorruptAssetsFileReturns2()
    {
        // A truncated assets file (an interrupted restore) fails the load with a message naming project.assets.json;
        // a plain 'dotnet restore' would be a no-op, hence the --force remedy.
        using var temp = await CreateAsync();
        temp.WriteFile("Lib/obj/project.assets.json", "{");
        await StageCleanChangeAsync(temp);
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("project(s) are not restored", report.Notice);
        Assert.Equal("run 'dotnet restore --force'", report.Remedy);
        Assert.Contains(report.Fails, f => f.Contains("project.assets.json", StringComparison.Ordinal));
        Assert.Equal(1, analysis.Calls);
    }

    [Fact]
    public async Task RealLoadFailureReturns2()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(
            "Lib/Lib.csproj",
            LibProject.Replace(
                "</Project>",
                "  <Target Name=\"Boom\" BeforeTargets=\"CoreCompile\"><Error Text=\"boom\" /></Target>\n</Project>",
                StringComparison.Ordinal));
        await temp.GitAsync("add", "Lib/Lib.csproj");
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Empty(report.PolicyViolations);
        Assert.StartsWith("the solution failed to load twice: ", report.Notice, StringComparison.Ordinal);
        Assert.Contains(report.Fails, f => f.StartsWith("V052", StringComparison.Ordinal) && f.Contains("boom", StringComparison.Ordinal));
        Assert.Equal(2, analysis.Calls);
    }

    [Fact]
    public async Task UnstagedCsprojChangeReturns2()
    {
        using var temp = await CreateAsync();
        await StageCleanChangeAsync(temp);
        temp.WriteFile("Lib/Lib.csproj", LibProject.Replace("</Project>", "  <!-- edited -->\n</Project>", StringComparison.Ordinal));
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal(
            "project files have unstaged changes: Lib/Lib.csproj — stage them if they are part of this change; otherwise tell the human",
            report.Notice);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task MissingProjectInSolutionReturns2()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(
            "App.slnx",
            Solution.Replace("</Solution>", "  <Project Path=\"Missing/Missing.csproj\" />\n</Solution>", StringComparison.Ordinal));
        await temp.GitAsync("add", "App.slnx");
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Empty(report.PolicyViolations);
        Assert.StartsWith("the solution failed to load twice: ", report.Notice, StringComparison.Ordinal);
        Assert.Contains(report.Fails, f => f.Contains("Missing.csproj", StringComparison.Ordinal));
        Assert.Equal(2, analysis.Calls);
    }

    [Fact]
    public async Task UnknownGateRuleReturns2()
    {
        using var temp = await CreateAsync(["V3001", "V9999"]);
        await StageCleanChangeAsync(temp);
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("unknown gate rule(s): V9999", report.Notice);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task EmptyGateRulesReturns2()
    {
        using var temp = await CreateAsync([]);
        await StageCleanChangeAsync(temp);
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("gate.rules is empty", report.Notice);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task PinnedVersionMismatchReturns2()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(
            ".config/dotnet-tools.json",
            "{\n  \"version\": 1,\n  \"isRoot\": true,\n  \"tools\": {\n    \"openvulscan.cli\": {\n"
            + "      \"version\": \"9.9.9\",\n      \"commands\": [\"ovs\"]\n    }\n  }\n}\n");
        await temp.CommitAllAsync("pin ovs");
        await StageCleanChangeAsync(temp);
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp) with { RunningToolVersion = "0.1.0" }, analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("running ovs 0.1.0 but the repository pins 9.9.9", report.Notice);
        Assert.Equal(
            "run 'dotnet tool restore' and make sure the tool manifest (.config/dotnet-tools.json, dotnet-tools.json) has no unstaged edits",
            report.Remedy);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task RootManifestPinMismatchReturns2()
    {
        using var temp = await CreateAsync();
        temp.WriteFile("dotnet-tools.json", PinManifest("9.9.9"));
        await temp.CommitAllAsync("pin ovs in the root manifest");
        await StageCleanChangeAsync(temp);
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp) with { RunningToolVersion = "0.1.0" }, analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("running ovs 0.1.0 but the repository pins 9.9.9", report.Notice);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task EitherManifestPinMismatchReturns2()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(".config/dotnet-tools.json", PinManifest("0.1.0"));
        temp.WriteFile("dotnet-tools.json", PinManifest("9.9.9"));
        await temp.CommitAllAsync("pin ovs in both manifests");
        await StageCleanChangeAsync(temp);
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp) with { RunningToolVersion = "0.1.0" }, analysis.RunAsync);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("running ovs 0.1.0 but the repository pins 9.9.9", report.Notice);
        Assert.Equal(0, analysis.Calls);
    }

    private static string PinManifest(string version) =>
        "{\n  \"version\": 1,\n  \"isRoot\": true,\n  \"tools\": {\n    \"openvulscan.cli\": {\n"
        + "      \"version\": \"" + version + "\",\n      \"commands\": [\"ovs\"]\n    }\n  }\n}\n";

    [Fact]
    public async Task InvalidStagedConfigReturns3()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(".openvulscan.json", "{ \"solution\": ");
        await temp.GitAsync("add", ".openvulscan.json");
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        Assert.Equal("policy-violation", report.Status);
        Assert.Contains("is not valid JSON", report.Notice, StringComparison.Ordinal);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.ProtectedFileChanged, violation.Kind);
        Assert.Equal(".openvulscan.json", violation.Path);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task GateAlwaysPassesANonNullOverlay()
    {
        using var temp = await CreateAsync();
        var requests = new List<AnalysisRequest>();
        Task<AnalysisResult> Capture(AnalysisRequest request, CancellationToken ct)
        {
            requests.Add(request);
            return AnalysisRunner.RunAsync(request, ct);
        }

        await RunGateAsync(temp, new GateOptions(temp.Root, Worktree: true, PolicyRange: null), Capture);
        await StageCleanChangeAsync(temp);
        await RunGateAsync(temp, Options(temp), Capture);

        Assert.NotEmpty(requests);
        Assert.All(requests, r => Assert.NotNull(r.Overlay));
    }

    [Fact]
    public async Task LoadFailureWithCompileCommandsFallbackIsDidNotRun()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile(
            "Test.csproj",
            "<Project Sdk=\"Fake.Sdk/99.0.0\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
        temp.WriteFile("Program.cs", "public class Program { }\n");
        var runtime = typeof(object).Assembly.Location.Replace("\\", "\\\\", StringComparison.Ordinal);
        temp.WriteFile(
            "compile_commands.json",
            "{ \"compilation\": { \"assemblyName\": \"T\", \"language\": \"C#\", \"sources\": [\"Program.cs\"], "
            + "\"references\": [\"" + runtime + "\"], \"preprocessorSymbols\": [] } }\n");
        temp.WriteFile(".openvulscan.json", "{ \"solution\": \"Test.csproj\", \"gate\": { \"rules\": [\"V3001\"] } }\n");
        await temp.CommitAllAsync("init");

        var report = await RunGateAsync(temp, new GateOptions(temp.Root, Worktree: true, PolicyRange: null));

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Contains("compile_commands.json", report.Notice, StringComparison.Ordinal);
    }
}
