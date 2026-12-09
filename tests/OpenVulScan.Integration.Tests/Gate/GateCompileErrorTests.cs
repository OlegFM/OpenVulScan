using Xunit;
using static OpenVulScan.Tests.GateSolutionFixture;

namespace OpenVulScan.Tests;

/// <summary>
/// Compile errors the commit causes block (exit 1), wherever they surface; errors that also exist at HEAD mean the
/// analysis did not run (exit 2). Spec 6.3 step 6, amendment A5.
/// </summary>
[Collection(MsBuildCollection.Name)]
public sealed class GateCompileErrorTests
{
    private const string ProgramPath = "App/Program.cs";

    private static readonly string s_threeParameterAdd =
        CalcSource.Replace("Add(int x, int y) => x + y", "Add(int x, int y, int z) => x + y + z", StringComparison.Ordinal);

    private static GateOptions Options(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

    [Fact]
    public async Task CompileErrorInChangedFileReturns1()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, CalcSource.Replace("x + y", "x + z", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath);
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.Blocked, report.ExitCode);
        Assert.Equal("blocked", report.Status);
        var error = Assert.Single(report.CompileErrors);
        Assert.Equal("CS0103", error.Id);
        Assert.Equal(CalcPath, error.Path);
        Assert.Equal(5, error.Line);
        Assert.True(error.Blocking);
        Assert.False(error.HasUnstagedChanges);
        Assert.Equal(1, analysis.Calls);
    }

    [Fact]
    public async Task SignatureChangeBreakingUntouchedCallerReturns1()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, s_threeParameterAdd);
        await temp.GitAsync("add", CalcPath);
        var analysis = new CountingAnalysis();

        var report = await RunGateAsync(temp, Options(temp), analysis.RunAsync);

        Assert.Equal(GateExitCode.Blocked, report.ExitCode);
        Assert.Null(report.Notice);
        var error = Assert.Single(report.CompileErrors);
        Assert.Equal("CS7036", error.Id);
        Assert.Equal(ProgramPath, error.Path);
        Assert.True(error.Blocking);
        Assert.False(error.HasUnstagedChanges);
        Assert.Equal(2, analysis.Calls);
    }

    [Fact]
    public async Task UnstagedCallerFixIsFlagged()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, s_threeParameterAdd);
        await temp.GitAsync("add", CalcPath);
        temp.WriteFile(ProgramPath, ProgramSource.Replace("(1, 2)", "(1, 2, 3)", StringComparison.Ordinal));

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Blocked, report.ExitCode);
        var error = Assert.Single(report.CompileErrors);
        Assert.Equal(ProgramPath, error.Path);
        Assert.True(error.Blocking);
        Assert.True(error.HasUnstagedChanges);
        Assert.Contains("unstaged", GateTextFormatter.Format(report), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompileErrorOnlyInUntouchedFileReturns2()
    {
        using var temp = await CreateAsync();
        temp.WriteFile("Lib/Broken.cs", "namespace Lib;\n\ninternal static class Broken\n{\n    public static object M() => missing;\n}\n");
        await HumanCommitAsync(temp, "human: broken file");
        temp.WriteFile(CalcPath, CalcSource.Replace("x + y", "y + x", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("did-not-run", report.Status);
        Assert.Equal("compile errors that also exist at HEAD (pre-existing breakage or an environment problem)", report.Notice);
        var error = Assert.Single(report.CompileErrors);
        Assert.Equal("CS0103", error.Id);
        Assert.Equal("Lib/Broken.cs", error.Path);
        Assert.False(error.Blocking);
    }
}
