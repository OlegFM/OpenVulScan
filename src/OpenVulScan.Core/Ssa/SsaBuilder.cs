using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace OpenVulScan;

public static class SsaBuilder
{
    public static SsaIndex Build(ControlFlowGraph cfg, SemanticModel model)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(model);

        // --------- Pass 0: build l-value capture aliases ---------
        // Roslyn emits IFlowCaptureOperation(id, LocalRef(x)) when x is used as
        // an l-value target in an expression like `x = a?.F`.  The subsequent
        // SimpleAssignmentOperation then targets IFlowCaptureReferenceOperation(id)
        // rather than LocalReferenceOperation(x).  We build a map capture-id →
        // TrackedKey so that TryGetDefinitionKey can recognise these indirect defs.
        var captureToLocal = BuildCaptureToLocalMap(cfg);

        // Variables that can change without a visible write are left out of the index, and every
        // reader treats them as unknown.
        var untracked = UntrackableKeys(cfg.OriginalOperation);
        bool IsTracked(TrackedKey key)
            => !untracked.Contains(key) && key is not TrackedKey.InstanceField { Field.IsVolatile: true };

        // --------- Pass 1: collect def-sites and globals ---------
        var defSites = new Dictionary<TrackedKey, int>();

        foreach (var block in cfg.Blocks)
        {
            foreach (var op in OperationTree.Enumerate(block))
            {
                var key = TryGetDefinitionKey(op, captureToLocal);
                if (key is null) continue;
                defSites[key] = defSites.GetValueOrDefault(key, 0) + 1;
            }
        }

        // Globals: keys with >=2 def-sites (semi-pruned criterion).
        var globals = new HashSet<TrackedKey>(defSites.Where(kv => kv.Value >= 2 && IsTracked(kv.Key)).Select(kv => kv.Key));

        // --------- Pass 2: versioning + phi placement ---------
        var definitions = ImmutableDictionary.CreateBuilder<IOperation, SsaId>();
        var uses = ImmutableDictionary.CreateBuilder<(IOperation, TrackedKey), SsaId>();
        var entryVersions = ImmutableDictionary.CreateBuilder<BasicBlock, ImmutableDictionary<TrackedKey, SsaId>>();
        var phisBuilder = ImmutableDictionary.CreateBuilder<BasicBlock, ImmutableArray<Phi>>();
        var allVersions = new Dictionary<TrackedKey, List<SsaId>>();
        var unknownVersions = new Dictionary<BasicBlock, List<SsaId>>();

        var nextVersion = new Dictionary<TrackedKey, int>();
        SsaId? TryNewVersion(TrackedKey key) => IsTracked(key) ? NewVersion(key) : null;
        SsaId NewVersion(TrackedKey key)
        {
            if (!nextVersion.TryGetValue(key, out var v)) v = 0;
            nextVersion[key] = v + 1;
            var id = new SsaId(key, v);
            if (!allVersions.TryGetValue(key, out var list))
            {
                list = [];
                allVersions[key] = list;
            }
            list.Add(id);
            return id;
        }

        var handlerKeys = defSites.Keys.Where(key => key is not TrackedKey.Capture).ToList();
        var blockOut = new Dictionary<BasicBlock, Dictionary<TrackedKey, SsaId>>();
        var phisToBind = new List<(BasicBlock Block, TrackedKey Key, SsaId Result)>();

        var entryBlock = cfg.Blocks.First(b => b.Kind == BasicBlockKind.Entry);
        var current = new Dictionary<TrackedKey, SsaId>();

        // Pass 0: define parameters at entry block, version 0.
        var methodSymbol = TryGetMethodSymbol(cfg, model);
        if (methodSymbol is not null)
        {
            foreach (var p in methodSymbol.Parameters)
            {
                var key = new TrackedKey.Symbol(p);
                DefineUnknown(entryBlock, key);
            }
        }

        // A field has a value on entry too; without it a join would see only the assigned paths.
        foreach (var key in globals.OfType<TrackedKey.InstanceField>())
        {
            DefineUnknown(entryBlock, key);
        }

        // A version nothing in this method defines: the value on entry, after foreign code, in a handler.
        void DefineUnknown(BasicBlock block, TrackedKey key)
        {
            if (TryNewVersion(key) is not { } id) return;
            current[key] = id;
            if (!unknownVersions.TryGetValue(block, out var list))
            {
                list = [];
                unknownVersions[block] = list;
            }

            list.Add(id);
        }

