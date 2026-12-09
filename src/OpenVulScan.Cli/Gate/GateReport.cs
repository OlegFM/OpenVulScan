namespace OpenVulScan;

internal enum GateExitCode
{
    Pass = 0,
    Blocked = 1,
    DidNotRun = 2,
    PolicyViolation = 3,
}

internal sealed record GateFinding(
    string RuleId,
    string Title,
    string Message,
    string Path,
    int Line,
    int Column,
    int EndLine,
    int EndColumn,
    string Snippet,
    string Fingerprint,
    bool InChangedFile);

internal sealed record GateCompileError(
    string Id,
    string Message,
    string? Path,
    int? Line,
    int? Column,
    bool Blocking,
    bool HasUnstagedChanges);

/// <summary>A finding matched a baseline entry of a file that no longer exists in the index (treated as a rename).</summary>
internal sealed record GateOrphanMatch(string RuleId, string Path, int Line, string BaselinePath);

/// <summary>
/// Everything the gate decided. <see cref="Status"/> is one of passed, fast-path, not-adopted, blocked,
/// did-not-run, policy-violation. Paths are repo-relative; the writers normalise separators to '/'.
/// </summary>
internal sealed record GateReport
{
    public GateExitCode ExitCode { get; init; }

    public string Status { get; init; } = "passed";

    /// <summary>For did-not-run: the reason.</summary>
    public string? Notice { get; init; }

    /// <summary>A fix for the human (never for the agent to run).</summary>
    public string? Remedy { get; init; }

    public string? Solution { get; init; }

    public IReadOnlyList<string> GateRules { get; init; } = [];

    public int BaselineEntries { get; init; }

    public int BaselinedCount { get; init; }

    public IReadOnlyList<GateFinding> NewFindings { get; init; } = [];

    public IReadOnlyList<GateCompileError> CompileErrors { get; init; } = [];

    public IReadOnlyList<PolicyViolation> PolicyViolations { get; init; } = [];

    public IReadOnlyList<string> Fails { get; init; } = [];

    public int StaleBaselineEntries { get; init; }

    public IReadOnlyList<string> NotAnalyzedFiles { get; init; } = [];

    public IReadOnlyList<PolicyViolation> PolicyChangesForReview { get; init; } = [];

    public IReadOnlyList<GateOrphanMatch> OrphanMatches { get; init; } = [];
}

internal static class GateExitCodes
{
    /// <summary>Precedence 3 (policy) &gt; 2 (did not run) &gt; 1 (blocked) &gt; 0.</summary>
    public static GateExitCode Decide(bool policyViolations, bool didNotRun, bool blocking)
    {
        if (policyViolations)
        {
            return GateExitCode.PolicyViolation;
        }

        if (didNotRun)
        {
            return GateExitCode.DidNotRun;
        }

        return blocking ? GateExitCode.Blocked : GateExitCode.Pass;
    }
}
