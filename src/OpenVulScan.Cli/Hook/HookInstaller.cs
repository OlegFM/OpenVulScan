using System.Text;

namespace OpenVulScan;

/// <summary>Exit code and stdout message of <c>ovs hook install|uninstall</c>.</summary>
internal sealed record HookResult(int ExitCode, string Message);

/// <summary>
/// Writes and removes the git <c>pre-commit</c> hook that runs the commit gate. A hook this tool did not write
/// (no <see cref="Marker"/>) is never overwritten or deleted.
/// </summary>
internal static class HookInstaller
{
    internal const string Marker = "# openvulscan-gate-hook v1";

    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    internal static string BuildScript() =>
        "#!/bin/sh\n"
        + Marker + " — installed by 'dotnet ovs hook install'. Do not edit or bypass.\n"
        + "git cat-file -e :.openvulscan.json 2>/dev/null || git cat-file -e HEAD:.openvulscan.json 2>/dev/null || exit 0\n"
        + "if ! dotnet ovs --version >/dev/null 2>&1; then\n"
        + "  echo \"✗ OpenVulScan gate: analysis did not run — the ovs tool is not available.\" >&2\n"
        + "  echo \"Fix for the human: run 'dotnet tool restore'. Do not bypass the hook; leave the change uncommitted and tell the human.\" >&2\n"
        + "  exit 2\n"
        + "fi\n"
        + "exec dotnet ovs gate\n";

    internal static async Task<HookResult> InstallAsync(GitRepository repo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var path = await HookPathAsync(repo, ct).ConfigureAwait(false);
        if (File.Exists(path) && !await IsOursAsync(path, ct).ConfigureAwait(false))
        {
            return new HookResult(
                1,
                $"A pre-commit hook already exists and was not written by OpenVulScan: {path}\n"
                + "It was left untouched. To chain the gate, make 'dotnet ovs gate' the last line of the existing hook,\n"
                + "after the same check that skips repositories without .openvulscan.json:\n"
                + "  git cat-file -e :.openvulscan.json 2>/dev/null || git cat-file -e HEAD:.openvulscan.json 2>/dev/null || exit 0");
        }

        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);

        // Atomic: a partial or non-executable hook never sits at the target.
        var temp = Path.Combine(directory, ".pre-commit." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temp, BuildScript(), s_utf8, ct).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    temp,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }

        return new HookResult(0, $"Installed the OpenVulScan pre-commit hook: {path}");
    }

    internal static async Task<HookResult> UninstallAsync(GitRepository repo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var path = await HookPathAsync(repo, ct).ConfigureAwait(false);
        if (!File.Exists(path))
        {
            return new HookResult(0, $"No pre-commit hook at {path}; nothing to remove.");
        }

        if (!await IsOursAsync(path, ct).ConfigureAwait(false))
        {
            return new HookResult(1, $"The pre-commit hook at {path} was not written by OpenVulScan; it was left untouched.");
        }

        File.Delete(path);
        return new HookResult(0, $"Removed the OpenVulScan pre-commit hook: {path}");
    }

    private static async Task<string> HookPathAsync(GitRepository repo, CancellationToken ct) =>
        Path.Combine(await repo.GetHooksDirectoryAsync(ct).ConfigureAwait(false), "pre-commit");

    // Ours only when line 2 (line 1 is the shebang, as BuildScript writes it) starts with the marker.
    private static async Task<bool> IsOursAsync(string path, CancellationToken ct)
    {
        var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        var lines = text.Split('\n', 3);
        return lines.Length >= 2 && lines[1].TrimEnd('\r').StartsWith(Marker, StringComparison.Ordinal);
    }
}
