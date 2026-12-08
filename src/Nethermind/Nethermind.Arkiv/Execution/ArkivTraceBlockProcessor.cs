// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Tracing;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;

namespace Nethermind.Arkiv.Execution;

/// <summary>
/// The block processor the <c>debug_*</c> and <c>trace_*</c> modules replay blocks on, registered under
/// <see cref="TransactionTraceModule.BlockProcessorKey"/>: every replay is refused before any of it runs, so the tracer
/// is handed no transaction and no block-level operation (system calls, withdrawals, requests, rewards) and writes no
/// result. An Arkiv transaction is no EVM execution to replay, and a block's outcomes are its import's
/// (<see cref="ArkivBlockProcessor"/>), which a replay does not run.
/// </summary>
/// <remarks>
/// The refusal is the transaction processor's (<see cref="ArkivTransactionProcessor.NotTraceable"/>), raised as a
/// refused transaction, so each method answers with the error it gives a transaction it cannot run: <c>-32000</c> with
/// that message. A streamed block trace, whose answer is an array, carries it as its only entry.
/// </remarks>
public sealed class ArkivTraceBlockProcessor(
    ISpecProvider specProvider,
    IBlockValidator blockValidator,
    IRewardCalculator rewardCalculator,
    IBlockProcessor.IBlockTransactionsExecutor blockTransactionsExecutor,
    IWorldState stateProvider,
    IReceiptStorage receiptStorage,
    IBeaconBlockRootHandler beaconBlockRootHandler,
    IBlockhashStore blockHashStore,
    ILogManager logManager,
    IWithdrawalProcessor withdrawalProcessor,
    IExecutionRequestsProcessor executionRequestsProcessor,
    IBlockAccessListManager balManager)
    : BlockProcessor(
        specProvider,
        blockValidator,
        rewardCalculator,
        blockTransactionsExecutor,
        stateProvider,
        receiptStorage,
        beaconBlockRootHandler,
        blockHashStore,
        logManager,
        withdrawalProcessor,
        executionRequestsProcessor,
        balManager)
{
    public override (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token) =>
        throw new InvalidTransactionException(
            suggestedBlock.Header,
            ArkivTransactionProcessor.NotTraceable,
            TransactionResult.WithDetail(TransactionResult.ErrorType.MalformedTransaction, ArkivTransactionProcessor.NotTraceable));
}
