using Xunit;
using static OpenVulScan.Tests.GateSolutionFixture;

namespace OpenVulScan.Tests;

/// <summary>
/// Ruling R67, amendment A2: while a merge or cherry-pick is in progress, what comes from the other parent (human
/// suppressions, a tool-pin bump, a re-baseline) was approved there and passes; only lines added against every parent
/// are unsuppressible. The conflicted scenarios load the real solution; the others check the unsuppressible line
/// sets with a fake analysis.
/// </summary>
[Collection(MsBuildCollection.Name)]
public sealed class GateMergeTests
{
    /// <summary>App/A.cs on the feature branch: a human's legacy method with its suppression (lines 3-4).</summary>
    private const string Feature =
        "class A\n{\n    // ovs:disable-next-line V3001\n    void M(int a) { if (a == a) { } }\n}\n";

    /// <summary>master's member, added where the feature branch adds <see cref="SuppressedMember"/>.</summary>
    private const string TwiceMember = "    public int Twice(int x) => x * 2;\n";

    private static readonly CancellationToken s_ct = CancellationToken.None;

    private static GateOptions Index(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

    [Fact]
    public async Task ConflictedMergeBringingHumanSuppressionIsNotViolation()
    {
        using var temp = await DivergedAsync();
        var merge = await temp.GitRawAsync("merge", "--no-ff", "--no-edit", "feature");
        Assert.NotEqual(0, merge.ExitCode);
        temp.WriteFile(CalcPath, WithMember(CalcSource, TwiceMember + "\n" + SuppressedMember));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Index(temp));

        Assert.Empty(report.PolicyViolations);
        Assert.Empty(report.NewFindings);
        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal(1, report.BaselinedCount);
    }

    [Fact]
    public async Task ConflictedCherryPickOfHumanSuppressionIsNotViolation()
    {
        using var temp = await DivergedAsync();
        var pick = await temp.GitRawAsync("cherry-pick", "feature");
        Assert.NotEqual(0, pick.ExitCode);
        temp.WriteFile(CalcPath, WithMember(CalcSource, TwiceMember + "\n" + SuppressedMember));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Index(temp));

