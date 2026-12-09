using System.IO.Enumeration;

namespace OpenVulScan;

/// <summary>
/// Guarded files a recursive listing can meet (<c>Get-ChildItem -Recurse -Filter *.tmp | Remove-Item</c>). The guard does
/// not walk the tree: it decides by the names on the way to the guarded files below the listed directory.
/// </summary>
internal static partial class GuardedPaths
{
    // Names of files inside .git, .husky and a hooks directory: the hooks, husky's script, git's own files and the shapes of
    // its object and pack names. Representative, not complete: a pattern that matches none of them is taken not to reach
    // them (rulings R85, R86; the commit gate and CI stay authoritative).
    private static readonly string[] s_gitDirectoryNames =
    [
        "pre-commit", "pre-push", "commit-msg", "prepare-commit-msg", "post-commit", "post-checkout", "post-merge",
        "pre-rebase", "pre-merge-commit", "post-rewrite", "pre-receive", "update", "post-update", "pre-commit.sample",
        "husky.sh", "h", "_", ".gitignore", "config", "HEAD", "ORIG_HEAD", "FETCH_HEAD", "COMMIT_EDITMSG", "index",
        "index.lock", "packed-refs", "description", "exclude", "main", "master",
        "pack-0123456789abcdef0123456789abcdef01234567.pack", "pack-0123456789abcdef0123456789abcdef01234567.idx",
        "0123456789abcdef0123456789abcdef012345",
    ];

    /// <summary>
    /// Whether a recursive listing of <paramref name="directoryToken"/> with <paramref name="namePattern"/> may meet a
    /// guarded file. A listing matches names at every depth, and a matching directory brings its contents (PowerShell
    /// does so with a wildcard leaf, Remove-Item -Recurse with a matching directory), so the pattern is matched against
    /// every name on the way from the directory to each guarded location below it: the protected files, the baseline,
    /// the repository's .git, .husky and NuGet.config, the hooks directory, and the files inside those directories. A
    /// directory inside the repository adds a NuGet.config that exists in it; deeper ones and nested repositories are
    /// not looked for (the tree is not walked; residual R7). A path that cannot be placed (unusable, network) fails closed.
    /// </summary>
    public static bool AnyGuardedBelow(string directoryToken, string namePattern, string cwd, GuardContext context)
    {
        ArgumentNullException.ThrowIfNull(directoryToken);
        ArgumentNullException.ThrowIfNull(namePattern);
        ArgumentNullException.ThrowIfNull(context);
        GuardDeadline.Check();

        var full = Resolve(directoryToken, cwd);
        if (full is null)
        {
            return true;
        }

        // A wildcard ("*.orig", "src/*/bin") lists below its matches, all of them below the directory in front of the
        // first wildcard segment: that directory stands in for it (more files, the safe side).
        var normalized = NormalizeDevicePath(Normalize(full));
        if (IsNetworkPath(normalized))
        {
            return true;
        }

        var segments = normalized.Split('/');
        var wildcard = Array.FindIndex(segments, segment => segment.AsSpan().IndexOfAny("*?[{") >= 0);
        var directory = wildcard < 0 ? normalized : string.Join('/', segments.Take(wildcard));
        var prefix = directory.EndsWith('/') ? directory : directory + "/"; // "C:/" and "/" are roots already
        bool InOrBelow(string location) => string.Equals(location, directory, Comparison) || location.StartsWith(prefix, Comparison);

        var root = Normalize(context.RepoRoot);
        string[] gitDirectories = [root + "/.git", root + "/.husky", Normalize(context.HooksDirectory)];
        var locations = GateFileKinds.ProtectedFiles
            .Select(relative => Normalize(RepoPaths.ToFullPath(context.RepoRoot, relative)))
            .Append(BaselineFullPath(context))
            .Append(root + "/" + GateFileKinds.NuGetConfigName)
            .Concat(gitDirectories)
            .Where(location => location.StartsWith(prefix, Comparison));
        var names = locations.SelectMany(location => location[prefix.Length..].Split('/')).ToList();
        if (gitDirectories.Any(InOrBelow))
        {
            names.AddRange(s_gitDirectoryNames);
        }
        else if (ExistingNuGetConfigs(directory).Count > 0)
        {
            names.Add(GateFileKinds.NuGetConfigName); // as for a glob (R76)
        }

        var simple = SimplifyBracketClasses(namePattern);
        return names.Exists(name => name.Length > 0 && FileSystemName.MatchesSimpleExpression(simple, name, ignoreCase: true));
    }
}
