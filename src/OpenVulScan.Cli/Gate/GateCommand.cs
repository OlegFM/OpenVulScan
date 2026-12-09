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
            var stderr = Console.OpenStandardError();
            await using (stderr.ConfigureAwait(false))
            {
                var error = new StreamWriter(stderr, s_utf8, bufferSize: -1, leaveOpen: true) { AutoFlush = true };
                await using (error.ConfigureAwait(false))
                {
                    var worktree = parse.GetValueForOption(worktreeOption);
                    var policyRange = parse.GetValueForOption(policyRangeOption);
                    context.ExitCode = await ExecuteAsync(
                        () => new GateOptions(
                            Directory.GetCurrentDirectory(),
                            worktree,
                            policyRange,
                            ChangeCurrentDirectory: true,
                            Progress: error),
                        parse.GetValueForOption(formatOption) ?? "text",
                        parse.GetValueForOption(outputOption),
                        error,
                        context.GetCancellationToken()).ConfigureAwait(false);
                }
            }
        });
    }

    /// <summary>
    /// The command without the console: the text report and errors go to <paramref name="error"/>. Ruling R68: any
    /// failure outside the runner (options such as the current directory, output path, formatting, writing) is
    /// exit 2, or 3 when the report says 3.
    /// </summary>
    internal static async Task<int> ExecuteAsync(
        Func<GateOptions> createOptions, string format, string? output, TextWriter error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(createOptions);
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(error);

        GateReport? report = null;
        try
        {
            var options = createOptions();
            var json = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase);
            var usage = !json && !string.Equals(format, "text", StringComparison.OrdinalIgnoreCase)
                ? $"invalid format '{format}'. Valid values: text, json."
                : output is not null && !json ? "--output requires --format json."
                : options.PolicyRange is not null && !options.Worktree ? "--policy-range requires --worktree."
                : null;
            if (usage is not null)
            {
                await error.WriteLineAsync("Error: " + usage).ConfigureAwait(false);
                return (int)GateExitCode.DidNotRun;
            }

            // Resolved before the runner moves the current directory to the git top level.
            var outputPath = output is null ? null : Path.GetFullPath(output);
            report = await RunAsync(options, ct).ConfigureAwait(false);
            await error.WriteAsync(GateTextFormatter.Format(report)).ConfigureAwait(false);
            if (json && !await TryWriteJsonAsync(report, outputPath, error, ct).ConfigureAwait(false))
            {
                return OutputFailureExitCode(report);
            }

            return (int)report.ExitCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The gate fails closed: a failure outside the runner is never a pass (exit 2, or the report's 3).
        catch (Exception ex)
        {
            try
            {
                await error.WriteLineAsync("Error: " + GateRunner.InternalError(ex)).ConfigureAwait(false);
            }
            catch (Exception writeFailure) when (writeFailure is IOException or ObjectDisposedException)
            {
                // stderr is gone (e.g. a closed pipe); the exit code still carries the outcome.
            }

            return OutputFailureExitCode(report);
        }
#pragma warning restore CA1031
    }

    private static int OutputFailureExitCode(GateReport? report) =>
        (int)(report?.ExitCode == GateExitCode.PolicyViolation ? GateExitCode.PolicyViolation : GateExitCode.DidNotRun);

    private static async Task<GateReport> RunAsync(GateOptions options, CancellationToken ct)
    {
        try
        {
            return await GateRunner.RunAsync(options, ct).ConfigureAwait(false);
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
