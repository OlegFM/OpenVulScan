using Xunit;
using static OpenVulScan.Tests.GateSolutionFixture;

namespace OpenVulScan.Tests;

[Collection(MsBuildCollection.Name)]
public sealed class GateCommitFlowTests
{
    private const string NewBug = "    public void Fresh(int b)\n    {\n        if (b == b) { }\n    }\n";

    private static GateOptions Options(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

    [Fact]
    public async Task CleanChangePasses()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, CalcSource.Replace("x + y", "y + x", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath);
        using var progress = new StringWriter();

        var report = await RunGateAsync(temp, Options(temp) with { Progress = progress });

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal("passed", report.Status);
        Assert.Equal("App.slnx", report.Solution);
        Assert.Equal(1, report.BaselineEntries);
        Assert.Equal(1, report.BaselinedCount);
        Assert.Empty(report.NewFindings);
        Assert.Empty(report.CompileErrors);
        Assert.Contains("OpenVulScan gate: analyzing App.slnx for 1 staged file(s)", progress.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoneCarriageReturnFileIsUnsuppressibleThroughout()
    {
        // GateRunner `|| file.TreatedAsAdded`: git's line numbers are not Roslyn's for a lone CR, so every line is an agent line.
        using var temp = await LightGateRepo.CreateCommittedAsync();
        temp.WriteFile("App/A.cs", "class A\r{\n}\n");
        await temp.CommitAllAsync("lone CR");
        const string Edited = "class A\r{\n    int x;\n}\n";
        temp.WriteFile("App/A.cs", Edited);
        await temp.GitAsync("add", "App/A.cs");
        var analysis = new FakeAnalysis(() => LightGateRepo.CleanResult(temp));

        var report = await GateRunner.RunAsync(Options(temp), analysis.RunAsync, CancellationToken.None);

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        var expected = Enumerable.Range(1, Microsoft.CodeAnalysis.Text.SourceText.From(Edited).Lines.Count);
        Assert.Equal(expected, analysis.Requests[0].UnsuppressibleLines![Path.Combine(temp.Root, "App", "A.cs")].Order());
    }

    [Fact]
    public async Task NewFindingBlocks()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, WithMember(CalcSource, NewBug));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Blocked, report.ExitCode);
        Assert.Equal("blocked", report.Status);
        var finding = Assert.Single(report.NewFindings);
        Assert.Equal("V3001", finding.RuleId);
        Assert.Equal("Identical sub-expressions", finding.Title);
        Assert.Equal(CalcPath, finding.Path);
        Assert.Equal(15, finding.Line);
        Assert.Contains("b == b", finding.Snippet, StringComparison.Ordinal);
        Assert.True(finding.InChangedFile);
        Assert.Equal(1, report.BaselinedCount);
    }

    [Fact]
    public async Task LegacyFindingMovedTwelveLinesPasses()
    {
        using var temp = await CreateAsync();
        const string twelveLines =
            "    /// <summary>Sum of the values.</summary>\n" +
            "    public int Sum(int[] values)\n" +
            "    {\n" +
            "        var total = 0;\n" +
            "        foreach (var value in values)\n" +
            "        {\n" +
            "            total += value;\n" +
            "        }\n" +
            "\n" +
            "        return total;\n" +
            "    }\n" +
            "\n";
        temp.WriteFile(
            CalcPath, CalcSource.Replace("    public void Legacy", twelveLines + "    public void Legacy", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Empty(report.NewFindings);
        Assert.Equal(1, report.BaselinedCount);
        Assert.Equal(0, report.StaleBaselineEntries);
    }

    [Fact]
    public async Task RenameKeepsLegacyFindingBaselined()
    {
        using var temp = await CreateAsync();
        await temp.GitAsync("mv", CalcPath, "Lib/Calculator.cs");

        var renamed = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Pass, renamed.ExitCode);
        Assert.Empty(renamed.NewFindings);
        Assert.Equal(new GateOrphanMatch("V3001", "Lib/Calculator.cs", 10, CalcPath), Assert.Single(renamed.OrphanMatches));

        await temp.GitAsync("commit", "-q", "-m", "rename");
        temp.WriteFile("App/Program.cs", ProgramSource.Replace("(1, 2)", "(2, 3)", StringComparison.Ordinal));
        await temp.GitAsync("add", "App/Program.cs");

        var next = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Pass, next.ExitCode);
        Assert.Empty(next.NewFindings);
        Assert.Equal(1, next.BaselinedCount);
    }

    [Fact]
    public async Task GateRunFromSubdirectoryUsesTopLevel()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, WithMember(CalcSource, NewBug));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp) with { StartDirectory = Path.Combine(temp.Root, "Lib") });

        Assert.Equal(GateExitCode.Blocked, report.ExitCode);
        Assert.Equal("App.slnx", report.Solution);
        Assert.Equal(1, report.BaselinedCount);
        var finding = Assert.Single(report.NewFindings);
        Assert.Equal(CalcPath, finding.Path);
        Assert.True(finding.InChangedFile);
    }
}
