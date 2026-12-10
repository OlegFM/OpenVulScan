# Vulnerable NuGet dependencies in the analyze report — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** List vulnerable NuGet packages that reach a project's output in a separate analyze section, with `dependencyAudit` off|report|required deciding whether an incomplete check is a failure (V055).

**Architecture:** The loader records each project's `project.assets.json`; a Frontend reader turns its restore log and resolved targets into a `DependencyAuditReport`; `AnalysisRunner` applies the mode (V055 in `required`) and exposes the report on `AnalysisResult`; the four emitters print it; gate and baseline pass the configured mode.

**Tech Stack:** .NET 10, System.Text.Json, xUnit, MSBuildWorkspace (existing).

**Spec:** `docs/superpowers/specs/2026-12-10-dependency-vulnerabilities-design.md` (bead ovs-aqr). Branch `fix/restore-warnings-not-load-failures` (on top of ovs-si4).

## Global Constraints

- Single namespace `OpenVulScan`; `TreatWarningsAsErrors`; CA rules are errors; every async API takes and passes `CancellationToken` (last parameter).
- Severity by code: NU1901 low, NU1902 moderate, NU1903 high, NU1904 critical.
- Shipped = some asset other than `_._` in `runtime`, `native` or `runtimeTargets` of the package's `targets[<graph>]["<id>/<version>"]` entry, in any of the log entry's `targetGraphs` (every graph when none).
- Incomplete check = NU1900 or NU1905 in `logs`, `project.restore.restoreAuditProperties.enableAudit == "false"`, or an unreadable assets file.
- Modes: `off` (nothing), `report` (default; gaps listed), `required` (each gap → `AnalysisFail("V055", …, projectPath)`). Vulnerabilities never change exit codes, baseline or gate.
- JSON emits `dependencyVulnerabilities` and `dependencyAuditGaps` always; pretty adds the section and ", N vulnerable dependencies" to the summary only when there is something to show.
- Commit through the gate (600000 ms timeout); never suppress or bypass.

## Review Focus

- Multi-targeted projects and solutions: two Roslyn projects share one assets file — a package must be listed once per project file, not per target.
- A package excluded in the analyzed project but shipped by a referenced project's own graph is listed for the project whose graph ships it (each assets file judged on its own targets).
- RID-specific graphs (`net10.0/win-x64`) and `runtimeTargets`-only packages count as shipped.
- Huge or malformed assets files: unreadable → gap (fails closed in `required`), never an exception out of analyze.
- `required` must not turn a project without an assets file (non-SDK, never restored) into a second failure on top of V051 NETSDK1004.

---

### Task 1: Audit reader and report types

**Files:**
- Create: `src/OpenVulScan.Core/DependencyAudit.cs` — `public sealed record DependencyVulnerability(string ProjectPath, string PackageId, string Version, string Code, string Severity, string? AdvisoryUrl, string Message)`; `public sealed record DependencyAuditGap(string ProjectPath, string Message)`; `public sealed record DependencyAuditReport(IReadOnlyList<DependencyVulnerability> Vulnerabilities, IReadOnlyList<DependencyAuditGap> Gaps)` with `static Empty`.
- Create: `src/OpenVulScan.Frontend/DependencyAuditReader.cs` — `public static DependencyAuditReport Read(string projectPath, string assetsFile)`.
- Modify: `src/OpenVulScan.Frontend/LoadedProject.cs` (`public string? AssetsFilePath { get; init; }`), `ProjectLoader.cs` (set it from `FindAssetsFile` in both load paths).
- Test: `tests/OpenVulScan.Integration.Tests/DependencyAuditReaderTests.cs` (synthetic assets files in a temp dir; no MSBuild).

