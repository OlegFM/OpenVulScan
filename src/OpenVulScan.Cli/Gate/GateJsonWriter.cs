using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace OpenVulScan;

/// <summary>Machine-readable gate report (camelCase, paths repo-relative with '/').</summary>
internal static class GateJsonWriter
{
    private static readonly JsonSerializerOptions s_options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        // The report goes to files and terminals, never into HTML: keep non-ASCII text and '<>& as they are.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task WriteAsync(GateReport report, Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(stream);

        var output = new
        {
            report.Status,
            ExitCode = (int)report.ExitCode,
            report.Notice,
            report.Remedy,
            report.Solution,
            report.GateRules,
            report.BaselineEntries,
            report.BaselinedCount,
            NewFindings = report.NewFindings.Select(f => new
            {
                f.RuleId,
                f.Title,
                f.Message,
                Path = GateTextFormatter.Slash(f.Path),
                f.Line,
                f.Column,
                f.EndLine,
                f.EndColumn,
                f.Snippet,
                f.Fingerprint,
                f.InChangedFile,
            }).ToList(),
            CompileErrors = report.CompileErrors.Select(e => new
            {
                e.Id,
                e.Message,
                Path = e.Path is null ? null : GateTextFormatter.Slash(e.Path),
                e.Line,
                e.Column,
                e.Blocking,
                e.HasUnstagedChanges,
            }).ToList(),
            PolicyViolations = report.PolicyViolations.Select(Violation).ToList(),
            report.Fails,
            report.StaleBaselineEntries,
            NotAnalyzedFiles = report.NotAnalyzedFiles.Select(GateTextFormatter.Slash).ToList(),
            PolicyChangesForReview = report.PolicyChangesForReview.Select(Violation).ToList(),
            OrphanMatches = report.OrphanMatches.Select(o => new
            {
                o.RuleId,
                Path = GateTextFormatter.Slash(o.Path),
                o.Line,
                BaselinePath = GateTextFormatter.Slash(o.BaselinePath),
            }).ToList(),
        };

        var json = BidiText.EscapeInJson(JsonSerializer.Serialize(output, s_options));
        await stream.WriteAsync(Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
    }

    private static object Violation(PolicyViolation v) => new
    {
        Kind = GateTextFormatter.Kebab(v.Kind),
        Path = GateTextFormatter.Slash(v.Path),
        v.Line,
        v.Detail,
    };
}
