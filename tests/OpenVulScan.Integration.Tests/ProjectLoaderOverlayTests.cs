using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class ProjectLoaderOverlayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    private readonly AdhocWorkspace _workspace = new();

    public ProjectLoaderOverlayTests() => Directory.CreateDirectory(Path.Combine(_root, "P"));

    public void Dispose()
    {
        _workspace.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string P(params string[] parts) => Path.Combine([_root, .. parts]);

    private ProjectId AddProject(string name, string directory)
    {
        Directory.CreateDirectory(directory);
        var info = ProjectInfo.Create(
            ProjectId.CreateNewId(),
            VersionStamp.Create(),
            name,
            name,
            LanguageNames.CSharp,
            filePath: Path.Combine(directory, name + ".csproj"));
        return _workspace.AddProject(info).Id;
    }

    private void AddDocument(ProjectId project, string fullPath, string text) =>
        _workspace.AddDocument(DocumentInfo.Create(
            DocumentId.CreateNewId(project),
            Path.GetFileName(fullPath),
            filePath: fullPath,
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(text), VersionStamp.Create()))));

    private static async Task<string> TextOfAsync(Document document) =>
        (await document.GetTextAsync().ConfigureAwait(false)).ToString();

    private static List<string?> Paths(Solution solution) =>
        solution.Projects.SelectMany(p => p.Documents).Select(d => d.FilePath).ToList();

    [Fact]
    public async Task OverlayReplacesDocumentText()
    {
        var project = AddProject("P", P("P"));
        AddDocument(project, P("P", "A.cs"), "class A { }");

        var result = ProjectLoader.ApplyOverlay(
            _workspace.CurrentSolution,
            new Dictionary<string, string?> { [P("P", "A.cs")] = "class B { }" });

        Assert.Equal("class B { }", await TextOfAsync(result.Projects.Single().Documents.Single()));
    }

    [Fact]
    public void OverlayRemovesDocumentWhenNull()
    {
        var project = AddProject("P", P("P"));
        AddDocument(project, P("P", "A.cs"), "class A { }");
        AddDocument(project, P("P", "B.cs"), "class B { }");

        var result = ProjectLoader.ApplyOverlay(
            _workspace.CurrentSolution,
            new Dictionary<string, string?> { [P("P", "A.cs")] = null });

        Assert.Equal([P("P", "B.cs")], Paths(result));
    }

    [Fact]
    public async Task OverlayAddsFileMissingOnDiskToContainingProject()
    {
        AddProject("Outer", P("P"));
        AddProject("Inner", P("P", "Sub"));
        AddProject("Other", P("Q"));
        var added = P("P", "Sub", "New.cs");

        var result = ProjectLoader.ApplyOverlay(
            _workspace.CurrentSolution,
            new Dictionary<string, string?> { [added] = "class N { }" });

        var project = Assert.Single(result.Projects, p => p.Documents.Any());
        Assert.Equal("Inner", project.Name);
        var document = Assert.Single(project.Documents);
        Assert.Equal(added, document.FilePath);
        Assert.Equal("class N { }", await TextOfAsync(document));
    }

    [Fact]
    public void OverlayDoesNotAddFileExcludedByCompileRemove()
    {
        AddProject("P", P("P"));
        var excluded = P("P", "Excluded.cs");
        File.WriteAllText(excluded, "class X { }");

        var result = ProjectLoader.ApplyOverlay(
            _workspace.CurrentSolution,
            new Dictionary<string, string?> { [excluded] = "class Y { }" });

        Assert.Empty(Paths(result));
    }

    [Fact]
    public void OverlayIgnoresRemovalOfUnknownFile()
    {
        var project = AddProject("P", P("P"));
        AddDocument(project, P("P", "A.cs"), "class A { }");

        var result = ProjectLoader.ApplyOverlay(
            _workspace.CurrentSolution,
            new Dictionary<string, string?> { [P("P", "Gone.cs")] = null });

        Assert.Equal([P("P", "A.cs")], Paths(result));
    }

    [Fact]
    public async Task OverlayMatchesForwardSlashKeys()
    {
        var project = AddProject("P", P("P"));
        AddDocument(project, P("P", "A.cs"), "class A { }");
        var key = P("P", "A.cs").Replace('\\', '/');
        if (OperatingSystem.IsWindows())
        {
            key = char.ToLowerInvariant(key[0]) + key[1..];
        }

        var result = ProjectLoader.ApplyOverlay(
            _workspace.CurrentSolution,
            new Dictionary<string, string?> { [key] = "class B { }" });

        Assert.Equal("class B { }", await TextOfAsync(result.Projects.Single().Documents.Single()));
    }
}
