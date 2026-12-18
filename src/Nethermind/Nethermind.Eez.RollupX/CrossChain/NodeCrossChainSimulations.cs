// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.State;

namespace Nethermind.Eez.CrossChain;

/// <summary>
/// Simulates a Sync slot on the node's own L2 state at the parent and on L1 state read over JSON-RPC at the slot's L1
/// parent, as if in the L1 block the bundle aims at.
/// </summary>
internal sealed class NodeCrossChainSimulations(
    IWorldStateManager worldStates,
    IDerivedHeaderRules headerRules,
    ISpecProvider l2Specs,
    ISpecProvider l1Specs,
    IBlockhashProvider l2Hashes,
    IJsonRpcClient l1,
    Address l1Manager,
    Address l2Manager,
    ulong rollupId,
    Address beneficiary,
    ILogManager logManager) : ICrossChainSimulations
{
    internal const int MaxL1Reads = 20_000;
    internal const int MaxL1ReadsPerTransaction = 2_000;
    internal static readonly TimeSpan L1ReadTimeout = TimeSpan.FromSeconds(2);

    public async Task<CrossChainSimulation> Open(BlockHeader parent, EezL1Block l1Parent, BundleTarget target, Hash256 prevRandao, CancellationToken token)
    {
        L1Head head;
        try
        {
            head = await l1.Post<L1Head?>("eth_getBlockByHash", l1Parent.Hash, false).WaitAsync(L1ReadTimeout, token)
                ?? throw new L1SimulationException($"L1 does not serve block {l1Parent.Hash}.");
        }
        catch (Exception e) when (e is not (L1SimulationException or OperationCanceledException))
        {
            throw new L1SimulationException($"eth_getBlockByHash on L1 failed: {e.Message}", e);
        }

        BlockHeader l1ParentHeader = new(head.ParentHash, Keccak.OfAnEmptySequenceRlp, head.Miner, UInt256.Zero, head.Number, head.GasLimit, head.Timestamp, [])
        {
            StateRoot = head.StateRoot,
            GasUsed = head.GasUsed,
            BaseFeePerGas = head.BaseFeePerGas,
            MixHash = head.MixHash,
            Hash = l1Parent.Hash,
        };
        IReleaseSpec l1Spec = l1Specs.GetSpec(new ForkActivation(target.Block, target.Timestamp));
        BlockHeader l1Target = new(l1Parent.Hash, Keccak.OfAnEmptySequenceRlp, head.Miner, UInt256.Zero, target.Block, head.GasLimit, target.Timestamp, [])
        {
            BaseFeePerGas = BaseFeeCalculator.Calculate(l1ParentHeader, l1Spec),
            MixHash = head.MixHash,
        };
        RpcL1StateReader reader = new(l1, l1Parent.Hash, head.StateRoot, MaxL1Reads, MaxL1ReadsPerTransaction, L1ReadTimeout, token);
        RpcL1Blockhashes l1Hashes = new(l1, L1ReadTimeout, token);
        L1Simulation l1State = new(new L1SimulationState(reader), l1ParentHeader, l1Target, l1Specs, l1Hashes, logManager);

        WorldState l2State = new(worldStates.CreateReadOnlyQueryWorldState(), logManager);
        IDisposable l2Scope = l2State.BeginScope(parent);
        (BlockHeader sync, _) = headerRules.Build(parent, beneficiary, [], prevRandao);
        CrossChainSimulator simulator = new(
            new SimulatedChain("L1", EezConstants.L1RollupId, l1State.State, l1Target, l1Manager, l1Specs, l1Hashes, logManager),
            new SimulatedChain("L2", rollupId, l2State, sync, l2Manager, l2Specs, l2Hashes, logManager), reader);
        return new CrossChainSimulation(simulator, l2Scope, l1State);
    }

    private sealed class L1Head
    {
        public Hash256 ParentHash { get; init; } = null!;
        public Address Miner { get; init; } = Address.Zero;
        public Hash256 StateRoot { get; init; } = null!;
        public ulong Number { get; init; }
        public ulong GasLimit { get; init; }
        public ulong GasUsed { get; init; }
        public ulong Timestamp { get; init; }
        public UInt256 BaseFeePerGas { get; init; }
        public Hash256? MixHash { get; init; }
    }
}
