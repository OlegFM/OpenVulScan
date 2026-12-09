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
}
