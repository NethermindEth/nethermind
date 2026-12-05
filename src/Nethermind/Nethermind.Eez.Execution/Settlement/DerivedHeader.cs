// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// The header fields derivation computes instead of reading them from DA: a follower rebuilds every block from its
/// parent, the DA's beneficiary and extra data, and fixed rollup parameters. A block whose header differs settles a
/// hash no follower can derive, so it must not be attested. The follower builds from <see cref="Build"/> and the
/// attester checks against it, so both apply the same rules.
/// </summary>
/// <remarks>The block validator already ties the base fee, blob gas, number and parent hash to the parent.</remarks>
public static class DerivedHeader
{
    /// <summary>The header derivation builds on <paramref name="parent"/>, before execution fills in its roots and gas.</summary>
    /// <remarks>Carries the parent's total difficulty, which a zero difficulty leaves unchanged, so a block built on it can be processed.</remarks>
    public static BlockHeader Build(BlockHeader parent, IReleaseSpec spec, EezSettlementContext context, Address beneficiary, byte[] extraData) =>
        new(parent.Hash!, Keccak.OfAnEmptySequenceRlp, beneficiary, UInt256.Zero, parent.Number + 1, context.GasLimit, Timestamp(parent, context), extraData)
        {
            TotalDifficulty = parent.TotalDifficulty,
            MixHash = Keccak.Zero,
            Nonce = 0,
            ParentBeaconBlockRoot = spec.IsBeaconBlockRootAvailable ? Keccak.Zero : null,
            BaseFeePerGas = spec.IsEip1559Enabled ? BaseFeeCalculator.Calculate(parent, spec) : UInt256.Zero,
            ExcessBlobGas = BlobGasCalculator.CalculateExcessBlobGas(parent, spec),
        };

    /// <summary>The withdrawals every derived block carries: none, as an empty list once the fork has them.</summary>
    public static Withdrawal[]? Withdrawals(IReleaseSpec spec) => spec.WithdrawalsEnabled ? [] : null;

    public static void Ensure(Block block, BlockHeader parent, IReleaseSpec spec, EezSettlementContext context)
    {
        if (Mismatch(block, parent, spec, context) is { } field)
        {
            throw new EezSettlementException($"Block {block.Number} has {field}, so derivation cannot rebuild it.");
        }
    }

    public static string? Mismatch(Block block, BlockHeader parent, IReleaseSpec spec, EezSettlementContext context)
    {
        BlockHeader header = block.Header;
        BlockHeader derived = Build(parent, spec, context, header.Beneficiary!, header.ExtraData);
        bool derivedWithdrawals = Withdrawals(spec) is null ? block.Withdrawals is null : block.Withdrawals is { Length: 0 };
        return header.Timestamp != derived.Timestamp ? $"timestamp {header.Timestamp}, not {derived.Timestamp}"
            : header.GasLimit != derived.GasLimit ? $"gas limit {header.GasLimit}, not {derived.GasLimit}"
            : header.MixHash != derived.MixHash ? "a non-zero prevRandao"
            : header.ParentBeaconBlockRoot != derived.ParentBeaconBlockRoot ? "a parent beacon block root other than the fork's zero root"
            : !derivedWithdrawals ? "withdrawals other than the fork's empty list"
            : header.Difficulty != derived.Difficulty || header.Nonce != derived.Nonce || header.UnclesHash != derived.UnclesHash ? "proof-of-work fields"
            : null;
    }

    public static ulong Timestamp(BlockHeader parent, EezSettlementContext context) =>
        parent.Timestamp > ulong.MaxValue - context.BlockTimeSeconds ? ulong.MaxValue : parent.Timestamp + context.BlockTimeSeconds;
}

public sealed class Rollup0HeaderRules(ISpecProvider specProvider, EezSettlementContext context) : IDerivedHeaderRules
{
    public (BlockHeader Header, IReleaseSpec Spec) Build(BlockHeader parent, Address beneficiary, byte[] extraData, Hash256 prevRandao)
    {
        IReleaseSpec spec = specProvider.GetSpec(parent.Number + 1, DerivedHeader.Timestamp(parent, context));
        return (DerivedHeader.Build(parent, spec, context, beneficiary, extraData), spec);
    }

    public Withdrawal[]? Withdrawals(IReleaseSpec spec) => DerivedHeader.Withdrawals(spec);

    public string? Mismatch(Block block, BlockHeader parent) => DerivedHeader.Mismatch(block, parent, specProvider.GetSpec(block.Header), context);

    public Hash256 Seed(BlockHeader endpoint, L1Anchor? settling, Hash256? previousSeed = null) => Keccak.Zero;
}

/// <summary>
/// The header fields an EEZ chain derives for a block instead of reading them from DA. A follower rebuilds every block
/// with them, the sequencer builds with them, and a block whose header differs is never kept as a derived block.
/// </summary>
public interface IDerivedHeaderRules
{
    /// <summary>The child of <paramref name="parent"/> before execution fills in its roots and gas, and the spec it runs under.</summary>
    (BlockHeader Header, IReleaseSpec Spec) Build(BlockHeader parent, Address beneficiary, byte[] extraData, Hash256 prevRandao);

    Withdrawal[]? Withdrawals(IReleaseSpec spec);

    string? Mismatch(Block block, BlockHeader parent);

    /// <summary>The prevRandao of the blocks after a settled endpoint, until the next one.</summary>
    /// <param name="settling">The L1 block that settled <paramref name="endpoint"/>; <see langword="null"/> for genesis.</param>
    Hash256 Seed(BlockHeader endpoint, L1Anchor? settling, Hash256? previousSeed = null);
}

/// <summary>The L1 block a settlement landed in, as far as L2 derivation reads it.</summary>
public readonly record struct L1Anchor(ulong Number, Hash256 Hash, ulong Timestamp, Hash256 MixHash)
{
    public Hash256? ParentHash { get; init; }
}
