using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace OpenVulScan.Tests;

public class SymbolDispatcherOwnAssemblyTests
{
    private const string LibSource = "public class Eq { public override bool Equals(object? o) => true; }";
    private const string AppSource = "public class Clean { }";

    [Fact]
    public async Task ReferencedCompilationSymbolsAreNotReported()
    {
        var corlib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);

        var lib = CSharpCompilation.Create(
            "Lib",
            [CSharpSyntaxTree.ParseText(LibSource, path: "/r/Lib/Eq.cs")],
            [corlib],
            options);
        var app = CSharpCompilation.Create(
            "App",
            [CSharpSyntaxTree.ParseText(AppSource, path: "/r/App/Clean.cs")],
            [lib.ToMetadataReference(), corlib],
            options);

        var registry = new RuleRegistry();
        registry.Scan(typeof(AstRulesPlaceholder).Assembly);
        var scheduler = new RuleScheduler(registry);

        var appDiagnostics = await scheduler.AnalyzeAsync(app, CancellationToken.None);
        var libDiagnostics = await scheduler.AnalyzeAsync(lib, CancellationToken.None);

        Assert.DoesNotContain(appDiagnostics, d => d.Id == "V3110");
        Assert.Single(libDiagnostics, d => d.Id == "V3110");
    }
}
