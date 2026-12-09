# Agent Commit Gate Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A pre-commit gate (`ovs gate`) that analyzes the git index with vetted rules and blocks commits that add new findings, compile errors or any silencing of the analyzer; plus the `ovs` dotnet tool on nuget.org, a hook installer, a Claude Code guard plugin with an on-demand fix skill, and a CI backstop.

**Architecture:** Everything runs inside the existing CLI (`src/OpenVulScan.Cli`, single namespace `OpenVulScan`). The gate shells out to `git` for the snapshot (staged list, index blobs, `-U0` diffs), patches the loaded Roslyn `Solution` with index text (overlay, never touching the working tree), runs only `gate.rules`, then applies existing suppressions (except on lines the commit adds) → baseline v2 multiset matcher → `exclude` globs. Policy checks (suppressions, silencing routes, protected files, baseline growth) are pure functions over git diff data and Roslyn-lexed markers; the Claude Code guard reuses the same marker scanner.

**Tech Stack:** .NET 10, Roslyn 5.0 (Workspaces.MSBuild), System.CommandLine 2.0.0-beta4, System.Text.Json and System.Xml.Linq (BCL), xUnit 2.9.3, git ≥ 2.28 (CLI, via `Process`), POSIX `sh` hook, GitHub Actions.

**Spec:** `docs/superpowers/specs/2026-12-08-agent-commit-gate-design.md` (accepted 2026-12-09). Read §2 (decisions), §6 (design) and §7 (tests) before any task. Where this plan's "Spec amendments" section differs from the spec, the plan wins.

**Beads:** epic ovs-tri; one child bead per task (id in each task header). Claim with `bd update <id> --claim` at task start, `bd close <id>` after the commit.

## Global Constraints

