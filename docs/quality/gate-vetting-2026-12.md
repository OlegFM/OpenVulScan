# Gate vetting report, 2026-12

Bead: ovs-tri.4. Purpose: decide which rules may block agent commits in the `ovs gate`
(allow-list) by running OpenVulScan on its own repository and triaging every finding.

## 1. Method

- Self-analysis: `dotnet build OpenVulScan.slnx -c Release`, then
  `dotnet run --project src/OpenVulScan.Cli -c Release --no-build -- analyze OpenVulScan.slnx --format json --output artifacts/vetting/analyze.json`.
- Tool commit: `95ef2b7`. Date: 2026-12-09. Analyze wall time: **26.0 s** (build excluded);
  exit code 0, no load fails, nothing on stdout/stderr. Task 25 compares the gate's time against it.
- Sanity checks passed: no diagnostic path with an `obj` segment, no duplicate
  (id, path, line, column). 165 findings from 9 of the 33 registered rules.
- Triage: 8 parallel agents classified every one of the 165 findings as TP / FP / borderline after
  reading the rule implementation and the code at the reported line. Coverage check: all 165 rows
  returned.
- Adversarial FP hunt: for each rule with zero FP after triage (V3004, V3013, V3022) one agent
  re-opened every finding trying to refute it, read the implementation, and confirmed misfire
  patterns with a probe project run through the Release CLI.
- Controller spot-check: V3009 94/94 FP confirmed by reading
  `src/OpenVulScan.Rules.Ast/V3009AlwaysSameReturn.cs:56-78` (every non-literal return maps to
  `null`, so any method with two or more non-literal returns is reported).
- Every triage row is in the appendix.

## 2. Per-rule results

| Rule | Findings | TP | FP | Borderline | FP hunt | Verdict |
|------|---------:|---:|---:|-----------:|---------|---------|
| V3001 | 1 | 0 | 1 | 0 | - | exclude: flags-enum `1 << 1` flagged. Bead ovs-4pr |
| V3004 | 1 | 1 | 0 | 0 | holds | **allow**: 1 TP, 0 repo FP; probe-confirmed `#if` FP, absent in repo (n = 1, see section 3). Bead ovs-6v1 (p3) |
| V3009 | 94 | 0 | 94 | 0 | - (spot-checked) | exclude: 100% FP, non-literal returns conflated. Bead ovs-g8o |
| V3013 | 6 | 0 | 0 | 6 | contested | exclude: 0 repo FP but probe-confirmed FPs in ordinary C# (catch-all pattern, exhaustive bool switch, throw after switch, type dispatch); wrong metadata. Bead ovs-zat |
| V3022 | 7 | 0 | 0 | 7 | contested | exclude: 0 repo FP (all `while (true)`) but many probe-confirmed FPs and wrong-polarity messages. Beads ovs-5vh, ovs-0td (p1) |
| V3025 | 4 | 0 | 4 | 0 | - | exclude: non-composite `format` parameter. Bead ovs-rq1 |
| V3038 | 42 | 0 | 16 | 26 | - | exclude: repeated literal/null/default/params args. Bead ovs-iu1 |
| V3080 | 6 | 0 | 6 | 0 | - | exclude: property-pattern null check ignored. Bead ovs-cmk |
| V3142 | 4 | 0 | 4 | 0 | - | exclude: compiler-synthesized dead block. Bead ovs-b97 |
| 24 silent rules | 0 | - | - | - | - | out: no findings, nothing to vet |

Rows with "0 repo FP" (V3013, V3022) are excluded because the FP hunt reproduced FPs in ordinary
C# with probe projects; see section 3 for the decision rule.

Silent rules (24): V3003, V3005, V3007, V3008, V3014, V3016, V3027, V3037, V3041, V3057, V3063,
V3073, V3081, V3084, V3105, V3106, V3110, V3114, V3120, V3148, V3151, V3153, V3168, V3178.

### FP patterns and FP-hunt notes

- V3001: identical numeric literals in a flags-enum shift (1).
- V3004 (hunt holds): the one finding is a real identical-branch `if`/`else` in
  `ConstantEdgeRefiner.cs:45` (with a dead `currentValue`, a likely latent bug). Known risks: branches
  differing only inside an inactive `#if` region compare as identical (probe-confirmed; this repo has
  zero `#if` directives and a single target framework); the message says "conditional operator" but only
  `if`/`else` is checked.
- V3009: non-literal returns conflated (87); local-function returns attributed to the enclosing method
  (3); same variable returned after reassignment (4).
- V3013 (contested): probe-confirmed misfires on a `case var _` catch-all, an exhaustive switch over
  `bool`/`bool?`, a switch followed by a throw/return, type-pattern dispatch where unlisted kinds
  intentionally do nothing (4 of 6 repo hits), and `default:` in an inactive `#if`. Metadata
  (Level1, CWE-691) is copied from an unrelated PVS-Studio V3013.
- V3022 (contested): all 7 repo hits are literal `while (true)` idioms (by design, test
  `LiteralTrueDetected`). Probe-confirmed misfires: try/catch success flag, locals written by
  lambdas/local functions, ref/out arguments, fields across await or foreign calls, property setters,
  `#if` assignments. Wrong polarity (message inverted): `long x = 5; if (x == 5L)` reported "always
  false"; `double d = 1; if (d / 2 == 0)` reported "always true"; `_count = 0; _count++; if (_count == 1)`
  reported "always false". An agent following the message would introduce a bug.
- V3025: non-composite parameter merely named `format` (4).
- V3038: repeated null/default argument (8); params-array repeated literal (5); repeated literal
  argument (3); 26 further findings are borderline.
- V3080: property-pattern null check (`is { }`, `is { P: ... }`) ignored (6).
- V3142: compiler-synthesized dead CFG block mapped to a user statement (4).

## 3. Proposed allow-list

**V3004 only.**

Criterion (spec): *no confirmed FP and (>= 1 TP or a clear, narrow rule definition); rules with no
findings stay out.*

Decision rule applied to the probe-confirmed FPs: a probe-confirmed misfire in ordinary C# (a
construct common in typical .NET code) counts as a confirmed FP and disqualifies the rule; a
probe-confirmed misfire that needs an exotic construct absent from this repo is not disqualifying
and is flagged here for the human instead.

