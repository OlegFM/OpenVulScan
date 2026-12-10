# `ovs analyze --pretty` and readable Unicode — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `ovs analyze --pretty` prints a grouped, aligned, coloured report for people, and every JSON output keeps non-ASCII text and `'<>&` as is.

**Architecture:** A new `PrettyEmitter` next to `TextEmitter` in `OpenVulScan.Sarif` renders the report from `Diagnostic`/`AnalysisFail` lists; `AnalyzeCommand` gets a `--pretty` flag that selects it, rejects an explicit `--format`, and decides on colour. The four JSON writers switch to `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`; `SarifWriter` also indents.

**Tech Stack:** .NET 10, System.Text.Json, System.CommandLine 2.0.0-beta4.22272.1, Roslyn `Diagnostic`, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-10-analyze-pretty-design.md` (approved 2026-12-10). Bead: `ovs-66k`.

## Global Constraints

- Build settings from `Directory.Build.props`: `TreatWarningsAsErrors`, `AnalysisLevel=latest-all` — CA rules are errors (format numbers with `CultureInfo.InvariantCulture`, `ConfigureAwait(false)`, `CancellationToken` last).
- Single namespace `OpenVulScan`; no new NuGet packages.
- Report text is English and exact: group header for findings without a location `(no location)`; failures section header `Analysis failures`; summary with findings `{n} finding(s) ({parts}) in {f} file(s), {k} analysis failure(s)`; without findings `No findings, {k} analysis failure(s)`.
- Default format stays `sarif`; exit codes do not change; `--format text` output does not change.
- Colour only when: no `--output`, stdout not redirected, `NO_COLOR` unset or empty.
- The gate's canonical JSON in `PolicyChecker` and the guard's output are not touched.
- Bash timeout for full test runs: 600000 ms (Integration tests take 4–6 min).

## Review Focus

- A failure or compiler message with line breaks (MSBuild errors often have them) must not break the columns: continuation lines are indented under the message → test in Task 2.
- A file outside the current directory or on another drive shows its absolute path, never `..\..\` chains → test in Task 2.
- `Info` and `Hidden` severities get a label and a summary word, not a crash or an empty cell → test in Task 2.
- Output to a file or a pipe never contains escape codes → tests in Task 2 (`color: false`) and Task 3 (`UseColor`).
- Cyrillic in a pretty report survives as UTF-8 text → test in Task 2.

---

### Task 1: JSON outputs keep Unicode; SARIF indented

**Files:**
- Modify: `src/OpenVulScan.Sarif/SarifWriter.cs` (`s_options`), `src/OpenVulScan.Sarif/JsonEmitter.cs` (`s_jsonOptions`), `src/OpenVulScan.Cli/RulesListCommandHandler.cs` (`s_jsonOptions`), `src/OpenVulScan.Cli/Gate/GateJsonWriter.cs` (`s_options`)
- Test: `tests/OpenVulScan.Integration.Tests/SarifWriterTests.cs`, `JsonEmitterTests.cs`, `RulesListCommandTests.cs`, `Gate/GateFormatterTests.cs`

**Interfaces:** none new.

- [ ] **Step 1: Write the failing tests.** Shared sample message: `"Переменная 'имя' — List<int> & co"`.
  - `SarifWriterTests.WriteKeepsNonAsciiAndPunctuationUnescaped`: one diagnostic with that message at a location in path `src/Заказы/Foo.cs`; raw output `Assert.Contains("Переменная 'имя' — List<int> & co", json)`, `Assert.Contains("src/Заказы/Foo.cs", json)`, `Assert.DoesNotContain("\\u", json)`.
  - `SarifWriterTests.WriteIsIndented`: `Assert.Contains("\n  ", json)` and `JsonDocument.Parse(json)` succeeds.
  - `JsonEmitterTests.WriteAsyncKeepsNonAsciiAndPunctuationUnescaped`: same assertions for `JsonEmitter.WriteAsync`.
  - `GateFormatterTests.JsonKeepsNonAsciiUnescaped`: `Blocked(Finding(1, true, "src/Заказы/A.cs"))` with the finding message replaced by the sample; raw UTF-8 text of `GateJsonWriter.WriteAsync` contains both strings and no `\u`.
  - `RulesListCommandTests.RulesListJsonHasNoUnicodeEscapes`: `Assert.DoesNotContain("\\u", output)` (regression guard: rule metadata is ASCII today, so this one passes before the change).
- [ ] **Step 2: Run them and see the first four fail.**
  Run: `dotnet build OpenVulScan.slnx -c Release && dotnet test tests/OpenVulScan.Integration.Tests -c Release --no-build --filter "FullyQualifiedName~Unescaped|FullyQualifiedName~WriteIsIndented|FullyQualifiedName~NoUnicodeEscapes"`
  Expected: 4 failed (`П…` in output, SARIF on one line), 1 passed.
- [ ] **Step 3: Set `Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping` in the four option objects, and `WriteIndented = true` in `SarifWriter.s_options`.** Add a one-line comment at each: outputs go to files and terminals, never into HTML.
- [ ] **Step 4: Run the same filter, then all `SarifWriter|JsonEmitter|RulesList|GateFormatter` tests.** Expected: all pass.
- [ ] **Step 5: Commit** `fix(output): JSON outputs keep non-ASCII text; SARIF indented (#ovs-66k)` with the eight files.

### Task 2: `PrettyEmitter`

**Files:**
- Create: `src/OpenVulScan.Sarif/PrettyEmitter.cs`
- Test: `tests/OpenVulScan.Integration.Tests/PrettyEmitterTests.cs`

**Interfaces:**
- Consumes: `Diagnostic` (Roslyn), `AnalysisFail(string Code, string Message, string? FilePath, int? Line)`.
- Produces: `public static class PrettyEmitter { public static Task WriteAsync(IReadOnlyList<Diagnostic> diagnostics, IReadOnlyList<AnalysisFail> fails, Stream outputStream, string baseDirectory, bool color, CancellationToken cancellationToken = default); }`

Layout rules (the tests pin them):
- Group per display path; groups sorted by display path (`StringComparer.OrdinalIgnoreCase`, then ordinal); `(no location)` group last; one blank line between groups.
- Display path: `lineSpan.Path` as is when not rooted; when rooted, `Path.GetRelativePath(baseDirectory, path)` if that result is not rooted and does not start with `..`; otherwise the absolute path.
- Finding line: `"  " + loc.PadRight(wLoc) + "  " + severity.PadRight(wSev) + "  " + code.PadRight(wCode) + "  " + message`, where `loc` is `{line}:{column}` (1-based, from `GetLineSpan().StartLinePosition`), widths are the maxima within the group, and the `(no location)` group has no `loc` column. Sorted by line, column, code (ordinal).
- Severity labels: `error`, `warning`, `info`, `hidden`.
- A message with line breaks (`\r\n` or `\n`): continuation lines start with the same indentation as the message column.
- Failures section (only when there are failures), after a blank line: header `Analysis failures`, then per failure `"  " + code + "  " + where + "  " + message`, `where` = `path:line`, `path`, or omitted (then a single two-space gap), path shown like finding paths; failures keep their input order.
- Summary after a blank line. `parts` lists non-zero counts in the order error, warning, info, hidden: `1 error`/`2 errors`, `1 warning`/`2 warnings`, `3 info`, `3 hidden`, joined with `, `. ` in {f} file(s)` counts groups with a path and is omitted when 0.
- Colour on: severity word wrapped in SGR (`error` 31, `warning` 33, `info` 36, `hidden` 90), group header and `Analysis failures` bold (1), failure code 31; each wrapped in `\u001b[…m … \u001b[0m`, padding outside the codes. Colour off: no `\u001b` anywhere.
- UTF-8 without BOM, `Environment.NewLine`.

- [ ] **Step 1: Write the failing tests** (build diagnostics like `TextEmitterTests`: `CSharpSyntaxTree.ParseText(source, path: …)`; for rooted paths use `Path.Combine(Path.GetTempPath(), "repo", …)` with `baseDirectory = Path.Combine(Path.GetTempPath(), "repo")`):
  - `GroupsByFileSortsAndAligns`: two files, three findings (lines 40/12 in one file, 7 in the other, given in shuffled order) → exact expected text, files in path order, `12:9` before `40:17`, padding as in the spec sketch.
  - `NoLocationGroupComesLast`: one located and one `Location.None` finding → last group header `(no location)`, its line `"  error  V3002  …"`.
  - `RootedPathsAreRelativeToBaseDirectory`: file under base → `src/A.cs`-style relative path (OS separator).
  - `PathsOutsideBaseDirectoryStayAbsolute`: file in a sibling directory of base → full absolute path in the header.
  - `MultilineMessageIsIndented`: message `"first\nsecond"` → second line starts with spaces up to the message column.
  - `FailuresSectionListsEachFailure`: the three failures of `TextEmitterTests.WriteAsyncWithMultipleDiagnosticsAndFails` → `Analysis failures` then `  F001  src/Bar.cs:5  Fail message`, `  F002  Fail no path`, `  F003  src/Baz.cs  Fail no line`.
  - `SummaryCountsAndPluralizes` (Theory): (1 warning, 0 fails) → `1 finding (1 warning) in 1 file, 0 analysis failures`; (1 error + 2 warnings in 2 files, 1 fail) → `3 findings (1 error, 2 warnings) in 2 files, 1 analysis failure`; (2 info + 1 hidden without location) → `3 findings (2 info, 1 hidden), 0 analysis failures`.
  - `EmptyReportSaysNoFindings`: nothing → exactly `No findings, 0 analysis failures` + newline; with two fails → failures section then `No findings, 2 analysis failures`.
  - `ColorWrapsSeverityAndHeaders`: `color: true` → contains `\u001b[33mwarning\u001b[0m` and `\u001b[1m` before the file header; alignment of the next column unchanged.
  - `NoColorHasNoEscapeCodes`: `color: false` → `Assert.DoesNotContain("\u001b", output)`.
  - `CyrillicSurvivesAsUtf8`: message `Переменная 'имя'` and path `src/Заказы/A.cs` → `Encoding.UTF8.GetString(bytes)` contains both, first bytes are not a BOM.
- [ ] **Step 2: Run** `dotnet build OpenVulScan.slnx -c Release` — expected: build fails, `PrettyEmitter` does not exist.
- [ ] **Step 3: Implement `PrettyEmitter.WriteAsync`** per the layout rules (private helpers for display path, severity label, colouring, pluralizing).
- [ ] **Step 4: Run** `dotnet build OpenVulScan.slnx -c Release && dotnet test tests/OpenVulScan.Integration.Tests -c Release --no-build --filter "FullyQualifiedName~PrettyEmitter"` — expected: all pass.
- [ ] **Step 5: Commit** `feat(output): PrettyEmitter, a grouped report for people (#ovs-66k)`.

### Task 3: `--pretty` in `ovs analyze`, docs

**Files:**
- Modify: `src/OpenVulScan.Cli/AnalyzeCommand.cs`, `src/OpenVulScan.Cli/AnalyzeOptions.cs`, `src/OpenVulScan.Cli/AnalyzeCommandHandler.cs` (`WriteOutputAsync`), `README.md`, `CHANGELOG.md`, `CLAUDE.md`
- Test: `tests/OpenVulScan.Integration.Tests/AnalyzeCommandTests.cs` (create)

**Interfaces:**
- Consumes: `PrettyEmitter.WriteAsync` (Task 2).
- Produces: `internal static bool AnalyzeCommand.UseColor(string? output, bool outputRedirected, string? noColor)`; `AnalyzeOptions.Color` (`bool`, init, default `false`); format value `"pretty"` handled by `WriteOutputAsync` (internal only — `--format` still accepts `sarif|json|text`).

- [ ] **Step 1: Write the failing tests** in `AnalyzeCommandTests` (parse through `var root = new RootCommand(); root.AddCommand(new AnalyzeCommand());`):
  - `PrettyAloneParses`: `root.Parse("analyze app.slnx --pretty").Errors` is empty.
  - `PrettyWithExplicitFormatIsAnError` (Theory over `sarif`, `json`, `text`): `root.Parse($"analyze app.slnx --pretty --format {f}").Errors` has one error whose message contains `--pretty` and `--format`.
  - `UseColorOnlyForAnInteractiveTerminal` (Theory): `(null, false, null)` → true; `(null, false, "")` → true; `("out.txt", false, null)` → false; `(null, true, null)` → false; `(null, false, "1")` → false.
- [ ] **Step 2: Run** the filter `FullyQualifiedName~AnalyzeCommandTests` after a build — expected: compile error (`UseColor` missing) or the two `--pretty` tests failing.
- [ ] **Step 3: Implement.** `--pretty` is `Option<bool>("--pretty", "Human-readable report for the terminal (grouped by file, coloured)")`. A command validator sets `ErrorMessage = "--pretty cannot be combined with --format"` when `--pretty` is present and the `--format` result is not implicit (`FindResultFor(formatOption) is { IsImplicit: false }`; check the beta4 API names). The handler passes `Format = pretty ? "pretty" : format` and `Color = pretty && UseColor(output, Console.IsOutputRedirected, Environment.GetEnvironmentVariable("NO_COLOR"))`; `WriteOutputAsync` gains a `"pretty"` branch calling `PrettyEmitter.WriteAsync(…, Environment.CurrentDirectory, options.Color, ct)` (pass `AnalyzeOptions` or the two values through — keep the signature change minimal).
- [ ] **Step 4: Run** `dotnet build OpenVulScan.slnx -c Release && dotnet test OpenVulScan.slnx -c Release --no-build` (600000 ms) — expected: all pass. Save the log to `artifacts/logs/pretty-tests.log` if anything fails.
- [ ] **Step 5: Manual check in the owner's terminal (pwsh / Windows Terminal).** `dotnet run --project src/OpenVulScan.Cli -c Release -- analyze tests/OpenVulScan.Integration.Tests/OpenVulScan.Integration.Tests.csproj --pretty` → grouped, coloured report with a summary; the same with `> out.txt` → `out.txt` has no escape codes; `--format sarif` → indented, Cyrillic (if any) readable. If colours print as raw `←[33m`, enable virtual-terminal processing for stdout on Windows before writing (and say so in the report).
- [ ] **Step 6: Docs.** README (Russian, the `analyze` usage section): `--pretty` with a short sample of the report and the colour rule (`NO_COLOR`, file, pipe). CHANGELOG `[Unreleased]`: `### Added` — `ovs analyze --pretty`; `### Changed` — SARIF is indented; JSON outputs (`analyze` SARIF/JSON, `rules list`, `gate`) keep non-ASCII text and `'<>&` instead of `\uXXXX`. CLAUDE.md build-and-run block: `dotnet run --project src/OpenVulScan.Cli -- analyze path/to/MyApp.slnx --pretty`.
- [ ] **Step 7: Commit** `feat(cli): ovs analyze --pretty (#ovs-66k)`.
