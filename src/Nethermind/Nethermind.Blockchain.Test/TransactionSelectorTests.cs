// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Transactions;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Evm.State;
using Nethermind.TxPool;
using Nethermind.TxPool.Comparison;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Crypto;

namespace Nethermind.Blockchain.Test
{
    [Parallelizable(ParallelScope.All)]
    public class TransactionSelectorTests
    {
        private static readonly ConditionalWeakTable<Transaction, ShardBlobNetworkWrapper> BlobSidecars = [];

        public static IEnumerable ProperTransactionsSelectedTestCases
        {
            get
            {
                ProperTransactionsSelectedTestCase allTransactionsSelected = ProperTransactionsSelectedTestCase.Default;
                allTransactionsSelected.ExpectedSelectedTransactions.AddRange(
                    allTransactionsSelected.Transactions.OrderBy(static t => t.Nonce));
                yield return new TestCaseData(allTransactionsSelected).SetName("All transactions selected");

                ProperTransactionsSelectedTestCase twoTransactionSelectedDueToLackOfSenderAddress =
                    ProperTransactionsSelectedTestCase.Default;
                twoTransactionSelectedDueToLackOfSenderAddress.Transactions.First().SenderAddress = null;
                twoTransactionSelectedDueToLackOfSenderAddress.ExpectedSelectedTransactions.AddRange(
                    twoTransactionSelectedDueToLackOfSenderAddress.Transactions.OrderBy(static t => t.Nonce).Take(2));
                yield return new TestCaseData(twoTransactionSelectedDueToLackOfSenderAddress).SetName(
                    "Two transaction selected due to lack of sender address");
            }
        }

        public static IEnumerable Eip1559LegacyTransactionTestCases
        {
            get
            {
                ProperTransactionsSelectedTestCase allTransactionsSelected = ProperTransactionsSelectedTestCase.Eip1559DefaultLegacyTransactions;
                allTransactionsSelected.BaseFee = 0;
                allTransactionsSelected.ExpectedSelectedTransactions.AddRange(
                    allTransactionsSelected.Transactions.OrderBy(t => t.Nonce));
                yield return new TestCaseData(allTransactionsSelected).SetName("Legacy transactions: All transactions selected - 0 BaseFee");

                ProperTransactionsSelectedTestCase baseFeeLowerThanGasPrice = ProperTransactionsSelectedTestCase.Eip1559DefaultLegacyTransactions;
                baseFeeLowerThanGasPrice.BaseFee = 5;
                baseFeeLowerThanGasPrice.ExpectedSelectedTransactions.AddRange(
                    baseFeeLowerThanGasPrice.Transactions.OrderBy(t => t.Nonce));
                yield return new TestCaseData(baseFeeLowerThanGasPrice).SetName("Legacy transactions: All transactions selected - BaseFee lower than gas price");

                ProperTransactionsSelectedTestCase baseFeeGreaterThanGasPrice = ProperTransactionsSelectedTestCase.Eip1559DefaultLegacyTransactions;
                baseFeeGreaterThanGasPrice.BaseFee = 1.GWei;
                yield return new TestCaseData(baseFeeGreaterThanGasPrice).SetName("Legacy transactions: None transactions selected - BaseFee greater than gas price");

                ProperTransactionsSelectedTestCase balanceCheckWithTxValue = new()
                {
                    ReleaseSpec = London.Instance,
                    BaseFee = 5,
                    AccountStates = { { TestItem.AddressA, (300, 1) } },
                    Transactions =
                    {
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(2)
                            .WithGasPrice(5).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(1)
                            .WithGasPrice(20).WithGasLimit(10).WithValue(100).SignedAndResolved(TestItem.PrivateKeyA).TestObject
                    },
                    GasLimit = 10000000
                };
                balanceCheckWithTxValue.ExpectedSelectedTransactions.AddRange(
                    new[] { 1 }.Select(i => balanceCheckWithTxValue.Transactions[i]));
                yield return new TestCaseData(balanceCheckWithTxValue).SetName("Legacy transactions: one transaction selected because of account balance");
            }
        }

