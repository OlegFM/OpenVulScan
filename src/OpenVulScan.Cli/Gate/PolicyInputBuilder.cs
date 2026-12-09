namespace OpenVulScan;

/// <summary>
/// Collects what <see cref="PolicyChecker"/> needs from git. A change is checked when its path or old path is
/// gate-relevant, unless its new path is a C# file matched by an <c>exclude</c> glob (amendment A8, narrowed by
/// rulings R2/R21: project/build files, protected files and the baseline are always checked).
/// </summary>
internal static class PolicyInputBuilder
{
    private static readonly IReadOnlySet<int> s_noLines = new HashSet<int>();

    private static readonly IReadOnlyDictionary<string, string> s_noLinks = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The index against HEAD; other parents from <c>MERGE_HEAD</c>, <c>CHERRY_PICK_HEAD</c>, <c>REVERT_HEAD^</c>.</summary>
    public static async Task<PolicyInput> BuildStagedAsync(
        GitRepository repo, string baselinePath, IReadOnlyList<string> exclude, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(baselinePath);
        ArgumentNullException.ThrowIfNull(exclude);

        var allChanges = await repo.GetStagedChangesAsync(ct).ConfigureAwait(false);
        var links = allChanges.Count == 0 ? s_noLinks : await repo.GetIndexLinkModesAsync(ct).ConfigureAwait(false);
        var changes = Select(allChanges, baselinePath, exclude);
        if (changes.Count == 0)
        {
            return WithLinks(new PolicyInput([], baselinePath, new HashSet<string>(StringComparer.Ordinal)), allChanges, links);
        }

        var lineChanges = ByPath(await repo.GetStagedLineChangesAsync(ct).ConfigureAwait(false));
        var otherRevs = await repo.GetOtherParentRevsAsync(ct).ConfigureAwait(false);
        var files = new List<PolicyFileInput>(changes.Count);
        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            var oldBlob = change.Status == 'A'
                ? null
                : await repo.ReadCommitBlobAsync("HEAD", change.OldPath ?? change.Path, ct).ConfigureAwait(false);
            var newBlob = change.Status == 'D' ? null : await repo.ReadIndexBlobAsync(change.Path, ct).ConfigureAwait(false);
            var others = new List<string?>(otherRevs.Count);
            foreach (var rev in otherRevs)
            {
                others.Add(await repo.ReadCommitFileAsync(rev, change.Path, ct).ConfigureAwait(false));
            }

            files.Add(CreateInput(change, oldBlob, newBlob, lineChanges, others, baselinePath, exclude));
        }

        var indexPaths = await repo.GetIndexPathsAsync(ct).ConfigureAwait(false);
        return WithLinks(new PolicyInput(files, baselinePath, indexPaths.ToHashSet(StringComparer.Ordinal)), allChanges, links);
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
        var links = allChanges.Count == 0 ? s_noLinks : await repo.GetTreeLinkModesAsync(to, ct).ConfigureAwait(false);
        var changes = Select(allChanges, baselinePath, exclude);
        if (changes.Count == 0)
        {
            return WithLinks(new PolicyInput([], baselinePath, new HashSet<string>(StringComparer.Ordinal)), allChanges, links);
        }

