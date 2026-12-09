using System.Text.Json;

namespace OpenVulScan;

/// <summary>
/// The PreToolUse decision of <c>ovs guard claude-code</c>: shell tools go to <see cref="ShellCommandGuard"/>, file edit
/// tools to <see cref="EditGuard"/>. Repositories without <c>.openvulscan.json</c> are not guarded. Fails closed: input or
/// a repository the guard cannot read is denied.
/// </summary>
internal static class ClaudeCodeGuard
{
    private const string Unreadable = EditGuard.Unreadable;

    /// <summary>The deny decision for one hook input, or null to allow.</summary>
    public static async Task<GuardDecision?> EvaluateAsync(string hookInputJson, Func<string, string?> readFile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(hookInputJson);
        ArgumentNullException.ThrowIfNull(readFile);

        try
        {
            using var document = JsonDocument.Parse(hookInputJson.TrimStart('\uFEFF'));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tool_name", out var tool)
                || tool.ValueKind != JsonValueKind.String)
            {
                return new GuardDecision(Unreadable);
            }

            var toolName = tool.GetString() ?? string.Empty;
            var input = root.TryGetProperty("tool_input", out var toolInput) ? toolInput : default;
            var cwd = root.TryGetProperty("cwd", out var cwdElement) && cwdElement.ValueKind == JsonValueKind.String
                ? cwdElement.GetString()
                : null;

            var isShell = toolName is "Bash" or "PowerShell";
            if (!isShell && !EditGuard.IsEditTool(toolName))
            {
                return null;
            }

            var workingDirectory = string.IsNullOrEmpty(cwd) ? Directory.GetCurrentDirectory() : cwd;
            if (isShell)
            {
                if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("command", out var command)
                    || command.ValueKind != JsonValueKind.String)
                {
                    return new GuardDecision(Unreadable);
                }

                var shellContext = await CreateContextAsync(workingDirectory, workingDirectory, readFile, ct).ConfigureAwait(false);
                return shellContext is null ? null : ShellCommandGuard.Evaluate(command.GetString() ?? string.Empty, shellContext);
            }

            if (!EditGuard.TryGetFilePath(input, out var filePath))
            {
                return new GuardDecision(Unreadable);
            }

            // Two repositories can matter: the one of the edited file (links followed) and the one of the working directory
            // (its hooks directory may lie outside the work tree). Either one can deny.
            var fullPath = GuardedPaths.Resolve(filePath, workingDirectory);
            if (fullPath is null)
            {
                return null;
            }

            var canonical = GuardedPaths.NormalizeDevicePath(fullPath.Replace('\\', '/'));
            var real = GuardedPaths.IsNetworkPath(canonical) ? canonical : GuardedPaths.ResolveLinks(canonical);
            var fileStart = NearestExistingDirectory(real);
            var fileContext = fileStart is null ? null : await CreateContextAsync(fileStart, workingDirectory, readFile, ct).ConfigureAwait(false);
            var fileDecision = fileContext is null ? null : EditGuard.Evaluate(toolName, input, fileContext, readFile);
            if (fileDecision is not null)
            {
                return fileDecision;
            }

            // A network path opens no repository (a lookup there can take seconds): its silencing markers are judged alone.
            var networkDecision = GuardedPaths.IsNetworkPath(canonical) ? EditGuard.EvaluateMarkers(toolName, input, canonical, readFile) : null;
            if (networkDecision is not null)
            {
                return networkDecision;
            }

            // Links lead elsewhere: the repository the path is written in has its say too (also with the working directory
            // outside any repository, or the path written with 8.3 names).
            if (!string.Equals(real, canonical, StringComparison.Ordinal) && NearestExistingDirectory(canonical) is { } lexicalStart)
            {
                var lexicalContext = await CreateContextAsync(lexicalStart, workingDirectory, readFile, ct).ConfigureAwait(false);
                var lexicalDecision = lexicalContext is null || SameRoot(lexicalContext, fileContext)
                    ? null
                    : EditGuard.Evaluate(toolName, input, lexicalContext, readFile);
                if (lexicalDecision is not null)
                {
                    return lexicalDecision;
                }
            }

