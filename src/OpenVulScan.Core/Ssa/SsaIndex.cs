using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;

namespace OpenVulScan;

public sealed class SsaIndex
{
    private readonly ImmutableDictionary<IOperation, SsaId> _definitions;
    private readonly ImmutableDictionary<(IOperation Op, TrackedKey Key), SsaId> _uses;
    private readonly ImmutableDictionary<BasicBlock, ImmutableDictionary<TrackedKey, SsaId>> _entryVersions;
    private readonly ImmutableDictionary<BasicBlock, ImmutableArray<Phi>> _phis;
    private readonly ImmutableDictionary<TrackedKey, ImmutableArray<SsaId>> _allVersions;
    private readonly ImmutableDictionary<SsaId, IOperation> _defSites;
    private readonly ImmutableDictionary<BasicBlock, ImmutableArray<SsaId>> _unknownVersions;

    internal SsaIndex(
        ImmutableDictionary<IOperation, SsaId> definitions,
        ImmutableDictionary<(IOperation, TrackedKey), SsaId> uses,
        ImmutableDictionary<BasicBlock, ImmutableDictionary<TrackedKey, SsaId>> entryVersions,
        ImmutableDictionary<BasicBlock, ImmutableArray<Phi>> phis,
        ImmutableDictionary<TrackedKey, ImmutableArray<SsaId>> allVersions,
        ImmutableDictionary<BasicBlock, ImmutableArray<SsaId>> unknownVersions)
    {
        _definitions = definitions;
        _uses = uses;
        _entryVersions = entryVersions;
        _phis = phis;
        _allVersions = allVersions;
        _unknownVersions = unknownVersions;
        _defSites = definitions.ToImmutableDictionary(kv => kv.Value, kv => kv.Key);
    }

    public static SsaIndex Empty { get; } = new(
        ImmutableDictionary<IOperation, SsaId>.Empty,
        ImmutableDictionary<(IOperation, TrackedKey), SsaId>.Empty,
        ImmutableDictionary<BasicBlock, ImmutableDictionary<TrackedKey, SsaId>>.Empty,
        ImmutableDictionary<BasicBlock, ImmutableArray<Phi>>.Empty,
        ImmutableDictionary<TrackedKey, ImmutableArray<SsaId>>.Empty,
        ImmutableDictionary<BasicBlock, ImmutableArray<SsaId>>.Empty);

    public SsaId? DefinitionAt(IOperation op)
    {
        ArgumentNullException.ThrowIfNull(op);
        return _definitions.TryGetValue(op, out var id) ? id : null;
    }

    public SsaId? UseAt(IOperation op, TrackedKey key)
    {
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(key);
        return _uses.TryGetValue((op, key), out var id) ? id : null;
    }

    public IReadOnlyDictionary<TrackedKey, SsaId> EntryVersions(BasicBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        return _entryVersions.TryGetValue(block, out var dict)
            ? (IReadOnlyDictionary<TrackedKey, SsaId>)dict
            : ImmutableDictionary<TrackedKey, SsaId>.Empty;
    }

    public IReadOnlyList<Phi> PhisAt(BasicBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        return _phis.TryGetValue(block, out var arr)
            ? (IReadOnlyList<Phi>)arr
            : ImmutableArray<Phi>.Empty;
    }

    public IReadOnlyList<SsaId> AllVersions(TrackedKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _allVersions.TryGetValue(key, out var arr)
            ? (IReadOnlyList<SsaId>)arr
            : ImmutableArray<SsaId>.Empty;
    }

    /// <summary>
    /// The versions that start in <paramref name="block"/> with a value this method does not define:
    /// parameters and fields on entry, fields after foreign code, variables in an exception handler.
    /// A transfer binds them to ⊤ on block entry; left out of the state, they would drop out of a φ join.
    /// </summary>
    public IReadOnlyList<SsaId> UnknownVersionsAt(BasicBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        return _unknownVersions.TryGetValue(block, out var arr)
            ? (IReadOnlyList<SsaId>)arr
            : ImmutableArray<SsaId>.Empty;
    }

    /// <summary>
    /// Returns the defining operation of <paramref name="id"/>, or
    /// <see langword="null"/> for φ-results and entry versions, which have
    /// no defining operation.
    /// </summary>
    public IOperation? DefSiteOf(SsaId id)
    {
        return _defSites.TryGetValue(id, out var op) ? op : null;
    }
}
