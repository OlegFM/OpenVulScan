using System.Diagnostics;

namespace OpenVulScan;

/// <summary>A deny verdict of the Claude Code guard; <c>null</c> where a decision is returned means allow.</summary>
internal sealed record GuardDecision(string Reason);

/// <summary>
/// Where the guarded command runs. <paramref name="RepoRoot"/>, <paramref name="Cwd"/> and
/// <paramref name="HooksDirectory"/> are full paths; <paramref name="BaselinePath"/> is repo-relative
/// (from the config or the default).
/// </summary>
internal sealed record GuardContext(string RepoRoot, string Cwd, string BaselinePath, string HooksDirectory);

/// <summary>
/// What the shell scanner found: the simple commands (each reading of each, plus the commands run from strings), the
/// words left as typed because their brace expansion is past the cap (<see cref="ShellBraces.MaxAlternatives"/>), and
/// for each command a pipe feeds, the stage it is fed from (keyed by the command itself; an empty stage when the
/// producer is not a simple command).
/// </summary>
internal sealed record ShellCommandLine(
    IReadOnlyList<IReadOnlyList<string>> Commands,
    IReadOnlySet<string> OverCapWords,
    IReadOnlyDictionary<IReadOnlyList<string>, IReadOnlyList<string>> Producers);

/// <summary>
/// The wall-clock budget of one guard decision. <c>ShellCommandGuard.Evaluate</c> starts it on its thread; the scanner
/// and the path checks call <see cref="Check"/>, which throws (the guard then denies) once the budget has run out.
/// </summary>
internal static class GuardDeadline
{
    [ThreadStatic]
    private static long t_deadline; // a Stopwatch timestamp; 0 = no deadline

    /// <summary>Starts a budget; returns the previous deadline for <see cref="Restore"/>.</summary>
    public static long Start(TimeSpan budget)
    {
        var previous = t_deadline;
        t_deadline = Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency);
        return previous;
    }

    public static void Restore(long previous) => t_deadline = previous;

    public static void Check()
    {
        if (t_deadline != 0 && Stopwatch.GetTimestamp() >= t_deadline)
        {
            throw new ShellUncheckableException("the command took too long for the guard to check");
        }
    }
}
