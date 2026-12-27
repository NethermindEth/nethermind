// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Find;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Int256;

namespace Nethermind.Eez;

/// <summary>
/// The head spec of a fork chain. While the fork block is the head, it is the spec of the first era block, so the pool refuses what
/// era blocks cannot include as soon as the fork block is the head. The fork block itself keeps its legacy spec for every other reader.
/// </summary>
internal sealed class ForkHeadSpecProvider(IChainHeadSpecProvider inner, IBlockFinder blockFinder, ForkAnchor fork) : IChainHeadSpecProvider
{
    private readonly ForkActivation _firstEraBlock = new(fork.FirstEraNumber, fork.FirstEraTimestamp);

    public IReleaseSpec GetCurrentHeadSpec() =>
        blockFinder.FindBestSuggestedHeader()?.Number == fork.Number ? inner.GetSpec(_firstEraBlock) : inner.GetCurrentHeadSpec();

    public void UpdateMergeTransitionInfo(ulong? blockNumber, UInt256? terminalTotalDifficulty = null) =>
        inner.UpdateMergeTransitionInfo(blockNumber, terminalTotalDifficulty);

    public ForkActivation? MergeBlockNumber => inner.MergeBlockNumber;
    public ulong TimestampFork => inner.TimestampFork;
    public UInt256? TerminalTotalDifficulty => inner.TerminalTotalDifficulty;
    public IReleaseSpec GenesisSpec => inner.GenesisSpec;
    public bool GenesisStateUnavailable => inner.GenesisStateUnavailable;
    public IReleaseSpec GetSpec(ForkActivation forkActivation) => inner.GetSpec(forkActivation);
    public ulong? DaoBlockNumber => inner.DaoBlockNumber;
    public ulong? BeaconChainGenesisTimestamp => inner.BeaconChainGenesisTimestamp;
    public ulong NetworkId => inner.NetworkId;
    public ulong ChainId => inner.ChainId;
    public string SealEngine => inner.SealEngine;
    public ForkActivation[] TransitionActivations => inner.TransitionActivations;
}
