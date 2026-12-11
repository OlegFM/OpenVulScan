using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class PrettyEmitterTests
{
    private static readonly string s_base = Path.Combine(Path.GetTempPath(), "ovs-pretty", "repo");
    private static readonly string s_nl = Environment.NewLine;

    [Fact]
    public async Task GroupsByFileSortsAndAligns()
    {
        var output = await WriteAsync(
        [
            At("src/App/UserService.cs", 40, 17, "V3080", DiagnosticSeverity.Error, "Possible null dereference of 'user'"),
            At("src/App/Report.cs", 7, 5, "V3022", DiagnosticSeverity.Warning, "Expression 'x > 0' is always true"),
            At("src/App/UserService.cs", 12, 9, "V3001", DiagnosticSeverity.Warning, "Identical sub-expressions 'a == b' on both sides of '&&'"),
        ]);

        Assert.Equal(
            Lines(
                "src/App/Report.cs",
                "  7:5  warning  V3022  Expression 'x > 0' is always true",
                "",
                "src/App/UserService.cs",
                "  12:9   warning  V3001  Identical sub-expressions 'a == b' on both sides of '&&'",
                "  40:17  error    V3080  Possible null dereference of 'user'",
                "",
                "3 findings (1 error, 2 warnings) in 2 files, 0 analysis failures"),
            output);
    }

    [Fact]
    public async Task NoLocationGroupComesLast()
    {
        var output = await WriteAsync(
        [
            Diagnostic.Create(Descriptor("V3002", DiagnosticSeverity.Error, "Somewhere"), Location.None),
            At("src/A.cs", 1, 1, "V3001", DiagnosticSeverity.Warning, "Located"),
        ]);

        Assert.Equal(
            Lines(
                "src/A.cs",
                "  1:1  warning  V3001  Located",
                "",
                "(no location)",
                "  error  V3002  Somewhere",
                "",
                "2 findings (1 error, 1 warning) in 1 file, 0 analysis failures"),
            output);
    }

    [Fact]
    public async Task RootedPathsAreRelativeToBaseDirectory()
    {
        var file = Path.Combine(s_base, "src", "A.cs");

        var output = await WriteAsync([At(file, 1, 1, "V3001", DiagnosticSeverity.Warning, "M")]);

        Assert.StartsWith(Path.Combine("src", "A.cs") + s_nl, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PathsOutsideBaseDirectoryStayAbsolute()
    {
        var file = Path.Combine(Path.GetTempPath(), "ovs-pretty", "other", "B.cs");

        var output = await WriteAsync([At(file, 1, 1, "V3001", DiagnosticSeverity.Warning, "M")]);

        Assert.StartsWith(file + s_nl, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("first\nsecond")]
    [InlineData("first\r\nsecond")]
    public async Task MultilineMessageIsIndented(string message)
    {
        var output = await WriteAsync(
            [At("src/A.cs", 1, 1, "V3001", DiagnosticSeverity.Warning, message)],
            [new AnalysisFail("F001", message)]);

        var lines = output.Split(s_nl);
        Assert.Equal("  1:1  warning  V3001  first", lines[1]);
        Assert.Equal(new string(' ', "  1:1  warning  V3001  ".Length) + "second", lines[2]);
        Assert.Equal("Analysis failures", lines[4]);
        Assert.Equal("  F001  first", lines[5]);
        Assert.Equal(new string(' ', "  F001  ".Length) + "second", lines[6]);
    }

    [Fact]
    public async Task FailuresSectionListsEachFailure()
    {
        var output = await WriteAsync(
            [],
            [
                new AnalysisFail("F001", "Fail message", "src/Bar.cs", 5),
                new AnalysisFail("F002", "Fail no path", null, null),
                new AnalysisFail("F003", "Fail no line", "src/Baz.cs", null),
            ]);

        Assert.Equal(
            Lines(
                "Analysis failures",
                "  F001  src/Bar.cs:5  Fail message",
                "  F002  Fail no path",
                "  F003  src/Baz.cs  Fail no line",
                "",
                "No findings, 3 analysis failures"),
            output);
    }

    [Fact]
    public async Task SummaryForOneWarning()
    {
        var output = await WriteAsync([At("src/A.cs", 1, 1, "V3001", DiagnosticSeverity.Warning, "M")]);

        Assert.Equal("1 finding (1 warning) in 1 file, 0 analysis failures", LastLine(output));
    }

    [Fact]
    public async Task SummaryCountsSeveritiesFilesAndFailures()
    {
        var output = await WriteAsync(
            [
                At("src/A.cs", 1, 1, "V3080", DiagnosticSeverity.Error, "M"),
                At("src/A.cs", 2, 1, "V3001", DiagnosticSeverity.Warning, "M"),
                At("src/B.cs", 1, 1, "V3001", DiagnosticSeverity.Warning, "M"),
            ],
            [new AnalysisFail("V051", "missing reference")]);

        Assert.Equal("3 findings (1 error, 2 warnings) in 2 files, 1 analysis failure", LastLine(output));
    }

    [Fact]
    public async Task SummaryNamesInfoAndHiddenAndOmitsFilesWithoutLocations()
    {
        var output = await WriteAsync(
        [
            Diagnostic.Create(Descriptor("V3001", DiagnosticSeverity.Info, "M"), Location.None),
            Diagnostic.Create(Descriptor("V3002", DiagnosticSeverity.Info, "M"), Location.None),
            Diagnostic.Create(Descriptor("V3003", DiagnosticSeverity.Hidden, "M"), Location.None),
        ]);

        Assert.Contains("  info    V3001  M", output, StringComparison.Ordinal);
        Assert.Contains("  hidden  V3003  M", output, StringComparison.Ordinal);
        Assert.Equal("3 findings (2 info, 1 hidden), 0 analysis failures", LastLine(output));
    }

    [Fact]
    public async Task EmptyReportSaysNoFindings()
    {
        var output = await WriteAsync([]);

        Assert.Equal("No findings, 0 analysis failures" + s_nl, output);
    }

    [Fact]
    public async Task ColorWrapsSeverityAndHeaders()
    {
        var output = await WriteAsync(
            [
                At("src/A.cs", 1, 1, "V3001", DiagnosticSeverity.Warning, "M"),
                At("src/A.cs", 2, 1, "V3080", DiagnosticSeverity.Error, "N"),
            ],
            [new AnalysisFail("V052", "build failed")],
            color: true);

        Assert.StartsWith("\u001b[1msrc/A.cs\u001b[0m" + s_nl, output, StringComparison.Ordinal);
        Assert.Contains("  1:1  \u001b[33mwarning\u001b[0m  V3001  M" + s_nl, output, StringComparison.Ordinal);
        Assert.Contains("  2:1  \u001b[31merror\u001b[0m    V3080  N" + s_nl, output, StringComparison.Ordinal);
        Assert.Contains("\u001b[1mAnalysis failures\u001b[0m" + s_nl, output, StringComparison.Ordinal);
        Assert.Contains("  \u001b[31mV052\u001b[0m  build failed" + s_nl, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoColorHasNoEscapeCodes()
    {
        var output = await WriteAsync(
            [
                At("src/A.cs", 1, 1, "V3001", DiagnosticSeverity.Warning, "M"),
                Diagnostic.Create(Descriptor("V3002", DiagnosticSeverity.Error, "N"), Location.None),
            ],
            [new AnalysisFail("V052", "build failed", "src/A.csproj", null)],
            color: false);

        Assert.DoesNotContain("\u001b", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ControlAndBidiCharactersAreShownEscaped()
    {
        var output = await WriteAsync(
            [At("src/\u001b]0;title\u0007A.cs", 1, 1, "V3001", DiagnosticSeverity.Warning, "a\u001b[2Jb\u202Ec\td")],
            [new AnalysisFail("V052", "x\u009by\u2066z", "p\u0007.csproj", null)],
            color: false);

        foreach (var c in new[] { '\u001b', '\u0007', '\u009b', '\u202E', '\u2066' })
        {
            Assert.DoesNotContain(c.ToString(), output, StringComparison.Ordinal);
        }

        Assert.Contains("src/\\u001B]0;title\\u0007A.cs", output, StringComparison.Ordinal);
        Assert.Contains("a\\u001B[2Jb\\u202Ec\td", output, StringComparison.Ordinal);
        Assert.Contains("p\\u0007.csproj", output, StringComparison.Ordinal);
        Assert.Contains("x\\u009By\\u2066z", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CyrillicSurvivesAsUtf8()
    {
        using var stream = new MemoryStream();
        await PrettyEmitter.WriteAsync(
            [At("src/Заказы/A.cs", 1, 1, "V3001", DiagnosticSeverity.Warning, "Переменная 'имя'")],
            [],
            stream,
            s_base,
            color: false,
            cancellationToken: CancellationToken.None);

        var bytes = stream.ToArray();
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "no BOM expected");
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("src/Заказы/A.cs", text, StringComparison.Ordinal);
        Assert.Contains("Переменная 'имя'", text, StringComparison.Ordinal);
    }

    private static async Task<string> WriteAsync(
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<AnalysisFail>? fails = null,
        bool color = false)
    {
        using var stream = new MemoryStream();
        await PrettyEmitter.WriteAsync(diagnostics, fails ?? [], stream, s_base, color, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Lines(params string[] lines) => string.Join(s_nl, lines) + s_nl;

    private static string LastLine(string output) =>
        output.Split(s_nl, StringSplitOptions.RemoveEmptyEntries)[^1];

    private static DiagnosticDescriptor Descriptor(string code, DiagnosticSeverity severity, string message) =>
        new(code, "Title", message, "Category", severity, isEnabledByDefault: true);

    /// <summary>A diagnostic at 1-based <paramref name="line"/>:<paramref name="column"/> of a tree with that path.</summary>
    private static Diagnostic At(string path, int line, int column, string code, DiagnosticSeverity severity, string message)
    {
        var text = string.Concat(Enumerable.Repeat(new string(' ', column + 4) + "\n", line));
        var tree = CSharpSyntaxTree.ParseText(text, path: path);
        var start = tree.GetText().Lines[line - 1].Start + column - 1;
        return Diagnostic.Create(Descriptor(code, severity, message), Location.Create(tree, new TextSpan(start, 1)));
    }
}
