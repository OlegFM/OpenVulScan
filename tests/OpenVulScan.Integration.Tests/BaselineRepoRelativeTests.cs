using Xunit;

namespace OpenVulScan.Tests;

[Collection(MsBuildCollection.Name)]
public class BaselineRepoRelativeTests
{
    private static async Task<int> RunAsync(
        BaselineOperation operation,
        string workingDirectory,
        string path,
        string baselinePath,
        string[] rules)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        return await BaselineCommandHandler.ExecuteAsync(
            new BaselineOptions(operation, path, baselinePath, rules, [], workingDirectory),
            output,
            error,
            CancellationToken.None).ConfigureAwait(false);
    }

    [Fact]
    public async Task BaselineCreateWritesRepoRelativePathAndAnalysisHonoursIt()
    {
        var repo = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var app = Path.Combine(repo, "app");
        Directory.CreateDirectory(Path.Combine(app, "src"));
        var projectPath = Path.Combine(app, "Synthetic.csproj");
        await File.WriteAllTextAsync(
            projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n" +
            "</Project>");
        await File.WriteAllTextAsync(
            Path.Combine(app, "src", "Test.cs"),
            "public class Test\n{\n    public void M()\n    {\n        int a = 1;\n        if (a == a) { }\n    }\n}\n");
        var baselinePath = Path.Combine(repo, "baseline.tsv");

        try
        {
            await ProjectRestore.RunAsync(app, projectPath);
            Assert.Equal(0, await RunAsync(BaselineOperation.Create, repo, projectPath, baselinePath, []));

            var entries = BaselineFile.Read(baselinePath).Entries;
            Assert.NotEmpty(entries);
            Assert.All(entries, e => Assert.StartsWith("app/src/", e.FilePath, StringComparison.Ordinal));

            var (diagnostics, _, _) = await AnalysisRunner.RunAnalysisAsync(
                projectPath, null, null, baselinePath, CancellationToken.None);
            Assert.DoesNotContain(diagnostics, d => d.Id == "V3001");
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    [Fact]
    public async Task BaselineUpdateRebasesLegacyFileSoOnlyRepoRelativeRowsAreWritten()
    {
        var repo = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var app = Path.Combine(repo, "app");
        Directory.CreateDirectory(Path.Combine(app, "src"));
        var projectPath = Path.Combine(app, "Synthetic.csproj");
        await File.WriteAllTextAsync(
            projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n" +
            "</Project>");
        await File.WriteAllTextAsync(
            Path.Combine(app, "src", "Test.cs"),
            "public class Test\n{\n    public void M()\n    {\n        int a = 1;\n        if (a == a) { }\n    }\n}\n");
        var baselinePath = Path.Combine(repo, "legacy.suppress");
        await File.WriteAllTextAsync(
            baselinePath,
            "# OpenVulScan suppression baseline\n# Generated: 2026-01-01T00:00:00Z\n\n" +
            "V3001\tsrc/Test.cs\t6\t13\tDEADBEEF\n");

        try
        {
            await ProjectRestore.RunAsync(app, projectPath);
            Assert.Equal(0, await RunAsync(BaselineOperation.Update, repo, projectPath, baselinePath, ["V3001"]));

            var document = BaselineFile.Read(baselinePath);
            Assert.Equal(2, document.Version);
            Assert.NotEmpty(document.Entries);
            Assert.All(document.Entries, e => Assert.StartsWith("app/src/", e.FilePath, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }
}
