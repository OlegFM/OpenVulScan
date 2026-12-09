using System.ComponentModel;
using System.Globalization;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// Read-only access to one git working tree. Every command runs as <c>git -c core.quotepath=off …</c> (git located
/// by <see cref="GitExecutable"/>) in <see cref="TopLevel"/>, with the given environment overrides on top of the
/// inherited environment (so a <c>GIT_INDEX_FILE</c> set by <c>git commit</c> flows through). Unexpected exits throw
/// <see cref="GitException"/>.
/// </summary>
internal sealed class GitRepository
{
    // Independent of the user's diff.* config (diff.algorithm, diff.indentHeuristic, diff.interHunkContext,
    // diff.submodule, ...; so a hook and CI see the same lines) and of -diff attributes; whitespace-only changes,
    // including indentation that appears or disappears, are not line changes (amendment A9, ruling R35).
    private static readonly string[] s_unifiedDiffFlags =
    [
        "-U0", "-M", "--diff-algorithm=myers", "--indent-heuristic", "--inter-hunk-context=0", "--submodule=short",
        "--no-color", "--no-ext-diff", "--no-textconv", "--text", "--no-relative", "--ignore-all-space",
        "--src-prefix=a/", "--dst-prefix=b/", "--ignore-submodules=none",
    ];

    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly UTF32Encoding s_utf32BigEndian = new(bigEndian: true, byteOrderMark: false);

    private readonly IReadOnlyDictionary<string, string?>? _environment;

    private GitRepository(string topLevel, IReadOnlyDictionary<string, string?>? environment)
    {
        TopLevel = topLevel;
        _environment = environment;
    }

    /// <summary>Full path of the working tree root (<c>Path.GetFullPath</c> of <c>rev-parse --show-toplevel</c>).</summary>
    public string TopLevel { get; }

    /// <summary>
    /// Opens the repository containing <paramref name="startDirectory"/>. Null only when git fails and no
    /// <c>.git</c> directory or file exists in <paramref name="startDirectory"/> or any ancestor; every other
    /// failure (a broken <c>.git</c> file, dubious ownership, …) is a <see cref="GitException"/>. The decision never
    /// depends on git's (translatable) message.
    /// </summary>
    public static async Task<GitRepository?> OpenAsync(
        string startDirectory, IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(startDirectory);

        string[] args = ["rev-parse", "--show-toplevel"];
        var result = await RunGitAsync(args, startDirectory, environment, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            return HasGitEntryInAncestors(startDirectory) ? throw Failure(args, result) : null;
        }

        var lines = OutputLines(result.Stdout, "git rev-parse --show-toplevel");
        if (lines.Length != 1 || lines[0].Length == 0)
        {
            throw new GitException("Unexpected output of git rev-parse --show-toplevel.");
        }

        return new GitRepository(Path.GetFullPath(lines[0]), environment);
    }

    /// <summary>Index vs HEAD (<c>diff --cached --name-status -z -M</c>); on an unborn branch, vs the empty tree.</summary>
    public async Task<IReadOnlyList<GitChange>> GetStagedChangesAsync(CancellationToken ct) =>
        NameStatusParser.Parse(await RunCheckedAsync(["diff", "--cached", "--name-status", "-z", "-M", "--ignore-submodules=none"], ct)
            .ConfigureAwait(false));

    /// <summary>Working tree vs index (<c>diff --name-status -z</c>).</summary>
    public async Task<IReadOnlyList<GitChange>> GetUnstagedChangesAsync(CancellationToken ct) =>
        NameStatusParser.Parse(await RunCheckedAsync(["diff", "--name-status", "-z", "--ignore-submodules=none"], ct).ConfigureAwait(false));

    /// <summary>Untracked, not ignored files (<c>ls-files --others --exclude-standard -z</c>).</summary>
    public async Task<IReadOnlyList<string>> GetUntrackedFilesAsync(CancellationToken ct) =>
        NameStatusParser.SplitZ(await RunCheckedAsync(["ls-files", "--others", "--exclude-standard", "-z"], ct)
            .ConfigureAwait(false));

    /// <summary>Paths in the index (<c>ls-files -z</c>).</summary>
    public async Task<IReadOnlyList<string>> GetIndexPathsAsync(CancellationToken ct) =>
        NameStatusParser.SplitZ(await RunCheckedAsync(["ls-files", "-z"], ct).ConfigureAwait(false));