        var lineChanges = ByPath(await repo.GetRangeLineChangesAsync(from, to, ct).ConfigureAwait(false));
        var files = new List<PolicyFileInput>(changes.Count);
        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            var oldBlob = change.Status == 'A'
                ? null
                : await repo.ReadCommitBlobAsync(from, change.OldPath ?? change.Path, ct).ConfigureAwait(false);
            var newBlob = change.Status == 'D' ? null : await repo.ReadCommitBlobAsync(to, change.Path, ct).ConfigureAwait(false);
            files.Add(CreateInput(change, oldBlob, newBlob, lineChanges, [], baselinePath, exclude));
        }

        var treePaths = await repo.GetTreePathsAsync(to, ct).ConfigureAwait(false);
        return WithLinks(new PolicyInput(files, baselinePath, treePaths.ToHashSet(StringComparer.Ordinal)), allChanges, links);
    }

    /// <summary>
    /// Rulings R32(b), R38: every change that leaves a symbolic link or a gitlink at its path, whatever the file kind
    /// or exclude globs (a link named <c>src/Legacy</c> can bring a whole directory into the default Compile glob).
    /// </summary>
    private static PolicyInput WithLinks(
        PolicyInput input, IReadOnlyList<GitChange> changes, IReadOnlyDictionary<string, string> linkModes) => input with
    {
        SymlinkPaths = LinkPaths(changes, linkModes, NameStatusParser.SymlinkMode),
        GitlinkPaths = LinkPaths(changes, linkModes, NameStatusParser.GitlinkMode),
    };

    private static List<string> LinkPaths(IReadOnlyList<GitChange> changes, IReadOnlyDictionary<string, string> linkModes, string mode) =>
        changes.Where(c => c.Status != 'D' && linkModes.TryGetValue(c.Path, out var m) && m == mode).Select(c => c.Path).ToList();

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
        GitBlobText? oldBlob,
        GitBlobText? newBlob,
        Dictionary<string, GitFileLineChanges> lineChanges,
        IReadOnlyList<string?> others,
        string baselinePath,
        IReadOnlyList<string> exclude)
    {
        var oldText = oldBlob?.Text;
        var newText = newBlob?.Text;

        // Ruling R22: a rename out of an excluded path or from another kind of file carries its content in
        // without "added" lines (e.g. notes.txt holding "// ovs:disable-block" renamed to Foo.cs), so it counts as
        // a new file. An added file counts every line whatever the diff paired it with.
        if (change.Status == 'A'
            || (change.OldPath is not null
                && (IsExcluded(change.OldPath, baselinePath, exclude)
                    || GateFileKinds.GetCategory(change.OldPath) != GateFileKinds.GetCategory(change.Path))))
        {
            return AsAdded(change, newText, others, oldText: null);
        }

        // Null without a hunk: a pure rename, a mode change, or a whitespace-only change (refined below).
        var lines = lineChanges.GetValueOrDefault(change.Path);
        if (newText is null)
        {
            // A deletion: nothing is added.
            return new PolicyFileInput(change, oldText, null, s_noLines, lines?.RemovedLines ?? s_noLines, others);
        }

        if (oldText is null || oldBlob!.WideEncoding || newBlob!.WideEncoding)
        {
            // Ruling R37: git numbers the lines of UTF-16/32 bytes (or treats them as binary), not of the text.
            return AsAdded(change, newText, others, oldText);
        }

        if (lines is not null && !string.Equals(lines.OldPath, change.OldPath, StringComparison.Ordinal))
        {
            // The two diffs paired renames differently; never trust line sets of another pairing.
            return AsAdded(change, newText, others, oldText);
        }

        // Rulings R36, R43: whitespace edits inside a line become changes; untrustworthy line sets make the file new.
        var refined = LineChangeRefiner.Refine(oldText, newText, lines?.AddedLines ?? s_noLines, lines?.RemovedLines ?? s_noLines);
        return refined is { } sets
            ? new PolicyFileInput(change, oldText, newText, sets.Added, sets.Removed, others)
            : AsAdded(change, newText, others, oldText);
    }

    /// <summary>
    /// Every line of the new text counts as added. Ruling R54: when the old text is trusted as text
    /// (<paramref name="oldText"/>, the R37/R43 paths) it is kept, with every old line removed, so removed solution
    /// entries and other old-side markers stay visible; <see cref="PolicyFileInput.TreatedAsAdded"/> tells consumers
    /// that the line sets are not git's.
    /// </summary>
    private static PolicyFileInput AsAdded(GitChange change, string? newText, IReadOnlyList<string?> others, string? oldText)
    {
        var count = newText is null ? 0 : new GitLines(newText).Count;
        var removed = oldText is null ? s_noLines : Enumerable.Range(1, new GitLines(oldText).Count).ToHashSet();
        return new PolicyFileInput(change, oldText, newText, Enumerable.Range(1, count).ToHashSet(), removed, others)
        {
            TreatedAsAdded = true,
        };
    }
}
