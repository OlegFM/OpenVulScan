namespace OpenVulScan.Tests;

/// <summary>
/// A gate-adopted repository that is never loaded by MSBuild (tests pass a fake analysis): <c>.openvulscan.json</c>
/// (<c>gate.rules: [V3001]</c>), <c>App.slnx</c>, <c>App/App.csproj</c> and <c>App/A.cs</c> committed, then a staged
/// edit of <c>App/A.cs</c>. Not restored.
/// </summary>
internal static class LightGateRepo
{
    public const string ASource = "class A\n{\n}\n";

    public static async Task<TempGitRepo> CreateAsync()
    {
        var temp = await CreateCommittedAsync().ConfigureAwait(false);
        try
        {
            temp.WriteFile("App/A.cs", "class A\n{\n    int x;\n}\n");
            await temp.GitAsync("add", "App/A.cs").ConfigureAwait(false);
            return temp;
        }
        catch
        {
            temp.Dispose();
            throw;
        }
    }

    /// <summary>The committed files with nothing staged.</summary>
    public static async Task<TempGitRepo> CreateCommittedAsync()
    {
        var temp = await TempGitRepo.CreateAsync().ConfigureAwait(false);
        try
        {
            temp.WriteFile(".openvulscan.json", "{ \"solution\": \"App.slnx\", \"gate\": { \"rules\": [\"V3001\"] } }\n");
            temp.WriteFile("App.slnx", "<Solution>\n  <Project Path=\"App/App.csproj\" />\n</Solution>\n");
            temp.WriteFile(
                "App/App.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n"
                + "  </PropertyGroup>\n</Project>\n");
            temp.WriteFile("App/A.cs", ASource);
            await temp.CommitAllAsync("init").ConfigureAwait(false);
            return temp;
        }
        catch
        {
            temp.Dispose();
            throw;
        }
    }

    /// <summary>A load that found nothing in <c>App/A.cs</c>.</summary>
    public static AnalysisResult CleanResult(TempGitRepo temp) =>
        new(
            [],
            [],
            RuleRegistryFactory.CreateFromBaseDirectory(),
            [],
            AnalyzedFilePaths: new HashSet<string>(RepoPaths.PathComparer) { Path.GetFullPath(Path.Combine(temp.Root, "App", "A.cs")) });
}
