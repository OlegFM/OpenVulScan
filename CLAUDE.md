# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

<!-- BEGIN BEADS INTEGRATION v:1 profile:minimal hash:ca08a54f -->
## Beads Issue Tracker

This project uses **bd (beads)** for issue tracking. Run `bd prime` to see full workflow context and commands.

### Quick Reference

```bash
bd ready              # Find available work
bd show <id>          # View issue details
bd update <id> --claim  # Claim work
bd close <id>         # Complete work
```

### Rules

- Use `bd` for ALL task tracking — do NOT use TodoWrite, TaskCreate, or markdown TODO lists
- Run `bd prime` for detailed command reference and session close protocol
- Use `bd remember` for persistent knowledge — do NOT use MEMORY.md files

## Session Completion

**When ending a work session**, you MUST complete ALL steps below. Work is NOT complete until `git push` succeeds.

**MANDATORY WORKFLOW:**

1. **File issues for remaining work** - Create issues for anything that needs follow-up
2. **Run quality gates** (if code changed) - Tests, linters, builds
3. **Update issue status** - Close finished work, update in-progress items
4. **PUSH TO REMOTE** - This is MANDATORY:
   ```bash
   git pull --rebase
   bd dolt push
   git push
   git status  # MUST show "up to date with origin"
   ```
5. **Clean up** - Clear stashes, prune remote branches
6. **Verify** - All changes committed AND pushed
7. **Hand off** - Provide context for next session

**CRITICAL RULES:**
- Work is NOT complete until `git push` succeeds
- NEVER stop before pushing - that leaves work stranded locally
- NEVER say "ready to push when you are" - YOU must push
- If push fails, resolve and retry until it succeeds
- Exception: a change the OpenVulScan gate refuses (exit 2, unresolvable exit 3, or a suspected analyzer false positive) is NOT pushed and NOT bypassed — record it per the commit-gate section and report it in the hand-off.
<!-- END BEADS INTEGRATION -->

## OpenVulScan commit gate

This repository gates its own commits (ADR-005). The `pre-commit` hook runs `dotnet ovs gate` (the tool pinned in `.config/dotnet-tools.json`) on every commit, so run `git commit` with a 600000 ms Bash timeout. Exit codes and what to do:

- **0** — passed. Commits without C# changes take the fast path.
- **1** — new findings: fix the code and commit again. Findings listed under "may predate it" are still yours to fix or report.
- **3** — policy violation: revert the listed changes (the printed restore commands are allowed). If that is impossible, follow "Refused change" below.
- **2** — the analysis did not run: stop. Do not run the printed fix yourself; report it to the human.

Never add `// ovs:` comments, `[SuppressMessage("OpenVulScan", …)]`, baseline entries, or changes to `.openvulscan.json`, the tool pin or `global.json`. Never bypass the hook (`--no-verify`, `-n`, `core.hooksPath`, aliases, environment tricks).

Legacy (baselined) findings are not yours to fix during unrelated work — only when the human explicitly asks, via `/openvulscan:fix`, one rule family per commit.

**Refused change** (a suspected analyzer false positive, a finding you cannot fix with a correct code change, or an exit 3 you cannot resolve): leave the change uncommitted, file a bd issue with the gate output and a minimal repro, tell the human, and continue only with unrelated work.

## Project Overview

OpenVulScan is an open-source SAST (static application security testing) tool for C# on .NET 10, aiming for ~70–80% functional parity with PVS-Studio's 275 C# rules. Currently in early phases (R&D → MVP → intra-procedural DFA → inter-procedural → taint).

Detection categories: null-dereference, dead code, identical sub-expressions, always-true/false conditions, taint flows (SQLi, XSS, path traversal), Unity/performance, etc. Rule codes mirror PVS-Studio's `V3xxx` numbering.

Solution file is `OpenVulScan.slnx` (XML solution format), not `.sln`.

## Build & Test

