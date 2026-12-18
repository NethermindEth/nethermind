// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.State;

namespace Nethermind.Eez.CrossChain;

/// <summary>
/// Runs L1 transactions on top of <c>parent</c> as if in <c>target</c>, the L1 block a Sync slot's bundle aims at,
/// over the given state. Each executed transaction stays in the state for the next.
/// </summary>
internal sealed class L1Simulation : IDisposable
{
    private readonly WorldState _state;
    private readonly IDisposable _scope;
    private readonly EthereumTransactionProcessor _processor;

    public L1Simulation(L1SimulationState state, BlockHeader parent, BlockHeader target, ISpecProvider specs, IBlockhashProvider hashes, ILogManager logs)
    {
        _state = new WorldState(state, logs);
        _scope = _state.BeginScope(parent);
        EthereumVirtualMachine machine = new(hashes, specs, logs);
        _processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, specs, _state, machine, new EthereumCodeInfoRepository(_state), logs);
        _processor.SetBlockExecutionContext(new BlockExecutionContext(target, specs.GetSpec(target)));
    }

    public IWorldState State => _state;

    /// <summary>Executes <paramref name="transaction"/> and keeps its changes.</summary>
    /// <exception cref="L1SimulationException">An L1 read failed: the outcome is unknown, not the transaction's fault.</exception>
    public TransactionResult Execute(Transaction transaction, ITxTracer tracer) => _processor.Execute(transaction, tracer);

    public void Dispose() => _scope.Dispose();
}

/// <summary>The L1 block hashes <c>BLOCKHASH</c> reads, over JSON-RPC.</summary>
internal sealed class RpcL1Blockhashes(IJsonRpcClient rpc, TimeSpan readTimeout, CancellationToken token = default) : IBlockhashProvider
{
    private const ulong Window = 256;
    private readonly Dictionary<ulong, Hash256?> _hashes = [];

    public Hash256? GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec)
    {
        if (number >= currentBlock.Number || currentBlock.Number - number > Window) return null;
        if (number + 1 == currentBlock.Number && currentBlock.ParentHash is { } parent) return parent;
        if (_hashes.TryGetValue(number, out Hash256? cached)) return cached;
        Task<BlockHash?> read;
        try
        {
            read = rpc.Post<BlockHash?>("eth_getBlockByNumber", number.ToHexString(true), false);
            if (!read.Wait(readTimeout, token)) throw new L1SimulationException($"eth_getBlockByNumber on L1 took longer than {readTimeout}.");
        }
        catch (Exception e) when (e is not (L1SimulationException or OperationCanceledException))
        {
            throw new L1SimulationException($"eth_getBlockByNumber on L1 failed: {(e as AggregateException)?.InnerException?.Message ?? e.Message}", e);
        }
        Hash256? hash = read.Result?.Hash ?? throw new L1SimulationException($"L1 returned no block {number}.");
        _hashes[number] = hash;
        return hash;
    }

    public Task Prefetch(BlockHeader currentBlock, CancellationToken token) => Task.CompletedTask;

    private readonly struct BlockHash
    {
        public Hash256 Hash { get; init; }
    }
}