- V3004: 1 TP, 0 repo FP, and the adversarial hunt could not refute it. Its one probe-confirmed
  misfire needs an inactive `#if` region inside exactly one branch (inverted `DEBUG`, target-framework
  or custom symbols), which the hunt rates uncommon and which does not occur here (zero `#if`
  directives, single target framework). Under the rule it is therefore a flagged risk, not a
  disqualifying FP. **V3004 is admitted despite a probe-confirmed FP**; the human should weigh that at
  H1. Evidence limit: the verdict rests on n = 1 (one finding, one TP), and that TP is the same
  `if`/`else` that the message mislabels as a "conditional operator". The rule's definition is not
  argued as narrow; admission is on the TP alone.
- V3013: 0 repo FP, but the probe-confirmed misfires (`case var _` catch-all, exhaustive `bool`
  switch, throw/return after the switch, type-pattern dispatch) are ordinary C#, so the rule is
  disqualified. Its inactive-`#if` `default:` misfire alone would have fallen on the V3004 side of the
  rule. It also has 0 TP of 6.
- V3022: 0 repo FP (all `while (true)`), but the probe-confirmed misfires (try/catch success flag,
  lambda/local-function captures, ref/out arguments, fields across await) are ordinary C#, so the
  rule is disqualified. It additionally emits wrong-polarity messages.
- All other firing rules have confirmed FP; silent rules have nothing to vet.

A one-rule gate is thin. The allow-list is expected to grow as the FP beads below are fixed and the
rules are re-vetted with the same procedure. The human decides at checkpoint H1.

## 4. Proposed dogfood `exclude`

`tests/OpenVulScan.Rules.Tests/TestData/**`: rule test inputs, removed from the compilation by
`<Compile Remove>`; they legitimately contain bugs and suppression comments.

## 5. FP beads

Priority 2 unless noted. Minimal repros and root causes are in the bead descriptions
(`bd show <id>`).

| Rule | Bead | Pattern |
|------|------|---------|
| V3001 | ovs-4pr | identical literals in flags-enum shift |
| V3009 | ovs-g8o | non-literal returns conflated as equal (includes local-function returns and reassigned-variable sub-patterns) |
| V3025 | ovs-rq1 | non-composite `format` parameter |
| V3038 | ovs-iu1 | repeated literal/null/default/params arguments |
| V3080 | ovs-cmk | property-pattern null check ignored |
| V3142 | ovs-b97 | compiler-synthesized dead block reported as user statement |
| V3013 | ovs-zat | catch-all pattern, exhaustive bool switch, code after switch, type dispatch; wrong metadata |
| V3022 | ovs-5vh | try/catch flag, captured locals, ref/out args, fields across await/calls, `#if` |
| V3022 | ovs-0td (**p1**) | WRONG POLARITY: message states the opposite constant |
| V3004 | ovs-6v1 (p3) | inactive `#if` branches and message wording |

## 6. Checkpoint H1

- Approved allow-list: `V3004` (as proposed in section 3, including the flagged inactive-`#if` risk)
- Approved exclude: `tests/OpenVulScan.Rules.Tests/TestData/**`
- Approved on: 2026-12-09 by the project owner

## 7. Gate latency on OpenVulScan (T25, 2026-12-10)

Pinned tool `ovs` 0.1.0-preview.2 (nuget.org), gate rules `V3004`, baseline 1 entry; AMD Ryzen 9
5950X (32 threads), 64 GB, Windows 11, warm NuGet cache, after `dotnet restore`.

| Measurement | Wall time |
|---|---|
| `dotnet ovs analyze OpenVulScan.slnx --rules V3004` | 10.6 s |
| `git commit` of a staged C# file with a V3004 bug (hook, blocked with exit 1) | 12.5 s |
| `dotnet ovs gate --worktree` (clean tree, exit 0) | 11 s |
| `dotnet ovs gate` with only this report staged (fast path) | 0.42–0.45 s (3 runs) |

Thresholds from the plan: gate at most analyze + 10 s (12.5 s against 20.6 s: holds); a
docs-only commit within 2 s (see the fast-path row).

## Appendix: every triage row (165)

Verdicts and reasons are as written by the triage agents.

### V3001 (1)

| rule | location | verdict | reason |
|---|---|---|---|
| V3001 | `src/OpenVulScan.RuleEngine/AnalysisCapability.cs:7` | FP | Symbol = 1 << 1 in a [Flags] enum: both operands are the literal 1, but identical numeric literals in a shift are the idiomatic bit-flag definition (value 2), not a degenerate/typo expression like x == x; rule should exclude literal operands (fpPattern: identical numeric literals in flags-enum shift) |

### V3004 (1)

| rule | location | verdict | reason |
|---|---|---|---|
| V3004 | `src/OpenVulScan.Core/Lattice/ConstantEdgeRefiner.cs:45` | TP | if (builder.TryGetValue(name, out var currentValue)) { builder[name] = refinedValue; } else { builder[name] = refinedValue; } - both branches identical, TryGetValue and currentValue are dead; should be a single unconditional assignment (message wording says conditional operator but it is an if/else) |

### V3009 (94)

