using System.Text.Json;

namespace OpenVulScan;

/// <summary>
/// NuGet audit results of one <c>project.assets.json</c>: the NU1901-NU1904 entries of its restore log for packages that
/// reach the output, and the reasons the check is incomplete (NU1900, NU1905, audit disabled, unreadable file). A package
/// reaches the output when, in a target graph the entry names (every graph when it names none), its <c>runtime</c>,
/// <c>native</c> or <c>runtimeTargets</c> group has an asset other than the <c>_._</c> placeholder that
/// <c>ExcludeAssets</c> leaves. The data is the last restore's. A check that did not cover every package (audit off,
/// <c>NuGetAuditMode=direct</c>, no audit at all, <c>packages.config</c>) is a gap, never a clean result.
/// </summary>
public static class DependencyAuditReader
{
    private static readonly string[] s_shippedGroups = ["runtime", "native", "runtimeTargets"];

    /// <summary>
    /// <see cref="Read"/> for a project with an assets file; without one, a gap when the project lists packages in
    /// <c>packages.config</c> (its audit results never reach OpenVulScan), otherwise nothing to check.
    /// </summary>
    public static DependencyAuditReport ReadProject(string projectPath, string? assetsFile)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        if (assetsFile is not null)
        {
            return Read(projectPath, assetsFile);
        }

        var directory = Path.GetDirectoryName(projectPath) ?? ".";
        var named = $"packages.{Path.GetFileNameWithoutExtension(projectPath)}.config";
        return File.Exists(Path.Combine(directory, "packages.config")) || File.Exists(Path.Combine(directory, named))
            ? new DependencyAuditReport(
                [],
                [new DependencyAuditGap(projectPath, "packages.config: NuGet audit results are not available to OpenVulScan (migrate to PackageReference)")])
            : DependencyAuditReport.Empty;
    }

    public static DependencyAuditReport Read(string projectPath, string assetsFile)
    {
        ArgumentNullException.ThrowIfNull(projectPath);
        ArgumentNullException.ThrowIfNull(assetsFile);

        try
        {
            using var stream = File.OpenRead(assetsFile);
            using var document = JsonDocument.Parse(stream);
            return Read(projectPath, assetsFile, document.RootElement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new DependencyAuditReport([], [new DependencyAuditGap(projectPath, $"could not read {assetsFile}: {ex.Message}")]);
        }
    }

    private static DependencyAuditReport Read(string projectPath, string assetsFile, JsonElement root)
    {
        var vulnerabilities = new List<DependencyVulnerability>();
        var gaps = new List<DependencyAuditGap>();
        if (root.ValueKind != JsonValueKind.Object)
        {
            gaps.Add(new DependencyAuditGap(projectPath, $"could not read {assetsFile}: the root is not a JSON object"));
            return new DependencyAuditReport(vulnerabilities, gaps);
        }

        if (AuditCoverageGap(root) is { } coverage)
        {
            gaps.Add(new DependencyAuditGap(projectPath, coverage));
        }

        var targets = root.TryGetProperty("targets", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        if (!root.TryGetProperty("logs", out var logs) || logs.ValueKind != JsonValueKind.Array)
        {
            return new DependencyAuditReport(vulnerabilities, gaps);
        }

        foreach (var entry in logs.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || Text(entry, "code") is not { } code
                || Text(entry, "message") is not { } message)
            {
                continue;
            }

            if (code is "NU1900" or "NU1905")
            {
                gaps.Add(new DependencyAuditGap(projectPath, message));
            }
            else if (Severity(code) is { } severity && Text(entry, "libraryId") is { } packageId)
            {
                var (shipped, version) = Resolve(targets, packageId, Graphs(entry));
                if (shipped)
                {
                    vulnerabilities.Add(new DependencyVulnerability(projectPath, packageId, version, code, severity, Advisory(message), message));
                }
            }
        }

        return new DependencyAuditReport(vulnerabilities, gaps);
    }

    private static string? Severity(string code) => code switch
    {
        "NU1901" => "low",
        "NU1902" => "moderate",
        "NU1903" => "high",
        "NU1904" => "critical",
        _ => null,
    };

    /// <summary>
    /// Why the restore's audit did not cover every package, from <c>restoreAuditProperties</c>: absent (a NuGet without
    /// audit), audit disabled, or a mode other than <c>all</c> (<c>direct</c>, the default before .NET 10, skips
    /// transitive packages). Null when every package was audited.
    /// </summary>
    private static string? AuditCoverageGap(JsonElement root)
    {
        if (!(root.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.Object
            && project.TryGetProperty("restore", out var restore) && restore.ValueKind == JsonValueKind.Object
            && restore.TryGetProperty("restoreAuditProperties", out var audit) && audit.ValueKind == JsonValueKind.Object))
        {
            return "the restore did not run NuGet audit (no restoreAuditProperties in project.assets.json)";
        }

        if (string.Equals(Text(audit, "enableAudit"), "false", StringComparison.OrdinalIgnoreCase))
        {
            return "NuGet audit is disabled for this project (NuGetAudit=false)";
        }

        return string.Equals(Text(audit, "auditMode"), "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : "transitive packages are not audited (NuGetAuditMode=direct); set NuGetAuditMode=all and restore again";
    }

    private static List<string> Graphs(JsonElement entry) =>
        entry.TryGetProperty("targetGraphs", out var graphs) && graphs.ValueKind == JsonValueKind.Array
            ? graphs.EnumerateArray().Where(g => g.ValueKind == JsonValueKind.String).Select(g => g.GetString()!).ToList()
            : [];

    /// <summary>
    /// Whether the package reaches the output in one of <paramref name="graphs"/> (every graph when empty) and its
    /// resolved version. A package the targets do not list is reported (the safe side), with an empty version.
    /// </summary>
    private static (bool Shipped, string Version) Resolve(JsonElement targets, string packageId, List<string> graphs)
    {
        if (targets.ValueKind != JsonValueKind.Object)
        {
            return (true, string.Empty);
        }

        var found = false;
        var version = string.Empty;
        foreach (var graph in targets.EnumerateObject())
        {
            if ((graphs.Count > 0 && !graphs.Contains(graph.Name, StringComparer.OrdinalIgnoreCase))
                || graph.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var library in graph.Value.EnumerateObject())
            {
                var slash = library.Name.IndexOf('/', StringComparison.Ordinal);
                if (slash <= 0 || !library.Name.AsSpan(0, slash).Equals(packageId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                found = true;
                version = library.Name[(slash + 1)..];
                if (Ships(library.Value))
                {
                    return (true, version);
                }
            }
        }

        return (!found, version);
    }

    private static bool Ships(JsonElement library) =>
        library.ValueKind == JsonValueKind.Object
        && s_shippedGroups.Any(group =>
            library.TryGetProperty(group, out var assets) && assets.ValueKind == JsonValueKind.Object
            && assets.EnumerateObject().Any(asset => !asset.Name.EndsWith("_._", StringComparison.Ordinal)));

    private static Uri? Advisory(string message)
    {
        var start = message.IndexOf("https://", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var end = message.IndexOfAny([' ', '\t', '\r', '\n'], start);
        var text = (end < 0 ? message[start..] : message[start..end]).TrimEnd('.', ',', ';');
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