```powershell
# Restore + build (matches CI)
dotnet restore
dotnet build --configuration Release --no-restore

# Run all tests
dotnet test --configuration Release --no-build

# Run a single test project
dotnet test tests/OpenVulScan.Rules.Tests/OpenVulScan.Rules.Tests.csproj

# Run a single test by name filter
dotnet test --filter "FullyQualifiedName~V3001Tests"

# Run the CLI against a solution / project
dotnet run --project src/OpenVulScan.Cli -- analyze path/to/MyApp.slnx
dotnet run --project src/OpenVulScan.Cli -- analyze path/to/MyApp.slnx --pretty   # grouped report for the terminal (not with --format)
dotnet run --project src/OpenVulScan.Cli -- analyze path/to/MyApp.slnx --dependency-audit off|report|required   # vulnerable NuGet packages from project.assets.json (default report; required: incomplete check = V055)
dotnet run --project src/OpenVulScan.Cli -- analyze path/to/MyApp.csproj --format sarif --output result.sarif
dotnet run --project src/OpenVulScan.Cli -- rules list
dotnet run --project src/OpenVulScan.Cli -- baseline create OpenVulScan.slnx
dotnet run --project src/OpenVulScan.Cli -- baseline update|prune|diff   # update/prune/diff the baseline (see --rules, --tags, --baseline)

# Commit gate (pre-commit check of the staged changes; exit 0 pass, 1 new findings, 2 analysis did not run, 3 policy violation)
dotnet run --project src/OpenVulScan.Cli -- gate [--format text|json] [--output <file>] [--worktree] [--policy-range <from>..<to>]
dotnet run --project src/OpenVulScan.Cli -- hook install|uninstall   # git pre-commit hook that runs the gate
dotnet run --project src/OpenVulScan.Cli -- guard claude-code                # Claude Code PreToolUse hook: tool call JSON on stdin, deny JSON on stdout
```

The gate is described in `docs/adr/005-agent-commit-gate.md`. Gate refusals (exit 2 or 3) are for the human: never bypass them with `--no-verify` and never add suppressions or baseline entries to get a commit through.

CI matrix: Windows / Linux / macOS on `.NET 10.x` (see `.github/workflows/build.yml`). Tests emit `.trx` artifacts.

### Snapshot tests (Verify)