| rule | location | verdict | reason |
|---|---|---|---|
| V3009 | `src/OpenVulScan.Cli/AnalysisRunner.cs:109` | FP | ApplyFilters returns the input `diagnostics` unchanged on the no-pattern fast path but a filtered `diagnostics.Where(...).ToList()` otherwise; the rule maps every non-literal return to null, so the two compare equal. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Cli/BaselineFile.cs:25` | FP | Read returns the same `entries` list both times, but empty at line 25 (file missing) and filled at line 56; the early return avoids File.ReadLines throwing on a missing file. The rule fires only because both are non-literals. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Cli/BaselineFile.cs:87` | FP | ComputeFingerprint returns string.Empty on three guard paths but Convert.ToHexString(hash)[..8] on the main path; these are different values that the literal-only comparison treats as equal nulls. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Cli/BaselineFilter.cs:18` | FP | Apply returns `diagnostics` when the baseline is empty and `diagnostics.Where(d => !IsSuppressed(...)).ToList()` otherwise; these are different values. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/CallGraph/ChaBuilder.cs:130` | FP | ResolveCandidates returns `[target]` for statically bound calls and `[.. candidates]` (target plus implementors/overrides) on the dispatch paths; these collection expressions differ. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/CallGraph/RtaRefiner.cs:71` | FP | RefineEdge returns `edge` unchanged for at most one candidate and `viable.Count == 0 ? edge : edge with { Candidates = ... }` otherwise; the `with` branch returns a different edge. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Cfg/WorklistSolver.cs:182` | FP | ComputeInState returns `initialEntryState` for the entry block and the joined `state` from the predecessor loop otherwise; these are different values. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Cfg/WorklistSolver.cs:211` | FP | RefineOutState returns `outState` when there is no refiner and `_edgeRefiner.Refine(outState, branch)` otherwise; the refined state differs. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Cfg/WorklistSolver.cs:231` | FP | The flagged `return;` is a void return inside the nested local function Dfs. The rule collects it through DescendantNodes and compares its null expression with the method's own `return [.. postOrder];` (also non-literal, so also null). (pattern: nested local-function returns counted) |
| V3009 | `src/OpenVulScan.Core/InlineSuppressionParser.cs:140` | FP | GetBlockKey returns string.Empty for an empty set and string.Join(",", rules.Order(...)) otherwise; these are different strings. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/InlineSuppressionParser.cs:150` | FP | ParseBlockKey returns an empty `new HashSet<string>(...)` for an empty key and `new HashSet<string>(key.Split(','), ...)` otherwise; these are different sets. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/BoolFlatLattice.cs:21` | FP | Join returns `right`, `left`, `left` or BoolLatticeValue.Top depending on the operands; it is a real lattice join, not a constant. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantEdgeRefiner.cs:126` | FP | CollectEqualsRefinements returns ImmutableArray.Create((varName, Const(constValue))), Create((varName, Top)) or Empty; these are different arrays. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantEdgeRefiner.cs:25` | FP | Refine returns the input `state` on three guard paths and `builder.ToImmutable()` with the refinements applied otherwise; these are different values. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantEdgeRefiner.cs:67` | FP | CollectRefinements returns CollectBinaryRefinements(...), a recursive CollectRefinements(unary.Operand, !whenTrue) or ImmutableArray.Empty; these are different results. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantEdgeRefiner.cs:84` | FP | CollectBinaryRefinements returns CollectEqualsRefinements(...), `left.AddRange(right)` or ImmutableArray.Empty depending on the operator; these are different results. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantLattice.cs:30` | FP | Join returns `right`, `left`, `Top` or `left` depending on the element kinds; it is a real lattice join. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantSsaEdgeRefiner.cs:53` | FP | Every return is `return state;`, but `state` is reassigned with state.SetItem(id, Narrow(...)) in the loop at line 73 before the final return, so the guard returns and the final return differ. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantSsaEvaluator.cs:144` | FP | EvaluateUnary returns Bottom on guard and catch paths but a switch expression yielding Const(!(bool)value), Const(Negate(value)), `operand` and others on the main path. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantSsaEvaluator.cs:29` | FP | Evaluate returns Bottom, Const(literal), Top, Lookup(...), EvaluateBinary(...) or EvaluateUnary(...) depending on the operation kind; these are different values. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantSsaEvaluator.cs:72` | FP | Lookup returns ConstantLatticeValue.Top when there is no SSA use and `state.TryGetValue(...) ? value : Top` otherwise; the looked-up `value` differs. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantSsaEvaluator.cs:91` | FP | EvaluateBinary returns Bottom on guard and catch paths but a switch expression producing ConstantLatticeValue.Const(Arithmetic.Add(l, r)) and similar on the main path. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantSsaTransfer.cs:115` | FP | Lookup returns ConstantLatticeValue.Top when there is no SSA use and `state.TryGetValue(...) ? s : Top` otherwise; `s` differs. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/ConstantSsaTransfer.cs:40` | FP | Apply returns `state` when there is no SSA definition and `state.SetItem(def.Value, value)` otherwise; these are different values. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/DisposeLattice.cs:41` | FP | Join returns `right`, `left`, `left` or DisposeState.DoubleDisposed depending on the operands; it is a real lattice join. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/InitializedLattice.cs:39` | FP | Join returns `right`, `left`, `left` or InitializationState.MaybeInit depending on the operands; it is a real lattice join. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalLattice.cs:35` | FP | Join returns `right`, `left` or IntervalValue.Range(Math.Min(...), Math.Max(...)); these are different values. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalLattice.cs:57` | FP | Widen returns `incoming`, `previous` or IntervalValue.Range(lower, upper) with widened bounds; these are different values. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalSsaEdgeRefiner.cs:51` | FP | Every return is `return state;`, but `state` is reassigned with state.SetItem(id, current.Intersect(constraint)) in the loop at line 71 before the final return. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalSsaEvaluator.cs:121` | FP | Lookup returns IntervalValue.Top when there is no SSA use and `state.TryGetValue(...) ? value : IntervalValue.Top` otherwise; `value` differs. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalSsaEvaluator.cs:34` | FP | Evaluate returns IntervalValue.Top for null and a switch expression over EvaluateLiteral, Lookup, EvaluateBinary and others otherwise; these are different values. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalSsaTransfer.cs:36` | FP | Apply returns `state` when there is no SSA definition and `state.SetItem(def.Value, value)` otherwise; these are different values. (pattern: non-literal returns conflated as equal) |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:105` | FP | [non-literal returns treated as equal] Negate returns Empty vs Range(NegateBound(_upper), NegateBound(_lower)) - different values |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:120` | FP | [non-literal returns treated as equal] Multiply returns Empty vs Range(lo, hi) of corner products - different values |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:139` | FP | [non-literal returns treated as equal] Divide returns Empty, Top, or Range(Min4(..), Max4(..)) - three distinct results |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:162` | FP | [non-literal returns treated as equal] Intersect returns Empty vs Range(Math.Max(lowers), Math.Min(uppers)) - different values |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:176` | FP | [non-literal returns treated as equal] BitwiseAnd returns Empty, Range(0, min upper), Range(0, _upper), Range(0, other._upper), Top - all differ |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:198` | FP | [non-literal returns treated as equal] BitwiseOr returns Empty, Range(max lower, SatAdd(uppers)), or Top - different values |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:213` | FP | [non-literal returns treated as equal] BitwiseXor returns Empty, Range(0, SatAdd(uppers)), or Top - different values |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:230` | FP | [non-literal returns treated as equal] ShiftLeft returns Empty vs Range(ShlBound(_lower,count), ShlBound(_upper,count)) - different values |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:245` | FP | [non-literal returns treated as equal] ShiftRight returns Empty vs Range(lo, hi) of shifted bounds - different values |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:261` | FP | [non-literal returns treated as equal] Clamp returns NegativeInfinity (long.MinValue), PositiveInfinity (long.MaxValue), or (long)value - constant identifiers and a cast, not literals, all distinct |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:277` | FP | [non-literal returns treated as equal] NegateBound returns PositiveInfinity, NegativeInfinity, or -x - three distinct values |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:292` | FP | [non-literal returns treated as equal] ShlBound returns NegativeInfinity, PositiveInfinity, or Clamp((Int128)x << count) - distinct values |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:308` | FP | [non-literal returns treated as equal] Equals returns IsEmpty == other.IsEmpty vs _lower == other._lower && _upper == other._upper - different boolean expressions |
| V3009 | `src/OpenVulScan.Core/Lattice/IntervalValue.cs:96` | FP | [non-literal returns treated as equal] Add returns Empty vs Range(SatAdd(..), SatAdd(..)); rule maps every non-literal return to null so distinct expressions compare equal |
| V3009 | `src/OpenVulScan.Core/Lattice/MapLattice.cs:117` | FP | [non-literal returns treated as equal] Widen returns Join(previous, incoming) when sub-lattice lacks widening vs builder.ToImmutable() of point-wise widened map |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateEdgeRefiner.cs:138` | FP | [non-literal returns treated as equal] CollectNullComparisonRefinements returns ImmutableArray.Create((varRight,..)), Create((varLeft,..)), or Empty - distinct |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateEdgeRefiner.cs:160` | FP | [non-literal returns treated as equal] CollectIsPatternRefinements returns Create((name, ..)), Create((negName, ..)) with inverted states, or Empty - distinct |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateEdgeRefiner.cs:25` | FP | [non-literal returns treated as equal] Refine returns unchanged state on early exits but builder.ToImmutable() with refinements at the end |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateEdgeRefiner.cs:72` | FP | [non-literal returns treated as equal] CollectRefinements returns CollectBinaryRefinements(..), CollectIsPatternRefinements(..), recursive CollectRefinements(.., !whenTrue), or Empty - distinct |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateEdgeRefiner.cs:93` | FP | [non-literal returns treated as equal] CollectBinaryRefinements returns CollectNullComparisonRefinements(..) with different args, left.AddRange(right), or Empty - distinct |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateLattice.cs:49` | FP | [non-literal returns treated as equal] Join returns right, left, left, or NullState.MaybeNull - enum member accesses and parameters, not one value |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateSsaEdgeRefiner.cs:47` | FP | [same identifier reassigned between returns] all three returns are `state`, but the final one follows the loop `state = state.SetItem(id, refined)`, so the returned value differs from the early exits |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateSsaTransfer.cs:146` | FP | [non-literal returns treated as equal] Lookup returns NullState.Unknown when use is null vs state.TryGetValue(..) ? s : NullState.Unknown - different values |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateSsaTransfer.cs:47` | FP | [non-literal returns treated as equal] Apply returns state when def is null vs state.SetItem(def.Value, valueState) - different values |
| V3009 | `src/OpenVulScan.Core/Lattice/NullStateTransfer.cs:110` | FP | [non-literal returns treated as equal] ApplyMemberReference returns NullState.NotNull, Unknown, MaybeNull, Unknown, Unknown - enum member accesses differ (MaybeNull/NotNull vs Unknown) |
| V3009 | `src/OpenVulScan.Core/Lattice/ResourceOwnershipLattice.cs:28` | FP | [non-literal returns treated as equal] Join returns right, left, left, or OwnershipState.Open - not one value |
| V3009 | `src/OpenVulScan.Core/Ssa/SsaBuilder.cs:228` | FP | [non-literal returns treated as equal] TryGetDefinitionKey returns various new TrackedKey.Symbol/InstanceField/Capture(..), aliasKey, and null - null literal value conflated with non-literal nulls |
| V3009 | `src/OpenVulScan.Core/Ssa/SsaBuilder.cs:61` | FP | [local-function returns attributed to enclosing method] Build has one own return (new SsaIndex(..)); the flagged `return id;` belongs to local function NewVersion, which DescendantNodes pulls into Build's return set |
| V3009 | `src/OpenVulScan.Core/Summaries/NullabilitySummaryProvider.cs:59` | FP | [non-literal returns treated as equal] ComputeReturnState returns NullState.Unknown, NullState.NotNull, or any ? joined : NullState.Unknown - distinct values |
| V3009 | `src/OpenVulScan.Core/SuppressionFilter.cs:19` | FP | [non-literal returns treated as equal] Apply returns diagnostics unchanged when no suppressions vs diagnostics.Where(..).ToList() filtered list |
| V3009 | `src/OpenVulScan.Core/SuppressMessageAttributeParser.cs:109` | FP | [non-literal returns treated as equal] ParseRuleCodes returns a fresh empty HashSet for empty checkId vs populated `codes` set - different values |
| V3009 | `src/OpenVulScan.Core/SuppressMessageAttributeParser.cs:138` | FP | GetTargetLines returns two different tuples (attribute span vs parent span); rule maps every non-literal return to null so they compare equal. |
| V3009 | `src/OpenVulScan.Core/SuppressMessageAttributeParser.cs:87` | FP | [non-literal returns treated as equal] GetConstantStringValue returns null, strValue, literal.Token.ValueText, null - null literal conflated with non-literal string results |
| V3009 | `src/OpenVulScan.Frontend/CompileCommandsParser.cs:20` | FP | Parse returns null on failure but `new CompileCommands(...)` on success; the object creation is non-literal and is treated as null. |
| V3009 | `src/OpenVulScan.Frontend/ProjectLoader.cs:224` | FP | TryFallbackAsync returns null or `await AdhocProjectLoader.LoadAsync(...)`; the awaited result is non-literal and is wrongly equated with null. |
| V3009 | `src/OpenVulScan.Frontend/ProjectLoader.cs:57` | FP | LoadProjectAsync returns fallbackResult or loadedProject: different runtime values; identifiers are non-literal and collapse to null in the rule. |
| V3009 | `src/OpenVulScan.RuleEngine/AstRule.cs:20` | FP | GetKindMap is a lazy-cache idiom: first `return _kindMap` is the cached hit, second follows `_kindMap = s_kindCache.GetOrAdd(...)`; not a constant return. |
| V3009 | `src/OpenVulScan.RuleEngine/RuleScheduler.cs:92` | FP | GetDataFlowStateType returns `type.GetGenericArguments()[0]` or null; distinct values conflated because non-literals map to null. |
| V3009 | `src/OpenVulScan.RuleEngine/SymbolRule.cs:27` | FP | GetKindMap lazy-cache: `return _kindMap` before and after assignment from s_kindCache.GetOrAdd; value is not constant. |
| V3009 | `src/OpenVulScan.RuleEngine/SymbolRuleDispatcher.cs:94` | FP | GetSemanticModel returns `_compilation.GetSemanticModel(location.SourceTree)` or a ternary yielding another model/null; non-literals conflated. |
| V3009 | `src/OpenVulScan.Rules.Ast/V3009AlwaysSameReturn.cs:74` | FP | GetLiteralValue returns `literal.Token.Value` or null; the token value varies per literal, but the rule treats the member access as null (self-flag). |
| V3009 | `src/OpenVulScan.Rules.Ast/V3025FormatMismatch.cs:131` | FP | GetLiteralContent returns different spans (`text.Slice(3,...)`, `text`, `text.Slice(2,...)`, `ValueText.AsSpan()`); non-literals conflated. |
| V3009 | `src/OpenVulScan.Rules.Ast/V3027UseBeforeNullCheck.cs:166` | FP | ResolveTrackedSymbol returns null or `symbol` via ternary; the ternary is non-literal and is treated as null. |
| V3009 | `src/OpenVulScan.Rules.Ast/V3027UseBeforeNullCheck.cs:184` | FP | TryGetNullCheckedExpression returns binary.Left, binary.Right, isPattern.Expression or null; distinct expressions all mapped to null. |
| V3009 | `src/OpenVulScan.Rules.Ast/V3120InfiniteLoop.cs:114` | FP | TryCollectConditionLocals returns null on bail-out but `vars` (a HashSet) on success; `vars` is non-literal and equated with null. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/DisposeFlow.cs:270` | FP | TryGetNullConditionalDisposedResource returns null on guards and `ResolveResourceKey(conditional.Operation)` in the loop; non-literal conflated. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/DisposeFlow.cs:40` | FP | TryGetDisposedResource returns null on guard failures and `ResolveResourceKey(inv.Instance)` otherwise; call result conflated with null. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/DisposeFlow.cs:67` | FP | TryGetCreatedResource returns two different (key, location) tuples or null in the default arm; tuples are non-literal and map to null. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/DisposeStateTransfer.cs:29` | FP | Apply returns `state.SetItem(key, next)`, `state.SetItem(..., Live)` or unchanged `state`; distinct dictionaries conflated as null. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/NullDerefClassifier.cs:45` | FP | Method returns null on several guards and `new NullDeref(code, name, ...)` on a hit; object creation is non-literal and equated with null. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/OwnershipNullGuardEdgeRefiner.cs:148` | FP | TryGetNullComparand returns binary.LeftOperand, binary.RightOperand or null; different operands conflated with null. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/OwnershipNullGuardEdgeRefiner.cs:42` | FP | Refine returns the `state` parameter on early exits and after the loop that reassigns `state = state.SetItem(key, Disposed)`; final value differs. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/ResourceOwnershipTransfer.cs:37` | FP | Apply returns state.SetItem(created.Key, Open), state.SetItem(disposed, Disposed) or `state`; distinct values treated as equal null. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/V3142UnreachableCode.cs:116` | FP | PreviousStatement returns null or `index > 0 ? siblings[index - 1] : null`; the ternary can yield a statement but is mapped to null. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/V3148NullCastToValueType.cs:82` | FP | ResolveState returns three different tuples ((Unknown, syntax), (Unknown, t.Name), (s, t.Name)); tuple expressions conflated as null. |
| V3009 | `src/OpenVulScan.Rules.DataFlow/V3151DivisionBeforeZeroCheck.cs:85` | FP | TryGetZeroCheckVersion returns null or ResolveVersion(bin.LeftOperand/RightOperand, ssa); call results conflated with null. |
| V3009 | `tests/OpenVulScan.Core.Tests/CallGraph/SccSchedulerTests.cs:119` | FP | IndexOf returns loop index `i` or `-1`; `-1` is a PrefixUnaryExpression (not LiteralExpressionSyntax) so both map to null. |
| V3009 | `tests/OpenVulScan.Core.Tests/Cfg/PathSensitiveWorklistSolverTests.cs:385` | FP | Test transfer Apply returns three different state.SetItem(...) results or `state`; non-literal returns conflated as null. |
| V3009 | `tests/OpenVulScan.Core.Tests/Cfg/PathSensitiveWorklistSolverTests.cs:439` | FP | FindThenBlock returns null or `current.Kind == Exit ? null : current`; the ternary can return a block but is treated as null. |
| V3009 | `tests/OpenVulScan.Core.Tests/Cfg/PathSensitiveWorklistSolverTests.cs:459` | FP | FindElseBlock returns `block.ConditionalSuccessor.Destination` or null; member access conflated with null literal. |
| V3009 | `tests/OpenVulScan.Core.Tests/Lattice/ConstantSsaEdgeRefinerTests.cs:66` | FP | StateOfRhsRead has a single own return (ternary); the second `return op;` belongs to the nested local function Unwrap but DescendantNodes counts it. |
| V3009 | `tests/OpenVulScan.Core.Tests/Lattice/IntervalSsaEdgeRefinerTests.cs:140` | FP | Method returns the found interval `v` from the loop or `IntervalValue.Empty`; different values conflated because non-literals map to null. |

