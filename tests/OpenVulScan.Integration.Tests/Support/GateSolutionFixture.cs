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

    // MSBuildLocator sets the MSBuild paths in the test process; the child restore must resolve its own SDK. A
    // reused MSBuild node or build server would inherit the output pipes and keep them open after the restore exits.
    private static readonly Dictionary<string, string?> s_restoreEnvironment = new()
    {
        ["MSBUILD_EXE_PATH"] = null,
        ["MSBuildExtensionsPath"] = null,
        ["MSBuildSDKsPath"] = null,
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
    };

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

            var restore = await ProcessRunner
                .RunAsync(
                    "dotnet",
                    ["restore", "App.slnx", "--disable-build-servers", "-nodeReuse:false"],
                    temp.Root,
                    s_restoreEnvironment,
                    CancellationToken.None)
                .ConfigureAwait(false);
            if (restore.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"dotnet restore failed ({restore.ExitCode}): {Utf8(restore.Stdout)}{restore.Stderr}");
            }

            // Explicit rules: the config's gate rules may be deliberately invalid in a test.
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = await BaselineCommandHandler.ExecuteAsync(
                new BaselineOptions(BaselineOperation.Create, null, null, ["V3001"], [], temp.Root),
                output,
                error,
                CancellationToken.None).ConfigureAwait(false);
            var rows = (await File.ReadAllLinesAsync(Path.Combine(temp.Root, ".openvulscan", "baseline.tsv")).ConfigureAwait(false))
                .Count(line => line.Length > 0 && !line.StartsWith('#'));
            if (exit != 0 || rows != 1)
            {
                throw new InvalidOperationException($"baseline create: exit {exit}, {rows} rows: {output}{error}");
            }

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

    private static string Utf8(byte[] bytes) => System.Text.Encoding.UTF8.GetString(bytes);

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