- [ ] **Step 1: Failing tests:** `ShippedVulnerablePackageIsListed` (NU1903 entry, `runtime` has `lib/net9.0/X.dll` → one vulnerability: id, version from targets key, Code NU1903, Severity "high", AdvisoryUrl = the message's `https://…` link); `PackageWithOnlyPlaceholderAssetsIsSkipped` (`runtime`/`compile` `_._`); `RuntimeTargetsCountAsShipped`; `EntryWithoutTargetGraphsChecksEveryGraph`; `SamePackageInTwoEntriesIsListedOnce` (two advisories → two rows, one per advisory, but not duplicated across graphs); `Nu1900IsAGap`, `Nu1905IsAGap`, `DisabledAuditIsAGap` (`enableAudit: "false"`), `UnreadableAssetsFileIsAGap`, `CleanLogHasNothing`.
- [ ] **Step 2:** Run `dotnet test tests/OpenVulScan.Integration.Tests --filter FullyQualifiedName~DependencyAuditReaderTests` → compile failure / FAIL.
- [ ] **Step 3:** Implement the types and the reader (JsonDocument over a FileStream; IOException/UnauthorizedAccessException/JsonException → one gap "could not read <file>: <reason>").
- [ ] **Step 4:** Same command → PASS. Then set `AssetsFilePath` in `ProjectLoader` (no behaviour test needed beyond Task 2).
- [ ] **Step 5:** Commit `feat(frontend): read NuGet audit results from project.assets.json (#ovs-aqr)`.

### Task 2: Mode, runner and V055

**Files:**
- Create: `src/OpenVulScan.Configuration/DependencyAuditMode.cs` (`public enum DependencyAuditMode { Off, Report, Required }`).
- Modify: `OpenVulScanConfig.cs` (`public DependencyAuditMode DependencyAudit { get; init; } = DependencyAuditMode.Report;`), `OpenVulScanConfigLoader.cs` (key `dependencyAudit`: string `off|report|required`, anything else → `ConfigException("… 'dependencyAudit' must be one of: off, report, required.")`).
- Modify: `src/OpenVulScan.Cli/AnalysisRequest.cs` (`DependencyAudit` init, default Report; `AnalysisResult.Dependencies` init, default `DependencyAuditReport.Empty`), `AnalysisRunner.cs` (unless Off: read each distinct assets file of the loaded projects; Required: each gap → `AnalysisFail("V055", $"Dependency vulnerability check did not run for '{project}': {gap.Message}", project)` and the gaps are not repeated in the report), `Gate/GateRunner.cs` and `BaselineCommandHandler.cs` (pass `config.DependencyAudit` / `config?.DependencyAudit ?? Report`).
- Test: config loader tests (existing file for the loader), `tests/OpenVulScan.Integration.Tests/DependencyAuditRunnerTests.cs` (restored temp project + injected `logs`, as `ProjectLoaderRestoreTests`).

- [ ] **Step 1: Failing tests:** loader — `DependencyAuditDefaultsToReport`, `DependencyAuditParsesEachMode`, `UnknownDependencyAuditIsAConfigError`; runner — `ReportModeListsVulnerabilityAndGapWithoutFails` (NU1903 for a package that is in targets with a runtime dll is hard to fake without packages, so inject only NU1900 → gap, no V055), `RequiredModeTurnsGapIntoV055`, `OffModeReportsNothing`.
- [ ] **Step 2:** Run the two test classes → FAIL.
- [ ] **Step 3:** Implement as listed.
- [ ] **Step 4:** Tests → PASS.
- [ ] **Step 5:** Commit `feat: dependencyAudit off|report|required and V055 (#ovs-aqr)`.

### Task 3: Emitters and `analyze --dependency-audit`

**Files:**
- Modify: `TextEmitter.cs`, `PrettyEmitter.cs`, `JsonEmitter.cs`, `SarifWriter.cs` — new parameter `DependencyAuditReport? dependencies` (before the `CancellationToken`; null = empty); formats as in the spec.
- Modify: `AnalyzeCommand.cs` / `AnalyzeOptions` / `AnalyzeCommandHandler.cs` — `--dependency-audit <off|report|required>` (default report) → request; pass `result.Dependencies` to the emitter.
- Test: the emitters' existing test files (new cases) and `AnalyzeCommandTests` (option parsing, invalid value → usage error).

- [ ] **Step 1: Failing tests:** per emitter one vulnerability + one gap → expected lines/JSON/SARIF results (text `[VULNERABLE]`/`[AUDIT]` lines; pretty section header "Vulnerable dependencies", severity column, summary ", 1 vulnerable dependency"; JSON arrays; SARIF ruleId NU1903 level error, ruleId DependencyAudit level note); empty report → existing outputs unchanged except JSON's two empty arrays; option parsing.
- [ ] **Step 2:** Run the emitter and command tests → FAIL.
- [ ] **Step 3:** Implement; fix callers that passed the token positionally.
- [ ] **Step 4:** Tests → PASS; manual run on a real project with a vulnerable shipped package and an `ExcludeAssets="all"` one (the owner's TextExtractorService) shows the first, not the second.
- [ ] **Step 5:** Commit `feat(analyze): vulnerable dependencies section in every format (#ovs-aqr)`.

### Task 4: Docs and full suite

- [ ] README (analyze formats section, `.openvulscan.json` keys, exit codes), CLAUDE.md (analyze flags), CHANGELOG (Added: section + setting + V055; the ovs-si4 Fixed bullet says the warnings now appear in the section), ADR-005 (V055 is a "did not run" cause in `required`).
- [ ] `dotnet build -c Release` (0 warnings) and `dotnet test -c Release --no-build` → all green.
- [ ] Commit `docs: vulnerable dependencies and dependencyAudit (#ovs-aqr)`, push, CI via `gh workflow run build.yml --ref <branch>`.