            // The working directory's repository adds its guarded paths (its hooks directory may lie outside the work tree).
            // A file that lies in its work tree as written but in no or another adopted repository once links are followed
            // ("A.cs" linked to a file outside) gets its silencing rules too.
            if (GuardedPaths.IsNetworkPath(workingDirectory) || !Directory.Exists(workingDirectory))
            {
                return null;
            }

            var cwdContext = await CreateContextAsync(workingDirectory, workingDirectory, readFile, ct).ConfigureAwait(false);
            if (cwdContext is null || SameRoot(cwdContext, fileContext))
            {
                return null;
            }

            if (IsLexicallyUnder(canonical, cwdContext.RepoRoot))
            {
                return EditGuard.Evaluate(toolName, input, cwdContext, readFile);
            }

            return GuardedPaths.IsGuarded(fullPath, cwdContext)
                ? new GuardDecision(
                    $"{toolName} of '{fullPath}' is not allowed: the gate's configuration, baseline and hooks are changed by a human only. "
                    + "Stop and report this to the human.")
                : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
#pragma warning disable CA1031 // The guard fails closed: whatever goes wrong, the tool call is denied.
            return new GuardDecision(
                ex is JsonException ? Unreadable
                : ex is GitException ? $"guard could not check the tool call (git: {OneLine(ex.Message)})"
                : $"guard could not check the tool call ({ex.GetType().Name})");
#pragma warning restore CA1031
        }
    }

    // A single trimmed line, at most 300 characters, for a deny reason.
    private static string OneLine(string message)
    {
        var line = string.Join(' ', message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return line.Length > 300 ? line[..300] : line;
    }

    /// <summary>The JSON a PreToolUse hook prints to deny a tool call.</summary>
    public static string FormatDeny(GuardDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return JsonSerializer.Serialize(new
        {
            hookSpecificOutput = new
            {
                hookEventName = "PreToolUse",
                permissionDecision = "deny",
                permissionDecisionReason = decision.Reason,
            },
        });
    }

    /// <summary>
    /// The closest existing ancestor directory of a local path; null for a network path (a lookup on another host can
    /// take seconds; the guard decides by name only there).
    /// </summary>
    internal static string? NearestExistingDirectory(string fullPath)
    {
        if (GuardedPaths.IsNetworkPath(fullPath))
        {
            return null;
        }

        for (var directory = Path.GetDirectoryName(fullPath); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (Directory.Exists(directory))
            {
                return directory;
            }
        }

        return null;
    }

    private static bool SameRoot(GuardContext context, GuardContext? other) =>
        other is not null && string.Equals(context.RepoRoot, other.RepoRoot, StringComparison.OrdinalIgnoreCase);

    // The path as written (its directories' links followed, not the file's own) lies in the work tree of the root.
    private static bool IsLexicallyUnder(string path, string repoRoot)
    {
        var root = repoRoot.Replace('\\', '/').TrimEnd('/') + "/";
        if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var slash = path.LastIndexOf('/');
        if (slash <= 0 || GuardedPaths.IsNetworkPath(path))
        {
            return false;
        }

        var directory = GuardedPaths.ResolveLinks(path[..slash]);
        return (directory.TrimEnd('/') + "/").StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<GuardContext?> CreateContextAsync(string startDirectory, string cwd, Func<string, string?> readFile, CancellationToken ct)
    {
        var repo = await GitRepository.OpenAsync(startDirectory, null, ct).ConfigureAwait(false);
        if (repo is null)
        {
            return null;
        }

        var configText = readFile(Path.Combine(repo.TopLevel, OpenVulScanConfigLoader.FileName));
        if (configText is null)
        {
            return null;
        }

        var baseline = OpenVulScanConfigLoader.DefaultBaseline;
        try
        {
            baseline = OpenVulScanConfigLoader.Parse(configText).Baseline;
        }
        catch (ConfigException)
        {
            // An invalid config guards the default baseline; the gate itself reports the config error.
        }

        var hooks = await repo.GetHooksDirectoryAsync(ct).ConfigureAwait(false);
        return new GuardContext(repo.TopLevel, Path.GetFullPath(cwd), baseline, hooks);
    }
}
