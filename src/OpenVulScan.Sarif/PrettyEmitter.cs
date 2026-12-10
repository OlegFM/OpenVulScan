using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace OpenVulScan;

/// <summary>
/// The report for people (<c>ovs analyze --pretty</c>): findings grouped by file with aligned columns, analysis
/// failures, and a summary line. Colour is ANSI SGR and only written when <c>color</c> is true.
/// </summary>
public static class PrettyEmitter
{
    private const string NoLocationHeader = "(no location)";
    private const string Bold = "1";
    private const string Red = "31";

    private static readonly string[] s_severities = ["error", "warning", "info", "hidden"];

    public static async Task WriteAsync(
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<AnalysisFail> fails,
        Stream outputStream,
        string baseDirectory,
        bool color,
        DependencyAuditReport? dependencies = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(fails);
        ArgumentNullException.ThrowIfNull(outputStream);
        ArgumentNullException.ThrowIfNull(baseDirectory);

        var findings = diagnostics.Select(d => ToFinding(d, baseDirectory)).ToList();
        var sections = findings
            .Where(f => f.Path is not null)
            .GroupBy(f => f.Path!, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => GroupLines(g.Key, located: true, g.ToList(), color))
            .ToList();

        var unlocated = findings.Where(f => f.Path is null).ToList();
        if (unlocated.Count > 0)
        {
            sections.Add(GroupLines(NoLocationHeader, located: false, unlocated, color));
        }

        if (fails.Count > 0)
        {
            sections.Add(FailureLines(fails, baseDirectory, color));
        }

        var report = dependencies ?? DependencyAuditReport.Empty;
        if (report.Vulnerabilities.Count > 0 || report.Gaps.Count > 0)
        {
            sections.Add(DependencyLines(report, baseDirectory, color));
        }

        var lines = new List<string>();
        foreach (var section in sections)
        {
            if (lines.Count > 0)
            {
                lines.Add(string.Empty);
            }

            lines.AddRange(section);
        }

        if (lines.Count > 0)
        {
            lines.Add(string.Empty);
        }

        // A package with several advisories is one vulnerable dependency (per project, as the section lists them).
        var vulnerablePackages = report.Vulnerabilities.Select(v => (v.ProjectPath, v.PackageId, v.Version)).Distinct().Count();
        lines.Add(Summary(findings, fails.Count, vulnerablePackages));

        using var writer = new StreamWriter(outputStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
        foreach (var line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(line).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Finding ToFinding(Diagnostic diagnostic, string baseDirectory)
    {
        var severity = diagnostic.Severity switch
        {
            DiagnosticSeverity.Error => "error",
            DiagnosticSeverity.Warning => "warning",
            DiagnosticSeverity.Info => "info",
            _ => "hidden",
        };
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        var code = Visible(diagnostic.Id);
        if (!diagnostic.Location.IsInSource)
        {
            return new Finding(null, 0, 0, severity, code, message);
        }

        var span = diagnostic.Location.GetLineSpan();
        return new Finding(
            DisplayPath(span.Path, baseDirectory),
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1,
            severity,
            code,
            message);
    }

    /// <summary>
    /// Relative to <paramref name="baseDirectory"/> when the file is under it; otherwise as given. Control and bidi
    /// characters are shown escaped (<see cref="Visible"/>).
    /// </summary>
    private static string DisplayPath(string path, string baseDirectory)
    {
        if (!Path.IsPathRooted(path))
        {
            return Visible(path);
        }

        var relative = Path.GetRelativePath(baseDirectory, path);
        var outside = Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        return Visible(outside ? path : relative);
    }

    /// <summary>
    /// Paths, codes and messages come from analysed code and MSBuild: a control character (ESC, BEL, C1) or a bidi
    /// override/isolate would be executed or reorder text in the terminal, so it is written as <c>\uXXXX</c>.
    /// Tab is kept. Only the emitter's own colour codes reach the terminal raw.
    /// </summary>
    private static string Visible(string text)
    {
        if (!text.Any(NeedsEscape))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            if (NeedsEscape(c))
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static bool NeedsEscape(char c) =>
        (char.IsControl(c) && c != '\t') || BidiText.IsControl(c);

    private static List<string> GroupLines(string header, bool located, List<Finding> group, bool color)
    {
        var sorted = group
            .OrderBy(f => f.Line)
            .ThenBy(f => f.Column)
            .ThenBy(f => f.Code, StringComparer.Ordinal)
            .ToList();
        var locations = sorted.Select(f => string.Create(CultureInfo.InvariantCulture, $"{f.Line}:{f.Column}")).ToList();
        var locationWidth = located ? locations.Max(l => l.Length) : 0;
        var severityWidth = sorted.Max(f => f.Severity.Length);
        var codeWidth = sorted.Max(f => f.Code.Length);
        var messageColumn = 2 + (located ? locationWidth + 2 : 0) + severityWidth + 2 + codeWidth + 2;

        var lines = new List<string> { Paint(header, Bold, color) };
        for (var i = 0; i < sorted.Count; i++)
        {
            var finding = sorted[i];
            var prefix = new StringBuilder("  ");
            if (located)
            {
                prefix.Append(locations[i].PadRight(locationWidth)).Append("  ");
            }

            prefix.Append(Paint(finding.Severity, SeverityColor(finding.Severity), color))
                .Append(' ', severityWidth - finding.Severity.Length)
                .Append("  ")
                .Append(finding.Code.PadRight(codeWidth))
                .Append("  ");
            AddMessage(lines, prefix.ToString(), messageColumn, finding.Message);
        }

        return lines;
    }

    private static List<string> FailureLines(IReadOnlyList<AnalysisFail> fails, string baseDirectory, bool color)
    {
        var lines = new List<string> { Paint("Analysis failures", Bold, color) };
        foreach (var fail in fails)
        {
            var where = fail.FilePath is null
                ? string.Empty
                : (fail.Line is { } line
                    ? string.Create(CultureInfo.InvariantCulture, $"{DisplayPath(fail.FilePath, baseDirectory)}:{line}")
                    : DisplayPath(fail.FilePath, baseDirectory)) + "  ";
            var code = Visible(fail.Code);
            var prefix = "  " + Paint(code, Red, color) + "  " + where;
            AddMessage(lines, prefix, 2 + code.Length + 2 + where.Length, fail.Message);
        }

        return lines;
    }

    /// <summary>
    /// "Vulnerable dependencies": per project (sorted like files), its vulnerable packages with severity, version and
    /// advisory, then the reasons its check is incomplete.
    /// </summary>
    private static List<string> DependencyLines(DependencyAuditReport report, string baseDirectory, bool color)
    {
        const int SeverityWidth = 8; // "moderate", "critical"
        var lines = new List<string> { Paint("Vulnerable dependencies", Bold, color) };
        var projects = report.Vulnerabilities.Select(v => v.ProjectPath)
            .Concat(report.Gaps.Select(g => g.ProjectPath))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p, StringComparer.Ordinal);
        foreach (var project in projects)
        {
            lines.Add("  " + DisplayPath(project, baseDirectory));
            foreach (var vulnerability in report.Vulnerabilities.Where(v => v.ProjectPath == project))
            {
                var severity = Visible(vulnerability.Severity);
                var painted = vulnerability.Severity is "high" or "critical" ? Paint(severity, Red, color) : severity;
                var version = vulnerability.Version.Length > 0 ? " " + Visible(vulnerability.Version) : string.Empty;
                var advisory = vulnerability.Advisory is null ? string.Empty : "  " + Visible(vulnerability.Advisory.AbsoluteUri);
                lines.Add(
                    "    " + painted + new string(' ', Math.Max(SeverityWidth - severity.Length, 0) + 2)
                    + Visible(vulnerability.PackageId) + version + advisory);
            }

            foreach (var gap in report.Gaps.Where(g => g.ProjectPath == project))
            {
                AddMessage(lines, "    check incomplete: ", "    check incomplete: ".Length, gap.Message);
            }
        }

        return lines;
    }

    /// <summary>Adds the message after <paramref name="prefix"/>; continuation lines start at the message column.</summary>
    private static void AddMessage(List<string> lines, string prefix, int messageColumn, string message)
    {
        var parts = message.ReplaceLineEndings("\n").Split('\n');
        lines.Add(prefix + Visible(parts[0]));
        for (var i = 1; i < parts.Length; i++)
        {
            lines.Add(new string(' ', messageColumn) + Visible(parts[i]));
        }
    }

    private static string Summary(List<Finding> findings, int failCount, int vulnerableCount)
    {
        var failures = Count(failCount, "analysis failure", "analysis failures");
        if (vulnerableCount > 0)
        {
            failures += ", " + Count(vulnerableCount, "vulnerable dependency", "vulnerable dependencies");
        }

        if (findings.Count == 0)
        {
            return "No findings, " + failures;
        }

        var parts = s_severities
            .Select(severity => (Severity: severity, Count: findings.Count(f => f.Severity == severity)))
            .Where(p => p.Count > 0)
            .Select(p => p.Severity switch
            {
                "error" => Count(p.Count, "error", "errors"),
                "warning" => Count(p.Count, "warning", "warnings"),
                _ => Count(p.Count, p.Severity, p.Severity),
            });
        var files = findings.Where(f => f.Path is not null).Select(f => f.Path).Distinct(StringComparer.Ordinal).Count();
        var where = files == 0 ? string.Empty : " in " + Count(files, "file", "files");
        return $"{Count(findings.Count, "finding", "findings")} ({string.Join(", ", parts)}){where}, {failures}";
    }

    private static string Count(int count, string one, string many) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? one : many)}");

    private static string SeverityColor(string severity) => severity switch
    {
        "error" => Red,
        "warning" => "33",
        "info" => "36",
        _ => "90",
    };

    private static string Paint(string text, string sgr, bool color) =>
        color ? $"\u001b[{sgr}m{text}\u001b[0m" : text;

    private sealed record Finding(string? Path, int Line, int Column, string Severity, string Code, string Message);
}