        void ForgetWrites(BasicBlock block, ControlFlowRegion region)
        {
            foreach (var key in KeysWrittenIn(cfg, region, captureToLocal, current.Keys.Concat(globals)))
                DefineUnknown(block, key);
        }

        entryVersions[entryBlock] = ImmutableDictionary.CreateRange(current);
        blockOut[entryBlock] = current;

        foreach (var block in cfg.Blocks)
        {
            if (block.Kind == BasicBlockKind.Entry) continue;

            current = [];
            var blockPhis = ImmutableArray.CreateBuilder<Phi>();

            if (block.Predecessors.Length >= 2)
            {
                foreach (var key in globals)
                {
                    var result = NewVersion(key);
                    current[key] = result;
                    blockPhis.Add(new Phi(result, []));
                    phisToBind.Add((block, key, result));
                }
            }
            else if (block.Predecessors.Length == 1
                     && blockOut.TryGetValue(block.Predecessors[0].Source, out var predOut))
            {
                current = new Dictionary<TrackedKey, SsaId>(predOut);
            }

            // The CFG has no edges into a handler. It may run after any part of the try block, a filter
            // or an inner finally, so nothing is known where it starts.
            if (StartsHandler(block))
            {
                foreach (var key in current.Keys.Concat(handlerKeys).Distinct().ToList())
                    DefineUnknown(block, key);
            }

            // Nor does it connect a finally block to the code after it.
            foreach (var region in block.Predecessors.SelectMany(p => p.FinallyRegions).Distinct())
            {
                ForgetWrites(block, region);
            }

            entryVersions[block] = ImmutableDictionary.CreateRange(current);
            if (blockPhis.Count > 0)
            {
                phisBuilder[block] = blockPhis.ToImmutable();
            }

            foreach (var op in TopLevelBlockOps(block))
            {
                Walk(op, current, TryNewVersion, key => DefineUnknown(block, key), definitions, uses, captureToLocal);
            }

            blockOut[block] = current;
        }

        // --------- Pass 3: bind phi operands ---------
        if (phisToBind.Count > 0)
        {
            var grouped = phisToBind.GroupBy(t => t.Block);
            foreach (var group in grouped)
            {
                var block = group.Key;
                var bound = ImmutableArray.CreateBuilder<Phi>();
                foreach (var (_, key, result) in group)
                {
                    var operands = ImmutableArray.CreateBuilder<PhiOperand>();
                    foreach (var predBranch in block.Predecessors)
                    {
                        var predBlock = predBranch.Source;
                        if (blockOut.TryGetValue(predBlock, out var predOut)
                            && predOut.TryGetValue(key, out var predVersion))
                        {
                            operands.Add(new PhiOperand(predBlock, predVersion));
                        }
                    }
                    bound.Add(new Phi(result, operands.ToImmutable()));
                }
                phisBuilder[block] = bound.ToImmutable();
            }
        }

        var allVersionsImmutable = allVersions.ToImmutableDictionary(
            kv => kv.Key,
            kv => kv.Value.ToImmutableArray());

        AssertPhiInvariants(phisBuilder);

