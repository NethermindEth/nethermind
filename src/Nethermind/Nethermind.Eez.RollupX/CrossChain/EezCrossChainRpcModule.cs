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

    [JsonRpcMethod(Description = "How many cross-chain transactions wait for a Sync slot and how many are in one.", IsImplemented = true, IsSharable = true)]
    ResultWrapper<CrossChainQueueStatus> eez_getCrossChainQueueStatus();

    [JsonRpcMethod(Description = "Where a held cross-chain transaction is, or null when the sequencer does not hold it.", IsImplemented = true, IsSharable = true)]
    ResultWrapper<CrossChainTransactionStatus?> eez_getCrossChainTransaction(Hash256 hash);
}

/// <param name="Ready">Whether the sequencer accepts submissions, which it does once something drains the queue.</param>
/// <param name="Queued">Held transactions waiting for a Sync slot.</param>
/// <param name="Composing">Held transactions in a Sync slot that is not settled yet.</param>
public sealed record CrossChainQueueStatus(bool Ready, int Queued, int Composing);

/// <param name="Location"><c>queued</c> or <c>composing</c>.</param>
public sealed record CrossChainTransactionStatus(Hash256 Hash, string Location);

internal sealed class EezCrossChainRpcModule(CrossChainIngress ingress) : IEezCrossChainRpcModule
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

        if (!decoded.IsContractCreation && await ingress.Classify(decoded, CrossChainDirection.Inbound, CancellationToken.None) == false)
            return ResultWrapper<Hash256>.Fail("the transaction makes no cross-chain call on L1; send it to an L1 node instead", ErrorCodes.TransactionRejected);

        CrossChainSubmission submission = await ingress.Hold(decoded, transaction, CrossChainDirection.Inbound, CancellationToken.None);
        return submission.Error is { } error
            ? ResultWrapper<Hash256>.Fail(error, ErrorCodes.TransactionRejected)
            : ResultWrapper<Hash256>.Success(submission.Hash);
    }

    public ResultWrapper<CrossChainQueueStatus> eez_getCrossChainQueueStatus() =>
        ResultWrapper<CrossChainQueueStatus>.Success(new CrossChainQueueStatus(ingress.IsReady, ingress.Pool.Count, ingress.Pool.ClaimedCount));

    public ResultWrapper<CrossChainTransactionStatus?> eez_getCrossChainTransaction(Hash256 hash) =>
        ResultWrapper<CrossChainTransactionStatus?>.Success(ingress.Pool.Locate(hash) switch
        {
            HeldLocation.Queued => new CrossChainTransactionStatus(hash, "queued"),
            HeldLocation.Composing => new CrossChainTransactionStatus(hash, "composing"),
            _ => null,
        });
}