- `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-all`: CA warnings are build errors — fix them, or `#pragma warning disable CAxxxx` with a justification comment (pattern of `AnalysisRunner.cs`).
- Single namespace `OpenVulScan` in every file (src and tests use file-scoped `namespace OpenVulScan;` / `namespace OpenVulScan.Tests;` as their neighbours do).
- Central package management: versions only in `Directory.Packages.props`. No new NuGet packages anywhere except the MessagePack bump (Task 1). No Node/Python/Go at runtime.
- xUnit v2 `[Fact]` + plain `Assert`. `tests/OpenVulScan.Integration.Tests` enforces CA1707: PascalCase test names, no underscores. Test classes that load MSBuild go into `[Collection(MsBuildCollection.Name)]` (defined in Task 7 with `#pragma warning disable CA1515, CA1711`).
- Cli internals are tested from `OpenVulScan.Integration.Tests` (it has `InternalsVisibleTo`); new Cli types are `internal`.
- The gate never modifies the working tree or the index, never runs `dotnet restore`, never stashes, never changes the process current directory except in `GateCommand`.
- Exit-code contract of `ovs gate`: 0 pass / fast path / not adopted; 1 new findings or compile errors the commit causes; 2 analysis did not run; 3 policy violation. Precedence 3 > 2 > 1 > 0; violations and findings are always reported together. **Any infrastructure problem is 2, never 1:** every exception except the caller's own cancellation, git failures, load failures and the gate deadline.
- Remedies printed by the gate are instructions **for the human** (spec decision 5, §6.8). The agent never runs them; it stops and reports.
- Gate text goes to **stderr** (UTF-8, no BOM); JSON only to stdout or `--output` (parent directory created). Errors never go into the JSON stream.
- Inside the gate the only root is `GitRepository.TopLevel` (= `Path.GetFullPath` of git's output; git prints `/` on Windows). Never mix in `RepoPaths.FindRoot`. Full paths are compared with `RepoPaths.PathComparer` (OrdinalIgnoreCase on Windows, Ordinal elsewhere).
- Config file `.openvulscan.json` at the git top level. Default baseline `.openvulscan/baseline.tsv`. Protected files: `.openvulscan.json`, `global.json`, and the `openvulscan.cli` entry of `.config/dotnet-tools.json`. Tool PackageId `OpenVulScan.Cli` (free on nuget.org on 2026-12-09; re-checked in Task 20).
- Baseline v2 file: first line `# OpenVulScan baseline v2`; rows `rule\tpath\tline\tcolumn\tfingerprint`; paths relative to the git top level with `/`; ordinal sort by (rule, path, line, column, fingerprint); `\n` line endings; UTF-8 without BOM; no timestamp.
- Fingerprint algorithm unchanged (`BaselineFile.ComputeFingerprint`: first 8 upper-case hex of SHA-256 of the whitespace-collapsed flagged line). BOM independence comes from decoding (`SourceText.From(stream|bytes)` strips it), not from the fingerprint.
- Commit messages: conventional prefix, bead id in parentheses, trailer `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`. User-visible changes add a bullet under `## [Unreleased]` in `CHANGELOG.md` in the same commit (style `- **Name** — text`, wrapped at ~100 columns).
- Never push a tag, publish to nuget.org, or create secrets without the human's explicit confirmation in the conversation. No secrets in the repo.
- Build/test commands: `dotnet build OpenVulScan.slnx -c Release`, `dotnet test OpenVulScan.slnx -c Release --no-build`, one class: `dotnet test tests/OpenVulScan.Integration.Tests -c Release --filter "FullyQualifiedName~<Class>"`.

## Review Focus

1. **Paths with spaces and non-ASCII (Cyrillic) names** — git ends `---`/`+++` header paths containing a space with a TAB; `-z` lists must round-trip → Task 12 `StagedLineChangesForPathWithSpaces` (real git output) and `ParsersHandleSpacesAndCyrillicPaths`.
2. **CRLF working tree vs LF index (`core.autocrlf=true`, Windows)** — normalised files must not look "unstaged", fingerprints must not change → Task 9 `FingerprintIgnoresLineEndingsAndBom`, Task 15 `AutocrlfWorkingTreeIsNotReportedAsUnstaged`.
3. **Windows path forms** — git's `E:/Work/Repo` vs Roslyn's `E:\Work\Repo\…`, drive-letter case → Task 12 `TopLevelIsNormalisedFullPath`, Task 14 `OverlayMatchesForwardSlashKeys`, Task 23 `WindowsPathCaseAndSeparatorsMatch`.
4. **Linked worktrees and hooks outside the repo root** (`.git` is a file; `core.hooksPath` absolute; agents work in `.claude/worktrees/*`) → Task 8 `FindRootAcceptsGitFile`, Task 21 `InstallFromLinkedWorktreeWritesSharedHook`, Task 23 `WriteToHookOutsideRepoRootIsDenied`.
5. **Gate started from a subdirectory and under `GIT_INDEX_FILE`** (`git commit -a`, `git commit <paths>`) → Task 15 `SnapshotHonoursGitIndexFile`, Task 17 `GateRunFromSubdirectoryUsesTopLevel`.

## Human checkpoints

- **H1 (end of Task 5):** the human approves the initial `gate.rules` allow-list and the dogfood `exclude` list. Blocks Tasks 25–27 only.
- **H2 (inside Task 24):** the human creates the nuget.org API key and the `NUGET_API_KEY` repo secret and explicitly confirms the first tag push. Blocks Tasks 25–27.

At a checkpoint: stop that line of work, state exactly what you need from the human, continue with unblocked tasks.

## Spec amendments (decided while planning; Task 19 records them in ADR-005 and appends them to the spec)

- **A1 Restore detection.** Spec §6.3 step 4 compares `project.assets.json` mtime with the project file. A no-op `dotnet restore` (and `git checkout`/`pull`) leaves the assets file older forever, so that rule would stick at exit 2. Instead: an unrestored project is recognised from the load itself (a fail or exception message containing `NETSDK1004` or `project.assets.json`) → exit 2, fix for the human: `dotnet restore`.
- **A2 Other parents.** Conflicted `cherry-pick` / `revert` also run pre-commit. `CHERRY_PICK_HEAD` and `REVERT_HEAD^` count as other parents like `MERGE_HEAD`, and the other-parent exemption covers protected files and baseline growth too, not only suppression lines.
- **A3 Added lines are never suppressed.** A finding whose start line the commit adds (every line of an added file) is reported even inside an existing human suppression range (class-level `[SuppressMessage]`, an open `disable-block`). Same principle as the baseline: the agent owns lines it writes.
- **A4 Enable-block pairing.** Removing an `ovs:enable-block` is allowed only when the `disable-block` it closes (paired as `InlineSuppressionParser` pairs them) is removed in the same commit; any other removal is a violation.
- **A5 Compile errors in untouched files.** If the commit changes no project/build file, the gate recompiles with HEAD text for the staged files; errors that vanish at HEAD are caused by the commit → exit 1 (the agent fixes them). Errors that also exist at HEAD → exit 2 (spec behaviour).
- **A6 Tool pin.** Only the `openvulscan.cli` entry of `.config/dotnet-tools.json` is protected (other tools may be added). The gate refuses (exit 2) when the running `ovs` version differs from the pinned one.
- **A7 Not-analyzed files.** Staged C# files that belong to no loaded project are listed in a notice; they do not change the exit code.
- **A8 Excluded paths.** Policy checks skip paths matched by the config's `exclude` globs (human-owned; findings there are dropped anyway).
- **A9 Whitespace.** Policy line sets come from a whitespace-insensitive diff (`--ignore-space-change`), so re-indenting a human suppression is not "adding" it.

---

## Phase A — Prerequisites (spec §6.2)

### Task 1: Unblock restore — bump MessagePack (ovs-74f)

**Files:** Modify `Directory.Packages.props` (MessagePack `PackageVersion`, line ~29); maybe `docs/cache-format.md`.

- [ ] **Step 1:** Look up the patched version for GHSA-qhrr-8q5h-9q3h (advisory page / `dotnet package search MessagePack --exact-match`); pick the lowest patched `3.x`.
- [ ] **Step 2:** Set it in `Directory.Packages.props`. Run `dotnet restore OpenVulScan.slnx` → no NU1902, exit 0.
- [ ] **Step 3:** `dotnet build OpenVulScan.slnx -c Release && dotnet test OpenVulScan.slnx -c Release --no-build` → all green, including `SummarySerializerTests` (format compatibility). If `docs/cache-format.md` names the MessagePack version, update it.
- [ ] **Step 4:** Commit `fix(deps): bump MessagePack to <ver> (NU1902 GHSA-qhrr-8q5h-9q3h) (#ovs-74f)`.

### Task 2: Symbol rules analyze only the compilation's own assembly (ovs-tri.1)

**Files:**
- Modify: `src/OpenVulScan.RuleEngine/SymbolRuleDispatcher.cs` (L23 walk root)
- Test: `tests/OpenVulScan.Rules.Tests/SymbolDispatcherOwnAssemblyTests.cs`

**Interfaces:** Produces no new API; behaviour: `SymbolRuleDispatcher.Run` visits only symbols of `compilation.Assembly`.

- [ ] **Step 1: Failing test** `ReferencedCompilationSymbolsAreNotReported`: compilation `Lib` (one tree, path `/r/Lib/Eq.cs`) with a class overriding `Equals` without `GetHashCode` (V3110 trigger); compilation `App` referencing `lib.ToMetadataReference()` plus `object`'s assembly, with one clean tree. Run `new RuleScheduler(registry).AnalyzeAsync(app)` with the registry scanned from `typeof(AstRulesPlaceholder).Assembly` → assert no V3110; same on `lib` → exactly one V3110.
- [ ] **Step 2:** Run `dotnet test tests/OpenVulScan.Rules.Tests -c Release --filter "FullyQualifiedName~SymbolDispatcherOwnAssemblyTests"` → FAIL (App reports Lib's V3110).
- [ ] **Step 3:** Start the walk at `_compilation.Assembly.GlobalNamespace` instead of `_compilation.GlobalNamespace` (ChaBuilder already does this).
- [ ] **Step 4:** Test GREEN; full `OpenVulScan.Rules.Tests` green (snapshots unchanged).
- [ ] **Step 5:** CHANGELOG `### Fixed` bullet ("symbol rules no longer report referenced projects' symbols once per referencing project"). Commit `fix(engine): symbol rules visit only the compilation's own assembly (#ovs-tri.1)`.

### Task 3: Exclude generated code from analysis (ovs-tri.2)

**Files:**
- Create: `src/OpenVulScan.Core/GeneratedCodeDetector.cs`
- Modify: `src/OpenVulScan.RuleEngine/AstRuleDispatcher.cs` (L25 loop), `DataFlowRuleDispatcher.cs` (L28 loop), `SymbolRuleDispatcher.cs` (`DispatchSymbol`)
- Test: `tests/OpenVulScan.Core.Tests/GeneratedCodeDetectorTests.cs`, `tests/OpenVulScan.Rules.Tests/GeneratedCodeSkipTests.cs`

**Interfaces:** Produces `public static class GeneratedCodeDetector { public static bool IsGenerated(SyntaxTree tree); }`.

Decision: the header comment is the only signal — no path or file-name rules (spec §6.2.3: a name rule would be a silencing route; SDK files under `obj/` — `*.AssemblyInfo.cs`, `*.GlobalUsings.g.cs`, `*.AssemblyAttributes.cs` — all carry the header).

- [ ] **Step 1: Failing tests** (Core.Tests): `AutoGeneratedHeaderIsGenerated` (`// <auto-generated/>`, `// <autogenerated />`, multi-line `// <auto-generated>` block, any case, as first-token leading trivia → true); `MarkerAfterFirstTokenIsNotGenerated` (`using System; // <auto-generated/>` → false); `ObjPathWithoutHeaderIsNotGenerated` (`/r/src/A/obj/Debug/X.cs` without header → false); `DesignerNameWithoutHeaderIsNotGenerated` (`/r/Form1.Designer.cs` → false). Rules.Tests `GeneratedTreesAreSkipped`: compilation with `Real.cs` and `Gen.cs` (header `// <auto-generated/>`), both containing `if (a == a)` and a V3110 class → V3001 and V3110 reported only for `Real.cs`.
- [ ] **Step 2:** RED (type missing / generated tree reported).
- [ ] **Step 3:** Implement `IsGenerated`: the leading trivia of the root's first token contains a comment whose text contains `<auto-generated` or `<autogenerated` (OrdinalIgnoreCase). Cache per tree with `ConditionalWeakTable<SyntaxTree, object>`. Skip generated trees in the AST and data-flow loops; in `DispatchSymbol` skip a symbol when every in-source location's tree is generated.
- [ ] **Step 4:** GREEN; full Core.Tests + Rules.Tests green.
- [ ] **Step 5:** CHANGELOG bullet. Commit `feat(engine): skip generated code marked <auto-generated> (#ovs-tri.2)`.

### Task 4: CLAUDE.md corrections (ovs-tri.3)

**Files:** Modify `CLAUDE.md` (lines ~80, ~98, ~125).

- [ ] **Step 1:** Line ~98: `// VOVS:disable …` → `// ovs:disable|disable-next-line|disable-block|enable-block [V1,V2]` (bare directive = all rules). Line ~125: replace the "not referenced directly … OutputItemType=Analyzer" claim with: the CLI references the rule projects with plain `ProjectReference`s; their DLLs land next to the executable and are discovered at startup by scanning `OpenVulScan.Rules.*.dll` (no method names, so later refactors do not stale it). Line ~80: `baseline create result.sarif` → `baseline create OpenVulScan.slnx`.
- [ ] **Step 2:** `git diff CLAUDE.md` shows only those three edits. Commit `docs: fix suppression syntax and rule-assembly packaging notes in CLAUDE.md (#ovs-tri.3)`.

### Task 5: Gate vetting report → checkpoint H1 (ovs-tri.4)

**Files:** Create `docs/quality/gate-vetting-2026-12.md`. Scratch output under `artifacts/vetting/` (gitignored, not committed).

- [ ] **Step 1:** `mkdir -p artifacts/vetting && dotnet build OpenVulScan.slnx -c Release`, then time `dotnet run --project src/OpenVulScan.Cli -c Release --no-build -- analyze OpenVulScan.slnx --format json --output artifacts/vetting/analyze.json` (record the wall time in the report; Task 25 compares the gate against it).
- [ ] **Step 2:** Sanity checks on the JSON: no diagnostic path contains an `obj` segment (if one does, the file lacks the `<auto-generated>` header — file a bead with the file name; do not add a path rule); no duplicate (id, path, line, column). Duplicates mean Task 2 is incomplete — fix there first.
- [ ] **Step 3:** For every rule that fires, triage **every** unique finding: open the code, classify TP / FP / borderline, one line of reasoning. (Parallelise per rule with subagents if useful; each returns rows `rule | path:line | verdict | reason`.)
- [ ] **Step 4:** Write the report: method, date, tool commit, analyze time; per-rule table (findings, TP, FP, borderline, verdict); appendix with every row; **proposed allow-list** by the spec criterion — no confirmed FP and (≥ 1 TP or a clear, narrow rule definition); rules with no findings stay out. **Proposed dogfood `exclude`:** `tests/OpenVulScan.Rules.Tests/TestData/**` (rule test inputs, removed from compilation by `<Compile Remove>`; they legitimately contain bugs and suppression comments). For each FP class, file a bead (`bd create -t bug -p 2 -l area-rules --title "<rule> FP: <pattern>" -d "<minimal repro>"`) and link it in the report.
- [ ] **Step 5:** Commit `docs(quality): gate vetting report and proposed allow-list (#ovs-tri.4)`.
- [ ] **Step 6: CHECKPOINT H1.** Show the human the proposed allow-list with per-rule evidence and the `exclude` list; ask for approval. Record the approved lists and date in the report, commit `docs(quality): record approved gate allow-list (#ovs-tri.4)`. Until then only Tasks 25–27 wait.

---

## Phase B — Engine: `ovs gate` (spec §6.3)

### Task 6: Rule titles and tags (ovs-tri.5)

**Files:**
- Create: `src/OpenVulScan.RuleEngine/RuleTags.cs`
- Modify: `RuleAttribute.cs`, `RuleDescriptor.cs`, `RuleRegistry.cs` (Scan), all 33 `[Rule]` attributes in `src/OpenVulScan.Rules.Ast/*.cs` and `src/OpenVulScan.Rules.DataFlow/*.cs`, `src/OpenVulScan.Cli/RulesListCommandHandler.cs`, `src/OpenVulScan.Sarif/SarifWriter.cs` (L78-88)
- Test: `tests/OpenVulScan.Rules.Tests/RuleMetadataTests.cs`; extend `tests/OpenVulScan.Integration.Tests/RulesListCommandTests.cs`, `SarifWriterTests.cs`

**Interfaces — Produces:**
- `RuleAttribute.Tags { get; set; }` — `string`, comma-separated, default `""`.
- `RuleDescriptor.Title { get; init; } = ""` and `RuleDescriptor.Tags { get; init; } = []` (`IReadOnlyList<string>`); positional constructor unchanged.
- `public static class RuleTags` with `const string` `NullSafety="null-safety"`, `Disposal="disposal"`, `DeadCode="dead-code"`, `AlwaysTrueFalse="always-true-false"`, `SuspiciousExpression="suspicious-expression"`, `Loops="loops"`, `Ranges="ranges"`, `ControlFlow="control-flow"`, `ApiMisuse="api-misuse"`, and `public static IReadOnlySet<string> All`.

Tag assignment (my taxonomy call; one tag per rule):

| Tag | Rules |
|---|---|
| null-safety | V3027 V3080 V3105 V3148 V3153 V3168 |
| disposal | V3073 V3114 V3178 |
| dead-code | V3008 V3142 |
| always-true-false | V3022 V3063 |
| suspicious-expression | V3001 V3003 V3004 V3005 V3009 V3037 V3038 V3041 |
| loops | V3014 V3016 V3120 |
| ranges | V3057 V3106 V3151 |
| control-flow | V3007 V3013 |
| api-misuse | V3025 V3081 V3084 V3110 |

- [ ] **Step 1: Failing tests.** `RuleMetadataTests.EveryProductionRuleHasTitleAndKnownTags` (registry scanned from `AstRulesPlaceholder` + `DataFlowRulesPlaceholder` assemblies: every descriptor has non-empty `Title`, ≥ 1 tag, every tag ∈ `RuleTags.All`); `TitleComesFromDiagnosticDescriptor` (`V3080` → `"Possible null dereference"`, `V3001` → `"Identical sub-expressions"`); `RulesListJsonContainsTitleAndTags` (JSON objects have `code,title,tags,level,cwe,category`; array sorted by `code` ordinal); `SarifShortDescriptionUsesTitle` (descriptor with `Title="T1"` → `shortDescription.text == "T1"`; empty title falls back to the type name, so the existing `WriteProducesExpectedSarifJson` stays green).
- [ ] **Step 2:** RED.
- [ ] **Step 3:** Implement. `RuleRegistry.Scan` reads `type.GetField("s_descriptor", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as DiagnosticDescriptor` → `Title.ToString(CultureInfo.InvariantCulture)` (missing → `""`), and splits `Tags` (trim, drop empty, ordinal-distinct). Add `Tags = RuleTags.X` to every `[Rule(...)]` per the table. `rules list`: JSON adds `title`, `tags` (keep `capabilities`), text adds a `Title` column, both sorted by code. SARIF `ShortDescription` = title when non-empty.
- [ ] **Step 4:** GREEN; full suite green.
- [ ] **Step 5:** CHANGELOG bullet. Commit `feat(rules): expose rule titles and family tags (#ovs-tri.5)`.

### Task 7: Rule selection and the analysis request API (ovs-tri.6)

**Files:**
- Create: `src/OpenVulScan.RuleEngine/RuleSelection.cs`, `src/OpenVulScan.Cli/RuleRegistryFactory.cs`, `src/OpenVulScan.Cli/AnalysisRequest.cs`, `src/OpenVulScan.Cli/CsvOption.cs`, `tests/OpenVulScan.Integration.Tests/MsBuildCollection.cs`
- Modify: `RuleScheduler.cs` (ctor, L23 filter, L48-52 and L74-77 skip paths), `src/OpenVulScan.Core/SuppressionFilter.cs`, `AnalysisRunner.cs`, `RulesListCommandHandler.cs` (use factory), `AnalyzeCommand.cs`, `AnalyzeOptions.cs`, `AnalyzeCommandHandler.cs`
- Test: `tests/OpenVulScan.Integration.Tests/RuleSelectionTests.cs`, extend `RuleSchedulerTests.cs`, `AnalyzeCommandTests.cs`, `tests/OpenVulScan.Core.Tests/SuppressionFilterTests.cs` (create if absent)

**Interfaces — Produces:**
- `RuleScheduler(RuleRegistry registry, Action<string>? logWarning = null, IReadOnlySet<string>? enabledRuleCodes = null)` — `null` = all, empty set = no rules (compile only); filter applied to `GetAll()` before `Activator.CreateInstance`. Every rule the scheduler skips (constructor throws; data-flow state type unresolved) is reported through `logWarning` with its code in the message.
- `public static class RuleSelection { public static RuleSelectionResult Resolve(RuleRegistry registry, IReadOnlyCollection<string> codes, IReadOnlyCollection<string> tags); }`; `public sealed record RuleSelectionResult(IReadOnlySet<string>? Codes, IReadOnlyList<string> UnknownCodes, IReadOnlyList<string> UnknownTags)` — `Codes` null when both inputs empty; union of listed codes and rules carrying any listed tag; a tag is unknown when no registered rule carries it.
- `internal static class RuleRegistryFactory { public static RuleRegistry CreateFromBaseDirectory(); }` (the duplicated `CreateRuleRegistry` from AnalysisRunner/RulesListCommandHandler, moved).
- `internal static class CsvOption { public static IReadOnlyList<string> Split(string? value); }` (comma split, trim, drop empty).
- `SuppressionFilter.Apply(IReadOnlyList<Diagnostic> diagnostics, IReadOnlyList<SuppressionRange> suppressions, Func<string, int, bool>? isUnsuppressible)` — new overload; a diagnostic whose (path, 1-based start line) satisfies `isUnsuppressible` is never suppressed (spec amendment A3). The two-argument overload forwards `null`.
- `internal sealed record AnalysisRequest(string Path) { IReadOnlyList<string>? Include; IReadOnlyList<string>? Exclude; string? BaselinePath; IReadOnlySet<string>? RuleCodes; IReadOnlyDictionary<string, string?>? Overlay; IReadOnlyDictionary<string, IReadOnlySet<int>>? UnsuppressibleLines; }` (all `init`; `UnsuppressibleLines` keys are full paths — the caller builds the dictionary with the right comparer, the gate uses `RepoPaths.PathComparer` from Task 8 — and `RunAsync` looks up `Path.GetFullPath(diagnosticPath)`; values are 1-based lines).
- `internal sealed record AnalysisResult(IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<AnalysisFail> Fails, RuleRegistry Registry, IReadOnlyList<Diagnostic> CompilerErrors, IReadOnlySet<string> AnalyzedFilePaths)` — `Diagnostics` after suppressions, baseline (if requested) and globs; `CompilerErrors` = every `DiagnosticSeverity.Error` in each `LoadedProject.Diagnostics`; `AnalyzedFilePaths` = `Path.GetFullPath` of every syntax tree in the loaded compilations; each scheduler warning becomes `AnalysisFail("V054", message)` ("rule failed to start").
- `AnalysisRunner.RunAsync(AnalysisRequest request, CancellationToken ct) → Task<AnalysisResult>`; the two existing `RunAnalysisAsync` overloads become thin wrappers (12 callers untouched). `Overlay` is passed to the loader in Task 14 (until then: throw `NotSupportedException` if non-null).
- `MsBuildCollection.cs`: `#pragma warning disable CA1515, CA1711 // xUnit requires a public collection definition; the name follows the xUnit convention` around `[CollectionDefinition(MsBuildCollection.Name, DisableParallelization = true)] public sealed class MsBuildCollection { public const string Name = "MSBuild"; }`.
- `AnalyzeOptions` gains `public IReadOnlyList<string> Rules { get; init; } = [];` and `Tags` the same way (not `required`, so existing initializers in `AnalyzeCommandTests` and `FailMessageTests` compile unchanged). `analyze` gains `--rules <codes>` and `--tags <tags>` (comma-separated; codes upper-cased, tags lower-cased). Unknown → `Error: Unknown rule code(s): …` / `Unknown tag(s): …`, exit 2, before loading.

- [ ] **Step 1: Failing tests.** `ResolveUnionsCodesAndTags` (`codes=[V3001]`, `tags=[null-safety]` → V3001 + the six null-safety codes); `ResolveReportsUnknownCodesAndTags` (`V9999`, `no-such-tag`); `ResolveWithNoInputReturnsNullCodes`; `SchedulerWithFilterRunsOnlySelectedRules` (in-memory compilation with `a == a` (V3001) and `x = x;` (V3005), filter `{V3005}` → only V3005); `SchedulerWithEmptyFilterRunsNoRules`; `SchedulerReportsRuleWhoseConstructorThrows` (test-only rule type in the test assembly whose constructor throws, registry scanned from the test assembly → `logWarning` called with its code); `UnsuppressibleLineIsNotSuppressed` (Core.Tests: range covering lines 1–20, diagnostics on lines 5 and 6, `isUnsuppressible` true for line 6 → only line 6 survives); `AnalyzeWithUnknownRuleReturns2` (no MSBuild: exit 2, output contains `V9999`); `AnalyzeWithRulesFilterReportsOnlySelectedRule` (`[Collection(MsBuildCollection.Name)]`, temp project with both bugs, `--rules V3001`).
- [ ] **Step 2:** RED.
- [ ] **Step 3:** Implement per Interfaces. `RunAsync` passes a collecting `logWarning` to `RuleScheduler` and `request.RuleCodes`, and `isUnsuppressible` built from `UnsuppressibleLines` to `SuppressionFilter`.
- [ ] **Step 4:** GREEN; full suite green.
- [ ] **Step 5:** CHANGELOG bullet (`--rules`/`--tags`; rules that fail to start are reported as V054). Commit `feat(cli): rule selection by code and tag (#ovs-tri.6)`.

### Task 8: Repo-relative paths and globs (ovs-tri.7)

**Files:**
- Create: `src/OpenVulScan.Cli/RepoPaths.cs`, `src/OpenVulScan.Cli/PathGlob.cs`
- Modify: `AnalysisRunner.cs` (replace `MatchesGlob`/`ShouldInclude` path logic)
- Test: `tests/OpenVulScan.Integration.Tests/RepoPathsTests.cs`, `PathGlobTests.cs`, `GlobFilterTests.cs`

**Interfaces — Produces:**
- `internal static class RepoPaths { StringComparer PathComparer; string? FindRoot(string startDirectory); string? ToRepoRelative(string root, string fullPath); string ToFullPath(string root, string repoRelativePath); }` — `PathComparer` = OrdinalIgnoreCase on Windows, Ordinal elsewhere; `FindRoot` walks up to the first directory containing `.git` (directory **or file**) — used by non-gate commands only; `ToRepoRelative` normalises both sides with `Path.GetFullPath`, returns a `/`-separated path or `null` when outside `root`.
- `internal static class PathGlob { bool IsMatch(string relativePath, string pattern); }` — anchored at the root; `**` as a whole segment = zero or more segments; `*` = any chars except `/`; `?` = one char except `/`; `\` in pattern or path treated as `/`; OrdinalIgnoreCase.
- Analysis globs (`--include/--exclude`, later `exclude` from config) match the path relative to `RepoPaths.FindRoot(solutionDir) ?? solutionDir`; a diagnostic outside that base matches no glob.

- [ ] **Step 1: Failing tests.** PathGlob table in one test each: `DoubleStarMatchesAnyDepth` (`src/**` ✓ `src/a/b.cs`, ✓ `src/a.cs`; `**/*.g.cs` ✓ `a/b/c.g.cs`, ✓ `c.g.cs`); `SingleStarStaysInSegment` (`src/*.cs` ✓ `src/a.cs`, ✗ `src/x/a.cs`); `PrefixMustMatchWholeSegment` (`tests/Fixtures/**` ✗ `tests/FixturesX/a.cs`); `BackslashesAreNormalised`. RepoPaths: `FindRootReturnsDirectoryContainingGitDirectory`, `FindRootAcceptsGitFile` (Review Focus 4), `FindRootReturnsNullOutsideRepo`, `ToRepoRelativeUsesForwardSlashes` (root given as `E:/r`, path `E:\r\src\a.cs` on Windows → `src/a.cs`), `ToRepoRelativeReturnsNullOutsideRoot`. `ExcludeGlobIsRelativeToRepoRoot` (MsBuild collection; temp dir with a `.git` directory, project with `src/Keep/A.cs` and `src/Skip/B.cs` both `a == a`, `--exclude src/Skip/**` → only A).
- [ ] **Step 2:** RED. **Step 3:** Implement (pattern → regex conversion, cached). **Step 4:** GREEN + full suite.
- [ ] **Step 5:** CHANGELOG `### Fixed` (globs are repo-relative; `src/**` now matches). Commit `fix(cli): repo-relative include/exclude globs (#ovs-tri.7)`.

### Task 9: Baseline v2 format and the shared matcher (ovs-tri.8)

**Files:**
- Create: `src/OpenVulScan.Cli/BaselineMatcher.cs`
- Modify: `BaselineFile.cs`, `BaselineFilter.cs`, `BaselineCommandHandler.cs` (`ToBaselineEntry` → `BaselineFinding.FromDiagnostic`; path base `RepoPaths.FindRoot(solutionDir) ?? solutionDir`), `AnalysisRunner.cs` (baseline step)
- Test: `tests/OpenVulScan.Integration.Tests/BaselineFormatTests.cs`, `BaselineMatcherTests.cs`; update `BaselineSuppressionTests.cs`, `BaselineCommandTests.cs` (header assertion)

**Interfaces — Produces:**
- `internal sealed record BaselineDocument(int Version, IReadOnlyList<BaselineEntry> Entries)`.
- `BaselineFile`: `const string HeaderV2 = "# OpenVulScan baseline v2"`; `BaselineDocument Parse(string text)` (v2 header → 2; legacy header or header-less → 1; `# OpenVulScan baseline vN` with N > 2 → `FormatException`; a line starting with `<<<<<<<`, `=======` or `>>>>>>>` → `FormatException("baseline contains merge conflict markers")`; entry paths normalised `\` → `/`); `IReadOnlyList<BaselineEntry> RebaseV1(IReadOnlyList<BaselineEntry> entries, string solutionDirectoryRelativeToRepo)`; `string Serialize(IReadOnlyList<BaselineEntry> entries)`; `BaselineDocument Read(string path)` (missing → `(2, [])`); `void Write(string path, IReadOnlyList<BaselineEntry> entries)` (UTF-8 no BOM); `ComputeFingerprint` unchanged.
- `internal sealed record BaselineFinding(string RuleCode, string FilePath, int Line, int Column, string Fingerprint) { static BaselineFinding FromDiagnostic(Diagnostic d, string pathBase); }` — repo-relative `/` path via `RepoPaths.ToRepoRelative` (a path outside the base keeps its full path with `/`), 1-based line/column.
- `internal sealed record BaselineMatchPair(int FindingIndex, BaselineEntry Entry, bool IsOrphanMatch)`; `internal sealed record BaselineMatchResult(IReadOnlyList<int> NewFindings, IReadOnlyList<BaselineMatchPair> Matched, IReadOnlyList<BaselineEntry> StaleEntries)`.
- `internal static class BaselineMatcher { BaselineMatchResult Match(IReadOnlyList<BaselineFinding> findings, IReadOnlyList<BaselineEntry> entries, Func<string, bool> pathExists); }`.
- `BaselineFilter.Apply(IReadOnlyList<Diagnostic> diagnostics, IReadOnlyList<BaselineEntry> entries, string pathBase, Func<string, bool> pathExists) → IReadOnlyList<Diagnostic>` (the ±5 window is gone).

Matcher algorithm (decided here): process findings sorted by (rule, path, line, column) ordinal. Pass 1: candidates = unconsumed entries with equal (rule, path, fingerprint) — path compare Ordinal; consume the one with the smallest `|entry.Line - finding.Line|`, ties → smaller entry line. Pass 2 (orphans), for findings still unmatched: candidates = unconsumed entries with equal (rule, fingerprint) and `!pathExists(entry.FilePath)`; pick by path ordinal, then nearest line; mark `IsOrphanMatch`. Unconsumed entries = stale.

- [ ] **Step 1: Failing tests.** Format: `SerializeWritesV2HeaderOrdinalSortLfWithoutBomOrTimestamp` (entries for `src/a.cs` and `src/B.cs` → `B` row first; bytes start with `#`; no `\r`; no `Generated`); `ParseReadsV1AndRebaseAddsSolutionDirectory` (legacy text, rebase with `app` → `app/src/Test.cs`); `ParseRejectsUnknownVersion` (`v3`); `ParseRejectsConflictMarkers`; `ParseNormalisesBackslashPaths`; `RoundTripPreservesEntries`; `FingerprintIgnoresLineEndingsAndBom` (Review Focus 2: build both trees from **bytes** — CRLF without BOM and LF with BOM — via `SourceText.From(bytes, bytes.Length, Encoding.UTF8)`; flagged line is line 1 → equal fingerprints). Matcher: `MatchSurvivesLineMoveOfAnyDistance` (entry line 10, finding line 250); `DuplicatesMatchAsMultiset` (2 entries, 3 equal findings → 1 new); `NearestLineWins`; `UnconsumedEntriesAreStale`; `OrphanEntryCoversRenamedFile` (entry `src/Old.cs` missing, finding `src/New.cs`, `IsOrphanMatch`); `OrphanNotUsedWhenEntryPathExists`; `SamePathPreferredOverOrphan`; `DifferentFingerprintIsNew`.
- [ ] **Step 2: Update `BaselineSuppressionTests.cs`** to the new API (it calls the two-argument `Apply` at L57, L75, L93, L110, L128, L146, L176, L259): trees get rooted paths (`/r/test.cs`, `/r/src/test.cs`) and `pathBase` `/r`; `pathExists: _ => true` in every test that is not about orphans (so `DifferentFilePathDoesNotSuppress` keeps its meaning); `BackslashPathMatchesForwardSlashPath` becomes an entry written with `\` that matches after `Parse` normalisation; L216 `BaselineFile.Read(...)` → `.Entries`; replace `MovedBy10LinesDoesNotSuppress` with `MovedBy10LinesStillSuppresses`; `BaselineCreateProducesValidBaselineFile` expects the v2 header and no `# Generated:` line. (`EndToEndBaselineSuppressesMovedDiagnostic` keeps calling `CreateAsync` until Task 11.)
- [ ] **Step 3:** RED. **Step 4:** Implement; `AnalysisRunner.RunAsync` reads `BaselinePath` with `Read`, rebases v1 with the solution directory relative to the path base, filters with `File.Exists(RepoPaths.ToFullPath(base, p))`. **Step 5:** GREEN + full suite.
- [ ] **Step 6:** CHANGELOG (`### Changed`: baseline v2 format, multiset matching). Commit `feat(baseline): v2 format and multiset matcher with orphan matching (#ovs-tri.8)`.

### Task 10: `.openvulscan.json` configuration (ovs-tri.9)

**Files:**
- Create: `src/OpenVulScan.Configuration/OpenVulScanConfig.cs`, `OpenVulScanConfigLoader.cs`, `ConfigException.cs`
- Delete: `src/OpenVulScan.Configuration/Placeholder.cs`, `.gitkeep`
- Test: `tests/OpenVulScan.Integration.Tests/OpenVulScanConfigLoaderTests.cs`

**Interfaces — Produces:**
- `public sealed record OpenVulScanConfig(string Solution, string Baseline, IReadOnlyList<string> GateRules, IReadOnlyList<string> Exclude)`.
- `public static class OpenVulScanConfigLoader { const string FileName = ".openvulscan.json"; const string DefaultBaseline = ".openvulscan/baseline.tsv"; static OpenVulScanConfig Parse(string json); }` — throws `ConfigException` (public, three standard ctors).
- JSON shape exactly as spec §6.3 (`solution`, `baseline`, `gate.rules`, `exclude`). `solution` required; `baseline` defaults; `gate`/`exclude` optional (empty lists). Comments and trailing commas allowed; unknown properties rejected; paths normalised `\` → `/`; rooted paths or `..` segments rejected. Empty `gate.rules` is valid here (the gate rejects it).

- [ ] **Step 1: Failing tests** `ParseReadsAllFields` (spec example → `OpenVulScan.slnx`, `.openvulscan/baseline.tsv`, `[V3001,V3022]`, `[tests/Fixtures/**]`), `ParseAppliesDefaultBaseline`, `ParseRejectsMissingSolution`, `ParseRejectsUnknownProperty` (message names the property), `ParseRejectsRootedOrParentPaths`, `ParseAcceptsCommentsAndTrailingCommas`, `ParseNormalizesBackslashes`, `ParseRejectsInvalidJson`.
- [ ] **Step 2:** RED. **Step 3:** Implement with `JsonDocument` (manual walk gives precise errors). **Step 4:** GREEN.
- [ ] **Step 5:** Commit `feat(config): .openvulscan.json loader (#ovs-tri.9)`.

### Task 11: Baseline commands create / update / prune / diff (ovs-tri.10)

**Files:**
- Modify: `src/OpenVulScan.Cli/BaselineCommand.cs`, `BaselineCommandHandler.cs` (becomes `internal static class`; `CreateAsync`/`UpdateAsync`/`DiffAsync` removed)
- Test: rewrite `tests/OpenVulScan.Integration.Tests/BaselineCommandTests.cs` (`[Collection(MsBuildCollection.Name)]`); migrate `BaselineSuppressionTests.EndToEndBaselineSuppressesMovedDiagnostic` (L212) to `ExecuteAsync(new BaselineOptions(BaselineOperation.Create, …))`.

**Interfaces:**
- Consumes: `RepoPaths`, `OpenVulScanConfigLoader`, `RuleSelection`, `AnalysisRunner.RunAsync`, `BaselineMatcher`, `BaselineFile`.
- Produces: `internal enum BaselineOperation { Create, Update, Prune, Diff }`; `internal sealed record BaselineOptions(BaselineOperation Operation, string? Path, string? BaselinePath, IReadOnlyList<string> Rules, IReadOnlyList<string> Tags, string WorkingDirectory)`; `BaselineCommandHandler.ExecuteAsync(BaselineOptions options, TextWriter output, TextWriter error, CancellationToken ct) → Task<int>`. CLI: `baseline create|update|prune|diff [path] [--baseline <file>] [--rules <codes>] [--tags <tags>]`.

Resolution rules: repo root = `RepoPaths.FindRoot(WorkingDirectory)` (fallback: solution dir); config = worktree `.openvulscan.json` if present; solution = `Path` ?? config.Solution (neither → exit 2); baseline = `BaselinePath` ?? config.Baseline ?? default, relative to repo root. Rule set: explicit `--rules/--tags`; else `create` → config gate rules if config else all; `prune`/`diff` → config gate rules if config else rules present in the file; `update` requires `--rules` or `--tags` (else exit 2). Any analysis fail (including V054) → exit 2, file untouched. Semantics: `create` writes entries for all findings of the rule set; `update` appends unmatched findings of the rule set, keeps everything else; `prune` (rule set only) removes stale entries and rewrites only orphan-matched entries to the finding's path/line/column — every other row stays byte-identical (keeps parallel branches mergeable) — never adds; `diff` prints `+ RULE path:line:col` for new findings and `- RULE path:line` for stale entries, exit 1 if any new. Unknown rules/tags → exit 2. All commands analyze the working tree (documented in the fix skill: stage first).

- [ ] **Step 1: Failing tests** (temp dir with a `.git` directory + `.openvulscan.json` + one project; bugs `a == a` → V3001, `x = x;` → V3005): `CreateUsesConfigSolutionBaselineAndGateRules` (gate rules `[V3001]` → `.openvulscan/baseline.tsv` with only V3001, path `src/Test.cs`); `CreateRefusesWhenAnalysisHasFails` (add `new NonExistent.Type()` → exit 2, no file); `UpdateWithoutRulesReturns2`; `UpdateAddsOnlySelectedRulesAndKeepsOthers`; `PruneRemovesFixedEntriesOfAnalyzedRulesOnly` (two V3001 + one V3005 entry, fix one V3001, `prune --rules V3001` → 1 V3001 + V3005 left); `PruneLeavesMatchedRowsUnchanged` (move the remaining bug 5 lines down → its row keeps the old line number); `PruneRewritesOrphanPathAfterRename` (rename file → entry path rewritten, count unchanged); `DiffReportsNewAndStaleAndReturns1`.
- [ ] **Step 2:** RED. **Step 3:** Implement. **Step 4:** GREEN + full suite.
- [ ] **Step 5:** CHANGELOG (`baseline prune`, `--rules/--tags`, config defaults, fail-safety; `create --output` renamed `--baseline`). Commit `feat(baseline): create/update/prune/diff on the shared matcher (#ovs-tri.10)`.

### Task 12: Git access layer (ovs-tri.11)

**Files:**
- Create: `src/OpenVulScan.Cli/Git/ProcessRunner.cs`, `Git/GitRepository.cs`, `Git/GitChange.cs`, `Git/GitException.cs`, `Git/NameStatusParser.cs`, `Git/UnifiedDiffParser.cs`; `tests/OpenVulScan.Integration.Tests/Support/TempGitRepo.cs`
- Test: `tests/OpenVulScan.Integration.Tests/Git/GitParserTests.cs`, `Git/GitRepositoryTests.cs`

**Interfaces — Produces:**
- `internal sealed record ProcessResult(int ExitCode, byte[] Stdout, string Stderr)`; `internal static class ProcessRunner { Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string?>? environment, CancellationToken ct); }` — `ArgumentList` (no shell), stdin closed, stdout bytes + stderr read concurrently, kills the process tree on cancellation.
- `internal sealed class GitException : Exception` — the three standard constructors plus `GitException(string message, string stderr)`; `string Stderr { get; }` (empty for the standard ones).
- `internal sealed record GitChange(char Status, string Path, string? OldPath)` (status letter of `--name-status`; `R`/`C` carry `OldPath`).
- `internal sealed record GitFileLineChanges(string Path, string? OldPath, IReadOnlySet<int> AddedLines, IReadOnlySet<int> RemovedLines)` — 1-based; added in new-side numbering, removed in old-side numbering.
- `NameStatusParser.Parse(byte[] zOutput) → IReadOnlyList<GitChange>`; `UnifiedDiffParser.Parse(string diff) → IReadOnlyList<GitFileLineChanges>` — paths from `--- a/` / `+++ b/` with one trailing `\t` stripped and C-quoted names (`"a/…"`) unquoted; `/dev/null` aware; hunk header `@@ -a[,b] +c[,d] @@` with any trailing text ignored; a file section without `---`/`+++` (pure rename, mode change) yields no entry; `Binary files … differ` or any unparsable file header → `GitException` (fail closed).
- `internal sealed class GitRepository`: `static Task<GitRepository?> OpenAsync(string startDirectory, IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)` (`rev-parse --show-toplevel`; null if not a repo); `string TopLevel` (= `Path.GetFullPath` of the output); `GetStagedChangesAsync` (`diff --cached --name-status -z -M`); `GetUnstagedChangesAsync` (`diff --name-status -z`); `GetUntrackedFilesAsync` (`ls-files --others --exclude-standard -z`); `GetIndexPathsAsync` (`ls-files -z`); `GetTreePathsAsync(string rev)` (`ls-tree -r -z --name-only rev`); `ReadIndexFileAsync(string path)` / `ReadCommitFileAsync(string rev, string path)` (existence via `rev-parse --verify --quiet :path` / `rev:path` — exit 1 → `null`; then `cat-file blob <oid>`); `GetStagedLineChangesAsync` / `GetRangeLineChangesAsync(string from, string to)`; `GetRangeChangesAsync(string from, string to)`; `GetOtherParentRevsAsync` (every line of `MERGE_HEAD`, plus `CHERRY_PICK_HEAD`, plus `REVERT_HEAD` as `<oid>^`; empty if none); `GetHooksDirectoryAsync`. Every `rev-parse --git-path` result is made absolute with `Path.GetFullPath(Path.Combine(TopLevel, output))`. Every git call is `git -c core.quotepath=off …` run in `TopLevel` with the given environment overrides on top of the inherited environment (so `GIT_INDEX_FILE` flows through). Unified diffs always pass `-U0 -M --no-color --no-ext-diff --no-textconv --text --no-relative --ignore-space-change --src-prefix=a/ --dst-prefix=b/` (independent of user `diff.*` config and `-diff` attributes; whitespace-only changes are not line changes — amendment A9). Blob text decoding: UTF-8, BOM stripped. Any other non-zero exit → `GitException`.
- Test helper `internal sealed class TempGitRepo : IDisposable`: `static Task<TempGitRepo> CreateAsync()` (`git init`, `symbolic-ref HEAD refs/heads/master`, local `user.name`/`user.email`, `core.autocrlf=false`, `commit.gpgsign=false`, `core.hooksPath` → **absolute** path of an empty dir inside `.git`); `string Root`; `WriteFile(string rel, string content)` (UTF-8 no BOM); `DeleteFile(string rel)`; `Task<string> GitAsync(params string[] args)` (throws on non-zero); `Task<ProcessResult> GitRawAsync(params string[] args)`; `Task CommitAllAsync(string message)`; `IReadOnlyDictionary<string, string> HashWorkingTree()` (SHA-256 of every file outside `.git`); `Dispose` clears read-only attributes then deletes.

- [ ] **Step 1: Failing tests.** Parsers: `NameStatusParsesRenameDeleteAndModify` (`R100\0old.cs\0new.cs\0M\0a.cs\0D\0b.cs\0`); `DiffParsesAddedAndRemovedLines` (`@@ -3,0 +4,2 @@` → added {4,5}; `@@ -10 +11 @@ ctx` → removed {10}, added {11}; `@@ -7,2 +6,0 @@` → removed {7,8}); `DiffParsesNewAndDeletedFiles`; `ParsersHandleSpacesAndCyrillicPaths` (inputs captured from real git, incl. the trailing TAB and a C-quoted name; Review Focus 1); `BinaryDiffThrows`. Repository (TempGitRepo): `TopLevelIsNormalisedFullPath` (Review Focus 3: equals `Path.GetFullPath(Root)`; on Windows contains no `/`); `StagedChangesListStagedFilesOnly`; `ReadIndexFileReturnsStagedNotWorkingText`; `ReadCommitFileReturnsNullForMissingPathOrRev`; `StagedChangesOnUnbornBranch`; `StagedChangesHonourGitIndexFile` (stage into an alternate index via `GIT_INDEX_FILE`, open with that env override → sees it); `StagedLineChangesForPathWithSpaces` (`src/путь с пробелом/Файл.cs`: path equals the `GetStagedChangesAsync` path; Review Focus 1); `LineChangesIgnoreUserDiffConfigAndAttributes` (local `diff.mnemonicPrefix=true`, `diff.noprefix=true`, `.git/info/attributes` `*.cs -diff` → the added line is still reported); `PureRenameHasNoLineChanges`; `ReindentedLineIsNotAdded`; `OtherParentsDuringConflictedMergeCherryPickAndRevert` (three sub-cases); `HooksDirectoryIsAbsoluteFromSubdirectory`.
- [ ] **Step 2:** RED. **Step 3:** Implement. **Step 4:** GREEN.
- [ ] **Step 5:** Commit `feat(gate): git access layer (#ovs-tri.11)`.

### Task 13: Silencing scanner and policy checker (ovs-tri.12)

**Files:**
- Create: `src/OpenVulScan.Cli/Gate/SilencingScanner.cs`, `Gate/PolicyChecker.cs`, `Gate/PolicyInputBuilder.cs`, `Gate/GateFileKinds.cs`
- Test: `tests/OpenVulScan.Integration.Tests/Gate/SilencingScannerTests.cs`, `Gate/PolicyCheckerTests.cs`

**Interfaces — Produces:**
- `internal enum SilencingKind { OvsDirective, OvsEnableBlock, OvsDisableBlock, SuppressMessage, AutoGeneratedMarker, CompileExclusion, SolutionProjectEntry }`; `internal sealed record SilencingMarker(SilencingKind Kind, int Line, int EndLine, string Text, string BlockKey)` (1-based span; `Text` = whitespace-collapsed trimmed source line, or the normalised project path for `SolutionProjectEntry`; `BlockKey` = rule list sorted/joined for block directives, else `""`).
- `internal static class SilencingScanner { IReadOnlyList<SilencingMarker> Scan(string path, string text); }`:
  - `.cs` — parse with `CSharpSyntaxTree.ParseText`. (1) Comment trivia (single-, multi-line, doc): the body after delimiters (`//`, `///`, `/*`, `/**`, leading `*`) and whitespace **starts with** `ovs` + optional whitespace + `:` (OrdinalIgnoreCase; any command or malformed) → `OvsDirective`, or `OvsDisableBlock`/`OvsEnableBlock` for those two commands; body starting with `<auto-generated` / `<autogenerated` → `AutoGeneratedMarker`. (2) `DisabledTextTrivia` (code under inactive `#if`, which the analysis may compile with other symbols): per line, `^\s*(//+|/\*+)\s*ovs\s*:` → directive kinds as above; `^\s*//+\s*<auto-?generated` → `AutoGeneratedMarker`; `SuppressMessage(Attribute)?\s*\(\s*("OpenVulScan"|[^"\s)])` (IgnoreCase) → `SuppressMessage`. (3) Every `AttributeSyntax` whose last name identifier is `SuppressMessage` or `SuppressMessageAttribute` and whose first argument is the string literal `OpenVulScan` (OrdinalIgnoreCase) **or is not a string literal** → `SuppressMessage`. String literals are never inspected.
  - Project/MSBuild files (`*.csproj *.props *.targets`) — `XDocument.Parse(text, LoadOptions.SetLineInfo)`, any namespace: a `Compile` element with a `Remove` or `Exclude` attribute, and any `DefaultItemExcludes`, `EnableDefaultCompileItems` or `EnableDefaultItems` element → `CompileExclusion` spanning the element's start to end line. Unparsable XML → per line `<Compile\b[^>]*\b(Remove|Exclude)\s*=` or those element names (OrdinalIgnoreCase).
  - `.slnx` → every `Project` element at any depth (inside `<Folder>` too), `Path` attribute; `.sln` → `Project("{…}") = "…", "<path>.csproj"` lines → `SolutionProjectEntry` (path `\` → `/`). Anything else → empty.
- `GateFileKinds`: `bool IsCSharp(string path)`; `bool IsProjectOrBuildFile(string path)` (`*.csproj *.sln *.slnx *.props *.targets`, file name `global.json`); `bool IsEvaluationFile(string fileName)` (`Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `global.json`, `NuGet.config`, OrdinalIgnoreCase); `const string ConfigPath = ".openvulscan.json"`, `ToolManifestPath = ".config/dotnet-tools.json"`, `ToolManifestKey = "openvulscan.cli"`; `IReadOnlyList<string> ProtectedFiles` = config, `global.json`, tool manifest; `bool IsGateRelevant(string path, string baselinePath)` = C# ∨ project/build ∨ protected ∨ baseline.
- `internal enum PolicyViolationKind { SuppressionAdded, EnableBlockRemoved, SilencingRouteAdded, ProtectedFileChanged, BaselineGrew }`; `internal sealed record PolicyViolation(PolicyViolationKind Kind, string Path, int? Line, string Detail)`.
- `internal sealed record PolicyFileInput(GitChange Change, string? OldText, string? NewText, IReadOnlySet<int> AddedLines, IReadOnlySet<int> RemovedLines, IReadOnlyList<string?> OtherParentTexts)` (`OtherParentTexts.Count` = number of other parents; `null` = absent there); `internal sealed record PolicyInput(IReadOnlyList<PolicyFileInput> Files, string BaselinePath, IReadOnlySet<string> NewSidePaths)`.
- `internal static class PolicyChecker { IReadOnlyList<PolicyViolation> Check(PolicyInput input); }`.
- `internal static class PolicyInputBuilder { Task<PolicyInput> BuildStagedAsync(GitRepository repo, string baselinePath, IReadOnlyList<string> exclude, CancellationToken ct); Task<PolicyInput> BuildRangeAsync(GitRepository repo, string from, string to, string baselinePath, IReadOnlyList<string> exclude, CancellationToken ct); }` — a change is included when its `Path` or `OldPath` is gate-relevant and its new path matches no `exclude` glob (amendment A8). Staged: old = `HEAD:oldPath`, new = index, other parents = `GetOtherParentRevsAsync` `rev:path`, `NewSidePaths` = index paths. Range: old = `from`, new = `to`, no other parents, `NewSidePaths` = `GetTreePathsAsync(to)`.

Check rules (decided here). "Brought by another parent" = `OtherParentTexts.Count > 0` and the condition holds for some other parent's text.
- **SuppressionAdded:** a new-side marker of kind `OvsDirective/OvsDisableBlock/OvsEnableBlock/SuppressMessage` with any line of `[Line, EndLine]` in `AddedLines`, unless brought by another parent (that parent's text has a marker with equal (Kind, Text)).
- **EnableBlockRemoved** (amendment A4): pair the old text's block markers exactly as `InlineSuppressionParser` (L47-61) pairs them; an old-side `OvsEnableBlock` on a removed line whose paired `OvsDisableBlock` line is not also removed is a violation — unless the file is deleted, the enable-block closes nothing, or the removal was brought by another parent (that parent's text has no `OvsEnableBlock` with equal Text).
- **SilencingRouteAdded:** an added `AutoGeneratedMarker` or `CompileExclusion` (any span line added), same other-parent exemption; a removed `SolutionProjectEntry` whose project path (resolved against the solution's directory, repo-relative) is still in `NewSidePaths`, unless brought by another parent.
- **ProtectedFileChanged:** for `.openvulscan.json` and `global.json` — any change whose `Path` or `OldPath` is the file, unless `NewText` equals that file's text in some other parent. For the tool manifest — only when the `tools["openvulscan.cli"]` object (key OrdinalIgnoreCase; compared as canonical JSON) differs between old and new, incl. presence; unparsable new manifest → violation; same other-parent exemption. `Detail` ends with the restore command the human (or agent) may run: `git restore --source=HEAD --staged --worktree -- <path>` when the path exists at HEAD, else `git rm --cached -- <path>`.
- **BaselineGrew:** multiset of (rule, fingerprint) in the new baseline minus, per pair, the maximum multiplicity over the old baseline and every other parent's baseline; one violation per surplus pair (`Detail` = `"V3080 ABCD1234"` + the restore command). Missing file = empty multiset.

- [ ] **Step 1: Failing tests.** Scanner: `DetectsEachDirectiveForm` (four commands, with and without codes, trailing comment); `DetectsMalformedDirectives` (`// ovs:disable V3080 reason`, `// ovs:disable=V3080`, `// OVS:disable`, `/* ovs:disable */`, `/// ovs: disable`); `DocCommentMentioningDirectiveIsNotMarker` (`/// Parses ovs: directives.`, `// see <auto-generated> handling`); `IgnoresDirectivesInsideStringLiterals` (regular, verbatim and raw strings); `DirectiveInsideIfDebugIsDetected`; `SuppressMessageInsideIfIsDetected`; `AutoGeneratedHeaderInsideIfIsDetected`; `DetectsSuppressMessageForms` (short, `…Attribute`, `System.Diagnostics.CodeAnalysis.` and `global::` qualified); `IgnoresSuppressMessageOfOtherCategory`; `FlagsSuppressMessageWithNonLiteralCategory`; `MultiLineCompileRemoveIsDetected` (`<Compile\n  Remove="A.cs" />` → span 1..2); `ContentExcludeIsNotMarker` (`<None Include="a" Exclude="b" />`); `DefaultItemExcludesIsDetected`; `SlnxNestedProjectEntriesAreMarkers`. Checker: `AddedSuppressionIsViolation`; `MovedSuppressionIsViolation` (removed line 3, added line 10); `UnchangedSuppressionIsNotViolation`; `RemovingSuppressionIsAllowed`; `RemovedEnableBlockIsViolation` (no other parents); `RemovingWholeDisableEnablePairIsAllowed`; `RemovingEnableAndNextDisableIsViolation` (disable@1, enable@5, disable@10, enable@15; remove 5 and 10); `MergeLinePresentInOtherParentIsNotAdded`; `MergeEnableBlockRemovedOnOtherBranchIsAllowed`; `ProtectedFileChangeIsViolation` (config and `global.json`; modify, delete, rename-away; `Detail` carries the restore command); `AddingOtherToolToManifestIsAllowed`; `ChangingOvsPinIsViolation`; `ProtectedFileBroughtByOtherParentIsAllowed`; `BaselinePathRewriteIsAllowed`; `BaselineNewPairIsViolation`; `BaselineShrinkIsAllowed`; `BaselineGrowthBroughtByOtherParentIsAllowed`; `AddedAutoGeneratedMarkerIsViolation`; `AddedCompileRemoveIsViolation`; `RemovedSolutionProjectEntryIsViolation`; `DeletedProjectRemovedFromSolutionIsAllowed`. Builder (TempGitRepo): `StagedInputMarksMovedSuppression` (commit a file with a suppression at line 3, move it to line 10, stage → `SuppressionAdded`); `ReindentedSuppressionIsNotViolation` (convert the file to a file-scoped namespace); `ExcludedPathIsIgnored`.
- [ ] **Step 2:** RED. **Step 3:** Implement. **Step 4:** GREEN.
- [ ] **Step 5:** Commit `feat(gate): silencing scanner and commit policy checks (#ovs-tri.12)`.

### Task 14: Document overlay in ProjectLoader (ovs-tri.13)

**Files:**
- Modify: `src/OpenVulScan.Frontend/ProjectLoader.cs`, `src/OpenVulScan.Cli/AnalysisRunner.cs` (pass `request.Overlay`, drop the Task 7 `NotSupportedException`)
- Test: `tests/OpenVulScan.Integration.Tests/ProjectLoaderOverlayTests.cs`

**Interfaces — Produces:**
- `ProjectLoader.LoadSolutionAsync(string path, IReadOnlyDictionary<string, string?>? overlay, CancellationToken ct)` and `LoadProjectAsync(string path, IReadOnlyDictionary<string, string?>? overlay, CancellationToken ct)`; existing `(path, ct)` overloads forward `null`.
- `internal static Solution ApplyOverlay(Solution solution, IReadOnlyDictionary<string, string?> overlay)` — keys are full paths in any separator form; documents are matched by `Path.GetFullPath(document.FilePath)` vs `Path.GetFullPath(key)` (OrdinalIgnoreCase on Windows; one lookup table per call). A matched document gets `WithDocumentText(SourceText.From(text, Encoding.UTF8))`, or `RemoveDocument` when the value is null. A non-null text with no document is added **only when the file is missing on disk** (an unstaged deletion or rename), to every C# project instance whose directory is the deepest ancestor of the file (multi-targeting → several). A key whose file exists on disk but has no document is ignored (the project excludes it, e.g. `<Compile Remove>`). Null with no document → ignored.
- Applied right after `OpenSolutionAsync` (before the per-project loop) and, for a project, on `project.Solution` followed by `GetProject(project.Id)`. If the compile_commands fallback is taken while `overlay` is non-null → `ProjectLoadException("Document overlay is not supported by the compile_commands.json fallback")`.

- [ ] **Step 1: Failing tests.** In-memory (`AdhocWorkspace`, no MSBuild; temp files on disk where existence matters): `OverlayReplacesDocumentText`, `OverlayRemovesDocumentWhenNull`, `OverlayAddsFileMissingOnDiskToContainingProject`, `OverlayDoesNotAddFileExcludedByCompileRemove` (file exists on disk, no document → ignored), `OverlayIgnoresRemovalOfUnknownFile`, `OverlayMatchesForwardSlashKeys` (Review Focus 3: key `C:/r/P/A.cs` or `/r/P/A.cs` form vs document `C:\r\P\A.cs`; lower-case drive on Windows). MSBuild (collection): `LoadProjectAppliesOverlayBeforeCompilation` (disk file has `a == a`; overlay replaces with clean text → `RunAsync` with `Overlay` reports no V3001; disk file unchanged).
- [ ] **Step 2:** RED. **Step 3:** Implement. **Step 4:** GREEN + full suite.
- [ ] **Step 5:** Commit `feat(frontend): in-memory document overlay for analysis (#ovs-tri.13)`.

### Task 15: Index snapshot (ovs-tri.14)

**Files:**
- Create: `src/OpenVulScan.Cli/Gate/IndexSnapshot.cs`
- Test: `tests/OpenVulScan.Integration.Tests/Gate/IndexSnapshotTests.cs`

**Interfaces — Produces:**
- `internal sealed record IndexSnapshot(IReadOnlyList<GitChange> StagedChanges, IReadOnlyDictionary<string, string?> Overlay, IReadOnlyList<string> UnstagedProjectFiles, IReadOnlySet<string> IndexPaths)`; `internal static class IndexSnapshotBuilder { Task<IndexSnapshot> BuildAsync(GitRepository repo, CancellationToken ct); }` — overlay keys are full paths (`Path.GetFullPath(Path.Combine(TopLevel, rel))`, comparer `RepoPaths.PathComparer`) of `.cs` files only: unstaged changes → index text (`ReadIndexFileAsync`) or null when absent from the index; untracked → null. `UnstagedProjectFiles` (repo-relative) = tracked project/build files (`IsProjectOrBuildFile`) with unstaged changes, plus untracked files whose name `IsEvaluationFile` (they change how tracked projects evaluate); other untracked project files are ignored (not referenced by the committed solution). Gitignored files are untouched.

- [ ] **Step 1: Failing tests** (TempGitRepo): `PartiallyStagedFileOverlaysIndexText`; `UntrackedCsFileIsRemoved`; `UnstagedDeletionOverlaysIndexText`; `UnstagedCsprojChangeIsReported`; `UntrackedDirectoryBuildPropsIsReported`; `UntrackedScratchProjectIsIgnored`; `GitignoredFileIsNotTouched`; `SnapshotHonoursGitIndexFile` (Review Focus 5); `AutocrlfWorkingTreeIsNotReportedAsUnstaged` (`core.autocrlf=true`, file committed with LF, working copy CRLF → no overlay entry; Review Focus 2).
- [ ] **Step 2:** RED. **Step 3:** Implement. **Step 4:** GREEN.
- [ ] **Step 5:** Commit `feat(gate): index snapshot (#ovs-tri.14)`.

### Task 16: Gate report model and formatters (ovs-tri.15)

**Files:**
- Create: `src/OpenVulScan.Cli/Gate/GateReport.cs`, `Gate/GateTextFormatter.cs`, `Gate/GateJsonWriter.cs`
- Test: `tests/OpenVulScan.Integration.Tests/Gate/GateFormatterTests.cs`

**Interfaces — Produces:**
- `internal enum GateExitCode { Pass = 0, Blocked = 1, DidNotRun = 2, PolicyViolation = 3 }`.
- `internal sealed record GateFinding(string RuleId, string Title, string Message, string Path, int Line, int Column, int EndLine, int EndColumn, string Snippet, string Fingerprint, bool InChangedFile)`.
- `internal sealed record GateCompileError(string Id, string Message, string? Path, int? Line, int? Column, bool Blocking, bool HasUnstagedChanges)`.
- `internal sealed record GateReport` with init properties: `GateExitCode ExitCode`, `string Status` (`passed | fast-path | not-adopted | blocked | did-not-run | policy-violation`), `string? Notice` (for did-not-run: the reason), `string? Remedy` (a fix for the human), `string? Solution`, `IReadOnlyList<string> GateRules`, `int BaselineEntries`, `int BaselinedCount`, `IReadOnlyList<GateFinding> NewFindings`, `IReadOnlyList<GateCompileError> CompileErrors`, `IReadOnlyList<PolicyViolation> PolicyViolations`, `IReadOnlyList<string> Fails`, `int StaleBaselineEntries`, `IReadOnlyList<string> NotAnalyzedFiles`, `IReadOnlyList<PolicyViolation> PolicyChangesForReview` (lists default to empty).
- `internal static class GateExitCodes { GateExitCode Decide(bool policyViolations, bool didNotRun, bool blocking); }` — precedence 3 > 2 > 1 > 0.
- `internal static class GateTextFormatter { string Format(GateReport report, int maxItems = 50); }`; `internal static class GateJsonWriter { Task WriteAsync(GateReport report, Stream stream, CancellationToken ct); }` — camelCase; fields `status, exitCode, notice, remedy, solution, gateRules, baselineEntries, baselinedCount, newFindings[] (+inChangedFile), compileErrors[] (+blocking, hasUnstagedChanges), policyViolations[] {kind (kebab-case), path, line, detail}, fails[], staleBaselineEntries, notAnalyzedFiles[], policyChangesForReview[]`.

Text layout (spec §6.3 "Output"):
- Blocked: header `✗ OpenVulScan gate: commit blocked — {n} new issue(s) (vetted rules: {r}, baseline: {b} entries)`; blocking compile errors first under `  Compile errors this commit causes:` (`{path}:{line}:{col} {id} {message}`, suffix ` (this file has unstaged changes; the gate checks the staged version)` when `HasUnstagedChanges`); then findings in changed files: per finding `  {RuleId} {Title padded to 48} {path}:{line}:{column}`, next line message (8-space indent), next line `        > {snippet}`; then findings with `InChangedFile = false` under `  In files this commit does not change (may predate it):` in the same format; then the spec's three-line `Policy:` paragraph verbatim.
- Pass: `✓ OpenVulScan gate: passed (vetted rules: {r}, baseline: {b} entries)`; fast path: `✓ OpenVulScan gate: no C# or project changes staged — skipped`; not adopted: `OpenVulScan gate: not adopted on this branch (no .openvulscan.json) — skipped`.
- Did not run: `✗ OpenVulScan gate: analysis did not run — {Notice}` + (when set) `Fix for the human: {Remedy}` + `Do not bypass the hook and do not change the environment (restore, SDK, tool versions). Leave the change uncommitted and tell the human.`
- Policy violation: `✗ OpenVulScan gate: policy violation — {n} change(s) silence the analyzer or touch gate configuration` + one line per violation (`{kind} {path}:{line} {detail}`) + `Revert these changes. Only a human adds suppressions or baseline entries, or changes .openvulscan.json, the ovs tool pin or global.json.` + `If you cannot revert them (the change is needed), do not bypass the hook: leave the change uncommitted and tell the human.` (findings, if any, follow).
- Info lines (any status that analyzed): stale `ℹ {n} baseline entr(y|ies) for gate rules no longer reproduce — run 'dotnet ovs baseline prune'`; not analyzed `ℹ {n} changed C# file(s) belong to no project in {solution} and were not analyzed: {paths}`.
- Lists longer than `maxItems` end with `  … and {k} more (use --format json for the full list)`. Policy changes for review (range mode): section `Policy changes for review ({n}):` + one line each.

- [ ] **Step 1: Failing tests.** `DecideAppliesPrecedence` (all 8 boolean combinations); `TextBlockedFollowsSpecLayout` (2 findings → header, rule/title/location line, message, `> snippet`, the `Policy:` paragraph); `TextListsBlockingCompileErrorsFirst` (with the unstaged suffix); `TextSeparatesFindingsOutsideChangedFiles`; `TextCapsLongLists` (60 findings → 50 + `… and 10 more`); `TextDidNotRunShowsReasonFixForHumanAndStopProtocol`; `TextPolicyViolationListsEachViolationAndFallback`; `TextShowsNotAnalyzedNotice`; `JsonContainsSpecFields` (parse, assert each property name); `JsonPathsUseForwardSlashes`.
- [ ] **Step 2:** RED. **Step 3:** Implement. **Step 4:** GREEN.
- [ ] **Step 5:** Commit `feat(gate): report model, text and JSON output (#ovs-tri.15)`.

### Task 17: GateRunner and the `ovs gate` command (ovs-tri.16)

**Files:**
- Create: `src/OpenVulScan.Cli/Gate/GateRunner.cs`, `Gate/GateCommand.cs`; `tests/OpenVulScan.Integration.Tests/Support/GateSolutionFixture.cs`, `Support/LightGateRepo.cs`
- Modify: `src/OpenVulScan.Cli/Program.cs` (register `GateCommand`)
- Test: `tests/OpenVulScan.Integration.Tests/Gate/GateCommitFlowTests.cs`, `Gate/GateEnvironmentTests.cs`, `Gate/GateRetryTests.cs`

**Interfaces:**
- Consumes: everything from Tasks 6–16.
- Produces: `internal sealed record GateOptions(string StartDirectory, bool Worktree, string? PolicyRange, IReadOnlyDictionary<string, string?>? GitEnvironment = null, TimeSpan? Deadline = null, string? RunningToolVersion = null, bool ChangeCurrentDirectory = false)` (`Deadline` null → 9 minutes; `RunningToolVersion` null → this assembly's informational version without a `+…` suffix); `internal static class GateRunner { Task<GateReport> RunAsync(GateOptions options, CancellationToken ct); Task<GateReport> RunAsync(GateOptions options, Func<AnalysisRequest, CancellationToken, Task<AnalysisResult>> analyze, CancellationToken ct); }` (the second overload is the test seam; the first passes `AnalysisRunner.RunAsync`). CLI: `ovs gate [--format text|json] [--output <file>] [--worktree] [--policy-range <from>..<to>]`; text → stderr always, JSON → stdout or `--output`; exit = `(int)report.ExitCode`. `GateCommand` passes `ChangeCurrentDirectory: true` (the runner then sets the current directory to `TopLevel` right before the first analysis, so `global.json` governs MSBuildLocator; tests never set it) and wraps the run in a catch-all: any exception except `OperationCanceledException` for the caller's token → did-not-run report, `Notice` = `internal error: {type}: {message}`, exit 2 (`#pragma warning disable CA1031` with justification, as in `AnalyzeCommandHandler`). Before analysis it prints `OpenVulScan gate: analyzing {solution} for {n} staged file(s)…` to stderr.
- Test fixtures: `GateSolutionFixture.CreateAsync(IReadOnlyList<string>? gateRules = null) → Task<TempGitRepo>` (null → `["V3001"]`) — writes `App.slnx` (`Lib/Lib.csproj`, `App/App.csproj` → `ProjectReference ../Lib/Lib.csproj`), `Lib/Calc.cs` = class `Calc` with `Legacy(int a)` containing `if (a == a) { }` at line 10 and a clean `Add(int x, int y)`, `App/Program.cs` clean, `.gitignore` (`bin/`, `obj/`), `.openvulscan.json` (`solution: App.slnx`, given gate rules), runs `dotnet restore App.slnx` (via `ProcessRunner`), creates the baseline via `BaselineCommandHandler` (exactly 1 entry), commits everything. New-bug tests add `if (b == b) { }` in a new method. `LightGateRepo.CreateAsync()` (no MSBuild, no restore) — TempGitRepo with `.openvulscan.json` (`gate.rules: [V3001]`), `App.slnx`, `App/App.csproj`, `App/A.cs`, committed, then a staged edit of `App/A.cs`; a "clean" fake result is `new AnalysisResult([], [], RuleRegistryFactory.CreateFromBaseDirectory(), [], AnalyzedFilePaths: {full path of App/A.cs})`.

Runner algorithm (index mode; spec §6.3 steps 1–8 with the amendments). The whole run sits under a token linked to `ct` with `CancelAfter(Deadline)`; its expiry → did-not-run `Notice` "the gate exceeded its {m}-minute limit". Any exception thrown by the steps below other than the caller's cancellation is caught by the runner itself and becomes did-not-run with the message (so in-process callers get the same contract as the CLI).
1. `GitRepository.OpenAsync(StartDirectory, GitEnvironment)`; not a repo → did-not-run `Notice` "not a git repository".
2. Config: index `.openvulscan.json` text; absent from the index but present at HEAD → exit 3 (`ProtectedFileChanged`, "config deleted") without analysis; absent from both → `not-adopted`, exit 0. Parse it now. `ConfigException` → if the config is among the staged changes, run steps 3–4 with `DefaultBaseline` and no excludes and return exit 3 with the parse error in `Notice`; otherwise did-not-run with the parse error as `Notice`.
3. Staged changes; none gate-relevant (`IsGateRelevant(Path or OldPath, config.Baseline)`) → `fast-path`, exit 0.
4. `PolicyInputBuilder.BuildStagedAsync(repo, config.Baseline, config.Exclude)` + `PolicyChecker.Check` → violations (kept; analysis continues).
5. `gate.rules` empty → did-not-run "gate.rules is empty"; unknown codes → did-not-run "unknown gate rule(s): …".
6. Tool pin (amendment A6): read `.config/dotnet-tools.json` from the index (fallback HEAD); if it has an `openvulscan.cli` entry whose `version` differs (OrdinalIgnoreCase) from `RunningToolVersion` → did-not-run "running ovs {x} but the repository pins {y}", `Remedy` "run 'dotnet tool restore' and make sure .config/dotnet-tools.json has no unstaged edits". No manifest or no entry → skip.
7. `IndexSnapshotBuilder.BuildAsync`; `UnstagedProjectFiles` non-empty → did-not-run "project files have unstaged changes: {paths} — stage them if they are part of this change; otherwise tell the human".
8. Analyze: `AnalysisRequest { RuleCodes = gate rules, Overlay = snapshot overlay, UnsuppressibleLines }` (amendment A3: per staged C# policy file input — every line of `NewText` for status A/C, else `AddedLines`). A fail or exception message containing `NETSDK1004` or `project.assets.json` → did-not-run "project(s) are not restored", `Remedy` "run 'dotnet restore'", no retry (amendment A1). Any other exception (except cancellation) or any fail with code `V051`/`V052`/`V054` → retry once; second failure → did-not-run "the solution failed to load twice: {first message}" with all messages in `Fails`. Fails with code `V053` are ignored (compile errors cover them). `AnalyzedFilePaths` empty → did-not-run "no C# documents were loaded from {solution}".
9. Compile errors (amendment A5): `HasUnstagedChanges` = full path ∈ snapshot overlay keys. An error in a staged A/M/R/C/T new path → `Blocking`. Errors in other files: if the commit stages any project/build file → all `Blocking`; else analyze again with `RuleCodes = []` (compile only) and a HEAD overlay = snapshot overlay plus, per staged change, M/T → HEAD text, A/C → null, D → HEAD text, R → HEAD text at `OldPath` and null at `Path`; an error whose (path, id, message) also occurs at HEAD is pre-existing, else `Blocking`. Any `Blocking` → blocking (exit ≥ 1); only pre-existing errors → did-not-run "compile errors that also exist at HEAD (pre-existing breakage or an environment problem)".
10. Baseline from the index (`ReadIndexFileAsync(config.Baseline)`; absent → no entries; `FormatException` → did-not-run "baseline file is invalid: {message}"), v1 rebased, entries filtered to gate rules, matched with `pathExists` = index path set; then `config.Exclude` globs on new findings (relative to `TopLevel`); `InChangedFile` = path ∈ staged new paths; `StaleBaselineEntries` = unconsumed gate-rule entries. `NotAnalyzedFiles` (amendment A7) = staged A/M/R/C `.cs` new paths not in `AnalyzedFilePaths` and matching no `exclude` glob.
11. `GateExitCodes.Decide`.

Worktree mode (CI): config/baseline/manifest from disk; no staged changes, no fast path, no policy check, no overlay, no unsuppressible lines, `pathExists = File.Exists`, every compile error `Blocking`, `InChangedFile = true`, `NotAnalyzedFiles` empty. With `--policy-range a..b` → `PolicyInputBuilder.BuildRangeAsync` + `Check` into `PolicyChangesForReview`; a failure there (e.g. a range base gone after a force push) becomes `Notice` "policy range unavailable: …" and never affects the exit code.

- [ ] **Step 1: Failing tests.** `GateCommitFlowTests` (MsBuild collection; each test asserts `HashWorkingTree()` and `git diff --cached --name-status` unchanged by the run): `CleanChangePasses`; `NewFindingBlocks` (exit 1, one finding `V3001`, title `Identical sub-expressions`, path `Lib/Calc.cs`, snippet contains `b == b`, `InChangedFile`); `LegacyFindingMovedTwelveLinesPasses`; `RenameKeepsLegacyFindingBaselined` (git mv, exit 0; commit; next unrelated C# change → exit 0); `GateRunFromSubdirectoryUsesTopLevel` (StartDirectory = `Lib/`; Review Focus 5). `GateEnvironmentTests` (MsBuild collection, same identity assertions): `NoConfigOnBranchPassesWithNotice` (`not-adopted`); `DocsOnlyCommitTakesFastPath` (`README.md` → `fast-path`, analyze delegate never called); `UnrestoredProjectReturns2WithRestoreRemedy` (delete `Lib/obj/project.assets.json`; no retry); `RealLoadFailureReturns2` (staged `Lib.csproj` gains `<Target Name="Boom" BeforeTargets="CoreCompile"><Error Text="boom" /></Target>` → V052 → exit 2 after one retry); `UnstagedCsprojChangeReturns2`; `MissingProjectInSolutionReturns2`; `UnknownGateRuleReturns2`; `EmptyGateRulesReturns2`; `PinnedVersionMismatchReturns2` (manifest pins `9.9.9`, `RunningToolVersion` `0.1.0`); `InvalidStagedConfigReturns3`. `GateRetryTests` (`LightGateRepo`, fake `analyze` delegate, **not** in the MsBuild collection): `LoadFailureIsRetriedOnce` (throws `ProjectLoadException` once, then clean → exit 0, delegate called twice); `TwoLoadFailuresReturn2`; `V052FailTriggersRetry`; `UnexpectedExceptionIsRetriedThenReturns2` (`InvalidOperationException` twice); `AssetsFileMessageReturns2WithoutRetry`; `GitFailureReturns2` (`GitEnvironment` sets `GIT_INDEX_FILE` to a file of garbage bytes); `DeadlineExceededReturns2` (delegate awaits `Task.Delay(Timeout.Infinite, ct)`, `Deadline` 200 ms); `PolicyRangeFailureIsANotice` (worktree mode, `--policy-range deadbeef..HEAD` → exit from analysis, `Notice` set).
- [ ] **Step 2:** RED. **Step 3:** Implement runner and command; register in `Program.cs`. **Step 4:** GREEN + full suite.
- [ ] **Step 5:** Manual check: copy the `GateSolutionFixture` layout to a scratch dir (config, restored, committed), stage a clean edit to `Lib/Calc.cs`, and from `<scratch>/Lib` run `dotnet run --project E:/Work/OpenVulScan/src/OpenVulScan.Cli -c Release -- gate` → stderr shows the progress line and `✓ OpenVulScan gate: passed …`, exit 0.
- [ ] **Step 6:** CHANGELOG bullet (`ovs gate`). Commit `feat(gate): ovs gate command (#ovs-tri.16)`.

### Task 18: Gate scenarios — staging, policy, compile errors, merges, coverage, range report (ovs-tri.17)

**Files:** Test: `tests/OpenVulScan.Integration.Tests/Gate/GateStagingTests.cs`, `Gate/GatePolicyTests.cs`, `Gate/GateCompileErrorTests.cs`, `Gate/GateMergeTests.cs`, `Gate/GatePolicyRangeTests.cs`. Modify gate code only where a scenario exposes a defect.

Every scenario asserts at the end that `HashWorkingTree()` and `git diff --cached --name-status` are unchanged by the gate run.

- [ ] **Step 1: Write the scenarios** (MsBuild collection, fixture from Task 17; "human" commits use `--no-verify`). Staging: `BugOnlyInUnstagedLinesPasses`; `BugInStagedLinesBlocksEvenIfFixedOnDisk`; `UntrackedFileWithBugIsIgnored`; `StagedDeletionPasses`. Policy: `AddedSuppressionReturns3` (kind `SuppressionAdded`); `MovedSuppressionReturns3`; `EnableBlockMergeTrickReturns3` (human blocks at 1–5 and 10–15 in `Calc.cs`; agent removes lines 5 and 10); `ReindentedHumanSuppressionPasses` (file-scoped namespace conversion); `NewMethodInsideHumanSuppressedClassBlocks` (class-level `[SuppressMessage("OpenVulScan", "V3001")]` by the human; agent adds a method with `b == b` → exit 1, not suppressed); `NewCodeInsideHumanDisableBlockBlocks`; `MultiLineCompileRemoveReturns3`; `RemovedProjectFromSolutionReturns3`; `BaselineGrowthReturns3`; `ConfigChangeReturns3`; `ConfigDeletionReturns3`; `FindingAndViolationReportBothAndReturn3`; `ConfigAddedOnUnbornBranchIsPolicyViolation`. Compile errors: `CompileErrorInChangedFileReturns1`; `SignatureChangeBreakingUntouchedCallerReturns1` (change `Calc.Add` to take three parameters; `App/Program.cs` untouched → blocking error in `App/Program.cs`); `UnstagedCallerFixIsFlagged` (fix the caller on disk but leave it unstaged → exit 1, error carries `HasUnstagedChanges`); `CompileErrorOnlyInUntouchedFileReturns2` (broken file committed earlier, unrelated clean change staged). Merge: `ConflictedMergeBringingHumanSuppressionIsNotViolation` (branch `feature` adds a suppression; `master` edits the same lines; merge conflicts; resolve keeping both; `git add`; gate → no `PolicyViolations`); `ConflictedMergeBringingPinBumpAndRebaselineIsNotViolation` (branch bumps the manifest pin and the baseline; conflict elsewhere; `RunningToolVersion` set to the bumped version); `ConflictedCherryPickOfHumanSuppressionIsNotViolation`. Coverage: `ChangedFileOutsideSolutionIsReportedAsNotAnalyzed` (`Tools/X.cs` with no project → exit 0, `NotAnalyzedFiles` lists it). Range: `PolicyRangeReportsAddedSuppressionWithoutFailing` (`--worktree --policy-range A..B` where B adds a suppression → one `PolicyChangesForReview`, exit 0).
- [ ] **Step 2:** Run `dotnet test tests/OpenVulScan.Integration.Tests -c Release --filter "FullyQualifiedName~OpenVulScan.Tests.Gate"`; fix defects in the owning code (TDD on the failing scenario) until GREEN; full suite green.
- [ ] **Step 3:** Commit `test(gate): end-to-end gate scenarios (#ovs-tri.17)` (plus `fix(gate): …` commits for defects found).

### Task 19: ADR-005, spec amendments and gate documentation (ovs-tri.18)

**Files:** Create `docs/adr/005-agent-commit-gate.md`; modify `docs/superpowers/specs/2026-12-08-agent-commit-gate-design.md` (append `## Amendments (2026-12-09 plan)` with A1–A9), `README.md`, `CLAUDE.md` (commands section: `baseline create|update|prune|diff`, `gate`), `CHANGELOG.md`.

- [ ] **Step 1:** ADR-005 in the ADR-004 header format (Status Accepted, Date, Deciders, References → spec + this plan): Context (agents commit straight to master; FP noise; bypasses), Decision (never suppress; vetted allow-list; index analysis with overlay; baseline v2 + orphan matching; exit-code contract and precedence; remedies are for the human; pinned published tool; amendments A1–A9), Consequences (latency; human-only operations via `--no-verify` skip the findings check too; accepted risks: the gate analyses the default (Debug) configuration, so code active only in other configurations is not gated; a locally packed package with the pinned version number would be trusted — CI with a fresh cache is the backstop; files outside the solution are only listed, not analyzed; user-defined git aliases that skip hooks are not detected).
- [ ] **Step 2:** README: section `## Commit gate` — what it does, `.openvulscan.json` example, exit codes, setup `dotnet tool restore && dotnet ovs hook install` (and `dotnet tool restore` again after cloning or a pin bump), adoption order (commit config + baseline + pin first — that commit is exit 3 under the gate — then `hook install`, or commit with `--no-verify`), one-liners for Husky.Net (task running `dotnet ovs gate`), lefthook (`pre-commit: commands: ovs: run: dotnet ovs gate`) and pre-commit (`repo: local`, `entry: dotnet ovs gate`, `language: system`, `pass_filenames: false`) — each preceded by the config check the hook script uses; human-only operations (§6.7); tool-version bump procedure (pin + `baseline update` in one commit); agents should run `git commit` with a 10-minute tool timeout.
- [ ] **Step 3:** Commit `docs: ADR-005 agent commit gate, spec amendments, README and CLAUDE.md usage (#ovs-tri.18)`.

---

## Phase C — Tool, hook and guard commands (spec §6.4, §6.5)

### Task 20: Package `ovs` as a dotnet tool (ovs-tri.19)

**Files:** Create `LICENSE` (Apache-2.0 canonical text from https://www.apache.org/licenses/LICENSE-2.0.txt), `eng/smoke-tool.sh`; modify `Directory.Build.props` (`<IsPackable>false</IsPackable>`), `src/OpenVulScan.Cli/OpenVulScan.Cli.csproj`, `.github/workflows/build.yml` (smoke job).

- [ ] **Step 1:** Re-check the PackageId: `curl -s -o /dev/null -w "%{http_code}" https://api.nuget.org/v3-flatcontainer/openvulscan.cli/index.json` → `404` means still free → `OpenVulScan.Cli`. If taken, stop and ask the human (the id is baked into `GateFileKinds.ToolManifestKey`).
- [ ] **Step 2:** Cli csproj: `IsPackable=true`, `PackAsTool=true`, `ToolCommandName=ovs`, `RollForward=Major`, `PackageId=OpenVulScan.Cli`, `Version=0.1.0-dev`, `IncludeSourceRevisionInInformationalVersion=false` (so `--version` prints exactly the package version), `Authors=OpenVulScan contributors`, `Description`, `PackageTags` (`sast;roslyn;static-analysis;csharp`), `PackageLicenseExpression=Apache-2.0`, `PackageReadmeFile=README.md` with `<None Include="..\..\README.md" Pack="true" PackagePath="\" />`, `RepositoryUrl` = `git remote get-url origin` (https form), `RepositoryType=git`.
- [ ] **Step 3:** `eng/smoke-tool.sh [version]` (POSIX sh, `set -eu`): `rm -rf artifacts/pkg artifacts/tool artifacts/smoke-nuget`; `VERSION=${1:-0.0.0-smoke.$(date +%s)}`; pack the Cli into `artifacts/pkg` with `-p:Version=$VERSION`; `unzip -l` the nupkg must list every `OpenVulScan.Rules.*.dll` built from `src/` and a `BuildHost-netcore/` entry; `NUGET_PACKAGES=$PWD/artifacts/smoke-nuget dotnet tool install OpenVulScan.Cli --tool-path artifacts/tool --add-source artifacts/pkg --version "$VERSION"`; assert `[ "$(artifacts/tool/ovs --version)" = "$VERSION" ]`; `ovs rules list --format json` contains `"V3001"` and `"V3080"` and as many codes as there are `[Rule(` attributes under `src/OpenVulScan.Rules.*`; `ovs analyze src/OpenVulScan.Configuration/OpenVulScan.Configuration.csproj --format text` exits 0 (exercises the BuildHost folders inside the package).
- [ ] **Step 4:** Run `sh eng/smoke-tool.sh` locally (Git Bash) twice → exit 0 both times. `dotnet pack OpenVulScan.slnx` produces only the Cli package.
- [ ] **Step 5:** build.yml: job `tool-smoke` (ubuntu-latest, same setup/cache steps as `build`) running `sh eng/smoke-tool.sh`.
- [ ] **Step 6:** CHANGELOG bullet. Commit `build: package the CLI as the 'ovs' dotnet tool; add LICENSE (#ovs-tri.19)`.

### Task 21: `ovs hook install` / `uninstall` (ovs-tri.20)

**Files:** Create `src/OpenVulScan.Cli/Hook/HookInstaller.cs`, `Hook/HookCommand.cs`; modify `Program.cs`. Test: `tests/OpenVulScan.Integration.Tests/Hook/HookInstallerTests.cs`.

**Interfaces — Produces:** `internal sealed record HookResult(int ExitCode, string Message)`; `internal static class HookInstaller { const string Marker = "# openvulscan-gate-hook v1"; string BuildScript(); Task<HookResult> InstallAsync(GitRepository repo, CancellationToken ct); Task<HookResult> UninstallAsync(GitRepository repo, CancellationToken ct); }`; CLI `ovs hook install|uninstall` (exit = `HookResult.ExitCode`, message to stdout, errors to stderr).

Script (written with `\n` line endings, UTF-8 no BOM, executable bit on Unix via `File.SetUnixFileMode`):
```sh
#!/bin/sh
# openvulscan-gate-hook v1 — installed by 'dotnet ovs hook install'. Do not edit or bypass.
git cat-file -e :.openvulscan.json 2>/dev/null || git cat-file -e HEAD:.openvulscan.json 2>/dev/null || exit 0
if ! dotnet ovs --version >/dev/null 2>&1; then
  echo "✗ OpenVulScan gate: analysis did not run — the ovs tool is not available." >&2
  echo "Fix for the human: run 'dotnet tool restore'. Do not bypass the hook; leave the change uncommitted and tell the human." >&2
  exit 2
fi
exec dotnet ovs gate
```
Behaviour: target = `GetHooksDirectoryAsync()/pre-commit` (respects `core.hooksPath`, linked worktrees). Missing or ours (contains `Marker`) → write, exit 0 (idempotent). Foreign file → leave untouched, exit 1, message explains how to chain (`dotnet ovs gate` as the last line of the existing hook, after the same config check). Uninstall: ours → delete, exit 0; foreign/missing → exit 1/0 with message.

- [ ] **Step 1: Failing tests** (TempGitRepo): `InstallWritesScriptWithMarker` (content equals `BuildScript()`, no `\r`; Unix: user-executable); `InstallIsIdempotent`; `InstallRefusesForeignHook`; `InstallRespectsCoreHooksPath` (absolute custom dir); `InstallFromLinkedWorktreeWritesSharedHook` (`git worktree add`; Review Focus 4); `UninstallRemovesOnlyOwnHook`; `HookAllowsCommitWithoutConfig` (install, real `git commit` → succeeds); `HookBlocksCommitWhenToolIsMissing` (stage `.openvulscan.json`, no tool manifest → `git commit` fails, stderr contains `dotnet tool restore`, no new commit). Git for Windows ships `sh`, so these run on the whole CI matrix.
- [ ] **Step 2:** RED. **Step 3:** Implement. **Step 4:** GREEN.
- [ ] **Step 5:** CHANGELOG bullet. Commit `feat(cli): ovs hook install/uninstall (#ovs-tri.20)`.

### Task 22: Guard — shell command rules (ovs-tri.21)

**Files:** Create `src/OpenVulScan.Cli/Guard/ShellTokenizer.cs`, `Guard/ShellCommandGuard.cs`, `Guard/GuardedPaths.cs`, `Guard/GuardModels.cs`. Test: `tests/OpenVulScan.Integration.Tests/Guard/ShellCommandGuardTests.cs`.

**Interfaces — Produces:**
- `internal sealed record GuardDecision(string Reason)` (deny; `null` = allow).
- `internal sealed record GuardContext(string RepoRoot, string Cwd, string BaselinePath, string HooksDirectory)` (full paths except `BaselinePath`, repo-relative from config or default).
- `internal static class GuardedPaths { string? Resolve(string token, string cwd); bool IsGuarded(string fullPath, GuardContext context); }` — `Resolve` strips quotes, treats `\` as `/`, resolves against `cwd`, `Path.GetFullPath`; `IsGuarded` (compare with `RepoPaths.PathComparer`): equals a protected file or the baseline under `RepoRoot`, or lies under `HooksDirectory`, a `.git/hooks/` or `.husky/` segment, or ends with `/hooks/pre-commit`; a glob token is guarded when its directory part is a guarded directory or its pattern matches a protected file or the baseline.
- `internal static class ShellTokenizer { IReadOnlyList<IReadOnlyList<string>> SplitCommands(string commandLine); }` — splits on `;`, `&&`, `||`, `|`, `&`, newlines outside quotes; handles `'…'`, `"…"`, backslash escapes; emits `>`/`>>` (also glued, e.g. `>file`) as separate tokens; recursively expands the string argument of `sh|bash|zsh -c`, `pwsh|powershell -c|-Command`, `cmd /c`.
- `internal static class ShellCommandGuard { GuardDecision? Evaluate(string commandLine, GuardContext context); }` — tracks `cd <dir>` / `Set-Location <dir>` within one command line to update the cwd for later simple commands.

Deny rules (per simple command, after leading `VAR=value` assignments):
- **Hook bypass.** For `git`, skip global options (`-C <dir>`, `-c <k=v>`, `--config-env=…`, `--git-dir[=]…`, `--work-tree[=]…`, `--namespace[=]…`, `--no-pager`, `-P`, `-p`, `--paginate`, `--bare`, `--literal-pathspecs`) to find the subcommand. `commit`, `merge`, `am`: any token that is a prefix of `--no-verify` at least as long as `--no-ve`. `commit`: a short-flag cluster (`-x…`, not `--`) containing `n` before any value-taking letter (`m F c C t`). Any `-c`/`--config-env` naming `core.hookspath` or `alias.*`. `git config` (not read-only: `--get`, `--get-all`, `--get-regexp`, `--list`, `-l`, `get`, `list`) with an argument `core.hookspath` or starting `alias.` (OrdinalIgnoreCase).
- **Environment tricks.** Any assignment (`NAME=…` prefix, `export NAME=`, `set NAME=`, `setx NAME`, `$env:NAME =`) to `HUSKY*` or `GIT_CONFIG_*` / `GIT_CONFIG_PARAMETERS`.
- **Gate commands.** `hook uninstall` or `baseline create|update` in a command whose first token is `ovs`, `dotnet` (incl. `dotnet ovs …` and `dotnet run … -- …`), or a path ending in `OpenVulScan.Cli`, `OpenVulScan.Cli.exe` or `OpenVulScan.Cli.dll`. `dotnet tool install|update|uninstall` naming `OpenVulScan.Cli` (OrdinalIgnoreCase).
- **Writes to guarded paths** (`GuardedPaths.IsGuarded`): first token ∈ {`rm`,`mv`,`cp`,`tee`,`chmod`,`chown`,`truncate`,`ln`,`del`,`erase`,`ren`,`Remove-Item`,`Move-Item`,`Copy-Item`,`Set-Content`,`Add-Content`,`Clear-Content`,`Out-File`,`New-Item`} naming the path; `sed`/`perl` with `-i…`; a redirection target; `git rm` (without `--cached`), `git mv`; `git checkout <tree-ish> -- <path>` and `git restore --source=<rev>|-s <rev>` with a rev other than `HEAD`. **Allowed** (they return the file to HEAD or the index, which the exit-3 message asks for): `git restore [--staged] [--worktree] [--source=HEAD] [--] <path>`, `git checkout [HEAD] -- <path>`, `git reset [HEAD] [--] <path>`, `git rm --cached -- <path>`.
- Reasons restate the policy (spec §6.5) and point to the human.

- [ ] **Step 1: Failing test** `DecisionTable`: one `[Fact]` iterating a table of (command, cwd, expected allow/deny). Deny: `git commit --no-verify -m x`; `git commit --no-veri -m x`; `git commit -n -m x`; `git commit -anm x`; `git -C . commit -n -m x`; `git -c core.hooksPath=/dev/null commit -m x`; `git -c alias.c="commit --no-verify" c -m x`; `git config alias.ci "commit --no-verify"`; `git config core.hooksPath x`; `git config --unset core.hooksPath`; `GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=core.hooksPath GIT_CONFIG_VALUE_0=/x git commit -m x`; `HUSKY=0 git commit -m x`; `export HUSKY=0`; `$env:HUSKY = 0`; `bash -c "git commit --no-verify -m x"`; `rm .git/hooks/pre-commit`; `chmod -x .git/hooks/pre-commit`; `echo > .git/hooks/pre-commit`; `dotnet ovs hook uninstall`; `ovs baseline create`; `dotnet ovs baseline update --rules V3080`; `dotnet run --project src/OpenVulScan.Cli -- baseline create`; `dotnet tool update OpenVulScan.Cli --version 9.9.9`; `sed -i 's/a/b/' .openvulscan.json`; `echo x >> .openvulscan/baseline.tsv`; `rm .openvulscan/baseline.tsv`; `rm .openvulscan/*`; `rm ./.openvulscan.json`; `cd src && rm ../global.json`; `git rm .openvulscan.json`; `git checkout feature -- .openvulscan.json`; `Remove-Item .config/dotnet-tools.json`; `Set-Content global.json '{}'`. Allow: `git commit -m "fix: handle -n flag"`; `git commit -am x`; `git log -n 5`; `git status && git diff`; `git config --get core.hooksPath`; `grep -rn hooksPath docs/`; `dotnet ovs baseline prune --rules V3080`; `dotnet ovs baseline diff`; `dotnet ovs gate`; `dotnet tool restore`; `dotnet tool install dotnet-ef`; `cat .openvulscan.json`; `git add .openvulscan/baseline.tsv`; `git restore --staged --worktree .openvulscan/baseline.tsv`; `git checkout HEAD -- .openvulscan.json`; `git rm --cached -- global.json`; `dotnet test`.
- [ ] **Step 2:** RED. **Step 3:** Implement. **Step 4:** GREEN.
- [ ] **Step 5:** Commit `feat(guard): shell command rules for the Claude Code guard (#ovs-tri.21)`.

### Task 23: Guard — edit rules and `ovs guard claude-code` (ovs-tri.22)

**Files:** Create `src/OpenVulScan.Cli/Guard/EditGuard.cs`, `Guard/ClaudeCodeGuard.cs`, `Guard/GuardCommand.cs`; modify `Program.cs`, `eng/smoke-tool.sh`. Test: `tests/OpenVulScan.Integration.Tests/Guard/EditGuardTests.cs`, `Guard/ClaudeCodeGuardTests.cs`.

**Interfaces — Produces:**
- `internal static class EditGuard { GuardDecision? Evaluate(string toolName, JsonElement toolInput, GuardContext context, Func<string, string?> readFile); }` — tools `Edit` (`file_path`, `old_string`, `new_string`, `replace_all`), `MultiEdit` (`file_path`, `edits[]` applied in order), `Write` (`file_path`, `content`), `NotebookEdit` (allow; not C#). Path resolved with `GuardedPaths.Resolve(file_path, context.Cwd)`. Deny any change to a guarded path (`GuardedPaths.IsGuarded`; coarser than the gate for the tool manifest — tools are added with `dotnet tool install`). For `.cs`/project/solution files: before = current file text (missing → empty), after = before with the edit(s) applied (an `old_string` not found → allow; the tool will fail anyway); deny if the multiset of (Kind, Text) of `SilencingScanner` markers of kinds `OvsDirective/OvsDisableBlock/OvsEnableBlock/SuppressMessage/AutoGeneratedMarker/CompileExclusion` grows, if `SolutionProjectEntry` markers shrink while the project file still exists, or if `OvsEnableBlock` markers shrink by more than `OvsDisableBlock` markers per `BlockKey` (a coarse pre-check; the gate's pairing rule A4 is authoritative).
- `internal static class ClaudeCodeGuard { Task<GuardDecision?> EvaluateAsync(string hookInputJson, Func<string, string?> readFile, CancellationToken ct); string FormatDeny(GuardDecision decision); }` — reads `tool_name`, `tool_input`, `cwd`; `GitRepository.OpenAsync(cwd)` → `TopLevel`, `GetHooksDirectoryAsync()`; no repo or no `.openvulscan.json` in the working tree → allow; baseline path from that config (parse failure → default); `Bash`/`PowerShell` → `ShellCommandGuard` on `tool_input.command`; edit tools → `EditGuard`; other tools → allow; unparsable input → deny ("guard could not read the tool call"). `FormatDeny` → `{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"…"}}`.
- CLI `ovs guard claude-code`: reads stdin as UTF-8, writes the deny JSON (or nothing) to stdout as UTF-8 without BOM, exit 0.

- [ ] **Step 1: Failing tests.** EditGuard table: deny — Edit adding `// ovs:disable-next-line V3080`; Edit adding `#if DEBUG\n// ovs:disable V3080\n#endif`; Write of a new `.cs` containing `[SuppressMessage("OpenVulScan", "V3080")]`; Edit removing only `// ovs:enable-block`; Edit adding `// <auto-generated/>`; Edit adding `<Compile Remove="x.cs" />` to a `.csproj`; Edit removing a `<Project Path=…>` from a `.slnx` whose project still exists; any Edit of `.openvulscan.json`, `.config/dotnet-tools.json`, `global.json`, `.openvulscan/baseline.tsv`; MultiEdit whose second edit adds a directive; `WindowsPathCaseAndSeparatorsMatch` rows (`e:\repo\.openvulscan.json` and `E:/repo/.openvulscan.json` with `RepoRoot` `E:\repo`; Review Focus 3); `WriteToHookOutsideRepoRootIsDenied` (`HooksDirectory` = `E:\main\.git\hooks`, `RepoRoot` = `E:\main\.claude\worktrees\w`; Review Focus 4). Allow — plain code Edit; Edit removing a whole disable/enable pair; Edit moving code that contains an unchanged string literal `"// ovs:disable"`; Edit adding `/// Parses ovs: directives.`; NotebookEdit. ClaudeCodeGuard: `NoConfigAllowsEverything`; `BashDenyProducesHookJson` (exact JSON shape); `MalformedInputIsDenied`; `UnknownToolIsAllowed`.
- [ ] **Step 2:** RED. **Step 3:** Implement. Extend `eng/smoke-tool.sh`: `ovs --help` lists `gate`, `hook` and `guard`. **Step 4:** GREEN; `sh eng/smoke-tool.sh` → exit 0.
- [ ] **Step 5:** Commit `feat(guard): edit rules and 'ovs guard claude-code' (#ovs-tri.22)`.

---

## Phase D — Release and adoption (spec §6.4, §6.5)

### Task 24: Release workflow → checkpoint H2 (ovs-tri.23)

**Files:** Create `.github/workflows/release.yml`.

- [ ] **Step 1:** Workflow: `on: push: tags: ['v*']`; `permissions: contents: read`; one ubuntu job: checkout, setup-dotnet `10.0.x`, restore, build Release, test, `VERSION="${GITHUB_REF_NAME#v}"`, `sh eng/smoke-tool.sh "$VERSION"`, `dotnet nuget push "artifacts/pkg/*.nupkg" --api-key "${{ secrets.NUGET_API_KEY }}" --source https://api.nuget.org/v3/index.json --skip-duplicate`.
- [ ] **Step 2:** Validate syntax (`actionlint` if installed, else `gh workflow view` after push). Commit `ci: release workflow publishing ovs to nuget.org on v* tags (#ovs-tri.23)`; push.
- [ ] **Step 3: CHECKPOINT H2.** Ask the human to (a) create a nuget.org API key scoped to push `OpenVulScan.Cli`, (b) add it as repository secret `NUGET_API_KEY`, (c) confirm the first release `v0.1.0-preview.1` (which contains `gate`, `hook` and `guard`). Wait for explicit confirmation.
- [ ] **Step 4:** After confirmation only: `git tag v0.1.0-preview.1 && git push origin v0.1.0-preview.1`; watch with `gh run watch`; verify `https://api.nuget.org/v3-flatcontainer/openvulscan.cli/index.json` lists `0.1.0-preview.1` (indexing can take up to an hour).
- **Amendment (2026-12-09, release review):** nuget.org API keys created after 2026-08-17 expire within 30 days, so the workflow uses Trusted Publishing instead of a stored `NUGET_API_KEY`, and is split into a credential-free `build` job (build, test, smoke, upload the nupkg) and a `publish` job in the GitHub environment `nuget` (required reviewer, `id-token: write`, `NuGet/login@v1`). H2 therefore asks the human to (a) check that the package ID `OpenVulScan.Cli` is free on nuget.org, (b) add a Trusted Publishing policy (this repository, workflow `release.yml`, environment `nuget`), (c) create the `nuget` environment with themselves as required reviewer and the environment secret `NUGET_USER` (nuget.org profile name), (d) approve merging the workflow into master and the tag. Sources: `docs/refs.md`.

### Task 25: Dogfood the gate on OpenVulScan (ovs-tri.24) — needs H1 and H2

**Files:** Create `.config/dotnet-tools.json`, `.openvulscan.json`, `.openvulscan/baseline.tsv`; modify `CLAUDE.md`, `README.md`, `docs/quality/gate-vetting-2026-12.md` (timings).

- [ ] **Step 1:** `dotnet new tool-manifest` then `dotnet tool install OpenVulScan.Cli --version 0.1.0-preview.1` (pins the published tool).
- [ ] **Step 2:** `.openvulscan.json`: `{"solution": "OpenVulScan.slnx", "baseline": ".openvulscan/baseline.tsv", "gate": {"rules": [<H1-approved codes>]}, "exclude": [<H1-approved excludes>]}`.
- [ ] **Step 3:** `dotnet restore && dotnet ovs baseline create` → baseline for the gate rules; `dotnet ovs gate --worktree` → exit 0.
- [ ] **Step 4:** CLAUDE.md: new section `## OpenVulScan commit gate` — the hook runs `dotnet ovs gate` on every commit (run `git commit` with a 600000 ms Bash timeout); exit codes and what to do: 1 → fix the code (findings under "may predate it" are still yours to fix or report); 3 → revert the listed changes (the printed restore commands are allowed), and if that is impossible follow §6.8; 2 → stop: do not run the printed fix yourself, report it to the human. Never add `// ovs:` comments, `[SuppressMessage("OpenVulScan", …)]`, baseline entries or config/pin/`global.json` changes; never bypass the hook (`--no-verify`, `-n`, `core.hooksPath`, aliases, env tricks). Legacy (baselined) findings are not yours to fix during unrelated work — only when the human explicitly asks, via `/openvulscan:fix`, one family per commit. Suspected false positive or an unfixable finding → §6.8: leave the change uncommitted, file a bd issue with the gate output and a minimal repro, tell the human, continue only unrelated work. In `## Session Completion` add the exception: "Exception: a change the OpenVulScan gate refuses (exit 2, unresolvable exit 3, or a suspected analyzer false positive) is NOT pushed and NOT bypassed — record it per the commit-gate section and report it in the hand-off." README dev setup: `dotnet tool restore && dotnet ovs hook install`.
- [ ] **Step 5:** Commit the adoption (hook not installed yet, so no gate): `chore: adopt the OpenVulScan commit gate (#ovs-tri.24)`. Then `dotnet ovs hook install` and verify: a docs-only commit prints the fast-path line within ~2 s; a scratch C# change with a bug for a gated rule is blocked with exit 1 — time it, and time `dotnet ovs analyze OpenVulScan.slnx --rules <gate rules>` on the same machine; discard the scratch change. Record both timings in the vetting report (commit `docs(quality): gate latency on OpenVulScan (#ovs-tri.24)` — it takes the fast path). Gate slower than analyze + 10 s, or a docs-only commit slower than 2 s → file a bead.
- [ ] **Step 6:** Push.

### Task 26: Plugin package, marketplace and the `fix` skill (ovs-tri.25) — needs Task 25

**Files:** Create `integrations/claude-code/openvulscan/.claude-plugin/plugin.json`, `integrations/claude-code/openvulscan/hooks/hooks.json`, `integrations/claude-code/openvulscan/skills/fix/SKILL.md`, `.claude-plugin/marketplace.json`; modify `.claude/settings.json`, `README.md`.

Schema facts (Claude Code docs, checked 2026-12-09: hooks.md, plugins/manifest-reference.md, plugins/marketplace-reference.md, plugins/install.md, skills.md): `hooks.json` needs the top-level `"hooks"` wrapper; command hooks take `type`, `command`, `timeout` (seconds), `onFailure` (`"block"` needs Claude Code ≥ 2.1.295); a deny is JSON on stdout with exit 0, exit 2 + stderr also blocks; any other non-zero exit is non-blocking unless `onFailure: "block"`; on Windows the default hook shell is Git Bash; `marketplace.json` requires `name`, `owner.name`, `plugins[].name`, `plugins[].source` (relative sources start with `./`); the marketplace entry name must equal `plugin.json` `name`; relative `path` in settings `extraKnownMarketplaces` is undocumented → use a `github` source; committed `enabledPlugins` does not install the plugin — each developer runs `claude plugin install openvulscan@openvulscan --scope project` once. `MultiEdit` and `NotebookEdit` inputs are not in the hooks reference — keep them in the matcher (harmless), the guard tolerates missing fields. Re-check these pages before writing the files.

- [ ] **Step 1:** `plugin.json`: `name: "openvulscan"`, `description`, `version` (e.g. `0.1.0`), `author: {"name": "OpenVulScan contributors"}`, `license: "Apache-2.0"`.
- [ ] **Step 2:** `hooks.json`: `{"hooks": {"PreToolUse": [...]}}` with two entries, matchers `Bash|PowerShell` and `Edit|Write|MultiEdit|NotebookEdit`, each one `command` hook with `timeout: 30` and `onFailure: "block"`; command: `[ -f "$CLAUDE_PROJECT_DIR/.openvulscan.json" ] || exit 0; cd "$CLAUDE_PROJECT_DIR" && DOTNET_NOLOGO=1 dotnet ovs guard claude-code || { echo "OpenVulScan guard could not run (is the ovs tool restored?). Stop and ask the human to run 'dotnet tool restore' in a terminal; do not work around the guard." >&2; exit 2; }`. (Fails closed by design — spec §6.5 and decision 5: the human restores the tool.)
- [ ] **Step 3:** `skills/fix/SKILL.md`: frontmatter `name: fix`, `description` that limits model invocation to explicit human requests to fix existing OpenVulScan findings (a class, several, or all), `argument-hint: "<class | codes | all>"`. Body = spec §6.5 steps 1–5: map `$ARGUMENTS` to codes via `dotnet ovs rules list --format json` (titles + tags) and show codes + finding counts before editing; `dotnet ovs analyze <solution> --rules … --format json`; fix rule by rule (family by family) re-running until clean; stage the fixes, then `dotnet ovs baseline prune --rules …` (prune analyzes the working tree, so unstaged leftovers would make the gate report pruned findings as new); commit through the gate (600000 ms Bash timeout), one commit per family; never suppress, never edit the baseline by hand; a finding that cannot be fixed by a correct code change → stop, report it with a minimal repro (ready to become an OpenVulScan snapshot test), continue with others only if the human agrees.
- [ ] **Step 4:** `.claude-plugin/marketplace.json`: `name: "openvulscan"`, `owner: {"name": "OpenVulScan contributors"}`, `plugins: [{"name": "openvulscan", "source": "./integrations/claude-code/openvulscan", "description": …}]`. `.claude/settings.json` (keep the existing `bd prime` hooks): `extraKnownMarketplaces.openvulscan.source = {"source": "github", "repo": "<owner>/<repo>"}` (from `git remote get-url origin`) and `enabledPlugins: {"openvulscan@openvulscan": true}`.
- [ ] **Step 5:** `claude plugin validate integrations/claude-code/openvulscan` and `claude plugin validate .` → `Validation passed` (warnings acceptable only for optional fields). Manual smoke in a Claude Code session in this repo after `claude plugin marketplace add ./` + `claude plugin install openvulscan@openvulscan --scope project`: ask for `git commit --no-verify -m test` → denied with the policy reason; `git status` → allowed; `/openvulscan:fix <class>` lists codes and counts.
- [ ] **Step 6:** README: "Claude Code plugin" subsection (minimum Claude Code 2.1.295, install commands, what is blocked, `/openvulscan:fix`, "if every command is denied with 'guard could not run', run `dotnet tool restore` in a terminal"). CHANGELOG bullet. Commit `feat(integrations): Claude Code guard plugin and fix skill (#ovs-tri.25)`.

---

## Phase E — CI backstop (spec §6.6)

### Task 27: Gate job in CI (ovs-tri.26) — needs Task 25 (H1 and H2)

**Files:** Modify `.github/workflows/build.yml`.

- [ ] **Step 1:** New job `gate` (matrix ubuntu/windows/macos — the same baseline must reproduce on every OS; `fail-fast: false`), checkout with `fetch-depth: 0`, setup-dotnet `10.0.x`, NuGet cache, `dotnet tool restore`, `dotnet restore`, then a `shell: bash` step (GitHub runs it with `-eo pipefail`, so capture the code explicitly):
  ```sh
  RANGE_ARG=""
  # ubuntu only; push: BEFORE=${{ github.event.before }}, skipped when all zeros or unreachable (force push)
  # pull_request: BASE=$(git merge-base "${{ github.event.pull_request.base.sha }}" "${{ github.event.pull_request.head.sha }}")
  #               RANGE_ARG="--policy-range $BASE..${{ github.event.pull_request.head.sha }}"
  # push with git cat-file -e "$BEFORE^{commit}": RANGE_ARG="--policy-range $BEFORE..${{ github.sha }}", else echo "policy range unavailable (force push)" >> "$GITHUB_STEP_SUMMARY"
  code=0; dotnet ovs gate --worktree $RANGE_ARG 2> gate.txt || code=$?
  { echo '```'; cat gate.txt; echo '```'; } >> "$GITHUB_STEP_SUMMARY"
  exit $code
  ```
- [ ] **Step 2:** Commit `ci: run the commit gate as a CI backstop (#ovs-tri.26)` (fast path locally — no C# changes).
- [ ] **Step 3:** Push; `gh run watch` → the gate job is green on all three OSes and the ubuntu summary shows the gate output (and the policy section when the range has changes).

---

## Close-out

- [ ] `bd close` every finished bead; file follow-ups (latency: analyze only changed projects + dependents; MCP/other-agent guards are non-goals). `bd export --all -o .beads/issues.jsonl`, commit, `git pull --rebase && git push`, `git status` shows up to date.
