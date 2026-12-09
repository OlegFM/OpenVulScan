using System.Text.Json;

namespace OpenVulScan;

/// <summary>
/// The PreToolUse decision of <c>ovs guard claude-code</c>: shell tools go to <see cref="ShellCommandGuard"/>, file edit
/// tools to <see cref="EditGuard"/>. Repositories without <c>.openvulscan.json</c> are not guarded. Fails closed: input or
/// a repository the guard cannot read is denied.
/// </summary>
internal static class ClaudeCodeGuard
{
    private const string Unreadable = "guard could not read the tool call";

    /// <summary>The deny decision for one hook input, or null to allow.</summary>
    public static async Task<GuardDecision?> EvaluateAsync(string hookInputJson, Func<string, string?> readFile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(hookInputJson);
        ArgumentNullException.ThrowIfNull(readFile);

        try
        {
            using var document = JsonDocument.Parse(hookInputJson);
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
            if (!isShell && toolName is not ("Edit" or "MultiEdit" or "Write"))
            {
                return null;
            }

            var context = await CreateContextAsync(string.IsNullOrEmpty(cwd) ? Directory.GetCurrentDirectory() : cwd, readFile, ct)
                .ConfigureAwait(false);
            if (context is null)
            {
                return null;
            }

            if (!isShell)
            {
                return EditGuard.Evaluate(toolName, input, context, readFile);
            }

            return input.ValueKind == JsonValueKind.Object && input.TryGetProperty("command", out var command)
                && command.ValueKind == JsonValueKind.String
                ? ShellCommandGuard.Evaluate(command.GetString() ?? string.Empty, context)
                : new GuardDecision(Unreadable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
#pragma warning disable CA1031 // The guard fails closed: whatever goes wrong, the tool call is denied.
            return new GuardDecision(ex is JsonException ? Unreadable : $"guard could not check the tool call ({ex.GetType().Name})");
#pragma warning restore CA1031
        }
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

    private static async Task<GuardContext?> CreateContextAsync(string cwd, Func<string, string?> readFile, CancellationToken ct)
    {
        var repo = await GitRepository.OpenAsync(cwd, null, ct).ConfigureAwait(false);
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