        public static IEnumerable Eip1559TestCases
        {
            get
            {
                ProperTransactionsSelectedTestCase allTransactionsSelected = ProperTransactionsSelectedTestCase.Eip1559Default;
                allTransactionsSelected.BaseFee = 0;
                allTransactionsSelected.ExpectedSelectedTransactions.AddRange(
                    allTransactionsSelected.Transactions.OrderBy(t => t.Nonce));
                yield return new TestCaseData(allTransactionsSelected).SetName("EIP1559 transactions: All transactions selected - 0 BaseFee");

                ProperTransactionsSelectedTestCase baseFeeLowerThanGasPrice = ProperTransactionsSelectedTestCase.Eip1559Default;
                baseFeeLowerThanGasPrice.BaseFee = 5;
                baseFeeLowerThanGasPrice.ExpectedSelectedTransactions.AddRange(
                    baseFeeLowerThanGasPrice.Transactions.OrderBy(t => t.Nonce));
                yield return new TestCaseData(baseFeeLowerThanGasPrice).SetName("EIP1559 transactions: All transactions selected - BaseFee lower than gas price");

                ProperTransactionsSelectedTestCase baseFeeGreaterThanGasPrice = ProperTransactionsSelectedTestCase.Eip1559Default;
                baseFeeGreaterThanGasPrice.BaseFee = 1.GWei;
                yield return new TestCaseData(baseFeeGreaterThanGasPrice).SetName("EIP1559 transactions: None transactions selected - BaseFee greater than gas price");

                ProperTransactionsSelectedTestCase balanceCheckWithTxValue = new()
                {
                    ReleaseSpec = London.Instance,
                    BaseFee = 5,
                    AccountStates = { { TestItem.AddressA, (400, 1) } },
                    Transactions =
                    {
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithType(TxType.EIP1559).WithNonce(2)
                            .WithMaxFeePerGas(4).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithType(TxType.EIP1559).WithNonce(1)
                            .WithMaxFeePerGas(30).WithGasLimit(10).WithValue(100).SignedAndResolved(TestItem.PrivateKeyA).TestObject
                    },
                    GasLimit = 10000000
                };
                balanceCheckWithTxValue.ExpectedSelectedTransactions.AddRange(
                    new[] { 1 }.Select(i => balanceCheckWithTxValue.Transactions[i]));
                yield return new TestCaseData(balanceCheckWithTxValue).SetName("EIP1559 transactions: one transaction selected because of account balance");

                ProperTransactionsSelectedTestCase balanceCheckWithGasPremium = new()
                {
                    ReleaseSpec = London.Instance,
                    BaseFee = 5,
                    AccountStates = { { TestItem.AddressA, (400, 1) } },
                    Transactions =
                    {
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithType(TxType.EIP1559).WithNonce(2)
                            .WithMaxFeePerGas(5).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(1)
                            .WithMaxFeePerGas(30).WithMaxPriorityFeePerGas(25).WithGasLimit(10).WithType(TxType.EIP1559).WithValue(60).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                    },
                    GasLimit = 10000000
                };
                balanceCheckWithGasPremium.ExpectedSelectedTransactions.AddRange(
                    new[] { 1 }.Select(i => balanceCheckWithGasPremium.Transactions[i]));
                yield return new TestCaseData(balanceCheckWithGasPremium).SetName("EIP1559 transactions: one transaction selected because of account balance and miner tip");
            }
        }

