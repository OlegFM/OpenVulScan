using System.CommandLine;
using System.CommandLine.Invocation;

namespace OpenVulScan;

internal sealed class BaselineCommand : Command
{
    public BaselineCommand()
        : base("baseline", "Manage diagnostic baselines")
    {
        AddCommand(new BaselineOperationCommand(
            "create", "Capture current diagnostics into a baseline file", BaselineOperation.Create));
        AddCommand(new BaselineOperationCommand(
            "update", "Add new diagnostics of --rules/--tags to the baseline (existing rows are kept)", BaselineOperation.Update));
        AddCommand(new BaselineOperationCommand(
            "prune", "Remove fixed (stale) baseline entries and follow renamed files; never adds entries", BaselineOperation.Prune));
        AddCommand(new BaselineOperationCommand(
            "diff", "Show new findings (+) and stale baseline entries (-); exit 1 if any finding is new", BaselineOperation.Diff));
    }
}

internal sealed class BaselineOperationCommand : Command
{
    public BaselineOperationCommand(string name, string description, BaselineOperation operation)
        : base(name, description)
    {
        var pathArgument = new Argument<string?>(
            "path", () => null, "Path to .sln, .slnx, or .csproj (default: 'solution' of .openvulscan.json)");
        var baselineOption = new Option<string?>(
            "--baseline", () => null, "Baseline file path, relative to the repository root (default: from .openvulscan.json)");
        var rulesOption = new Option<string?>("--rules", () => null, "Only these rule codes (comma-separated)");
        var tagsOption = new Option<string?>("--tags", () => null, "Only rules carrying these tags (comma-separated)");

        AddArgument(pathArgument);
        AddOption(baselineOption);
        AddOption(rulesOption);
        AddOption(tagsOption);

        this.SetHandler(async (InvocationContext context) =>
        {
            var parse = context.ParseResult;
            var rules = CsvOption.Split(parse.GetValueForOption(rulesOption))
                .Select(r => r.ToUpperInvariant()).ToList();
#pragma warning disable CA1308 // Rule tags are defined in lower case; normalize to match them.
            var tags = CsvOption.Split(parse.GetValueForOption(tagsOption))
                .Select(t => t.ToLowerInvariant()).ToList();
#pragma warning restore CA1308

            var options = new BaselineOptions(
                operation,
                parse.GetValueForArgument(pathArgument),
                parse.GetValueForOption(baselineOption),
                rules,
                tags,
                Directory.GetCurrentDirectory());

            context.ExitCode = await BaselineCommandHandler
                .ExecuteAsync(options, Console.Out, Console.Error, context.GetCancellationToken())
                .ConfigureAwait(false);
        });
    }
}
