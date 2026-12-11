namespace OpenVulScan;

/// <summary>A NuGet audit finding (NU1901-NU1904) for a package that reaches the project's output.</summary>
public sealed record DependencyVulnerability(
    string ProjectPath,
    string PackageId,
    string Version,
    string Code,
    string Severity,
    Uri? Advisory,
    string Message);

/// <summary>Why the vulnerability check of a project is incomplete (no data, audit disabled, unreadable restore log).</summary>
public sealed record DependencyAuditGap(string ProjectPath, string Message);

/// <summary>The vulnerable dependencies of the analyzed projects and the gaps of the check.</summary>
public sealed record DependencyAuditReport(
    IReadOnlyList<DependencyVulnerability> Vulnerabilities,
    IReadOnlyList<DependencyAuditGap> Gaps)
{
    public static DependencyAuditReport Empty { get; } = new([], []);
}