### V3013 (6)

| rule | location | verdict | reason |
|---|---|---|---|
| V3013 | `src/OpenVulScan.Core/InlineSuppressionParser.cs:37` | borderline | switch (command) covers disable, disable-next-line, disable-block, enable-block, which is exactly the set TryParseMarker allows (it returns false otherwise), so the switch is exhaustive and a default label would be unreachable dead code |
| V3013 | `src/OpenVulScan.Core/Ssa/SsaBuilder.cs:346` | borderline | RecordUse type-pattern switch over local/parameter/this-field/flow-capture references; any other IOperation is by design not a tracked read and must be a no-op, so a default: break adds nothing |
| V3013 | `src/OpenVulScan.Rules.DataFlow/DisposeStateTransfer.cs:32` | borderline | type-pattern switch on operation (IVariableDeclaratorOperation / ISimpleAssignmentOperation) with the unmatched case handled by the following return state; that trailing return is the default, so adding a label would not change or clarify behavior |
| V3013 | `src/OpenVulScan.Rules.DataFlow/OwnershipNullGuardEdgeRefiner.cs:70` | borderline | Collect switches on condition shape (IIsNullOperation, Not, IIsPatternOperation, IBinaryOperation); unrecognized conditions intentionally yield no refinement as documented in the class remarks, so a no-op default is redundant |
| V3013 | `src/OpenVulScan.Rules.DataFlow/OwnershipNullGuardEdgeRefiner.cs:93` | borderline | CollectBinary handles == null, != null, && when true, \|\| when false; other operators (and && when false / \|\| when true) carry no sound null information, so silently adding nothing is the correct intended behavior |
| V3013 | `tests/OpenVulScan.Core.Tests/Cfg/PathSensitiveWorklistSolverTests.cs:382` | borderline | test-only StringKeyedNullTransfer.Apply type-pattern switch over assignment/declarator operations; all other operations fall through to return state after the switch, which is the intended identity transfer |

