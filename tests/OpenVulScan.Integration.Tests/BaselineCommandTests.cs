using Xunit;

namespace OpenVulScan.Tests;

[Collection(MsBuildCollection.Name)]
public sealed class BaselineCommandTests : IDisposable
{
    private const string BaselineRelative = ".openvulscan/baseline.tsv";

    private readonly string _repo = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());

    private bool _restored;

    public BaselineCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        Directory.CreateDirectory(Path.Combine(_repo, "src"));
        File.WriteAllText(
            Path.Combine(_repo, "Synthetic.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n" +
            "</Project>");
    }

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    private string BaselineFullPath => Path.Combine(_repo, BaselineRelative);

    private void WriteConfig(string gateRules = "[]") =>
        File.WriteAllText(
            Path.Combine(_repo, ".openvulscan.json"),
            "{ \"solution\": \"Synthetic.csproj\", \"gate\": { \"rules\": " + gateRules + " } }");

    private void WriteSource(string fileName, string body) =>
        File.WriteAllText(Path.Combine(_repo, "src", fileName), body);

    private static string TwoV3001OneV3005(
        string secondCondition = "b == b", string kBody = "x = x;", string extraMember = "") =>
        "public class Test\n{\n" +
        "    private int x;\n" +
        "    public void M()\n    {\n        int a = 1;\n        if (a == a) { }\n    }\n" +
        "    public void N()\n    {\n        int b = 2;\n        if (" + secondCondition + ") { }\n    }\n" +
        "    public void K()\n    {\n        " + kBody + "\n    }\n" + extraMember + "}\n";

    private static string OneV3001(int leadingBlankLines = 0) =>
        "public class Test\n{\n    public void M()\n    {\n" +
        new string('\n', leadingBlankLines) +
        "        int a = 1;\n        if (a == a) { }\n    }\n}\n";

    private async Task<(int Exit, string Out, string Err)> RunAsync(
        BaselineOperation operation,
        string? rules = null,
        string? tags = null,
        string? path = null)
    {
        if (!_restored)
        {
            await ProjectRestore.RunAsync(_repo, "Synthetic.csproj").ConfigureAwait(false);
            _restored = true;
        }

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await BaselineCommandHandler.ExecuteAsync(
            new BaselineOptions(
                operation,
                path,
                null,
                CsvOption.Split(rules),
                CsvOption.Split(tags),
                _repo),
            output,
            error,
            CancellationToken.None).ConfigureAwait(false);
        return (exit, output.ToString(), error.ToString());
    }

    private List<string> Rows() =>
        File.ReadAllLines(BaselineFullPath)
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('#'))
            .ToList();

    [Fact]
    public async Task CreateUsesConfigSolutionBaselineAndGateRules()
    {
        WriteConfig("[\"V3001\"]");
        WriteSource("Test.cs", TwoV3001OneV3005());

        var (exit, _, err) = await RunAsync(BaselineOperation.Create);

        Assert.True(exit == 0, err);
        var rows = Rows();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.StartsWith("V3001\tsrc/Test.cs\t", r, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateRefusesWhenAnalysisHasFails()
    {
        WriteConfig();
        WriteSource("Test.cs", "public class Test\n{\n    public object M() => new NonExistent.Type();\n}\n");

        var (exit, _, _) = await RunAsync(BaselineOperation.Create);

        Assert.Equal(2, exit);
        Assert.False(File.Exists(BaselineFullPath));
    }

    [Fact]
    public async Task UpdateWithoutRulesReturns2()
    {
        WriteConfig();
        WriteSource("Test.cs", OneV3001());

        var (exit, _, err) = await RunAsync(BaselineOperation.Update);

        Assert.Equal(2, exit);
        Assert.Contains("--rules", err, StringComparison.Ordinal);
        Assert.False(File.Exists(BaselineFullPath));
    }

    [Fact]
    public async Task UpdateAddsOnlySelectedRulesAndKeepsOthers()
    {
        WriteConfig();
        WriteSource("Test.cs", TwoV3001OneV3005("b == 0"));
        Assert.Equal(0, (await RunAsync(BaselineOperation.Create, rules: "V3001,V3005")).Exit);
        var before = Rows();
        Assert.Equal(2, before.Count);

        // A new V3001 (b == b) and a new V3005 (y = y) appear; only V3001 is selected.
        WriteSource(
            "Test.cs",
            TwoV3001OneV3005(extraMember: "    private int y;\n    public void Z()\n    {\n        y = y;\n    }\n"));
        var (exit, _, err) = await RunAsync(BaselineOperation.Update, rules: "V3001");

        Assert.True(exit == 0, err);
        var rows = Rows();
        Assert.Equal(3, rows.Count);
        Assert.All(before, b => Assert.Contains(b, rows));
        Assert.Equal(2, rows.Count(r => r.StartsWith("V3001\t", StringComparison.Ordinal)));
        Assert.Single(rows, r => r.StartsWith("V3005\t", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PruneRemovesFixedEntriesOfAnalyzedRulesOnly()
    {
        WriteConfig();
        WriteSource("Test.cs", TwoV3001OneV3005());
        Assert.Equal(0, (await RunAsync(BaselineOperation.Create, rules: "V3001,V3005")).Exit);
        var v3005Row = Assert.Single(Rows(), r => r.StartsWith("V3005\t", StringComparison.Ordinal));
        Assert.Equal(3, Rows().Count);

        // A V3001 and the V3005 are both fixed, but only V3001 is analyzed.
        WriteSource("Test.cs", TwoV3001OneV3005("b == 0", "x = 1;"));
        var (exit, _, err) = await RunAsync(BaselineOperation.Prune, rules: "V3001");

        Assert.True(exit == 0, err);
        var rows = Rows();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, r => r.StartsWith("V3001\t", StringComparison.Ordinal));
        Assert.Equal(v3005Row, Assert.Single(rows, r => r.StartsWith("V3005\t", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PruneRefusesWhenTreeDoesNotCompile()
    {
        WriteConfig();
        WriteSource("Test.cs", OneV3001());
        Assert.Equal(0, (await RunAsync(BaselineOperation.Create, rules: "V3001")).Exit);
        var before = await File.ReadAllBytesAsync(BaselineFullPath);

        WriteSource("Test.cs", OneV3001().Replace("int a = 1;", "int a = 1", StringComparison.Ordinal));
        var (exit, _, err) = await RunAsync(BaselineOperation.Prune, rules: "V3001");

        Assert.Equal(2, exit);
        Assert.Contains("CS1002", err, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(BaselineFullPath));
    }

    [Fact]
    public async Task PruneLeavesMatchedRowsUnchanged()
    {
        WriteConfig();
        WriteSource("Test.cs", OneV3001());
        Assert.Equal(0, (await RunAsync(BaselineOperation.Create, rules: "V3001")).Exit);
        var before = await File.ReadAllBytesAsync(BaselineFullPath);

        WriteSource("Test.cs", OneV3001(leadingBlankLines: 5));
        var (exit, _, err) = await RunAsync(BaselineOperation.Prune, rules: "V3001");

        Assert.True(exit == 0, err);
        Assert.Equal(before, await File.ReadAllBytesAsync(BaselineFullPath));
    }

    [Fact]
    public async Task PruneRewritesOrphanPathAfterRename()
    {
        WriteConfig();
        WriteSource("Test.cs", OneV3001());
        Assert.Equal(0, (await RunAsync(BaselineOperation.Create, rules: "V3001")).Exit);
        var before = Rows();

        File.Move(Path.Combine(_repo, "src", "Test.cs"), Path.Combine(_repo, "src", "Renamed.cs"));
        var (exit, _, err) = await RunAsync(BaselineOperation.Prune, rules: "V3001");

        Assert.True(exit == 0, err);
        var rows = Rows();
        Assert.Equal(before.Count, rows.Count);
        Assert.StartsWith("V3001\tsrc/Renamed.cs\t", rows[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiffReportsNewAndStaleAndReturns1()
    {
        WriteConfig();
        WriteSource("Test.cs", OneV3001());
        Assert.Equal(0, (await RunAsync(BaselineOperation.Create, rules: "V3001")).Exit);

        WriteSource(
            "Test.cs",
            "public class Test\n{\n    public void M()\n    {\n        int c = 1;\n        if (c == c) { }\n    }\n}\n");
        var (exit, output, err) = await RunAsync(BaselineOperation.Diff, rules: "V3001");

        Assert.True(exit == 1, err);
        Assert.Contains("+ V3001 src/Test.cs:6:", output, StringComparison.Ordinal);
        Assert.Contains("- V3001 src/Test.cs:6", output, StringComparison.Ordinal);
    }
}
