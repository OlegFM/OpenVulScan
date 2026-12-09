using Xunit;

namespace OpenVulScan.Tests;

[Collection(MsBuildCollection.Name)]
public sealed class ProjectLoaderOverlayMsBuildTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());

    public ProjectLoaderOverlayMsBuildTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task LoadProjectAppliesOverlayBeforeCompilation()
    {
        var csproj = Path.Combine(_root, "Synthetic.csproj");
        await File.WriteAllTextAsync(
            csproj,
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n" +
            "</Project>",
            CancellationToken.None);
        var source = Path.Combine(_root, "A.cs");
        const string Dirty = "public class T { public void M() { int a = 1; if (a == a) { } } }\n";
        await File.WriteAllTextAsync(source, Dirty, CancellationToken.None);

        var plain = await AnalysisRunner.RunAsync(new AnalysisRequest(csproj), CancellationToken.None);
        Assert.Contains(plain.Diagnostics, d => d.Id == "V3001");

        var overlaid = await AnalysisRunner.RunAsync(
            new AnalysisRequest(csproj)
            {
                Overlay = new Dictionary<string, string?>
                {
                    [source] = "public class T { public void M() { int a = 1; if (a == 2) { } } }\n",
                },
            },
            CancellationToken.None);

        Assert.DoesNotContain(overlaid.Diagnostics, d => d.Id == "V3001");
        Assert.Equal(Dirty, await File.ReadAllTextAsync(source, CancellationToken.None));
    }
}
