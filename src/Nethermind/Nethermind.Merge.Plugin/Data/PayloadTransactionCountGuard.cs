// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;

namespace Nethermind.Merge.Plugin.Data;

/// <summary>Rejects a payload carrying more transactions than a child of its parent could hold.</summary>
/// <remarks>
/// Runs before the transactions are decoded, so padding a payload with entries cannot make the node decode them all.
/// The payload's own gas limit cannot bound the count: it is checked against the parent only after decoding.
/// Chains whose gas limit is not bound by <see cref="IReleaseSpec.GasLimitBoundDivisor"/> register <see cref="Disabled"/>.
/// </remarks>
public sealed class PayloadTransactionCountGuard(IBlockTree? blockTree, IPoSSwitcher poSSwitcher)
{
    /// <summary>Gas used by the cheapest transaction on any fork: the base cost halved by the pre-EIP-3529 refund cap.</summary>
    /// <remarks>EIP-2780's lower base cost still sits above it.</remarks>
    internal const ulong MinTransactionGas = GasCostOf.Transaction / 2;

    /// <summary>A guard that permits any count for chains without a parent-relative gas limit bound.</summary>
    public static readonly PayloadTransactionCountGuard Disabled = new(null, NoPoS.Instance);

    /// <summary>Checks whether the payload's transaction count can fit within its parent's gas limit bound.</summary>
    /// <param name="latestValidHash">On rejection, zero for a PoW parent, the parent's hash for a processed PoS parent; otherwise <c>null</c>.</param>
    /// <returns><c>false</c> when the count cannot fit; <c>true</c> when it can, or when the parent is unknown.</returns>
    public bool IsWithinParentGasLimit(ExecutionPayload payload, IReleaseSpec spec, [NotNullWhen(false)] out string? error, out Hash256? latestValidHash) =>
        IsWithinParentGasLimit(payload, spec, out error, out latestValidHash, out _, out _);

    /// <summary>Checks whether the payload's transaction count can fit within its parent's gas limit bound.</summary>
    /// <param name="latestValidHash">On rejection, zero for a PoW parent, the parent's hash for a processed PoS parent; otherwise <c>null</c>.</param>
    /// <param name="isParentUnknown"><c>true</c> when the parent was looked up and not found.</param>
    /// <param name="boundedGasLimit">The payload gas limit, capped at the most the parent allows when the parent is known.</param>
    /// <returns><c>false</c> when the count cannot fit; <c>true</c> when it can, or when the parent is unknown.</returns>
    public bool IsWithinParentGasLimit(ExecutionPayload payload, IReleaseSpec spec, [NotNullWhen(false)] out string? error, out Hash256? latestValidHash, out bool isParentUnknown, out ulong boundedGasLimit)
    {
        error = null;
        latestValidHash = null;
        isParentUnknown = false;
        boundedGasLimit = payload.GasLimit;
        if (blockTree is null || spec.GasLimitBoundDivisor == 0) return true;

        BlockHeader? head = blockTree.Head?.Header;
        BlockHeader? parent = head?.Hash is { } hash && hash != Keccak.Zero && hash == payload.ParentHash
            ? head
            : blockTree.FindHeader(payload.ParentHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing);
        if (parent is null)
        {
            isParentUnknown = true;
            return true;
        }

        UInt128 maxGasLimit = GetMaxGasLimit(parent, spec, payload.BlockNumber);
        boundedGasLimit = Min(maxGasLimit, payload.GasLimit);
        UInt128 maxTransactions = maxGasLimit / MinTransactionGas;
        if ((UInt128)payload.Transactions.Length <= maxTransactions) return true;

        error = $"Transaction count {payload.Transactions.Length} exceeds {maxTransactions}, the most the parent gas limit allows";
        latestValidHash = GetLatestValidHashOfInvalidChild(blockTree, parent, payload.ParentHash);
        return false;
    }

    public Hash256? GetLatestValidHashOfInvalidChild(Hash256 parentHash)
    {
        BlockHeader? parent = blockTree?.FindHeader(parentHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing);
        return parent is null ? null : GetLatestValidHashOfInvalidChild(blockTree!, parent, parentHash);
    }

    private Hash256? GetLatestValidHashOfInvalidChild(IBlockTree tree, BlockHeader parent, Hash256 parentHash)
    {
        // Paris reports a PoW latest valid ancestor as zero.
        if (!poSSwitcher.IsPostMerge(parent)) return Keccak.Zero;
        return tree.WasProcessed(parent.Number, parentHash) ? parentHash : null;
    }

    /// <summary>Caps <paramref name="gasLimit"/> at the most a child of <paramref name="parent"/> can have.</summary>
    public static ulong GetParentBoundedGasLimit(ulong gasLimit, BlockHeader parent, IReleaseSpec spec, ulong blockNumber) =>
        spec.GasLimitBoundDivisor == 0 ? gasLimit : Min(GetMaxGasLimit(parent, spec, blockNumber), gasLimit);

    private static UInt128 GetMaxGasLimit(BlockHeader parent, IReleaseSpec spec, ulong blockNumber)
    {
        // The fork-block elasticity jump mirrors Eip1559GasLimitAdjuster; UInt128 because hive sets parent gas limits up to ulong.MaxValue.
        UInt128 gasLimit = parent.GasLimit;
        if (spec.Eip1559TransitionBlock == blockNumber) gasLimit *= spec.ElasticityMultiplier;
        return gasLimit + gasLimit / spec.GasLimitBoundDivisor;
    }

    private static ulong Min(UInt128 maxGasLimit, ulong gasLimit) => maxGasLimit < gasLimit ? (ulong)maxGasLimit : gasLimit;
}
