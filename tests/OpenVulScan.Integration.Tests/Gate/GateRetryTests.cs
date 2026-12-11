using Xunit;

namespace OpenVulScan.Tests;

/// <summary>Load retries, refusals and limits with a fake analysis (no MSBuild).</summary>
public sealed class GateRetryTests
{
    private static readonly CancellationToken s_ct = CancellationToken.None;

    private static GateOptions Index(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

    private static AnalysisResult WithFails(TempGitRepo temp, params AnalysisFail[] fails) =>
        LightGateRepo.CleanResult(temp) with { Fails = fails };

    [Fact]
    public async Task LoadFailureIsRetriedOnce()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(() => throw new ProjectLoadException("transient"), () => LightGateRepo.CleanResult(temp));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal("passed", report.Status);
        Assert.Equal(2, analysis.Calls);
    }

    [Fact]
    public async Task TwoLoadFailuresReturn2()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(
            () => throw new ProjectLoadException("first failure"), () => throw new ProjectLoadException("second failure"));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("did-not-run", report.Status);
        Assert.Equal("the solution failed to load twice: first failure", report.Notice);
        Assert.Equal(["first failure", "second failure"], report.Fails);
        Assert.Equal(2, analysis.Calls);
    }

    [Fact]
    public async Task IncompleteDependencyAuditReturns2WithoutRetry()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(
            () => WithFails(temp, new AnalysisFail("V055", "Dependency vulnerability check did not run for 'App.csproj': source down", "App.csproj")));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("the dependency vulnerability check is incomplete (dependencyAudit: required)", report.Notice);
        Assert.StartsWith("make NuGet audit complete", report.Remedy, StringComparison.Ordinal);
        Assert.Equal(["V055: Dependency vulnerability check did not run for 'App.csproj': source down"], report.Fails);
        Assert.Equal(1, analysis.Calls);
    }

    [Fact]
    public async Task V052FailTriggersRetry()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(
            () => WithFails(temp, new AnalysisFail("V052", "Workspace failure when loading 'App.csproj': flaky")),
            () => LightGateRepo.CleanResult(temp));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal(2, analysis.Calls);
    }

    [Fact]
    public async Task UnexpectedExceptionIsRetriedThenReturns2()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(() => throw new InvalidOperationException("unexpected"));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("the solution failed to load twice: unexpected", report.Notice);
        Assert.Equal(2, analysis.Calls);
    }

    [Fact]
    public async Task AssetsFileMessageReturns2WithoutRetry()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(
            () => throw new ProjectLoadException(
                "error NETSDK1004: Assets file 'C:\\repo\\App\\obj\\project.assets.json' not found. Run a NuGet package restore."));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("project(s) are not restored", report.Notice);
        Assert.Equal("run 'dotnet restore --force'", report.Remedy);
        Assert.Equal(1, analysis.Calls);
    }

    [Fact]
    public async Task GitFailureReturns2()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var garbage = Path.Combine(temp.Root, ".git", "garbage-index");
        await File.WriteAllBytesAsync(garbage, [0x13, 0x37, 0x00, 0xFF, 0x42, 0x42, 0x42, 0x42], s_ct);
        var analysis = new FakeAnalysis(() => LightGateRepo.CleanResult(temp));
        var options = Index(temp) with { GitEnvironment = new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = garbage } };

        var report = await GateRunner.RunAsync(options, analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Contains("git ", report.Notice, StringComparison.Ordinal);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task DeadlineExceededReturns2()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var options = Index(temp) with { Deadline = TimeSpan.FromMilliseconds(200) };

        var report = await GateRunner.RunAsync(
            options,
            async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return LightGateRepo.CleanResult(temp);
            },
            s_ct);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.StartsWith("the gate exceeded its ", report.Notice, StringComparison.Ordinal);
        Assert.EndsWith("-minute limit", report.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PolicyRangeFailureIsANotice()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(() => LightGateRepo.CleanResult(temp));
        var options = new GateOptions(temp.Root, Worktree: true, PolicyRange: "deadbeef..HEAD");

        var report = await GateRunner.RunAsync(options, analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal("passed", report.Status);
        Assert.StartsWith("policy range unavailable: ", report.Notice, StringComparison.Ordinal);
        Assert.Empty(report.PolicyChangesForReview);
        Assert.Equal(1, analysis.Calls);
    }
}
