using System.Security.Cryptography;
using System.Text;

namespace OpenVulScan.Tests;

/// <summary>
/// A throw-away git repository in the temp directory: branch <c>master</c>, local identity,
/// <c>core.autocrlf=false</c>, <c>commit.gpgsign=false</c> and <c>core.hooksPath</c> pointing at an empty
/// directory inside <c>.git</c> (absolute path), so the user's global hooks and settings cannot interfere.
/// </summary>
internal sealed class TempGitRepo : IDisposable
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    // Never let an inherited git environment (e.g. tests started from a git hook) redirect these
    // commands to another repository.
    private static readonly Dictionary<string, string?> s_isolation = new()
    {
        ["GIT_DIR"] = null,
        ["GIT_WORK_TREE"] = null,
        ["GIT_INDEX_FILE"] = null,
        ["GIT_COMMON_DIR"] = null,
    };

    private TempGitRepo(string root)
    {
        Root = root;
        HooksDirectory = Path.Combine(root, ".git", "ovs-empty-hooks");
    }

    /// <summary>Full path of the working tree, spelled as <c>git rev-parse --show-toplevel</c> reports it.</summary>
    public string Root { get; }

    /// <summary>Absolute path configured as <c>core.hooksPath</c>.</summary>
    public string HooksDirectory { get; }

    public static async Task<TempGitRepo> CreateAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ovs-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await RunCheckedAsync(directory, "init", "-q").ConfigureAwait(false);

            // git may spell the temp directory differently (macOS resolves the /var -> /private/var symlink,
            // Windows CI temp can be an 8.3 short name), so Root uses git's spelling.
            var topLevel = (await RunCheckedAsync(directory, "rev-parse", "--show-toplevel").ConfigureAwait(false))
                .TrimEnd('\n');
            var repo = new TempGitRepo(Path.GetFullPath(topLevel));

            Directory.CreateDirectory(repo.HooksDirectory);
            await repo.GitAsync("symbolic-ref", "HEAD", "refs/heads/master").ConfigureAwait(false);
            await repo.GitAsync("config", "user.name", "OpenVulScan Tests").ConfigureAwait(false);
            await repo.GitAsync("config", "user.email", "tests@openvulscan.invalid").ConfigureAwait(false);
            await repo.GitAsync("config", "core.autocrlf", "false").ConfigureAwait(false);
            await repo.GitAsync("config", "commit.gpgsign", "false").ConfigureAwait(false);
            await repo.GitAsync("config", "core.hooksPath", repo.HooksDirectory).ConfigureAwait(false);
            return repo;
        }
        catch
        {
            DeleteDirectory(directory);
            throw;
        }
    }

    /// <summary>Writes <paramref name="content"/> as UTF-8 without BOM, creating parent directories.</summary>
    public void WriteFile(string relativePath, string content)
    {
        var fullPath = FullPath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, s_utf8);
    }

    public void DeleteFile(string relativePath) => File.Delete(FullPath(relativePath));

    /// <summary>Runs git in <see cref="Root"/>; throws on a non-zero exit, returns stdout.</summary>
    public async Task<string> GitAsync(params string[] args) =>
        await RunCheckedAsync(Root, args).ConfigureAwait(false);

    public Task<ProcessResult> GitRawAsync(params string[] args) =>
        ProcessRunner.RunAsync(GitExecutable.FullPath, args, Root, s_isolation, CancellationToken.None);

    public async Task CommitAllAsync(string message)
    {
        await GitAsync("add", "-A").ConfigureAwait(false);
        await GitAsync("commit", "-q", "-m", message).ConfigureAwait(false);
    }

    /// <summary>SHA-256 of every file outside <c>.git</c>, keyed by repo-relative <c>/</c> path.</summary>
    public IReadOnlyDictionary<string, string> HashWorkingTree()
    {
        var gitDirectory = Path.Combine(Root, ".git") + Path.DirectorySeparatorChar;
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            if (file.StartsWith(gitDirectory, StringComparison.Ordinal))
            {
                continue;
            }

            var relative = Path.GetRelativePath(Root, file).Replace('\\', '/');
            hashes[relative] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }

        return hashes;
    }

    public void Dispose() => DeleteDirectory(Root);

    private string FullPath(string relativePath) => Path.Combine(Root, relativePath);

    private static async Task<string> RunCheckedAsync(string directory, params string[] args)
    {
        var result = await ProcessRunner
            .RunAsync(GitExecutable.FullPath, args, directory, s_isolation, CancellationToken.None)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed with exit code {result.ExitCode}: {result.Stderr}");
        }

        return s_utf8.GetString(result.Stdout);
    }

    private static void DeleteDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            // git writes its object files read-only, which blocks deletion on Windows.
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover temp directory must not fail the test.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
    }
}
