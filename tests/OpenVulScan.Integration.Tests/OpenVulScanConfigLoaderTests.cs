using Xunit;

namespace OpenVulScan.Tests;

public class OpenVulScanConfigLoaderTests
{
    [Fact]
    public void ParseReadsAllFields()
    {
        var config = OpenVulScanConfigLoader.Parse("""
            {
              "solution": "OpenVulScan.slnx",
              "baseline": ".openvulscan/baseline.tsv",
              "gate": { "rules": ["V3001", "V3022"] },
              "exclude": ["tests/Fixtures/**"]
            }
            """);

        Assert.Equal("OpenVulScan.slnx", config.Solution);
        Assert.Equal(".openvulscan/baseline.tsv", config.Baseline);
        Assert.Equal(["V3001", "V3022"], config.GateRules);
        Assert.Equal(["tests/Fixtures/**"], config.Exclude);
    }

    [Fact]
    public void ParseAppliesDefaultBaseline()
    {
        var config = OpenVulScanConfigLoader.Parse("""{ "solution": "A.slnx" }""");

        Assert.Equal(OpenVulScanConfigLoader.DefaultBaseline, config.Baseline);
        Assert.Empty(config.GateRules);
        Assert.Empty(config.Exclude);
    }

    [Fact]
    public void ParseAcceptsEmptyGateRules()
    {
        var config = OpenVulScanConfigLoader.Parse("""{ "solution": "A.slnx", "gate": { "rules": [] } }""");

        Assert.Empty(config.GateRules);
    }

    [Fact]
    public void ParseTrimsGateRules()
    {
        var config = OpenVulScanConfigLoader.Parse("""{ "solution": "A.slnx", "gate": { "rules": [" V3001 "] } }""");

        Assert.Equal(["V3001"], config.GateRules);
    }

    [Fact]
    public void ParseRejectsMissingSolution()
    {
        var ex = Assert.Throws<ConfigException>(() => OpenVulScanConfigLoader.Parse("{}"));

        Assert.Contains("solution", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "solution": "A.slnx", "extra": 1 }""", "extra")]
    [InlineData("""{ "solution": "A.slnx", "gate": { "rules": [], "mode": "x" } }""", "mode")]
    public void ParseRejectsUnknownProperty(string json, string property)
    {
        var ex = Assert.Throws<ConfigException>(() => OpenVulScanConfigLoader.Parse(json));

        Assert.Contains(property, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "solution": "/x/A.slnx" }""", "solution")]
    [InlineData("""{ "solution": "//host/share/A.slnx" }""", "solution")]
    [InlineData("""{ "solution": "\\\\host\\share\\A.slnx" }""", "solution")]
    [InlineData("""{ "solution": "C:/x/A.slnx" }""", "solution")]
    [InlineData("""{ "solution": "C:A.slnx" }""", "solution")]
    [InlineData("""{ "solution": "../A.slnx" }""", "solution")]
    [InlineData("""{ "solution": "a/../../A.slnx" }""", "solution")]
    [InlineData("""{ "solution": "A.slnx", "baseline": "/b.tsv" }""", "baseline")]
    [InlineData("""{ "solution": "A.slnx", "baseline": "..\\b.tsv" }""", "baseline")]
    [InlineData("""{ "solution": "A.slnx", "exclude": ["ok/**", "../x/**"] }""", "exclude[1]")]
    [InlineData("""{ "solution": "A.slnx", "exclude": ["C:x"] }""", "exclude[0]")]
    public void ParseRejectsRootedOrParentPaths(string json, string property)
    {
        var ex = Assert.Throws<ConfigException>(() => OpenVulScanConfigLoader.Parse(json));

        Assert.Contains(property, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "solution": 5 }""", "solution")]
    [InlineData("""{ "solution": "A.slnx", "baseline": 5 }""", "baseline")]
    [InlineData("""{ "solution": "A.slnx", "exclude": "x" }""", "exclude")]
    [InlineData("""{ "solution": "A.slnx", "exclude": [1] }""", "exclude[0]")]
    [InlineData("""{ "solution": "A.slnx", "gate": [] }""", "gate")]
    [InlineData("""{ "solution": "A.slnx", "gate": { "rules": "V3001" } }""", "gate.rules")]
    [InlineData("""{ "solution": "A.slnx", "gate": { "rules": [1] } }""", "gate.rules[0]")]
    [InlineData("[]", "root")]
    public void ParseRejectsWrongTypes(string json, string property)
    {
        var ex = Assert.Throws<ConfigException>(() => OpenVulScanConfigLoader.Parse(json));

        Assert.Contains(property, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseAcceptsCommentsAndTrailingCommas()
    {
        var config = OpenVulScanConfigLoader.Parse("""
            {
              // the solution
              "solution": "A.slnx", /* inline */
              "exclude": ["x/**",],
            }
            """);

        Assert.Equal("A.slnx", config.Solution);
        Assert.Equal(["x/**"], config.Exclude);
    }

    [Fact]
    public void ParseNormalizesBackslashes()
    {
        var config = OpenVulScanConfigLoader.Parse("""
            { "solution": "src\\A.slnx", "baseline": "b\\base.tsv", "exclude": ["tests\\Fixtures\\**"] }
            """);

        Assert.Equal("src/A.slnx", config.Solution);
        Assert.Equal("b/base.tsv", config.Baseline);
        Assert.Equal(["tests/Fixtures/**"], config.Exclude);
    }

    [Fact]
    public void ParseRejectsInvalidJson()
    {
        var ex = Assert.Throws<ConfigException>(() => OpenVulScanConfigLoader.Parse("{ not json"));

        Assert.IsAssignableFrom<System.Text.Json.JsonException>(ex.InnerException);
    }

    [Fact]
    public void DependencyAuditDefaultsToReport() =>
        Assert.Equal(DependencyAuditMode.Report, OpenVulScanConfigLoader.Parse("""{ "solution": "A.slnx" }""").DependencyAudit);

    [Theory]
    [InlineData("off", DependencyAuditMode.Off)]
    [InlineData("report", DependencyAuditMode.Report)]
    [InlineData("required", DependencyAuditMode.Required)]
    public void DependencyAuditParsesEachMode(string value, DependencyAuditMode expected) =>
        Assert.Equal(expected, OpenVulScanConfigLoader.Parse($$"""{ "solution": "A.slnx", "dependencyAudit": "{{value}}" }""").DependencyAudit);

    [Theory]
    [InlineData("\"Required\"")]
    [InlineData("\"strict\"")]
    [InlineData("true")]
    public void UnknownDependencyAuditIsAConfigError(string value)
    {
        var ex = Assert.Throws<ConfigException>(() => OpenVulScanConfigLoader.Parse($$"""{ "solution": "A.slnx", "dependencyAudit": {{value}} }"""));

        Assert.Equal(".openvulscan.json: 'dependencyAudit' must be one of: off, report, required.", ex.Message);
    }
}
