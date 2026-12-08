namespace OpenVulScan;

/// <summary>Repository-root discovery and repo-relative path conversion.</summary>
internal static class RepoPaths
{
    private static readonly StringComparison s_comparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>OrdinalIgnoreCase on Windows, Ordinal elsewhere.</summary>
    public static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Walks up from <paramref name="startDirectory"/> to the first directory containing <c>.git</c>
    /// (a directory, or a file in linked worktrees). Returns null when there is none.
    /// </summary>
    public static string? FindRoot(string startDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(startDirectory);

        for (var dir = new DirectoryInfo(Path.GetFullPath(startDirectory)); dir is not null; dir = dir.Parent)
        {
            var git = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
            {
                return dir.FullName;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns <paramref name="fullPath"/> relative to <paramref name="root"/> with <c>/</c> separators,
    /// or null when it lies outside the root.
    /// </summary>
    public static string? ToRepoRelative(string root, string fullPath)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(fullPath);
        var prefix = rootFull + Path.DirectorySeparatorChar;

        if (!full.StartsWith(prefix, s_comparison))
        {
            return null;
        }

        return full[prefix.Length..].Replace('\\', '/');
    }

    public static string ToFullPath(string root, string repoRelativePath) =>
        Path.GetFullPath(Path.Combine(root, repoRelativePath.Replace('/', Path.DirectorySeparatorChar)));
}
