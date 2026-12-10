namespace OpenVulScan;

/// <summary>How <see cref="SilencingScanner"/> reads a file.</summary>
internal enum GateFileCategory
{
    Other,
    CSharp,

    /// <summary><c>*.csproj *.props *.targets *.csproj.user *.projitems</c>.</summary>
    MsBuildXml,
    Slnx,
    Sln,
}

/// <summary>
/// Path classification for the commit gate. Paths are repo-relative with <c>/</c>; names and extensions compare
/// case-insensitively (a case variant is the same file on Windows and macOS).
/// </summary>
internal static class GateFileKinds
{
    public const string ConfigPath = ".openvulscan.json";
    public const string GlobalJsonPath = "global.json";
    public const string ToolManifestPath = ".config/dotnet-tools.json";

    /// <summary>The manifest <c>dotnet tool install</c> creates next to <c>.git</c> by default since .NET 10.</summary>
    public const string RootToolManifestPath = "dotnet-tools.json";

    /// <summary>Both repo-root tool manifests the SDK reads; either may pin ovs.</summary>
    public static IReadOnlyList<string> ToolManifestPaths { get; } = [ToolManifestPath, RootToolManifestPath];

    public const string ToolManifestKey = "openvulscan.cli";

    private static readonly string[] s_msBuildXmlSuffixes = [".csproj", ".props", ".targets", ".csproj.user", ".projitems"];

    private static readonly string[] s_evaluationFiles =
    [
        "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "NuGet.config",
    ];

    /// <summary>Package sources and restore settings; protected in every directory (ruling R28).</summary>
    public const string NuGetConfigName = "NuGet.config";

    /// <summary>Repo-root files only a human may change: the gate config, the SDK pin and the tool manifests.</summary>
    public static IReadOnlyList<string> ProtectedFiles { get; } = [ConfigPath, GlobalJsonPath, .. ToolManifestPaths];

    public static bool IsCSharp(string path) => GetCategory(path) == GateFileCategory.CSharp;

    /// <summary>
    /// Project, solution and MSBuild files (<c>*.csproj *.sln *.slnx *.props *.targets *.csproj.user *.projitems</c>)
    /// and <c>global.json</c> in any directory.
    /// </summary>
    public static bool IsProjectOrBuildFile(string path) =>
        GetCategory(path) is GateFileCategory.MsBuildXml or GateFileCategory.Slnx or GateFileCategory.Sln
        || string.Equals(FileName(path), GlobalJsonPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Files MSBuild or the SDK resolver read by name while evaluating any project below them.</summary>
    public static bool IsEvaluationFile(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        return s_evaluationFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary><see cref="ProtectedFiles"/> and every <c>NuGet.config</c>.</summary>
    public static bool IsProtected(string path) =>
        ProtectedFiles.Any(p => SamePath(p, path))
        || string.Equals(FileName(path), NuGetConfigName, StringComparison.OrdinalIgnoreCase);

    public static bool IsToolManifest(string path) => ToolManifestPaths.Any(p => SamePath(p, path));

    public static bool IsBaseline(string path, string baselinePath) => SamePath(path, baselinePath);

    /// <summary>C#, project/build, protected or baseline: a change to any other file cannot affect the gate.</summary>
    public static bool IsGateRelevant(string path, string baselinePath) =>
        IsCSharp(path) || IsProjectOrBuildFile(path) || IsProtected(path) || IsBaseline(path, baselinePath);

    public static GateFileCategory GetCategory(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return GateFileCategory.CSharp;
        }

        if (path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            return GateFileCategory.Slnx;
        }

        if (path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
        {
            return GateFileCategory.Sln;
        }

        return s_msBuildXmlSuffixes.Any(s => path.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            ? GateFileCategory.MsBuildXml
            : GateFileCategory.Other;
    }

    /// <summary>Repo-relative path equality: <c>\</c> counts as <c>/</c>, a leading <c>./</c> is ignored, case-insensitive.</summary>
    public static bool SamePath(string? left, string? right) =>
        left is not null && right is not null
        && string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    private static string FileName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var normalized = path.Replace('\\', '/');
        return normalized[(normalized.LastIndexOf('/') + 1)..];
    }
}