### V3022 (7)

| rule | location | verdict | reason |
|---|---|---|---|
| V3022 | `src/OpenVulScan.Core/Lattice/ConstantSsaEdgeRefiner.cs:228` | borderline | Condition is the literal `while (true)` in Unwrap(); intentional loop idiom exited via `return operation` in the switch default. Claim is trivially true but nothing to fix; rule should skip literal-constant conditions (PVS-Studio does). |
| V3022 | `src/OpenVulScan.Core/Lattice/IntervalSsaEdgeRefiner.cs:247` | borderline | Literal `while (true)` in Unwrap() peeling IConversionOperation/IParenthesizedOperation, exited by `return operation`; deliberate idiom, not a hidden constant condition. |
| V3022 | `src/OpenVulScan.Core/Lattice/IntervalSsaEvaluator.cs:128` | borderline | Literal `while (true)` in Unwrap() (same conversion/parenthesis peeling loop), exits via `return operation`; constant by design, rewriting gains nothing. |
| V3022 | `src/OpenVulScan.Core/Lattice/NullStateSsaEdgeRefiner.cs:215` | borderline | Literal `while (true)` in Unwrap() with `return operation` in switch default; intentional infinite-loop idiom, not a logic error. |
| V3022 | `src/OpenVulScan.Rules.DataFlow/NullDerefClassifier.cs:128` | borderline | Literal `while (true)` in Unwrap() with `return operation` in switch default; intentional infinite-loop idiom, not a logic error. |
| V3022 | `src/OpenVulScan.Rules.DataFlow/V3148NullCastToValueType.cs:96` | borderline | Literal `while (true)` in Unwrap() with `return operation` in switch default; intentional infinite-loop idiom, not a logic error. |
| V3022 | `tests/OpenVulScan.Core.Tests/Lattice/IntervalLatticeTests.cs:261` | borderline | Literal `while (true)` widening-convergence loop exited by `break` when `widened == accumulated` and bounded by an Assert on safetyLimit; intentional idiom. |

