// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Evm.State;
using Nethermind.TxPool;
using Nethermind.TxPool.Comparison;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nethermind.Blockchain.Tracing;

namespace Nethermind.Blockchain.Test
{
    [Parallelizable(ParallelScope.All)]
    public class TransactionsExecutorTests
    {
        public static IEnumerable ProperTransactionsSelectedTestCases
        {
            get
            {
                TransactionSelectorTests.ProperTransactionsSelectedTestCase noneTransactionSelectedDueToValue =
                    TransactionSelectorTests.ProperTransactionsSelectedTestCase.Default;
                noneTransactionSelectedDueToValue.Transactions.ForEach(t => t.Value = 901);
                yield return new TestCaseData(noneTransactionSelectedDueToValue).SetName(
                    "None transactions selected due to value");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase noneTransactionsSelectedDueToGasPrice =
                    TransactionSelectorTests.ProperTransactionsSelectedTestCase.Default;
                noneTransactionsSelectedDueToGasPrice.Transactions.ForEach(t => t.GasPrice = 100);
                yield return new TestCaseData(noneTransactionsSelectedDueToGasPrice).SetName(
                    "None transactions selected due to transaction gas price and limit");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase oneTransactionSelectedDueToValue =
                    TransactionSelectorTests.ProperTransactionsSelectedTestCase.Default;
                oneTransactionSelectedDueToValue.Transactions.ForEach(t => t.Value = 500);
                oneTransactionSelectedDueToValue.ExpectedSelectedTransactions.AddRange(oneTransactionSelectedDueToValue
                    .Transactions.OrderBy(t => t.Nonce).Take(1));
                yield return new TestCaseData(oneTransactionSelectedDueToValue).SetName(
                    "One transaction selected due to gas limit and value");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase twoTransactionSelectedDueToValue =
                    TransactionSelectorTests.ProperTransactionsSelectedTestCase.Default;
                twoTransactionSelectedDueToValue.Transactions.ForEach(t => t.Value = 400);
                twoTransactionSelectedDueToValue.ExpectedSelectedTransactions.AddRange(twoTransactionSelectedDueToValue
                    .Transactions.OrderBy(t => t.Nonce).Take(2));
                yield return new TestCaseData(twoTransactionSelectedDueToValue).SetName(
                    "Two transaction selected due to gas limit and value");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase twoTransactionSelectedDueToMinGasPriceForMining =
                    TransactionSelectorTests.ProperTransactionsSelectedTestCase.Default;
                twoTransactionSelectedDueToMinGasPriceForMining.MinGasPriceForMining = 2;
                twoTransactionSelectedDueToMinGasPriceForMining.ExpectedSelectedTransactions.AddRange(
                    twoTransactionSelectedDueToValue.Transactions.OrderBy(t => t.Nonce).Take(2));
                yield return new TestCaseData(twoTransactionSelectedDueToValue).SetName(
                    "Two transaction selected due to min gas price for mining");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase twoTransactionSelectedDueToWrongNonce =
                    TransactionSelectorTests.ProperTransactionsSelectedTestCase.Default;
                twoTransactionSelectedDueToWrongNonce.Transactions.First().Nonce = 4;
                twoTransactionSelectedDueToWrongNonce.ExpectedSelectedTransactions.AddRange(
                    twoTransactionSelectedDueToWrongNonce.Transactions.OrderBy(t => t.Nonce).Take(2));
                yield return new TestCaseData(twoTransactionSelectedDueToWrongNonce).SetName(
                    "Two transaction selected due to wrong nonce");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase missingAddressState = TransactionSelectorTests.ProperTransactionsSelectedTestCase.Default;
                missingAddressState.MissingAddresses.Add(TestItem.AddressA);
                yield return new TestCaseData(missingAddressState).SetName("Missing address state");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase complexCase = new()
                {
                    ReleaseSpec = Berlin.Instance,
                    AccountStates =
                    {
                        {TestItem.AddressA, (1000, 1)},
                        {TestItem.AddressB, (1000, 0)},
                        {TestItem.AddressC, (1000, 3)}
                    },
                    Transactions =
                    {
                        // A
                        /*0*/
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(1).WithValue(10)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        /*1*/
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(3).WithValue(1)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        /*2*/
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(2).WithValue(10)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,

                        //B
                        /*3*/
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressB).WithNonce(0).WithValue(1)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
                        /*4*/
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressB).WithNonce(1).WithValue(1)
                            .WithGasPrice(10).WithGasLimit(9).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
                        /*5*/
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressB).WithNonce(3).WithValue(1)
                            .WithGasPrice(10).WithGasLimit(9).SignedAndResolved(TestItem.PrivateKeyB).TestObject,

                        //C
                        /*6*/
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressC).WithNonce(3).WithValue(500)
                            .WithGasPrice(19).WithGasLimit(9).SignedAndResolved(TestItem.PrivateKeyC).TestObject,
                        /*7*/
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressC).WithNonce(3).WithValue(500)
                            .WithGasPrice(20).WithGasLimit(9).SignedAndResolved(TestItem.PrivateKeyC).TestObject,
                        /*8*/
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressC).WithNonce(4).WithValue(500)
                            .WithGasPrice(20).WithGasLimit(9).SignedAndResolved(TestItem.PrivateKeyC).TestObject,
                    },
                    GasLimit = 10000000
                };
                complexCase.ExpectedSelectedTransactions.AddRange(
                    new[] { 7, 3, 4, 0, 2, 1 }.Select(i => complexCase.Transactions[i]));
                yield return new TestCaseData(complexCase).SetName("Complex case");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase baseFeeBalanceCheck = new()
                {
                    ReleaseSpec = London.Instance,
                    BaseFee = 5,
                    AccountStates = { { TestItem.AddressA, (1000, 1) } },
                    Transactions =
                    {
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(3)
                            .WithGasPrice(60).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(1)
                            .WithGasPrice(30).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(2)
                            .WithGasPrice(20).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject
                    },
                    GasLimit = 10000000
                };
                baseFeeBalanceCheck.ExpectedSelectedTransactions.AddRange(
                    new[] { 1, 2 }.Select(i => baseFeeBalanceCheck.Transactions[i]));
                yield return new TestCaseData(baseFeeBalanceCheck).SetName("Legacy transactions: two transactions selected because of account balance");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase balanceBelowMaxFeeTimesGasLimit = new()
                {
                    ReleaseSpec = London.Instance,
                    BaseFee = 5,
                    AccountStates = { { TestItem.AddressA, (400, 1) } },
                    Transactions =
                    {
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(1)
                            .WithMaxFeePerGas(45).WithMaxPriorityFeePerGas(25).WithGasLimit(10).WithType(TxType.EIP1559).WithValue(60).SignedAndResolved(TestItem.PrivateKeyA).TestObject
                    },
                    GasLimit = 10000000
                };
                yield return new TestCaseData(balanceBelowMaxFeeTimesGasLimit).SetName("EIP1559 transactions: none transactions selected because balance is lower than MaxFeePerGas times GasLimit");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase balanceFailingWithMaxFeePerGasCheck =
                    new()
                    {
                        ReleaseSpec = London.Instance,
                        BaseFee = 5,
                        AccountStates = { { TestItem.AddressA, (400, 1) } },
                        Transactions =
                        {
                            Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(1)
                                .WithMaxFeePerGas(300).WithMaxPriorityFeePerGas(10).WithGasLimit(10)
                                .WithType(TxType.EIP1559).WithValue(101).SignedAndResolved(TestItem.PrivateKeyA)
                                .TestObject,
                        },
                        GasLimit = 10000000
                    };
                yield return new TestCaseData(balanceFailingWithMaxFeePerGasCheck).SetName("EIP1559 transactions: None transactions selected - sender balance and max fee per gas check");
            }
        }



        public static IEnumerable EIP3860TestCases
        {
            get
            {
                byte[] initCodeBelowTheLimit = Enumerable.Repeat((byte)0x20, (int)Shanghai.Instance.MaxInitCodeSize).ToArray();
                byte[] initCodeAboveTheLimit = Enumerable.Repeat((byte)0x20, (int)Shanghai.Instance.MaxInitCodeSize + 1).ToArray();
                byte[] sigData = new byte[65];
                sigData[31] = 1; // correct r
                sigData[63] = 1; // correct s
                sigData[64] = 27;
                Signature signature = new(sigData);
                Transaction txAboveTheLimit = Build.A.Transaction
                    .WithSignature(signature)
                    .WithGasLimit(10000000)
                    .WithMaxFeePerGas(100.GWei)
                    .WithGasPrice(100.GWei)
                    .WithNonce(1)
                    .WithChainId(TestBlockchainIds.ChainId)
                    .To(null)
                    .WithData(initCodeAboveTheLimit)
                    .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
                Transaction txAboveTheLimitNoContract = Build.A.Transaction
                    .WithSignature(signature)
                    .WithGasLimit(10000000)
                    .WithMaxFeePerGas(100.GWei)
                    .WithGasPrice(100.GWei)
                    .WithNonce(1)
                    .WithChainId(TestBlockchainIds.ChainId)
                    .To(TestItem.AddressB)
                    .WithData(initCodeAboveTheLimit)
                    .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
                Transaction txBelowTheLimit = Build.A.Transaction
                    .WithSignature(signature)
                    .WithGasLimit(10000000)
                    .WithMaxFeePerGas(100.GWei)
                    .WithGasPrice(100.GWei)
                    .WithNonce(2)
                    .WithChainId(TestBlockchainIds.ChainId)
                    .To(null)
                    .WithData(initCodeBelowTheLimit)
                    .SignedAndResolved(TestItem.PrivateKeyA).TestObject;

                TransactionSelectorTests.ProperTransactionsSelectedTestCase shanghai3860Scenarios = new()
                {
                    ReleaseSpec = Shanghai.Instance,
                    BaseFee = 5,
                    AccountStates = { { TestItem.AddressA, (30000000.Ether, 1) } },
                    Transactions = [txAboveTheLimit, txAboveTheLimitNoContract, txBelowTheLimit],
                    GasLimit = 10000000
                };
                shanghai3860Scenarios.ExpectedSelectedTransactions.AddRange(
                    new[] { 1, 2 }.Select(i => shanghai3860Scenarios.Transactions[i]));
                yield return new TestCaseData(shanghai3860Scenarios).SetName("EIP3860 enabled scenarios");

                TransactionSelectorTests.ProperTransactionsSelectedTestCase london3860Scenarios = new()
                {
                    ReleaseSpec = London.Instance,
                    BaseFee = 5,
                    AccountStates = { { TestItem.AddressA, (30000000.Ether, 1) } },
                    Transactions = [txAboveTheLimit],
                    GasLimit = 10000000
                };
                london3860Scenarios.ExpectedSelectedTransactions.AddRange(
                    new[] { 0 }.Select(i => london3860Scenarios.Transactions[i]));
                yield return new TestCaseData(london3860Scenarios).SetName("EIP3860 disabled scenarios");
            }
        }

        [TestCaseSource(nameof(ProperTransactionsSelectedTestCases))]
        [TestCaseSource(nameof(EIP3860TestCases))]
        public void Proper_transactions_selected(TransactionSelectorTests.ProperTransactionsSelectedTestCase testCase)
        {
            IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
            using IDisposable _ = stateProvider.BeginScope(IWorldState.PreGenesis);
            ISpecProvider specProvider = Substitute.For<ISpecProvider>();

            IReleaseSpec spec = testCase.ReleaseSpec;
            specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

            ITransactionProcessor transactionProcessor = Substitute.For<ITransactionProcessor>();
            transactionProcessor.When(t => t.BuildUp(Arg.Any<Transaction>(), Arg.Any<ITxTracer>()))
                .Do(info =>
                {
                    Transaction tx = info.Arg<Transaction>();
                    stateProvider.IncrementNonce(tx.SenderAddress!);
                    stateProvider.SubtractFromBalance(tx.SenderAddress!,
                        tx.Value + ((UInt256)tx.GasLimit * tx.GasPrice), spec);
                });

            IBlockTree blockTree = Substitute.For<IBlockTree>();

            TransactionComparerProvider transactionComparerProvider = new(specProvider, blockTree);
            IComparer<MempoolTransaction> defaultComparer = transactionComparerProvider.GetDefaultComparer();
            IComparer<MempoolTransaction> comparer = CompareTxByNonce.Instance.ForMempool().ThenBy(defaultComparer);
            Transaction[] txArray = testCase.Transactions.Where(t => t?.SenderAddress is not null).OrderBy(t => (MempoolTransaction)t, comparer).ToArray();

            Block block = Build.A.Block
                .WithNumber(0)
                .WithBaseFeePerGas(testCase.BaseFee)
                .WithGasLimit(testCase.GasLimit)
                .WithTransactions(txArray)
                .TestObject;
            BlockToProduce blockToProduce = new(block.Header, Array.ConvertAll(block.Transactions, static tx => (MempoolTransaction)tx), block.Uncles);
            blockTree.Head.Returns(blockToProduce);

            void SetAccountStates(IEnumerable<Address> missingAddresses)
            {
                HashSet<Address> missingAddressesSet = missingAddresses.ToHashSet();

                foreach (KeyValuePair<Address, (UInt256 Balance, ulong Nonce)> accountState in testCase.AccountStates
                    .Where(v => !missingAddressesSet.Contains(v.Key)))
                {
                    stateProvider.CreateAccount(accountState.Key, accountState.Value.Balance);
                    for (ulong i = 0; i < accountState.Value.Nonce; i++)
                    {
                        stateProvider.IncrementNonce(accountState.Key);
                    }
                }

                stateProvider.Commit(Homestead.Instance);
                stateProvider.CommitTree(0);
            }

            SetAccountStates(testCase.MissingAddresses);

            Transaction[] selectedTransactions = RunBlockProduction(
                new BuildUpTransactionProcessorAdapter(transactionProcessor),
                stateProvider,
                specProvider,
                blockToProduce,
                spec);
            Assert.That(
                selectedTransactions.Select(static transaction => transaction.Hash),
                Is.EquivalentTo(testCase.ExpectedSelectedTransactions.Select(static transaction => transaction.Hash)));
        }

        [Test]
        public void BlockProductionTransactionsExecutor_calculates_block_size_using_proper_tx_form()
        {
            MempoolTransaction transactionInMempoolForm = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(1, true, Osaka.Instance)
                .SignedAndResolved()
                .MempoolTestObject;

            int payloadLength = TxPool.TransactionExtensions.GetLength(transactionInMempoolForm.Transaction);
            int mempoolLength = TxPool.TransactionExtensions.GetLength(transactionInMempoolForm);

            Block block = Build.A.Block
                .WithExcessBlobGas(0)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTransactions([transactionInMempoolForm.Transaction])
                .TestObject;

            BlockToProduce blockToProduce = new(block.Header, new[] { transactionInMempoolForm }, block.Uncles);

            ITransactionProcessorAdapter transactionProcessor = Substitute.For<ITransactionProcessorAdapter>();

            IWorldState stateProvider = new WorldStateStab();
            using IDisposable _ = stateProvider.BeginScope(IWorldState.PreGenesis);

            IReleaseSpec spec = Osaka.Instance;
            ISpecProvider specProvider = new TestSingleReleaseSpecProvider(spec);

            BlockProcessor.BlockProductionTransactionPicker txPicker = new(specProvider, mempoolLength / 1.KiB - 1);
            BlockProcessor.BlockProductionTransactionsExecutor txExecutor = new(transactionProcessor, stateProvider, txPicker, LimboLogs.Instance, NullBlockAccessListManager.Instance, NullTxPool.Instance);

            txExecutor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, spec));
            txExecutor.ProcessTransactions(blockToProduce, ProcessingOptions.ProducingBlock, new());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blockToProduce.TxByteLength, Is.EqualTo(payloadLength));
                Assert.That(blockToProduce.Transactions, Is.EqualTo(new[] { transactionInMempoolForm }));
            }
        }

        [Test]
        public void BlockProductionTransactionsExecutor_tx_picker_uses_state_changes_from_previous_transactions()
        {
            IWorldState stateProvider = TestWorldStateFactory.CreateForTest();

            using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
            stateProvider.CreateAccount(TestItem.AddressA, 1.Ether);

            Transaction firstTx = Build.A.Transaction
                .WithSenderAddress(TestItem.AddressA)
                .WithNonce(0)
                .WithGasPrice(1)
                .WithGasLimit(GasCostOf.Transaction)
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject;

            Transaction secondTx = Build.A.Transaction
                .WithSenderAddress(TestItem.AddressA)
                .WithNonce(1)
                .WithGasPrice(1)
                .WithGasLimit(GasCostOf.Transaction)
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject;

            Block block = Build.A.Block
                .WithGasLimit(GasCostOf.Transaction * 2)
                .WithTransactions([firstTx, secondTx])
                .TestObject;

            ITransactionProcessor transactionProcessor = Substitute.For<ITransactionProcessor>();
            IReleaseSpec spec = Homestead.Instance;
            transactionProcessor.When(t => t.BuildUp(Arg.Any<Transaction>(), Arg.Any<ITxTracer>()))
                .Do(info =>
                {
                    Transaction tx = info.Arg<Transaction>();
                    stateProvider.IncrementNonce(tx.SenderAddress!);
                    stateProvider.SubtractFromBalance(tx.SenderAddress!, tx.Value + ((UInt256)tx.GasLimit * tx.GasPrice), spec);
                });

            Transaction[] selectedTransactions = RunBlockProduction(
                new BuildUpTransactionProcessorAdapter(transactionProcessor),
                stateProvider,
                block,
                spec);
            Assert.That(selectedTransactions, Has.Length.EqualTo(2));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selectedTransactions[0], Is.SameAs(firstTx));
                Assert.That(selectedTransactions[1], Is.SameAs(secondTx));
            }
        }

        // The middle transaction passes the picker but the processor rejects it, either before its receipt is
        // written (intrinsic gas too low, as every real failure does today) or, simulated, after it.
        [Test]
        public void BlockProductionTransactionsExecutor_discarded_transaction_leaves_no_trace_in_state_receipts_or_gas_used(
            [Values] bool amsterdam,
            [Values] bool failsAfterReceipt,
            [Values] bool improvePayload)
        {
            IReleaseSpec spec = amsterdam ? Amsterdam.Instance : Osaka.Instance;
            ISpecProvider specProvider = new TestSingleReleaseSpecProvider(spec);

            IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
            using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
            stateProvider.CreateAccount(TestItem.AddressA, 1.Ether);
            stateProvider.CreateAccount(TestItem.AddressB, 1.Ether);
            stateProvider.CreateAccount(TestItem.AddressC, 1.Ether);
            stateProvider.Commit(spec);
            stateProvider.CommitTree(0);

            Transaction first = BuildTransfer(TestItem.PrivateKeyA, GasCostOf.Transaction);
            Transaction discarded = BuildTransfer(TestItem.PrivateKeyB, failsAfterReceipt ? GasCostOf.Transaction : GasCostOf.Transaction - 1);
            Transaction last = BuildTransfer(TestItem.PrivateKeyC, GasCostOf.Transaction);

            Block block = Build.A.Block
                .WithNumber(1)
                .WithBaseFeePerGas(1)
                .WithExcessBlobGas(0)
                .WithGasLimit(30_000_000)
                .WithTransactions(first, discarded, last)
                .TestObject;
            BlockToProduce blockToProduce = new(block.Header, Array.ConvertAll(block.Transactions, static tx => (MempoolTransaction)tx), block.Uncles);

            EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(specProvider), specProvider, LimboLogs.Instance);
            ITransactionProcessorAdapter CreateAdapter(ITransactionProcessor processor)
            {
                BuildUpTransactionProcessorAdapter adapter = new(processor);
                return failsAfterReceipt ? new LateFailureTxProcessorAdapter(adapter, discarded) : adapter;
            }

            ITransactionProcessorAdapter adapter = CreateAdapter(new EthereumTransactionProcessor(
                BlobBaseFeeCalculator.Instance, specProvider, stateProvider, virtualMachine,
                new EthereumCodeInfoRepository(stateProvider), LimboLogs.Instance));
            using BlockAccessListManager balManager = new(stateProvider, LimboLogs.Instance,
                new BlocksConfig { ParallelExecution = false }, Substitute.For<IWithdrawalProcessorFactory>(),
                new BalTxProcessorFactory(new TestBlockhashProvider(specProvider), specProvider, LimboLogs.Instance,
                    txProcessorAdapterFactory: CreateAdapter));
            balManager.PrepareForProcessing(blockToProduce, spec, ProcessingOptions.ProducingBlock);
            Assert.That(balManager.Enabled, Is.EqualTo(amsterdam));

            BlockProcessor.BlockProductionTransactionsExecutor txExecutor = new(
                adapter,
                stateProvider,
                new BlockProcessor.BlockProductionTransactionPicker(specProvider),
                LimboLogs.Instance,
                balManager,
                NullTxPool.Instance);

            using CancellationTokenSource? cancellation = improvePayload ? new() : null;
            using BlockReceiptsTracer receiptsTracer = new();
            if (cancellation is not null)
            {
                SharedCancellationTokenSource round = new(cancellation);
                blockToProduce.PayloadRound = round;
                receiptsTracer.SetOtherTracer(new PayloadImprovementTracer(new(null, 0), round));
            }

            receiptsTracer.StartNewBlockTrace(blockToProduce);
            txExecutor.SetBlockExecutionContext(new BlockExecutionContext(blockToProduce.Header, spec));
            balManager.Setup(blockToProduce);
            TxReceipt[] receipts = txExecutor.ProcessTransactions(blockToProduce, ProcessingOptions.ProducingBlock, receiptsTracer);

            if (improvePayload)
            {
                BlockBuildingSession session = txExecutor.OpenSession(blockToProduce, receiptsTracer.OtherTracer)
                    ?? throw new AssertionException("Expected a payload session.");
                Assert.That(session.Entries.Length, Is.EqualTo(1));
                Assert.That(session.Entries[0].FullHash, Is.EqualTo(first.Hash));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blockToProduce.Transactions.Select(static tx => tx.Transaction), Is.EqualTo(new[] { first, last }));
                Assert.That(receipts.Select(static r => r.TxHash), Is.EqualTo(new[] { first.Hash, last.Hash }));
                Assert.That(receipts.Select(static r => r.Index), Is.EqualTo(new[] { 0, 1 }));
                Assert.That(blockToProduce.Header.GasUsed, Is.EqualTo(2 * GasCostOf.Transaction));
                Assert.That(stateProvider.GetNonce(TestItem.AddressA), Is.EqualTo(1UL));
                Assert.That(stateProvider.GetNonce(TestItem.AddressC), Is.EqualTo(1UL));
                Assert.That(stateProvider.GetNonce(TestItem.AddressB), Is.Zero);
                Assert.That(stateProvider.GetBalance(TestItem.AddressB), Is.EqualTo(1.Ether));
                if (amsterdam)
                {
                    Assert.That(balManager.GeneratedBlockAccessList.HasAccount(TestItem.AddressA), Is.True);
                    Assert.That(balManager.GeneratedBlockAccessList.HasAccount(TestItem.AddressC), Is.True);
                    Assert.That(balManager.GeneratedBlockAccessList.HasAccount(TestItem.AddressB), Is.False);
                }
            }

            static Transaction BuildTransfer(PrivateKey sender, ulong gasLimit) => Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithTo(TestItem.AddressD)
                .WithMaxFeePerGas(1)
                .WithGasLimit(gasLimit)
                .SignedAndResolved(sender)
                .TestObject;
        }

        [Test]
        public void Frame_transaction_proof_replacement_invalidates_execution_and_encoding_checkpoints()
        {
            Transaction original = WithProof(1);
            Transaction replacement = WithProof(2);
            BlockBuildingSession session = new();
            session.Add(original, new([], []), null, 0, 0, new TxReceipt(), 0, 0, 0, 0);
            PayloadTransactions first = new([original], session.Entries);
            PayloadTransactions next = new([replacement], session.Entries);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(replacement.Hash, Is.EqualTo(original.Hash));
                Assert.That(next.Root, Is.Not.EqualTo(first.Root));
                Assert.That(next.Matches(first.Encoded), Is.False);
                Assert.That(session.Match(0, original), Is.Not.Null);
                Assert.That(session.Match(0, replacement), Is.Null);
            }

            static Transaction WithProof(byte proof)
            {
                Transaction tx = FrameTxTestFrames.FrameTx(
                    FrameTxTestFrames.Proof(TestItem.AddressB, [1], default, [proof], 100_000),
                    FrameTxTestFrames.SelfVerify());
                tx.Hash = tx.CalculateHash();
                return tx;
            }
        }

        [Test]
        public void Frame_transaction_copied_hash_with_replaced_proof_is_not_reused([Values] bool recordReplacement)
        {
            Transaction original = FrameTxTestFrames.FrameTx(
                FrameTxTestFrames.Proof(TestItem.AddressB, [1], default, [1], 100_000),
                FrameTxTestFrames.SelfVerify());
            FrameTxHash.SetHashes(original);
            Transaction replacement = new();
            original.CopyTo(replacement, copyHash: true);
            replacement.Frames = FrameTxTestFrames.FrameTx(
                FrameTxTestFrames.Proof(TestItem.AddressB, [1], default, [2], 100_000),
                FrameTxTestFrames.SelfVerify()).Frames;
            Hash256 fresh = FrameTxHash.ComputeFullHash(replacement);
            BlockBuildingSession session = new();
            session.Add(recordReplacement ? replacement : original, new([], []), null, 0, 0, new TxReceipt(), 0, 0, 0, 0);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(FrameTxHash.ComputeFullHash(original), Is.Not.EqualTo(fresh));
                Assert.That(session.Entries[0].FullHash, recordReplacement ? Is.EqualTo(fresh) : Is.Not.EqualTo(fresh));
                Assert.That(session.Entries[0].MatchesPayload(replacement), Is.EqualTo(recordReplacement));
                Assert.That(new PayloadTransactions([replacement], session.Entries).Root,
                    Is.EqualTo(new PayloadTransactions([replacement]).Root));
            }
        }

        [Test]
        public void Frame_transaction_payload_match_does_not_allocate()
        {
            Transaction tx = FrameTxTestFrames.FrameTx(
                FrameTxTestFrames.Proof(TestItem.AddressB, [1], default, [1], 100_000),
                FrameTxTestFrames.SelfVerify());
            FrameTxHash.SetHashes(tx);
            BlockBuildingSession session = new();
            session.Add(tx, new([], []), null, 0, 0, new TxReceipt(), 0, 0, 0, 0);
            BlockBuildingSession.Entry entry = session.Entries[0];
            Assert.That(entry.MatchesPayload(tx), Is.True);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1_000; i++) entry.MatchesPayload(tx);

            Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
        }

        /// <summary>Executes the transaction, then reports it as failed — a processor failure after its receipt.</summary>
        private sealed class LateFailureTxProcessorAdapter(ITransactionProcessorAdapter inner, Transaction failing) : ITransactionProcessorAdapter
        {
            public TransactionResult Execute(Transaction transaction, ITxTracer txTracer)
            {
                TransactionResult result = inner.Execute(transaction, txTracer);
                return result && ReferenceEquals(transaction, failing) ? TransactionResult.MalformedTransaction : result;
            }

            public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) =>
                inner.SetBlockExecutionContext(in blockExecutionContext);
        }

        // EIP-8141: the pool exempts frame transactions from EIP-3607, so without the same exemption
        // here a smart account's own transaction is admitted and gossiped but never built into a block.
        [TestCase(TxType.EIP1559, "Sender is contract", TestName = "CanAddTransaction_ContractSender_OrdinaryTx_Skipped")]
        [TestCase(TxType.FrameTx, null, TestName = "CanAddTransaction_ContractSender_FrameTx_Added")]
        public void CanAddTransaction_ContractSender_ExemptsOnlyFrameTransactions(TxType txType, string? expectedSkipReason)
        {
            IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
            using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
            IReleaseSpec spec = Prague.Instance;
            stateProvider.CreateAccount(TestItem.AddressA, 1.Ether);
            byte[] code = [0x00];
            stateProvider.InsertCode(TestItem.AddressA, ValueKeccak.Compute(code), code, spec);

            Transaction tx = new()
            {
                Type = txType,
                SenderAddress = TestItem.AddressA,
                Nonce = 0,
                GasLimit = GasCostOf.Transaction,
                GasPrice = 1,
                DecodedMaxFeePerGas = 1,
                Frames = txType == TxType.FrameTx ? [] : null,
            };

            Block block = Build.A.Block.WithGasLimit(GasCostOf.Transaction * 2).TestObject;
            BlockProcessor.BlockProductionTransactionPicker picker = new(new TestSingleReleaseSpecProvider(spec));

            BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(block, tx, new HashSet<Transaction>(), stateProvider, block.GasUsed, 0);

            Assert.That(args.Action, Is.EqualTo(expectedSkipReason is null ? BlockProcessor.TxAction.Add : BlockProcessor.TxAction.Skip));
            if (expectedSkipReason is not null) Assert.That(args.Reason, Is.EqualTo(expectedSkipReason));
        }

        [TestCase(true, GasCostOf.Transaction - 1, BlockProcessor.TxAction.Add, TestName = "CanAddTransaction_BelowLegacyFloor_Eip2780_Added")]
        [TestCase(true, GasCostOf.TransactionEip2780, BlockProcessor.TxAction.Add, TestName = "CanAddTransaction_AtEip2780Floor_Added")]
        [TestCase(true, GasCostOf.TransactionEip2780 - 1, BlockProcessor.TxAction.Stop, TestName = "CanAddTransaction_BelowEip2780Floor_Stopped")]
        [TestCase(false, GasCostOf.Transaction - 1, BlockProcessor.TxAction.Stop, TestName = "CanAddTransaction_BelowLegacyFloor_PreEip2780_Stopped")]
        public void CanAddTransaction_stops_only_below_the_cheapest_transaction(bool eip2780, ulong gasRemaining, BlockProcessor.TxAction expectedAction)
        {
            IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
            using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
            stateProvider.CreateAccount(TestItem.AddressA, 1.Ether);

            Transaction tx = Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithSenderAddress(TestItem.AddressA)
                .WithTo(TestItem.AddressA)
                .WithGasLimit(GasCostOf.TransactionEip2780)
                .WithMaxFeePerGas(1)
                .WithMaxPriorityFeePerGas(1)
                .TestObject;

            Block block = Build.A.Block.WithGasLimit(4 * GasCostOf.Transaction + gasRemaining).TestObject;
            ISpecProvider specProvider = new TestSingleReleaseSpecProvider(eip2780 ? Amsterdam.Instance : Osaka.Instance);
            BlockProcessor.BlockProductionTransactionPicker picker = new(specProvider);

            BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(
                block, tx, new HashSet<Transaction>(), stateProvider, 4 * GasCostOf.Transaction, 0);

            Assert.That(args.Action, Is.EqualTo(expectedAction));
        }

        [TestCase(100_000UL, 0, false)]
        [TestCase(121_000UL, 0, true)]
        [TestCase(10_000UL, 4000, true)]
        public void Frame_transaction_is_gated_on_its_max_gas(ulong frameGasLimit, int frameDataLength, bool expectedSkipped)
        {
            IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
            using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
            stateProvider.CreateAccount(TestItem.AddressA, 1.Ether);

            byte[] frameData = Enumerable.Repeat((byte)1, frameDataLength).ToArray();
            Transaction frameTx = new()
            {
                Type = TxType.FrameTx,
                Nonce = 0,
                SenderAddress = TestItem.AddressA,
                Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, frameGasLimit, UInt256.Zero, frameData)],
                GasLimit = frameGasLimit,
                GasPrice = 1,
                DecodedMaxFeePerGas = 1,
            };
            frameTx.Hash = frameTx.CalculateHash();

            Block block = Build.A.Block.WithGasLimit(130_000).WithTransactions([frameTx]).TestObject;
            ISpecProvider specProvider = new TestSingleReleaseSpecProvider(Eip8141Prototype.Instance);
            BlockProcessor.BlockProductionTransactionPicker picker = new(specProvider);

            BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(block, frameTx, new HashSet<Transaction>(), stateProvider, block.GasUsed, 0);

            if (expectedSkipped)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(args.Action, Is.EqualTo(BlockProcessor.TxAction.Skip));
                    Assert.That(args.Reason, Does.StartWith("Not enough").And.Contains("gas in block"));
                }
            }
            else
            {
                Assert.That(args.Action, Is.EqualTo(BlockProcessor.TxAction.Add), args.Reason);
            }
        }

        [Test]
        public void CanAddTransaction_admits_blob_carrying_frame_transaction()
        {
            // Blob carriers are not the picker's concern: the sidecar guard is ResolveBlob, upstream of it.
            IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
            using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
            stateProvider.CreateAccount(TestItem.AddressA, 1.Ether);

            ISpecProvider specProvider = new TestSingleReleaseSpecProvider(Eip8141Prototype.Instance);

            Transaction frameBlobTx = Build.A.Transaction
                .WithType(TxType.FrameTx)
                .WithBlobVersionedHashes(1)
                .WithSenderAddress(TestItem.AddressA)
                .WithNonce(0)
                .WithGasLimit(GasCostOf.Transaction)
                .TestObject;
            // The picker prices a frame tx through its frames, so it needs at least one to be priceable.
            frameBlobTx.Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: GasCostOf.Transaction, UInt256.Zero, default)];

            Block block = Build.A.Block
                .WithNumber(1)
                .WithExcessBlobGas(0)
                .WithGasLimit(30_000_000)
                .TestObject;

            BlockProcessor.BlockProductionTransactionPicker picker = new(specProvider);
            BlockProcessor.AddingTxEventArgs args =
                picker.CanAddTransaction(block, frameBlobTx, new HashSet<Transaction>(), stateProvider, block.GasUsed, 0);

            Assert.That(args.Action, Is.EqualTo(BlockProcessor.TxAction.Add));
        }

        public enum FramePrefix { Approves, NeverApproves, BelowBaseFee }

        // A prefix that never approves burns its whole budget for free and nothing else evicts it. A fee cap
        // under the base fee must survive instead: it clears on its own once the base fee falls.
        [TestCase(FramePrefix.NeverApproves, true, TestName = "A prefix that can never approve is evicted after one attempt")]
        [TestCase(FramePrefix.Approves, false, TestName = "A prefix that approves is included, not evicted")]
        [TestCase(FramePrefix.BelowBaseFee, false, TestName = "A fee cap under the base fee is not an eviction reason")]
        public void Frame_transaction_that_can_never_pay_is_evicted_from_the_pool(FramePrefix prefix, bool expectedEvicted)
        {
            const int blocks = 3;
            ISpecProvider specProvider = new TestSpecProvider(Eip8141Prototype.Instance);
            IReleaseSpec spec = specProvider.GenesisSpec;

            IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
            using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
            stateProvider.CreateAccount(TestItem.AddressA, 100.Ether);
            stateProvider.InsertCode(TestItem.AddressA, prefix == FramePrefix.Approves
                    ? Prepare.EvmCode.PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done
                    : Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done,
                spec);
            stateProvider.Commit(spec);
            stateProvider.CommitTree(0);

            const ulong verifyGas = 100_000;
            Transaction frameTx = new()
            {
                Type = TxType.FrameTx,
                ChainId = TestBlockchainIds.ChainId,
                Nonce = 0,
                SenderAddress = TestItem.AddressA,
                Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, verifyGas, UInt256.Zero, default)],
                GasLimit = verifyGas,
                GasPrice = 1,
                DecodedMaxFeePerGas = 1,
            };
            frameTx.Hash = frameTx.CalculateHash();

            EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(specProvider), specProvider, LimboLogs.Instance);
            ITransactionProcessor transactionProcessor = new EthereumTransactionProcessor(
                BlobBaseFeeCalculator.Instance, specProvider, stateProvider, virtualMachine,
                new EthereumCodeInfoRepository(stateProvider), LimboLogs.Instance);
            CountingTxProcessorAdapter adapter = new(new BuildUpTransactionProcessorAdapter(transactionProcessor));

            // Stands in for the pool: once evicted, the source stops offering the transaction, which is
            // what turns one eviction into one execution.
            bool evicted = false;
            ITxPool txPool = Substitute.For<ITxPool>();
            txPool.EvictTransaction(frameTx).Returns(_ => evicted = true);

            BlockProcessor.BlockProductionTransactionsExecutor txExecutor = new(
                adapter,
                stateProvider,
                new BlockProcessor.BlockProductionTransactionPicker(specProvider),
                LimboLogs.Instance,
                NullBlockAccessListManager.Instance,
                txPool);

            int included = 0;
            for (int i = 0; i < blocks && !evicted; i++)
            {
                Block block = Build.A.Block
                    .WithNumber(1 + i)
                    .WithBaseFeePerGas(prefix == FramePrefix.BelowBaseFee ? 10 : UInt256.Zero)
                    .WithGasLimit(30_000_000)
                    .WithTransactions(frameTx)
                    .TestObject;

                BlockReceiptsTracer receiptsTracer = new();
                receiptsTracer.StartNewBlockTrace(block);
                txExecutor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, spec));
                txExecutor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);
                receiptsTracer.EndBlockTrace();

                if (block.Header.TxRoot != Keccak.EmptyTreeHash) included++;
            }

            using (Assert.EnterMultipleScope())
            {
                // Without reaching execution the eviction assertion below would hold for the wrong reason.
                Assert.That(adapter.Attempts, Is.GreaterThan(0), "the transaction never reached execution");
                Assert.That(evicted, Is.EqualTo(expectedEvicted));
                Assert.That(included, Is.EqualTo(prefix == FramePrefix.Approves ? 1 : 0));
                // One attempt after an eviction or an inclusion (the nonce has moved on), but one per block
                // for a transaction that stays pooled — that last one is the cost being fixed.
                Assert.That(adapter.Attempts, Is.EqualTo(prefix == FramePrefix.BelowBaseFee ? blocks : 1));
            }
        }

        private sealed class CountingTxProcessorAdapter(ITransactionProcessorAdapter inner) : ITransactionProcessorAdapter
        {
            public int Attempts { get; private set; }

            public TransactionResult Execute(Transaction transaction, ITxTracer txTracer)
            {
                Attempts++;
                return inner.Execute(transaction, txTracer);
            }

            public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) =>
                inner.SetBlockExecutionContext(in blockExecutionContext);
        }

        private static Transaction[] RunBlockProduction(
            ITransactionProcessorAdapter transactionProcessor,
            IWorldState stateProvider,
            ISpecProvider specProvider,
            BlockToProduce blockToProduce,
            IReleaseSpec spec)
        {
            BlockProcessor.BlockProductionTransactionsExecutor txExecutor = new(
                transactionProcessor,
                stateProvider,
                new BlockProcessor.BlockProductionTransactionPicker(specProvider, BlocksConfig.DefaultMaxTxKilobytes),
                LimboLogs.Instance,
                NullBlockAccessListManager.Instance,
                NullTxPool.Instance);

            BlockReceiptsTracer receiptsTracer = new();
            receiptsTracer.StartNewBlockTrace(blockToProduce);
            txExecutor.SetBlockExecutionContext(new BlockExecutionContext(blockToProduce.Header, spec));
            txExecutor.ProcessTransactions(blockToProduce, ProcessingOptions.ProducingBlock, receiptsTracer);

            return blockToProduce.Transactions.Select(static tx => tx.Transaction).ToArray();
        }

        private static Transaction[] RunBlockProduction(
            ITransactionProcessorAdapter transactionProcessor,
            IWorldState stateProvider,
            Block block,
            IReleaseSpec spec)
        {
            BlockToProduce blockToProduce = new(block.Header, Array.ConvertAll(block.Transactions, static tx => (MempoolTransaction)tx), block.Uncles);
            return RunBlockProduction(transactionProcessor, stateProvider, new TestSingleReleaseSpecProvider(spec), blockToProduce, spec);
        }
    }

    public class WorldStateStab()
        : WorldStateDecorator(ScopedSubstitute())
    {
        public static IReadOnlyStateProvider GetUntrackedReader() => TestReadOnlyStateProvider.Instance;

        private static IWorldState ScopedSubstitute()
        {
            IWorldState worldState = Substitute.For<IWorldState>();
            worldState.TryBeginScope(Arg.Any<BlockHeader?>(), out Arg.Any<IDisposable?>()).Returns(call => call.Succeed(1, Substitute.For<IDisposable>()));
            return worldState;
        }

        public override bool TryGetAccount(Address address, out AccountStruct account)
        {
            account = new(0ul, ulong.MaxValue);
            return true;
        }

        private sealed class TestReadOnlyStateProvider : IReadOnlyStateProvider
        {
            public static TestReadOnlyStateProvider Instance { get; } = new();

            public Hash256 StateRoot => Keccak.EmptyTreeHash;

            public bool TryGetAccount(Address address, out AccountStruct account)
            {
                account = new(0ul, ulong.MaxValue);
                return true;
            }

            public ReadOnlyMemory<byte> GetCode(Address address) => Array.Empty<byte>();

            public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash) => Array.Empty<byte>();

            public bool IsContract(Address address) => false;

            public bool AccountExists(Address address) => true;

            public bool IsDeadAccount(Address address) => false;

            public void Get(in StorageCell storageCell, out UInt256 value) => value = default;
        }
    }
}
