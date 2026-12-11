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

        var path = request.Path;
        var loader = new ProjectLoader();

        IReadOnlyList<LoadedProject> projects;
        if (path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            var solution = await loader.LoadSolutionAsync(path, request.Overlay, ct).ConfigureAwait(false);
            projects = solution.Projects;
        }
        else if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var project = await loader.LoadProjectAsync(path, request.Overlay, ct).ConfigureAwait(false);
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
        var analyzedFiles = new HashSet<string>(RepoPaths.PathComparer);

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
                !string.IsNullOrEmpty(diagnosticPath) &&
                lines.TryGetValue(Path.GetFullPath(diagnosticPath), out var set) && set.Contains(line);
        }

        var afterSuppressions = SuppressionFilter.Apply(allDiagnostics, allSuppressions, isUnsuppressible);

        var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var globBase = RepoPaths.FindRoot(solutionDirectory) ?? solutionDirectory;

        if (!string.IsNullOrEmpty(request.BaselinePath))
        {
            var entries = BaselineFile.ReadRebased(request.BaselinePath, solutionDirectory, globBase);

            afterSuppressions = BaselineFilter.Apply(
                afterSuppressions,
                entries,
                globBase,
                p => BaselineFile.BaselinePathExists(globBase, p));
        }

        var filtered = ApplyFilters(afterSuppressions, request.Include, request.Exclude, globBase);

        var dependencies = AuditDependencies(projects, request.DependencyAudit, allFails);

        // The scheduler runs once per project, so a rule that fails to start is reported per project.
        var distinctFails = allFails.Distinct().ToList();
        return new AnalysisResult(filtered, distinctFails, registry, compilerErrors, analyzedFiles) { Dependencies = dependencies };
    }

    /// <summary>
    /// The NuGet audit results of each restore log once (target frameworks of one project share it). In required mode a
    /// gap of the check is failure V055 instead of a line of the report.
    /// </summary>
    private static DependencyAuditReport AuditDependencies(IReadOnlyList<LoadedProject> projects, DependencyAuditMode mode, List<AnalysisFail> fails)
    {
        if (mode == DependencyAuditMode.Off)
        {
            return DependencyAuditReport.Empty;
        }

        var vulnerabilities = new List<DependencyVulnerability>();
        var gaps = new List<DependencyAuditGap>();
        var seen = new HashSet<string>(RepoPaths.PathComparer);
        foreach (var project in projects)
        {
            // Target frameworks of one project share its assets file; a project without one is checked for packages.config.
            if (seen.Add(project.AssetsFilePath ?? project.FilePath))
            {
                var report = DependencyAuditReader.ReadProject(project.FilePath, project.AssetsFilePath);
                vulnerabilities.AddRange(report.Vulnerabilities);
                gaps.AddRange(report.Gaps);
            }
        }

        if (mode == DependencyAuditMode.Required)
        {
            fails.AddRange(gaps.Select(g => new AnalysisFail(
                "V055", $"Dependency vulnerability check did not run for '{g.ProjectPath}': {g.Message}", g.ProjectPath)));
            gaps.Clear();
        }

        return new DependencyAuditReport(vulnerabilities, gaps);
    }

    private static IReadOnlyList<Diagnostic> ApplyFilters(
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<string>? includePatterns,
        IReadOnlyList<string>? excludePatterns,
        string globBase)
    {
        if ((includePatterns == null || includePatterns.Count == 0) &&
            (excludePatterns == null || excludePatterns.Count == 0))
        {
            return diagnostics;
        }

        return diagnostics.Where(d => ShouldInclude(d, includePatterns, excludePatterns, globBase)).ToList();
    }

    private static bool ShouldInclude(
        Diagnostic diagnostic,
        IReadOnlyList<string>? includePatterns,
        IReadOnlyList<string>? excludePatterns,
        string globBase)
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

        // A diagnostic outside the glob base matches no glob (null relative path).
        var relative = RepoPaths.ToRepoRelative(globBase, path);

        if (excludePatterns != null && relative is not null)
        {
            foreach (var pattern in excludePatterns)
            {
                if (PathGlob.IsMatch(relative, pattern))
                {
                    return false;
                }
            }
        }

        if (includePatterns != null && includePatterns.Count > 0)
        {
            if (relative is null)
            {
                return false;
            }

            foreach (var pattern in includePatterns)
            {
                if (PathGlob.IsMatch(relative, pattern))
                {
                    return true;
                }
            }

            return false;
        }

        return true;
    }
}
