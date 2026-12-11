using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.CodeAnalysis;

namespace OpenVulScan;

public static class JsonEmitter
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        // The report goes to files and terminals, never into HTML: keep non-ASCII text and '<>& as they are.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new RuleDescriptorJsonConverter() },
    };

    public static async Task WriteAsync(
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<AnalysisFail> fails,
        IReadOnlyList<RuleDescriptor> rules,
        Stream outputStream,
        DependencyAuditReport? dependencies = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(fails);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(outputStream);

        var jsonDiagnostics = diagnostics.Select(d => new
        {
            Id = d.Id,
            Severity = d.Severity.ToString(),
            Message = d.GetMessage(CultureInfo.InvariantCulture),
            Location = d.Location.IsInSource
                ? new
                {
                    Path = d.Location.GetLineSpan().Path,
                    Line = d.Location.GetLineSpan().StartLinePosition.Line + 1,
                    Column = d.Location.GetLineSpan().StartLinePosition.Character + 1,
                }
                : null,
        }).ToList();

        var jsonFails = fails.Select(f => new
        {
            f.Code,
            f.Message,
            f.FilePath,
            f.Line,
        }).ToList();

        var report = dependencies ?? DependencyAuditReport.Empty;
        var output = new
        {
            Rules = rules,
            Diagnostics = jsonDiagnostics,
            Fails = jsonFails,
            DependencyVulnerabilities = report.Vulnerabilities.Select(v => new
            {
                Project = v.ProjectPath,
                Package = v.PackageId,
                v.Version,
                v.Code,
                v.Severity,
                Advisory = v.Advisory?.AbsoluteUri,
                v.Message,
            }).ToList(),
            DependencyAuditGaps = report.Gaps.Select(g => new { Project = g.ProjectPath, g.Message }).ToList(),
        };

        var json = BidiText.EscapeInJson(JsonSerializer.Serialize(output, s_jsonOptions));
        await outputStream.WriteAsync(Encoding.UTF8.GetBytes(json), cancellationToken).ConfigureAwait(false);
    }
}
