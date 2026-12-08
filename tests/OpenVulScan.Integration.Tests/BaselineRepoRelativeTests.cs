using Xunit;

namespace OpenVulScan.Tests;

[Collection(MsBuildCollection.Name)]
public class BaselineRepoRelativeTests
{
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
            Assert.Equal(0, await BaselineCommandHandler.CreateAsync(projectPath, baselinePath, CancellationToken.None));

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
}
