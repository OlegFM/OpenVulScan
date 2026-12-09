namespace OpenVulScan;

/// <summary>
/// Collects what <see cref="PolicyChecker"/> needs from git. A change is checked when its path or old path is
/// gate-relevant, unless its new path is a C# file matched by an <c>exclude</c> glob (amendment A8, narrowed by
/// rulings R2/R21: project/build files, protected files and the baseline are always checked).
/// </summary>
internal static class PolicyInputBuilder
{
    private static readonly IReadOnlySet<int> s_noLines = new HashSet<int>();

    /// <summary>The index against HEAD; other parents from <c>MERGE_HEAD</c>, <c>CHERRY_PICK_HEAD</c>, <c>REVERT_HEAD^</c>.</summary>
    public static async Task<PolicyInput> BuildStagedAsync(
        GitRepository repo, string baselinePath, IReadOnlyList<string> exclude, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(baselinePath);
        ArgumentNullException.ThrowIfNull(exclude);

        var allChanges = await repo.GetStagedChangesAsync(ct).ConfigureAwait(false);
        var symlinks = allChanges.Count == 0
            ? []
            : SymlinkPaths(allChanges, await repo.GetIndexSymlinkPathsAsync(ct).ConfigureAwait(false));
        var changes = Select(allChanges, baselinePath, exclude);
        if (changes.Count == 0)
        {
            return new PolicyInput([], baselinePath, new HashSet<string>(StringComparer.Ordinal)) { SymlinkPaths = symlinks };
        }

        var lineChanges = ByPath(await repo.GetStagedLineChangesAsync(ct).ConfigureAwait(false));
        var otherRevs = await repo.GetOtherParentRevsAsync(ct).ConfigureAwait(false);
        var files = new List<PolicyFileInput>(changes.Count);
        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            var oldText = change.Status == 'A'
                ? null
                : await repo.ReadCommitFileAsync("HEAD", change.OldPath ?? change.Path, ct).ConfigureAwait(false);
            var newText = change.Status == 'D' ? null : await repo.ReadIndexFileAsync(change.Path, ct).ConfigureAwait(false);
            var others = new List<string?>(otherRevs.Count);
            foreach (var rev in otherRevs)
            {
                others.Add(await repo.ReadCommitFileAsync(rev, change.Path, ct).ConfigureAwait(false));
            }

            files.Add(CreateInput(change, oldText, newText, lineChanges, others, baselinePath, exclude));
        }

