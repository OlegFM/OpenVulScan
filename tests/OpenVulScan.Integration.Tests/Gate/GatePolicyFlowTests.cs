using Xunit;

namespace OpenVulScan.Tests;

/// <summary>Policy violations decide the exit code whatever follows the policy step (rulings R62, R63, R68; no MSBuild).</summary>
public sealed class GatePolicyFlowTests
{
    private static readonly CancellationToken s_ct = CancellationToken.None;

    private static GateOptions Index(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

    [Fact]
    public async Task StagedSymlinkOnlyReturns3()
    {
        using var temp = await StageOnlyLinkAsync("120000");
        var analysis = new FakeAnalysis(() => LightGateRepo.CleanResult(temp));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        Assert.Equal("policy-violation", report.Status);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.SilencingRouteAdded, violation.Kind);
        Assert.Equal("lib/link", violation.Path);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task StagedGitlinkOnlyReturns3()
    {
        using var temp = await StageOnlyLinkAsync("160000");
        var analysis = new FakeAnalysis(() => LightGateRepo.CleanResult(temp));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.SilencingRouteAdded, violation.Kind);
        Assert.Equal("lib/link", violation.Path);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task DeadlineAfterPolicyViolationReturns3()
    {
        using var temp = await LightGateRepo.CreateCommittedAsync();
        temp.WriteFile("App/A.cs", "class A\n{\n    // ovs:disable\n    int x;\n}\n");
        await temp.GitAsync("add", "App/A.cs");
        var calls = 0;

        // Long enough to reach the analysis even on a slow CI runner (the deadline covers the git steps too).
        var report = await GateRunner.RunAsync(
            Index(temp) with { Deadline = TimeSpan.FromSeconds(20) },
            async (_, ct) =>
            {
                calls++;
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return LightGateRepo.CleanResult(temp);
            },
            s_ct);

        Assert.Equal(1, calls);
        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        Assert.Equal(PolicyViolationKind.SuppressionAdded, Assert.Single(report.PolicyViolations).Kind);
        Assert.Equal("the gate exceeded its 0.33-minute limit", report.Notice);
    }

    [Fact]
    public async Task JsonWriteFailureKeepsExit3()
    {
        using var temp = await StageOnlyLinkAsync("160000");
        temp.WriteFile("blocker", "a file where the output directory should be\n");
        using var error = new StringWriter();

        var exit = await GateCommand.ExecuteAsync(
            () => Index(temp), "json", Path.Combine(temp.Root, "blocker", "gate.json"), error, s_ct);

        Assert.Equal(3, exit);
        Assert.Contains("Error: cannot write the JSON report", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutputPathErrorReturns2()
    {
        using var temp = await LightGateRepo.CreateAsync();
        using var error = new StringWriter();

        var exit = await GateCommand.ExecuteAsync(() => Index(temp), "json", "bad\0name.json", error, s_ct);

        Assert.Equal(2, exit);
        Assert.StartsWith("Error: internal error: ", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BrokenStderrKeepsExit3()
    {
        using var temp = await StageOnlyLinkAsync("160000");
        using var error = new BrokenWriter();

        var exit = await GateCommand.ExecuteAsync(() => Index(temp), "text", null, error, s_ct);

        Assert.Equal(3, exit);
    }

    /// <summary>A stderr that has gone away.</summary>
    private sealed class BrokenWriter : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void Write(char value) => throw new IOException("stderr is closed");
    }

    /// <summary>The committed light repo with nothing staged but a <paramref name="mode"/> entry at <c>lib/link</c>.</summary>
    private static async Task<TempGitRepo> StageOnlyLinkAsync(string mode)
    {
        var temp = await LightGateRepo.CreateCommittedAsync().ConfigureAwait(false);
        string oid;
        if (mode == "160000")
        {
            oid = await temp.GitAsync("rev-parse", "HEAD").ConfigureAwait(false);
        }
        else
        {
            temp.WriteFile("link-target", "App");
            oid = await temp.GitAsync("hash-object", "-w", "link-target").ConfigureAwait(false);
            temp.DeleteFile("link-target");
        }

        await temp.GitAsync("update-index", "--add", "--cacheinfo", $"{mode},{oid.Trim()},lib/link").ConfigureAwait(false);
        return temp;
    }
}
