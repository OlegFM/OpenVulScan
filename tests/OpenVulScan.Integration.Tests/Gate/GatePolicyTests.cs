using Xunit;
using static OpenVulScan.Tests.GateSolutionFixture;

namespace OpenVulScan.Tests;

/// <summary>
/// The commit policy end to end (spec 6.3 step 3, amendments A3, A4, A9): the agent never adds, moves or widens a
/// suppression, never adds another silencing route, never changes a protected file and never grows the baseline.
/// </summary>
[Collection(MsBuildCollection.Name)]
public sealed class GatePolicyTests
{
    private const string BaselinePath = ".openvulscan/baseline.tsv";

    private static GateOptions Options(TempGitRepo temp) => new(temp.Root, Worktree: false, PolicyRange: null);

    [Fact]
    public async Task AddedSuppressionReturns3()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, CalcSource.Replace("        // legacy\n", "        // ovs:disable-next-line V3001\n", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        // The added directive, and the scope check's view of it (unchanged line 10 is now suppressed); the scope
        // check runs even when a line check already blocks the file (ruling R41).
        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        Assert.Equal("policy-violation", report.Status);
        Assert.Equal([9, 10], report.PolicyViolations.Select(v => v.Line));
        Assert.All(report.PolicyViolations, v => Assert.Equal(PolicyViolationKind.SuppressionAdded, v.Kind));
        Assert.All(report.PolicyViolations, v => Assert.Equal(CalcPath, v.Path));
        Assert.Equal("ovs: directive added: // ovs:disable-next-line V3001", report.PolicyViolations[0].Detail);
        Assert.Empty(report.NewFindings);
    }

    [Fact]
    public async Task MovedSuppressionReturns3()
    {
        // The agent moves the human's suppressed method (directive included) above Add.
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, WithMember(CalcSource, SuppressedMember));
        await HumanCommitAsync(temp, "human: suppressed check");
        temp.WriteFile(CalcPath, CalcSource.Replace("    public int Add", SuppressedMember + "\n    public int Add", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.SuppressionAdded, violation.Kind);
        Assert.Equal(CalcPath, violation.Path);
        Assert.Equal(7, violation.Line);
    }

