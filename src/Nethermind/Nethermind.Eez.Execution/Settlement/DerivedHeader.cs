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
        Build(parent, spec, context.GasLimit, context.BlockTimeSeconds, beneficiary, extraData);

    /// <inheritdoc cref="Build(BlockHeader, IReleaseSpec, EezSettlementContext, Address, byte[])"/>
    internal static BlockHeader Build(BlockHeader parent, IReleaseSpec spec, ulong gasLimit, ulong blockTimeSeconds, Address beneficiary, byte[] extraData) =>
        BuildCore(parent, spec, gasLimit, Timestamp(parent, blockTimeSeconds), Keccak.Zero, BlobGasCalculator.CalculateExcessBlobGas(parent, spec), beneficiary, extraData);

    /// <summary>The fields every derived header shares; the caller decides the timestamp, prevRandao and excess blob gas.</summary>
    internal static BlockHeader BuildCore(BlockHeader parent, IReleaseSpec spec, ulong gasLimit, ulong timestamp, Hash256 prevRandao, ulong? excessBlobGas,
        Address beneficiary, byte[] extraData) =>
        new(parent.Hash!, Keccak.OfAnEmptySequenceRlp, beneficiary, UInt256.Zero, parent.Number + 1, gasLimit, timestamp, extraData)
        {
            TotalDifficulty = parent.TotalDifficulty,
            MixHash = prevRandao,
            Nonce = 0,
            ParentBeaconBlockRoot = spec.IsBeaconBlockRootAvailable ? Keccak.Zero : null,
            BaseFeePerGas = spec.IsEip1559Enabled ? BaseFeeCalculator.Calculate(parent, spec) : UInt256.Zero,
            ExcessBlobGas = excessBlobGas,
        };

    /// <summary>The withdrawals every derived block carries: none, as an empty list once the fork has them.</summary>
    public static Withdrawal[]? Withdrawals(IReleaseSpec spec) => spec.WithdrawalsEnabled ? [] : null;

    /// <exception cref="EezSettlementException">The header differs from the one derivation builds.</exception>
    public static void Ensure(Block block, BlockHeader parent, IReleaseSpec spec, EezSettlementContext context)
    {
        if (Mismatch(block, parent, spec, context) is { } field)
        {
            throw new EezSettlementException($"Block {block.Number} has {field}, so derivation cannot rebuild it.");
        }
    }

    /// <returns>The first header field that differs from the one derivation builds, or <see langword="null"/> when none does.</returns>
    public static string? Mismatch(Block block, BlockHeader parent, IReleaseSpec spec, EezSettlementContext context)
    {
        BlockHeader header = block.Header;
        BlockHeader derived = Build(parent, spec, context, header.Beneficiary!, header.ExtraData);
        return DerivedFields(header, derived) ?? WithdrawalsMismatch(block, spec) ?? ConsensusFields(header, derived);
    }

    /// <returns>
    /// The first field of <paramref name="header"/> that differs from the one derivation builds, without the withdrawals of the body,
    /// or <see langword="null"/> when none does.
    /// </returns>
    internal static string? HeaderMismatch(BlockHeader header, BlockHeader parent, IReleaseSpec spec, ulong gasLimit, ulong blockTimeSeconds)
    {
        BlockHeader derived = Build(parent, spec, gasLimit, blockTimeSeconds, header.Beneficiary ?? Address.Zero, header.ExtraData);
        return DerivedFields(header, derived) ?? ConsensusFields(header, derived);
    }

    /// <returns>The withdrawals rule <paramref name="block"/> breaks, or <see langword="null"/>: none, as an empty list once the fork has them.</returns>
    public static string? WithdrawalsMismatch(Block block, IReleaseSpec spec) =>
        (Withdrawals(spec) is null ? block.Withdrawals is null : block.Withdrawals is { Length: 0 }) ? null : "withdrawals other than the fork's empty list";

    /// <returns>"proof-of-work fields" when <paramref name="header"/> carries a difficulty, nonce or uncles that <paramref name="expected"/> does not.</returns>
    internal static string? ConsensusFields(BlockHeader header, BlockHeader expected) =>
        header.Difficulty != expected.Difficulty || header.Nonce != expected.Nonce || header.UnclesHash != expected.UnclesHash ? "proof-of-work fields" : null;

    /// <summary>The timestamp derivation gives the child of <paramref name="parent"/>.</summary>
    public static ulong Timestamp(BlockHeader parent, EezSettlementContext context) => Timestamp(parent, context.BlockTimeSeconds);

    internal static ulong Timestamp(BlockHeader parent, ulong blockTimeSeconds) =>
        parent.Timestamp > ulong.MaxValue - blockTimeSeconds ? ulong.MaxValue : parent.Timestamp + blockTimeSeconds;

    private static string? DerivedFields(BlockHeader header, BlockHeader derived) =>
        header.Timestamp != derived.Timestamp ? $"timestamp {header.Timestamp}, not {derived.Timestamp}"
        : header.GasLimit != derived.GasLimit ? $"gas limit {header.GasLimit}, not {derived.GasLimit}"
        : header.MixHash != derived.MixHash ? "a non-zero prevRandao"
        : header.ParentBeaconBlockRoot != derived.ParentBeaconBlockRoot ? "a parent beacon block root other than the fork's zero root"
        : null;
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
    Hash256 Seed(BlockHeader endpoint);
}

/// <summary>The L1 block a settlement landed in, as far as L2 derivation reads it.</summary>
public readonly record struct L1Anchor(ulong Number, Hash256 Hash, ulong Timestamp, Hash256 MixHash)
{
    public Hash256? ParentHash { get; init; }
}
