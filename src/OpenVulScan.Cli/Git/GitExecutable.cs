namespace OpenVulScan;

/// <summary>
/// Locates git once per process, from absolute <c>PATH</c> entries only. Starting the bare name <c>git</c> would let
/// Windows run a <c>git.exe</c> planted in the current directory, which for the gate is an untrusted repository.
/// </summary>
internal static class GitExecutable
{
    private const UnixFileMode ExecuteBits =
        UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private static readonly Lazy<string> s_fullPath =
        new(() => Resolve(Environment.GetEnvironmentVariable("PATH"), Environment.CurrentDirectory));

    /// <summary>Full path of git, resolved on first use and cached; <see cref="GitException"/> when there is none.</summary>
    public static string FullPath => s_fullPath.Value;

    /// <summary>
    /// The first <c>git.exe</c> (Windows) or executable <c>git</c> (elsewhere) in an absolute
    /// <paramref name="pathVariable"/> entry. Empty and relative entries and entries naming
    /// <paramref name="currentDirectory"/> or a directory under it are skipped.
    /// </summary>
    internal static string Resolve(string? pathVariable, string currentDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(currentDirectory);

        var current = Normalize(currentDirectory);
        var fileName = OperatingSystem.IsWindows() ? "git.exe" : "git";
        foreach (var rawEntry in (pathVariable ?? string.Empty).Split(Path.PathSeparator))
        {
            var entry = OperatingSystem.IsWindows() ? rawEntry.Trim('"') : rawEntry;
            if (!Path.IsPathFullyQualified(entry)
                || RepoPaths.PathComparer.Equals(Normalize(entry), current)
                || RepoPaths.ToRepoRelative(current, entry) is not null)
            {
                continue;
            }

            var candidate = Path.Combine(Normalize(entry), fileName);
            if (IsExecutableFile(candidate))
            {
                return candidate;
            }
        }

        throw new GitException("git was not found on PATH");
    }

    private static string Normalize(string directory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        return OperatingSystem.IsWindows() || (File.GetUnixFileMode(path) & ExecuteBits) != 0;
    }
}
