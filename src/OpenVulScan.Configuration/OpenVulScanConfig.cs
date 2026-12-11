namespace OpenVulScan;

/// <summary>Parsed <c>.openvulscan.json</c>: all paths are <c>/</c>-separated and repo-relative.</summary>
public sealed record OpenVulScanConfig(
    string Solution,
    string Baseline,
    IReadOnlyList<string> GateRules,
    IReadOnlyList<string> Exclude)
{
    /// <summary><c>dependencyAudit</c>: what an incomplete NuGet vulnerability check means (default <c>report</c>).</summary>
    public DependencyAuditMode DependencyAudit { get; init; } = DependencyAuditMode.Report;
}
