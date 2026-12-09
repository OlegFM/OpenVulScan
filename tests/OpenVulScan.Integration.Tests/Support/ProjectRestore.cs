namespace OpenVulScan.Tests;

/// <summary>
/// <c>dotnet restore</c> for synthetic test projects: the loader reports an SDK-style project without
/// <c>project.assets.json</c> as V051 (ruling R64), so tests that expect a clean load restore first.
/// </summary>
internal static class ProjectRestore
{
    // MSBuildLocator sets the MSBuild paths in the test process; the child restore must resolve its own SDK. A
    // reused MSBuild node or build server would inherit the output pipes and keep them open after the restore exits.
    private static readonly Dictionary<string, string?> s_environment = new()
    {
        ["MSBUILD_EXE_PATH"] = null,
        ["MSBuildExtensionsPath"] = null,
        ["MSBuildSDKsPath"] = null,
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
    };

    /// <summary><c>dotnet restore <paramref name="target"/></c> in <paramref name="directory"/>; throws on failure.</summary>
    public static async Task RunAsync(string directory, string target)
    {
        var restore = await ProcessRunner
            .RunAsync(
                "dotnet",
                ["restore", target, "--disable-build-servers", "-nodeReuse:false"],
                directory,
                s_environment,
                CancellationToken.None)
            .ConfigureAwait(false);
        if (restore.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"dotnet restore failed ({restore.ExitCode}): {System.Text.Encoding.UTF8.GetString(restore.Stdout)}{restore.Stderr}");
        }
    }
}
