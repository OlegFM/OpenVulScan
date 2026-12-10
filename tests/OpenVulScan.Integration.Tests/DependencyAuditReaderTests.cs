using System.Text.Json.Nodes;
using Xunit;

namespace OpenVulScan.Tests;

/// <summary>
/// NuGet audit results of one <c>project.assets.json</c> (bead ovs-aqr): vulnerable packages that reach the output, and
/// the reasons the check is incomplete. Synthetic assets files; no restore.
/// </summary>
public sealed class DependencyAuditReaderTests : IDisposable
{
    private const string ProjectPath = "C:/repo/App/App.csproj";
    private const string Advisory = "https://github.com/advisories/GHSA-aaaa-bbbb-cccc";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ovs-audit-" + Guid.NewGuid().ToString("N"));

    public DependencyAuditReaderTests() => Directory.CreateDirectory(_root);

    private string AssetsPath => Path.Combine(_root, "project.assets.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ShippedVulnerablePackageIsListed()
    {
        WriteAssets(Targets(("net10.0", "Pkcs/9.0.0", Shipped)), Log("NU1903", "Pkcs", "net10.0"));

        var report = DependencyAuditReader.Read(ProjectPath, AssetsPath);

        var vulnerability = Assert.Single(report.Vulnerabilities);
        Assert.Equal(new DependencyVulnerability(ProjectPath, "Pkcs", "9.0.0", "NU1903", "high", new Uri(Advisory), Message("Pkcs", "high")), vulnerability);
        Assert.Empty(report.Gaps);
    }

    [Fact]
    public void PackageWithOnlyPlaceholderAssetsIsSkipped()
    {
        WriteAssets(Targets(("net10.0", "ImageSharp/1.0.4", Placeholder)), Log("NU1903", "ImageSharp", "net10.0"));

        Assert.Empty(DependencyAuditReader.Read(ProjectPath, AssetsPath).Vulnerabilities);
    }

    [Fact]
    public void RuntimeTargetsCountAsShipped()
    {
        var entry = Placeholder();
        entry["runtimeTargets"] = new JsonObject { ["runtimes/win/lib/net9.0/X.dll"] = new JsonObject { ["rid"] = "win" } };
        WriteAssets(Targets(("net10.0", "X/1.0.0", () => entry)), Log("NU1901", "X", "net10.0"));

        Assert.Equal("low", Assert.Single(DependencyAuditReader.Read(ProjectPath, AssetsPath).Vulnerabilities).Severity);
    }

    [Fact]
    public void EntryWithoutTargetGraphsChecksEveryGraph()
    {
        WriteAssets(Targets(("net8.0", "X/1.0.0", Placeholder), ("net10.0/win-x64", "X/1.0.0", Shipped)), Log("NU1904", "X"));

        Assert.Equal("critical", Assert.Single(DependencyAuditReader.Read(ProjectPath, AssetsPath).Vulnerabilities).Severity);
    }

    [Fact]
    public void OnlyTheEntrysTargetGraphsAreChecked()
    {
        WriteAssets(Targets(("net8.0", "X/1.0.0", Placeholder), ("net10.0", "X/1.0.0", Shipped)), Log("NU1902", "X", "net8.0"));

        Assert.Empty(DependencyAuditReader.Read(ProjectPath, AssetsPath).Vulnerabilities);
    }

    [Fact]
    public void EachAdvisoryIsOneRow()
    {
        var second = Log("NU1902", "Pkcs", "net10.0");
        second["message"] = "Package 'Pkcs' 9.0.0 has a known moderate severity vulnerability, https://github.com/advisories/GHSA-dddd";
        WriteAssets(Targets(("net10.0", "Pkcs/9.0.0", Shipped)), Log("NU1903", "Pkcs", "net10.0"), second);

        var report = DependencyAuditReader.Read(ProjectPath, AssetsPath);

        Assert.Equal(["high", "moderate"], report.Vulnerabilities.Select(v => v.Severity));
        Assert.Equal(new Uri("https://github.com/advisories/GHSA-dddd"), report.Vulnerabilities[1].Advisory);
    }

    [Theory]
    [InlineData("NU1900", "Error occurred while getting package vulnerability data: Unable to load the service index for source https://feed.invalid/index.json.")]
    [InlineData("NU1905", "Audit source 'https://feed.invalid/index.json' did not provide any vulnerability data.")]
    public void IncompleteCheckIsAGap(string code, string message)
    {
        WriteAssets(new JsonObject(), new JsonObject { ["code"] = code, ["level"] = "Warning", ["message"] = message });

        var gap = Assert.Single(DependencyAuditReader.Read(ProjectPath, AssetsPath).Gaps);
        Assert.Equal(new DependencyAuditGap(ProjectPath, message), gap);
    }

    [Fact]
    public void DisabledAuditIsAGap()
    {
        WriteAssets(new JsonObject(), enableAudit: "false");

        Assert.Contains("NuGetAudit", Assert.Single(DependencyAuditReader.Read(ProjectPath, AssetsPath).Gaps).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnreadableAssetsFileIsAGap()
    {
        File.WriteAllText(AssetsPath, "{ not json");

        var gap = Assert.Single(DependencyAuditReader.Read(ProjectPath, AssetsPath).Gaps);
        Assert.StartsWith("could not read " + AssetsPath, gap.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CleanLogHasNothing()
    {
        WriteAssets(Targets(("net10.0", "Pkcs/9.0.0", Shipped)));

        Assert.Equal(DependencyAuditReport.Empty.Vulnerabilities, DependencyAuditReader.Read(ProjectPath, AssetsPath).Vulnerabilities);
        Assert.Empty(DependencyAuditReader.Read(ProjectPath, AssetsPath).Gaps);
    }

    private static JsonObject Shipped() => new()
    {
        ["type"] = "package",
        ["compile"] = new JsonObject { ["lib/net9.0/X.dll"] = new JsonObject() },
        ["runtime"] = new JsonObject { ["lib/net9.0/X.dll"] = new JsonObject() },
    };

    private static JsonObject Placeholder() => new()
    {
        ["type"] = "package",
        ["compile"] = new JsonObject { ["lib/netcoreapp3.1/_._"] = new JsonObject() },
        ["runtime"] = new JsonObject { ["lib/netcoreapp3.1/_._"] = new JsonObject() },
    };

    private static JsonObject Targets(params (string Graph, string Key, Func<JsonObject> Entry)[] packages)
    {
        var targets = new JsonObject();
        foreach (var (graph, key, entry) in packages)
        {
            if (targets[graph] is not JsonObject libraries)
            {
                targets[graph] = libraries = new JsonObject();
            }

            libraries[key] = entry();
        }

        return targets;
    }

    private static string Message(string id, string severity) =>
        $"Package '{id}' 9.0.0 has a known {severity} severity vulnerability, {Advisory}";

    private static JsonObject Log(string code, string id, params string[] graphs)
    {
        var severity = code switch { "NU1901" => "low", "NU1902" => "moderate", "NU1903" => "high", _ => "critical" };
        var entry = new JsonObject
        {
            ["code"] = code,
            ["level"] = "Warning",
            ["warningLevel"] = 1,
            ["message"] = Message(id, severity),
            ["libraryId"] = id,
        };
        if (graphs.Length > 0)
        {
            entry["targetGraphs"] = new JsonArray(graphs.Select(g => (JsonNode)JsonValue.Create(g)).ToArray());
        }

        return entry;
    }

    private void WriteAssets(JsonObject targets, params JsonObject[] logs) => WriteAssets(targets, "true", logs);

    private void WriteAssets(JsonObject targets, string enableAudit, params JsonObject[] logs)
    {
        var document = new JsonObject
        {
            ["version"] = 3,
            ["targets"] = targets,
            ["project"] = new JsonObject
            {
                ["restore"] = new JsonObject
                {
                    ["restoreAuditProperties"] = new JsonObject { ["enableAudit"] = enableAudit },
                },
            },
            ["logs"] = new JsonArray(logs),
        };
        File.WriteAllText(AssetsPath, document.ToJsonString());
    }
}
