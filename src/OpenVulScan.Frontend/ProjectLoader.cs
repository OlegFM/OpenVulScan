using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace OpenVulScan;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Performance",
    "CA1822:Mark members as static",
    Justification = "Instance API for future extensibility")]
public class ProjectLoader
{
    private static readonly Lock RegistrationLock = new();
    private static bool _isRegistered;

    public Task<LoadedProject> LoadProjectAsync(string path, CancellationToken ct) =>
        LoadProjectAsync(path, null, ct);

    public async Task<LoadedProject> LoadProjectAsync(
        string path,
        IReadOnlyDictionary<string, string?>? overlay,
        CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            throw new ProjectLoadException($"Project file not found: {path}");
        }

        EnsureMsBuildRegistered();

        var workspaceDiagnostics = new List<WorkspaceDiagnostic>();
        using var workspace = MSBuildWorkspace.Create();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            workspaceDiagnostics.Add(e.Diagnostic);
        });

        try
        {
            var project = await workspace.OpenProjectAsync(path, cancellationToken: ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            ReclassifyRestoreWarnings(workspaceDiagnostics, project.Solution);

            if (overlay is not null)
            {
                project = ApplyOverlay(project.Solution, overlay).GetProject(project.Id)!;
            }

            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null)
            {
                throw new ProjectLoadException($"Failed to get compilation for project: {path}");
            }

            var diagnostics = compilation.GetDiagnostics(ct).ToList();
            var loadedProject = new LoadedProject(project.Name, project.FilePath!, compilation, diagnostics, workspaceDiagnostics)
            {
                MissingAssetsFile = IsUnrestored(project),
                AssetsFilePath = FindAssetsFile(project),
            };

            if (HasMissingSdk(workspaceDiagnostics))
            {
                var fallbackResult = await TryFallbackAsync(path, overlay, ct).ConfigureAwait(false);
                if (fallbackResult is not null)
                {
                    return fallbackResult;
                }
            }

            ThrowIfUnrecoverable(workspaceDiagnostics, path);

            return loadedProject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var fallbackResult = await TryFallbackAsync(path, overlay, ct).ConfigureAwait(false);
            if (fallbackResult is not null)
            {
                return fallbackResult;
            }

            throw new ProjectLoadException($"Failed to load project '{path}' via MSBuild and no compile_commands.json fallback was available.", ex);
        }
    }

    public Task<LoadedSolution> LoadSolutionAsync(string path, CancellationToken ct) =>
        LoadSolutionAsync(path, null, ct);

    public async Task<LoadedSolution> LoadSolutionAsync(
        string path,
        IReadOnlyDictionary<string, string?>? overlay,
        CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            throw new ProjectLoadException($"Solution file not found: {path}");
        }

        EnsureMsBuildRegistered();

        var workspaceDiagnostics = new List<WorkspaceDiagnostic>();
        using var workspace = MSBuildWorkspace.Create();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            workspaceDiagnostics.Add(e.Diagnostic);
        });

        var solution = await workspace.OpenSolutionAsync(path, cancellationToken: ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        ReclassifyRestoreWarnings(workspaceDiagnostics, solution);

        if (overlay is not null)
        {
            solution = ApplyOverlay(solution, overlay);
        }

        var loadedProjects = new List<LoadedProject>();
        foreach (var project in solution.Projects)
        {
            ct.ThrowIfCancellationRequested();
            LoadedProject? loadedProject = null;

            try
            {
                var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
                if (compilation is null)
                {
                    throw new ProjectLoadException($"Failed to get compilation for project: {project.Name}");
                }

                var diagnostics = compilation.GetDiagnostics(ct).ToList();
                loadedProject = new LoadedProject(project.Name, project.FilePath!, compilation, diagnostics, workspaceDiagnostics)
                {
                    MissingAssetsFile = IsUnrestored(project),
                    AssetsFilePath = FindAssetsFile(project),
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (project.FilePath is not null)
                {
                    loadedProject = await TryFallbackAsync(project.FilePath, overlay, ct).ConfigureAwait(false);
                }

                if (loadedProject is null)
                {
                    throw new ProjectLoadException($"Failed to load project '{project.Name}' in solution '{path}' and no fallback was available.", ex);
                }
            }

            loadedProjects.Add(loadedProject);
        }

        ThrowIfUnrecoverable(workspaceDiagnostics, path);

        return new LoadedSolution(path, loadedProjects);
    }

    internal static Solution ApplyOverlay(Solution solution, IReadOnlyDictionary<string, string?> overlay)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(overlay);

        var comparer = PathComparer;
        var pending = new Dictionary<string, string?>(comparer);
        foreach (var (key, text) in overlay)
        {
            pending[Path.GetFullPath(key)] = text;
        }

        var matched = new HashSet<string>(comparer);
        foreach (var project in solution.Projects.ToList())
        {
            foreach (var document in project.Documents)
            {
                if (document.FilePath is null)
                {
                    continue;
                }

                var full = Path.GetFullPath(document.FilePath);
                if (!pending.TryGetValue(full, out var text))
                {
                    continue;
                }

                matched.Add(full);
                solution = text is null
                    ? solution.RemoveDocument(document.Id)
                    : solution.WithDocumentText(document.Id, SourceText.From(text, Encoding.UTF8));
            }
        }

        foreach (var (full, text) in pending)
        {
            // Unknown file: removal is moot; an existing file is excluded by its project on purpose.
            if (text is null || matched.Contains(full) || File.Exists(full))
            {
                continue;
            }

            solution = AddToContainingProjects(solution, full, text, comparer);
        }

        return solution;
    }

    private static Solution AddToContainingProjects(
        Solution solution,
        string fullPath,
        string text,
        StringComparer comparer)
    {
        var comparison = ReferenceEquals(comparer, StringComparer.Ordinal)
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        var candidates = new List<(ProjectId Id, string Directory)>();
        foreach (var project in solution.Projects)
        {
            if (project.Language != LanguageNames.CSharp || project.FilePath is null)
            {
                continue;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(project.FilePath));
            if (string.IsNullOrEmpty(directory))
            {
                continue;
            }

            var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(prefix, comparison))
            {
                candidates.Add((project.Id, directory));
            }
        }

        if (candidates.Count == 0)
        {
            return solution;
        }

        var deepest = candidates.Max(c => c.Directory.Length);
        var sourceText = SourceText.From(text, Encoding.UTF8);
        foreach (var (id, directory) in candidates)
        {
            if (directory.Length == deepest)
            {
                solution = solution.AddDocument(
                    DocumentId.CreateNewId(id),
                    Path.GetFileName(fullPath),
                    sourceText,
                    filePath: fullPath);
            }
        }

        return solution;
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// An SDK-style project with no <c>project.assets.json</c> in the directory of its intermediate assembly or an
    /// ancestor of it, up to (not including) the project directory or one of its ancestors: <c>obj/Debug/net10.0</c>,
    /// <c>obj/Debug</c>, <c>obj</c> in the standard layout; <c>artifacts/obj/&lt;project&gt;/debug</c>,
    /// <c>artifacts/obj/&lt;project&gt;</c>, <c>artifacts/obj</c>, <c>artifacts</c> in the artifacts layout. A
    /// design-time build skips package resolution without that file, so the project loads without its packages.
    /// </summary>
    private static bool IsUnrestored(Project project) =>
        project.CompilationOutputInfo.AssemblyPath is not null
        && project.FilePath is not null
        && IsSdkStyle(project.FilePath)
        && FindAssetsFile(project) is null;

    /// <summary>The project's <c>project.assets.json</c>, searched as <see cref="IsUnrestored"/> describes; null when none.</summary>
    private static string? FindAssetsFile(Project project)
    {
        var assemblyPath = project.CompilationOutputInfo.AssemblyPath;
        if (assemblyPath is null || project.FilePath is null)
        {
            return null;
        }

        var projectDirectory = Path.GetDirectoryName(Path.GetFullPath(project.FilePath))!;
        for (var directory = Directory.GetParent(Path.GetFullPath(assemblyPath));
             directory is not null && !IsSelfOrAncestor(directory.FullName, projectDirectory);
             directory = directory.Parent)
        {
            var assets = Path.Combine(directory.FullName, "project.assets.json");
            if (File.Exists(assets))
            {
                return assets;
            }
        }

        return null;
    }

    /// <summary>
    /// The design-time build replays the restore log of <c>project.assets.json</c>, and MSBuildWorkspace reports every
    /// replayed message as a Failure. A NuGet restore warning (audit NU1900-NU1905, NU1510, NU1603…) does not stop a
    /// project from loading, so it goes back to Warning and never becomes V051/V052. <c>obj/</c> is writable by whoever
    /// edits the tree, so the match is exact: the failure names the project that owns the restore log, and its whole
    /// replayed text (<see cref="ReplayedText"/>) is the message of one of that log's Warning entries that no Error entry
    /// repeats. Restore errors and a missing SDK stay failures.
    /// </summary>
    private static void ReclassifyRestoreWarnings(List<WorkspaceDiagnostic> diagnostics, Solution solution)
    {
        if (!diagnostics.Exists(d => d.Kind == WorkspaceDiagnosticKind.Failure))
        {
            return;
        }

        var warnings = new Dictionary<string, HashSet<string>>(PathComparer);
        var errors = new HashSet<string>(StringComparer.Ordinal);
        var assetsFiles = new HashSet<string>(PathComparer);
        foreach (var project in solution.Projects)
        {
            if (project.FilePath is { } projectPath && FindAssetsFile(project) is { } assets && assetsFiles.Add(assets))
            {
                var fullPath = Path.GetFullPath(projectPath);
                if (!warnings.TryGetValue(fullPath, out var messages))
                {
                    warnings[fullPath] = messages = new HashSet<string>(StringComparer.Ordinal);
                }

                messages.UnionWith(ReadRestoreLog(assets, errors));
            }
        }

        foreach (var messages in warnings.Values)
        {
            messages.ExceptWith(errors);
        }

        for (var i = 0; i < diagnostics.Count; i++)
        {
            var message = diagnostics[i].Message;
            if (diagnostics[i].Kind == WorkspaceDiagnosticKind.Failure
                && !IsMissingSdkMessage(message)
                && warnings.Any(w => ReplayedText(message, w.Key) is { } text && w.Value.Contains(text)))
            {
                diagnostics[i] = new WorkspaceDiagnostic(WorkspaceDiagnosticKind.Warning, message);
            }
        }
    }

    /// <summary>
    /// The text Roslyn wrapped as "Msbuild failed when processing the file '{project}' with message: {text}" (wording
    /// localized): everything after the first colon that follows <paramref name="projectPath"/>, or null when the
    /// failure does not name that project.
    /// </summary>
    private static string? ReplayedText(string failure, string projectPath)
    {
        var at = failure.IndexOf(projectPath, PathComparison);
        if (at < 0)
        {
            return null;
        }

        var start = at + projectPath.Length;
        var colon = failure.AsSpan(start).IndexOfAny(':', '\uFF1A');
        return colon < 0 ? null : failure[(start + colon + 1)..].TrimStart();
    }

    /// <summary>
    /// The messages of the Warning entries of the <c>logs</c> array; the messages of its Error entries go to
    /// <paramref name="errors"/>. An unreadable file yields none.
    /// </summary>
    private static List<string> ReadRestoreLog(string assetsFile, HashSet<string> errors)
    {
        var warnings = new List<string>();
        try
        {
            using var stream = File.OpenRead(assetsFile);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("logs", out var logs)
                || logs.ValueKind != JsonValueKind.Array)
            {
                return warnings;
            }

            foreach (var entry in logs.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("level", out var level) || level.ValueKind != JsonValueKind.String
                    || !entry.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String
                    || message.GetString() is not { Length: > 0 } text)
                {
                    continue;
                }

                if (level.ValueEquals("Error"))
                {
                    errors.Add(text);
                }
                else if (level.ValueEquals("Warning"))
                {
                    warnings.Add(text);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // No claim about a restore log that cannot be read: its failures stay failures.
            warnings.Clear();
        }

        return warnings;
    }

    private static bool IsSelfOrAncestor(string directory, string of)
    {
        var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        return string.Equals(Path.TrimEndingDirectorySeparator(directory), Path.TrimEndingDirectorySeparator(of), PathComparison)
            || of.StartsWith(prefix, PathComparison);
    }

    /// <summary>The root has an <c>Sdk</c> attribute or an <c>&lt;Sdk&gt;</c> child, or an <c>&lt;Import Sdk="…"&gt;</c> exists.</summary>
    private static bool IsSdkStyle(string projectFile)
    {
        try
        {
            var root = XDocument.Load(projectFile).Root;
            return root is not null
                && (root.Attribute("Sdk") is not null
                    || root.Elements().Any(e => e.Name.LocalName == "Sdk")
                    || root.Descendants().Any(e => e.Name.LocalName == "Import" && e.Attribute("Sdk") is not null));
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            // MSBuild has just read the file; if it cannot be read again, make no claim about it.
            return false;
        }
    }

    private static void EnsureMsBuildRegistered()
    {
        if (_isRegistered)
        {
            return;
        }

        lock (RegistrationLock)
        {
            if (_isRegistered)
            {
                return;
            }

            if (!MSBuildLocator.IsRegistered)
            {
                MSBuildLocator.RegisterDefaults();
            }

            _isRegistered = true;
        }
    }

    private static void ThrowIfUnrecoverable(List<WorkspaceDiagnostic> diagnostics, string path)
    {
        foreach (var diagnostic in diagnostics)
        {
            var message = diagnostic.Message;

            if (diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
            {
                if (IsMissingSdkMessage(message))
                {
                    throw new MissingSdkException($"Missing SDK when loading '{path}': {message}");
                }

                // Missing references and other workspace failures are captured as fails (V051/V052)
                // instead of throwing, so analysis can continue where possible.
            }
        }
    }

    private static bool HasMissingSdk(List<WorkspaceDiagnostic> diagnostics)
    {
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Kind == WorkspaceDiagnosticKind.Failure &&
                IsMissingSdkMessage(diagnostic.Message))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMissingSdkMessage(string message)
    {
        if (!message.Contains("SDK", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("не удалось", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("не найден", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMissingReferenceMessage(string message)
    {
        if (!message.Contains("reference", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("failed", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<LoadedProject?> TryFallbackAsync(
        string projectPath,
        IReadOnlyDictionary<string, string?>? overlay,
        CancellationToken ct)
    {
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var compileCommandsPath = Path.Combine(projectDirectory, "compile_commands.json");

        var commands = CompileCommandsParser.Parse(compileCommandsPath);
        if (commands is null)
        {
            return null;
        }

        if (overlay is not null)
        {
            throw new ProjectLoadException("Document overlay is not supported by the compile_commands.json fallback");
        }

        return await AdhocProjectLoader.LoadAsync(projectPath, commands, ct).ConfigureAwait(false);
    }
}
