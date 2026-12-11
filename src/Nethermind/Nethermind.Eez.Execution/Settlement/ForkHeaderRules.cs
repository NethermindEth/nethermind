// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Specs;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// The derived header of a chain that continues another chain at a fork block: the child of the fork block is the
/// <see cref="ForkFirstBlock"/>, every later block follows the rollup0 rules, and every era block carries its slot's timestamp on the
/// era grid, whatever its parent carries, and no withdrawals and no requests. These rules decide every block's prevRandao: the fork block's for the first era block, the rollup0 seed, zero, after it.
/// Era blocks carry the Rollup0 gas limit and the era grid's block interval; the node and the attester refuse a configuration that
/// disagrees with them.
/// </summary>
public sealed class ForkHeaderRules(ISpecProvider specProvider, EezChainRules rules) : IDerivedHeaderRules
{
    private readonly ForkAnchor _fork = rules.Fork ?? throw new ArgumentException("Fork header rules need a chain with a fork block.", nameof(rules));
    private const ulong GasLimit = EezChainRules.Rollup0BlockGasLimit;
    private const ulong BlockTimeSeconds = ForkAnchor.BlockIntervalSeconds;

    /// <param name="prevRandao">Not used: the fork block decides the first era block's, rollup0 every later one's.</param>
    /// <exception cref="EezSettlementException">The parent is at the fork block's height but is not the fork block.</exception>
    public (BlockHeader Header, IReleaseSpec Spec) Build(BlockHeader parent, Address beneficiary, byte[] extraData, Hash256 prevRandao)
    {
        if (parent.Number != _fork.Number)
        {
            IReleaseSpec eraSpec = specProvider.GetSpec(parent.Number + 1, DerivedHeader.Timestamp(parent, BlockTimeSeconds));
            return (DerivedHeader.Build(parent, eraSpec, GasLimit, BlockTimeSeconds, beneficiary, extraData), eraSpec);
        }

        if (parent.Hash != _fork.Hash)
        {
            throw new EezSettlementException($"Block {parent.Hash} at height {parent.Number} is not the fork block {_fork.Hash}.");
        }

        IReleaseSpec spec = specProvider.GetSpec(_fork.FirstEraNumber, _fork.FirstEraTimestamp);
        return (ForkFirstBlock.Build(parent, _fork, spec, GasLimit, beneficiary, extraData), spec);
    }

    public Withdrawal[]? Withdrawals(IReleaseSpec spec) => DerivedHeader.Withdrawals(spec);

    public string? Mismatch(Block block, BlockHeader parent)
    {
        IReleaseSpec spec = specProvider.GetSpec(block.Header);
        return HeaderMismatch(block.Header, parent, spec) ?? DerivedHeader.WithdrawalsMismatch(block, spec);
    }

    /// <returns>The first field of the era header <paramref name="header"/> that these rules do not give it, or <see langword="null"/>.</returns>
    /// <remarks>The header validator calls it for every era header it validates with its parent, so the node and settlement agree.</remarks>
    public string? HeaderMismatch(BlockHeader header, BlockHeader parent) => HeaderMismatch(header, parent, specProvider.GetSpec(header));

    private string? HeaderMismatch(BlockHeader header, BlockHeader parent, IReleaseSpec spec) =>
        (header.Number == _fork.FirstEraNumber
            ? ForkFirstBlock.Mismatch(header, parent, _fork, spec, GasLimit)
            : DerivedHeader.HeaderMismatch(header, parent, spec, GasLimit, BlockTimeSeconds))
        ?? GridMismatch(header)
        ?? (spec.WithdrawalsEnabled && header.WithdrawalsRoot != Keccak.EmptyTreeHash ? "a withdrawals root other than the empty root"
            : spec.RequestsEnabled && header.RequestsHash != ExecutionRequestExtensions.EmptyRequestsHash ? "a requests hash other than the empty one"
            : null);

    /// <returns>The era grid timestamp rule <paramref name="header"/> breaks, or <see langword="null"/>; it needs no parent.</returns>
    public string? GridMismatch(BlockHeader header) =>
        header.Timestamp != _fork.Timestamp(header.Number) ? $"timestamp {header.Timestamp}, not its slot's {_fork.Timestamp(header.Number)}" : null;

    /// <summary>Era blocks carry no randomness after the first: their prevRandao is zero, as rollup0's.</summary>
    public Hash256 Seed(BlockHeader endpoint) => Keccak.Zero;
}
