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
/// The refusal is the transaction processor's (<see cref="ArkivTransactionProcessor.NotTraceable"/>), thrown as a
/// refused transaction; what a client sees is what each method makes of that exception. The block and transaction
/// replays and the single traced calls answer <c>-32000</c> with that message: after "tracing failed: " from the
/// <c>debug_*</c> methods, bare from the <c>trace_*</c> ones and from <c>debug_standardTraceBlockToFile</c> and
/// <c>debug_standardTraceBadBlockToFile</c>. A streamed answer already begun carries it inside: a block trace, an array,
/// as its only entry; a transaction trace as its error, failed, with no steps. <c>debug_traceCallMany</c> answers in one
/// of three ways. Without overrides of a bundle's own, each call comes here, is refused, and is answered inside the
/// result by a failed trace with the call's gas limit and no steps: streamed (struct logs in stream mode), that trace
/// carries the message after "tracing failed: " and <c>-32000</c>; buffered, it carries neither. A bundle with its own
/// <c>blockOverride</c> or <c>stateOverrides</c>, even an empty one, makes the method run every bundle as one
/// simulation, as <c>eth_simulateV1</c> does, which does not come here: the answer, streamed or not, is the top-level
/// error <c>eth_simulateV1</c> gives, <c>-32603</c> "Internal error".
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