        var indexPaths = await repo.GetIndexPathsAsync(ct).ConfigureAwait(false);
        return new PolicyInput(files, baselinePath, indexPaths.ToHashSet(StringComparer.Ordinal)) { SymlinkPaths = symlinks };
    }

    /// <summary><paramref name="to"/> against <paramref name="from"/>; no other parents.</summary>
    public static async Task<PolicyInput> BuildRangeAsync(
        GitRepository repo,
        string from,
        string to,
        string baselinePath,
        IReadOnlyList<string> exclude,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(baselinePath);
        ArgumentNullException.ThrowIfNull(exclude);

        var allChanges = await repo.GetRangeChangesAsync(from, to, ct).ConfigureAwait(false);
        var symlinks = allChanges.Count == 0
            ? []
            : SymlinkPaths(allChanges, await repo.GetTreeSymlinkPathsAsync(to, ct).ConfigureAwait(false));
        var changes = Select(allChanges, baselinePath, exclude);
        if (changes.Count == 0)
        {
            return new PolicyInput([], baselinePath, new HashSet<string>(StringComparer.Ordinal)) { SymlinkPaths = symlinks };
        }

        var lineChanges = ByPath(await repo.GetRangeLineChangesAsync(from, to, ct).ConfigureAwait(false));
        var files = new List<PolicyFileInput>(changes.Count);
        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            var oldText = change.Status == 'A'
                ? null
                : await repo.ReadCommitFileAsync(from, change.OldPath ?? change.Path, ct).ConfigureAwait(false);
            var newText = change.Status == 'D' ? null : await repo.ReadCommitFileAsync(to, change.Path, ct).ConfigureAwait(false);
            files.Add(CreateInput(change, oldText, newText, lineChanges, [], baselinePath, exclude));
        }

        var treePaths = await repo.GetTreePathsAsync(to, ct).ConfigureAwait(false);
        return new PolicyInput(files, baselinePath, treePaths.ToHashSet(StringComparer.Ordinal)) { SymlinkPaths = symlinks };
    }

    /// <summary>
    /// Ruling R32(b): every change that leaves a symbolic link at its path, whatever the file kind or exclude globs
    /// (a link named <c>src/Legacy</c> can bring a whole directory into the default Compile glob).
    /// </summary>
    private static List<string> SymlinkPaths(IReadOnlyList<GitChange> changes, IReadOnlySet<string> symlinks) =>
        changes.Where(c => c.Status != 'D' && symlinks.Contains(c.Path)).Select(c => c.Path).ToList();

    private static List<GitChange> Select(IReadOnlyList<GitChange> changes, string baselinePath, IReadOnlyList<string> exclude) =>
        changes
            .Where(c => GateFileKinds.IsGateRelevant(c.Path, baselinePath)
                || (c.OldPath is not null && GateFileKinds.IsGateRelevant(c.OldPath, baselinePath)))
            .Where(c => !IsExcluded(c.Path, baselinePath, exclude) || IsAlwaysChecked(c.OldPath, baselinePath))
            .ToList();

    /// <summary>A C# file matched by an exclude glob (findings there are dropped; its markers affect only itself).</summary>
    private static bool IsExcluded(string path, string baselinePath, IReadOnlyList<string> exclude) =>
        GateFileKinds.IsCSharp(path)
        && !IsAlwaysChecked(path, baselinePath)
        && exclude.Any(glob => PathGlob.IsMatch(path, glob));

    private static bool IsAlwaysChecked(string? path, string baselinePath) =>
        path is not null
        && (GateFileKinds.IsProjectOrBuildFile(path) || GateFileKinds.IsProtected(path) || GateFileKinds.IsBaseline(path, baselinePath));

    private static Dictionary<string, GitFileLineChanges> ByPath(IReadOnlyList<GitFileLineChanges> lineChanges) =>
        lineChanges.ToDictionary(l => l.Path, StringComparer.Ordinal);

    private static PolicyFileInput CreateInput(
        GitChange change,
        string? oldText,
        string? newText,
        Dictionary<string, GitFileLineChanges> lineChanges,
        IReadOnlyList<string?> others,
        string baselinePath,
        IReadOnlyList<string> exclude)
    {
        // Ruling R22: a rename out of an excluded path or from another kind of file carries its content in
        // without "added" lines (e.g. notes.txt holding "// ovs:disable-block" renamed to Foo.cs), so it counts as
        // a new file. An added file counts every line whatever the diff paired it with.
        if (change.Status == 'A'
            || (change.OldPath is not null
                && (IsExcluded(change.OldPath, baselinePath, exclude)
                    || GateFileKinds.GetCategory(change.OldPath) != GateFileKinds.GetCategory(change.Path))))
        {
            return AsAdded(change, newText, others);
        }

        if (!lineChanges.TryGetValue(change.Path, out var lines))
        {
            // No hunk: a pure rename or a mode change.
            return new PolicyFileInput(change, oldText, newText, s_noLines, s_noLines, others);
        }

        if (!string.Equals(lines.OldPath, change.OldPath, StringComparison.Ordinal))
        {
            // The two diffs paired renames differently; never trust line sets of another pairing.
            return AsAdded(change, newText, others);
        }

        return new PolicyFileInput(change, oldText, newText, lines.AddedLines, lines.RemovedLines, others);
    }

    private static PolicyFileInput AsAdded(GitChange change, string? newText, IReadOnlyList<string?> others)
    {
        var count = newText is null ? 0 : new GitLines(newText).Count;
        return new PolicyFileInput(change, null, newText, Enumerable.Range(1, count).ToHashSet(), s_noLines, others);
    }
}
