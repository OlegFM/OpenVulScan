using Microsoft.CodeAnalysis;

namespace OpenVulScan;

internal sealed record AnalysisRequest(string Path)
{
    public IReadOnlyList<string>? Include { get; init; }

    public IReadOnlyList<string>? Exclude { get; init; }

    public string? BaselinePath { get; init; }

    public IReadOnlySet<string>? RuleCodes { get; init; }

    /// <summary>Full path to replacement file text (null = deleted).</summary>
    public IReadOnlyDictionary<string, string?>? Overlay { get; init; }

    /// <summary>
    /// Full path to 1-based lines that must never be suppressed. The caller picks the key comparer
    /// (the lookup uses <c>Path.GetFullPath</c> of the diagnostic path).
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<int>>? UnsuppressibleLines { get; init; }

    /// <summary>What to do with NuGet audit results; <see cref="DependencyAuditMode.Required"/> makes a gap V055.</summary>
    public DependencyAuditMode DependencyAudit { get; init; } = DependencyAuditMode.Report;
}

internal sealed record AnalysisResult(
    IReadOnlyList<Diagnostic> Diagnostics,
    IReadOnlyList<AnalysisFail> Fails,
    RuleRegistry Registry,
    IReadOnlyList<Diagnostic> CompilerErrors,
    IReadOnlySet<string> AnalyzedFilePaths)
{
    /// <summary>Vulnerable dependencies and, in report mode, the gaps of the check; empty when the audit is off.</summary>
    public DependencyAuditReport Dependencies { get; init; } = DependencyAuditReport.Empty;
}