        Assert.Empty(report.PolicyViolations);
        Assert.Empty(report.NewFindings);
        Assert.Equal(GateExitCode.Pass, report.ExitCode);
    }

    [Fact]
    public async Task ConflictedMergeBringingPinBumpAndRebaselineIsNotViolation()
    {
        // master pins ovs 1.0.0 and carries Lib/Old.cs, whose finding that version did not report (not in the
        // baseline). The human bumps the pin to 1.1.0 on feature and re-baselines; both branches edit Calc.Add.
        using var temp = await CreateAsync();
        temp.WriteFile(".config/dotnet-tools.json", Manifest("1.0.0"));
        temp.WriteFile("Lib/Old.cs", "namespace Lib;\n\npublic class Old\n{\n" + BugMember + "}\n");
        await HumanCommitAsync(temp, "human: pin ovs 1.0.0, old code");
        await temp.GitAsync("checkout", "-q", "-b", "feature");
        temp.WriteFile(".config/dotnet-tools.json", Manifest("1.1.0"));
        temp.WriteFile(CalcPath, CalcSource.Replace("=> x + y", "=> checked(x + y)", StringComparison.Ordinal));
        await CreateBaselineAsync(temp, expectedRows: 2);
        await HumanCommitAsync(temp, "human: ovs 1.1.0 and re-baseline");
        await temp.GitAsync("checkout", "-q", "master");
        temp.WriteFile(CalcPath, CalcSource.Replace("=> x + y", "=> y + x", StringComparison.Ordinal));
        await temp.CommitAllAsync("master: y + x");
        var merge = await temp.GitRawAsync("merge", "--no-ff", "--no-edit", "feature");
        Assert.NotEqual(0, merge.ExitCode);
        temp.WriteFile(CalcPath, CalcSource.Replace("=> x + y", "=> checked(y + x)", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Index(temp) with { RunningToolVersion = "1.1.0" });

        Assert.Empty(report.PolicyViolations);
        Assert.Empty(report.NewFindings);
        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal(2, report.BaselinedCount);
    }

    [Fact]
    public async Task MergeLinesFromOtherParentAreSuppressible()
    {
        using var temp = await MergeInProgressAsync();
        var analysis = new FakeAnalysis(() => LightGateRepo.CleanResult(temp));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Empty(analysis.Requests[0].UnsuppressibleLines![Path.Combine(temp.Root, "App", "A.cs")]);
    }

    [Fact]
    public async Task AgentLinesInMergeStayUnsuppressible()
    {
        using var temp = await MergeInProgressAsync();
        temp.WriteFile("App/A.cs", Feature.Replace("}\n}\n", "}\n    void N(int b) { if (b == b) { } }\n}\n", StringComparison.Ordinal));
        await temp.GitAsync("add", "App/A.cs");
        var analysis = new FakeAnalysis(() => LightGateRepo.CleanResult(temp));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal([5], analysis.Requests[0].UnsuppressibleLines![Path.Combine(temp.Root, "App", "A.cs")].Order());
    }

    [Fact]
    public async Task MergeRenamePairingDoesNotMakeLinesSuppressible()
    {
        // Ruling R70: the side branch moves App/A.cs to notes.txt and adds a line there; the agent puts that content
        // back at App/A.cs with one more line (so the pairing has a hunk) and drops notes.txt. Against MERGE_HEAD git
        // pairs notes.txt -> App/A.cs as a rename adding only line 4, but line 3 came from another kind of file, so
        // it stays unsuppressible.
        const string Moved = "class A\n{\n    void N(int b) { if (b == b) { } }\n}\n";
        using var temp = await LightGateRepo.CreateCommittedAsync();
        await temp.GitAsync("checkout", "-q", "-b", "side");
        await temp.GitAsync("mv", "App/A.cs", "notes.txt");
        temp.WriteFile("notes.txt", Moved);
        await temp.CommitAllAsync("side: move to notes");
        await temp.GitAsync("checkout", "-q", "master");
        temp.WriteFile("App/B.cs", "class B\n{\n}\n");
        await temp.CommitAllAsync("master moves on");
        await temp.GitAsync("merge", "-q", "--no-ff", "--no-commit", "side");
        temp.WriteFile("App/A.cs", Moved.Replace("}\n}\n", "}\n    void P() { }\n}\n", StringComparison.Ordinal));
        await temp.GitAsync("add", "App/A.cs");
        await temp.GitAsync("rm", "-q", "--cached", "notes.txt");
        temp.DeleteFile("notes.txt");
        var analysis = new FakeAnalysis(() => LightGateRepo.CleanResult(temp));

        var report = await GateRunner.RunAsync(Index(temp), analysis.RunAsync, s_ct);

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Equal([3, 4], analysis.Requests[0].UnsuppressibleLines![Path.Combine(temp.Root, "App", "A.cs")].Order());
    }

    /// <summary>
    /// The light repo; a feature branch where a human adds a suppressed legacy method to App/A.cs; master moves on
    /// (App/B.cs); then <c>git merge --no-ff --no-commit feature</c> stages the feature's App/A.cs.
    /// </summary>
    private static async Task<TempGitRepo> MergeInProgressAsync()
    {
        var temp = await LightGateRepo.CreateCommittedAsync().ConfigureAwait(false);
        await temp.GitAsync("checkout", "-q", "-b", "feature").ConfigureAwait(false);
        temp.WriteFile("App/A.cs", Feature);
        await temp.CommitAllAsync("human: legacy method").ConfigureAwait(false);
        await temp.GitAsync("checkout", "-q", "master").ConfigureAwait(false);
        temp.WriteFile("App/B.cs", "class B\n{\n}\n");
        await temp.CommitAllAsync("master moves on").ConfigureAwait(false);
        await temp.GitAsync("merge", "-q", "--no-ff", "--no-commit", "feature").ConfigureAwait(false);
        return temp;
    }

    /// <summary>
    /// The gate solution; a feature branch where a human appends <see cref="SuppressedMember"/> to Calc; master
    /// appends <see cref="TwiceMember"/> at the same place (so merging or picking feature conflicts); on master.
    /// </summary>
    private static async Task<TempGitRepo> DivergedAsync()
    {
        var temp = await CreateAsync().ConfigureAwait(false);
        try
        {
            await temp.GitAsync("checkout", "-q", "-b", "feature").ConfigureAwait(false);
            temp.WriteFile(CalcPath, WithMember(CalcSource, SuppressedMember));
            await HumanCommitAsync(temp, "human: suppressed check").ConfigureAwait(false);
            await temp.GitAsync("checkout", "-q", "master").ConfigureAwait(false);
            temp.WriteFile(CalcPath, WithMember(CalcSource, TwiceMember));
            await temp.CommitAllAsync("master: twice").ConfigureAwait(false);
            return temp;
        }
        catch
        {
            temp.Dispose();
            throw;
        }
    }

    private static string Manifest(string version) =>
        "{\n  \"version\": 1,\n  \"isRoot\": true,\n  \"tools\": {\n    \"openvulscan.cli\": {\n"
        + $"      \"version\": \"{version}\",\n      \"commands\": [\"ovs\"]\n    }}\n  }}\n}}\n";
}