Rule tests under `tests/OpenVulScan.Rules.Tests/` use [Verify](https://github.com/VerifyTests/Verify) for snapshot assertions via `SnapshotTestHarness.RunRuleSnapshotAsync(ruleCode, testCase, source)`. When a rule's output changes intentionally, accept the new snapshot by renaming the generated `*.received.txt` to `*.verified.txt` (or use a Verify diff tool). Snapshots live next to the test files and are committed.

## Architecture

### Pipeline

```
ProjectLoader (MSBuildWorkspace + MSBuildLocator)
  → LoadedProject(s) with Roslyn Compilation
  → RuleScheduler.AnalyzeAsync(compilation)
      → AstRuleDispatcher / SymbolRuleDispatcher / DataFlow worklist
  → SuppressionFilter (inline `// ovs:disable|disable-next-line|disable-block|enable-block [V1,V2]` (bare directive = all rules) + [SuppressMessage])
  → BaselineFilter (optional --suppress)
  → Include/Exclude glob filters
  → Diagnostic[] → SARIF / JSON / text emitter
```

Entry point: `src/OpenVulScan.Cli/Program.cs` → `AnalyzeCommand` → `AnalyzeCommandHandler` → `AnalysisRunner.RunAsync(AnalysisRequest)`.

### Project structure (one assembly per layer)

- `OpenVulScan.Frontend` — `ProjectLoader` loads `.sln` / `.slnx` / `.csproj` via `MSBuildWorkspace`. Falls back to `AdhocProjectLoader` + `compile_commands.json` when MSBuild fails (missing SDK / unresolved refs). `FailDetector` converts workspace diagnostics into `AnalysisFail` records (e.g. V051 missing reference, V052 build fail).
- `OpenVulScan.Core` — analysis primitives:
  - `Cfg/WorklistSolver<T>` — generic forward worklist over Roslyn's `ControlFlowGraph` with reverse-postorder ordering and an optional per-edge refiner.
  - `Lattice/` — `ILattice<T>`, `ITransfer<T>`, `IEdgeRefiner<T>` interfaces; built-in lattices: `NullStateLattice`, `BoolFlatLattice`, `ConstantLattice`, generic `MapLattice<TKey, TLat, TVal>`.
  - Suppressions: `InlineSuppressionParser`, `SuppressMessageAttributeParser`, `SuppressionFilter`.
- `OpenVulScan.RuleEngine` — extension model:
  - `[Rule(code, severity, cwe, category, capabilities)]` attribute on every rule class.
  - `RuleRegistry.Scan(assembly)` reflects over `[Rule]` types.
  - `RuleScheduler` instantiates rules per analysis, splits into `AstRule` / `SymbolRule` instances, hands them to dispatchers.
  - `AstRule` uses reflection over `protected void On<SyntaxKind>(SyntaxNodeContext)` methods (cached in a static `ConcurrentDictionary<Type, …>`). `OnBinaryExpression` and `OnAssignmentExpression` are syntactic-sugar fan-outs to ~20 underlying `SyntaxKind`s each.
  - `DataFlowRule<TLattice>` exposes `Lattice`, `Transfer`, optional `EdgeRefiner`, and an `OnState(operation, state, context)` callback driven by the worklist solver.
- `OpenVulScan.Rules.{Ast, DataFlow, PathSensitive, Taint, Performance}` — separate assemblies, one rule per file (filename = rule code), named `V3xxxRuleName.cs`.
- `OpenVulScan.Sarif` — SARIF 2.1.0 emitter, JSON emitter, plain-text emitter.
- `OpenVulScan.Configuration` — `.openvulscan.json` loader (`OpenVulScanConfigLoader`, `OpenVulScanConfig`, `ConfigException`); `gate.rules`, baseline path, include/exclude, `dependencyAudit` (off|report|required).
- `OpenVulScan.Cache` — placeholder for the incremental cache (Phase 3+).
- `OpenVulScan.Cli` subfolders (agent commit gate, ADR-005):
  - `Gate/` — `ovs gate`: pre-commit analysis of the index with overlay, policy checks, exit codes 0-3.
  - `Guard/` — `ovs guard claude-code`: PreToolUse hook (shell and edit rules), fail-closed, always exits 0.
  - `Git/` — git access layer (process runner, diff and name-status parsers).
  - `Hook/` — `ovs hook install|uninstall` for the git `pre-commit` hook.

### Rule discovery is dynamic (assembly scan)

`RuleRegistryFactory.CreateFromBaseDirectory()` scans `OpenVulScan.Rules.*.dll` in `AppContext.BaseDirectory` and calls `RuleRegistry.Scan(assembly)`. The CLI references the rule projects with plain `ProjectReference`s; their DLLs land next to the executable and are discovered at startup by scanning `OpenVulScan.Rules.*.dll`. When adding a new rules assembly, ensure its DLL ends up in the CLI output directory.

### Writing a new rule

1. Pick the right assembly: `Rules.Ast` for syntactic patterns, `Rules.DataFlow` for state-based, `Rules.PathSensitive` for refined branches, `Rules.Taint` for source→sink, `Rules.Performance` for perf/Unity.
2. Decorate the class with `[Rule("Vxxxx", RuleSeverity.LevelN, "CWE-nnn", RuleCategory.X, AnalysisCapability.Ast|DataFlow|…)]`.
3. Inherit from `AstRule`, `SymbolRule`, or `DataFlowRule<TLattice>` and override the relevant callback(s).
4. Add a `DiagnosticDescriptor` (id must equal the rule code) and report via `context.ReportDiagnostic(...)`.
5. Add at least one snapshot test in `tests/OpenVulScan.Rules.Tests/Vxxxx*Tests.cs` using `SnapshotTestHarness.RunRuleSnapshotAsync`.

### ADRs

Architectural decisions live in `docs/adr/NNN-*.md`. Read ADR-001 (architecture overview), ADR-002 (own SARIF emitter), ADR-003 (.NET 10 targeting) before changing core assumptions.

## Conventions

- **Single namespace `OpenVulScan`** across all assemblies (no per-folder namespaces). Folder layout is purely organisational.
- **C# settings** (from `Directory.Build.props`): `TargetFramework=net10.0`, `Nullable=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-all`, `LangVersion=preview`. CA warnings are errors — fix them or suppress narrowly with `#pragma warning disable CAxxxx` + justification, mirroring existing patterns in `AnalysisRunner.cs` and `RuleScheduler.cs`.
- **Central package management**: all NuGet versions live in `Directory.Packages.props`. Add `<PackageVersion>` there, then `<PackageReference Include="…" />` (no version) in the csproj.
- **`.editorconfig`**: 4-space indent for code, 2-space for `csproj`/`props`/`slnx`. Trim trailing whitespace.
- **Cancellation**: every async public API takes `CancellationToken` and propagates it. `AnalyzeAsync` etc. call `ct.ThrowIfCancellationRequested()` between projects/blocks.
- **Diagnostic IDs** must match the `[Rule]` code exactly — the registry rejects duplicates and tests filter by `d.Id == ruleCode`.

## Important repo quirks

- The top-level directory has several oddly-named folders like `srcOpenVulScan.Cli/` and `spikesMsbuildLoader…/`. These are leftover artefacts from a path-normalisation issue, **not** the real source. Real code lives under `src/` and `spikes/`. Do not edit the `srcOpenVulScan.*` directories unless explicitly cleaning them up.
- Solution file is `OpenVulScan.slnx` (XML format), not a classic `.sln`. Some tools that don't support `.slnx` may fail — point them at the `.csproj` files directly.
- `RulesMap.xml` (~270 KB) is a reference catalogue mapping PVS-Studio rule IDs to descriptions/CWE — useful when implementing a new `V3xxx`.
- `ANALYZER_PLAN.md` (~80 KB) is the long-form design doc the ADRs reference.

## Non-Interactive Shell

When invoking `cp`, `mv`, `rm`, `apt-get`, etc., always use force/non-interactive flags (`-f`, `-y`, `-rf`) — some shells alias these to `-i` and will hang the agent. See `AGENTS.md` for the full list.