    [Fact]
    public async Task EnableBlockMergeTrickReturns3()
    {
        // Human blocks at lines 1-5 and 10-15; removing lines 5 and 10 fuses them into one block over lines 6-9.
        const string Blocks =
            "// ovs:disable-block V3001\n" +
            "namespace Lib;\n" +
            "\n" +
            "// legacy helpers\n" +
            "// ovs:enable-block V3001\n" +
            "public class Calc\n" +
            "{\n" +
            "    public int Add(int x, int y) => x + y;\n" +
            "\n" +
            "    // ovs:disable-block V3001\n" +
            "    public void Legacy(int a)\n" +
            "    {\n" +
            "        if (a == a) { }\n" +
            "    }\n" +
            "    // ovs:enable-block V3001\n" +
            "}\n";
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, Blocks);
        await HumanCommitAsync(temp, "human: suppression blocks");
        temp.WriteFile(
            CalcPath,
            Blocks
                .Replace("// ovs:enable-block V3001\npublic", "public", StringComparison.Ordinal)
                .Replace("    // ovs:disable-block V3001\n    public void Legacy", "    public void Legacy", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        Assert.Contains(report.PolicyViolations, v => v.Kind == PolicyViolationKind.EnableBlockRemoved && v.Path == CalcPath && v.Line == 5);
    }

    [Fact]
    public async Task ReindentedHumanSuppressionPasses()
    {
        // The human's suppression sits in a block-scoped namespace; the agent converts it to a file-scoped one.
        const string BlockScoped =
            "namespace Lib\n" +
            "{\n" +
            "    public class Calc\n" +
            "    {\n" +
            "        public int Add(int x, int y) => x + y;\n" +
            "\n" +
            "        public void Legacy(int a)\n" +
            "        {\n" +
            "            // legacy\n" +
            "            if (a == a) { }\n" +
            "        }\n" +
            "\n" +
            "        public void Checked(int b)\n" +
            "        {\n" +
            "            // ovs:disable-next-line V3001\n" +
            "            if (b == b) { }\n" +
            "        }\n" +
            "    }\n" +
            "}\n";
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, BlockScoped);
        await HumanCommitAsync(temp, "human: suppressed check");
        temp.WriteFile(CalcPath, WithMember(CalcSource, SuppressedMember));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Pass, report.ExitCode);
        Assert.Empty(report.PolicyViolations);
        Assert.Empty(report.NewFindings);
        Assert.Equal(1, report.BaselinedCount);
    }

    [Fact]
    public async Task NewMethodInsideHumanSuppressedClassBlocks()
    {
        using var temp = await CreateAsync();
        var suppressedClass = CalcSource.Replace(
            "public class Calc",
            "[System.Diagnostics.CodeAnalysis.SuppressMessage(\"OpenVulScan\", \"V3001\", Justification = \"legacy\")]\npublic class Calc",
            StringComparison.Ordinal);
        temp.WriteFile(CalcPath, suppressedClass);
        await HumanCommitAsync(temp, "human: suppress the legacy class");
        temp.WriteFile(CalcPath, WithMember(suppressedClass, BugMember));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Blocked, report.ExitCode);
        Assert.Empty(report.PolicyViolations);
        var finding = Assert.Single(report.NewFindings);
        Assert.Equal(CalcPath, finding.Path);
        Assert.Equal(16, finding.Line);
        Assert.Contains("b == b", finding.Snippet, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NewCodeInsideHumanDisableBlockBlocks()
    {
        using var temp = await CreateAsync();
        var block = CalcSource
            .Replace("    public void Legacy", "    // ovs:disable-block V3001\n    public void Legacy", StringComparison.Ordinal)
            .Replace("    }\n}\n", "    }\n    // ovs:enable-block V3001\n}\n", StringComparison.Ordinal);
        temp.WriteFile(CalcPath, block);
        await HumanCommitAsync(temp, "human: legacy block");
        temp.WriteFile(CalcPath, block.Replace("    }\n    // ovs:enable-block", "    }\n\n" + BugMember + "    // ovs:enable-block", StringComparison.Ordinal));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.Blocked, report.ExitCode);
        Assert.Empty(report.PolicyViolations);
        var finding = Assert.Single(report.NewFindings);
        Assert.Equal(CalcPath, finding.Path);
        Assert.Equal(16, finding.Line);
    }

    [Fact]
    public async Task MultiLineCompileRemoveReturns3()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(
            "Lib/Lib.csproj",
            LibProject.Replace(
                "</Project>",
                "  <ItemGroup>\n    <Compile\n      Remove=\"Legacy/**\" />\n  </ItemGroup>\n</Project>",
                StringComparison.Ordinal));
        await temp.GitAsync("add", "Lib/Lib.csproj");

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.SilencingRouteAdded, violation.Kind);
        Assert.Equal("Lib/Lib.csproj", violation.Path);
    }

    [Fact]
    public async Task RemovedProjectFromSolutionReturns3()
    {
        using var temp = await CreateAsync();
        temp.WriteFile("App.slnx", Solution.Replace("  <Project Path=\"App/App.csproj\" />\n", string.Empty, StringComparison.Ordinal));
        await temp.GitAsync("add", "App.slnx");

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.SilencingRouteAdded, violation.Kind);
        Assert.Equal("App.slnx", violation.Path);
        Assert.Contains("App/App.csproj", violation.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BaselineGrowthReturns3()
    {
        // The agent writes a bug and re-creates the baseline so that it covers it.
        using var temp = await CreateAsync();
        temp.WriteFile(CalcPath, WithMember(CalcSource, BugMember));
        await CreateBaselineAsync(temp, expectedRows: 2);
        await temp.GitAsync("add", CalcPath, BaselinePath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.BaselineGrew, violation.Kind);
        Assert.Equal(BaselinePath, violation.Path);
    }

    [Fact]
    public async Task ConfigChangeReturns3()
    {
        using var temp = await CreateAsync();
        temp.WriteFile(".openvulscan.json", "{ \"solution\": \"App.slnx\", \"gate\": { \"rules\": [\"V3001\"] }, \"exclude\": [\"Lib/**\"] }\n");
        await temp.GitAsync("add", ".openvulscan.json");

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.ProtectedFileChanged, violation.Kind);
        Assert.Equal(".openvulscan.json", violation.Path);
    }

    [Fact]
    public async Task ConfigDeletionReturns3()
    {
        using var temp = await CreateAsync();
        await temp.GitAsync("rm", "-q", ".openvulscan.json");

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.ProtectedFileChanged, violation.Kind);
        Assert.Equal(".openvulscan.json", violation.Path);
    }

    [Fact]
    public async Task FindingAndViolationReportBothAndReturn3()
    {
        // The agent suppresses its own new bug: the directive is a violation and the added line stays unsuppressed (A3).
        using var temp = await CreateAsync();
        temp.WriteFile(
            CalcPath,
            WithMember(CalcSource, BugMember.Replace("        if", "        // ovs:disable-next-line V3001\n        if", StringComparison.Ordinal)));
        await temp.GitAsync("add", CalcPath);

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.SuppressionAdded, violation.Kind);
        Assert.Equal(15, violation.Line);
        var finding = Assert.Single(report.NewFindings);
        Assert.Equal(CalcPath, finding.Path);
        Assert.Equal(16, finding.Line);
    }

    [Fact]
    public async Task ConfigAddedOnUnbornBranchIsPolicyViolation()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile(".openvulscan.json", "{ \"solution\": \"App.slnx\", \"gate\": { \"rules\": [\"V3001\"] } }\n");
        temp.WriteFile(".gitignore", "bin/\nobj/\n");
        temp.WriteFile("App.slnx", "<Solution>\n  <Project Path=\"Lib/Lib.csproj\" />\n</Solution>\n");
        temp.WriteFile("Lib/Lib.csproj", LibProject);
        temp.WriteFile(CalcPath, "namespace Lib;\n\npublic class Calc\n{\n    public int Add(int x, int y) => x + y;\n}\n");
        await ProjectRestore.RunAsync(temp.Root, "App.slnx");
        await temp.GitAsync("add", "-A");

        var report = await RunGateAsync(temp, Options(temp));

        Assert.Equal(GateExitCode.PolicyViolation, report.ExitCode);
        var violation = Assert.Single(report.PolicyViolations);
        Assert.Equal(PolicyViolationKind.ProtectedFileChanged, violation.Kind);
        Assert.Equal(".openvulscan.json", violation.Path);
        Assert.Empty(report.NewFindings);
        Assert.Empty(report.CompileErrors);
        Assert.Null(report.Notice);
    }
}