    /// <summary>File paths of <paramref name="rev"/>'s tree (<c>ls-tree -r -z --name-only</c>).</summary>
    public async Task<IReadOnlyList<string>> GetTreePathsAsync(string rev, CancellationToken ct)
    {
        RequireRev(rev);
        return NameStatusParser.SplitZ(await RunCheckedAsync(["ls-tree", "-r", "-z", "--name-only", rev], ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Index paths whose mode is 120000 (symbolic link) or 160000 (gitlink), with that mode (<c>ls-files -s -z</c>;
    /// stages 1-3 included).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetIndexLinkModesAsync(CancellationToken ct) =>
        NameStatusParser.ParseLinkModes(
            await RunCheckedAsync(["ls-files", "-s", "-z"], ct).ConfigureAwait(false), indexFormat: true);

    /// <summary>Paths of <paramref name="rev"/>'s tree whose mode is 120000 or 160000, with that mode (<c>ls-tree -r -z</c>).</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetTreeLinkModesAsync(string rev, CancellationToken ct)
    {
        RequireRev(rev);
        return NameStatusParser.ParseLinkModes(
            await RunCheckedAsync(["ls-tree", "-r", "-z", rev], ct).ConfigureAwait(false), indexFormat: false);
    }

    /// <summary>Staged text of <paramref name="path"/> (see <see cref="DecodeText"/>), or null when it is not in the index.</summary>
    public async Task<string?> ReadIndexFileAsync(string path, CancellationToken ct) =>
        (await ReadIndexBlobAsync(path, ct).ConfigureAwait(false))?.Text;

    /// <summary>Text of <paramref name="path"/> at <paramref name="rev"/>, or null when the rev or the path is missing.</summary>
    public async Task<string?> ReadCommitFileAsync(string rev, string path, CancellationToken ct) =>
        (await ReadCommitBlobAsync(rev, path, ct).ConfigureAwait(false))?.Text;

    /// <summary>As <see cref="ReadIndexFileAsync"/>, with whether the blob was UTF-16/32.</summary>
    public Task<GitBlobText?> ReadIndexBlobAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        // ":path" with the stage spelled out: a bare ":1:x.cs" would name stage 1 of "x.cs", not the file "1:x.cs".
        return ReadBlobAsync(":0:" + path, ct);
    }

    /// <summary>As <see cref="ReadCommitFileAsync"/>, with whether the blob was UTF-16/32.</summary>
    public Task<GitBlobText?> ReadCommitBlobAsync(string rev, string path, CancellationToken ct)
    {
        RequireRev(rev);
        ArgumentException.ThrowIfNullOrEmpty(path);
        return ReadBlobAsync(rev + ":" + path, ct);
    }

    /// <summary>Line changes of the index vs HEAD.</summary>
    public async Task<IReadOnlyList<GitFileLineChanges>> GetStagedLineChangesAsync(CancellationToken ct) =>
        UnifiedDiffParser.Parse(s_utf8.GetString(
            await RunCheckedAsync(["diff", "--cached", .. s_unifiedDiffFlags], ct).ConfigureAwait(false)));

    /// <summary>Line changes of the index vs <paramref name="rev"/> (ruling R67: another parent of a merge).</summary>
    public async Task<IReadOnlyList<GitFileLineChanges>> GetStagedLineChangesAsync(string rev, CancellationToken ct)
    {
        RequireRev(rev);
        return UnifiedDiffParser.Parse(s_utf8.GetString(
            await RunCheckedAsync(["diff", "--cached", .. s_unifiedDiffFlags, rev, "--"], ct).ConfigureAwait(false)));
    }

    /// <summary>Line changes between two revisions.</summary>
    public async Task<IReadOnlyList<GitFileLineChanges>> GetRangeLineChangesAsync(
        string from, string to, CancellationToken ct)
    {
        RequireRev(from);
        RequireRev(to);
        return UnifiedDiffParser.Parse(s_utf8.GetString(
            await RunCheckedAsync(["diff", .. s_unifiedDiffFlags, from, to, "--"], ct).ConfigureAwait(false)));
    }

    /// <summary>Changed files between two revisions (<c>diff --name-status -z -M</c>).</summary>
    public async Task<IReadOnlyList<GitChange>> GetRangeChangesAsync(string from, string to, CancellationToken ct)
    {
        RequireRev(from);
        RequireRev(to);
        return NameStatusParser.Parse(await RunCheckedAsync(["diff", "--name-status", "-z", "-M", "--ignore-submodules=none", from, to, "--"], ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Parents other than HEAD of the commit being made (amendment A2): every line of <c>MERGE_HEAD</c>, then
    /// <c>CHERRY_PICK_HEAD</c>, then <c>REVERT_HEAD</c> as <c>&lt;oid&gt;^</c>. Empty when none exists.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetOtherParentRevsAsync(CancellationToken ct)
    {
        var paths = await GetGitPathsAsync(["MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD"], ct).ConfigureAwait(false);
        var revs = new List<string>();
        revs.AddRange(await ReadOidsAsync(paths[0], single: false, ct).ConfigureAwait(false));
        revs.AddRange(await ReadOidsAsync(paths[1], single: true, ct).ConfigureAwait(false));
        revs.AddRange((await ReadOidsAsync(paths[2], single: true, ct).ConfigureAwait(false)).Select(oid => oid + "^"));
        return revs;
    }

    /// <summary>Absolute hooks directory (<c>rev-parse --git-path hooks</c>; honours <c>core.hooksPath</c>).</summary>
    public async Task<string> GetHooksDirectoryAsync(CancellationToken ct) =>
        (await GetGitPathsAsync(["hooks"], ct).ConfigureAwait(false))[0];

    private async Task<IReadOnlyList<string>> GetGitPathsAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        var args = new List<string> { "rev-parse" };
        foreach (var name in names)
        {
            args.Add("--git-path");
            args.Add(name);
        }

        var lines = OutputLines(await RunCheckedAsync(args, ct).ConfigureAwait(false), "git rev-parse --git-path");
        if (lines.Length != names.Count || lines.Any(line => line.Length == 0))
        {
            throw new GitException("Unexpected output of git rev-parse --git-path.");
        }

        return lines.Select(line => Path.GetFullPath(Path.Combine(TopLevel, line))).ToList();
    }

    private static async Task<IReadOnlyList<string>> ReadOidsAsync(string path, bool single, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var oids = OutputLines(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false), path);
        if ((single && oids.Length != 1) || oids.Any(oid => !IsObjectId(oid)))
        {
            throw new GitException($"Unexpected content in '{path}'.");
        }

        return oids;
    }

    private async Task<GitBlobText?> ReadBlobAsync(string objectName, CancellationToken ct)
    {
        string[] verify = ["rev-parse", "--verify", "--quiet", objectName];
        var result = await RunAsync(verify, ct).ConfigureAwait(false);
        if (result.ExitCode == 1)
        {
            return null;
        }

        if (result.ExitCode != 0)
        {
            throw Failure(verify, result);
        }

        var oid = OutputLines(result.Stdout, "git rev-parse --verify");
        if (oid.Length != 1 || !IsObjectId(oid[0]))
        {
            throw new GitException($"Unexpected output of git rev-parse --verify for '{objectName}'.");
        }

        return DecodeText(await RunCheckedAsync(["cat-file", "blob", oid[0]], ct).ConfigureAwait(false));
    }

    private async Task<byte[]> RunCheckedAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var result = await RunAsync(args, ct).ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Stdout : throw Failure(args, result);
    }

    private Task<ProcessResult> RunAsync(IReadOnlyList<string> args, CancellationToken ct) =>
        RunGitAsync(args, TopLevel, _environment, ct);

    private static async Task<ProcessResult> RunGitAsync(
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string?>? environment,
        CancellationToken ct)
    {
        try
        {
            return await ProcessRunner.RunAsync(
                    GitExecutable.FullPath, ["-c", "core.quotepath=off", .. args], workingDirectory, environment, ct)
                .ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            throw new GitException($"Failed to start git in '{workingDirectory}': {ex.Message}", ex);
        }
    }

    /// <summary>Splits newline-terminated output into lines; output not ending with a newline is rejected.</summary>
    private static string[] OutputLines(byte[] output, string source)
    {
        if (output.Length == 0)
        {
            return [];
        }

        if (output[^1] != (byte)'\n')
        {
            throw new GitException($"Output of {source} does not end with a newline.");
        }

        return NameStatusParser.DecodeStrict(output.AsSpan(0, output.Length - 1)).Split('\n');
    }

    private static bool HasGitEntryInAncestors(string startDirectory)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(startDirectory));
             directory is not null;
             directory = directory.Parent)
        {
            var git = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsObjectId(string value) =>
        value.Length is 40 or 64 && value.All(char.IsAsciiHexDigitLower);

    /// <summary>
    /// Decodes blob bytes by their byte order mark (UTF-8, UTF-16 LE/BE, UTF-32 LE/BE, as Roslyn and MSBuild detect
    /// them; ruling R31) and drops it; without one, as lenient UTF-8.
    /// </summary>
    private static GitBlobText DecodeText(byte[] blob)
    {
        ReadOnlySpan<byte> text = blob;
        var (encoding, bomLength) = DetectEncoding(text);
        return new GitBlobText(encoding.GetString(text[bomLength..]), encoding is not UTF8Encoding);
    }

    // UTF-32 LE before UTF-16 LE: FF FE 00 00 starts both.
    private static (Encoding Encoding, int BomLength) DetectEncoding(ReadOnlySpan<byte> text) => text switch
    {
        [0xFF, 0xFE, 0x00, 0x00, ..] => (Encoding.UTF32, 4),
        [0x00, 0x00, 0xFE, 0xFF, ..] => (s_utf32BigEndian, 4),
        [0xEF, 0xBB, 0xBF, ..] => (s_utf8, 3),
        [0xFF, 0xFE, ..] => (Encoding.Unicode, 2),
        [0xFE, 0xFF, ..] => (Encoding.BigEndianUnicode, 2),
        _ => (s_utf8, 0),
    };

    private static void RequireRev(string rev)
    {
        ArgumentException.ThrowIfNullOrEmpty(rev);
        if (rev.StartsWith('-'))
        {
            throw new ArgumentException($"Revision '{rev}' must not start with '-'.", nameof(rev));
        }
    }

    private static GitException Failure(IReadOnlyList<string> args, ProcessResult result) =>
        new(
            string.Create(
                CultureInfo.InvariantCulture,
                $"git {string.Join(' ', args)} failed with exit code {result.ExitCode}: {result.Stderr.Trim()}"),
            result.Stderr);
}
