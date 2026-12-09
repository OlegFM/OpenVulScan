namespace OpenVulScan;

/// <summary>
/// What the commit gate analyses: the staged changes, an in-memory overlay that makes the working tree read as the
/// index for <c>.cs</c> files (full path to index text, or null when the file is not in the index), and the
/// project/build files with unstaged changes (they change how projects evaluate and cannot be overlaid).
/// </summary>
internal sealed record IndexSnapshot(
    IReadOnlyList<GitChange> StagedChanges,
    IReadOnlyDictionary<string, string?> Overlay,
    IReadOnlyList<string> UnstagedProjectFiles,
    IReadOnlySet<string> IndexPaths);

internal static class IndexSnapshotBuilder
{
    public static async Task<IndexSnapshot> BuildAsync(GitRepository repo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repo);

        var staged = await repo.GetStagedChangesAsync(ct).ConfigureAwait(false);
        var unstaged = await repo.GetUnstagedChangesAsync(ct).ConfigureAwait(false);
        var untracked = await repo.GetUntrackedFilesAsync(ct).ConfigureAwait(false);
        var indexPaths = await repo.GetIndexPathsAsync(ct).ConfigureAwait(false);

        var overlay = new Dictionary<string, string?>(RepoPaths.PathComparer);
        var projectFiles = new SortedSet<string>(StringComparer.Ordinal);

        var changedPaths = unstaged.SelectMany(c => c.OldPath is null ? [c.Path] : new[] { c.Path, c.OldPath });
        foreach (var path in changedPaths.Distinct(RepoPaths.PathComparer))
        {
            ct.ThrowIfCancellationRequested();
            if (GateFileKinds.IsProjectOrBuildFile(path) || GateFileKinds.IsEvaluationFile(Path.GetFileName(path)))
            {
                projectFiles.Add(path);
            }

            if (GateFileKinds.IsCSharp(path))
            {
                overlay[FullPath(repo, path)] = await repo.ReadIndexFileAsync(path, ct).ConfigureAwait(false);
            }
        }

        foreach (var path in untracked)
        {
            if (GateFileKinds.IsCSharp(path))
            {
                overlay[FullPath(repo, path)] = null;
            }
            else if (GateFileKinds.IsEvaluationFile(path[(path.LastIndexOf('/') + 1)..]))
            {
                projectFiles.Add(path);
            }
        }

        return new IndexSnapshot(
            staged, overlay, [.. projectFiles], new HashSet<string>(indexPaths, RepoPaths.PathComparer));
    }

    private static string FullPath(GitRepository repo, string relative) =>
        Path.GetFullPath(Path.Combine(repo.TopLevel, relative));
}
