using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace OpenVulScan.Tests;

/// <summary>
/// Compile errors outside the staged files are compared with a compile of HEAD (amendment A5, ruling R65), with a fake
/// analysis: the first call is the staged analysis, the second the HEAD compile.
/// </summary>
public sealed class GateHeadCompileTests
{
    private static readonly CancellationToken s_ct = CancellationToken.None;

    private static GateOptions Index(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

    [Fact]
    public async Task SameErrorAtHeadIsPreExisting()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(() => WithErrors(temp, 1), () => WithErrors(temp, 1));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("compile errors that also exist at HEAD (pre-existing breakage or an environment problem)", report.Notice);
        Assert.False(Assert.Single(report.CompileErrors).Blocking);
        var head = analysis.Requests[1];
        Assert.Empty(head.RuleCodes!);
        Assert.Null(head.UnsuppressibleLines);
        Assert.Equal(LightGateRepo.ASource, head.Overlay![Path.Combine(temp.Root, "App", "A.cs")]);
    }

    [Fact]
    public async Task HeadCompileFailReturns2()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(
            () => WithErrors(temp, 1),
            () => LightGateRepo.CleanResult(temp) with { Fails = [new AnalysisFail("V052", "boom")] });

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("cannot compare compile errors with HEAD: V052: boom", report.Notice);
        Assert.Equal(["V052: boom"], report.Fails);
        Assert.Single(report.CompileErrors);
        Assert.Equal(2, analysis.Calls);
    }

    [Fact]
    public async Task HeadCompileWithoutDocumentsReturns2()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(
            () => WithErrors(temp, 1),
            () => LightGateRepo.CleanResult(temp) with { AnalyzedFilePaths = new HashSet<string>(RepoPaths.PathComparer) });

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.DidNotRun, report.ExitCode);
        Assert.Equal("cannot compare compile errors with HEAD: no C# documents were loaded", report.Notice);
    }

    [Fact]
    public async Task DuplicateErrorInUntouchedFileBlocks()
    {
        using var temp = await LightGateRepo.CreateAsync();
        var analysis = new FakeAnalysis(() => WithErrors(temp, 2), () => WithErrors(temp, 1));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.Blocked, report.ExitCode);
        Assert.Equal(2, report.CompileErrors.Count);
        Assert.Single(report.CompileErrors, e => e.Blocking);
    }

    /// <summary>
    /// A clean load with <paramref name="count"/> identical CS0103 errors ("The name 'missing' does not exist…") in
    /// the untouched <c>App/B.cs</c>, one per line from line 3.
    /// </summary>
    private static AnalysisResult WithErrors(TempGitRepo temp, int count)
    {
        var source = "class B\n{\n" + string.Concat(Enumerable.Range(0, count).Select(i => $"    object M{i}() => missing;\n")) + "}\n";
        var tree = CSharpSyntaxTree.ParseText(source, path: Path.Combine(temp.Root, "App", "B.cs"));
        var errors = CSharpCompilation.Create("B", [tree]).GetDiagnostics().Where(d => d.Id == "CS0103").ToList();
        Assert.Equal(count, errors.Count);
        return LightGateRepo.CleanResult(temp) with { CompilerErrors = errors };
    }
}
