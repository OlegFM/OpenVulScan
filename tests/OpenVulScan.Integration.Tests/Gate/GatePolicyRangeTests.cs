using Xunit;
using static OpenVulScan.Tests.GateSolutionFixture;

namespace OpenVulScan.Tests;

/// <summary>CI (spec 6.6): <c>--worktree --policy-range</c> reports the range's policy changes for review, never fails on them.</summary>
[Collection(MsBuildCollection.Name)]
public sealed class GatePolicyRangeTests
{
    [Fact]
    public async Task PolicyRangeReportsAddedSuppressionWithoutFailing()
    {
        using var temp = await CreateAsync();
        var from = (await temp.GitAsync("rev-parse", "HEAD")).Trim();
        temp.WriteFile(CalcPath, WithMember(CalcSource, SuppressedMember));
        await HumanCommitAsync(temp, "human: suppressed check");
        var to = (await temp.GitAsync("rev-parse", "HEAD")).Trim();

        var report = await RunGateAsync(temp, new GateOptions(temp.Root, Worktree: true, PolicyRange: $"{from}..{to}"));

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal("passed", report.Status);
        Assert.Null(report.Notice);
        Assert.Empty(report.PolicyViolations);
        Assert.Empty(report.NewFindings);
        var change = Assert.Single(report.PolicyChangesForReview);
        Assert.Equal(PolicyViolationKind.SuppressionAdded, change.Kind);
        Assert.Equal(CalcPath, change.Path);
        Assert.Equal(15, change.Line);
    }

    [Fact]
    public async Task RangeThatDeletesTheConfigDidNotRun()
    {
        using var temp = await CreateAsync();
        var from = (await temp.GitAsync("rev-parse", "HEAD")).Trim();
        temp.DeleteFile(".openvulscan.json");
        await HumanCommitAsync(temp, "human: drop the config");
        var to = (await temp.GitAsync("rev-parse", "HEAD")).Trim();

        var report = await RunGateAsync(temp, new GateOptions(temp.Root, Worktree: true, PolicyRange: $"{from}..{to}"));

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Contains("config deleted in", report.Notice, StringComparison.Ordinal);
        var change = Assert.Single(report.PolicyChangesForReview, c => c.Path == ".openvulscan.json");
        Assert.Equal(PolicyViolationKind.ProtectedFileChanged, change.Kind);
    }

    [Fact]
    public async Task MissingConfigWithoutRangeOrAbsentAtFromStaysNotAdopted()
    {
        using var temp = await CreateAsync();
        temp.DeleteFile(".openvulscan.json");
        await HumanCommitAsync(temp, "human: drop the config");
        var head = (await temp.GitAsync("rev-parse", "HEAD")).Trim();

        var noRange = await RunGateAsync(temp, new GateOptions(temp.Root, Worktree: true, PolicyRange: null));
        var absentAtFrom = await RunGateAsync(temp, new GateOptions(temp.Root, Worktree: true, PolicyRange: $"{head}..{head}"));

        Assert.Equal("not-adopted", noRange.Status);
        Assert.Equal(GateExitCode.Pass, noRange.ExitCode);
        Assert.Equal("not-adopted", absentAtFrom.Status);
        Assert.Equal(GateExitCode.Pass, absentAtFrom.ExitCode);
    }

    [Fact]
    public async Task UnresolvableRangeEndWithConfigDeletedOnDiskDidNotRun()
    {
        using var temp = await CreateAsync();
        temp.DeleteFile(".openvulscan.json");
        await HumanCommitAsync(temp, "human: drop the config");

        var report = await RunGateAsync(temp, new GateOptions(temp.Root, Worktree: true, PolicyRange: "deadbeefdeadbeefdeadbeef..HEAD"));

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("..HEAD")]
    [InlineData("HEAD..")]
    [InlineData("HEAD...HEAD")]
    public async Task MalformedRangeWithConfigDeletedOnDiskDidNotRun(string range)
    {
        using var temp = await CreateAsync();
        temp.DeleteFile(".openvulscan.json");
        await HumanCommitAsync(temp, "human: drop the config");

        var report = await RunGateAsync(temp, new GateOptions(temp.Root, Worktree: true, PolicyRange: range));

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Contains("policy range unavailable", report.Notice, StringComparison.Ordinal);
    }
}