### V3025 (4)

| rule | location | verdict | reason |
|---|---|---|---|
| V3025 | `tests/OpenVulScan.Integration.Tests/RulesListCommandTests.cs:16` | FP | RulesListCommandHandler.ExecuteAsync(string format, bool enabledOnly, Stream) matched only because its first param is named `format`; "text" is an output-format selector, not a composite format string, and the method has no params args. |
| V3025 | `tests/OpenVulScan.Integration.Tests/RulesListCommandTests.cs:34` | FP | Same ExecuteAsync("json", enabledOnly: false, stream) call: the `format` param is an output-kind selector, not a composite format string; the extra args are ordinary positional params. |
| V3025 | `tests/OpenVulScan.Integration.Tests/RulesListCommandTests.cs:50` | FP | ExecuteAsync("text", enabledOnly: true, stream): the name-based `format` heuristic misfires; enabledOnly/stream are not format items. |
| V3025 | `tests/OpenVulScan.Integration.Tests/RulesListCommandTests.cs:60` | FP | ExecuteAsync("json", enabledOnly: false, stream): the name-based `format` heuristic misfires; enabledOnly/stream are not format items. |

### V3038 (42)

| rule | location | verdict | reason |
|---|---|---|---|
| V3038 | `src/OpenVulScan.Cli/BaselineCommandHandler.cs:14` | borderline | RunAnalysisAsync(path, null, null, ct) passes literal null to two independent optional filters (includePatterns, excludePatterns); baseline create has no include/exclude options so null/null is intended; no wrong-argument risk with literal null (rule does not exclude literal constants) |
| V3038 | `src/OpenVulScan.Cli/BaselineCommandHandler.cs:49` | borderline | Same RunAnalysisAsync(path, null, null, ct) call in baseline update: literal null for both includePatterns and excludePatterns is the intended 'no filters' value; at most a readability nit (named args) |
| V3038 | `src/OpenVulScan.Cli/BaselineCommandHandler.cs:87` | borderline | Same RunAnalysisAsync(path, null, null, ct) call in baseline diff: duplicated literal null for two independent nullable filter params is intentional |
| V3038 | `src/OpenVulScan.Frontend/AdhocProjectLoader.cs:58` | borderline | ProjectInfo.Create(id, version, commands.AssemblyName, commands.AssemblyName, ...) passes the same value as Roslyn 'name' and 'assemblyName'; CompileCommands has no separate project name, so using the assembly name for both is the standard idiom |
| V3038 | `tests/OpenVulScan.Core.Tests/Cfg/WideningSolverTests.cs:68` | borderline | IntervalValue.Range(0, 0) deliberately builds the singleton interval [0,0] as the pre-widening state; duplicated numeric literal bounds are intended |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/BoolFlatLatticeTests.cs:107` | borderline | Join(a, a) inside a loop asserting the join-idempotence axiom; identical args are the definition of the property under test |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/BoolFlatLatticeTests.cs:30` | borderline | Test Join_WithFalseAndFalse_ReturnsFalse: Join(False, False) identical args are the subject of the test (idempotence case) |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/BoolFlatLatticeTests.cs:39` | borderline | Join(Top, Top) is one row of an exhaustive Join_WithTopAndAny table; identical args intentional |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/BoolFlatLatticeTests.cs:45` | borderline | LessOrEqual(Bottom, Bottom) is the reflexive row of LessOrEqual_BottomIsLessOrEqualToAll; identical args intentional |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/BoolFlatLatticeTests.cs:57` | borderline | LessOrEqual(Top, Top) is the reflexive row of LessOrEqual_TopIsGreaterOrEqualToAll; identical args intentional |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/ConstantLatticeTests.cs:181` | borderline | Join(a, a) in a loop asserting join idempotence over sample values; identical args are the property under test |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/ConstantLatticeTests.cs:27` | borderline | Test Join_SameConst_ReturnsSameConst: Join(c, c) identical args are the point of the test |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/ConstantLatticeTests.cs:49` | borderline | Test Join_TopWithTop_ReturnsTop: Join(Top, Top) identical args named in the test itself |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/ConstantLatticeTests.cs:56` | borderline | LessOrEqual(Bottom, Bottom) is the reflexive row of LessOrEqual_BottomIsLessOrEqualToAll; identical args intentional |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/ConstantLatticeTests.cs:67` | borderline | LessOrEqual(Top, Top) is the reflexive row of LessOrEqual_TopIsGreaterOrEqualToAll; identical args intentional |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/ConstantLatticeTests.cs:83` | borderline | Test LessOrEqual_ConstIsLessOrEqualToItself: LessOrEqual(c, c) is the reflexivity check the test name describes |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/DisposeLatticeTests.cs:133` | borderline | Test Axiom_JoinIsIdempotent: Join(a, a) is literally the idempotence axiom being verified |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/DisposeLatticeTests.cs:58` | borderline | Test Join_SameValue_ReturnsSameValue: Join(value, value) over all lattice values; identical args intentional |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/InitializedLatticeTests.cs:131` | borderline | Test Axiom_JoinIsIdempotent: Join(a, a) is literally the idempotence axiom being verified |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/InitializedLatticeTests.cs:60` | borderline | Test Join_SameValue_ReturnsSameValue: Join(value, value) over all lattice values; identical args intentional |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/IntervalLatticeTests.cs:160` | borderline | Test Axiom_JoinIsIdempotent: Join(a, a) over _sample is the idempotence axiom being verified |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/IntervalLatticeTests.cs:246` | borderline | _lattice.Widen(IntervalValue.Range(0, 10), IntervalValue.Range(0, 10)) in test Widen_StableBounds_AreUnchanged deliberately widens a value with itself to check stability; duplicate is the point of the test, nothing to change. |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/IntervalValueTests.cs:255` | FP | IntervalValue.Range(5, 5) is the singleton [5,5] compared against Constant(5); identical literal bounds are intended. (pattern: repeated literal argument) |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/IntervalValueTests.cs:258` | FP | IntervalValue.Range(5, 5).GetHashCode() checks hash equality with Constant(5); equal literal bounds are the intended singleton. (pattern: repeated literal argument) |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/IntervalValueTests.cs:38` | FP | IntervalValue.Range(7, 7) builds the singleton interval [7,7] to compare with Constant(7); equal integer literals for lower/upper bounds are intended, not a mis-typed argument. (pattern: repeated literal argument) |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/MapLatticeTests.cs:116` | borderline | _lattice.Join(a, a) in Axiom_MapJoinIsIdempotent intentionally joins a map with itself to verify idempotence; same argument is required by the axiom under test. |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/NullStateLatticeTests.cs:141` | borderline | _lattice.Join(a, a) in Axiom_JoinIsIdempotent intentionally self-joins to assert idempotence; duplicate argument is required. |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/NullStateLatticeTests.cs:52` | borderline | _lattice.Join(value, value) in Join_SameValue_ReturnsSameValue intentionally passes the same value twice; that is exactly the property being tested. |
| V3038 | `tests/OpenVulScan.Core.Tests/Lattice/ResourceOwnershipLatticeTests.cs:80` | borderline | _lattice.Join(a, a) in Axiom_JoinIsIdempotent intentionally self-joins to assert idempotence; duplicate argument is required. |
| V3038 | `tests/OpenVulScan.Integration.Tests/AnalyzeCommandTests.cs:14` | FP | Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..") passes repeated ".." elements into a single params array to climb five directories; they are not distinct parameters and repetition is intended. (pattern: params array repeated literal) |
| V3038 | `tests/OpenVulScan.Integration.Tests/BaselineSuppressionTests.cs:236` | FP | RunAnalysisAsync(projectPath, null, null, baselinePath, ct) passes null to two distinct optional filters (includePatterns, excludePatterns) meaning no filtering; no other argument was intended. (pattern: repeated null/default argument) |
| V3038 | `tests/OpenVulScan.Integration.Tests/InlineSuppressionTests.cs:104` | FP | RunAnalysisAsync(projectPath, null, null, ct): null for both includePatterns and excludePatterns is the intended no-filter call. (pattern: repeated null/default argument) |
| V3038 | `tests/OpenVulScan.Integration.Tests/InlineSuppressionTests.cs:34` | FP | RunAnalysisAsync(projectPath, null, null, ct): null for both includePatterns and excludePatterns is the intended no-filter call. (pattern: repeated null/default argument) |
| V3038 | `tests/OpenVulScan.Integration.Tests/InlineSuppressionTests.cs:70` | FP | RunAnalysisAsync(projectPath, null, null, ct): null for both includePatterns and excludePatterns is the intended no-filter call. (pattern: repeated null/default argument) |
| V3038 | `tests/OpenVulScan.Integration.Tests/ProjectLoaderTests.cs:106` | FP | Path.Combine(AppContext.BaseDirectory, ".." x5) repeats ".." in a params array to walk up to the solution root; intended. (pattern: params array repeated literal) |
| V3038 | `tests/OpenVulScan.Integration.Tests/ProjectLoaderTests.cs:37` | FP | Path.Combine(AppContext.BaseDirectory, ".." x5) repeats ".." in a params array to walk up to the solution root; intended. (pattern: params array repeated literal) |
| V3038 | `tests/OpenVulScan.Integration.Tests/ProjectLoaderTests.cs:52` | FP | Path.Combine(AppContext.BaseDirectory, ".." x5) repeats ".." in a params array to walk up to the solution root; intended. (pattern: params array repeated literal) |
| V3038 | `tests/OpenVulScan.Integration.Tests/ProjectLoaderTests.cs:92` | FP | Path.Combine(AppContext.BaseDirectory, ".." x5) repeats ".." in a params array to walk up to the solution root; intended. (pattern: params array repeated literal) |
| V3038 | `tests/OpenVulScan.Integration.Tests/SuppressMessageAttributeTests.cs:107` | FP | RunAnalysisAsync(projectPath, null, null, ct): null for both includePatterns and excludePatterns is the intended no-filter call. (pattern: repeated null/default argument) |
| V3038 | `tests/OpenVulScan.Integration.Tests/SuppressMessageAttributeTests.cs:141` | FP | RunAnalysisAsync(projectPath, null, null, ct): null for both includePatterns and excludePatterns is the intended no-filter call. (pattern: repeated null/default argument) |
| V3038 | `tests/OpenVulScan.Integration.Tests/SuppressMessageAttributeTests.cs:35` | FP | RunAnalysisAsync(projectPath, null, null, ct): null for both includePatterns and excludePatterns is the intended no-filter call. (pattern: repeated null/default argument) |
| V3038 | `tests/OpenVulScan.Integration.Tests/SuppressMessageAttributeTests.cs:71` | FP | RunAnalysisAsync(projectPath, null, null, ct): null for both includePatterns and excludePatterns is the intended no-filter call. (pattern: repeated null/default argument) |

### V3080 (6)

| rule | location | verdict | reason |
|---|---|---|---|
| V3080 | `src/OpenVulScan.Rules.DataFlow/V3080PossibleNullDereference.cs:30` | FP | 'deref.Location' (col 70) is inside 'if (deref is { Code: "V3080" })'; a property pattern never matches null, so 'deref' (NullDeref?) is non-null in the true branch. |
| V3080 | `src/OpenVulScan.Rules.DataFlow/V3080PossibleNullDereference.cs:30` | FP | 'deref.ReceiverName' (col 86) is guarded by the same 'deref is { Code: "V3080" }' property pattern, which already proves 'deref' non-null. |
| V3080 | `src/OpenVulScan.Rules.DataFlow/V3105UseAfterNullConditional.cs:30` | FP | 'deref.Location' (col 70) is guarded by 'if (deref is { Code: "V3105" })'; the property pattern implies 'deref != null' on the true edge. |
| V3080 | `src/OpenVulScan.Rules.DataFlow/V3105UseAfterNullConditional.cs:30` | FP | 'deref.ReceiverName' (col 86) is guarded by the same 'deref is { Code: "V3105" }' check, so 'deref' is non-null. |
| V3080 | `src/OpenVulScan.Rules.DataFlow/V3153DereferenceOfConditionalAccessResult.cs:30` | FP | 'deref.Location' is guarded by 'if (deref is { Code: "V3153" })'; the non-null implication of the property pattern is not applied to the true edge. |
| V3080 | `src/OpenVulScan.Rules.DataFlow/V3168AwaitPossiblyNull.cs:30` | FP | 'deref.Location' is guarded by 'if (deref is { Code: "V3168" })'; the property pattern proves 'deref' non-null before the member access. |

### V3142 (4)

| rule | location | verdict | reason |
|---|---|---|---|
| V3142 | `tests/OpenVulScan.Core.Tests/Cfg/PathSensitiveWorklistSolverTests.cs:486` | FP | 'return operation switch { ..., _ => throw ... }' is the reachable final statement of CompileAndGetCfg; the only dead CFG block is compiler-synthesized by the switch expression (no-match path made dead by the '_' arm) and the rule maps it to the enclosing user statement. |
| V3142 | `tests/OpenVulScan.Core.Tests/Cfg/WideningSolverTests.cs:122` | FP | Same 'return operation switch { ..., _ => throw ... }' in CompileAndGetCfg executes on every call; only a synthesized switch-expression block is unreachable, not the statement. |
| V3142 | `tests/OpenVulScan.Core.Tests/Cfg/WorklistSolverTests.cs:369` | FP | Same 'return operation switch { ..., _ => throw ... }' in CompileAndGetCfg is reachable; the rule reports a synthesized unreachable switch-expression block as the user statement. |
| V3142 | `tests/OpenVulScan.Core.Tests/Lattice/ConstantSsaEdgeRefinerTests.cs:58` | FP | 'TrackedKey key = rhs switch { ..., _ => throw ... }' runs straight after 'var rhs = Unwrap(assign.Value)' and is reachable; the dead block is the switch expression's synthesized no-match path. |

