using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace OpenVulScan;

internal static class AnalysisRunner
{
    public static Task<(IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<AnalysisFail> Fails, RuleRegistry Registry)> RunAnalysisAsync(
        string path,
        IReadOnlyList<string>? includePatterns,
        IReadOnlyList<string>? excludePatterns,
        CancellationToken cancellationToken)
    {
        return RunAnalysisAsync(path, includePatterns, excludePatterns, null, cancellationToken);
    }

    public static Task<(IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<AnalysisFail> Fails, RuleRegistry Registry)> RunAnalysisAsync(
        string path,
        IReadOnlyList<string>? includePatterns,
        IReadOnlyList<string>? excludePatterns,
        string? baselinePath,
        CancellationToken cancellationToken)
    {
        return RunAnalysisAsync(path, includePatterns, excludePatterns, baselinePath, null, cancellationToken);
    }

    public static async Task<(IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<AnalysisFail> Fails, RuleRegistry Registry)> RunAnalysisAsync(
        string path,
        IReadOnlyList<string>? includePatterns,
        IReadOnlyList<string>? excludePatterns,
        string? baselinePath,
        IReadOnlySet<string>? ruleCodes,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(
            new AnalysisRequest(path)
            {
                Include = includePatterns,
                Exclude = excludePatterns,
                BaselinePath = baselinePath,
                RuleCodes = ruleCodes,
            },
            cancellationToken).ConfigureAwait(false);
        return (result.Diagnostics, result.Fails, result.Registry);
    }

    public static async Task<AnalysisResult> RunAsync(AnalysisRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Overlay is not null)
        {
            throw new NotSupportedException("Overlay is not supported yet.");
        }

        var path = request.Path;
        var loader = new ProjectLoader();

        IReadOnlyList<LoadedProject> projects;
        if (path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            var solution = await loader.LoadSolutionAsync(path, ct).ConfigureAwait(false);
            projects = solution.Projects;
        }
        else if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var project = await loader.LoadProjectAsync(path, ct).ConfigureAwait(false);
            projects = [project];
        }
        else
        {
            throw new ProjectLoadException($"Unsupported file type: {path}. Expected .sln, .slnx, or .csproj.");
        }

        var registry = RuleRegistryFactory.CreateFromBaseDirectory();
        var allFails = new List<AnalysisFail>();
        var scheduler = new RuleScheduler(
            registry,
            message => allFails.Add(new AnalysisFail("V054", message)),
            request.RuleCodes);
        var allDiagnostics = new List<Diagnostic>();
        var allSuppressions = new List<SuppressionRange>();
        var compilerErrors = new List<Diagnostic>();
        var analyzedFiles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var project in projects)
        {
            ct.ThrowIfCancellationRequested();
            var diagnostics = await scheduler.AnalyzeAsync(project.Compilation, ct).ConfigureAwait(false);
            allDiagnostics.AddRange(diagnostics);

            foreach (var tree in project.Compilation.SyntaxTrees)
            {
                allSuppressions.AddRange(InlineSuppressionParser.Parse(tree));
                if (!string.IsNullOrEmpty(tree.FilePath))
                {
                    analyzedFiles.Add(Path.GetFullPath(tree.FilePath));
                }
            }
            allSuppressions.AddRange(SuppressMessageAttributeParser.Parse(project.Compilation));

            compilerErrors.AddRange(project.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            allFails.AddRange(FailDetector.Detect(project));
        }

        Func<string, int, bool>? isUnsuppressible = null;
        var lines = request.UnsuppressibleLines;
        if (lines is not null)
        {
            isUnsuppressible = (diagnosticPath, line) =>
                lines.TryGetValue(Path.GetFullPath(diagnosticPath), out var set) && set.Contains(line);
        }

        var afterSuppressions = SuppressionFilter.Apply(allDiagnostics, allSuppressions, isUnsuppressible);

        if (!string.IsNullOrEmpty(request.BaselinePath))
        {
            var baseline = BaselineFile.Read(request.BaselinePath);
            afterSuppressions = BaselineFilter.Apply(afterSuppressions, baseline);
        }

        var filtered = ApplyFilters(afterSuppressions, request.Include, request.Exclude);
        return new AnalysisResult(filtered, allFails, registry, compilerErrors, analyzedFiles);
    }

    private static IReadOnlyList<Diagnostic> ApplyFilters(
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<string>? includePatterns,
        IReadOnlyList<string>? excludePatterns)
    {
        if ((includePatterns == null || includePatterns.Count == 0) &&
            (excludePatterns == null || excludePatterns.Count == 0))
        {
            return diagnostics;
        }

        return diagnostics.Where(d => ShouldInclude(d, includePatterns, excludePatterns)).ToList();
    }

    private static bool ShouldInclude(Diagnostic diagnostic, IReadOnlyList<string>? includePatterns, IReadOnlyList<string>? excludePatterns)
    {
        if (!diagnostic.Location.IsInSource)
        {
            return true;
        }

        var path = diagnostic.Location.GetLineSpan().Path;
        if (string.IsNullOrEmpty(path))
        {
            return true;
        }

        if (excludePatterns != null)
        {
            foreach (var pattern in excludePatterns)
            {
                if (MatchesGlob(path, pattern))
                {
                    return false;
                }
            }
        }

        if (includePatterns != null && includePatterns.Count > 0)
        {
            foreach (var pattern in includePatterns)
            {
                if (MatchesGlob(path, pattern))
                {
                    return true;
                }
            }

            return false;
        }

        return true;
    }

    private static bool MatchesGlob(string path, string pattern)
    {
        var normalizedPath = path.Replace("\\", "/", StringComparison.Ordinal);
        var normalizedPattern = pattern.Replace("\\", "/", StringComparison.Ordinal);

        var regexPattern = "^" + Regex.Escape(normalizedPattern)
            .Replace(@"\*", ".*", StringComparison.Ordinal)
            .Replace(@"\?", ".", StringComparison.Ordinal) + "$";

        return Regex.IsMatch(
            normalizedPath,
            regexPattern,
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }
}
