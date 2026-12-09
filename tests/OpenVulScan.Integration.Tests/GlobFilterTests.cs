using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace OpenVulScan.Tests;

[Collection(MsBuildCollection.Name)]
public class GlobFilterTests
{
    private static string CreateRepo()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        Directory.CreateDirectory(Path.Combine(root, "src", "Keep"));
        Directory.CreateDirectory(Path.Combine(root, "src", "Skip"));
        File.WriteAllText(
            Path.Combine(root, "P.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n" +
            "</Project>");
        const string Source = "class {0} {{ int M(int a) {{ return a == a ? 1 : 0; }} }}";
        File.WriteAllText(
            Path.Combine(root, "src", "Keep", "A.cs"),
            string.Format(CultureInfo.InvariantCulture, Source, "A"));
        File.WriteAllText(
            Path.Combine(root, "src", "Skip", "B.cs"),
            string.Format(CultureInfo.InvariantCulture, Source, "B"));
        return root;
    }

    private static string[] V3001Files(AnalysisResult result) =>
        [.. result.Diagnostics
            .Where(d => d.Id == "V3001")
            .Select(d => Path.GetFileName(d.Location.GetLineSpan().Path))];

    [Fact]
    public async Task ExcludeGlobIsRelativeToRepoRoot()
    {
        var root = CreateRepo();
        try
        {
            var result = await AnalysisRunner.RunAsync(
                new AnalysisRequest(Path.Combine(root, "P.csproj")) { Exclude = ["src/Skip/**"] },
                CancellationToken.None);

            Assert.Equal(["A.cs"], V3001Files(result));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IncludeGlobIsRelativeToRepoRoot()
    {
        var root = CreateRepo();
        try
        {
            var result = await AnalysisRunner.RunAsync(
                new AnalysisRequest(Path.Combine(root, "P.csproj")) { Include = ["src/Keep/**"] },
                CancellationToken.None);

            Assert.Equal(["A.cs"], V3001Files(result));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzedFilePathsUseThePlatformPathComparer()
    {
        var root = CreateRepo();
        try
        {
            var result = await AnalysisRunner.RunAsync(
                new AnalysisRequest(Path.Combine(root, "P.csproj")),
                CancellationToken.None);

            var a = Path.GetFullPath(Path.Combine(root, "src", "Keep", "A.cs"));
            Assert.Contains(a, result.AnalyzedFilePaths);
            Assert.Equal(
                OperatingSystem.IsWindows(),
                result.AnalyzedFilePaths.Contains(a.ToUpperInvariant()));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
