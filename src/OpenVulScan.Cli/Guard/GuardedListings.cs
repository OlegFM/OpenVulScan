using System.IO.Enumeration;

namespace OpenVulScan;

/// <summary>
/// Guarded files a recursive listing can meet (<c>Get-ChildItem -Recurse -Filter *.tmp | Remove-Item</c>). The guard does
/// not walk the tree: it decides by the names guarded files have below the listed directory.
/// </summary>
internal static partial class GuardedPaths
{
    // Names of files inside .git, .husky and a hooks directory: the hooks, husky's script, git's own files and the shapes of
    // its object and pack names. Representative, not complete: a pattern that matches none of them is taken not to reach
    // them (ruling R85; the commit gate and CI stay authoritative).
    private static readonly string[] s_gitDirectoryNames =
    [
        "pre-commit", "pre-push", "commit-msg", "prepare-commit-msg", "post-commit", "post-checkout", "post-merge",
        "pre-rebase", "pre-merge-commit", "post-rewrite", "pre-receive", "update", "post-update", "pre-commit.sample",
        "husky.sh", "h", ".gitignore", "config", "HEAD", "ORIG_HEAD", "FETCH_HEAD", "COMMIT_EDITMSG", "index", "index.lock",
        "packed-refs", "description", "exclude", "main", "master",
        "pack-0123456789abcdef0123456789abcdef01234567.pack", "pack-0123456789abcdef0123456789abcdef01234567.idx",
        "0123456789abcdef0123456789abcdef012345",
    ];

    /// <summary>
    /// Whether a recursive listing of <paramref name="directoryToken"/> may meet a guarded file whose name matches one of
    /// <paramref name="namePatterns"/>: the protected files and the baseline below it; when it holds the repository root
    /// or the hooks directory, any NuGet.config and the files of .git, .husky and the hooks; else a NuGet.config that
    /// exists in the directory itself. A nested repository or NuGet.config deeper in a subdirectory is not looked for
    /// (the tree is not walked; residual). A path that cannot be placed (unusable, network) fails closed.
    /// </summary>
    public static bool AnyGuardedBelow(string directoryToken, IReadOnlyList<string> namePatterns, string cwd, GuardContext context)
    {
        ArgumentNullException.ThrowIfNull(directoryToken);
        ArgumentNullException.ThrowIfNull(namePatterns);
        ArgumentNullException.ThrowIfNull(context);

        var full = Resolve(directoryToken, cwd);
        if (full is null)
        {
            return true;
        }

        // A wildcard ("*.orig", "src/*/bin") lists below its matches, all of them below the directory in front of the
        // first wildcard segment: that directory stands in for it (more files, the safe side). Network and device paths
        // are not placed.
        var normalized = NormalizeDevicePath(Normalize(full));
        if (IsNetworkPath(normalized))
        {
            return true;
        }

        var segments = normalized.Split('/');
        var wildcard = Array.FindIndex(segments, segment => segment.AsSpan().IndexOfAny("*?[{") >= 0);
        var directory = wildcard < 0 ? normalized : string.Join('/', segments.Take(wildcard));
        var prefix = directory.EndsWith('/') ? directory : directory + "/"; // "C:/" and "/" are roots already
        var root = Normalize(context.RepoRoot);
        var hooks = Normalize(context.HooksDirectory);
        bool Below(string location) => string.Equals(location, directory, Comparison) || location.StartsWith(prefix, Comparison);

        var names = GateFileKinds.ProtectedFiles
            .Select(relative => Normalize(RepoPaths.ToFullPath(context.RepoRoot, relative)))
            .Append(BaselineFullPath(context))
            .Where(Below)
            .Select(path => path[(path.LastIndexOf('/') + 1)..])
            .ToList();
        if (Below(root) || Below(hooks))
        {
            // The listing reaches the repository's .git / .husky or the hooks directory, and every NuGet.config.
            names.Add(GateFileKinds.NuGetConfigName);
            names.AddRange(s_gitDirectoryNames);
        }
        else if (ExistingNuGetConfigs(directory).Count > 0)
        {
            names.Add(GateFileKinds.NuGetConfigName); // as for a glob (R76): deeper ones are not looked for
        }

        return namePatterns.Any(pattern =>
        {
            var simple = SimplifyBracketClasses(pattern);
            return names.Exists(name => FileSystemName.MatchesSimpleExpression(simple, name, ignoreCase: true));
        });
    }
}
