using System.CommandLine;
using System.CommandLine.Parsing;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class AnalyzeCommandParseTests
{
    [Fact]
    public void PrettyAloneParses() => Assert.Empty(Parse("analyze app.slnx --pretty").Errors);

    [Fact]
    public void FormatAloneStillParses() => Assert.Empty(Parse("analyze app.slnx --format json").Errors);

    [Theory]
    [InlineData("sarif")]
    [InlineData("json")]
    [InlineData("text")]
    public void PrettyWithExplicitFormatIsAnError(string format)
    {
        var error = Assert.Single(Parse($"analyze app.slnx --pretty --format {format}").Errors);

        Assert.Contains("--pretty", error.Message, StringComparison.Ordinal);
        Assert.Contains("--format", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("off", DependencyAuditMode.Off)]
    [InlineData("report", DependencyAuditMode.Report)]
    [InlineData("required", DependencyAuditMode.Required)]
    public void DependencyAuditParsesEachMode(string value, DependencyAuditMode expected)
    {
        var result = Parse($"analyze app.slnx --dependency-audit {value}");

        Assert.Empty(result.Errors);
        Assert.Equal(expected, AnalyzeCommand.DependencyAuditOf(result));
    }

    [Fact]
    public void DependencyAuditDefaultsToReport() =>
        Assert.Equal(DependencyAuditMode.Report, AnalyzeCommand.DependencyAuditOf(Parse("analyze app.slnx")));

    [Fact]
    public void UnknownDependencyAuditIsAnError() =>
        Assert.NotEmpty(Parse("analyze app.slnx --dependency-audit strict").Errors);

    [Theory]
    [InlineData(null, false, null, true)]
    [InlineData(null, false, "", true)]
    [InlineData("out.txt", false, null, false)]
    [InlineData(null, true, null, false)]
    [InlineData(null, false, "1", false)]
    public void UseColorOnlyForAnInteractiveTerminal(string? output, bool redirected, string? noColor, bool expected) =>
        Assert.Equal(expected, AnalyzeCommand.UseColor(output, redirected, noColor));

    private static ParseResult Parse(string commandLine)
    {
        var root = new RootCommand();
        root.AddCommand(new AnalyzeCommand());
        return root.Parse(commandLine);
    }
}
