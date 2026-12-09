using System.IO.Enumeration;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// Which paths a shell command or an edit must not touch: the gate's own configuration, pins, baseline and hooks.
/// This is a deny-list, so every comparison ignores case on every OS (macOS and Windows file systems do; over-matching
/// on Linux is the safe side).
/// </summary>
internal static partial class GuardedPaths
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
    /// A command word as a path: its brace alternatives are expanded on the raw word first, then each is resolved and
    /// checked ("{x/../,a}global.json" is "x/../global.json" and "aglobal.json"; resolving first would drop "{x/.." and
    /// leave ",a}global.json"). Past the brace cap the word cannot be checked: <see cref="ShellUncheckableException"/>.
    /// </summary>
    public static bool IsGuardedToken(string token, string cwd, GuardContext context)
    {
        ArgumentNullException.ThrowIfNull(token);
        GuardDeadline.Check();
        var alternatives = ShellBraces.Expand(token)
            ?? throw new ShellUncheckableException("the guard could not check a path with this many brace alternatives");

        foreach (var alternative in alternatives)
        {
            var full = Resolve(alternative, cwd);
            if (full is not null && IsGuarded(full, context))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True for a protected file, the baseline, anything under the hooks directory, <c>.git/</c> or <c>.husky/</c>, a
    /// <c>.../hooks/pre-commit</c> file, a glob (<c>* ? [...]</c>, <c>{a,b}</c>) that could match one of them, or a
    /// symlink whose final target is one.
    /// </summary>
    public static bool IsGuarded(string fullPath, GuardContext context)
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        ArgumentNullException.ThrowIfNull(context);

        var path = Normalize(fullPath);
        if (!path.Contains('{', StringComparison.Ordinal))
        {
            return IsExpandedGuarded(path, context);
        }

        // A full path built from a word ("dir/" + a source name) may still name several; past the cap: guarded.
        var alternatives = ShellBraces.Expand(path);
        return alternatives is null || alternatives.Any(a => IsExpandedGuarded(Normalize(FullPathOrSelf(a)), context));
    }

    /// <summary>
    /// A UNC or device path (<c>//host/share</c>, <c>\\host\share</c>): the guard decides by name only and never touches
    /// the file system there (a lookup on another host can take seconds).
    /// </summary>
    public static bool IsNetworkPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Replace('\\', '/').StartsWith("//", StringComparison.Ordinal);
    }

    private static bool IsExpandedGuarded(string path, GuardContext context)
    {
        path = CanonicalizeWindows(path, context);
        if (path.AsSpan().IndexOfAny("*?[") >= 0)
        {
            return IsGlobGuarded(path, context);
        }

        if (IsLiteralGuarded(path, context))
        {
            return true;
        }

        var real = IsNetworkPath(path) ? null : ResolveLinks(path);
        return real is not null && !string.Equals(real, path, StringComparison.Ordinal) && IsLiteralGuarded(real, context);
    }

    // Windows names a file in more ways than its path says: "\\?\X:\" and "\\.\X:\" device prefixes and the "\\localhost\X$\"
    // admin share (rewritten to "X:/"; the admin share of any other host is uncheckable), an "X:" segment after the first
    // ("\??\X:\", the NT object prefix, resolves to "C:/??/X:/"; uncheckable), "file::$DATA" (alternate data stream: the stream part is cut off and the file
    // checked), "file." and "file " (trailing dots and spaces are dropped), "GLOBAL~1.JSO" (8.3 short name). A short name
    // cannot be told from the real name without the file system, so a "~<digit>" segment below the repository root is
    // uncheckable (deny) when that path exists; outside the root only a path that could be an alias of the root or of the
    // hooks directory is (CI temp directories often have a short name: "RUNNER~1"). Everything is judged on the cleaned
    // segments.
    private static string CanonicalizeWindows(string path, GuardContext context)
    {
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        var segments = NormalizeDevicePath(path).Split('/');
        var driveSegments = IsDrive(segments[0]) ? 1 : 0;
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (i > 0 && IsDrive(segment))
            {
                throw new ShellUncheckableException("the guard cannot check a path with a drive in the middle");
            }

            if (i >= driveSegments)
            {
                var colon = segment.IndexOf(':', StringComparison.Ordinal);
                if (colon >= 0)
                {
                    segment = colon > 0 ? segment[..colon] : segment.Replace(':', '_');
                }
            }

            var trimmed = segment.TrimEnd('.', ' ');
            segments[i] = trimmed.Length > 0 ? trimmed : segment;
        }

        var cleaned = string.Join('/', segments);
        var root = Normalize(context.RepoRoot);
        var rootSegments = root.Split('/');
        var underRoot = cleaned.StartsWith(root + "/", Comparison);
        if ((!underRoot && CouldAliasRoot(segments, rootSegments))
            || CouldAliasRoot(segments, Normalize(context.HooksDirectory).Split('/')))
        {
            throw new ShellUncheckableException("the guard cannot check a path that may be a short name of the repository");
        }

        if (underRoot && !IsNetworkPath(cleaned))
        {
            for (var i = rootSegments.Length; i < segments.Length; i++)
            {
                if (HasShortNameMark(segments[i]) && ExistsOnDisk(string.Join('/', segments.Take(i + 1))))
                {
                    throw new ShellUncheckableException("the guard cannot check a path with an 8.3 short name");
                }
            }
        }

        return cleaned;
    }

    /// <summary>
    /// Windows only: <c>//?/X:/</c> and <c>//./X:/</c> become <c>X:/</c>, <c>//?/UNC/</c> becomes <c>//</c>, and the admin
    /// share of this machine (<c>//localhost/X$/</c>) becomes <c>X:/</c>; any other device path, and the admin share of any
    /// other host (which may be this machine under another name: "127.0.0.2", "localhost.", a DNS alias), is uncheckable.
    /// The NT object prefix <c>\??\</c> is <c>\\?\</c> to Windows: <c>/??/</c> and, made full, <c>X:/??/</c> are read as
    /// <c>//?/</c>; a <c>??</c> segment anywhere else but last (a glob there) is uncheckable.
    /// </summary>
    internal static string NormalizeDevicePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        path = NtObjectPrefix(path);
        if (!path.StartsWith("//", StringComparison.Ordinal))
        {
            return path;
        }

        if (path.StartsWith("//?/", StringComparison.Ordinal) || path.StartsWith("//./", StringComparison.Ordinal))
        {
            var rest = path[4..];
            if (rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && (rest.Length == 2 || rest[2] == '/'))
            {
                return rest;
            }

            if (!rest.StartsWith("UNC/", StringComparison.OrdinalIgnoreCase))
            {
                throw new ShellUncheckableException("the guard cannot check a device path");
            }

            path = "//" + rest[4..];
        }

        var segments = path[2..].Split('/', 3);
        var isThisMachine = segments[0].Equals("localhost", Comparison) || segments[0] == "127.0.0.1"
            || segments[0].Equals(Environment.MachineName, Comparison);
        var adminShare = segments.Length > 1 && segments[1].Length == 2 && char.IsAsciiLetter(segments[1][0]) && segments[1][1] == '$';
        if (adminShare && isThisMachine)
        {
            return segments[1][0] + ":" + (segments.Length > 2 ? "/" + segments[2] : string.Empty);
        }

        return adminShare ? throw new ShellUncheckableException("the guard cannot check an admin share of another host") : path;
    }

    private static string NtObjectPrefix(string path)
    {
        if (path.StartsWith("/??/", StringComparison.Ordinal))
        {
            return "//?/" + path[4..];
        }

        if (path.Length > 6 && IsDrive(path[..2]) && path.AsSpan(2).StartsWith("/??/", StringComparison.Ordinal))
        {
            return "//?/" + path[6..];
        }

        return path.Contains("/??/", StringComparison.Ordinal)
            ? throw new ShellUncheckableException("the guard cannot check a path with a \"??\" segment")
            : path;
    }

    private static bool IsDrive(string segment) => segment.Length == 2 && char.IsAsciiLetter(segment[0]) && segment[1] == ':';

    private static bool CouldAliasRoot(string[] segments, string[] rootSegments)
    {
        if (segments.Length < rootSegments.Length)
        {
            return false;
        }

        var shortName = false;
        for (var i = 0; i < rootSegments.Length; i++)
        {
            if (string.Equals(segments[i], rootSegments[i], Comparison))
            {
                continue;
            }

            if (!HasShortNameMark(segments[i]))
            {
                return false;
            }

            shortName = true;
        }

        return shortName;
    }

    private static bool ExistsOnDisk(string path)
    {
        try
        {
            return Directory.Exists(path) || File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool HasShortNameMark(string segment)
    {
        var tilde = segment.IndexOf('~', StringComparison.Ordinal);
        while (tilde >= 0 && tilde + 1 < segment.Length)
        {
            if (char.IsAsciiDigit(segment[tilde + 1]))
            {
                return true;
            }

            tilde = segment.IndexOf('~', tilde + 1);
        }

        return false;
    }

    /// <summary>
    /// The path (<c>/</c>-separated, full) with every symlink or junction of it and of its existing ancestor directories
    /// followed. Past 256 segments it cannot be resolved: <see cref="ShellUncheckableException"/>.
    /// </summary>
    internal static string ResolveLinks(string path)
    {
        var parts = path.Split('/');
        if (parts.Length > 256)
        {
            throw new ShellUncheckableException("the guard could not resolve a path with this many segments");
        }

        var current = new StringBuilder(parts[0]);
        for (var i = 1; i < parts.Length; i++)
        {
            GuardDeadline.Check();
            if (parts[i].Length == 0)
            {
                if (i == 1 && parts[0].Length == 0)
                {
                    current.Append('/'); // a leading "//" stays
                }

                continue;
            }

            current.Append('/').Append(parts[i]);
            var target = LinkTarget(current.ToString());
            if (target is not null)
            {
                current.Clear().Append(Normalize(target));
            }
        }

        return current.ToString();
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
    // existing NuGet.config in that directory (so "rm bin/*" and "rm /tmp/x/*" stay allowed). Bracket classes are read
    // as "?" (FileSystemName knows only * and ?; matching more is the safe side). Globs in a directory segment are an
    // accepted residual (R76).
    private static bool IsGlobGuarded(string pattern, GuardContext context)
    {
        var slash = pattern.LastIndexOf('/');
        if (slash < 0)
        {
            return true; // not a full path, so it cannot be placed: fail closed
        }

        var directory = pattern[..slash];
        var originalName = pattern[(slash + 1)..];
        var namePattern = SimplifyBracketClasses(originalName);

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
            // A dot-directory glob (".g*", ".*", "[.]git") can match .git or .husky; "*" alone skips dot entries.
            if ((originalName.StartsWith('.') || originalName.StartsWith('['))
                && (FileSystemName.MatchesSimpleExpression(namePattern, ".git", ignoreCase: true)
                    || FileSystemName.MatchesSimpleExpression(namePattern, ".husky", ignoreCase: true)))
            {
                return true;
            }

            candidates = candidates.Concat(IsNetworkPath(directory) ? [] : ExistingNuGetConfigs(directory));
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

    // "[abc]", "[!.]", "[]x]" become "?"; an unclosed "[" stays literal.
    private static string SimplifyBracketClasses(string pattern)
    {
        var result = new StringBuilder(pattern.Length);
        var lastClose = pattern.LastIndexOf(']');
        for (var i = 0; i < pattern.Length; i++)
        {
            var close = pattern[i] == '[' && i < lastClose ? BracketClassEnd(pattern, i) : -1;
            if (close < 0)
            {
                result.Append(pattern[i]);
            }
            else
            {
                result.Append('?');
                i = close;
            }
        }

        return result.ToString();
    }

    // The "]" that closes a class opened at "[": a "]" right after "[" or "[!" / "[^" belongs to the class.
    private static int BracketClassEnd(string pattern, int open)
    {
        var i = open + 1;
        i += i < pattern.Length && pattern[i] is '!' or '^' ? 1 : 0;
        i += i < pattern.Length && pattern[i] == ']' ? 1 : 0;
        return i < pattern.Length ? pattern.IndexOf(']', i) : -1;
    }

    // An expanded alternative may contain ".." segments ("{../global,x}.json").
    private static string FullPathOrSelf(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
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
