using Xunit;

namespace OpenVulScan.Tests;

/// <summary>
/// A committed solution that adopted the gate: <c>App.slnx</c> with <c>Lib/Lib.csproj</c> and <c>App/App.csproj</c>
/// (referencing Lib), <c>Lib/Calc.cs</c> with one legacy V3001 finding at line 10 (in the baseline) and a clean
/// <c>Add</c>, a clean <c>App/Program.cs</c>, <c>.gitignore</c> (<c>bin/</c>, <c>obj/</c>) and
/// <c>.openvulscan.json</c>. Restored with <c>dotnet restore</c>; the baseline has exactly one entry.
/// </summary>
internal static class GateSolutionFixture
{
    public const string CalcPath = "Lib/Calc.cs";

    /// <summary><c>if (a == a) { }</c> is line 10.</summary>
    public const string CalcSource =
        "namespace Lib;\n" +
        "\n" +
        "public class Calc\n" +
        "{\n" +
        "    public int Add(int x, int y) => x + y;\n" +
        "\n" +
        "    public void Legacy(int a)\n" +
        "    {\n" +
        "        // legacy\n" +
        "        if (a == a) { }\n" +
        "    }\n" +
        "}\n";

    /// <summary>A member with a V3001 finding on its third line.</summary>
    public const string BugMember = "    public void Fresh(int b)\n    {\n        if (b == b) { }\n    }\n";

    /// <summary>A human's member: a V3001 finding on its fourth line, suppressed by the line above it.</summary>
    public const string SuppressedMember =
        "    public void Checked(int b)\n" +
        "    {\n" +
        "        // ovs:disable-next-line V3001\n" +
        "        if (b == b) { }\n" +
        "    }\n";

    public const string ProgramSource = "System.Console.WriteLine(new Lib.Calc().Add(1, 2));\n";

    public const string LibProject =
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
        "  <PropertyGroup>\n" +
        "    <TargetFramework>net10.0</TargetFramework>\n" +
        "  </PropertyGroup>\n" +
        "</Project>\n";

    public const string Solution =
        "<Solution>\n" +
        "  <Project Path=\"Lib/Lib.csproj\" />\n" +
        "  <Project Path=\"App/App.csproj\" />\n" +
        "</Solution>\n";

    private const string AppProject =
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
        "  <PropertyGroup>\n" +
        "    <TargetFramework>net10.0</TargetFramework>\n" +
        "    <OutputType>Exe</OutputType>\n" +
        "  </PropertyGroup>\n" +
        "  <ItemGroup>\n" +
        "    <ProjectReference Include=\"../Lib/Lib.csproj\" />\n" +
        "  </ItemGroup>\n" +
        "</Project>\n";

    /// <param name="gateRules">The config's <c>gate.rules</c>; null means <c>["V3001"]</c>.</param>
    public static async Task<TempGitRepo> CreateAsync(IReadOnlyList<string>? gateRules = null)
    {
        var rules = gateRules ?? ["V3001"];
        var temp = await TempGitRepo.CreateAsync().ConfigureAwait(false);
        try
        {
            temp.WriteFile("App.slnx", Solution);
            temp.WriteFile("Lib/Lib.csproj", LibProject);
            temp.WriteFile("App/App.csproj", AppProject);
            temp.WriteFile(CalcPath, CalcSource);
            temp.WriteFile("App/Program.cs", ProgramSource);
            temp.WriteFile(".gitignore", "bin/\nobj/\n");
            temp.WriteFile(
                ".openvulscan.json",
                "{ \"solution\": \"App.slnx\", \"gate\": { \"rules\": ["
                + string.Join(", ", rules.Select(r => "\"" + r + "\"")) + "] } }\n");

            await ProjectRestore.RunAsync(temp.Root, "App.slnx").ConfigureAwait(false);
            await CreateBaselineAsync(temp, expectedRows: 1).ConfigureAwait(false);
            await temp.CommitAllAsync("init").ConfigureAwait(false);
            return temp;
        }
        catch
        {
            temp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// <c>ovs baseline create --rules V3001</c> on the working tree (explicit rules: the config's gate rules may be
    /// deliberately invalid in a test); throws unless it succeeds with <paramref name="expectedRows"/> rows.
    /// </summary>
    public static async Task CreateBaselineAsync(TempGitRepo temp, int expectedRows)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await BaselineCommandHandler.ExecuteAsync(
            new BaselineOptions(BaselineOperation.Create, null, null, ["V3001"], [], temp.Root),
            output,
            error,
            CancellationToken.None).ConfigureAwait(false);
        var rows = (await File.ReadAllLinesAsync(Path.Combine(temp.Root, ".openvulscan", "baseline.tsv")).ConfigureAwait(false))
            .Count(line => line.Length > 0 && !line.StartsWith('#'));
        if (exit != 0 || rows != expectedRows)
        {
            throw new InvalidOperationException($"baseline create: exit {exit}, {rows} rows: {output}{error}");
        }
    }

    /// <summary>A human's commit of everything: <c>git commit --no-verify</c> (spec 6.7).</summary>
    public static async Task HumanCommitAsync(TempGitRepo temp, string message)
    {
        await temp.GitAsync("add", "-A").ConfigureAwait(false);
        await temp.GitAsync("commit", "-q", "--no-verify", "-m", message).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the gate and asserts that it changed neither the working tree nor the index. The design-time build's
    /// intermediates under <c>obj/Debug/</c> are not compared: MSBuild regenerates <c>*.AssemblyInfo.cs</c> whenever
    /// HEAD moves (the commit id is part of the informational version), as in any IDE. Restore outputs
    /// (<c>obj/project.assets.json</c>, <c>obj/*.nuget.*</c>) are compared.
    /// </summary>
    public static async Task<GateReport> RunGateAsync(
        TempGitRepo temp,
        GateOptions options,
        Func<AnalysisRequest, CancellationToken, Task<AnalysisResult>>? analyze = null)
    {
        var tree = HashSources(temp);
        var index = await temp.GitAsync("diff", "--cached", "--name-status").ConfigureAwait(false);

        var report = await GateRunner
            .RunAsync(options, analyze ?? AnalysisRunner.RunAsync, CancellationToken.None)
            .ConfigureAwait(false);

        var after = HashSources(temp);
        var changed = string.Join(
            ", ", tree.Keys.Union(after.Keys).Where(path => tree.GetValueOrDefault(path) != after.GetValueOrDefault(path)));
        Assert.True(changed.Length == 0, "the gate run changed the working tree: " + changed);
        Assert.Equal(index, await temp.GitAsync("diff", "--cached", "--name-status").ConfigureAwait(false));
        return report;
    }

    /// <summary><paramref name="source"/> with <paramref name="member"/> (indented lines) added before the last brace.</summary>
    public static string WithMember(string source, string member) =>
        source[..source.LastIndexOf('}')] + "\n" + member + "}\n";

    private static Dictionary<string, string> HashSources(TempGitRepo temp) =>
        temp.HashWorkingTree()
            .Where(file => !("/" + file.Key).Contains("/obj/Debug/", StringComparison.Ordinal))
            .ToDictionary(file => file.Key, file => file.Value, StringComparer.Ordinal);
}

/// <summary>The real analysis, counting its calls.</summary>
internal sealed class CountingAnalysis
{
    public int Calls { get; private set; }

    public Task<AnalysisResult> RunAsync(AnalysisRequest request, CancellationToken ct)
    {
        Calls++;
        return AnalysisRunner.RunAsync(request, ct);
    }
}
