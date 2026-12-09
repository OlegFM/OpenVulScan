using System.IO.Enumeration;

namespace OpenVulScan;

/// <summary>
/// Which paths a shell command or an edit must not touch: the gate's own configuration, pins, baseline and hooks.
/// This is a deny-list, so every comparison ignores case on every OS (macOS and Windows file systems do; over-matching
/// on Linux is the safe side).
/// </summary>
internal static class GuardedPaths
{
    private const StringComparison Comparison = StringComparison.OrdinalIgnoreCase;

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
    /// <c>.../hooks/pre-commit</c> file, a glob that could match one of them, or a symlink whose final target is one.
    /// </summary>
    public static bool IsGuarded(string fullPath, GuardContext context)
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        ArgumentNullException.ThrowIfNull(context);

        var path = Normalize(fullPath);
        if (path.AsSpan().IndexOfAny("*?[") >= 0)
        {
            return IsGlobGuarded(path, context);
        }

        if (IsLiteralGuarded(path, context))
        {
            return true;
        }

        var target = LinkTarget(fullPath);
        return target is not null && IsLiteralGuarded(Normalize(target), context);
    }

    private static bool IsLiteralGuarded(string path, GuardContext context)
    {
        if (path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => IsSegment(s, ".git") || IsSegment(s, ".husky")))
        {
            return true;
        }

        if (path.EndsWith("/hooks/pre-commit", Comparison))
        {
            return true;
        }

        var hooks = Normalize(context.HooksDirectory);
        if (string.Equals(path, hooks, Comparison) || path.StartsWith(hooks + "/", Comparison))
        {
            return true;
        }

        var root = Normalize(context.RepoRoot);
        var baseline = BaselineFullPath(context);
        var baselineDirectory = baseline[..baseline.LastIndexOf('/')];
        if (string.Equals(path, baselineDirectory, Comparison) && !string.Equals(path, root, Comparison))
        {
            return true;
        }

        var relative = RelativeTo(root, path);
        return relative is not null
            && (GateFileKinds.IsProtected(relative) || GateFileKinds.IsBaseline(relative, context.BaselinePath));
    }

    // A glob is guarded when its directory is, or when its name pattern matches a protected file, the baseline or an
    // existing NuGet.config in that directory (so "rm bin/*" and "rm /tmp/x/*" stay allowed).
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
            .Select(relative => Normalize(RepoPaths.ToFullPath(context.RepoRoot, relative)))
            .Append(BaselineFullPath(context));

        var root = Normalize(context.RepoRoot);
        var inRepo = string.Equals(directory, root, Comparison) || RelativeTo(root, directory + "/x") is not null;
        if (inRepo)
        {
            // A dot-directory glob (".g*", ".*") can match .git or .husky.
            if (namePattern.StartsWith('.')
                && (FileSystemName.MatchesSimpleExpression(namePattern, ".git", ignoreCase: true)
                    || FileSystemName.MatchesSimpleExpression(namePattern, ".husky", ignoreCase: true)))
            {
                return true;
            }

            candidates = candidates.Concat(ExistingNuGetConfigs(directory));
        }

        foreach (var candidate in candidates)
        {
            var candidateSlash = candidate.LastIndexOf('/');
            if (string.Equals(candidate[..candidateSlash], directory, Comparison)
                && FileSystemName.MatchesSimpleExpression(namePattern, candidate.AsSpan(candidateSlash + 1), ignoreCase: true))
            {
                return true;
            }
        }

        return false;
    }

    // Any casing of NuGet.config that exists in the directory ("nuget.config" is common on Linux).
    private static List<string> ExistingNuGetConfigs(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory)
                    .Select(Path.GetFileName)
                    .Where(name => string.Equals(name, GateFileKinds.NuGetConfigName, Comparison))
                    .Select(name => directory + "/" + name)
                    .ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string BaselineFullPath(GuardContext context) =>
        Normalize(RepoPaths.ToFullPath(context.RepoRoot, context.BaselinePath));

    // Case-insensitive on every OS, unlike RepoPaths.ToRepoRelative.
    private static string? RelativeTo(string root, string path) =>
        path.StartsWith(root + "/", Comparison) ? path[(root.Length + 1)..] : null;

    // Final target of an existing symlink (file or directory); null when there is none or it cannot be read.
    private static string? LinkTarget(string path)
    {
        try
        {
            var target = File.ResolveLinkTarget(path, returnFinalTarget: true)
                ?? Directory.ResolveLinkTarget(path, returnFinalTarget: true);
            return target?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsSegment(string segment, string name) => string.Equals(segment, name, Comparison);

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
    }
}
