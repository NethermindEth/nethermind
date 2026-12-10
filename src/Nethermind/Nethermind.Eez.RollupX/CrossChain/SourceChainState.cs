// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.JsonRpc.Client;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.TxPool;

namespace Nethermind.Eez.CrossChain;

/// <summary>The source-chain reads the cross-chain gate makes before it holds a transaction.</summary>
/// <remarks>A read that fails throws <see cref="SourceChainException"/>; the gate refuses the transaction rather than guess.</remarks>
internal interface ISourceChainState
{
    /// <summary>The rules intrinsic gas is priced under.</summary>
    IReleaseSpec Spec { get; }

    Task<UInt256> Balance(Address address, CancellationToken token);

    /// <summary>The sender's nonce including its pending transactions, so a held transaction does not collide with the source mempool.</summary>
    Task<ulong> PendingNonce(Address address, CancellationToken token);

    bool HasPendingNonce(Address address, ulong nonce) => false;

    Task<bool> HasCode(Address address, CancellationToken token);

    /// <summary>The gas limit and the base fee of the chain's latest block, read together.</summary>
    Task<LatestBlock> Latest(CancellationToken token);
}

internal readonly struct LatestBlock
{
    public ulong GasLimit { get; init; }
    public UInt256 BaseFeePerGas { get; init; }
}

internal sealed class SourceChainException(string message) : Exception(message);

/// <summary>The L2 this node sequences, read at its head and its transaction pool.</summary>
internal sealed class LocalSourceState(IBlockTree blockTree, IStateReader state, ITxPool txPool, ISpecProvider specs) : ISourceChainState
{
    public IReleaseSpec Spec => specs.GetSpec(Head);

    private BlockHeader Head => blockTree.Head?.Header ?? throw new SourceChainException("the L2 has no head yet");

    public Task<UInt256> Balance(Address address, CancellationToken token) => Task.FromResult(state.GetBalance(Head, address));

    public Task<ulong> PendingNonce(Address address, CancellationToken token) => Task.FromResult(txPool.GetLatestPendingNonce(address));

    public bool HasPendingNonce(Address address, ulong nonce) =>
        ContainsNonce(txPool.GetPendingTransactionsBySender(address), nonce) ||
        ContainsNonce(txPool.GetPendingLightBlobTransactionsBySender(address), nonce);

    private static bool ContainsNonce(ReadOnlySpan<MempoolTransaction> transactions, ulong nonce)
    {
        foreach (MempoolTransaction pending in transactions)
        {
            Transaction transaction = pending.Transaction;
            if (transaction.Nonce == nonce && !KeyedNonceManager.UsesKeyedNonce(transaction)) return true;
        }
        return false;
    }

    public Task<bool> HasCode(Address address, CancellationToken token) =>
        Task.FromResult(state.GetCodeHash(Head, address) != ValueKeccak.OfAnEmptyString);

    public Task<LatestBlock> Latest(CancellationToken token)
    {
        BlockHeader head = Head;
        return Task.FromResult(new LatestBlock { GasLimit = head.GasLimit, BaseFeePerGas = head.BaseFeePerGas });
    }
}

/// <summary>The L1, read over JSON-RPC at its latest block, and its pending nonces.</summary>
/// <remarks>Both source chains run at least Prague rules (rX:crates/eez-node/src/ingress.rs:221).</remarks>
internal sealed class RpcSourceState(IJsonRpcClient rpc) : ISourceChainState
{
    public IReleaseSpec Spec => Prague.Instance;

    public async Task<UInt256> Balance(Address address, CancellationToken token) =>
        await Read<UInt256?>("eth_getBalance", "balance", token, address, "latest") ?? throw Missing("balance");

    public async Task<ulong> PendingNonce(Address address, CancellationToken token) =>
        await Read<ulong?>("eth_getTransactionCount", "nonce", token, address, "pending") ?? throw Missing("nonce");

    public async Task<bool> HasCode(Address address, CancellationToken token) =>
        (await Read<byte[]?>("eth_getCode", "code", token, address, "latest") ?? throw Missing("code")).Length != 0;

    public async Task<LatestBlock> Latest(CancellationToken token) =>
        await Read<LatestBlock?>("eth_getBlockByNumber", "block", token, "latest", false) ?? throw Missing("block");

    private async Task<T?> Read<T>(string method, string what, CancellationToken token, params object?[] parameters)
    {
        try
        {
            return await rpc.Post<T>(method, parameters).WaitAsync(token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new SourceChainException($"source-chain {what} lookup failed: {e.Message}");
        }
    }

    private static SourceChainException Missing(string what) => new($"source-chain {what} lookup returned nothing");
}
