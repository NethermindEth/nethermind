// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.CrossChain;

/// <summary>Cross-chain submission and queue status on a RollupX sequencer.</summary>
/// <remarks>
/// L2 transactions also enter through <c>eth_sendRawTransaction</c>. The operator serves this module on a URL of its own, as upstream serves
/// its cross-chain fronts on their own ports (rX:crates/eez-node/src/ingress.rs:550-674 and rX:crates/eez-node/src/queue_rpc.rs).
/// </remarks>
[RpcModule(ModuleName)]
public interface IEezCrossChainRpcModule : IRpcModule
{
    public const string ModuleName = "eez";

    [JsonRpcMethod(Description = "Holds a signed L1 transaction that calls a cross-chain proxy for the next Sync slot, after checking it on L1. " +
        "Returns its hash.", IsImplemented = true, IsSharable = true)]
    Task<ResultWrapper<Hash256>> eez_sendRawCrossChainTransaction(byte[] transaction);

    [JsonRpcMethod(Description = "How many cross-chain transactions wait for a Sync slot, how many are in one, and the Sync block not settled yet.", IsImplemented = true, IsSharable = true)]
    ResultWrapper<CrossChainQueueStatus> eez_getCrossChainQueueStatus();

    [JsonRpcMethod(Description = "Where a cross-chain transaction is, what its failed attempts cost, and why it left the pool, " +
        "or null when the sequencer never held it or forgot it.", IsImplemented = true, IsSharable = true)]
    ResultWrapper<CrossChainTransactionStatus?> eez_getCrossChainTransaction(Hash256 hash);
}

/// <param name="Ready">Whether the sequencer accepts submissions, which it does once something drains the queue.</param>
/// <param name="Queued">Held transactions waiting for a Sync slot.</param>
/// <param name="Composing">Held transactions in a Sync slot that is not settled yet.</param>
/// <param name="OpenSyncBlock">The Sync block with cross-chain groups that is not settled yet, if any.</param>
public sealed record CrossChainQueueStatus(bool Ready, int Queued, int Composing, ulong? OpenSyncBlock = null);

/// <param name="Location">
/// <c>queued</c> or <c>composing</c> while held; <c>settled</c>, <c>rejected</c>, <c>attemptsExhausted</c> or
/// <c>nonceGap</c> after it left the pool. Only the latest <see cref="HeldPool.TerminalHistory"/> departures are kept.
/// </param>
/// <param name="Attempts">Failed settlement episodes charged to it.</param>
/// <param name="ExcludedSlots">Target slots built without its bundle.</param>
/// <param name="SyncBlock">The Sync block that carries it while composing, or that settled it.</param>
public sealed record CrossChainTransactionStatus(Hash256 Hash, string Location, int Attempts = 0, int ExcludedSlots = 0, ulong? SyncBlock = null);

internal sealed class EezCrossChainRpcModule(CrossChainIngress ingress, IRollupXCrossChain? crossChain = null) : IEezCrossChainRpcModule
{
    public async Task<ResultWrapper<Hash256>> eez_sendRawCrossChainTransaction(byte[] transaction)
    {
        Transaction? decoded;
        try
        {
            decoded = Rlp.Decode<Transaction>(transaction, RlpBehaviors.SkipTypedWrapping);
        }
        catch (Exception e) when (e is RlpReaderException or ArgumentException)
        {
            return ResultWrapper<Hash256>.Fail($"invalid transaction encoding: {e.Message}", ErrorCodes.InvalidInput);
        }

        if (decoded is null) return ResultWrapper<Hash256>.Fail("invalid transaction encoding: no transaction", ErrorCodes.InvalidInput);
        if ((ingress.Precheck(decoded, CrossChainDirection.Inbound) ?? await ingress.CheckFunds(decoded, CrossChainDirection.Inbound, CancellationToken.None)) is { } refused)
            return ResultWrapper<Hash256>.Fail(refused, ErrorCodes.TransactionRejected);

        if (!decoded.IsContractCreation && await ingress.Classify(decoded, CrossChainDirection.Inbound, CancellationToken.None) == false)
            return ResultWrapper<Hash256>.Fail("the transaction makes no cross-chain call on L1; send it to an L1 node instead", ErrorCodes.TransactionRejected);

        CrossChainSubmission submission = await ingress.Hold(decoded, transaction, CrossChainDirection.Inbound, CancellationToken.None);
        return submission.Error is { } error
            ? ResultWrapper<Hash256>.Fail(error, ErrorCodes.TransactionRejected)
            : ResultWrapper<Hash256>.Success(submission.Hash);
    }

    public ResultWrapper<CrossChainQueueStatus> eez_getCrossChainQueueStatus() =>
        ResultWrapper<CrossChainQueueStatus>.Success(new CrossChainQueueStatus(ingress.IsReady, ingress.Pool.Count, ingress.Pool.ClaimedCount, crossChain?.Current?.Height));

    public ResultWrapper<CrossChainTransactionStatus?> eez_getCrossChainTransaction(Hash256 hash)
    {
        if (ingress.Pool.Status(hash) is not { } status) return ResultWrapper<CrossChainTransactionStatus?>.Success(null);

        string location = status.Location switch
        {
            HeldLocation.Queued => "queued",
            HeldLocation.Composing => "composing",
            _ => status.Terminal!.Reason switch
            {
                HeldTerminalReason.Settled => "settled",
                HeldTerminalReason.Rejected => "rejected",
                HeldTerminalReason.AttemptsExhausted => "attemptsExhausted",
                _ => "nonceGap",
            },
        };
        ulong? syncBlock = status.Location == HeldLocation.Composing && crossChain?.Current is { } open && Carries(open, hash) ? open.Height : status.Terminal?.SyncBlock;
        return ResultWrapper<CrossChainTransactionStatus?>.Success(new CrossChainTransactionStatus(hash, location, status.Attempts, status.ExcludedSlots, syncBlock));
    }

    private static bool Carries(CrossChainAttempt attempt, Hash256 hash)
    {
        foreach (HeldTransaction source in attempt.Content.Sources)
        {
            if (source.Hash == hash) return true;
        }

        return false;
    }
}
