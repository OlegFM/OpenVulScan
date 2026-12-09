using Xunit;

namespace OpenVulScan.Tests;

public sealed class GitExecutableTests
{
    private static readonly string s_gitName = OperatingSystem.IsWindows() ? "git.exe" : "git";

    private static void WriteFakeGit(string directory)
    {
        var path = Path.Combine(directory, s_gitName);
        File.WriteAllText(path, "not git");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void ResolverSkipsCurrentDirectoryAndRelativePathEntries()
    {
        var root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "ovs-path-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // `repo` plays the untrusted repository the gate runs in (its current directory) with a planted git.
            var repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var trusted = Directory.CreateDirectory(Path.Combine(root, "trusted")).FullName;
            var notGit = Directory.CreateDirectory(Path.Combine(root, "not-git")).FullName;
            // A git planted inside the repository, listed as an absolute PATH entry.
            var repoBin = Directory.CreateDirectory(Path.Combine(repo, "bin")).FullName;
            // A sibling whose name merely starts with "repo" is outside the repository.
            var sibling = Directory.CreateDirectory(Path.Combine(root, "repo-tools")).FullName;
            WriteFakeGit(repo);
            WriteFakeGit(repoBin);
            WriteFakeGit(trusted);
            WriteFakeGit(sibling);
            // Windows needs git.exe; on Unix this `git` lacks the execute bit.
            File.WriteAllText(Path.Combine(notGit, "git"), "not git");
            var separator = Path.PathSeparator.ToString();
            // Path case is ignored on Windows only, like RepoPaths.PathComparer.
            var repoBinOtherSpelling = OperatingSystem.IsWindows()
                ? repoBin.ToUpperInvariant() + Path.DirectorySeparatorChar
                : repoBin + Path.DirectorySeparatorChar;

            var resolved = GitExecutable.Resolve(
                string.Join(
                    separator,
                    ".", string.Empty, "repo", Path.Combine("..", "repo"), repo, repoBin, repoBinOtherSpelling, notGit,
                    trusted),
                repo);

            Assert.Equal(Path.Combine(trusted, s_gitName), resolved);
            Assert.Equal(
                Path.Combine(sibling, s_gitName),
                GitExecutable.Resolve(string.Join(separator, repoBin, sibling, trusted), repo));
            var ex = Assert.Throws<GitException>(() => GitExecutable.Resolve(string.Join(separator, ".", repo), repo));
            Assert.Equal("git was not found on PATH", ex.Message);
            Assert.Throws<GitException>(() => GitExecutable.Resolve(null, repo));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
