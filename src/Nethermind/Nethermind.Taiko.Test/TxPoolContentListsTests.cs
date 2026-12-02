// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Find;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Taiko.Rpc;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Core;
using System.Collections.Generic;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Core.Crypto;
using Nethermind.Evm.Tracing;
using Nethermind.Evm;
using System.Collections;
using System.Linq;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Taiko.Test;

public class TxPoolContentListsTests
{
    [TestCaseSource(nameof(FinalizingTests))]
    public int[][] Test_TxLists_AreConstructed(
        Dictionary<AddressAsKey, MempoolTransaction[]> transactions,
        Address[]? localAccounts,
        ulong blockGasLimit,
        ulong maxBytesPerTxList,
        int maxTransactionsLists)
    {
        ITxPool txPool = Substitute.For<ITxPool>();
        txPool.GetPendingTransactionsBySender().ReturnsForAnyArgs(transactions);

        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        Block block = Build.A.Block.WithHeader(Build.A.BlockHeader.WithGasLimit(blockGasLimit).TestObject).TestObject;
        blockFinder.Head.Returns(block);

        BlockExecutionContext? currentContext = null;
        ITransactionProcessor transactionProcessor = Substitute.For<ITransactionProcessor>();
        transactionProcessor.When(static (x) => x.SetBlockExecutionContext(Arg.Any<BlockExecutionContext>()))
            .Do(info =>
            {
                currentContext = ((BlockExecutionContext)info[0]);
                currentContext.Value.Header.GasUsed += Transaction.BaseTxGasCost;
            });

        transactionProcessor.Execute(Arg.Any<Transaction>(), Arg.Any<ITxTracer>())
            .Returns(info =>
            {
                if (currentContext!.Value.Header.GasUsed <= currentContext.Value.Header.GasLimit)
                    return TransactionResult.Ok;

                currentContext.Value.Header.GasUsed -= Transaction.BaseTxGasCost;
                return TransactionResult.BlockGasLimitExceeded;
            });

        IReadOnlyTxProcessingScope scope = Substitute.For<IReadOnlyTxProcessingScope>();
        scope.TransactionProcessor.Returns(transactionProcessor);

        IShareableTxProcessorSource shareableTxProcessor = Substitute.For<IShareableTxProcessorSource>();
        shareableTxProcessor.TryBuild(Arg.Any<BlockHeader?>(), out Arg.Any<IReadOnlyTxProcessingScope?>()).Returns(call => call.Succeed(1, scope));

        TaikoEngineRpcModule taikoAuthRpcModule = CreateRpcModule(txPool, blockFinder, shareableTxProcessor);

        ResultWrapper<PreBuiltTxList[]?> result = taikoAuthRpcModule.taikoAuth_txPoolContent(
            Address.Zero,
            7,
            blockGasLimit,
            maxBytesPerTxList,
            localAccounts,
            maxTransactionsLists);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Is.Not.Null);
        }

        return result.Data!.Select(static list => list.TxList.OfType<EIP1559TransactionForRpc>().Select(static tx => (int)tx.Input![0]).ToArray()).ToArray();
    }

    public static IEnumerable FinalizingTests
    {
        get
        {
            static object[] MakeTestData(Dictionary<int, int[]> txs, int[] localAccounts, ulong blockGasLimit, ulong maxBytesPerTxList, int maxTransactionsLists) =>
                [
                    txs.ToDictionary(
                        static kv => (AddressAsKey)Build.An.Address.FromNumber(kv.Key).TestObject,
                        static kv => kv.Value.Select(static txId =>
                            (MempoolTransaction)Build.A.Transaction.WithType(TxType.EIP1559).WithMaxFeePerGas(7).WithNonce(1).WithValue(1).WithGasPrice(20).WithData([(byte)txId]).SignedAndResolved().TestObject
                        ).ToArray()),
                    localAccounts.Select(static a => Build.An.Address.FromNumber(a).TestObject).ToArray(),
                    blockGasLimit,
                    maxBytesPerTxList,
                    maxTransactionsLists
                ];

            yield return new TestCaseData(args: MakeTestData(new Dictionary<int, int[]> { { 1, [1] }, { 2, [2] }, { 3, [3] } }, [], 2 * Transaction.BaseTxGasCost, 1000, 2))
            {
                TestName = "Splits in lists",
                ExpectedResult = new int[][] { [1, 2], [3] },
            };
            yield return new TestCaseData(args: MakeTestData(new Dictionary<int, int[]> { { 1, [1] }, { 2, [2] }, { 3, [3] } }, [], 2 * Transaction.BaseTxGasCost, 1000, 1))
            {
                TestName = "Does not generate more lists than requested",
                ExpectedResult = new int[][] { [1, 2] },
            };
            yield return new TestCaseData(args: MakeTestData(new Dictionary<int, int[]> { { 1, [1] }, { 2, [2] }, { 3, [3] } }, [2], 10 * Transaction.BaseTxGasCost, 1000, 1))
            {
                TestName = "Local accounts are in priority",
                ExpectedResult = new int[][] { [2, 1, 3] },
            };
            yield return new TestCaseData(args: MakeTestData(new Dictionary<int, int[]> { { 1, [1] }, { 2, [20, 21] }, { 3, [3] }, { 4, [40, 41] } }, [2, 4], 10 * Transaction.BaseTxGasCost, 1000, 1))
            {
                TestName = "Several local accounts are in priority",
                ExpectedResult = new int[][] { [20, 21, 40, 41, 1, 3] },
            };

            yield return new TestCaseData(args: MakeTestData(new Dictionary<int, int[]> { { 1, [1] }, { 2, [2] }, { 3, [3] } }, [], 10 * Transaction.BaseTxGasCost, 120, 1))
            {
                TestName = "Considers compressed tx list size limit",
                ExpectedResult = new int[][] { [1] },
            };
        }
    }

    [TestCase(10UL, 0)]
    [TestCase(0UL, 1)]
    public void MaxGasLimitRatio_FiltersHighGasLimitTransactions(ulong maxGasLimitRatio, int expectedTxCount)
    {
        Transaction tx = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithMaxFeePerGas(100)
            .WithGasLimit(2_100_000)  // 100x the actual gas used for this transaction
            .WithNonce(1)
            .SignedAndResolved()
            .TestObject;

        ITxPool txPool = Substitute.For<ITxPool>();
        txPool.GetPendingTransactionsBySender().Returns(new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            { tx.SenderAddress!, [tx] }
        });

        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        Block block = Build.A.Block.WithHeader(Build.A.BlockHeader.WithGasLimit(30_000_000).TestObject).TestObject;
        blockFinder.Head.Returns(block);

        ITransactionProcessor transactionProcessor = Substitute.For<ITransactionProcessor>();
        transactionProcessor.Execute(Arg.Any<Transaction>(), Arg.Any<ITxTracer>())
            .Returns(call =>
            {
                call.Arg<Transaction>().SpentGas = 21_000;
                return TransactionResult.Ok;
            });

        IReadOnlyTxProcessingScope scope = Substitute.For<IReadOnlyTxProcessingScope>();
        scope.TransactionProcessor.Returns(transactionProcessor);

        IShareableTxProcessorSource shareableTxProcessor = Substitute.For<IShareableTxProcessorSource>();
        shareableTxProcessor.TryBuild(Arg.Any<BlockHeader?>(), out Arg.Any<IReadOnlyTxProcessingScope?>()).Returns(call => call.Succeed(1, scope));

        TaikoEngineRpcModule rpcModule = CreateRpcModule(txPool, blockFinder, shareableTxProcessor,
            new Config.SurgeConfig { MaxGasLimitRatio = maxGasLimitRatio });

        ResultWrapper<PreBuiltTxList[]?> result = rpcModule.taikoAuth_txPoolContent(
            Address.Zero, 1, 30_000_000, 100_000, null, 10);

        Assert.That(result.Result, Is.EqualTo(Result.Success));
        int totalTxCount = result.Data?.Sum(list => list.TxList.Length) ?? 0;
        Assert.That(totalTxCount, Is.EqualTo(expectedTxCount));
    }

    [TestCase(21_000UL, 120, 0UL, 2, TestName = "Batch is full by bytes")]
    [TestCase(2_100_000UL, 100_000, 10UL, 1, TestName = "Surge filter rejects transaction")]
    public void GasUsed_IsNotInflated_WhenTxIsRejectedAfterExecution(
        ulong tx1GasLimit, int maxBytesPerTxList,
        ulong surgeMaxGasLimitRatio, int expectedBatchCount)
    {
        // tx1 is rejected after successful execution, tx2 is accepted
        Transaction tx1 = Build.A.Transaction
            .WithType(TxType.EIP1559).WithMaxFeePerGas(100)
            .WithGasLimit(tx1GasLimit).WithNonce(1)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction tx2 = Build.A.Transaction
            .WithType(TxType.EIP1559).WithMaxFeePerGas(100)
            .WithGasLimit(21_000).WithNonce(1)
            .SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        ITxPool txPool = Substitute.For<ITxPool>();
        txPool.GetPendingTransactionsBySender().ReturnsForAnyArgs(new Dictionary<AddressAsKey, MempoolTransaction[]>
        {
            { tx1.SenderAddress!, [tx1] },
            { tx2.SenderAddress!, [tx2] },
        });

        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        Block block = Build.A.Block.WithHeader(Build.A.BlockHeader.WithGasLimit(30_000_000).TestObject).TestObject;
        blockFinder.Head.Returns(block);

        BlockExecutionContext? currentContext = null;
        ITransactionProcessor transactionProcessor = Substitute.For<ITransactionProcessor>();
        transactionProcessor.When(static x => x.SetBlockExecutionContext(Arg.Any<BlockExecutionContext>()))
            .Do(info =>
            {
                currentContext = (BlockExecutionContext)info[0];
                currentContext.Value.Header.GasUsed += Transaction.BaseTxGasCost;
            });
        transactionProcessor.Execute(Arg.Any<Transaction>(), Arg.Any<ITxTracer>())
            .Returns(static call =>
            {
                call.Arg<Transaction>().SpentGas = 21_000;
                return TransactionResult.Ok;
            });

        IReadOnlyTxProcessingScope scope = Substitute.For<IReadOnlyTxProcessingScope>();
        scope.TransactionProcessor.Returns(transactionProcessor);

        IShareableTxProcessorSource shareableTxProcessor = Substitute.For<IShareableTxProcessorSource>();
        shareableTxProcessor.TryBuild(Arg.Any<BlockHeader?>(), out Arg.Any<IReadOnlyTxProcessingScope?>()).Returns(call => call.Succeed(1, scope));

        TaikoEngineRpcModule rpcModule = CreateRpcModule(txPool, blockFinder, shareableTxProcessor,
            new Config.SurgeConfig { MaxGasLimitRatio = surgeMaxGasLimitRatio });

        ResultWrapper<PreBuiltTxList[]?> result = rpcModule.taikoAuth_txPoolContent(
            Address.Zero, 1, 30_000_000, (ulong)maxBytesPerTxList, null, 10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result, Is.EqualTo(Result.Success));
            Assert.That(result.Data, Has.Length.EqualTo(expectedBatchCount));
        }
        Assert.That(result.Data![0].EstimatedGasUsed, Is.EqualTo((ulong)Transaction.BaseTxGasCost));
    }

    private static TaikoEngineRpcModule CreateRpcModule(
        ITxPool txPool,
        IBlockFinder blockFinder,
        IShareableTxProcessorSource shareableTxProcessor,
        Config.ISurgeConfig? surgeConfig = null) => new(
            Substitute.For<IAsyncHandler<byte[], ExecutionPayload?>>(),
            Substitute.For<IAsyncHandler<byte[], GetPayloadV2Result?>>(),
            Substitute.For<IAsyncHandler<byte[], GetPayloadV3Result?>>(),
            Substitute.For<IAsyncHandler<byte[], GetPayloadV4Result?>>(),
            Substitute.For<IAsyncHandler<byte[], GetPayloadV5Result?>>(),
            Substitute.For<IAsyncHandler<byte[], GetPayloadV6Result?>>(),
            Substitute.For<IAsyncHandler<byte[], GetPayloadV8Result?>>(),
            Substitute.For<IAsyncHandler<ExecutionPayload, PayloadStatusV1>>(),
            Substitute.For<IForkchoiceUpdatedHandler>(),
            Substitute.For<IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV1Result?>>>(),
            Substitute.For<IGetPayloadBodiesByRangeV1Handler>(),
            Substitute.For<IHandler<TransitionConfigurationV1, TransitionConfigurationV1>>(),
            Substitute.For<IHandler<HashSet<string>, IReadOnlyList<string>>>(),
            Substitute.For<IAsyncHandler<byte[][], IReadOnlyList<BlobAndProofV1?>>>(),
            Substitute.For<IAsyncHandler<GetBlobsHandlerV2Request, IReadOnlyList<BlobAndProofV2?>?>>(),
            Substitute.For<IAsyncHandler<GetBlobsHandlerV4Request, IReadOnlyList<BlobCellsAndProofs?>?>>(),
            Substitute.For<IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV2Result?>>>(),
            Substitute.For<IGetPayloadBodiesByRangeV2Handler>(),
            Substitute.For<IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV3Result?>>>(),
            Substitute.For<IGetPayloadBodiesByRangeV3Handler>(),
            Substitute.For<IHandler<Hash256?, InclusionListBytes>>(),
            Substitute.For<Nethermind.Consensus.Transactions.IInclusionListTxSource>(),
            Substitute.For<IInclusionListComplianceEvaluator>(),
            Substitute.For<IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV3>, NewPayloadWithWitnessV1Result>>(),
            Substitute.For<IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV4>, NewPayloadWithWitnessV1Result>>(),
            Substitute.For<IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result>>(),
            Substitute.For<IEngineRequestsTracker>(),
            Substitute.For<IBlobCustodyTracker>(),
            Substitute.For<ISpecProvider>(),
            null!,
            Substitute.For<Nethermind.Consensus.Processing.IBlockProcessingQueue>(),
            Substitute.For<ILogManager>(),
            txPool,
            blockFinder,
            Substitute.For<IBlockTree>(),
            shareableTxProcessor,
            TxDecoder.Instance,
            Substitute.For<IL1OriginStore>(),
            surgeConfig ?? new Config.SurgeConfig()
        );
}
