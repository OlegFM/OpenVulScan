namespace OpenVulScan;

/// <summary>
/// What the analysis does with NuGet audit results (<c>dependencyAudit</c> in <c>.openvulscan.json</c>,
/// <c>analyze --dependency-audit</c>). Vulnerable dependencies never change exit codes; the mode decides whether an
/// incomplete check (no vulnerability data, audit disabled, unreadable restore log) is a failure.
/// </summary>
public enum DependencyAuditMode
{
    /// <summary>No vulnerable-dependency section and no check.</summary>
    Off,

    /// <summary>The section is built; an incomplete check is listed in it.</summary>
    Report,

    /// <summary>The section is built; an incomplete check is failure V055.</summary>
    Required,
}