        public static IEnumerable EnoughShardBlobTransactionsSelectedTestCases
        {
            get
            {
                ProperTransactionsSelectedTestCase maxTransactionsSelected = ProperTransactionsSelectedTestCase.Eip1559Default;
                maxTransactionsSelected.ReleaseSpec = Cancun.Instance;
                maxTransactionsSelected.BaseFee = 1;
                int maxBlobCount = checked((int)maxTransactionsSelected.ReleaseSpec.MaxBlobCount);
                maxTransactionsSelected.Transactions =
                [
                    CreateBlobTransaction(TestItem.AddressA, TestItem.PrivateKeyA, maxFee: 10, blobCount: 1, nonce: 3),
                    CreateBlobTransaction(TestItem.AddressA, TestItem.PrivateKeyA, maxFee: 10, blobCount: maxBlobCount - 1, nonce: 1),
                    CreateBlobTransaction(TestItem.AddressA, TestItem.PrivateKeyA, maxFee: 10, blobCount: 1, nonce: 2),
                ];
                maxTransactionsSelected.ExpectedSelectedTransactions.Add(maxTransactionsSelected.Transactions[1]);
                maxTransactionsSelected.ExpectedSelectedTransactions.Add(maxTransactionsSelected.Transactions[2]);
                yield return new TestCaseData(maxTransactionsSelected).SetName("Enough transactions selected");

                ProperTransactionsSelectedTestCase enoughTransactionsSelected =
                    ProperTransactionsSelectedTestCase.Eip1559Default;
                enoughTransactionsSelected.ReleaseSpec = Cancun.Instance;
                enoughTransactionsSelected.BaseFee = 1;

                int fullBlockBlobCount = checked((int)enoughTransactionsSelected.ReleaseSpec.MaxBlobCount);
                Transaction regularTransactionAfterBlobGap = enoughTransactionsSelected.Transactions[0];
                enoughTransactionsSelected.Transactions =
                [
                    regularTransactionAfterBlobGap,
                    CreateBlobTransaction(TestItem.AddressA, TestItem.PrivateKeyA, maxFee: 10, blobCount: fullBlockBlobCount, nonce: 1),
                    CreateBlobTransaction(TestItem.AddressA, TestItem.PrivateKeyA, maxFee: 10, blobCount: 1, nonce: 2),
                ];
                enoughTransactionsSelected.ExpectedSelectedTransactions.Add(enoughTransactionsSelected.Transactions[1]);
                enoughTransactionsSelected.ExpectedSelectedTransactions.Add(regularTransactionAfterBlobGap);
                yield return new TestCaseData(enoughTransactionsSelected).SetName(
                    "Enough shard blob transactions and others selected");

                ProperTransactionsSelectedTestCase higherPriorityTransactionsSelected = ProperTransactionsSelectedTestCase.Eip1559Default;
                IDictionary<Address, (UInt256 Balance, ulong Nonce)> accounts = higherPriorityTransactionsSelected.AccountStates;
                accounts[TestItem.AddressA] = (1000, 0);
                accounts[TestItem.AddressB] = (1000, 0);
                accounts[TestItem.AddressC] = (1000, 0);
                accounts[TestItem.AddressD] = (1000, 0);
                accounts[TestItem.AddressE] = (1000, 0);
                accounts[TestItem.AddressF] = (1000, 0);
                higherPriorityTransactionsSelected.ReleaseSpec = Cancun.Instance;
                higherPriorityTransactionsSelected.BaseFee = 1;
                higherPriorityTransactionsSelected.Transactions =
                [
                    // This tx should be rejected in preference for the other 5 even though its fee is much higher
                    CreateBlobTransaction(TestItem.AddressA, TestItem.PrivateKeyA, maxFee: 89, blobCount: 5),
                    // As total of other 5 below is higher
                    CreateBlobTransaction(TestItem.AddressB, TestItem.PrivateKeyB, maxFee: 16, blobCount: 1),
                    CreateBlobTransaction(TestItem.AddressC, TestItem.PrivateKeyC, maxFee: 18, blobCount: 1),
                    CreateBlobTransaction(TestItem.AddressD, TestItem.PrivateKeyD, maxFee: 17, blobCount: 1),
                    CreateBlobTransaction(TestItem.AddressE, TestItem.PrivateKeyE, maxFee: 19, blobCount: 1),
                    CreateBlobTransaction(TestItem.AddressF, TestItem.PrivateKeyF, maxFee: 20, blobCount: 1),
                ];

                higherPriorityTransactionsSelected.ExpectedSelectedTransactions.AddRange(
                    higherPriorityTransactionsSelected.Transactions.Where(tx => tx.GetBlobCount() == 1)
                    .OrderByDescending(t => t.MaxFeePerGas).Take(5));

                Random rnd = new(12345);
                for (int i = 0; i < 20; i++)
                {
                    yield return new TestCaseData(higherPriorityTransactionsSelected)
                        .SetName($"Correct priority blobs - Order {i:00}");
                    // The selection should be the same regardless of the order of the txs
                    // as the packing rules should win
                    higherPriorityTransactionsSelected.Transactions.Shuffle(rnd);
                }
            }
        }

