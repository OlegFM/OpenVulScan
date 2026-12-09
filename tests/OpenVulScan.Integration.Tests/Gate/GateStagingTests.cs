using Xunit;
using static OpenVulScan.Tests.GateSolutionFixture;

namespace OpenVulScan.Tests;

/// <summary>The gate analyses what is staged, not what is on disk (spec 6.3 step 4, amendment A7).</summary>
[Collection(MsBuildCollection.Name)]
public sealed class GateStagingTests
{
    private static readonly string s_cleanEdit = CalcSource.Replace("x + y", "y + x", StringComparison.Ordinal);

    private static GateOptions Options(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

    [Fact]
    public async Task BugOnlyInUnstagedLinesPasses()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, s_cleanEdit);
        await temp.GitAsync("add", CalcPath);
        temp.WriteFile(CalcPath, WithMember(s_cleanEdit, BugMember));

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal("passed", report.Status);
        Assert.Empty(report.NewFindings);
        Assert.Empty(report.CompileErrors);
        Assert.Equal(1, report.BaselinedCount);
    }

    [Fact]
    public async Task BugInStagedLinesBlocksEvenIfFixedOnDisk()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, WithMember(CalcSource, BugMember));
        await temp.GitAsync("add", CalcPath);
        temp.WriteFile(CalcPath, WithMember(CalcSource, BugMember.Replace("b == b", "b == 0", StringComparison.Ordinal)));

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Blocked, report.ExitCode);
        var finding = Assert.Single(report.NewFindings);
        Assert.Equal("V3001", finding.RuleId);
        Assert.Equal(CalcPath, finding.Path);
        Assert.Equal(15, finding.Line);
        Assert.Contains("b == b", finding.Snippet, StringComparison.Ordinal);
        Assert.Empty(report.PolicyViolations);
    }

    [Fact]
    public async Task UntrackedFileWithBugIsIgnored()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, s_cleanEdit);
        await temp.GitAsync("add", CalcPath);
        temp.WriteFile("Lib/Scratch.cs", "namespace Lib;\n\npublic class Scratch\n{\n" + BugMember + "}\n");

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Empty(report.NewFindings);
        Assert.Empty(report.NotAnalyzedFiles);
        Assert.Equal(1, report.BaselinedCount);
    }

    [Fact]
    public async Task StagedDeletionPasses()
    {
        using var temp = await CreateAsync();
        temp.WriteFile("Lib/Helper.cs", "namespace Lib;\n\ninternal static class Helper\n{\n    public static int Twice(int x) => x * 2;\n}\n");
        await HumanCommitAsync(temp, "human: helper");
        await temp.GitAsync("rm", "-q", "Lib/Helper.cs");

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal("passed", report.Status);
        Assert.Empty(report.NewFindings);
        Assert.Empty(report.CompileErrors);
        Assert.Empty(report.PolicyViolations);
        Assert.Equal(1, report.BaselinedCount);
    }

    [Fact]
    public async Task ChangedFileOutsideSolutionIsReportedAsNotAnalyzed()
    {
        using var temp = await CreateAsync();
        temp.WriteFile("Tools/X.cs", "internal static class X\n{\n    public static int Twice(int x) => x * 2;\n}\n");
        await temp.GitAsync("add", "Tools/X.cs");

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal("passed", report.Status);
        Assert.Equal(["Tools/X.cs"], report.NotAnalyzedFiles);
        Assert.Empty(report.NewFindings);
    }
}
