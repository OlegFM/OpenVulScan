namespace OpenVulScan;

/// <summary>A deny verdict of the Claude Code guard; <c>null</c> where a decision is returned means allow.</summary>
internal sealed record GuardDecision(string Reason);

/// <summary>
/// Where the guarded command runs. <paramref name="RepoRoot"/>, <paramref name="Cwd"/> and
/// <paramref name="HooksDirectory"/> are full paths; <paramref name="BaselinePath"/> is repo-relative
/// (from the config or the default).
/// </summary>
internal sealed record GuardContext(string RepoRoot, string Cwd, string BaselinePath, string HooksDirectory);
