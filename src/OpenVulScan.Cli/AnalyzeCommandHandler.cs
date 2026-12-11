using Microsoft.CodeAnalysis;

namespace OpenVulScan;

internal sealed class AnalyzeCommandHandler
{
    public static async Task<int> ExecuteAsync(AnalyzeOptions options, Stream outputStream, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlySet<string>? ruleCodes = null;
            if (options.Rules.Count > 0 || options.Tags.Count > 0)
            {
                var selection = RuleSelection.Resolve(
                    RuleRegistryFactory.CreateFromBaseDirectory(), options.Rules, options.Tags);
                if (selection.UnknownCodes.Count > 0 || selection.UnknownTags.Count > 0)
                {
                    var problems = new List<string>();
                    if (selection.UnknownCodes.Count > 0)
                    {
                        problems.Add($"Unknown rule code(s): {string.Join(", ", selection.UnknownCodes)}");
                    }

                    if (selection.UnknownTags.Count > 0)
                    {
                        problems.Add($"Unknown tag(s): {string.Join(", ", selection.UnknownTags)}");
                    }

                    await WriteErrorAsync(outputStream, string.Join(Environment.NewLine + "Error: ", problems)).ConfigureAwait(false);
                    return 2;
                }

                ruleCodes = selection.Codes;
            }

            var result = await AnalysisRunner.RunAsync(
                new AnalysisRequest(options.Path)
                {
                    Include = options.Include,
                    Exclude = options.Exclude,
                    BaselinePath = options.Suppress,
                    RuleCodes = ruleCodes,
                    DependencyAudit = options.DependencyAudit,
                },
                cancellationToken).ConfigureAwait(false);
            var filteredDiagnostics = result.Diagnostics;
            var fails = result.Fails;
            var registry = result.Registry;

            await WriteOutputAsync(filteredDiagnostics, fails, registry.GetAll(), result.Dependencies, options, outputStream, cancellationToken)
                .ConfigureAwait(false);

            var hasErrors = filteredDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
            var hasFails = fails.Count > 0;
            return hasErrors || hasFails ? 1 : 0;
        }
        catch (MissingSdkException ex)
        {
            await WriteErrorAsync(outputStream, ex.Message).ConfigureAwait(false);
            return 2;
        }
        catch (MissingReferenceException ex)
        {
            await WriteErrorAsync(outputStream, ex.Message).ConfigureAwait(false);
            return 2;
        }
        catch (ProjectLoadException ex)
        {
            await WriteErrorAsync(outputStream, ex.Message).ConfigureAwait(false);
            return 2;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031
        catch (Exception ex)
        {
            await WriteErrorAsync(outputStream, $"Unexpected error: {ex.Message}").ConfigureAwait(false);
            return 2;
        }
#pragma warning restore CA1031
    }

    private static async Task WriteOutputAsync(
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<AnalysisFail> fails,
        IReadOnlyList<RuleDescriptor> rules,
        DependencyAuditReport dependencies,
        AnalyzeOptions options,
        Stream outputStream,
        CancellationToken cancellationToken)
    {
        var format = options.Format;
        if (string.Equals(format, "sarif", StringComparison.OrdinalIgnoreCase))
        {
            WriteSarif(diagnostics, fails, rules, dependencies, outputStream);
        }
        else if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            await JsonEmitter.WriteAsync(diagnostics, fails, rules, outputStream, dependencies, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(format, "text", StringComparison.OrdinalIgnoreCase))
        {
            await TextEmitter.WriteAsync(diagnostics, fails, outputStream, dependencies, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(format, "pretty", StringComparison.OrdinalIgnoreCase))
        {
            await PrettyEmitter.WriteAsync(
                diagnostics, fails, outputStream, Environment.CurrentDirectory, options.Color, dependencies, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            throw new NotSupportedException($"Unsupported format: {format}");
        }
    }

    private static void WriteSarif(
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<AnalysisFail> fails,
        IReadOnlyList<RuleDescriptor> rules,
        DependencyAuditReport dependencies,
        Stream outputStream)
    {
        var writer = new SarifWriter(
            "OpenVulScan",
            typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0");
        writer.Write(diagnostics, fails, rules, outputStream, dependencies);
    }

    private static async Task WriteErrorAsync(Stream outputStream, string message)
    {
        using var writer = new StreamWriter(outputStream, leaveOpen: true);
        await writer.WriteLineAsync($"Error: {message}").ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WriteWarningAsync(Stream outputStream, string message)
    {
        using var writer = new StreamWriter(outputStream, leaveOpen: true);
        await writer.WriteLineAsync($"Warning: {message}").ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }
}