        return new SsaIndex(
            definitions.ToImmutable(),
            uses.ToImmutable(),
            entryVersions.ToImmutable(),
            phisBuilder.ToImmutable(),
            allVersionsImmutable,
            unknownVersions.ToImmutableDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray()));
    }

    // --- helpers ---

    /// <summary>
    /// Debug-only structural invariant (S-4): every φ joins versions of the <em>same</em>
    /// variable, so each operand's <see cref="SsaId.Key"/> must equal the φ-result's key.
    /// A violation means versioning or φ-placement bound a value across distinct keys — the
    /// kind of regression the multi-def capture φs (S-2) made possible. Compiled out of
    /// Release; no effect on shipped analysis.
    /// </summary>
    [System.Diagnostics.Conditional("DEBUG")]
    private static void AssertPhiInvariants(
        ImmutableDictionary<BasicBlock, ImmutableArray<Phi>>.Builder phis)
    {
        foreach (var blockPhis in phis.Values)
        {
            foreach (var phi in blockPhis)
            {
                foreach (var operand in phi.Operands)
                {
                    System.Diagnostics.Debug.Assert(
                        phi.Result.Key.Equals(operand.Version.Key),
                        $"φ-result {phi.Result.Key} joins a mismatched operand key {operand.Version.Key}.");
                }
            }
        }
    }

    /// <summary>
    /// Scans the CFG for l-value captures: <c>FlowCaptureOperation(id, LocalRef(x))</c>
    /// and the same for a parameter or a field of <c>this</c>.  Returns a map from capture
    /// ID to the <see cref="TrackedKey"/> of the aliased variable.
    /// </summary>
    private static Dictionary<CaptureId, TrackedKey> BuildCaptureToLocalMap(ControlFlowGraph cfg)
    {
        var map = new Dictionary<CaptureId, TrackedKey>();
        foreach (var block in cfg.Blocks)
        {
            foreach (var op in OperationTree.Enumerate(block))
            {
                if (op is IFlowCaptureOperation capture && TrackedKeyOf(capture.Value) is { } key)
                {
                    map[capture.Id] = key;
                }
            }
        }
        return map;
    }

    private static IMethodSymbol? TryGetMethodSymbol(ControlFlowGraph cfg, SemanticModel model)
    {
        // The CFG's original operation points at the analysed member's declaration syntax;
        // resolving from it keeps multi-method files from seeding another method's parameters.
        return model.GetDeclaredSymbol(cfg.OriginalOperation.Syntax) as IMethodSymbol;
    }

    private static TrackedKey? TryGetDefinitionKey(
        IOperation op,
        IReadOnlyDictionary<CaptureId, TrackedKey>? captureToLocal = null)
    {
        switch (op)
        {
            case IVariableDeclaratorOperation { Symbol: ILocalSymbol local }:
                return new TrackedKey.Symbol(local);
            // `out var x` argument: the declaration expression is the write site.
            case IDeclarationExpressionOperation { Expression: ILocalReferenceOperation declRef }:
                return new TrackedKey.Symbol(declRef.Local);
            case IAssignmentOperation { Target: var target } and not IDeconstructionAssignmentOperation:
                return TargetKeyOf(target, captureToLocal);
            case IIncrementOrDecrementOperation { Target: var target }:
                return TargetKeyOf(target, captureToLocal);
            // `out x`, `ref x`: the callee may write the variable (ovs-0td review). `out var x` is the
            // declaration expression below the argument.
            case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out, Value: var written }
                when TargetKeyOf(written, captureToLocal) is { } argumentKey:
                return argumentKey;
            // Flow captures are ordinary tracked defs: multi-def captures (both arms of ?? / ?:) need
            // distinct versions so phi placement can join them.
            case IFlowCaptureOperation capture:
                return new TrackedKey.Capture(capture.Id);
            default:
                return null;
        }
    }

    /// <summary>
    /// The locals, parameters and fields of <c>this</c> below <paramref name="root"/> that can change without a
    /// visible write: those a lambda or local function writes (it may run at any later call, and the CFG shows it
    /// as an opaque node), and those with another name (<c>ref</c> local, pointer). Reads the original tree.
    /// </summary>
    private static HashSet<TrackedKey> UntrackableKeys(IOperation root)
    {
        var keys = new HashSet<TrackedKey>();
        foreach (var op in root.Descendants())
        {
            switch (op)
            {
                case IAnonymousFunctionOperation or ILocalFunctionOperation:
                    foreach (var inner in op.Descendants())
                        AddWrittenKeys(inner, keys);
                    break;
                case IVariableDeclaratorOperation { Symbol.IsRef: true } alias:
                    keys.Add(new TrackedKey.Symbol(alias.Symbol));
                    AddReferencedKeys(alias, keys);
                    break;
                case ISimpleAssignmentOperation { IsRef: true } or IAddressOfOperation:
                    AddReferencedKeys(op, keys);
                    break;
            }
        }

        return keys;
    }

    private static void AddReferencedKeys(IOperation operation, HashSet<TrackedKey> keys)
    {
        foreach (var op in operation.Descendants())
        {
            if (TrackedKeyOf(op) is { } key)
                keys.Add(key);
        }
    }

    private static void AddWrittenKeys(
        IOperation op,
        HashSet<TrackedKey> keys,
        IReadOnlyDictionary<CaptureId, TrackedKey>? captureToLocal = null)
    {
        if (op is IDeconstructionAssignmentOperation deconstruction)
            AddDeconstructionTargets(deconstruction.Target, keys, captureToLocal);
        else if (TryGetDefinitionKey(op, captureToLocal) is { } key)
            keys.Add(key);
    }

    private static void AddDeconstructionTargets(
        IOperation target,
        HashSet<TrackedKey> keys,
        IReadOnlyDictionary<CaptureId, TrackedKey>? captureToLocal)
    {
        if (target is ITupleOperation tuple)
        {
            foreach (var element in tuple.Elements)
                AddDeconstructionTargets(element, keys, captureToLocal);
        }
        else if (TargetKeyOf(target, captureToLocal) is { } key)
        {
            keys.Add(key);
        }
    }

    /// <summary>
    /// The key a write to <paramref name="target"/> defines. When the right-hand side branches, the CFG
    /// captures the target first and the write goes to the capture reference.
    /// </summary>
    private static TrackedKey? TargetKeyOf(IOperation target, IReadOnlyDictionary<CaptureId, TrackedKey>? captureToLocal)
        => target is IFlowCaptureReferenceOperation capture && captureToLocal is not null
            ? captureToLocal.GetValueOrDefault(capture.Id)
            : TrackedKeyOf(target);

    /// <summary>The key of a tracked variable reference: a local, a parameter or a field of <c>this</c>.</summary>
    private static TrackedKey? TrackedKeyOf(IOperation operation) => operation switch
    {
        ILocalReferenceOperation local => new TrackedKey.Symbol(local.Local),
        IParameterReferenceOperation parameter => new TrackedKey.Symbol(parameter.Parameter),
        IFieldReferenceOperation { Instance: IInstanceReferenceOperation } field => new TrackedKey.InstanceField(field.Field),
        _ => null,
    };

    /// <summary>
    /// <c>(x, _) = (5, 0)</c>: each tracked target is a definition registered on its reference, after the
    /// value is read. Other targets (array elements, properties) are walked for their reads.
    /// </summary>
    private static void DefineDeconstructionTargets(
        IOperation target,
        Dictionary<TrackedKey, SsaId> current,
        Func<TrackedKey, SsaId?> newVersion,
        Action<TrackedKey> defineUnknown,
        ImmutableDictionary<IOperation, SsaId>.Builder definitions,
        ImmutableDictionary<(IOperation, TrackedKey), SsaId>.Builder uses,
        IReadOnlyDictionary<CaptureId, TrackedKey>? captureToLocal)
    {
        switch (target)
        {
            case ITupleOperation tuple:
                foreach (var element in tuple.Elements)
                    DefineDeconstructionTargets(element, current, newVersion, defineUnknown, definitions, uses, captureToLocal);
                break;
            case IDeclarationExpressionOperation declaration:
                DefineDeconstructionTargets(declaration.Expression, current, newVersion, defineUnknown, definitions, uses, captureToLocal);
                break;
            case IDiscardOperation:
                break;
            default:
                if (TargetKeyOf(target, captureToLocal) is { } key)
                    RegisterDef(target, key, current, newVersion, definitions);
                else
                    Walk(target, current, newVersion, defineUnknown, definitions, uses, captureToLocal);
                break;
        }
    }

    private static void RegisterDef(
        IOperation op,
        TrackedKey key,
        Dictionary<TrackedKey, SsaId> current,
        Func<TrackedKey, SsaId?> newVersion,
        ImmutableDictionary<IOperation, SsaId>.Builder definitions)
    {
        if (newVersion(key) is not { } id) return;
        current[key] = id;
        definitions[op] = id;
    }

    private static IEnumerable<IOperation> TopLevelBlockOps(BasicBlock block)
    {
        foreach (var op in block.Operations)
            yield return op;
        if (block.BranchValue is not null)
            yield return block.BranchValue;
    }

    private static void Walk(
        IOperation op,
        Dictionary<TrackedKey, SsaId> current,
        Func<TrackedKey, SsaId?> newVersion,
        Action<TrackedKey> defineUnknown,
        ImmutableDictionary<IOperation, SsaId>.Builder definitions,
        ImmutableDictionary<(IOperation, TrackedKey), SsaId>.Builder uses,
        IReadOnlyDictionary<CaptureId, TrackedKey>? captureToLocal = null)
    {
        // Tracked defs: walk children first (RHS reads bind pre-def versions and
        // RHS kills happen before the def), then register the def. This matches
        // C# evaluation order: the right-hand side completes before the write.
        // IFlowCaptureOperation is handled here too (via TryGetDefinitionKey).
        if (op is IDeconstructionAssignmentOperation deconstruction)
        {
            Walk(deconstruction.Value, current, newVersion, defineUnknown, definitions, uses, captureToLocal);
            DefineDeconstructionTargets(deconstruction.Target, current, newVersion, defineUnknown, definitions, uses, captureToLocal);
            return;
        }

        var defKey = TryGetDefinitionKey(op, captureToLocal);
        if (defKey is not null)
        {
            WalkChildren(op, current, newVersion, defineUnknown, definitions, uses, captureToLocal);
            RegisterDef(op, defKey, current, newVersion, definitions);
            return;
        }

        // Foreign code: argument reads bind pre-kill versions, then all tracked instance
        // fields are killed (that code may mutate them).
        if (MayRunForeignCode(op))
        {
            WalkChildren(op, current, newVersion, defineUnknown, definitions, uses, captureToLocal);
            var fieldKeysSnapshot = current.Keys.OfType<TrackedKey.InstanceField>().ToList();
            foreach (var key in fieldKeysSnapshot)
            {
                defineUnknown(key);
            }
            return;
        }

        RecordUse(op, current, uses, captureToLocal);
        WalkChildren(op, current, newVersion, defineUnknown, definitions, uses, captureToLocal);
    }

    private static void WalkChildren(
        IOperation op,
        Dictionary<TrackedKey, SsaId> current,
        Func<TrackedKey, SsaId?> newVersion,
        Action<TrackedKey> defineUnknown,
        ImmutableDictionary<IOperation, SsaId>.Builder definitions,
        ImmutableDictionary<(IOperation, TrackedKey), SsaId>.Builder uses,
        IReadOnlyDictionary<CaptureId, TrackedKey>? captureToLocal = null)
    {
        foreach (var child in op.ChildOperations)
        {
            if (child is null) continue;
            Walk(child, current, newVersion, defineUnknown, definitions, uses, captureToLocal);
        }
    }

    private static void RecordUse(
        IOperation op,
        Dictionary<TrackedKey, SsaId> current,
        ImmutableDictionary<(IOperation, TrackedKey), SsaId>.Builder uses,
        IReadOnlyDictionary<CaptureId, TrackedKey>? captureToLocal = null)
    {
        switch (op)
        {
            case ILocalReferenceOperation lref:
            {
                // Skip: this lref is the assignment target, not a read.
                if (lref.Parent is ISimpleAssignmentOperation { Target: var t1 } && ReferenceEquals(t1, lref)) break;
                if (lref.Parent is ICompoundAssignmentOperation { Target: var t2 } && ReferenceEquals(t2, lref)) break;
                if (lref.Parent is IIncrementOrDecrementOperation { Target: var t3 } && ReferenceEquals(t3, lref)) break;
                var key = new TrackedKey.Symbol(lref.Local);
                if (current.TryGetValue(key, out var id))
                    uses[(op, key)] = id;
                break;
            }
            case IParameterReferenceOperation pref:
            {
                // Skip: this pref is the assignment target, not a read.
                if (pref.Parent is ISimpleAssignmentOperation { Target: var t1 } && ReferenceEquals(t1, pref)) break;
                if (pref.Parent is ICompoundAssignmentOperation { Target: var t2 } && ReferenceEquals(t2, pref)) break;
                if (pref.Parent is IIncrementOrDecrementOperation { Target: var t3 } && ReferenceEquals(t3, pref)) break;
                var key = new TrackedKey.Symbol(pref.Parameter);
                if (current.TryGetValue(key, out var id))
                    uses[(op, key)] = id;
                break;
            }
            case IFieldReferenceOperation { Instance: IInstanceReferenceOperation, Field: var field } fref:
            {
                // Skip: this fref is the assignment target, not a read.
                if (fref.Parent is ISimpleAssignmentOperation { Target: var t1 } && ReferenceEquals(t1, fref)) break;
                if (fref.Parent is ICompoundAssignmentOperation { Target: var t2 } && ReferenceEquals(t2, fref)) break;
                if (fref.Parent is IIncrementOrDecrementOperation { Target: var t3 } && ReferenceEquals(t3, fref)) break;
                var key = new TrackedKey.InstanceField(field);
                if (current.TryGetValue(key, out var id))
                    uses[(op, key)] = id;
                break;
            }
            case IFlowCaptureReferenceOperation flowRef:
            {
                // Skip: this flow-capture reference is an l-value assignment target
                // (e.g. `FlowCaptureRef(x_lvalue) = a?.F`).  The real write is tracked
                // against the aliased local/param by TryGetDefinitionKey.
                if (captureToLocal is not null
                    && captureToLocal.ContainsKey(flowRef.Id)
                    && flowRef.Parent is ISimpleAssignmentOperation { Target: var tgt }
                    && ReferenceEquals(tgt, flowRef))
                {
                    break;
                }

                var capKey = new TrackedKey.Capture(flowRef.Id);
                if (current.TryGetValue(capKey, out var capId))
                    uses[(op, capKey)] = capId;
                break;
            }
        }
    }

    /// <summary>Whether <paramref name="block"/> is the first block of a catch, filter or finally.</summary>
    private static bool StartsHandler(BasicBlock block)
    {
        for (var region = block.EnclosingRegion; region is not null && region.FirstBlockOrdinal == block.Ordinal; region = region.EnclosingRegion)
        {
            if (region.Kind is ControlFlowRegionKind.Catch or ControlFlowRegionKind.Filter or ControlFlowRegionKind.Finally)
                return true;
        }

        return false;
    }

    /// <summary>The <paramref name="candidates"/> that code in <paramref name="region"/> may write.</summary>
    private static List<TrackedKey> KeysWrittenIn(
        ControlFlowGraph cfg,
        ControlFlowRegion region,
        IReadOnlyDictionary<CaptureId, TrackedKey> captureToLocal,
        IEnumerable<TrackedKey> candidates)
    {
        var written = new HashSet<TrackedKey>();
        var foreignCode = false;
        for (var ordinal = region.FirstBlockOrdinal; ordinal <= region.LastBlockOrdinal; ordinal++)
        {
            foreach (var op in OperationTree.Enumerate(cfg.Blocks[ordinal]))
            {
                AddWrittenKeys(op, written, captureToLocal);
                foreignCode |= MayRunForeignCode(op);
            }
        }

        return candidates.Distinct()
            .Where(key => written.Contains(key) || (foreignCode && key is TrackedKey.InstanceField))
            .ToList();
    }

    /// <summary>
    /// Whether <paramref name="op"/> hands control to code that may write the fields of <c>this</c>: a call on an
    /// object or delegate, a static call or constructor that receives <c>this</c> or a delegate, a threading
    /// primitive, a property with a body, <c>await</c>, <c>yield</c>. Getters of other objects and other static
    /// calls are taken as safe.
    /// </summary>
    private static bool MayRunForeignCode(IOperation op) => op switch
    {
        IAwaitOperation or IDynamicInvocationOperation => true,
        IReturnOperation { Kind: OperationKind.YieldReturn } => true,
        // Monitor.Enter, Thread.Sleep, Volatile.Read: another thread's writes become visible.
        IInvocationOperation { TargetMethod: { IsStatic: true } method } call =>
            method.ContainingNamespace?.ToDisplayString() == "System.Threading" || call.Arguments.Any(CanCallBack),
        // string, int and other primitive receivers hold no reference to this object.
        IInvocationOperation { Instance.Type.SpecialType: >= SpecialType.System_Boolean and <= SpecialType.System_String } => false,
        IInvocationOperation => true,
        IObjectCreationOperation create => create.Arguments.Any(CanCallBack),
        IAssignmentOperation { Target: IPropertyReferenceOperation target } => !IsAutoProperty(target.Property),
        IIncrementOrDecrementOperation { Target: IPropertyReferenceOperation target } => !IsAutoProperty(target.Property),
        IPropertyReferenceOperation { Instance: IInstanceReferenceOperation } read => !IsAutoProperty(read.Property),
        _ => false,
    };

    /// <summary>Whether the argument passes a delegate or <c>this</c> itself, not just a member read from it.</summary>
    private static bool CanCallBack(IArgumentOperation argument)
        => OperationTree.Enumerate(argument.Value).Any(op =>
            op.Type?.TypeKind == TypeKind.Delegate
            || op is IInstanceReferenceOperation { Parent: not (IMemberReferenceOperation or IInvocationOperation) });

    /// <summary>A property whose accessors have no body, so that using it runs no other code.</summary>
    private static bool IsAutoProperty(IPropertySymbol property)
        => property is { IsVirtual: false, IsOverride: false, IsAbstract: false, IsIndexer: false }
            && IsBodiless(property.GetMethod) && IsBodiless(property.SetMethod);

    private static bool IsBodiless(IMethodSymbol? accessor)
        => accessor is null
            || (!accessor.DeclaringSyntaxReferences.IsEmpty && accessor.DeclaringSyntaxReferences.All(reference =>
                reference.GetSyntax() is AccessorDeclarationSyntax { Body: null, ExpressionBody: null }));
}
