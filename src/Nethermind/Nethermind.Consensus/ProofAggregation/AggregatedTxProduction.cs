// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>What block production's builds may do with transactions known only from EIP-8437 proof wrappers.</summary>
public sealed class AggregatedTxProduction
{
    /// <summary>The parent and timestamp of a build whose aggregated transactions could not be proven in time, so that its
    /// rebuild leaves them out; cleared once a build of that block has run.</summary>
    /// <remarks>Keyed to the block, so a rebuild that never runs leaves no other block without them.</remarks>
    public (Hash256 Parent, ulong Timestamp)? ExcludeAggregatedFor { get; set; }

    /// <summary>The statement covering the aggregated transactions a build left out, keyed to that build's block, so that
    /// <see cref="AggregatingBlockImprovementContextFactory"/> rebuilds its payload with them once it is proven.</summary>
    public LeftOutStatement? LeftOut { get; set; }

    /// <summary>Whether <paramref name="header"/>'s build leaves the aggregated transactions out.</summary>
    public bool Excludes(BlockHeader header) => ExcludeAggregatedFor == (header.ParentHash!, header.Timestamp);

    /// <summary>Whether the build of <paramref name="header"/> held aggregated transactions whose proof was not ready, so it
    /// is no valid block and must be rebuilt without them.</summary>
    public bool NeedsRebuild(BlockHeader header) => Excludes(header);

    /// <summary>A statement scheduled for the aggregated transactions left out of the build of a block.</summary>
    public sealed record LeftOutStatement(Hash256 Parent, ulong Timestamp, ValueHash256 DepsHash);
}
