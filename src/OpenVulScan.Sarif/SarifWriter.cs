namespace OpenVulScan;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;

public sealed class SarifWriter
{
    private static readonly JsonSerializerOptions s_options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        // SARIF goes to files and terminals, never into HTML: keep non-ASCII text and '<>& as they are.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _toolName;
    private readonly string _toolVersion;

    public SarifWriter(string toolName, string toolVersion)
    {
        _toolName = toolName;
        _toolVersion = toolVersion;
    }

    public void Write(
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<AnalysisFail> fails,
        IReadOnlyList<RuleDescriptor> rules,
        Stream output,
        DependencyAuditReport? dependencies = null)
    {
        ArgumentNullException.ThrowIfNull(fails);
        ArgumentNullException.ThrowIfNull(output);

        var results = diagnostics.Select(d => new SarifResult(
            RuleId: d.Id,
            Level: MapSeverity(d.Severity),
            Message: new SarifMessage(d.GetMessage(CultureInfo.InvariantCulture)),
            Locations: d.Location.IsInSource
                ? new List<SarifLocation>
                {
                    new SarifLocation(
                        PhysicalLocation: MapLocation(d.Location))
                }
                : null))
            .ToList();

        foreach (var fail in fails)
        {
            results.Add(new SarifResult(
                RuleId: fail.Code,
                Level: "error",
                Message: new SarifMessage(fail.Message),
                Locations: fail.FilePath != null ? AtFile(fail.FilePath, fail.Line ?? 1) : null));
        }

        // Vulnerable dependencies: NuGet's code is the rule id; a gap of the check is a note on the project. Results share
        // the project file's first line, so a fingerprint per package keeps code scanning from merging them into one alert.
        var report = dependencies ?? DependencyAuditReport.Empty;
        results.AddRange(report.Vulnerabilities.Select(v => new SarifResult(
            RuleId: v.Code,
            Level: v.Severity switch
            {
                "low" => "note",
                "moderate" => "warning",
                _ => "error",
            },
            Message: new SarifMessage(v.Message),
            Locations: AtFile(v.ProjectPath, 1),
            PartialFingerprints: Fingerprint($"{v.PackageId.ToUpperInvariant()}|{v.Version}|{v.Advisory?.AbsoluteUri ?? v.Code}"))));
        results.AddRange(report.Gaps.Select(g => new SarifResult(
            RuleId: "DependencyAudit",
            Level: "note",
            Message: new SarifMessage(g.Message),
            Locations: AtFile(g.ProjectPath, 1),
            PartialFingerprints: Fingerprint("AUDIT|" + g.Message))));

        var log = new SarifLog(
            Schema: "https://raw.githubusercontent.com/oasis-tcs/sarif-spec/master/Schemata/sarif-schema-2.1.0.json",
            Version: "2.1.0",
            Runs: new List<SarifRun>
            {
                new SarifRun(
                    Tool: new SarifTool(
                        Driver: new SarifToolDriver(
                            Name: _toolName,
                            Version: _toolVersion,
                            Rules: rules.DistinctBy(r => r.Code)
                                .Select(r => new SarifRule(
                                    Id: r.Code,
                                    Name: r.RuleType.Name,
                                    ShortDescription: new SarifMessage(string.IsNullOrEmpty(r.Title) ? r.RuleType.Name : r.Title),
                                    Properties: new Dictionary<string, string>
                                    {
                                        { "cwe", r.Cwe },
                                        { "category", r.Category.ToString() }
                                    }))
                                .ToList())),
                    Results: results)
            });

        output.Write(Encoding.UTF8.GetBytes(BidiText.EscapeInJson(JsonSerializer.Serialize(log, s_options))));
    }

    private static string MapSeverity(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => "error",
        DiagnosticSeverity.Warning => "warning",
        DiagnosticSeverity.Info => "note",
        DiagnosticSeverity.Hidden => "none",
        _ => "none"
    };

    private static Dictionary<string, string> Fingerprint(string key) => new(StringComparer.Ordinal) { ["ovsDependency/v1"] = key };

    private static List<SarifLocation> AtFile(string path, int line) =>
    [
        new SarifLocation(
            PhysicalLocation: new SarifPhysicalLocation(
                ArtifactLocation: new SarifArtifactLocation(Uri: path),
                Region: new SarifRegion(StartLine: line, StartColumn: 1, EndLine: line, EndColumn: 1))),
    ];

    private static SarifPhysicalLocation MapLocation(Location location)
    {
        var lineSpan = location.GetLineSpan();
        return new SarifPhysicalLocation(
            ArtifactLocation: new SarifArtifactLocation(
                Uri: lineSpan.Path),
            Region: new SarifRegion(
                StartLine: lineSpan.StartLinePosition.Line + 1,
                StartColumn: lineSpan.StartLinePosition.Character + 1,
                EndLine: lineSpan.EndLinePosition.Line + 1,
                EndColumn: lineSpan.EndLinePosition.Character + 1));
    }
}
