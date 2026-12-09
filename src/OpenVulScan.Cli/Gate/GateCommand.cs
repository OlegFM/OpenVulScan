using System.CommandLine;
using System.CommandLine.Invocation;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// <c>ovs gate [--format text|json] [--output &lt;file&gt;] [--worktree] [--policy-range &lt;from&gt;..&lt;to&gt;]</c>: the text
/// report always goes to stderr (UTF-8, no BOM), the JSON report to stdout or <c>--output</c>; the exit code is the
/// report's (0 pass, 1 blocked, 2 did not run, 3 policy violation).
/// </summary>
internal sealed class GateCommand : Command
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public GateCommand()
        : base("gate", "Commit gate: analyze the staged change and block new findings of the vetted rules")
    {
        var formatOption = new Option<string>("--format", () => "text", "Report format (the text report always goes to stderr)")
        {
            ArgumentHelpName = "text|json",
        };
        var outputOption = new Option<string?>("--output", () => null, "Write the JSON report to this file instead of stdout");
        var worktreeOption = new Option<bool>("--worktree", "Analyze the checked-out files instead of the index (CI)");
        var policyRangeOption = new Option<string?>(
            "--policy-range", () => null, "With --worktree: list the policy changes of <from>..<to> for review");

        AddOption(formatOption);
        AddOption(outputOption);
        AddOption(worktreeOption);
        AddOption(policyRangeOption);

        this.SetHandler(async (InvocationContext context) =>
        {
            var parse = context.ParseResult;
            context.ExitCode = await ExecuteAsync(
                parse.GetValueForOption(formatOption) ?? "text",
                parse.GetValueForOption(outputOption),
                parse.GetValueForOption(worktreeOption),
                parse.GetValueForOption(policyRangeOption),
                context.GetCancellationToken()).ConfigureAwait(false);
        });
    }

    private static async Task<int> ExecuteAsync(
        string format, string? output, bool worktree, string? policyRange, CancellationToken ct)
    {
        var stderr = Console.OpenStandardError();
        await using (stderr.ConfigureAwait(false))
        {
            var error = new StreamWriter(stderr, s_utf8, bufferSize: -1, leaveOpen: true) { AutoFlush = true };
            await using (error.ConfigureAwait(false))
            {
                var json = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase);
                var usage = !json && !string.Equals(format, "text", StringComparison.OrdinalIgnoreCase)
                    ? $"invalid format '{format}'. Valid values: text, json."
                    : output is not null && !json ? "--output requires --format json."
                    : policyRange is not null && !worktree ? "--policy-range requires --worktree."
                    : null;
                if (usage is not null)
                {
                    await error.WriteLineAsync("Error: " + usage).ConfigureAwait(false);
                    return (int)GateExitCode.DidNotRun;
                }

                // Resolved before the runner moves the current directory to the git top level.
                var outputPath = output is null ? null : Path.GetFullPath(output);
                var report = await RunAsync(worktree, policyRange, error, ct).ConfigureAwait(false);
                await error.WriteAsync(GateTextFormatter.Format(report)).ConfigureAwait(false);
                if (json && !await TryWriteJsonAsync(report, outputPath, error, ct).ConfigureAwait(false))
                {
                    return (int)GateExitCode.DidNotRun;
                }

                return (int)report.ExitCode;
            }
        }
    }

    private static async Task<GateReport> RunAsync(bool worktree, string? policyRange, TextWriter progress, CancellationToken ct)
    {
        try
        {
            return await GateRunner.RunAsync(
                new GateOptions(
                    Directory.GetCurrentDirectory(),
                    worktree,
                    policyRange,
                    ChangeCurrentDirectory: true,
                    Progress: progress),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The gate fails closed: any failure means the analysis did not run (exit 2), never a pass.
        catch (Exception ex)
        {
            return new GateReport
            {
                ExitCode = GateExitCode.DidNotRun,
                Status = "did-not-run",
                Notice = GateRunner.InternalError(ex),
            };
        }
#pragma warning restore CA1031
    }

    private static async Task<bool> TryWriteJsonAsync(GateReport report, string? outputPath, TextWriter error, CancellationToken ct)
    {
        try
        {
            if (outputPath is null)
            {
                var stdout = Console.OpenStandardOutput();
                await using (stdout.ConfigureAwait(false))
                {
                    await GateJsonWriter.WriteAsync(report, stdout, ct).ConfigureAwait(false);
                }
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                var file = File.Create(outputPath);
                await using (file.ConfigureAwait(false))
                {
                    await GateJsonWriter.WriteAsync(report, file, ct).ConfigureAwait(false);
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"Error: cannot write the JSON report: {ex.Message}").ConfigureAwait(false);
            return false;
        }
    }
}
