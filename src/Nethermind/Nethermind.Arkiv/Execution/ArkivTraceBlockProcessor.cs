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
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;

namespace Nethermind.Arkiv.Execution;

/// <summary>Refuses every replay of the <c>debug_*</c> and <c>trace_*</c> modules before any of it runs: an Arkiv transaction is no EVM execution to trace.</summary>
/// <remarks>What a client sees is what each method makes of the exception, mostly <c>-32000</c> with <see cref="ArkivTransactionProcessor.NotTraceable"/>.</remarks>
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