        private static Transaction CreateBlobTransaction(Address address, PrivateKey key, UInt256 maxFee, int blobCount)
            => CreateBlobTransaction(address, key, maxFee, blobCount, nonce: 1);

        private static Transaction CreateBlobTransaction(
            Address address, PrivateKey key, UInt256 maxFee, int blobCount, ulong nonce, uint priority = 1, IReleaseSpec? sidecarSpec = null)
        {
            MempoolTransaction blobTx = Build.A.Transaction
                .WithSenderAddress(address)
                .WithShardBlobTxTypeAndFields(blobCount, spec: sidecarSpec)
                .WithNonce(nonce)
                .WithMaxFeePerGas(maxFee)
                .WithMaxPriorityFeePerGas(priority)
                .WithGasLimit(100_000)
                .SignedAndResolved(key).MempoolTestObject;
            BlobSidecars.Add(blobTx.Transaction, blobTx.NetworkWrapper!);
            return blobTx.Transaction;
        }

        public static IEnumerable BlobTransactionOrderingTestCases
        {
            get
            {
                (Address address, PrivateKey key)[] accounts =
                [
                    (TestItem.AddressA, TestItem.PrivateKeyA),
                    (TestItem.AddressB, TestItem.PrivateKeyB)
                ];

                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce = 1;
                    AddTxs(txCount: 5, blobsPerTx: 5, account: 0, txs, ref nonce);
                    AddTxs(txCount: 7, blobsPerTx: 1, account: 0, txs, ref nonce);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Take(1));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Single Account, Single Blob");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce = 1;
                    AddTxs(txCount: 5, blobsPerTx: 5, account: 0, txs, ref nonce);
                    AddTxs(txCount: 1, blobsPerTx: 2, account: 0, txs, ref nonce);
                    AddTxs(txCount: 5, blobsPerTx: 1, account: 0, txs, ref nonce);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Take(1));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Single Account, Dual Blob");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce = 1;
                    AddTxs(txCount: 5, blobsPerTx: 5, account: 0, txs, ref nonce);
                    nonce = 1;
                    AddTxs(txCount: 5, blobsPerTx: 1, account: 1, txs, ref nonce);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Take(1));
                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Skip(5).Take(1));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce0 = 1;
                    AddTxs(txCount: 5, blobsPerTx: 5, account: 0, txs, ref nonce0);
                    ulong nonce1 = 2;
                    AddTxs(txCount: 5, blobsPerTx: 3, account: 1, txs, ref nonce1);
                    AddTxs(txCount: 5, blobsPerTx: 1, account: 0, txs, ref nonce0);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Skip(5).Take(2));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts, Nonce Order 1");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce0 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 0, txs, ref nonce0);
                    ulong nonce1 = 1;
                    AddTxs(txCount: 5, blobsPerTx: 4, account: 1, txs, ref nonce1);
                    AddTxs(txCount: 3, blobsPerTx: 1, account: 0, txs, ref nonce0);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Take(1));
                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Skip(6).Take(1));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts, Nonce Order 2");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce0 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 0, txs, ref nonce0, priority: 1);
                    ulong nonce1 = 1;
                    AddTxs(txCount: 2, blobsPerTx: 2, account: 1, txs, ref nonce1, priority: 1);
                    AddTxs(txCount: 3, blobsPerTx: 2, account: 0, txs, ref nonce0, priority: 1);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Skip(1).Take(2));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts, Nonce Order 3");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce0 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 0, txs, ref nonce0, priority: 1);
                    ulong nonce1 = 1;
                    AddTxs(txCount: 2, blobsPerTx: 2, account: 1, txs, ref nonce1, priority: 1);
                    AddTxs(txCount: 3, blobsPerTx: 1, account: 0, txs, ref nonce0, priority: 1);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Skip(1).Take(2));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts, Nonce Order 4");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce0 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 0, txs, ref nonce0, priority: 1);
                    AddTxs(txCount: 3, blobsPerTx: 1, account: 0, txs, ref nonce0, priority: 1);
                    ulong nonce1 = 1;
                    AddTxs(txCount: 2, blobsPerTx: 2, account: 1, txs, ref nonce1, priority: 1);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Skip(4).Take(2));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts, Nonce Order 5a");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce0 = 1;
                    AddTxs(txCount: 2, blobsPerTx: 2, account: 0, txs, ref nonce0, priority: 1);
                    ulong nonce1 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 1, txs, ref nonce1, priority: 1);
                    AddTxs(txCount: 3, blobsPerTx: 1, account: 1, txs, ref nonce1, priority: 1);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Take(2));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts, Nonce Order 5b");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce0 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 0, txs, ref nonce0, priority: 1);
                    ulong nonce1 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 1, txs, ref nonce1, priority: 1);
                    AddTxs(txCount: 3, blobsPerTx: 1, account: 0, txs, ref nonce0, priority: 1);

                    blobTxs.Transactions = txs;

                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Take(1));
                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Skip(2).Take(1));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts, Nonce Order 6");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce0 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 0, txs, ref nonce0, priority: 1);
                    ulong nonce1 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 1, txs, ref nonce1, priority: 1);
                    AddTxs(txCount: 3, blobsPerTx: 1, account: 1, txs, ref nonce1, priority: 1);

                    blobTxs.Transactions = txs;
                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Skip(1).Take(2));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts, Nonce Order 7a");
                }
                {
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    List<Transaction> txs = [];

                    ulong nonce1 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 1, txs, ref nonce1, priority: 1);
                    ulong nonce0 = 1;
                    AddTxs(txCount: 1, blobsPerTx: 5, account: 0, txs, ref nonce0, priority: 1);
                    AddTxs(txCount: 3, blobsPerTx: 1, account: 0, txs, ref nonce0, priority: 1);

                    blobTxs.Transactions = txs;
                    blobTxs.ExpectedSelectedTransactions.AddRange(blobTxs.Transactions.Skip(1).Take(2));

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Multiple Accounts, Nonce Order 7b");
                }

                {
                    // A stale proof version cuts its sender's chain, so the next nonce cannot take a blob slot.
                    ProperTransactionsSelectedTestCase blobTxs = CreateTestCase();
                    blobTxs.Transactions =
                    [
                        CreateBlobTransaction(TestItem.AddressA, TestItem.PrivateKeyA, maxFee: 1000, blobCount: 1, nonce: 1, priority: 10, sidecarSpec: Osaka.Instance),
                        CreateBlobTransaction(TestItem.AddressA, TestItem.PrivateKeyA, maxFee: 1000, blobCount: 1, nonce: 2, priority: 10),
                        CreateBlobTransaction(TestItem.AddressB, TestItem.PrivateKeyB, maxFee: 1000, blobCount: 1, nonce: 1, priority: 1),
                    ];
                    blobTxs.ExpectedSelectedTransactions.Add(blobTxs.Transactions[2]);

                    yield return new TestCaseData(blobTxs).SetName("Blob Transaction Ordering, Stale Proof Version Cuts The Sender Chain");
                }

                static ProperTransactionsSelectedTestCase CreateTestCase()
                {
                    ProperTransactionsSelectedTestCase higherPriorityTransactionsSelected = ProperTransactionsSelectedTestCase.Eip1559Default;
                    IDictionary<Address, (UInt256 Balance, ulong Nonce)> accounts = higherPriorityTransactionsSelected.AccountStates;
                    accounts[TestItem.AddressA] = (1000000, 0);
                    accounts[TestItem.AddressB] = (1000000, 0);
                    higherPriorityTransactionsSelected.ReleaseSpec = Cancun.Instance;
                    higherPriorityTransactionsSelected.BaseFee = 1;
                    return higherPriorityTransactionsSelected;
                }

                void AddTxs(int txCount, int blobsPerTx, int account, List<Transaction> txs, ref ulong nonce, int priority = -1)
                {
                    (Address address, PrivateKey key) eoa = accounts[account];
                    for (int i = 0; i < txCount; i++)
                    {
                        txs.Add(CreateBlobTransaction(eoa.address, eoa.key, maxFee: 1000, blobsPerTx, nonce,
                            priority: priority < 0 ? (uint)(blobsPerTx * 2) : (uint)priority));
                        nonce++;
                    }
                }
            }
        }

        [TestCaseSource(nameof(ProperTransactionsSelectedTestCases))]
        [TestCaseSource(nameof(Eip1559LegacyTransactionTestCases))]
        [TestCaseSource(nameof(Eip1559TestCases))]
        [TestCaseSource(nameof(EnoughShardBlobTransactionsSelectedTestCases))]
        [TestCaseSource(nameof(BlobTransactionOrderingTestCases))]
        public void Proper_transactions_selected(ProperTransactionsSelectedTestCase testCase)
        {
            IReadOnlyList<Transaction> selectedTransactions = SelectTransactions(testCase);
            Assert.That(selectedTransactions, Is.EqualTo(testCase.ExpectedSelectedTransactions).UsingTransactionComparer());
        }

        [Test]
        public void Block_gas_budget_uses_pre_refund_value_for_sender_chain()
        {
            Transaction first = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(1)
                .WithGasPrice(10).WithGasLimit(30_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Transaction second = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(2)
                .WithGasPrice(10).WithGasLimit(30_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;

            first.SpentGas = 10_000;
            first.BlockGasUsed = 20_000;
            second.SpentGas = 10_000;
            second.BlockGasUsed = 20_000;

            ProperTransactionsSelectedTestCase testCase = new()
            {
                ReleaseSpec = Berlin.Instance,
                BaseFee = 0,
                AccountStates = { { TestItem.AddressA, (1_000_000, 1) } },
                Transactions = { first, second },
                GasLimit = 30_000
            };
            testCase.ExpectedSelectedTransactions.Add(first);

            IReadOnlyList<Transaction> selectedTransactions = SelectTransactions(testCase);
            Assert.That(selectedTransactions, Is.EqualTo(testCase.ExpectedSelectedTransactions).UsingTransactionComparer());
        }

        private static IReadOnlyList<Transaction> SelectTransactions(ProperTransactionsSelectedTestCase testCase)
        {
            IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
            ISpecProvider specProvider = Substitute.For<ISpecProvider>();

            Hash256 SetAccountStates(IEnumerable<Address> missingAddresses)
            {
                HashSet<Address> missingAddressesSet = missingAddresses.ToHashSet();

                using IDisposable _ = stateProvider.BeginScope(IWorldState.PreGenesis);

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
                return stateProvider.StateRoot;
            }

            ITxPool transactionPool = Substitute.For<ITxPool>();
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            Block block = Build.A.Block.WithNumber(0).TestObject;
            blockTree.Head.Returns(block);
            IReleaseSpec spec = testCase.ReleaseSpec;
            specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
            TransactionComparerProvider transactionComparerProvider =
                new(specProvider, blockTree);
            IComparer<MempoolTransaction> defaultComparer = transactionComparerProvider.GetDefaultComparer();
            IComparer<MempoolTransaction> comparer = CompareTxByNonce.Instance.ForMempool().ThenBy(defaultComparer);

            Dictionary<AddressAsKey, MempoolTransaction[]> GroupTransactions(bool supportBlobs) =>
                testCase.Transactions
                    .Where(t => t.SenderAddress is not null)
                    .Where(t => t.SupportsBlobs == supportBlobs)
                    .GroupBy(t => t.SenderAddress)
                    .ToDictionary(
                        g => new AddressAsKey(g.Key!),
                        g => g.Select(static t => (MempoolTransaction)t).OrderBy(t => t, comparer).ToArray());

            Dictionary<AddressAsKey, MempoolTransaction[]> transactions = GroupTransactions(false);
            Dictionary<AddressAsKey, MempoolTransaction[]> blobTransactions = GroupTransactions(true);
            transactionPool.GetPendingForProduction(Arg.Any<BlockHeader>(), Arg.Any<bool>(), Arg.Any<UInt256>())
                .Returns(new PendingTransactionsView(transactions, blobTransactions, isRevalidated: true));
            foreach (MempoolTransaction[] senderBlobTxs in blobTransactions.Values)
            {
                for (int i = 0; i < senderBlobTxs.Length; i++)
                {
                    MempoolTransaction blobTx = new(senderBlobTxs[i].Transaction, BlobSidecars.TryGetValue(senderBlobTxs[i].Transaction, out ShardBlobNetworkWrapper? sidecar) ? sidecar : null);
                    senderBlobTxs[i] = new LightTransaction(blobTx);
                    transactionPool.TryGetPendingBlobTransaction(Arg.Is<Hash256>(h => h == blobTx.Hash),
                        out Arg.Any<MempoolTransaction?>()).Returns(x =>
                    {
                        x[1] = blobTx;
                        return true;
                    });
                }
            }

            BlocksConfig blocksConfig = new() { MinGasPrice = testCase.MinGasPriceForMining };
            ITxFilterPipeline txFilterPipeline = new TxFilterPipelineBuilder(LimboLogs.Instance)
                .WithMinGasPriceFilter(blocksConfig)
                .WithBaseFeeFilter()
                .Build;

            Hash256 stateRoot = SetAccountStates(testCase.MissingAddresses);

            TxPoolTxSource poolTxSource = new(transactionPool, specProvider,
                transactionComparerProvider, LimboLogs.Instance, txFilterPipeline, blocksConfig,
                new SpecChangeTxValidator(specProvider.ChainId));

            BlockHeaderBuilder parentHeader = Build.A.BlockHeader.WithStateRoot(stateRoot).WithBaseFee(testCase.BaseFee);
            if (spec.IsEip4844Enabled)
            {
                parentHeader = parentHeader.WithExcessBlobGas(0);
            }

            BlockHeader parent = parentHeader.TestObject;
            BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(parent.Number + 1).TestObject;
            return poolTxSource.GetTransactions(parent, targetBlock, testCase.GasLimit).Select(static tx => tx.Transaction).ToArray();
        }

        public class ProperTransactionsSelectedTestCase
        {
            public IDictionary<Address, (UInt256 Balance, ulong Nonce)> AccountStates { get; } =
                new Dictionary<Address, (UInt256 Balance, ulong Nonce)>();

            public List<Transaction> Transactions { get; set; } = [];
            public ulong GasLimit { get; set; }
            public List<Transaction> ExpectedSelectedTransactions { get; } = [];
            public UInt256 MinGasPriceForMining { get; set; } = 1;

            public required IReleaseSpec ReleaseSpec { get; set; }

            public UInt256 BaseFee { get; set; }

            public static ProperTransactionsSelectedTestCase Default =>
                new()
                {
                    AccountStates = { { TestItem.AddressA, (1000, 1) } },
                    Transactions =
                    {
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(3).WithValue(1)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(1).WithValue(10)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(2).WithValue(10)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject
                    },
                    GasLimit = 10000000,
                    ReleaseSpec = Berlin.Instance
                };

            public static ProperTransactionsSelectedTestCase Eip1559DefaultLegacyTransactions =>
                new()
                {
                    ReleaseSpec = London.Instance,
                    BaseFee = 1.GWei,
                    AccountStates = { { TestItem.AddressA, (1000, 1) } },
                    Transactions =
                    {
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(3).WithValue(1)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(1).WithValue(10)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(2).WithValue(10)
                            .WithGasPrice(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject
                    },
                    GasLimit = 10000000
                };

            public static ProperTransactionsSelectedTestCase Eip1559Default =>
                new()
                {
                    ReleaseSpec = London.Instance,
                    BaseFee = 1.GWei,
                    AccountStates = { { TestItem.AddressA, (1000, 1) } },
                    Transactions =
                    {
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithType(TxType.EIP1559).WithNonce(3).WithValue(1)
                            .WithMaxFeePerGas(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithType(TxType.EIP1559).WithNonce(1).WithValue(10)
                            .WithMaxFeePerGas(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithType(TxType.EIP1559).WithNonce(2).WithValue(10)
                            .WithMaxFeePerGas(10).WithGasLimit(10).SignedAndResolved(TestItem.PrivateKeyA).TestObject
                    },
                    GasLimit = 10000000
                };

            public List<Address> MissingAddresses { get; } = [];
        }
    }
}
