# `ovs analyze --pretty` and readable Unicode — design

Date: 2026-12-10. Status: approved by the owner 2026-12-10. Size: small change. Bead: `ovs-66k`. Plan: `docs/superpowers/plans/2026-12-10-analyze-pretty.md`.

## Intent

The owner reads `ovs analyze` results in a terminal. Today the default output is SARIF on one line that
starts with the catalogue of all rules, so the findings are buried at the end of a single wall of text.
Non-ASCII text (Cyrillic file paths, code fragments inside messages, Russian MSBuild and compiler
messages) comes out of every JSON output as `\uXXXX`, because System.Text.Json escapes everything
outside ASCII by default (`JavaScriptEncoder.Default`). The goal: a report a person can read in the
terminal, and real characters in every JSON output.

## Goals

1. `ovs analyze <path> --pretty` prints a report for a person (sketch):

   ```
   src/App/UserService.cs
     12:9   warning  V3001  Identical sub-expressions 'a == b' on both sides of '&&'
     40:17  error    V3080  Possible null dereference of 'user'

   src/App/Report.cs
      7:5   warning  V3022  Expression 'x > 0' is always true

   3 findings (1 error, 2 warnings) in 2 files, 0 analysis failures
   ```

   - Findings are grouped by file. Files are sorted by path; findings inside a file by line, column,
     then rule code. Columns are aligned within a file group.
   - A path is shown relative to the current directory when the file is under it, otherwise absolute.
   - Findings without a source location go to a last group headed `(no location)`.
   - Analysis failures (`AnalysisFail`: V051, V052, ...) follow in a section `Analysis failures`, one
     line each with path and line when known.
   - The last line is the summary; with nothing found: `No findings, 0 analysis failures`. Counts use
     the right singular or plural (`1 finding`, `2 findings`).
   - Colour (severity; file headers bold) only when the report goes to a terminal: no `--output`,
     stdout not redirected, and `NO_COLOR` unset. A file or a pipe gets plain text.
2. `--pretty` selects the report. `--pretty` together with an explicit `--format` is a usage error.
   `--pretty --output <file>` writes the report to the file without colour. Exit codes do not change.
3. Every JSON output keeps characters as they are: `analyze --format sarif` and `--format json`,
   `rules list --format json`, and `gate --format json` use `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`.
   These outputs go to files and terminals, never into HTML, so the HTML-safety escaping of the default
   encoder only hurts; the relaxed encoder also stops escaping `'`, `<`, `>` and `&`, which messages
   often contain (`List<int>`, `'a == b'`). The output is still valid JSON; SARIF requires UTF-8, which
   it already is.
4. SARIF is written indented, as `--format json` already is.

## Non-goals

- Changing the default format (stays `sarif`) or any exit code.
- Source-line snippets with carets under the finding.
- Terminals whose code page is not UTF-8 (for example OEM 866): the human formats write UTF-8 bytes, as
  `--format text` does today, so such a terminal shows garbled Cyrillic. The owner's system uses code
  page 65001 (ACP and OEMCP). A follow-up can write through the console's own encoding if needed.
- Translating the report: it is in English, like the rest of the CLI and the rule messages.
- The gate's text report and the guard's output (read by Claude Code, not by people).

## Approaches

- **A. `--pretty` indents SARIF/JSON.** Cheap, but the rule catalogue still comes before the findings,
  and SARIF is not meant to be read by eye. Rejected.
- **B. A report for a person (chosen by the owner, 2026-12-10).** Grouped, aligned, coloured in a
  terminal, with a summary.
- **C. B as the default whenever stdout is a terminal.** Not asked for, and it changes what existing
  users get by default; can come later on its own.

## Decided by the owner

- Approach B (2026-12-10).

## Calls made here (the owner can correct them)

- Report text in English; the sketch in the conversation had a Russian summary line.
- Relative paths, colour rules and `NO_COLOR`, and `--pretty` with `--format` being an error.
- SARIF indented always.
- Final review (2026-12-10): the relaxed encoder writes bidi override and isolate controls
  (U+202A to U+202E, U+2066 to U+2069) raw, which the default encoder escaped; all four JSON outputs
  and the pretty report write them as `\uXXXX` (`BidiText`), so analysed input cannot reorder text in
  a terminal. Control characters in the pretty report are escaped the same way.
- The relaxed encoder in the four outputs listed in goal 3, and nowhere else (the gate's canonical JSON
  in `PolicyChecker` and the guard stay unchanged).

## Left to the builder

- Where the report code lives (next to `TextEmitter` in `OpenVulScan.Sarif` is the natural place) and
  how colour is produced (ANSI SGR is natural since output goes through a `Stream`; check that Windows
  Terminal and conhost show it, or enable virtual-terminal processing).
- Tests: grouping and sorting, relative and absolute paths, `(no location)`, the failures section,
  summary wording, no escape codes when colour is off, Cyrillic and `<>'&` kept as is in the report and
  in all four JSON outputs; existing SARIF tests updated for indentation; the CLI rejects `--pretty`
  with `--format`.
- README (Russian) and CHANGELOG entries; `CLAUDE.md` build-and-run examples.
