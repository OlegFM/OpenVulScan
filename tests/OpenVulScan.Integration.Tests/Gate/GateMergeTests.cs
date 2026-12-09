using Xunit;

namespace OpenVulScan.Tests;

/// <summary>
/// Ruling R67: while a merge is in progress, lines that come from the other parent keep their human suppressions;
/// only lines added against every parent are unsuppressible (fake analysis, no MSBuild).
/// </summary>
public sealed class GateMergeTests
{
    /// <summary>App/A.cs on the feature branch: a human's legacy method with its suppression (lines 3-4).</summary>
    private const string Feature =
        "class A\n{\n    // ovs:disable-next-line V3001\n    void M(int a) { if (a == a) { } }\n}\n";

    private static readonly CancellationToken s_ct = CancellationToken.None;

    private static GateOptions Index(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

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
}
