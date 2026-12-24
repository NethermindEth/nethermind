// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.TxPool.Test
{
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public class TransactionExtensionsTests
    {
        [Test]
        public void CalculatePayableGasPrice_returns_expected_results([ValueSource(nameof(TransactionPayableGasPriceCases))]
            TransactionPayableGasPrice test)
        {
            Transaction tx = new();
            tx.Type = test.Type;
            tx.GasPrice = test.GasPrice;
            tx.GasLimit = test.GasLimit;
            tx.Value = test.Value;
            tx.DecodedMaxFeePerGas = test.FeeCap;

            UInt256 payableGasPrice = tx.CalculateAffordableGasPrice(test.IsEip1559Enabled, test.BaseFee, test.AccountBalance);
            Assert.That(payableGasPrice, Is.EqualTo(test.ExpectedPayableGasPriceResult));
        }

        private const long DisplacedCost = 7_000;
        private const long LaterCost = 11_000;
        private const long KeyedCost = 5_000;

        /// <remarks>Ascending nonce order lets the walk for a new nonce stop at the first later entry, but an
        /// EIP-8250 domain past that cut is an independent liability, so the exit only holds before activation.</remarks>
        [TestCase(false, 0L, TestName = "before activation the walk for a new nonce stops at a later nonce")]
        [TestCase(true, KeyedCost, TestName = "after activation the keyed liability past it is still summed")]
        public void IsOverflowWhenSummingSenderBucket_walks_past_a_later_nonce_only_after_activation(bool keyedNoncesEnabled, long expected)
        {
            Transaction later = OrdinaryTx(nonce: 2, LaterCost, TestItem.KeccakA);
            Transaction incoming = OrdinaryTx(nonce: 1, DisplacedCost, TestItem.KeccakC);

            bool overflow = incoming.IsOverflowWhenSummingSenderBucket(
                FrameTxFilterTestPools.Pool(blobs: false, later, KeyedTx(nonce: 3, KeyedCost, TestItem.KeccakB)),
                accountNonce: 1, unreservedOnly: false, keyedNoncesEnabled, out UInt256 cumulativeCost);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(overflow, Is.False);
                Assert.That(cumulativeCost, Is.EqualTo((UInt256)expected));
            }
        }

        /// <remarks>The control: with no keyed domain in the bucket the two readings must agree, so the guard
        /// above changes only what it is meant to. A new nonce owes what is ahead of it; a replacement also owes
        /// what stays pending behind the transaction it displaces, but never that transaction.</remarks>
        [Test]
        public void IsOverflowWhenSummingSenderBucket_is_unchanged_by_activation_over_an_account_domain_bucket([Values] bool keyedNoncesEnabled, [Values] bool replacement)
        {
            const long aheadCost = 3_000;
            Transaction ahead = OrdinaryTx(nonce: 0, aheadCost, TestItem.KeccakA);
            Transaction displaced = OrdinaryTx(nonce: 1, DisplacedCost, TestItem.KeccakB);
            Transaction later = OrdinaryTx(nonce: 2, LaterCost, TestItem.KeccakD);
            Transaction incoming = OrdinaryTx(nonce: 1, DisplacedCost, TestItem.KeccakC);

            bool overflow = incoming.IsOverflowWhenSummingSenderBucket(
                replacement
                    ? FrameTxFilterTestPools.Pool(blobs: false, ahead, displaced, later)
                    : FrameTxFilterTestPools.Pool(blobs: false, ahead, later),
                accountNonce: 0, unreservedOnly: false, keyedNoncesEnabled, out UInt256 cumulativeCost);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(overflow, Is.False);
                Assert.That(cumulativeCost, Is.EqualTo((UInt256)(replacement ? aheadCost + LaterCost : aheadCost)));
            }
        }

        /// <remarks>A keyed replacement owes what stays pending behind it in its own domain. An entry with the
        /// same sequence in another domain is not displaced, so it is owed and does not make a replacement.</remarks>
        [TestCase(1UL, DisplacedCost + LaterCost, TestName = "a keyed replacement owes the later sequences of its domain")]
        [TestCase(2UL, DisplacedCost + DisplacedCost, TestName = "the same sequence in another domain is not displaced")]
        public void IsOverflowWhenSummingSenderBucket_sums_what_stays_behind_a_keyed_replacement(ulong pendingNonceKey, long expected)
        {
            Transaction incoming = KeyedTx(nonce: 1, DisplacedCost, TestItem.KeccakC).Transaction;

            bool overflow = incoming.IsOverflowWhenSummingSenderBucket(
                FrameTxFilterTestPools.Pool(blobs: false,
                    OrdinaryTx(nonce: 0, DisplacedCost, TestItem.KeccakA),
                    KeyedTx(nonce: 1, DisplacedCost, TestItem.KeccakB, pendingNonceKey),
                    KeyedTx(nonce: 2, LaterCost, TestItem.KeccakD)),
                accountNonce: 0, unreservedOnly: false, keyedNoncesEnabled: true, out UInt256 cumulativeCost);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(overflow, Is.False);
                Assert.That(cumulativeCost, Is.EqualTo((UInt256)expected));
            }
        }

        [Test]
        public void Sender_bucket_reports_overflow_before_the_last_pending_transaction()
        {
            Transaction first = OrdinaryTx(0, 1, TestItem.KeccakA);
            first.Value = UInt256.MaxValue;
            Transaction later = OrdinaryTx(1, 1, TestItem.KeccakB);
            Transaction incoming = OrdinaryTx(2, 1, TestItem.KeccakC);

            bool overflow = incoming.IsOverflowWhenSummingSenderBucket(
                FrameTxFilterTestPools.Pool(blobs: false, first, later),
                accountNonce: 0, unreservedOnly: false, keyedNoncesEnabled: false, out _);

            Assert.That(overflow, Is.True);
        }

        private static Transaction OrdinaryTx(ulong nonce, long cost, Hash256 hash) =>
            Build.A.Transaction
                .WithSenderAddress(TestItem.AddressA)
                .WithNonce(nonce)
                .WithGasLimit(1)
                .WithGasPrice((UInt256)cost)
                .WithValue(0)
                .WithHash(hash)
                .TestObject;

        /// <summary>A frame transaction in its own EIP-8250 domain, priced at what admission recorded.</summary>
        private static MempoolTransaction KeyedTx(ulong nonce, long cost, Hash256 hash, ulong nonceKey = 1)
        {
            MempoolTransaction tx = Build.A.Transaction
                .WithType(TxType.FrameTx)
                .WithSenderAddress(TestItem.AddressA)
                .WithNonce(nonce)
                .WithNonceKeys([(UInt256)nonceKey])
                .WithHash(hash)
                .TestObject;
            tx.PayerExposure = (UInt256)cost;
            return tx;
        }

        public class TransactionPayableGasPrice
        {
            public int Lp { get; set; }
            public UInt256 BaseFee { get; set; }
            public ulong FeeCap { get; set; }
            public UInt256 GasPrice { get; set; }
            public TxType Type { get; set; }
            public ulong GasLimit { get; set; }
            public ulong Value { get; set; }
            public bool IsEip1559Enabled { get; set; }

            public UInt256 AccountBalance { get; set; }
            public UInt256 ExpectedPayableGasPriceResult { get; set; }

            public override string ToString() =>
                $"Lp: {Lp}, ExpectedPayableGasPriceResult: {ExpectedPayableGasPriceResult}";
        }

        public static IEnumerable<TransactionPayableGasPrice> TransactionPayableGasPriceCases
        {
            get
            {
                /* Legacy transactions before 1559 fork:*/
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 1,
                    GasPrice = 10,
                    AccountBalance = 100,
                    ExpectedPayableGasPriceResult = 10
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 2,
                    GasPrice = 21,
                    GasLimit = 100,
                    AccountBalance = 2100,
                    ExpectedPayableGasPriceResult = 21
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 3,
                    GasPrice = 21,
                    GasLimit = 100,
                    Value = 3,
                    AccountBalance = 2100,
                    ExpectedPayableGasPriceResult = 21
                };

                /*Legacy after 1559 fork:*/
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 4,
                    IsEip1559Enabled = true,
                    GasPrice = 10,
                    GasLimit = 300,
                    Value = 5,
                    AccountBalance = 3005,
                    ExpectedPayableGasPriceResult = 10
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 5,
                    IsEip1559Enabled = true,
                    GasPrice = 10,
                    GasLimit = 300,
                    Value = 5,
                    BaseFee = 500,
                    AccountBalance = 3005,
                    ExpectedPayableGasPriceResult = 10
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 6,
                    IsEip1559Enabled = true,
                    GasPrice = 10,
                    GasLimit = 300,
                    Value = 5,
                    BaseFee = 5,
                    AccountBalance = 3004,
                    ExpectedPayableGasPriceResult = 10
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 7,
                    IsEip1559Enabled = true,
                    GasPrice = 0,
                    GasLimit = 300,
                    Value = 0,
                    BaseFee = 5,
                    AccountBalance = 100000,
                    ExpectedPayableGasPriceResult = 0
                };

                /* Eip1559 transactions before 1559 fork:*/
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 8,
                    Type = TxType.EIP1559,
                    GasPrice = 10,
                    GasLimit = 300,
                    FeeCap = 500,
                    Value = 5,
                    AccountBalance = 3005,
                    ExpectedPayableGasPriceResult = 10
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 9,
                    Type = TxType.EIP1559,
                    GasPrice = 10,
                    GasLimit = 300,
                    Value = 5,
                    AccountBalance = 3004,
                    ExpectedPayableGasPriceResult = 10
                };

                /* Eip1559 transactions after 1559 fork:*/
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 10,
                    IsEip1559Enabled = true,
                    Type = TxType.EIP1559,
                    GasPrice = 10,
                    GasLimit = 300,
                    FeeCap = 500,
                    Value = 5,
                    BaseFee = 20,
                    AccountBalance = 10000,
                    ExpectedPayableGasPriceResult = 30
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 11,
                    IsEip1559Enabled = true,
                    Type = TxType.EIP1559,
                    GasPrice = 10,
                    GasLimit = 300,
                    FeeCap = 500,
                    Value = 5,
                    BaseFee = 20,
                    AccountBalance = 2000,
                    ExpectedPayableGasPriceResult = 6
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 12,
                    IsEip1559Enabled = true,
                    Type = TxType.EIP1559,
                    GasPrice = 10,
                    GasLimit = 300,
                    FeeCap = 500,
                    Value = 5,
                    BaseFee = 20,
                    AccountBalance = 305,
                    ExpectedPayableGasPriceResult = 1
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 13,
                    IsEip1559Enabled = true,
                    Type = TxType.EIP1559,
                    GasPrice = 10,
                    GasLimit = 300,
                    FeeCap = 500,
                    Value = 5,
                    BaseFee = 20,
                    AccountBalance = 304,
                    ExpectedPayableGasPriceResult = 0
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 14,
                    IsEip1559Enabled = true,
                    Type = TxType.EIP1559,
                    GasPrice = 0,
                    GasLimit = 300,
                    FeeCap = 500,
                    Value = 5,
                    BaseFee = 20,
                    AccountBalance = 10000,
                    ExpectedPayableGasPriceResult = 20
                };
                yield return new TransactionPayableGasPrice()
                {
                    Lp = 15,
                    IsEip1559Enabled = true,
                    Type = TxType.EIP1559,
                    GasPrice = 0,
                    GasLimit = 300,
                    FeeCap = 10,
                    Value = 5,
                    BaseFee = 20,
                    AccountBalance = 10000,
                    ExpectedPayableGasPriceResult = 10
                };
            }
        }

        // Frame transactions carry no max_fee_per_blob_gas: the max_fee budget must cover the blob gas instead.
        [TestCase(2 * Eip4844Constants.GasPerBlob, ExpectedResult = true, TestName = "CanPayForBlobGas_FrameTx_BudgetCoversBlobGas")]
        [TestCase(2 * Eip4844Constants.GasPerBlob - 1, ExpectedResult = false, TestName = "CanPayForBlobGas_FrameTx_BudgetShortOfBlobGas")]
        public bool CanPayForBlobGas_FrameTx(ulong maxFee)
        {
            Transaction tx = new()
            {
                Type = TxType.FrameTx,
                BlobVersionedHashes = [new byte[32]],
                MaxFee = maxFee,
            };

            Assert.That(tx.IsBelowBlobBaseFee(2), Is.Not.EqualTo(tx.CanPayForBlobGas(2)), "the pool gates and the broadcast gate agree");
            return tx.CanPayForBlobGas(currentPricePerBlobGas: 2);
        }

        // max_fee bounds the whole fee of a frame transaction, blob gas included.
        [Test]
        public void IsOverflowInTxCostAndValue_FrameTx_IsTheBudgetPlusValue()
        {
            Transaction tx = new()
            {
                Type = TxType.FrameTx,
                GasLimit = 1_000,
                BlobVersionedHashes = [new byte[32]],
                MaxFee = 5_000,
                DecodedMaxFeePerGas = 5,
                Value = 7,
            };

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tx.IsOverflowInTxCostAndValue(out UInt256 cost), Is.False);
                Assert.That(cost, Is.EqualTo((UInt256)5_007));
            }
        }
    }
}
