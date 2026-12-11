using System.Text;
using System.Text.Json;
using Xunit;

namespace OpenVulScan.Tests;

/// <summary>The "Vulnerable dependencies" section in every analyze format (bead ovs-aqr).</summary>
public sealed class DependencyReportEmitterTests
{
    private const string App = "src/App/App.csproj";
    private const string Lib = "src/Lib/Lib.csproj";
    private const string Disabled = "NuGet audit is disabled for this project (NuGetAudit=false)";
    private static readonly string s_nl = Environment.NewLine;
    private static readonly string s_base = Path.Combine(Path.GetTempPath(), "ovs-pretty", "repo");

    private static readonly DependencyAuditReport s_report = new(
        [
            new DependencyVulnerability(App, "Pkcs", "9.0.0", "NU1903", "high", new Uri("https://github.com/advisories/GHSA-aaaa"),
                "Package 'Pkcs' 9.0.0 has a known high severity vulnerability, https://github.com/advisories/GHSA-aaaa"),
            new DependencyVulnerability(App, "Old", string.Empty, "NU1901", "low", null, "Package 'Old' has a known low severity vulnerability"),
        ],
        [new DependencyAuditGap(Lib, Disabled)]);

    [Fact]
    public async Task TextListsVulnerabilitiesAndGaps()
    {
        using var stream = new MemoryStream();
        await TextEmitter.WriteAsync([], [], stream, s_report, CancellationToken.None);

        Assert.Equal(
            $"{App}: [VULNERABLE] Pkcs 9.0.0 (high) https://github.com/advisories/GHSA-aaaa{s_nl}"
            + $"{App}: [VULNERABLE] Old (low){s_nl}"
            + $"{Lib}: [AUDIT] {Disabled}{s_nl}",
            Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task PrettyAddsASectionAndCountsVulnerabilities()
    {
        using var stream = new MemoryStream();
        await PrettyEmitter.WriteAsync([], [], stream, s_base, color: false, s_report, CancellationToken.None);

        Assert.Equal(
            string.Join(
                s_nl,
                "Vulnerable dependencies",
                $"  {App}",
                "    high      Pkcs 9.0.0  https://github.com/advisories/GHSA-aaaa",
                "    low       Old",
                $"  {Lib}",
                $"    check incomplete: {Disabled}",
                string.Empty,
                "No findings, 0 analysis failures, 2 vulnerable dependencies") + s_nl,
            Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task PrettySummaryCountsOneVulnerability()
    {
        using var stream = new MemoryStream();
        await PrettyEmitter.WriteAsync(
            [], [], stream, s_base, color: false, s_report with { Vulnerabilities = [s_report.Vulnerabilities[0]], Gaps = [] }, CancellationToken.None);

        Assert.EndsWith("No findings, 0 analysis failures, 1 vulnerable dependency" + s_nl, Encoding.UTF8.GetString(stream.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrettySummaryCountsPackagesNotAdvisories()
    {
        var second = s_report.Vulnerabilities[0] with { Code = "NU1902", Severity = "moderate", Advisory = new Uri("https://github.com/advisories/GHSA-bbbb") };
        using var stream = new MemoryStream();
        await PrettyEmitter.WriteAsync(
            [], [], stream, s_base, color: false, new DependencyAuditReport([s_report.Vulnerabilities[0], second], []), CancellationToken.None);

        Assert.EndsWith("No findings, 0 analysis failures, 1 vulnerable dependency" + s_nl, Encoding.UTF8.GetString(stream.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public void SarifFingerprintsTellPackagesInOneProjectApart()
    {
        var other = s_report.Vulnerabilities[0] with { PackageId = "Other", Advisory = new Uri("https://github.com/advisories/GHSA-cccc") };
        using var stream = new MemoryStream();
        new SarifWriter("OpenVulScan", "1.0.0").Write([], [], [], stream, new DependencyAuditReport([s_report.Vulnerabilities[0], other], s_report.Gaps));

        using var document = JsonDocument.Parse(stream.ToArray());
        var fingerprints = document.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
            .Select(r => r.GetProperty("partialFingerprints").GetProperty("ovsDependency/v1").GetString())
            .ToList();
        Assert.Equal(
            ["PKCS|9.0.0|https://github.com/advisories/GHSA-aaaa", "OTHER|9.0.0|https://github.com/advisories/GHSA-cccc", "AUDIT|" + Disabled],
            fingerprints);
    }

    [Fact]
    public async Task JsonHasBothArrays()
    {
        using var stream = new MemoryStream();
        await JsonEmitter.WriteAsync([], [], [], stream, s_report, CancellationToken.None);

        using var document = JsonDocument.Parse(stream.ToArray());
        var vulnerabilities = document.RootElement.GetProperty("dependencyVulnerabilities");
        Assert.Equal(2, vulnerabilities.GetArrayLength());
        var first = vulnerabilities[0];
        Assert.Equal(App, first.GetProperty("project").GetString());
        Assert.Equal("Pkcs", first.GetProperty("package").GetString());
        Assert.Equal("9.0.0", first.GetProperty("version").GetString());
        Assert.Equal("NU1903", first.GetProperty("code").GetString());
        Assert.Equal("high", first.GetProperty("severity").GetString());
        Assert.Equal("https://github.com/advisories/GHSA-aaaa", first.GetProperty("advisory").GetString());
        Assert.Equal(s_report.Vulnerabilities[0].Message, first.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, vulnerabilities[1].GetProperty("advisory").ValueKind);
        var gap = Assert.Single(document.RootElement.GetProperty("dependencyAuditGaps").EnumerateArray());
        Assert.Equal(Lib, gap.GetProperty("project").GetString());
        Assert.Equal(Disabled, gap.GetProperty("message").GetString());
    }

    [Fact]
    public async Task JsonWithoutReportHasEmptyArrays()
    {
        using var stream = new MemoryStream();
        await JsonEmitter.WriteAsync([], [], [], stream, cancellationToken: CancellationToken.None);

        using var document = JsonDocument.Parse(stream.ToArray());
        Assert.Equal(0, document.RootElement.GetProperty("dependencyVulnerabilities").GetArrayLength());
        Assert.Equal(0, document.RootElement.GetProperty("dependencyAuditGaps").GetArrayLength());
    }

    [Fact]
    public void SarifHasAResultPerVulnerabilityAndGap()
    {
        using var stream = new MemoryStream();
        new SarifWriter("OpenVulScan", "1.0.0").Write([], [], [], stream, s_report);

        using var document = JsonDocument.Parse(stream.ToArray());
        var results = document.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
            .Select(r => (
                Rule: r.GetProperty("ruleId").GetString(),
                Level: r.GetProperty("level").GetString(),
                Uri: r.GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("artifactLocation").GetProperty("uri").GetString()))
            .ToList();
        Assert.Equal([("NU1903", "error", App), ("NU1901", "note", App), ("DependencyAudit", "note", Lib)], results);
    }
}
