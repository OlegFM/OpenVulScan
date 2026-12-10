using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;

namespace OpenVulScan;

internal sealed class AnalyzeCommand : Command
{
    private readonly Option<string> _dependencyAuditOption = new Option<string>(
        "--dependency-audit",
        () => "report",
        "Vulnerable NuGet dependencies: off, report (list them and incomplete checks), required (an incomplete check is failure V055)")
        .FromAmong("off", "report", "required");

    public AnalyzeCommand()
        : base("analyze", "Analyze code for vulnerabilities")
    {
        var pathArgument = new Argument<string>("path", "Path to .sln, .slnx, or .csproj");
        var formatOption = new Option<string>("--format", () => "sarif", "Output format")
        {
            ArgumentHelpName = "sarif|json|text",
        };
        formatOption.AddValidator(result =>
        {
            var value = result.GetValueOrDefault<string>();
            if (value is not null &&
                !new[] { "sarif", "json", "text" }.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                result.ErrorMessage = $"Invalid format '{value}'. Valid values: sarif, json, text.";
            }
        });

        var outputOption = new Option<string?>("--output", () => null, "Output file path");
        var includeOption = new Option<string[]>("--include", "Include glob patterns (repo-relative; ** spans directories, * stays in one segment)")
        {
            AllowMultipleArgumentsPerToken = true,
        };
        var excludeOption = new Option<string[]>("--exclude", "Exclude glob patterns (repo-relative; ** spans directories, * stays in one segment)")
        {
            AllowMultipleArgumentsPerToken = true,
        };
        var suppressOption = new Option<string?>("--suppress", () => null, "Baseline suppression file");

        var rulesOption = new Option<string?>("--rules", () => null, "Only run these rule codes (comma-separated)");
        var tagsOption = new Option<string?>("--tags", () => null, "Only run rules carrying these tags (comma-separated)");
        var prettyOption = new Option<bool>("--pretty", "Human-readable report for the terminal (grouped by file, coloured)");

        AddArgument(pathArgument);
        AddOption(formatOption);
        AddOption(outputOption);
        AddOption(includeOption);
        AddOption(excludeOption);
        AddOption(suppressOption);
        AddOption(rulesOption);
        AddOption(tagsOption);
        AddOption(prettyOption);
        AddOption(_dependencyAuditOption);

        AddValidator(result =>
        {
            if (result.GetValueForOption(prettyOption) && result.FindResultFor(formatOption) is { IsImplicit: false })
            {
                result.ErrorMessage = "--pretty cannot be combined with --format";
            }
        });

        this.SetHandler(async (InvocationContext context) =>
        {
            var path = context.ParseResult.GetValueForArgument(pathArgument);
            var pretty = context.ParseResult.GetValueForOption(prettyOption);
            var format = pretty ? "pretty" : context.ParseResult.GetValueForOption(formatOption) ?? "sarif";
            var output = context.ParseResult.GetValueForOption(outputOption);
            var include = context.ParseResult.GetValueForOption(includeOption);
            var exclude = context.ParseResult.GetValueForOption(excludeOption);
            var suppress = context.ParseResult.GetValueForOption(suppressOption);
            var rules = CsvOption.Split(context.ParseResult.GetValueForOption(rulesOption))
                .Select(r => r.ToUpperInvariant()).ToList();
#pragma warning disable CA1308 // Rule tags are defined in lower case; normalize to match them.
            var tags = CsvOption.Split(context.ParseResult.GetValueForOption(tagsOption))
                .Select(t => t.ToLowerInvariant()).ToList();
#pragma warning restore CA1308

            Stream outputStream;
            if (string.IsNullOrEmpty(output))
            {
                outputStream = Console.OpenStandardOutput();
            }
            else
            {
                outputStream = File.Create(output);
            }

            try
            {
                var result = await AnalyzeCommandHandler.ExecuteAsync(
                    new AnalyzeOptions
                    {
                        Path = path,
                        Format = format,
                        Color = pretty && UseColor(output, Console.IsOutputRedirected, Environment.GetEnvironmentVariable("NO_COLOR")),
                        Output = output,
                        Include = include,
                        Exclude = exclude,
                        Suppress = suppress,
                        Rules = rules,
                        Tags = tags,
                        DependencyAudit = DependencyAuditOf(context.ParseResult),
                    },
                    outputStream,
                    context.GetCancellationToken()).ConfigureAwait(false);

                context.ExitCode = result;
            }
            finally
            {
                if (!string.IsNullOrEmpty(output))
                {
                    await outputStream.DisposeAsync().ConfigureAwait(false);
                }
            }
        });
    }

    /// <summary>The <c>--dependency-audit</c> mode of a parsed <c>analyze</c> command line (default report).</summary>
    internal static DependencyAuditMode DependencyAuditOf(ParseResult result) =>
        (result.CommandResult.Command is AnalyzeCommand command ? result.GetValueForOption(command._dependencyAuditOption) : null) switch
        {
            "off" => DependencyAuditMode.Off,
            "required" => DependencyAuditMode.Required,
            _ => DependencyAuditMode.Report,
        };

    /// <summary>Colour only for a person at a terminal: no output file, stdout not redirected, NO_COLOR unset or empty.</summary>
    internal static bool UseColor(string? output, bool outputRedirected, string? noColor) =>
        string.IsNullOrEmpty(output) && !outputRedirected && string.IsNullOrEmpty(noColor);
}
