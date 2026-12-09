using System.IO.Enumeration;

namespace OpenVulScan;

/// <summary>Which paths a shell command or an edit must not touch: the gate's own configuration, pins, baseline and hooks.</summary>
internal static class GuardedPaths
{
    private static readonly bool s_ignoreCase = OperatingSystem.IsWindows();

    private static readonly StringComparison s_comparison =
        s_ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Full path of <paramref name="token"/> (quotes stripped, <c>\</c> read as <c>/</c>) against <paramref name="cwd"/>,
    /// or null when the token is not a usable path.
    /// </summary>
    public static string? Resolve(string token, string cwd)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(cwd);

        var path = token.Trim('\'', '"').Replace('\\', '/');
        if (path.Length == 0)
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path, cwd);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// True for a protected file, the baseline, anything under the hooks directory, <c>.git/</c> or <c>.husky/</c>, a
    /// <c>.../hooks/pre-commit</c> file, or a glob that could match one of them.
    /// </summary>
    public static bool IsGuarded(string fullPath, GuardContext context)
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        ArgumentNullException.ThrowIfNull(context);

        var path = Normalize(fullPath);
        return path.AsSpan().IndexOfAny("*?[") >= 0
            ? IsGlobGuarded(path, context)
            : IsLiteralGuarded(path, context);
    }

    private static bool IsLiteralGuarded(string path, GuardContext context)
    {
        if (path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => IsSegment(s, ".git") || IsSegment(s, ".husky")))
        {
            return true;
        }

        if (path.EndsWith("/hooks/pre-commit", s_comparison))
        {
            return true;
        }

        var hooks = Normalize(context.HooksDirectory);
        if (string.Equals(path, hooks, s_comparison) || path.StartsWith(hooks + "/", s_comparison))
        {
            return true;
        }

        var baselineDirectory = Normalize(Path.GetDirectoryName(RepoPaths.ToFullPath(context.RepoRoot, context.BaselinePath)) ?? string.Empty);
        if (string.Equals(path, baselineDirectory, s_comparison) && !string.Equals(path, Normalize(context.RepoRoot), s_comparison))
        {
            return true;
        }

        var relative = RepoPaths.ToRepoRelative(context.RepoRoot, path);
        return relative is not null
            && (GateFileKinds.IsProtected(relative) || GateFileKinds.IsBaseline(relative, context.BaselinePath));
    }

    private static bool IsGlobGuarded(string pattern, GuardContext context)
    {
        var slash = pattern.LastIndexOf('/');
        var directory = pattern[..slash];
        var namePattern = pattern[(slash + 1)..];

        if (IsLiteralGuarded(directory + "/x", context))
        {
            return true;
        }

        var candidates = GateFileKinds.ProtectedFiles
            .Append(context.BaselinePath)
            .Select(relative => Normalize(RepoPaths.ToFullPath(context.RepoRoot, relative)))
            .Append(directory + "/" + GateFileKinds.NuGetConfigName);

        foreach (var candidate in candidates)
        {
            var candidateSlash = candidate.LastIndexOf('/');
            if (string.Equals(candidate[..candidateSlash], directory, s_comparison)
                && FileSystemName.MatchesSimpleExpression(namePattern, candidate.AsSpan(candidateSlash + 1), s_ignoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSegment(string segment, string name) => string.Equals(segment, name, s_comparison);

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
    }
}
