// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using CkzgLib;
using Nethermind.Blockchain;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Threading;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.Contract.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.ChainSpecStyle.Json;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Evm.State;
using Nethermind.TxPool.Collections;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Spec;

namespace Nethermind.TxPool.Test
{
    [TestFixture]
    public partial class TxPoolTests
    {
        private static readonly TimeSpan BlockedStorageReleaseTimeout = TimeSpan.FromMilliseconds(Timeout * 3);

        [Test]
        public void should_reject_blob_tx_if_blobs_not_supported([Values(true, false)] bool isBlobSupportEnabled)
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = isBlobSupportEnabled ? BlobsSupportMode.InMemory : BlobsSupportMode.Disabled };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());

            MempoolTransaction tx = Build.A.Transaction
                .WithNonce(0)
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(isBlobSupportEnabled
                ? AcceptTxResult.Accepted
                : AcceptTxResult.NotSupportedTxType));
        }

        // A type-3 declaring no blobs is the SupportsBlobs-true/CarriesBlobs-false shape; the inverse, a
        // blob-carrying frame tx, is pinned by Frame_tx_pool_routing_follows_the_blob_count. New here: the pool counts.
        [Test]
        public void should_reject_blob_tx_with_empty_blob_hashes()
        {
            _txPool = CreatePool(new TxPoolConfig(), GetCancunSpecProvider());

            Transaction tx = BuildBlobTxDeclaringNoBlobs([])
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
                Assert.That(result.ToString(), Does.Contain(TxErrorMessages.BlobTxMissingBlobs));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
            }
        }

        // The absent-hash-list variant cannot be encoded, so it cannot be signed, hashed, gossiped or stored, and
        // decoding always yields a list. In-process producers normalise it to the empty list covered above.
        [Test]
        public void blob_tx_with_absent_blob_hashes_cannot_be_encoded()
        {
            Transaction tx = BuildBlobTxDeclaringNoBlobs(null).TestObject;

            Assert.That(() => TxDecoder.Instance.Encode(tx), Throws.TypeOf<RlpReaderException>()
                .With.Message.Contains($"{nameof(Transaction.BlobVersionedHashes)} is required"));
        }

        private static TransactionBuilder<Transaction> BuildBlobTxDeclaringNoBlobs(byte[][]? blobVersionedHashes) =>
            Build.A.Transaction
                .WithType(TxType.Blob)
                .WithNonce(0)
                .WithTo(TestItem.AddressB)
                .WithMaxFeePerBlobGas(1)
                .WithBlobVersionedHashes(blobVersionedHashes)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei);

        [Test]
        public void should_reject_blob_tx_if_max_size_is_exceeded([Values(true, false)] bool sizeExceeded, [Values(1, 2, 3, 4, 5, 6)] int numberOfBlobs)
        {
            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(numberOfBlobs)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithMaxFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            TxPoolConfig txPoolConfig = new() { MaxBlobTxSize = tx.Transaction.GetLength() - (sizeExceeded ? 1 : 0) };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(sizeExceeded ? AcceptTxResult.MaxTxSizeExceeded : AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(sizeExceeded ? 0 : 1));
            }
        }

        [Test]
        public void should_calculate_blob_tx_size_properly([Values(1, 2, 3, 4, 5, 6)] int numberOfBlobs)
        {
            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(numberOfBlobs)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithMaxFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            TxPoolConfig txPoolConfig = new() { MaxBlobTxSize = tx.Transaction.GetLength() };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            _txPool.TryGetPendingBlobTransaction(tx.Hash!, out MempoolTransaction? blobTx);
            Assert.That(blobTx!.GetLength(), Is.GreaterThan((int)txPoolConfig.MaxBlobTxSize));
        }


        [Test]
        public void blob_pool_size_should_be_correct([Values(true, false)] bool persistentStorageEnabled)
        {
            const int poolSize = 10;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = persistentStorageEnabled ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                PersistentBlobStorageSize = persistentStorageEnabled ? poolSize : 0,
                InMemoryBlobPoolSize = persistentStorageEnabled ? 0 : poolSize
            };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            for (int i = 0; i < poolSize; i++)
            {
                MempoolTransaction tx = Build.A.Transaction
                    .WithNonce(i)
                    .WithShardBlobTxTypeAndFields()
                    .WithMaxFeePerGas(1.GWei + (UInt256)(100 - i))
                    .WithMaxPriorityFeePerGas(1.GWei + (UInt256)(100 - i))
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(poolSize));
            }
        }

        [TestCase(TxType.EIP1559, 0, 5, 100)]
        [TestCase(TxType.Blob, 5, 0, 100)]
        [TestCase(TxType.EIP1559, 10, 0, 10)]
        [TestCase(TxType.Blob, 0, 15, 15)]
        [TestCase(TxType.EIP1559, 20, 25, 20)]
        [TestCase(TxType.Blob, 30, 35, 35)]
        public void should_reject_txs_with_nonce_too_far_in_future(TxType txType, int maxPendingTxs, int maxPendingBlobTxs, int expectedNumberOfAcceptedTxs)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.InMemory,
                Size = 100,
                MaxPendingTxsPerSender = maxPendingTxs,
                MaxPendingBlobTxsPerSender = maxPendingBlobTxs
            };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction[] txs = new MempoolTransaction[txPoolConfig.Size];
            Parallel.For(0, txPoolConfig.Size, (nonce) =>
            {
                txs[nonce] = Build.A.Transaction
                    .WithNonce(nonce)
                    .WithType(txType)
                    .WithShardBlobTxTypeAndFieldsIfBlobTx()
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            });

            for (int nonce = 0; nonce < txPoolConfig.Size; nonce++)
            {
                Assert.That(_txPool.SubmitTx(txs[nonce], TxHandlingOptions.None), Is.EqualTo(nonce > expectedNumberOfAcceptedTxs
                    ? AcceptTxResult.NonceTooFarInFuture
                    : AcceptTxResult.Accepted));
            }
        }

        [Test]
        public void should_reject_tx_with_FeeTooLow_even_if_is_blob_type([Values(true, false)] bool isBlob, [Values(true, false)] bool persistentStorageEnabled)
        {
            const int poolSize = 10;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = persistentStorageEnabled ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                Size = isBlob ? 0 : poolSize,
                PersistentBlobStorageSize = persistentStorageEnabled ? poolSize : 0,
                InMemoryBlobPoolSize = persistentStorageEnabled ? 0 : poolSize
            };

            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            for (int i = 0; i < poolSize; i++)
            {
                MempoolTransaction tx = Build.A.Transaction
                    .WithNonce(i)
                    .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
                    .WithShardBlobTxTypeAndFieldsIfBlobTx()
                    .WithMaxFeePerGas(1.GWei + (UInt256)(100 - i))
                    .WithMaxPriorityFeePerGas(1.GWei + (UInt256)(100 - i))
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(isBlob ? 0 : poolSize));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(isBlob ? poolSize : 0));
            }

            MempoolTransaction feeTooLowTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
                .WithShardBlobTxTypeAndFieldsIfBlobTx()
                .WithMaxFeePerGas(1.GWei + UInt256.One)
                .WithMaxPriorityFeePerGas(1.GWei + UInt256.One)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).MempoolTestObject;

            Assert.That(_txPool.SubmitTx(feeTooLowTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FeeTooLow));
        }

        [Test]
        public void should_add_blob_tx_and_return_when_requested([Values(true, false)] bool isPersistentStorage)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                Size = 10
            };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction blobTxAdded = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            Transaction blobTx = blobTxAdded.Transaction;

#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(_txPool.SubmitTx(blobTxAdded, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.TryGetPendingTransaction(blobTx.Hash!, out MempoolTransaction? blobTxReturned), Is.True);
            Assert.That(blobTxReturned, Is.EqualTo(blobTxAdded).UsingMempoolTransactionComparer());
            Assert.That(_txPool.TryGetPendingTransactionWithoutBlobs(blobTx.Hash!, out MempoolTransaction? metadataTx), Is.True);

            ShardBlobNetworkWrapper fullWrapper = blobTxReturned!.NetworkWrapper!;
            ShardBlobNetworkWrapper metadataWrapper = metadataTx!.NetworkWrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(fullWrapper.HasFullBlobs(), Is.True);
                Assert.That(metadataWrapper.Blobs, Is.Empty);
                Assert.That(metadataWrapper.CellMask, Is.EqualTo(BlobCellMask.Empty));
                Assert.That(metadataWrapper.Cells, Is.Null);
                Assert.That(metadataWrapper.Commitments, Is.SameAs(fullWrapper.Commitments));
                Assert.That(metadataWrapper.Proofs, Is.SameAs(fullWrapper.Proofs));
            }

            Assert.That(blobTxStorage.TryGet(blobTx.Hash, blobTx.SenderAddress!, blobTxAdded.Timestamp, out MempoolTransaction? blobTxFromDb), Is.EqualTo(isPersistentStorage)); // additional check for persistent db
            if (isPersistentStorage)
            {
                Assert.That(blobTxFromDb, Is.EqualTo(blobTxAdded).UsingMempoolTransactionComparer());
            }
        }

        [Test]
        public async Task should_revalidate_persistent_blob_transactions_after_fork()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            TestSpecProvider provider = new(Osaka.Instance)
            {
                NextForkSpec = Amsterdam.Instance,
                ForkOnBlockNumber = head.Number + 1
            };

            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                PersistentBlobStorageSize = 1
            };
            CountingBlobTxStorage storage = new();
            _txPool = CreatePool(txPoolConfig, provider, txStorage: storage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithAccessList(BuildUnderGassedAccessList())
                .WithGasLimit(UnderGassedTransactionGasLimit)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .MempoolTestObject;
            transaction.Timestamp = 42;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));

            storage.ResetTryGetCount();
            await AddEmptyBlock();
            Assert.That(() => _txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader), Is.True.After(Timeout, 10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(storage.LastTryGetManyFound, Is.EqualTo(1));
                Assert.That(storage.TryGetCount, Is.Zero);
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
            }
        }

        [Test]
        public async Task should_revalidate_blob_body_held_by_pending_storage_update()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Osaka.Instance)
            {
                NextForkSpec = Amsterdam.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4
            };
            FailingBlobTxUpdateStorage storage = new();
            await using TxPool txPool = CreatePool(txPoolConfig, provider, txStorage: storage);
            _txPool = txPool;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA, releaseSpec: Osaka.Instance);
            ShardBlobNetworkWrapper wrapper = transaction.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, updateMask, out byte[][] updateCells), Is.True);
            transaction = ConvertToSparseBlobTransaction(transaction, initialMask);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.MergeBlobCells(transaction.Hash!, updateMask, updateCells), Is.EqualTo(BlobCellMergeResult.Accepted));

            MempoolTransaction cacheEvictor = CreateBlobTx(TestItem.PrivateKeyB, releaseSpec: Osaka.Instance);
            Assert.That(_txPool.SubmitTx(cacheEvictor, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            storage.DeletePersistedTransaction(transaction);

            await AddEmptyBlock();
            Assert.That(() => _txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader), Is.True.After(Timeout, 10));

            bool found = _txPool.TryGetPendingBlobTransaction(transaction.Hash!, out MempoolTransaction? pendingTransaction);
            BlobCellMask pendingMask = found
                ? pendingTransaction!.NetworkWrapper!.CellMask
                : BlobCellMask.Empty;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(2));
                Assert.That(found, Is.True);
                Assert.That(pendingMask, Is.EqualTo(initialMask | updateMask));
            }
        }

        [Test]
        public async Task should_revalidate_persistent_blob_transactions_on_startup()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                PersistentBlobStorageSize = 1
            };
            IBlobTxStorage blobTxStorage = new BlobTxStorage();

            _txPool = CreatePool(txPoolConfig, new TestSpecProvider(Osaka.Instance), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithAccessList(BuildUnderGassedAccessList())
                .WithGasLimit(UnderGassedTransactionGasLimit)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));

            await _txPool.DisposeAsync();

            _txPool = CreatePool(txPoolConfig, new TestSpecProvider(Amsterdam.Instance), txStorage: blobTxStorage);

            Assert.That(() => _txPool.GetPendingBlobTransactionsCount(), Is.Zero.After(Timeout, 10));
        }

        [Test]
        public async Task should_know_persisted_blob_tx_after_restart_while_it_stays_pooled([Values] bool senderCanPayAtRestart)
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.Storage, Size = 10 };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction blobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithValue(1)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            Assert.That(_txPool.SubmitTx(blobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            await _txPool.DisposeAsync();

            if (!senderCanPayAtRestart) EnsureSenderBalance(TestItem.AddressA, UInt256.Zero);
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);
            await AddEmptyBlock();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(blobTx.Hash!, out _), Is.EqualTo(senderCanPayAtRestart), "restored from storage");
                Assert.That(_txPool.IsKnown(blobTx.Hash), Is.EqualTo(senderCanPayAtRestart), "a pooled tx announced by a peer must not be fetched again");
            }

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            _txPool.ResetAddress(TestItem.AddressA);
            Assert.That(_txPool.SubmitTx(blobTx, TxHandlingOptions.None),
                Is.EqualTo(senderCanPayAtRestart ? AcceptTxResult.AlreadyKnown : AcceptTxResult.Accepted));
        }

        [Test]
        public async Task should_skip_full_blob_revalidation_on_unchanged_restart()
        {
            BlockHeader head = _blockTree.Head!.Header;
            _blockTree.BestSuggestedHeader = head;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                PersistentBlobStorageSize = 1
            };
            TrackingBlobTxStorage storage = new();
            TestSpecProvider specProvider = new(Cancun.Instance);

            _txPool = CreatePool(txPoolConfig, specProvider, txStorage: storage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA, releaseSpec: Cancun.Instance);
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(
                () => ((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(),
                Is.Not.Null.After(Timeout, 10));
            await _txPool.DisposeAsync();

            storage.ResetFullReadCount();
            _txPool = CreatePool(txPoolConfig, specProvider, txStorage: storage);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.IsRevalidatedFor(head), Is.True);
                Assert.That(storage.FullReadCount, Is.Zero);
            }
        }

        [Test]
        public async Task should_not_reuse_persisted_validation_for_validator_without_fingerprint()
        {
            BlockHeader head = _blockTree.Head!.Header;
            _blockTree.BestSuggestedHeader = head;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                PersistentBlobStorageSize = 1
            };
            TrackingBlobTxStorage storage = new();
            TestSpecProvider specProvider = new(Cancun.Instance);
            ITxValidator acceptingValidator = Substitute.For<ITxValidator>();
            acceptingValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(ValidationResult.Success);

            _txPool = CreatePool(txPoolConfig, specProvider, txStorage: storage, specChangeTxValidator: acceptingValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA, releaseSpec: Cancun.Instance);
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            await _txPool.DisposeAsync();

            ITxValidator rejectingValidator = Substitute.For<ITxValidator>();
            rejectingValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>())
                .Returns(new ValidationResult("changed validator behavior"));
            storage.ResetFullReadCount();
            _txPool = CreatePool(txPoolConfig, specProvider, txStorage: storage, specChangeTxValidator: rejectingValidator);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => _txPool.GetPendingBlobTransactionsCount(), Is.Zero.After(Timeout, 10));
                Assert.That(() => _txPool.IsRevalidatedFor(head), Is.True.After(Timeout, 10));
                Assert.That(storage.FullReadCount, Is.GreaterThan(0));
            }
        }

        [Test]
        public async Task should_revalidate_same_named_spec_on_restart()
        {
            BlockHeader head = _blockTree.Head!.Header;
            _blockTree.BestSuggestedHeader = head;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                PersistentBlobStorageSize = 1
            };
            TrackingBlobTxStorage storage = new();
            IReleaseSpec preForkSpec = new NamedReleaseSpec(Prague.Instance, "Custom");
            IReleaseSpec postForkSpec = new NamedReleaseSpec(Osaka.Instance, "Custom");

            _txPool = CreatePool(txPoolConfig, new TestSpecProvider(preForkSpec), txStorage: storage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Prague.Instance)
                .WithGasLimit(Eip7825Constants.DefaultTxGasLimitCap + 1)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .MempoolTestObject;
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            await _txPool.DisposeAsync();

            _txPool = CreatePool(txPoolConfig, new TestSpecProvider(postForkSpec), txStorage: storage);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => _txPool.GetPendingBlobTransactionsCount(), Is.Zero.After(Timeout, 10));
                Assert.That(() => _txPool.IsRevalidatedFor(head), Is.True.After(Timeout, 10));
            }
        }

        [Test]
        public async Task should_revalidate_differently_named_spec_on_restart()
        {
            BlockHeader head = _blockTree.Head!.Header;
            _blockTree.BestSuggestedHeader = head;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                PersistentBlobStorageSize = 1
            };
            TrackingBlobTxStorage storage = new();
            IReleaseSpec preForkSpec = new NamedReleaseSpec(Cancun.Instance, "Fork A");
            IReleaseSpec postForkSpec = new NamedReleaseSpec(Cancun.Instance, "Fork B");

            _txPool = CreatePool(txPoolConfig, new TestSpecProvider(preForkSpec), txStorage: storage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA, releaseSpec: Cancun.Instance);
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            await _txPool.DisposeAsync();

            storage.ResetFullReadCount();
            _txPool = CreatePool(txPoolConfig, new TestSpecProvider(postForkSpec), txStorage: storage);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => _txPool.IsRevalidatedFor(head), Is.True.After(Timeout, 10));
                Assert.That(storage.FullReadCount, Is.GreaterThan(0));
            }
        }

        [Test]
        public void should_not_load_persistent_blob_rejected_by_light_fork_validation()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            (ChainSpecBasedSpecProvider provider, _) = TestSpecHelper.LoadChainSpec(new ChainSpecJson
            {
                Params = new ChainSpecParamsJson
                {
                    Eip4844TransitionTimestamp = head.Timestamp,
                    Eip7594TransitionTimestamp = head.Timestamp,
                }
            });
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA, releaseSpec: Cancun.Instance);
            IBlobTxStorage storage = Substitute.For<IBlobTxStorage>();
            storage.GetAll().Returns([new LightTransaction(transaction)]);

            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage, PersistentBlobStorageSize = 1 },
                provider,
                txStorage: storage);

            Assert.That(() => _txPool.GetPendingBlobTransactionsCount(), Is.Zero.After(Timeout, 10));
            storage.DidNotReceiveWithAnyArgs().TryGetMany(default!, default, default!);
        }

        [Test]
        public void reloaded_blobs_are_kept_when_head_state_is_unavailable()
        {
            // Soak #13577: after a Flat repair resync, headers/HEAD remain but state was Clear()'d.
            // Persistent blob txs are reloaded and TxPool ctor used to die in UpdateBucketsWithoutRevalidation
            // (MissingTrieNodeException from TryGetAccount) → docker restart loop. Unknown state is not an
            // empty account either: the reloaded blobs must stay pooled and persisted until state is back.
            IBlobTxStorage storage = CreateStorageWithOneReloadedBlobTx();
            ChainHeadInfoProvider headInfo = CreateHeadInfoWithState(_ => throw MissingHeadState());

            Assert.DoesNotThrow(() => _txPool = CreatePoolWithPersistentBlobs(headInfo, storage));

            Assert.That(_txPool!.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
            storage.DidNotReceiveWithAnyArgs().Delete(default, default);
        }

        [Test]
        public async Task reloaded_blobs_see_real_account_once_head_state_is_back()
        {
            const ulong accountNonce = 2;
            bool stateAvailable = false;
            IBlobTxStorage storage = CreateStorageWithOneReloadedBlobTx();
            ChainHeadInfoProvider headInfo = CreateHeadInfoWithState(callInfo =>
            {
                if (!stateAvailable) throw MissingHeadState();
                callInfo[1] = new AccountStruct(accountNonce, UInt256.MaxValue);
                return true;
            });

            _txPool = CreatePoolWithPersistentBlobs(headInfo, storage);
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));

            stateAvailable = true;
            // Had the failed lookup been cached as TotallyEmpty, the pooled nonce-0 tx would yield 1 here.
            Assert.That(_txPool.GetLatestPendingNonce(TestItem.AddressA), Is.EqualTo(accountNonce));

            Block nextBlock = Build.A.Block.WithNumber(_blockTree.Head!.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = nextBlock.Header;
            await RaiseBlockAddedToMainAndWaitForNewHead(nextBlock);
            AssertRevalidatedForHead();

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
            storage.ReceivedWithAnyArgs(1).Delete(default, default);
        }

        // The constructor's head-state guard covers the bucket update only, but restoring a blob-carrying frame tx
        // reads head state first, to index a delegated sender. Neither the missing state nor a sender with code may
        // stop the constructor or leave the second record out of the ledgers, which the checked build compares
        // against the pool at the next head.
        [Test]
        public async Task reloaded_frame_blobs_seed_every_ledger_when_head_state_is_unavailable([Values] bool senderHasCode)
        {
            bool stateAvailable = false;
            MempoolTransaction[] restored = [RestorableFrameBlobTx(nonce: 0, payer: TestItem.AddressC), RestorableFrameBlobTx(nonce: 1, payer: TestItem.AddressD)];
            IBlobTxStorage storage = StorageServing(restored);
            IReadOnlyStateProvider state = Substitute.For<IReadOnlyStateProvider>();
            state.TryGetAccount(Arg.Any<Address>(), out Arg.Any<AccountStruct>()).Returns(callInfo =>
            {
                if (!stateAvailable && !senderHasCode) throw MissingHeadState();
                callInfo[1] = senderHasCode
                    ? new AccountStruct(0, UInt256.MaxValue, Keccak.EmptyTreeHash, TestItem.KeccakA)
                    : new AccountStruct(0, UInt256.MaxValue);
                return true;
            });
            state.GetCode(Arg.Any<Address>()).Returns(_ => stateAvailable ? Array.Empty<byte>() : throw MissingHeadState());
            ChainHeadInfoProvider headInfo = new(new ChainHeadSpecProvider(GetBogotaSpecProvider(), _blockTree), _blockTree, state, _blockProcessing);

            Assert.DoesNotThrow(() => _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage, PersistentBlobStorageSize = 10 },
                GetBogotaSpecProvider(),
                chainHeadInfoProvider: headInfo,
                txStorage: storage));
            Assert.That(_txPool!.GetPendingBlobTransactionsCount(), Is.EqualTo(2));

            stateAvailable = true;
            Block nextBlock = Build.A.Block.WithNumber(_blockTree.Head!.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = nextBlock.Header;
            await RaiseBlockAddedToMainAndWaitForNewHead(nextBlock);
            AssertRevalidatedForHead();
        }

        private MempoolTransaction RestorableFrameBlobTx(ulong nonce, Address payer)
        {
            MempoolTransaction tx = BuildBlobFrameTx(nonce, blobCount: 1, paymaster: payer).Transaction;
            tx.PayerAddress = payer;
            tx.PayerExposure = 1.GWei;
            return tx;
        }

        private IBlobTxStorage CreateStorageWithOneReloadedBlobTx() =>
            StorageServing(CreateBlobTx(TestItem.PrivateKeyA, releaseSpec: Cancun.Instance));

        /// <remarks>
        /// Serves the bodies as well as the light records: the constructor's spec revalidation runs in the background
        /// and evicts a record whose body storage cannot return.
        /// </remarks>
        private static IBlobTxStorage StorageServing(params MempoolTransaction[] restored)
        {
            IBlobTxStorage storage = Substitute.For<IBlobTxStorage>();
            storage.GetAll().Returns(Array.ConvertAll(restored, static tx => tx with { Transaction = new LightTransaction(tx) }));
            storage.TryGetMany(default!, default, default!).ReturnsForAnyArgs(callInfo =>
            {
                TxLookupKey[] keys = callInfo.ArgAt<TxLookupKey[]>(0);
                int count = callInfo.ArgAt<int>(1);
                MempoolTransaction[] results = callInfo.ArgAt<MempoolTransaction[]>(2);
                int found = 0;
                for (int i = 0; i < count; i++)
                {
                    results[i] = Array.Find(restored, tx => tx.Hash!.ValueHash256 == keys[i].Hash)!;
                    if (results[i] is not null) found++;
                }

                return found;
            });
            return storage;
        }

        private ChainHeadInfoProvider CreateHeadInfoWithState(Func<NSubstitute.Core.CallInfo, bool> tryGetAccount)
        {
            IReadOnlyStateProvider state = Substitute.For<IReadOnlyStateProvider>();
            state.TryGetAccount(Arg.Any<Address>(), out Arg.Any<AccountStruct>()).Returns(tryGetAccount);
            return new ChainHeadInfoProvider(new ChainHeadSpecProvider(GetCancunSpecProvider(), _blockTree), _blockTree, state, _blockProcessing);
        }

        private TxPool CreatePoolWithPersistentBlobs(ChainHeadInfoProvider headInfo, IBlobTxStorage storage) => CreatePool(
            new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage, PersistentBlobStorageSize = 1 },
            GetCancunSpecProvider(),
            chainHeadInfoProvider: headInfo,
            txStorage: storage);

        private static MissingTrieNodeException MissingHeadState() =>
            new("State for block 11739434 is unavailable", null, TreePath.Empty, Keccak.Zero);

        [Test]
        public async Task should_allow_rebroadcast_of_blob_with_new_proofs_after_fork_when_balance_is_insufficient()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            (ChainSpecBasedSpecProvider provider, _) = TestSpecHelper.LoadChainSpec(new ChainSpecJson
            {
                Params = new ChainSpecParamsJson
                {
                    Eip4844TransitionTimestamp = head.Timestamp,
                    Eip7594TransitionTimestamp = head.Timestamp + 1,
                }
            });

            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage }, provider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction oldProofTransaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithValue(1)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .MempoolTestObject;

            Assert.That(_txPool.SubmitTx(oldProofTransaction, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            EnsureSenderBalance(TestItem.AddressA, UInt256.Zero);
            await AddEmptyBlock();
            Assert.That(() => _txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader), Is.True.After(Timeout, 10));

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            await AddEmptyBlock();
            IReleaseSpec newProofSpec = provider.GetSpec(new ForkActivation(0, head.Timestamp + 1));
            MempoolTransaction newProofTransaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: newProofSpec)
                .WithValue(1)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .MempoolTestObject;

            Assert.That(_txPool.SubmitTx(newProofTransaction, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
        }

        [Test]
        public async Task should_flush_failed_revalidation_deletes_before_publishing_marker()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            (ChainSpecBasedSpecProvider provider, _) = TestSpecHelper.LoadChainSpec(new ChainSpecJson
            {
                Params = new ChainSpecParamsJson
                {
                    Eip4844TransitionTimestamp = head.Timestamp,
                    Eip7594TransitionTimestamp = head.Timestamp + 1,
                }
            });
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                PersistentBlobStorageSize = 1
            };
            FailingAtomicBlobTxStorage storage = new() { DeleteManyFailuresRemaining = 2 };
            _txPool = CreatePool(txPoolConfig, provider, txStorage: storage);
            Assert.That(((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(), Is.Not.Null);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA, releaseSpec: Cancun.Instance);
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await AddEmptyBlock();
            Assert.That(() => storage.DeleteBatchSizes.Count, Is.EqualTo(1).After(Timeout, 10));
            Assert.That(((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(), Is.Null);

            await AddEmptyBlock();
            Assert.That(() => storage.DeleteBatchSizes.Count, Is.EqualTo(2).After(Timeout, 10));
            Assert.That(((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(), Is.Null);

            await AddEmptyBlock();
            Assert.That(
                () => ((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(),
                Is.Not.Null.After(Timeout, 10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(storage.DeleteBatchSizes, Is.EqualTo(new[] { 1, 1, 1 }));
                Assert.That(storage.GetAll(), Is.Empty);
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
            }
        }

        [Test]
        public void should_not_persist_spec_change_marker_without_validation_fingerprint()
        {
            FailingAtomicBlobTxStorage storage = new();
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage },
                GetCancunSpecProvider(),
                txStorage: storage,
                specChangeTxValidator: Always.Valid);

            Assert.That(((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(), Is.Null);
        }

        [Test]
        public async Task should_not_publish_marker_when_pending_blob_update_delete_fails()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Osaka.Instance)
            {
                NextForkSpec = Amsterdam.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            FailingAtomicBlobTxStorage storage = new()
            {
                ReplaceFailuresRemaining = int.MaxValue,
                DeleteManyFailuresRemaining = int.MaxValue
            };
            _txPool = CreatePool(
                new TxPoolConfig
                {
                    BlobsSupport = BlobsSupportMode.Storage,
                    BlobCacheSize = 1,
                    PersistentBlobStorageSize = 1
                },
                provider,
                txStorage: storage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithAccessList(BuildUnderGassedAccessList())
                .WithGasLimit(UnderGassedTransactionGasLimit)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .MempoolTestObject;
            ShardBlobNetworkWrapper wrapper = transaction.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, updateMask, out byte[][] updateCells), Is.True);
            transaction = ConvertToSparseBlobTransaction(transaction, initialMask);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.MergeBlobCells(transaction.Hash!, updateMask, updateCells), Is.EqualTo(BlobCellMergeResult.Accepted));

            await AddEmptyBlock();

            Assert.That(() => storage.DeleteBatchSizes.Count, Is.GreaterThanOrEqualTo(1).After(Timeout, 10));
            Assert.That(((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(), Is.Null);
        }

        [Test]
        public async Task should_publish_marker_after_in_flight_blob_update_completes_without_another_head()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Osaka.Instance)
            {
                NextForkSpec = Amsterdam.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            using BlockingBlobTxStorage storage = new();
            _txPool = CreatePool(
                new TxPoolConfig
                {
                    BlobsSupport = BlobsSupportMode.Storage,
                    BlobCacheSize = 1,
                    PersistentBlobStorageSize = 1
                },
                provider,
                txStorage: storage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithAccessList(BuildUnderGassedAccessList())
                .WithGasLimit(UnderGassedTransactionGasLimit)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .MempoolTestObject;
            ShardBlobNetworkWrapper wrapper = transaction.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, updateMask, out byte[][] updateCells), Is.True);
            transaction = ConvertToSparseBlobTransaction(transaction, initialMask);
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Task<BlobCellMergeResult> update = RunOnDedicatedThread(() =>
                _txPool.MergeBlobCells(transaction.Hash!, updateMask, updateCells));
            Assert.That(storage.WaitForFirstUpdate(TimeSpan.FromSeconds(5)), Is.True);
            try
            {
                await AddEmptyBlock();
                Assert.That(
                    () => _txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader),
                    Is.True.After(Timeout, 10));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(storage.ReleaseTimedOut, Is.False, "the deadlock guard released the update, so it was no longer in flight");
                    Assert.That(((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(), Is.Null);
                }
            }
            finally
            {
                storage.ReleaseFirstUpdate();
            }

            Assert.That(await update.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(BlobCellMergeResult.Accepted));
            Assert.That(
                () => ((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(),
                Is.Not.Null.After(Timeout, 10));
        }

        [Test]
        public void should_retry_batched_revalidation_deletes_after_storage_failure()
        {
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA);
            MempoolTransaction secondTransaction = CreateBlobTx(TestItem.PrivateKeyB);
            using PersistentBlobTxDistinctSortedPool blobPool = CreateFailingBlobPool(
                transaction,
                out FailingAtomicBlobTxStorage storage,
                out IAccountStateProvider accounts);

            Assert.That(
                () => blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions),
                Throws.TypeOf<InvalidOperationException>());
            Assert.That(blobPool.TryInsert(secondTransaction.Hash, ForBlobPool(secondTransaction), out _), Is.True);
            storage.DeleteManyFailuresRemaining = 1;
            Assert.That(() => blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions), Throws.Nothing);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobPool.Count, Is.Zero);
                Assert.That(storage.DeleteBatchSizes, Is.EqualTo(new[] { 1, 1, 2 }));
            }
        }

        [Test]
        public void should_retain_pending_revalidation_delete_through_failed_reinsertion_update()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 2
            };
            FailingAtomicBlobTxStorage storage = new();
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            ManualTimeProvider timeProvider = new();
            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper wrapper = transaction.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, updateMask, out byte[][] updateCells), Is.True);
            transaction = ConvertToSparseBlobTransaction(transaction, initialMask);
            storage.Add(transaction);
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance, timeProvider);
            IAccountStateProvider accounts = Substitute.For<IAccountStateProvider>();
            UInt256 originalTimestamp = transaction.Timestamp;

            Assert.That(
                () => blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions),
                Throws.TypeOf<InvalidOperationException>());

            transaction.Timestamp += UInt256.One;
            storage.ReplaceFailuresRemaining = 1;
            Assert.That(() => blobPool.TryInsert(transaction.Hash, ForBlobPool(transaction), out _), Throws.TypeOf<InvalidOperationException>());
#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
            Assert.That(blobPool.TryFlushPendingRevalidationDeletes(), Is.False);
#pragma warning restore NUnit2045

            Assert.That(
                blobPool.MergeCells(transaction.Hash!.ValueHash256, updateMask, updateCells),
                Is.EqualTo(BlobCellMergeResult.Accepted));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobPool.TryFlushPendingRevalidationDeletes(), Is.True);
                Assert.That(storage.TryGet(
                    transaction.Hash!.ValueHash256,
                    transaction.SenderAddress!,
                    originalTimestamp,
                    out _), Is.False);
                Assert.That(storage.TryGet(
                    transaction.Hash!.ValueHash256,
                    transaction.SenderAddress!,
                    transaction.Timestamp,
                    out _), Is.True);
            }
        }

        [Test]
        public void should_not_retry_stale_revalidation_delete_after_transaction_is_reinserted([Values] bool changeTimestamp)
        {
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA);
            UInt256 originalTimestamp = transaction.Timestamp;
            using PersistentBlobTxDistinctSortedPool blobPool = CreateFailingBlobPool(
                transaction,
                out FailingAtomicBlobTxStorage storage,
                out IAccountStateProvider accounts);

            Assert.That(
                () => blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions),
                Throws.TypeOf<InvalidOperationException>());
            if (changeTimestamp)
            {
                transaction.Timestamp += UInt256.One;
            }

            Assert.That(blobPool.TryInsert(transaction.Hash, ForBlobPool(transaction), out _), Is.True);
            Assert.That(() => blobPool.UpdatePoolForRevalidation(accounts, KeepAllTransactions), Throws.Nothing);
            bool persisted = storage.TryGet(transaction.Hash, transaction.SenderAddress!, transaction.Timestamp, out _);
            bool obsoleteTransactionPersisted = storage.TryGet(transaction.Hash, transaction.SenderAddress!, originalTimestamp, out _);
            bool elidedTransactionPersisted = storage.TryGetWithoutBlobs(transaction.Hash, transaction.SenderAddress!, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobPool.Count, Is.EqualTo(1));
                Assert.That(storage.DeleteBatchSizes, Is.EqualTo(new[] { 1 }));
                Assert.That(storage.ReplaceDeleteBatchSizes, Is.EqualTo(new[] { 1 }));
                Assert.That(persisted, Is.True);
                Assert.That(obsoleteTransactionPersisted, Is.EqualTo(!changeTimestamp));
                Assert.That(elidedTransactionPersisted, Is.True);
                Assert.That(storage.GetAll(), Is.Not.Empty);
            }
        }

        [Test]
        public void should_consume_retained_delete_when_non_atomic_storage_reinserts_transaction()
        {
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA);
            UInt256 originalTimestamp = transaction.Timestamp;
            using BlockingBlobTxStorage innerStorage = new(failedDeleteCount: 1);
            innerStorage.ReleaseFirstUpdate();
            NonAtomicBlobTxStorage storage = new(innerStorage);
            storage.Add(transaction);
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 2
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            IAccountStateProvider accounts = Substitute.For<IAccountStateProvider>();

            Assert.That(
                () => blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions),
                Throws.TypeOf<InvalidOperationException>());
            transaction.Timestamp += UInt256.One;

            Assert.That(blobPool.TryInsert(transaction.Hash, ForBlobPool(transaction), out _), Is.True);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobPool.TryFlushPendingRevalidationDeletes(), Is.True);
                Assert.That(storage.TryGet(
                    transaction.Hash!.ValueHash256,
                    transaction.SenderAddress!,
                    originalTimestamp,
                    out _), Is.False);
                Assert.That(storage.TryGet(
                    transaction.Hash!.ValueHash256,
                    transaction.SenderAddress!,
                    transaction.Timestamp,
                    out _), Is.True);
            }
        }

        [Test]
        public void should_preserve_retained_delete_when_replacement_fails()
        {
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA);
            UInt256 originalTimestamp = transaction.Timestamp;
            using PersistentBlobTxDistinctSortedPool blobPool = CreateFailingBlobPool(
                transaction,
                out FailingAtomicBlobTxStorage storage,
                out IAccountStateProvider accounts);

            Assert.That(
                () => blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions),
                Throws.TypeOf<InvalidOperationException>());
            transaction.Timestamp += UInt256.One;
            storage.ReplaceFailuresRemaining = 1;
            Assert.That(
                () => blobPool.TryInsert(transaction.Hash, ForBlobPool(transaction), out _),
                Throws.TypeOf<InvalidOperationException>());

            Assert.That(() => blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions), Throws.Nothing);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobPool.Count, Is.Zero);
                Assert.That(storage.DeleteBatchSizes, Is.EqualTo(new[] { 1, 2 }));
                Assert.That(storage.TryGet(transaction.Hash, transaction.SenderAddress!, originalTimestamp, out _), Is.False);
                Assert.That(storage.GetAll(), Is.Empty);
            }
        }

        [Test]
        public void should_delete_newer_body_after_replacement_commits_then_throws()
        {
            MempoolTransaction transaction = CreateBlobTx(TestItem.PrivateKeyA);
            using PersistentBlobTxDistinctSortedPool blobPool = CreateFailingBlobPool(
                transaction,
                out FailingAtomicBlobTxStorage storage,
                out IAccountStateProvider accounts);
            Assert.That(
                () => blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions),
                Throws.TypeOf<InvalidOperationException>());
            transaction.Timestamp += UInt256.One;
            storage.ReplaceFailuresAfterWriteRemaining = 1;
            Assert.That(
                () => blobPool.TryInsert(transaction.Hash, ForBlobPool(transaction), out _),
                Throws.TypeOf<InvalidOperationException>());
            Assert.That(storage.TryGet(transaction.Hash, transaction.SenderAddress!, transaction.Timestamp, out _), Is.True);

            Assert.That(() => blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions), Throws.Nothing);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(storage.DeleteBatchSizes, Is.EqualTo(new[] { 1, 2 }));
                Assert.That(storage.TryGet(transaction.Hash, transaction.SenderAddress!, transaction.Timestamp, out _), Is.False);
                Assert.That(storage.GetAll(), Is.Empty);
            }
        }

        private PersistentBlobTxDistinctSortedPool CreateFailingBlobPool(
            MempoolTransaction transaction,
            out FailingAtomicBlobTxStorage storage,
            out IAccountStateProvider accounts,
            ISpecProvider? specProvider = null)
        {
            storage = new FailingAtomicBlobTxStorage();
            storage.Add(transaction);
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 2
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(specProvider ?? _specProvider, _blockTree).GetDefaultComparer();
            accounts = Substitute.For<IAccountStateProvider>();
            return new PersistentBlobTxDistinctSortedPool(
                storage,
                txPoolConfig,
                comparer,
                LimboLogs.Instance,
                new ManualTimeProvider());
        }

        [Test]
        public void should_load_full_sidecar_from_db_when_getting_blob_tx_after_cache_eviction()
        {
            (CountingBlobTxStorage blobTxStorage, PersistentBlobTxDistinctSortedPool blobPool, MempoolTransaction target) =
                CreatePersistentBlobPoolWithEvictedCacheEntry();
            using (blobPool)
            {
#pragma warning disable NUnit2045 // The transaction lookup must succeed before its wrapper is accessed.
                Assert.That(blobPool.TryGetMempoolTransaction(target.Hash, out MempoolTransaction? fullTx), Is.True);
#pragma warning restore NUnit2045
                Assert.That(blobTxStorage.TryGetCount, Is.EqualTo(1));
                Assert.That(fullTx!.NetworkWrapper, Is.Not.Null);
            }
        }

        [Test]
        public async Task Disposing_tx_pool_waits_for_blob_warm_up_to_finish()
        {
            using BlockingReadBlobTxStorage storage = new();
            TxPoolConfig config = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 2,
                PersistentBlobStorageSize = 4
            };
            _txPool = CreatePool(config, GetOsakaSpecProvider(), txStorage: storage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressC, UInt256.MaxValue);

            foreach (PrivateKey sender in new[] { TestItem.PrivateKeyA, TestItem.PrivateKeyB, TestItem.PrivateKeyC })
            {
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state fail-fast.
                Assert.That(_txPool.SubmitTx(CreateBlobTx(sender, releaseSpec: Osaka.Instance), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            }

            storage.BlockNextRead();
            await AddEmptyBlock();
            Assert.That(storage.WaitForBlockedRead(TimeSpan.FromSeconds(5)), Is.True);

            Task disposal = _txPool.DisposeAsync().AsTask();
            try
            {
                await Task.Yield();
                Assert.That(disposal.IsCompleted, Is.False);
            }
            finally
            {
                storage.ReleaseBlockedRead();
                await disposal;
            }
        }

        [Test]
        public void should_avoid_repeated_full_sidecar_reads_when_getting_blob_tx_without_blobs([Values] bool legacyRecord)
        {
            (CountingBlobTxStorage blobTxStorage, PersistentBlobTxDistinctSortedPool blobPool, MempoolTransaction target) =
                CreatePersistentBlobPoolWithEvictedCacheEntry();
            using (blobPool)
            {
                if (legacyRecord)
                {
                    blobTxStorage.RemoveWithoutBlobs(target.Hash);
                }

#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
                Assert.That(blobPool.TryGetValueWithoutBlobs(target.Hash, out MempoolTransaction? metadataTx), Is.True);
#pragma warning restore NUnit2045
                Assert.That(blobTxStorage.TryGetCount, Is.EqualTo(legacyRecord ? 1 : 0));
                Assert.That(blobTxStorage.ContainsWithoutBlobs(target.Hash), Is.True);

                blobTxStorage.ResetTryGetCount();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(blobPool.TryGetValueWithoutBlobs(target.Hash, out _), Is.True);
                    Assert.That(blobTxStorage.TryGetCount, Is.EqualTo(0));
                }

                ShardBlobNetworkWrapper originalWrapper = target.NetworkWrapper!;
                ShardBlobNetworkWrapper metadataWrapper = metadataTx!.NetworkWrapper!;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(metadataTx.Hash, Is.EqualTo(target.Hash));
                    Assert.That(metadataTx.Nonce, Is.EqualTo(target.Nonce));
                    Assert.That(metadataTx.SenderAddress, Is.EqualTo(target.SenderAddress));
                    Assert.That(metadataTx.Signature, Is.Not.Null);
                    Assert.That(metadataWrapper.Blobs, Is.Empty);
                    Assert.That(metadataWrapper.Commitments, Is.EqualTo(originalWrapper.Commitments));
                    Assert.That(metadataWrapper.Proofs, Is.EqualTo(originalWrapper.Proofs));
                    Assert.That(metadataWrapper.Version, Is.EqualTo(originalWrapper.Version));
                }
            }
        }

        [Test]
        public void should_cache_sidecar_free_fallback_for_storage_without_metadata_capability()
        {
            (CountingBlobTxStorage blobTxStorage, PersistentBlobTxDistinctSortedPool blobPool, MempoolTransaction target) =
                CreatePersistentBlobPoolWithEvictedCacheEntry(supportsMetadata: false);
            using (blobPool)
            {
                blobTxStorage.RemoveWithoutBlobs(target.Hash);

                Assert.That(blobPool.TryGetValueWithoutBlobs(target.Hash, out _), Is.True);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(blobPool.TryGetValueWithoutBlobs(target.Hash, out _), Is.True);
                    Assert.That(blobTxStorage.TryGetCount, Is.EqualTo(1));
                }
            }
        }

        [Test]
        public void should_not_throw_when_asking_for_non_existing_tx()
        {
            TxPoolConfig txPoolConfig = new() { Size = 10 };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(TestItem.KeccakA, out MempoolTransaction? blobTxReturned), Is.False);
                Assert.That(blobTxReturned, Is.Null);

                Assert.That(blobTxStorage.TryGet(TestItem.KeccakA, TestItem.AddressA, UInt256.One, out MempoolTransaction? blobTxFromDb), Is.False);
                Assert.That(blobTxFromDb, Is.Null);
            }
        }

        [TestCase(1, null, true)]
        [TestCase(999_999_999, null, true)]
        [TestCase(1_000_000_000, null, true)]
        [TestCase(1_000_000_001, null, true)]
        [TestCase(1, 0ul, true)]
        [TestCase(1_000_000_000, 0ul, true)]
        [TestCase(1, 10ul, false)]
        [TestCase(1, 10ul, false, TxHandlingOptions.PersistentBroadcast)]
        public void should_allow_to_add_blob_tx_with_MaxPriorityFeePerGas_lower_than_1GWei(int maxPriorityFeePerGas, ulong? configuredMinPriorityFee, bool expectedResult, TxHandlingOptions options = TxHandlingOptions.None)
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory, Size = 10 };

            if (configuredMinPriorityFee is not null)
            {
                txPoolConfig.MinBlobTxPriorityFee = configuredMinPriorityFee.Value;
            }

            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas((UInt256)maxPriorityFeePerGas)
                .WithMaxPriorityFeePerGas((UInt256)maxPriorityFeePerGas)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            AcceptTxResult result = _txPool.SubmitTx(tx, options);
            Assert.That(result, Is.EqualTo(expectedResult ? AcceptTxResult.Accepted : AcceptTxResult.FeeTooLow));
            if (!expectedResult)
            {
                string expected = options == TxHandlingOptions.None
                    ? AcceptTxResult.FeeTooLow.ToString()
                    : $"{AcceptTxResult.FeeTooLow}, MaxPriorityFeePerGas for blob transaction needs to be at least {configuredMinPriorityFee}, is {maxPriorityFeePerGas}.";
                Assert.That(result.ToString(), Is.EqualTo(expected));
            }
        }

        [Test]
        public void should_not_allow_to_add_blob_tx_with_MaxFeePerBlobGas_lower_than_CurrentFeePerBlobGas([Values(true, false)] bool isMaxFeePerBlobGasHighEnough, [Values(true, false)] bool isRequirementEnabled)
        {
            ISpecProvider specProvider = GetCancunSpecProvider();
            ChainHeadInfoProvider chainHeadInfoProvider = new(new ChainHeadSpecProvider(specProvider, _blockTree), _blockTree, _stateProvider, _blockProcessing);

            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.InMemory,
                Size = 10,
                CurrentBlobBaseFeeRequired = isRequirementEnabled
            };

            UInt256 currentFeePerBlobGas = 100;
            chainHeadInfoProvider.CurrentFeePerBlobGas = currentFeePerBlobGas;

            _txPool = CreatePool(config: txPoolConfig,
                specProvider: specProvider,
                chainHeadInfoProvider: chainHeadInfoProvider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerBlobGas(isMaxFeePerBlobGasHighEnough ? currentFeePerBlobGas : currentFeePerBlobGas - 1)
                .WithMaxFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None),
                Is.EqualTo(isRequirementEnabled && !isMaxFeePerBlobGasHighEnough
                    ? AcceptTxResult.FeeTooLow
                    : AcceptTxResult.Accepted));
        }

        [Test]
        public void should_allow_nonce_gap_only_for_non_blob_tx_when_pool_has_capacity([Values(true, false)] bool isBlob)
        {
            _txPool = CreatePool(new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory, Size = 128 }, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction firstTx = Build.A.Transaction
                .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
                .WithShardBlobTxTypeAndFieldsIfBlobTx()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            MempoolTransaction nonceGapTx = Build.A.Transaction
                .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
                .WithShardBlobTxTypeAndFieldsIfBlobTx()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(2)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(firstTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(
                _txPool.SubmitTx(nonceGapTx, TxHandlingOptions.None),
                Is.EqualTo(isBlob ? AcceptTxResult.NonceGap : AcceptTxResult.Accepted));
        }

        [Test]
        public void should_not_allow_to_have_pending_transactions_of_both_blob_type_and_other([Values(true, false)] bool firstIsBlob, [Values(true, false)] bool secondIsBlob)
        {
            MempoolTransaction GetTx(bool isBlob, ulong nonce) => Build.A.Transaction
                    .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
                    .WithShardBlobTxTypeAndFieldsIfBlobTx()
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .WithNonce(nonce)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            _txPool = CreatePool(new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory, Size = 128 }, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction firstTx = GetTx(firstIsBlob, 0UL);
            MempoolTransaction secondTx = GetTx(secondIsBlob, 1UL);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(firstTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(secondTx, TxHandlingOptions.None), Is.EqualTo(firstIsBlob ^ secondIsBlob ? AcceptTxResult.PendingTxsOfConflictingType : AcceptTxResult.Accepted));
        }

        [Test]
        public void should_remove_replaced_blob_tx_from_persistent_storage_and_cache()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                Size = 10
            };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction oldTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithNonce(0)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            MempoolTransaction newTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithNonce(0)
                .WithMaxFeePerGas(oldTx.MaxFeePerGas * 2)
                .WithMaxPriorityFeePerGas(oldTx.MaxPriorityFeePerGas * 2)
                .WithMaxFeePerBlobGas(oldTx.MaxFeePerBlobGas * 2)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;


#pragma warning disable NUnit2045 // The existing transaction state is verified before submitting its replacement.
            Assert.That(_txPool.SubmitTx(oldTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
            Assert.That(_txPool.TryGetPendingTransaction(oldTx.Hash!, out MempoolTransaction? blobTxReturned), Is.True);
            Assert.That(blobTxReturned, Is.EqualTo(oldTx).UsingMempoolTransactionComparer());
            Assert.That(blobTxStorage.TryGet(oldTx.Hash, oldTx.Transaction.SenderAddress!, oldTx.Timestamp, out MempoolTransaction? blobTxFromDb), Is.True);
            Assert.That(blobTxFromDb, Is.EqualTo(oldTx).UsingMempoolTransactionComparer());

            Assert.That(_txPool.SubmitTx(newTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
            Assert.That(_txPool.TryGetPendingTransaction(newTx.Hash!, out blobTxReturned), Is.True);
            Assert.That(blobTxReturned, Is.EqualTo(newTx).UsingMempoolTransactionComparer());
            Assert.That(blobTxStorage.TryGet(oldTx.Hash, oldTx.SenderAddress!, oldTx.Timestamp, out blobTxFromDb), Is.False);
            Assert.That(blobTxStorage.TryGet(newTx.Hash, newTx.SenderAddress!, newTx.Timestamp, out blobTxFromDb), Is.True);
            Assert.That(blobTxFromDb, Is.EqualTo(newTx).UsingMempoolTransactionComparer());
        }

        [Test]
        public void should_keep_in_memory_only_light_blob_tx_equivalent_if_persistent_storage_enabled([Values(true, false)] bool isPersistentStorage)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                Size = 10
            };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithNonce(0)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithMaxFeePerBlobGas(UInt256.One)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));

            _txPool.TryGetBlobTxSortingEquivalent(tx.Hash!, out MempoolTransaction? returned);
            Assert.That(returned!.Transaction, Is.EqualTo(PooledLightTransaction(tx, isPersistentStorage)).UsingTransactionComparer());
        }

        /// <summary>The light record the blob pool keeps for <paramref name="tx"/>: the in-memory pool shares its recipient and calldata.</summary>
        private static LightTransaction PooledLightTransaction(MempoolTransaction tx, bool isPersistentStorage)
        {
            LightTransaction lightTx = new(tx);
            if (!isPersistentStorage)
            {
                lightTx.To = tx.To;
                lightTx.Data = tx.Transaction.Data;
            }

            return lightTx;
        }

        [Test]
        public void should_dump_GasBottleneck_of_blob_tx_to_zero_if_MaxFeePerBlobGas_is_lower_than_current([Values(true, false)] bool isBlob, [Values(true, false)] bool isPersistentStorage)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                Size = 10,
                CurrentBlobBaseFeeRequired = false
            };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _headInfo.CurrentFeePerBlobGas = UInt256.MaxValue;

            MempoolTransaction tx = Build.A.Transaction
                .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
                .WithShardBlobTxTypeAndFieldsIfBlobTx()
                .WithNonce(0)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithMaxFeePerBlobGas(isBlob ? UInt256.One : null)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(isBlob ? 1 : 0));
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(isBlob ? 0 : 1));
            if (isBlob)
            {
                _txPool.TryGetBlobTxSortingEquivalent(tx.Hash!, out MempoolTransaction? returned);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(returned!.GasBottleneck, Is.EqualTo(UInt256.Zero));
                    Assert.That(returned.Transaction, Is.EqualTo(PooledLightTransaction(tx, isPersistentStorage)).UsingTransactionComparer());
                }
                Assert.That(returned.Transaction, Is.InstanceOf<LightTransaction>());
            }
            else
            {
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
                Assert.That(_txPool.TryGetPendingTransaction(tx.Hash!, out MempoolTransaction? eip1559Tx), Is.True);
#pragma warning restore NUnit2045
                Assert.That(eip1559Tx, Is.EqualTo(tx).UsingMempoolTransactionComparer());
                Assert.That(eip1559Tx!.GasBottleneck, Is.EqualTo(1.GWei));
            }
        }

        [Test]
        public void should_not_allow_to_replace_blob_tx_by_tx_with_less_blobs([Values(1, 2, 3, 4, 5, 6)] int blobsInFirstTx, [Values(1, 2, 3, 4, 5, 6)] int blobsInSecondTx)
        {
            bool shouldReplace = blobsInFirstTx <= blobsInSecondTx;

            _txPool = CreatePool(new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory, Size = 128 }, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction firstTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(blobsInFirstTx)
                .WithNonce(0)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            MempoolTransaction secondTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(blobsInSecondTx)
                .WithNonce(0)
                .WithMaxFeePerGas(firstTx.MaxFeePerGas * 2)
                .WithMaxPriorityFeePerGas(firstTx.MaxPriorityFeePerGas * 2)
                .WithMaxFeePerBlobGas(firstTx.MaxFeePerBlobGas * 2)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(firstTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));

            Assert.That(_txPool.SubmitTx(secondTx, TxHandlingOptions.None), Is.EqualTo(shouldReplace ? AcceptTxResult.Accepted : AcceptTxResult.ReplacementNotAllowed));
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
            Assert.That(_txPool.TryGetPendingTransaction(firstTx.Hash!, out MempoolTransaction? returnedFirstTx), Is.EqualTo(!shouldReplace));
            Assert.That(_txPool.TryGetPendingTransaction(secondTx.Hash!, out MempoolTransaction? returnedSecondTx), Is.EqualTo(shouldReplace));
            if (shouldReplace)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(returnedFirstTx, Is.Null);
                    Assert.That(returnedSecondTx, Is.EqualTo(secondTx).UsingMempoolTransactionComparer());
                }
            }
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(returnedFirstTx, Is.EqualTo(firstTx).UsingMempoolTransactionComparer());
                    Assert.That(returnedSecondTx, Is.Null);
                }
            }
        }

        [Test]
        public void should_reject_underpriced_sparse_blob_replacement_before_sampling([Values] bool bumpsFee)
        {
            _txPool = CreatePool(new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory, Size = 128 }, GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction BlobTx(UInt256 fee, UInt256 value) => Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithNonce(0)
                .WithMaxFeePerGas(fee)
                .WithMaxPriorityFeePerGas(fee)
                .WithMaxFeePerBlobGas(fee)
                .WithValue(value)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            Assert.That(_txPool.SubmitTx(BlobTx(1.GWei, 1), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            MempoolTransaction replacement = BlobTx(bumpsFee ? 2.GWei : 1.GWei, 2);
            replacement = replacement with
            {
                NetworkWrapper = replacement.NetworkWrapper! with
                {
                    Blobs = [],
                    CellMask = BlobCellMask.Empty,
                    Cells = null,
                }
            };

            Assert.That(_txPool.ValidateTxForBlobSampling(replacement), Is.EqualTo(bumpsFee ? AcceptTxResult.Accepted : AcceptTxResult.ReplacementNotAllowed));
        }

        [Test]
        public void should_allow_to_replace_blob_tx_by_the_one_with_network_wrapper_in_higher_version([Values] bool persistentStorage)
        {
            // start with Cancun
            OverridableReleaseSpec releaseSpec = new(Cancun.Instance);
            IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
            specProvider.GetCurrentHeadSpec().Returns(releaseSpec);

            ChainHeadInfoProvider chainHeadInfoProvider = new(specProvider, _blockTree, _stateProvider, _blockProcessing);
            _txPool = CreatePool(new TxPoolConfig() { BlobsSupport = persistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory, Size = 128 },
                specProvider: specProvider, chainHeadInfoProvider: chainHeadInfoProvider);

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction firstTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: new ReleaseSpec() { IsEip7594Enabled = false })
                .WithNonce(0)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            MempoolTransaction secondTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithNonce(0)
                .WithMaxFeePerGas(2.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(firstTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));

            // switch to Osaka
            releaseSpec = new OverridableReleaseSpec(Osaka.Instance);
            specProvider.GetCurrentHeadSpec().Returns(releaseSpec);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(secondTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.TryGetPendingTransaction(firstTx.Hash!, out MempoolTransaction? returnedFirstTx), Is.False);
                Assert.That(_txPool.TryGetPendingTransaction(secondTx.Hash!, out MempoolTransaction? returnedSecondTx), Is.True);
                Assert.That(returnedFirstTx, Is.Null);
                Assert.That(returnedSecondTx, Is.EqualTo(secondTx).UsingMempoolTransactionComparer());
            }
        }

        [Test]
        public void should_discard_tx_when_data_gas_cost_cause_overflow([Values(false, true)] bool supportsBlobs)
        {
            _txPool = CreatePool(new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory }, GetCancunSpecProvider());

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            UInt256.MaxValue.Divide(GasCostOf.Transaction * 2, out UInt256 halfOfMaxGasPriceWithoutOverflow);

            MempoolTransaction firstTransaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerBlobGas(UInt256.Zero)
                .WithNonce(0)
                .WithMaxFeePerGas(halfOfMaxGasPriceWithoutOverflow)
                .WithMaxPriorityFeePerGas(halfOfMaxGasPriceWithoutOverflow)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            Assert.That(_txPool.SubmitTx(firstTransaction, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            MempoolTransaction transactionWithPotentialOverflow = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerBlobGas(supportsBlobs
                    ? UInt256.One
                    : UInt256.Zero)
                .WithNonce(1)
                .WithMaxFeePerGas(halfOfMaxGasPriceWithoutOverflow)
                .WithMaxPriorityFeePerGas(halfOfMaxGasPriceWithoutOverflow)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            Assert.That(_txPool.SubmitTx(transactionWithPotentialOverflow, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(supportsBlobs ? AcceptTxResult.Int256Overflow : AcceptTxResult.Accepted));
        }

        [Test]
        public async Task should_allow_to_have_pending_transaction_of_other_type_if_conflicting_one_was_included([Values(true, false)] bool firstIsBlob, [Values(true, false)] bool secondIsBlob)
        {
            MempoolTransaction GetTx(bool isBlob, ulong nonce) => Build.A.Transaction
                    .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
                    .WithShardBlobTxTypeAndFieldsIfBlobTx()
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .WithNonce(nonce)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            _txPool = CreatePool(new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory, Size = 128 }, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction firstTx = GetTx(firstIsBlob, 0UL);
            MempoolTransaction secondTx = GetTx(secondIsBlob, 1UL);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(firstTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(firstIsBlob ? 0 : 1));
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(firstIsBlob ? 1 : 0));
            _stateProvider.IncrementNonce(TestItem.AddressA);
            Block block = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0));
            Assert.That(_txPool.SubmitTx(secondTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(secondIsBlob ? 0 : 1));
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(secondIsBlob ? 1 : 0));
        }

        [TestCase(0, 97)]
        [TestCase(1, 131320)]
        [TestCase(2, 262530)]
        [TestCase(3, 393737)]
        [TestCase(4, 524944)]
        [TestCase(5, 656152)]
        [TestCase(6, 787361)]
        public void should_calculate_size_of_blob_tx_correctly(int numberOfBlobs, int expectedLength)
        {
            MempoolTransaction blobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(numberOfBlobs)
                .SignedAndResolved()
                .MempoolTestObject;
            Assert.That(blobTx.GetLength(), Is.EqualTo(expectedLength));
        }

        [Test]
        public void RecoverAddress_should_work_correctly()
        {
            MempoolTransaction tx = CreateBlobTx(TestItem.PrivateKeyA);
            Assert.That(_ethereumEcdsa.RecoverAddress(tx.Transaction), Is.EqualTo(tx.Transaction.SenderAddress));
        }

        [Test]
        public async Task should_add_processed_txs_to_db()
        {
            const ulong blockNumber = 358;

            BlobTxStorage blobTxStorage = new();
            ITxPoolConfig txPoolConfig = new TxPoolConfig()
            {
                Size = 128,
                BlobsSupport = BlobsSupportMode.StorageWithReorgs
            };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            MempoolTransaction[] txs = { CreateBlobTx(TestItem.PrivateKeyA), CreateBlobTx(TestItem.PrivateKeyB) };

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(txs[0], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(txs[1], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(txs.Length));
            _stateProvider.IncrementNonce(TestItem.AddressA);
            _stateProvider.IncrementNonce(TestItem.AddressB);

            Block block = Build.A.Block.WithNumber(blockNumber).WithTransactions(Canonical(txs)).TestObject;

            await RaiseBlockAddedToMainAndWaitForNewHead(block);

#pragma warning disable NUnit2045 // The stored transaction array must exist before its length is read.
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0));

            Assert.That(blobTxStorage.TryGetBlobTransactionsFromBlock(blockNumber, out MempoolTransaction[]? returnedTxs), Is.True);
            Assert.That(returnedTxs!.Length, Is.EqualTo(txs.Length));
            Assert.That(returnedTxs, Is.EquivalentTo(txs).UsingMempoolTransactionComparer(nameof(Transaction.SenderAddress)));

            blobTxStorage.DeleteBlobTransactionsFromBlock(blockNumber);
            Assert.That(blobTxStorage.TryGetBlobTransactionsFromBlock(blockNumber, out returnedTxs), Is.False);
        }

        private const ulong IncludedBlobInclusionBlock = 358;

        private MempoolTransaction[] SubmitBlobTxsToNewPool(
            BlobsSupportMode blobsSupport,
            IReleaseSpec spec,
            IBlobTxStorage txStorage,
            PrivateKey[] senders,
            int blobCount = 1,
            IStateHeaderProvider? stateHeaderProvider = null,
            int blobCacheSize = 256)
        {
            _txPool = CreatePool(
                new TxPoolConfig { Size = 128, BlobsSupport = blobsSupport, BlobCacheSize = blobCacheSize },
                new TestSpecProvider(spec),
                txStorage: txStorage,
                stateHeaderProvider: stateHeaderProvider);

            MempoolTransaction[] txs = new MempoolTransaction[senders.Length];
            for (int i = 0; i < senders.Length; i++)
            {
                EnsureSenderBalance(senders[i].Address, UInt256.MaxValue);
                txs[i] = CreateBlobTxWithDistinctBlobs(senders[i], spec, blobCount, firstBlobByte: (byte)(1 + i * blobCount));
                Assert.That(_txPool.SubmitTx(txs[i], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            return txs;
        }

        /// <remarks>Blob <c>i</c> starts with byte <c>firstBlobByte + i</c>, so txs built from far enough apart first bytes share no blob.</remarks>
        private MempoolTransaction CreateBlobTxWithDistinctBlobs(PrivateKey sender, IReleaseSpec spec, int blobCount, byte firstBlobByte)
        {
            ShardBlobNetworkWrapper? wrapper = null;
            Transaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(blobCount: blobCount, isMempoolTx: false)
                .With(tx =>
                {
                    if (!KzgPolynomialCommitments.IsInitialized)
                    {
                        KzgPolynomialCommitments.InitializeAsync().Wait();
                    }

                    byte[][] blobs = new byte[blobCount][];
                    for (int i = 0; i < blobCount; i++)
                    {
                        blobs[i] = new byte[Ckzg.BytesPerBlob];
                        blobs[i][0] = (byte)(firstBlobByte + i);
                    }

                    IBlobProofsManager proofsManager = IBlobProofsManager.For(spec.BlobProofVersion);
                    wrapper = proofsManager.AllocateWrapper(blobs);
                    proofsManager.ComputeProofsAndCommitments(wrapper);
                    tx.BlobVersionedHashes = proofsManager.ComputeHashes(wrapper);
                })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, sender).TestObject;
            return new MempoolTransaction(transaction, wrapper);
        }

        /// <summary>The Engine API lookups of blobs, each served by its own <see cref="ITxPool"/> member.</summary>
        public enum BlobLookup
        {
            GetBlobsV1,
            GetBlobsV2,
            GetBlobsV4,
        }

        private static readonly BlobCellMask IncludedBlobRequestedCells = BlobCellMask.FromIndices([0, 5, 127]);

        /// <summary>The spec whose proof form <paramref name="lookup"/> serves: blob proofs for getBlobsV1, cell proofs otherwise.</summary>
        private static IReleaseSpec IncludedBlobSpec(BlobLookup lookup) => lookup == BlobLookup.GetBlobsV1 ? Cancun.Instance : Osaka.Instance;

        private static IReleaseSpec OtherProofFormSpec(BlobLookup lookup) => lookup == BlobLookup.GetBlobsV1 ? Osaka.Instance : Cancun.Instance;

        /// <summary>Looks up every blob of <paramref name="tx"/> as <paramref name="lookup"/> does, asserting that
        /// everything served is the transaction's own.</summary>
        /// <returns>The number of blobs served.</returns>
        private int LookUpBlobs(MempoolTransaction tx, BlobLookup lookup)
        {
            ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
            byte[][] hashes = new byte[tx.BlobVersionedHashes!.Length][];
            for (int i = 0; i < hashes.Length; i++)
            {
                hashes[i] = tx.BlobVersionedHashes[i]!;
            }

            return lookup switch
            {
                BlobLookup.GetBlobsV1 => LookUpBlobsAndProofs(hashes, wrapper),
                BlobLookup.GetBlobsV2 => LookUpBlobsAndCellProofs(hashes, wrapper),
                _ => LookUpBlobCellsAndProofs(hashes, wrapper),
            };
        }

        private int LookUpBlobsAndProofs(byte[][] hashes, ShardBlobNetworkWrapper wrapper)
        {
            int served = 0;
            for (int i = 0; i < hashes.Length; i++)
            {
                if (_txPool!.TryGetBlobAndProofV0(hashes[i], out byte[]? blob, out byte[]? proof))
                {
                    served++;
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(blob, Is.EqualTo(wrapper.Blobs[i]), $"blob {i}");
                        Assert.That(proof, Is.EqualTo(wrapper.Proofs.AsSpan(i * Ckzg.BytesPerProof, Ckzg.BytesPerProof).ToArray()), $"blob proof {i}");
                    }
                }
            }

            return served;
        }

        private int LookUpBlobsAndCellProofs(byte[][] hashes, ShardBlobNetworkWrapper wrapper)
        {
            byte[]?[] blobs = new byte[hashes.Length][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[hashes.Length];
            int served = _txPool!.TryGetBlobsAndProofsV1(hashes, blobs, proofs);
            for (int i = 0; i < hashes.Length; i++)
            {
                if (blobs[i] is not null)
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(blobs[i], Is.EqualTo(wrapper.Blobs[i]), $"blob {i}");
                        Assert.That(proofs[i].ToArray(), Is.EqualTo(wrapper.Proofs.AsSpan(i * Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof, Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof).ToArray()), $"cell proofs {i}");
                    }
                }
            }

            return served;
        }

        private int LookUpBlobCellsAndProofs(byte[][] hashes, ShardBlobNetworkWrapper wrapper)
        {
            BlobCellMask requestedMask = IncludedBlobRequestedCells;
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, requestedMask, out byte[][] expectedCells), Is.True, "precondition: the tx's own cells");
            BlobCellMask[] availableMasks = new BlobCellMask[hashes.Length];
            byte[][][] cells = new byte[hashes.Length][][];
            byte[][][] proofs = new byte[hashes.Length][][];
            int served = _txPool!.TryGetBlobCellsAndProofsV1(hashes, requestedMask, availableMasks, cells, proofs);
            for (int i = 0; i < hashes.Length; i++)
            {
                if (cells[i] is not null)
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(availableMasks[i], Is.EqualTo(requestedMask), $"cell mask {i}");
                        Assert.That(cells[i], Is.EqualTo(expectedCells.AsSpan(i * requestedMask.Count, requestedMask.Count).ToArray()), $"cells {i}");
                        Assert.That(proofs[i], Is.EqualTo(BlobCellsHelper.SelectProofs(wrapper, i, requestedMask)), $"cell proofs {i}");
                    }
                }
            }

            return served;
        }

        private static IEnumerable<TestCaseData> IncludedBlobServingCases()
        {
            foreach (BlobLookup lookup in Enum.GetValues<BlobLookup>())
            {
                string proofs = lookup.ToString();
                yield return new TestCaseData(BlobsSupportMode.StorageWithReorgs, lookup, 0UL, 0UL, true).SetDescription($"{proofs}, included in the head");
                yield return new TestCaseData(BlobsSupportMode.StorageWithReorgs, lookup, 1UL, IncludedBlobInclusionBlock - 1, true).SetDescription($"{proofs}, not finalized yet");
                yield return new TestCaseData(BlobsSupportMode.StorageWithReorgs, lookup, 1UL, IncludedBlobInclusionBlock, false).SetDescription($"{proofs}, finalized");
                yield return new TestCaseData(BlobsSupportMode.StorageWithReorgs, lookup, TxPool.IncludedBlobMaxBlockDistance, 0UL, true).SetDescription($"{proofs}, at the maximum block distance");
                yield return new TestCaseData(BlobsSupportMode.StorageWithReorgs, lookup, TxPool.IncludedBlobMaxBlockDistance + 1, 0UL, false).SetDescription($"{proofs}, beyond the maximum block distance");
                yield return new TestCaseData(BlobsSupportMode.InMemory, lookup, 0UL, 0UL, false).SetDescription($"{proofs}, in memory without reorg support");
                yield return new TestCaseData(BlobsSupportMode.Storage, lookup, 0UL, 0UL, false).SetDescription($"{proofs}, in storage without reorg support");
            }
        }

        [TestCaseSource(nameof(IncludedBlobServingCases))]
        public async Task should_serve_included_blobs_with_reorg_support_until_finalized_or_beyond_the_maximum_block_distance(
            BlobsSupportMode blobsSupport, BlobLookup lookup, ulong nextHeadDistance, ulong finalizedAtNextHead, bool expectedServed)
        {
            ulong finalizedBlockNumber = 0;
            IStateHeaderProvider stateHeaderProvider = Substitute.For<IStateHeaderProvider>();
            stateHeaderProvider.FinalizedBlockNumber.Returns(_ => finalizedBlockNumber);
            MempoolTransaction tx = SubmitBlobTxsToNewPool(blobsSupport, IncludedBlobSpec(lookup), new BlobTxStorage(),
                [TestItem.PrivateKeyA], blobCount: 2, stateHeaderProvider: stateHeaderProvider)[0];
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));
            if (nextHeadDistance > 0)
            {
                finalizedBlockNumber = finalizedAtNextHead;
                await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock + nextHeadDistance));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool!.GetPendingBlobTransactionsCount(), Is.Zero, "precondition: the tx left the blob pool");
                Assert.That(_txPool.IncludedBlobLocations?.TryGetLocation(tx.BlobVersionedHashes![0], out _) is true, Is.EqualTo(expectedServed), "located");
                Assert.That(LookUpBlobs(tx, lookup), Is.EqualTo(expectedServed ? 2 : 0), "served");
            }
        }

        [Test]
        public async Task should_keep_serving_the_blobs_of_a_block_the_head_is_rewound_to([Values] BlobLookup lookup)
        {
            BlobTxStorage storage = new();
            MempoolTransaction tx = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, IncludedBlobSpec(lookup), storage, [TestItem.PrivateKeyA], blobCount: 2)[0];
            Block inclusionBlock = IncludedBlobBlock(IncludedBlobInclusionBlock, tx);
            Block child = IncludedBlobBlock(IncludedBlobInclusionBlock + 1);
            await RaiseCanonicalHeadAndWait(inclusionBlock);
            await RaiseCanonicalHeadAndWait(child);
            Assert.That(_txPool!.GetPendingBlobTransactionsCount(), Is.Zero, "precondition: the tx left the blob pool");

            _blockTree.RaiseBlockRemovedFromMain(child);
            await RaiseCanonicalHeadAndWait(inclusionBlock);

            Assert.That(LookUpBlobs(tx, lookup), Is.EqualTo(2));
        }

        [Test]
        public async Task should_keep_serving_a_blob_that_both_same_height_siblings_include([Values] BlobLookup lookup)
        {
            MempoolTransaction tx = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, IncludedBlobSpec(lookup), new BlobTxStorage(), [TestItem.PrivateKeyA], blobCount: 2)[0];
            Block blockA = Build.A.Block.WithNumber(IncludedBlobInclusionBlock).WithExtraData([0xA]).WithTransactions(tx.Transaction).TestObject;
            Block blockB = Build.A.Block.WithNumber(IncludedBlobInclusionBlock).WithExtraData([0xB]).WithTransactions(tx.Transaction).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockA);
            // Both siblings' states include the tx, so its re-add on the reorg is rejected by nonce.
            _stateProvider.IncrementNonce(TestItem.AddressA);

            await RaiseBlockAddedToMainAndWaitForNewHead(blockB, blockA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool!.GetPendingBlobTransactionsCount(), Is.Zero, "precondition: the re-add was rejected");
                Assert.That(LookUpBlobs(tx, lookup), Is.EqualTo(2));
            }
        }

        [TestCase(BlobsSupportMode.InMemory, 0)]
        [TestCase(BlobsSupportMode.Storage, 0)]
        [TestCase(BlobsSupportMode.StorageWithReorgs, 1)]
        public async Task should_serve_blobs_of_included_tx_while_it_is_being_removed_from_the_pool_only_with_reorg_support(
            BlobsSupportMode blobsSupport, int expectedFound)
        {
            MempoolTransaction tx = SubmitBlobTxsToNewPool(blobsSupport, Osaka.Instance, new BlobTxStorage(), [TestItem.PrivateKeyA])[0];
            int foundDuringRemoval = -1;
            _txPool!.RemovedPending += (_, args) =>
            {
                if (args.Transaction.Hash == tx.Hash)
                {
                    foundDuringRemoval = _txPool.TryGetBlobsAndProofsV1([tx.BlobVersionedHashes![0]!], new byte[]?[1], new ReadOnlyMemory<byte>[1]);
                }
            };

            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));

            Assert.That(foundDuringRemoval, Is.EqualTo(expectedFound), "with reorg support, the blob must be served from the moment the tx leaves the pool");
        }

        [Test]
        public async Task should_not_serve_blobs_of_included_tx_to_peer_cell_lookups()
        {
            MempoolTransaction tx = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, Osaka.Instance, new BlobTxStorage(), [TestItem.PrivateKeyA])[0];
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool!.TryGetBlobsAndProofsV1([tx.BlobVersionedHashes![0]!], new byte[]?[1], new ReadOnlyMemory<byte>[1]), Is.EqualTo(1), "precondition: the Engine lookup serves it");
                Assert.That(_txPool.TryGetBlobCells(tx.Hash!, BlobCellMask.FromIndices([3]), out _, out _), Is.False);
                Assert.That(_txPool.TryGetPendingBlobCellMask(tx.Hash!, out _), Is.False);
                Assert.That(_txPool.TryGetPendingBlobCellMetadata(tx.Hash!, out _, out _, out _), Is.False);
            }
        }

        public enum ProcessedRowChange
        {
            OverwrittenByAnotherTx,
            InTheOtherProofForm,
            WithoutFullBlobs,
            LabelledWithTheOtherProofVersion,
            DeletedByCleanup,
            LeftStaleByAnEmptyReprocessing,
        }

        [Test]
        public async Task should_not_serve_an_included_blob_whose_processed_row_no_longer_holds_it(
            [Values] ProcessedRowChange change, [Values] BlobLookup lookup)
        {
            BlobTxStorage storage = new();
            MempoolTransaction tx = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, IncludedBlobSpec(lookup), storage, [TestItem.PrivateKeyA])[0];
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));
            Assert.That(LookUpBlobs(tx, lookup), Is.EqualTo(1), "precondition: served before the row changes");

            await ChangeProcessedRow(storage, tx, change, lookup);

            Assert.That(LookUpBlobs(tx, lookup), Is.Zero);
        }

        private async Task ChangeProcessedRow(BlobTxStorage storage, MempoolTransaction tx, ProcessedRowChange change, BlobLookup lookup)
        {
            switch (change)
            {
                case ProcessedRowChange.OverwrittenByAnotherTx:
                    OverwriteProcessedRow(storage, CreateBlobTxWithDistinctBlobs(TestItem.PrivateKeyB, IncludedBlobSpec(lookup), blobCount: 1, firstBlobByte: 100));
                    break;
                case ProcessedRowChange.InTheOtherProofForm:
                    // The versioned hash commits to the blob only, so the same blob in the other proof form keeps it.
                    MempoolTransaction otherForm = CreateBlobTxWithDistinctBlobs(TestItem.PrivateKeyA, OtherProofFormSpec(lookup), blobCount: 1, firstBlobByte: 1);
                    Assert.That(otherForm.BlobVersionedHashes![0], Is.EqualTo(tx.BlobVersionedHashes![0]), "precondition: the same versioned hash");
                    OverwriteProcessedRow(storage, otherForm);
                    break;
                case ProcessedRowChange.WithoutFullBlobs:
                    OverwriteProcessedRow(storage, CreateRowTxWithWrapper(tx, tx.NetworkWrapper! with { Blobs = [[]] }));
                    break;
                case ProcessedRowChange.LabelledWithTheOtherProofVersion:
                    // Keeps the proofs of the tx's own form, so only the version tells the row apart from a servable one.
                    ShardBlobNetworkWrapper ownWrapper = tx.NetworkWrapper!;
                    ProofVersion otherVersion = ownWrapper.Version == ProofVersion.V0 ? ProofVersion.V1 : ProofVersion.V0;
                    OverwriteProcessedRow(storage, CreateRowTxWithWrapper(tx, ownWrapper with { Version = otherVersion }));
                    break;
                case ProcessedRowChange.DeletedByCleanup:
                    storage.DeleteBlobTransactionsFromBlock(IncludedBlobInclusionBlock);
                    break;
                case ProcessedRowChange.LeftStaleByAnEmptyReprocessing:
                    await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock));
                    Assert.That(((IProcessedBlobTxStorage)storage).TryGetProcessedTransaction(IncludedBlobInclusionBlock, 0, out _), Is.True, "precondition: the row is left behind");
                    break;
            }
        }

        private MempoolTransaction CreateRowTxWithWrapper(MempoolTransaction tx, ShardBlobNetworkWrapper wrapper) => new(Build.A.Transaction
            .WithShardBlobTxTypeAndFields(blobCount: 1, isMempoolTx: false)
            .With(rowTx => rowTx.BlobVersionedHashes = tx.Transaction.BlobVersionedHashes)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject, wrapper);

        private static void OverwriteProcessedRow(BlobTxStorage storage, MempoolTransaction rowTx)
        {
            using ArrayPoolListRef<MempoolTransaction> rows = new(1, rowTx);
            storage.AddBlobTransactionsFromBlock(IncludedBlobInclusionBlock, rows);
        }

        [Test]
        public async Task should_serve_an_included_blob_carried_by_two_txs([Values] bool sameBlock, [Values] BlobLookup lookup)
        {
            IReleaseSpec spec = IncludedBlobSpec(lookup);
            MempoolTransaction first = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, spec, new BlobTxStorage(), [TestItem.PrivateKeyA])[0];
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            MempoolTransaction second = CreateBlobTxWithDistinctBlobs(TestItem.PrivateKeyB, spec, blobCount: 1, firstBlobByte: 1);
            Assert.That(_txPool!.SubmitTx(second, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            if (sameBlock)
            {
                await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, first, second));
            }
            else
            {
                await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, first));
                await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock + 1, second));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(second.BlobVersionedHashes![0], Is.EqualTo(first.BlobVersionedHashes![0]), "precondition: the txs share the blob");
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero, "precondition: the txs left the blob pool");
                Assert.That(LookUpBlobs(first, lookup), Is.EqualTo(1), "first tx");
                Assert.That(LookUpBlobs(second, lookup), Is.EqualTo(1), "second tx");
            }
        }

        [Test]
        public async Task should_read_a_processed_row_once_for_all_its_requested_blobs()
        {
            ProcessedRowReadCountingStorage storage = new();
            MempoolTransaction tx = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, Osaka.Instance, storage, [TestItem.PrivateKeyA], blobCount: 3)[0];
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));
            byte[][] hashes = [tx.BlobVersionedHashes![0]!, tx.BlobVersionedHashes[1]!, tx.BlobVersionedHashes[2]!, tx.BlobVersionedHashes[0]!];
            ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
            storage.ProcessedRowReads = 0;

            byte[]?[] blobs = new byte[hashes.Length][];
            int found = _txPool!.TryGetBlobsAndProofsV1(hashes, blobs, new ReadOnlyMemory<byte>[hashes.Length]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.EqualTo(hashes.Length));
                Assert.That(blobs, Is.EqualTo(new[] { wrapper.Blobs[0], wrapper.Blobs[1], wrapper.Blobs[2], wrapper.Blobs[0] }));
                Assert.That(storage.ProcessedRowReads, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task should_read_a_processed_row_once_for_all_its_requested_blob_cells()
        {
            ProcessedRowReadCountingStorage storage = new();
            MempoolTransaction tx = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, Osaka.Instance, storage, [TestItem.PrivateKeyA], blobCount: 3)[0];
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));
            storage.ProcessedRowReads = 0;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(LookUpBlobs(tx, BlobLookup.GetBlobsV4), Is.EqualTo(3));
                Assert.That(storage.ProcessedRowReads, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task should_serve_the_cells_of_an_included_blob_as_the_pool_served_them_before_inclusion()
        {
            MempoolTransaction tx = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, Osaka.Instance, new BlobTxStorage(), [TestItem.PrivateKeyA], blobCount: 2)[0];
            byte[] hash = tx.BlobVersionedHashes![1]!;
            Assert.That(_txPool!.TryGetBlobCellsAndProofsV1(hash, IncludedBlobRequestedCells, out BlobCellMask poolMask, out byte[][]? poolCells, out byte[][]? poolProofs),
                Is.True, "precondition: served from the pool");

            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));
            bool served = _txPool.TryGetBlobCellsAndProofsV1(hash, IncludedBlobRequestedCells, out BlobCellMask availableMask, out byte[][]? cells, out byte[][]? proofs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero, "precondition: the tx left the blob pool");
                Assert.That(served, Is.True);
                Assert.That(availableMask, Is.EqualTo(poolMask), "cell mask");
                Assert.That(cells, Is.EqualTo(poolCells), "cells");
                Assert.That(proofs, Is.EqualTo(poolProofs), "cell proofs");
            }
        }

        [Test]
        public async Task should_serve_blobs_held_by_the_pool_without_reading_processed_rows([Values] BlobLookup lookup)
        {
            ProcessedRowReadCountingStorage storage = new();
            MempoolTransaction[] txs = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, IncludedBlobSpec(lookup), storage,
                [TestItem.PrivateKeyA, TestItem.PrivateKeyB], blobCount: 2);
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, txs[0]));
            storage.ProcessedRowReads = 0;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(LookUpBlobs(txs[1], lookup), Is.EqualTo(2));
                Assert.That(storage.ProcessedRowReads, Is.Zero);
            }
        }

        private static Block IncludedBlobBlock(ulong number, params MempoolTransaction[] txs) =>
            Build.A.Block.WithNumber(number).WithTransactions(Canonical(txs)).TestObject;

        /// <summary>Whether every blob of <paramref name="tx"/> is indexed at block <paramref name="blockNumber"/>, at a
        /// processed row holding <paramref name="tx"/> with that blob at the indexed blob index.</summary>
        private bool AreBlobsLocatedInProcessedRows(IProcessedBlobTxStorage storage, MempoolTransaction tx, ulong blockNumber)
        {
            ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
            for (int blobIndex = 0; blobIndex < tx.BlobVersionedHashes!.Length; blobIndex++)
            {
                byte[] hash = tx.BlobVersionedHashes[blobIndex]!;
                if (!_txPool!.IncludedBlobLocations!.TryGetLocation(hash, out IncludedBlobLocation location)
                    || location.BlockNumber != blockNumber
                    || location.BlobIndex != blobIndex
                    || !storage.TryGetProcessedTransaction(location.BlockNumber, location.Position, out MempoolTransaction? row)
                    || row.Hash != tx.Hash
                    || !Bytes.AreEqual(row.BlobVersionedHashes![location.BlobIndex], hash)
                    || row.NetworkWrapper is not ShardBlobNetworkWrapper rowWrapper
                    || !Bytes.AreEqual(rowWrapper.Blobs[location.BlobIndex], wrapper.Blobs[blobIndex]))
                {
                    return false;
                }
            }

            return true;
        }

        [Test]
        public async Task should_locate_blobs_of_included_pool_txs_in_processed_rows()
        {
            BlobTxStorage storage = new();
            MempoolTransaction[] pooled = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, Osaka.Instance, storage,
                [TestItem.PrivateKeyA, TestItem.PrivateKeyB], blobCount: 2);
            MempoolTransaction notPooled = CreateBlobTxWithDistinctBlobs(TestItem.PrivateKeyC, Osaka.Instance, blobCount: 2, firstBlobByte: 100);

            // Led by a tx the pool does not hold, so the stored positions differ from the block indices.
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, notPooled, pooled[0], pooled[1]));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool!.GetPendingBlobTransactionsCount(), Is.Zero, "precondition: the txs left the blob pool");
                Assert.That(AreBlobsLocatedInProcessedRows(storage, pooled[0], IncludedBlobInclusionBlock), Is.True, "first pool tx");
                Assert.That(AreBlobsLocatedInProcessedRows(storage, pooled[1], IncludedBlobInclusionBlock), Is.True, "second pool tx");
                Assert.That(_txPool.IncludedBlobLocations!.TryGetLocation(notPooled.BlobVersionedHashes![0], out _), Is.False, "tx not held by the pool");
                Assert.That(_txPool.IncludedBlobLocations.Count, Is.EqualTo(4));
            }
        }

        [Test]
        public async Task should_locate_blobs_of_included_tx_in_processed_rows_by_the_time_it_leaves_the_pool()
        {
            BlobTxStorage storage = new();
            MempoolTransaction tx = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, Osaka.Instance, storage, [TestItem.PrivateKeyA])[0];
            bool? locatedDuringRemoval = null;
            _txPool!.RemovedPending += (_, args) =>
            {
                if (args.Transaction.Hash == tx.Hash)
                {
                    locatedDuringRemoval = AreBlobsLocatedInProcessedRows(storage, tx, IncludedBlobInclusionBlock);
                }
            };

            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));

            Assert.That(locatedDuringRemoval, Is.True);
        }

        [Test]
        public async Task should_remove_included_txs_and_drop_locations_at_their_height_when_saving_processed_rows_fails()
        {
            FailingProcessedBlobTxWriteStorage storage = new();
            MempoolTransaction[] txs = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, Osaka.Instance, storage,
                [TestItem.PrivateKeyA, TestItem.PrivateKeyB]);
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, txs[0]));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(AreBlobsLocatedInProcessedRows(storage, txs[0], IncludedBlobInclusionBlock), Is.True, "precondition: recorded at that height");
                Assert.That(_txPool!.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "precondition: the other tx is pending");
            }

            storage.FailBlockWrites = true;
            // The head update stops at the failed save, as it always has, so TxPoolHeadChanged is not raised.
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(IncludedBlobBlock(IncludedBlobInclusionBlock, txs[1])));

            Assert.That(() => _txPool.GetPendingBlobTransactionsCount(), Is.Zero.After(Timeout, 10), "the included tx left the pool");
            Assert.That(_txPool.IncludedBlobLocations!.Count, Is.Zero);
        }

        [Test]
        public void should_remove_included_txs_when_reading_them_from_the_pool_for_the_processed_rows_fails()
        {
            ThrowingBlobTxStorage storage = new();
            // A one-entry cache evicts the first tx, so the head update reads it back from the storage.
            MempoolTransaction[] txs = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, Osaka.Instance, storage,
                [TestItem.PrivateKeyA, TestItem.PrivateKeyB], blobCacheSize: 1);

            storage.ThrowOnGet = true;
            // The head update stops at the failed save, so TxPoolHeadChanged is not raised.
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(IncludedBlobBlock(IncludedBlobInclusionBlock, txs[0])));

            Assert.That(() => _txPool!.GetPendingBlobTransactionsCount(), Is.EqualTo(1).After(Timeout, 10), "the included tx left the pool");
        }

        [Test]
        public async Task should_drop_locations_at_a_height_reprocessed_without_saved_blob_txs([Values] bool carriesBlobTxNotInPool)
        {
            BlobTxStorage storage = new();
            MempoolTransaction tx = SubmitBlobTxsToNewPool(BlobsSupportMode.StorageWithReorgs, Osaka.Instance, storage, [TestItem.PrivateKeyA])[0];
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));
            Assert.That(AreBlobsLocatedInProcessedRows(storage, tx, IncludedBlobInclusionBlock), Is.True, "precondition: recorded at that height");

            MempoolTransaction[] reprocessedTxs = carriesBlobTxNotInPool
                ? [CreateBlobTxWithDistinctBlobs(TestItem.PrivateKeyB, Osaka.Instance, blobCount: 1, firstBlobByte: 100)]
                : [];
            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, reprocessedTxs));

            Assert.That(_txPool!.IncludedBlobLocations!.Count, Is.Zero);
        }

        [TestCase(BlobsSupportMode.Disabled, true, false)]
        [TestCase(BlobsSupportMode.InMemory, true, false)]
        [TestCase(BlobsSupportMode.Storage, true, false)]
        [TestCase(BlobsSupportMode.StorageWithReorgs, false, false)]
        [TestCase(BlobsSupportMode.StorageWithReorgs, true, true)]
        public void should_index_included_blob_locations_only_when_saving_processed_rows_to_a_storage_serving_them(
            BlobsSupportMode blobsSupport, bool storageServesProcessedRows, bool expectedIndexed)
        {
            IBlobTxStorage storage = storageServesProcessedRows ? new BlobTxStorage() : new ThrowingBlobTxStorage();
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = blobsSupport }, GetOsakaSpecProvider(), txStorage: storage);

            Assert.That(_txPool.IncludedBlobLocations is not null, Is.EqualTo(expectedIndexed));
        }

        [Test]
        public async Task should_remove_included_blob_tx_without_saving_processed_rows_when_reorgs_are_not_supported(
            [Values(BlobsSupportMode.InMemory, BlobsSupportMode.Storage)] BlobsSupportMode blobsSupport)
        {
            BlobTxStorage storage = new();
            MempoolTransaction tx = SubmitBlobTxsToNewPool(blobsSupport, Osaka.Instance, storage, [TestItem.PrivateKeyA])[0];

            await RaiseBlockAddedToMainAndWaitForNewHead(IncludedBlobBlock(IncludedBlobInclusionBlock, tx));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool!.GetPendingBlobTransactionsCount(), Is.Zero);
                Assert.That(storage.TryGetBlobTransactionsFromBlock(IncludedBlobInclusionBlock, out _), Is.False);
            }
        }

        [Test]
        public async Task should_bring_back_reorganized_blob_txs()
        {
            const ulong blockNumber = 358;

            BlobTxStorage blobTxStorage = new();
            ITxPoolConfig txPoolConfig = new TxPoolConfig()
            {
                Size = 128,
                BlobsSupport = BlobsSupportMode.StorageWithReorgs
            };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressC, UInt256.MaxValue);

            MempoolTransaction[] txsA = { CreateBlobTx(TestItem.PrivateKeyA), CreateBlobTx(TestItem.PrivateKeyB) };
            MempoolTransaction[] txsB = { CreateBlobTx(TestItem.PrivateKeyC) };

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(txsA[0], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(txsA[1], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(txsB[0], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(txsA.Length + txsB.Length));

            // adding block A
            Block blockA = Build.A.Block.WithNumber(blockNumber).WithTransactions(Canonical(txsA)).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(txsB.Length));
                Assert.That(_txPool.TryGetPendingBlobTransaction(txsA[0].Hash!, out _), Is.False);
                Assert.That(_txPool.TryGetPendingBlobTransaction(txsA[1].Hash!, out _), Is.False);
                Assert.That(_txPool.TryGetPendingBlobTransaction(txsB[0].Hash!, out _), Is.True);
            }

            // reorganized from block A to block B
            Block blockB = Build.A.Block.WithNumber(blockNumber).WithTransactions(Canonical(txsB)).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockB, blockA);

            // tx from block B should be removed from blob pool, but present in processed txs db
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingBlobTransaction(txsB[0].Hash!, out _), Is.False);
                Assert.That(blobTxStorage.TryGetBlobTransactionsFromBlock(blockNumber, out MempoolTransaction[]? blockBTxs), Is.True);
                Assert.That(txsB, Is.EquivalentTo(blockBTxs!).UsingMempoolTransactionComparer(nameof(Transaction.SenderAddress)));

                // blob txs from reorganized blockA should be readded to blob pool
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(txsA.Length));
                Assert.That(_txPool.TryGetPendingBlobTransaction(txsA[0].Hash!, out MempoolTransaction? tx1), Is.True);
                Assert.That(_txPool.TryGetPendingBlobTransaction(txsA[1].Hash!, out MempoolTransaction? tx2), Is.True);

                Assert.That(tx1, Is.EqualTo(txsA[0]).UsingMempoolTransactionComparer());

                Assert.That(tx2, Is.EqualTo(txsA[1]).UsingMempoolTransactionComparer());
            }
        }

        [Test]
        public async Task Reorg_across_the_proof_version_fork_saves_the_translated_sidecar_for_the_new_block()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            (ChainSpecBasedSpecProvider provider, _) = TestSpecHelper.LoadChainSpec(new ChainSpecJson
            {
                Params = new ChainSpecParamsJson
                {
                    Eip4844TransitionTimestamp = head.Timestamp,
                    Eip7594TransitionTimestamp = head.Timestamp + 1,
                }
            });
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.StorageWithReorgs, ProofsTranslationEnabled = true, Size = 10 },
                provider, txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction blobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(blobCount: 2)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            Assert.That(_txPool.SubmitTx(blobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            ulong number = head.Number + 1;
            Block blockA = Build.A.Block.WithNumber(number).WithTimestamp(head.Timestamp).WithTransactions(blobTx.Transaction).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockA);
            // The sibling includes the transaction too, so its re-add is refused for its nonce.
            _stateProvider.IncrementNonce(TestItem.AddressA);
            Block blockB = Build.A.Block.WithNumber(number).WithTimestamp(head.Timestamp + 1).WithParentHash(blockA.ParentHash!)
                .WithTransactions(blobTx.Transaction).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockB, blockA);

            byte[]?[] blobs = new byte[2][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[2];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobTxStorage.TryGetBlobTransactionsFromBlock(number, out MempoolTransaction[]? rowsB), Is.True);
                Assert.That(rowsB?[0].NetworkWrapper?.Version, Is.EqualTo(ProofVersion.V1));
                Assert.That(_txPool.TryGetBlobsAndProofsV1((byte[][])blobTx.BlobVersionedHashes!, blobs, proofs), Is.EqualTo(2));
            }
        }

        [Test]
        public async Task should_count_reorganized_blob_txs_with_unrecoverable_sender()
        {
            const ulong blockNumber = 358;

            MempoolTransaction blobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithHash(TestItem.KeccakA)
                .MempoolTestObject;

            IBlobTxStorage blobTxStorage = Substitute.For<IBlobTxStorage>();
            blobTxStorage.TryGetBlobTransactionsFromBlock(blockNumber, out Arg.Any<MempoolTransaction[]?>())
                .Returns(callInfo =>
                {
                    callInfo[1] = new[] { blobTx };
                    return true;
                });

            ITxPoolConfig txPoolConfig = new TxPoolConfig()
            {
                Size = 128,
                BlobsSupport = BlobsSupportMode.StorageWithReorgs
            };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);

            long unresolvableSenderBefore = Metrics.PendingTransactionsUnresolvableSender;

            Block blockA = Build.A.Block.WithNumber(blockNumber).TestObject;
            Block blockB = Build.A.Block.WithNumber(blockNumber).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockB, blockA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Metrics.PendingTransactionsUnresolvableSender, Is.GreaterThanOrEqualTo(unresolvableSenderBefore + 1));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0));
            }

            blobTxStorage.Received().DeleteBlobTransactionsFromBlock(blockNumber);
        }

        [Test]
        public void should_index_blobs_when_adding_txs([Values(true, false)] bool isPersistentStorage, [Values(true, false)] bool uniqueBlobs)
        {
            const int poolSize = 10;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                PersistentBlobStorageSize = isPersistentStorage ? poolSize : 0,
                InMemoryBlobPoolSize = isPersistentStorage ? 0 : poolSize
            };

            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();

            BlobTxDistinctSortedPool blobPool = isPersistentStorage
                ? new PersistentBlobTxDistinctSortedPool(new BlobTxStorage(), txPoolConfig, comparer, LimboLogs.Instance)
                : new BlobTxDistinctSortedPool(txPoolConfig.InMemoryBlobPoolSize, comparer, LimboLogs.Instance);

            MempoolTransaction[] blobTxs = new MempoolTransaction[poolSize * 2];

            IBlobProofsBuilder blobProofsBuilder = IBlobProofsManager.For(ProofVersion.V1);

            // adding 2x more txs than pool capacity. First half will be evicted
            for (int i = 0; i < poolSize * 2; i++)
            {
                EnsureSenderBalance(TestItem.Addresses[i], UInt256.MaxValue);

                blobTxs[i] = Build.A.Transaction
                    .WithShardBlobTxTypeAndFields(isMempoolTx: !uniqueBlobs)
                    .WithMaxFeePerGas(1.GWei + (UInt256)i)
                    .WithMaxPriorityFeePerGas(1.GWei + (UInt256)i)
                    .WithMaxFeePerBlobGas(1000.Wei + (UInt256)i)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i]).MempoolTestObject;

                // making blobs unique. Otherwise, all txs have the same blob
                if (uniqueBlobs)
                {
                    byte[] blobs = new byte[Ckzg.BytesPerBlob];
                    blobs[0] = (byte)(i % 256);

                    ShardBlobNetworkWrapper networkWrapper = blobProofsBuilder.AllocateWrapper(blobs);
                    blobProofsBuilder.ComputeProofsAndCommitments(networkWrapper);
                    byte[][] hashes = blobProofsBuilder.ComputeHashes(networkWrapper);

                    blobTxs[i] = blobTxs[i] with { NetworkWrapper = networkWrapper };
                    blobTxs[i].BlobVersionedHashes = hashes;
                }

                Assert.That(blobPool.TryInsert(blobTxs[i].Hash, ForBlobPool(blobTxs[i]), out _), Is.True);
            }

            Assert.That(blobPool.BlobIndex.Count, Is.EqualTo(uniqueBlobs ? poolSize : 1));

            // first half of txs (0, poolSize - 1) was evicted and should be removed from index
            // second half (poolSize, 2x poolSize - 1) should be indexed
            for (int i = 0; i < poolSize * 2; i++)
            {
                // if blobs are unique, we expect index to have 10 keys (poolSize, 2x poolSize - 1) with 1 value each
                if (uniqueBlobs)
                {
                    Assert.That(blobPool.BlobIndex.TryGetValue(blobTxs[i].BlobVersionedHashes![0]!, out List<Hash256>? txHashes), Is.EqualTo(i >= poolSize));
                    if (i >= poolSize)
                    {
                        Assert.That(txHashes, Is.EqualTo(new[] { blobTxs[i].Hash! }));
                    }
                }
                // if blobs are not unique, we expect index to have 1 key with 10 values (poolSize, 2x poolSize - 1)
                else
                {
#pragma warning disable NUnit2045 // The blob index lookup must succeed before its list count is read.
                    Assert.That(blobPool.BlobIndex.TryGetValue(blobTxs[i].BlobVersionedHashes![0]!, out List<Hash256>? values), Is.True);
#pragma warning restore NUnit2045
                    Assert.That(values!.Count, Is.EqualTo(poolSize));
                    Assert.That(values.Contains(blobTxs[i].Hash!), Is.EqualTo(i >= poolSize));
                }
            }
        }

        [Test]
        [Repeat(3)]
        public void should_handle_indexing_blobs_when_adding_txs_in_parallel([Values(true, false)] bool isPersistentStorage)
        {
            const int txsPerSender = 10;
            PrivateKey[] testPrivateKeys = TestItem.PrivateKeys[..64];
            int poolSize = testPrivateKeys.Length * txsPerSender;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                PersistentBlobStorageSize = isPersistentStorage ? poolSize : 0,
                InMemoryBlobPoolSize = isPersistentStorage ? 0 : poolSize
            };

            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();

            BlobTxDistinctSortedPool blobPool = isPersistentStorage
                ? new PersistentBlobTxDistinctSortedPool(new BlobTxStorage(), txPoolConfig, comparer, LimboLogs.Instance)
                : new BlobTxDistinctSortedPool(txPoolConfig.InMemoryBlobPoolSize, comparer, LimboLogs.Instance);

            byte[]? expectedBlobVersionedHash = null;

            foreach (PrivateKey privateKey in testPrivateKeys)
            {
                EnsureSenderBalance(privateKey.Address, UInt256.MaxValue);
            }

            // adding, getting and removing txs in parallel
            Parallel.ForEach(testPrivateKeys, privateKey =>
            {
                for (int i = 0; i < txsPerSender; i++)
                {
                    MempoolTransaction tx = Build.A.Transaction
                        .WithNonce(i)
                        .WithShardBlobTxTypeAndFields()
                        .WithMaxFeePerGas(1.GWei)
                        .WithMaxPriorityFeePerGas(1.GWei)
                        .WithMaxFeePerBlobGas(1000.Wei)
                        .SignedAndResolved(_ethereumEcdsa, privateKey).MempoolTestObject;

                    expectedBlobVersionedHash ??= tx.BlobVersionedHashes![0]!;

                    Assert.That(blobPool.TryInsert(tx.Hash, ForBlobPool(tx), out _), Is.True);

                    for (int j = 0; j < 100; j++)
                    {
                        Assert.That(blobPool.TryGetBlobAndProofV0(expectedBlobVersionedHash.ToBytes(), out _, out _), Is.True);
                    }

                    // removing 50% of txs
                    if (i % 2 == 0) Assert.That(blobPool.TryRemove(tx.Hash, out _), Is.True);
                }
            });

            // we expect index to have 1 key with poolSize/2 values (50% of txs were removed)
            Assert.That(blobPool.BlobIndex.Count, Is.EqualTo(1));
#pragma warning disable NUnit2045 // The blob index lookup must succeed before its list count is read.
            Assert.That(blobPool.BlobIndex.TryGetValue(expectedBlobVersionedHash!, out List<Hash256>? values), Is.True);
#pragma warning restore NUnit2045
            Assert.That(values!.Count, Is.EqualTo(poolSize / 2));
        }

        [Test]
        public void should_add_blob_tx_in_eip7594_form_and_return_when_requested([Values(true, false)] bool isPersistentStorage, [Values(true, false)] bool hasTxCellProofs, [Values(true, false)] bool isOsakaActivated)
        {
            // tx is valid if:
            // - osaka is activated and there are cell proofs
            // - osaka is not activated and there is old proof
            bool isTxValid = !(isOsakaActivated ^ hasTxCellProofs);

            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                Size = 10
            };
            BlobTxStorage blobTxStorage = new();

            _txPool = CreatePool(txPoolConfig,
                isOsakaActivated ? GetOsakaSpecProvider() : GetCancunSpecProvider(),
                txStorage: blobTxStorage);

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction blobTxAdded = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: new ReleaseSpec() { IsEip7594Enabled = hasTxCellProofs })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            AcceptTxResult result = _txPool.SubmitTx(blobTxAdded, TxHandlingOptions.None);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(result, Is.EqualTo(isTxValid ? AcceptTxResult.Accepted : AcceptTxResult.Invalid));
#pragma warning restore NUnit2045
            Assert.That(_txPool.TryGetPendingTransaction(blobTxAdded.Hash!, out MempoolTransaction? blobTxReturned), Is.EqualTo(isTxValid));

            if (isTxValid)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(blobTxReturned, Is.EqualTo(blobTxAdded).UsingMempoolTransactionComparer());
                    ShardBlobNetworkWrapper wrapper = blobTxReturned!.NetworkWrapper!;
                    Assert.That(wrapper.ProofCount, Is.EqualTo(isOsakaActivated ? Ckzg.CellsPerExtBlob : 1));
                    Assert.That(wrapper.Version, Is.EqualTo(hasTxCellProofs ? ProofVersion.V1 : ProofVersion.V0));

                    Assert.That(blobTxStorage.TryGet(blobTxAdded.Hash, blobTxAdded.Transaction.SenderAddress!, blobTxAdded.Timestamp, out MempoolTransaction? blobTxFromDb), Is.EqualTo(isPersistentStorage)); // additional check for persistent db
                    if (isPersistentStorage)
                    {
                        Assert.That(blobTxFromDb, Is.EqualTo(blobTxAdded).UsingMempoolTransactionComparer());
                    }
                }
            }
            else
            {
                Assert.That(blobTxReturned, Is.Null);
            }
        }

        [Test]
        public void Disabled_blob_pool_rejects_before_translating_proofs()
        {
            TxPoolConfig config = new() { BlobsSupport = BlobsSupportMode.Disabled, ProofsTranslationEnabled = true };
            _txPool = CreatePool(config, GetOsakaSpecProvider());
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(Build.A.Block.TestObject));

            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper originalWrapper = tx.NetworkWrapper!;

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.NotSupportedTxType));
                Assert.That(tx.NetworkWrapper, Is.SameAs(originalWrapper));
            }
        }

        [Test]
        public void should_convert_blob_proofs_to_cell_proofs_if_enabled([Values(true, false)] bool isPersistentStorage, [Values(true, false)] bool isOsakaActivated, [Values(true, false)] bool isConversionEnabled)
        {
            // tx has old version of proofs, so is valid if osaka is not activated or conversion is enabled
            bool isTxValid = !isOsakaActivated || isConversionEnabled;

            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                Size = 10,
                ProofsTranslationEnabled = isConversionEnabled
            };
            BlobTxStorage blobTxStorage = new();

            _txPool = CreatePool(txPoolConfig,
                isOsakaActivated ? GetOsakaSpecProvider() : GetCancunSpecProvider(),
                txStorage: blobTxStorage);

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            // update head and set correct current proof version
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(Build.A.Block.TestObject));

            MempoolTransaction blobTxAdded = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            int lengthBeforeTranslation = blobTxAdded.GetLength();

            AcceptTxResult result = _txPool.SubmitTx(blobTxAdded, TxHandlingOptions.None);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(result, Is.EqualTo(isTxValid ? AcceptTxResult.Accepted : AcceptTxResult.Invalid));
#pragma warning restore NUnit2045
            Assert.That(_txPool.TryGetPendingTransaction(blobTxAdded.Hash!, out MempoolTransaction? blobTxReturned), Is.EqualTo(isTxValid));

            if (isTxValid)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(blobTxReturned, Is.EqualTo(blobTxAdded).UsingMempoolTransactionComparer(nameof(MempoolTransaction.NetworkWrapper)));
                    ShardBlobNetworkWrapper wrapper = blobTxReturned!.NetworkWrapper!;
                    Assert.That(wrapper.ProofCount, Is.EqualTo(isOsakaActivated ? Ckzg.CellsPerExtBlob : 1));
                    Assert.That(wrapper.Version, Is.EqualTo(isOsakaActivated ? ProofVersion.V1 : ProofVersion.V0));
                    if (isOsakaActivated)
                    {
                        Assert.That(blobTxReturned.GetLength(), Is.GreaterThan(lengthBeforeTranslation));
                    }

                    Assert.That(blobTxStorage.TryGet(blobTxAdded.Hash, blobTxAdded.Transaction.SenderAddress!, blobTxAdded.Timestamp, out MempoolTransaction? blobTxFromDb), Is.EqualTo(isPersistentStorage)); // additional check for persistent db
                    if (isPersistentStorage)
                    {
                        Assert.That(blobTxFromDb, Is.EqualTo(blobTxReturned).UsingMempoolTransactionComparer());
                    }
                }
            }
            else
            {
                Assert.That(blobTxReturned, Is.Null);
            }
        }

        [Test]
        public void should_convert_cell_proofs_to_blob_proofs_if_enabled([Values(true, false)] bool isPersistentStorage, [Values(true, false)] bool isConversionEnabled)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                Size = 10,
                ProofsTranslationEnabled = isConversionEnabled
            };
            BlobTxStorage blobTxStorage = new();

            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            // update head and set correct current proof version
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(Build.A.Block.TestObject));

            MempoolTransaction blobTxAdded = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            int lengthBeforeTranslation = blobTxAdded.GetLength();

            AcceptTxResult result = _txPool.SubmitTx(blobTxAdded, TxHandlingOptions.None);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(result, Is.EqualTo(isConversionEnabled ? AcceptTxResult.Accepted : AcceptTxResult.Invalid));
#pragma warning restore NUnit2045
            Assert.That(_txPool.TryGetPendingTransaction(blobTxAdded.Hash!, out MempoolTransaction? blobTxReturned), Is.EqualTo(isConversionEnabled));

            if (isConversionEnabled)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(blobTxReturned, Is.EqualTo(blobTxAdded).UsingMempoolTransactionComparer(nameof(MempoolTransaction.NetworkWrapper)));
                    ShardBlobNetworkWrapper wrapper = blobTxReturned!.NetworkWrapper!;
                    Assert.That(wrapper.ProofCount, Is.EqualTo(1));
                    Assert.That(wrapper.Version, Is.EqualTo(ProofVersion.V0));
                    Assert.That(IBlobProofsManager.For(ProofVersion.V0).ValidateProofs(wrapper), Is.True);
                    Assert.That(blobTxReturned.GetLength(), Is.LessThan(lengthBeforeTranslation));

                    Assert.That(blobTxStorage.TryGet(blobTxAdded.Hash, blobTxAdded.Transaction.SenderAddress!, blobTxAdded.Timestamp, out MempoolTransaction? blobTxFromDb), Is.EqualTo(isPersistentStorage)); // additional check for persistent db
                    if (isPersistentStorage)
                    {
                        Assert.That(blobTxFromDb, Is.EqualTo(blobTxReturned).UsingMempoolTransactionComparer());
                    }
                }
            }
            else
            {
                Assert.That(blobTxReturned, Is.Null);
            }
        }

        private sealed class UnavailableVerifier : IBlobProofsManager
        {
            public bool ValidateLengths(ShardBlobNetworkWrapper wrapper) => IBlobProofsManager.For(wrapper.Version).ValidateLengths(wrapper);
            public bool ValidateProofs(ShardBlobNetworkWrapper wrapper) => throw new NotSupportedException();
            public bool ValidateProofs(ShardBlobNetworkWrapper wrapper, out bool unavailable)
            {
                unavailable = true;
                return false;
            }

            public ShardBlobNetworkWrapper AllocateWrapper(params ReadOnlySpan<byte[]> blobs) => throw new NotSupportedException();
            public void ComputeProofsAndCommitments(ShardBlobNetworkWrapper wrapper) => throw new NotSupportedException();
        }

        [Test]
        public void Translation_preserves_local_verifier_failure()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.InMemory,
                Size = 10,
                ProofsTranslationEnabled = true
            };

            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider(), proofsManager: static _ => new UnavailableVerifier());

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(Build.A.Block.TestObject));

            MempoolTransaction blobTxAdded = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            using IDisposable assertions = Assert.EnterMultipleScope();
            Assert.That(blobTxAdded.NetworkWrapper!.Version, Is.EqualTo(ProofVersion.V0));
            Assert.That(_txPool.SubmitTx(blobTxAdded, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.BlobVerificationUnavailable));
        }

        [Test]
        public void should_reject_malformed_blob_proofs_when_conversion_is_enabled()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.InMemory,
                Size = 10,
                ProofsTranslationEnabled = true
            };

            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider());

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(Build.A.Block.TestObject));

            MempoolTransaction blobTxAdded = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            blobTxAdded = blobTxAdded with { NetworkWrapper = blobTxAdded.NetworkWrapper! with { Proofs = [] } };

            AcceptTxResult result = _txPool.SubmitTx(blobTxAdded, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
                Assert.That(_txPool.TryGetPendingTransaction(blobTxAdded.Hash!, out MempoolTransaction? blobTxReturned), Is.False);
                Assert.That(blobTxReturned, Is.Null);
            }
        }

        [Test]
        public void should_reject_malformed_cell_proofs_when_conversion_is_enabled()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.InMemory,
                Size = 10,
                ProofsTranslationEnabled = true
            };

            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(Build.A.Block.TestObject));

            MempoolTransaction blobTxAdded = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            blobTxAdded = blobTxAdded with { NetworkWrapper = blobTxAdded.NetworkWrapper! with { Commitments = [] } };

            AcceptTxResult result = _txPool.SubmitTx(blobTxAdded, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
                Assert.That(_txPool.TryGetPendingTransaction(blobTxAdded.Hash!, out MempoolTransaction? blobTxReturned), Is.False);
                Assert.That(blobTxReturned, Is.Null);
            }
        }

        private static IEnumerable<TestCaseData> MalformedBlobSidecarCases()
        {
            AcceptTxResult invalidDataSize = AcceptTxResult.Invalid.WithMessage(TxErrorMessages.InvalidBlobDataSize);
            AcceptTxResult invalidProofVersion = AcceptTxResult.Invalid.WithMessage(TxErrorMessages.InvalidProofVersion);

            yield return Case(Cancun.Instance, TxType.Blob, static w => w with { Blobs = [new byte[Ckzg.BytesPerBlob + 1]] }, invalidDataSize, "Blob over the size limit");
            yield return Case(Cancun.Instance, TxType.Blob, static w => w with { Commitments = [new byte[Ckzg.BytesPerCommitment + 1]] }, invalidDataSize, "Commitment over the size limit");
            yield return Case(Cancun.Instance, TxType.Blob, static w => w with { Proofs = new byte[w.Proofs.Length + 1] }, invalidDataSize, "Proof over the size limit");
            yield return Case(Cancun.Instance, TxType.Blob, static w => w with { Blobs = [] }, invalidDataSize, "No blobs");
            yield return Case(Cancun.Instance, TxType.Blob, static w => w with { Commitments = [] }, invalidDataSize, "No commitments");
            yield return Case(Cancun.Instance, TxType.Blob, static w => w with { Proofs = [] }, invalidDataSize, "No proofs");
            yield return Case(Cancun.Instance, TxType.Blob, static w => w with { Blobs = [], Commitments = [], Proofs = [] }, invalidDataSize, "Empty sidecar");
            yield return Case(Cancun.Instance, TxType.Blob,
                static w => w with { Blobs = [.. w.Blobs, .. w.Blobs], Commitments = [.. w.Commitments, .. w.Commitments], Proofs = [.. w.Proofs, .. w.Proofs] },
                invalidDataSize, "More sidecar items than versioned hashes");
            yield return Case(Cancun.Instance, TxType.Blob, static w =>
            {
                w.Commitments[0][1] ^= 0xFF;
                return w;
            }, AcceptTxResult.Invalid.WithMessage(TxErrorMessages.InvalidBlobHashes), "Commitment not matching its versioned hash");
            yield return Case(Cancun.Instance, TxType.Blob, static w =>
            {
                w.Proofs[1] ^= 0xFF;
                return w;
            }, AcceptTxResult.InvalidBlobProofs, "Invalid proof");
            yield return Case(Osaka.Instance, TxType.Blob, static w => w with { Version = (ProofVersion)byte.MaxValue }, invalidProofVersion, "Unknown proof version");
            yield return Case(Eip8141Prototype.Instance, TxType.FrameTx, static w =>
            {
                IBlobProofsManager legacyProofsManager = IBlobProofsManager.For(ProofVersion.V0);
                ShardBlobNetworkWrapper legacyWrapper = legacyProofsManager.AllocateWrapper(w.Blobs);
                legacyProofsManager.ComputeProofsAndCommitments(legacyWrapper);
                return legacyWrapper;
            }, invalidProofVersion, "Frame tx with a legacy proof version sidecar");

            static TestCaseData Case(IReleaseSpec spec, TxType txType, Func<ShardBlobNetworkWrapper, ShardBlobNetworkWrapper> corrupt, AcceptTxResult expected, string name) =>
                new TestCaseData(spec, txType, corrupt, expected).SetName($"{nameof(should_reject_blob_tx_with_malformed_sidecar)}({name})");
        }

        [TestCaseSource(nameof(MalformedBlobSidecarCases))]
        public void should_reject_blob_tx_with_malformed_sidecar(IReleaseSpec spec, TxType txType, Func<ShardBlobNetworkWrapper, ShardBlobNetworkWrapper> corrupt, AcceptTxResult expected)
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, new TestSpecProvider(spec));
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction tx = txType == TxType.FrameTx
                ? BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true)
                : Build.A.Transaction
                    .WithShardBlobTxTypeAndFields(spec: spec)
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            AcceptTxResult result = _txPool.SubmitTx(tx with { NetworkWrapper = corrupt(tx.NetworkWrapper!) }, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                // AcceptTxResult equality ignores the message, which is what tells the sidecar rejections apart.
                Assert.That(result.ToString(), Is.EqualTo(expected.ToString()));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
            }
        }

        [Test]
        public async Task Fork_revalidation_evicts_a_stale_proof_version_without_a_light_validator([Values(BlobsSupportMode.InMemory, BlobsSupportMode.Storage)] BlobsSupportMode mode)
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            (ChainSpecBasedSpecProvider provider, _) = TestSpecHelper.LoadChainSpec(new ChainSpecJson
            {
                Params = new ChainSpecParamsJson
                {
                    Eip4844TransitionTimestamp = head.Timestamp,
                    Eip7594TransitionTimestamp = head.Timestamp + 1,
                }
            });
            ISpecChangeTxValidator validator = Substitute.For<ISpecChangeTxValidator>();
            validator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(ValidationResult.Success);
            validator.IsWellFormedAfterFullValidation(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(ValidationResult.Success);
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = mode, Size = 10 }, provider, specChangeTxValidator: validator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            Assert.That(_txPool.SubmitTx(CreateBlobTx(TestItem.PrivateKeyA), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await AddEmptyBlock();
            AssertRevalidatedForHead();

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
        }

        [TestCaseSource(nameof(BlobScheduleActivationsTestCaseSource))]
        public async Task<int> should_evict_based_on_proof_version_and_fork(BlobsSupportMode poolMode, TestAction[] testActions)
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            (ChainSpecBasedSpecProvider provider, _) = TestSpecHelper.LoadChainSpec(new ChainSpecJson
            {
                Params = new ChainSpecParamsJson
                {
                    Eip4844TransitionTimestamp = head.Timestamp,
                    Eip7002TransitionTimestamp = head.Timestamp,
                    Eip7594TransitionTimestamp = head.Timestamp + 1,
                }
            });

            ulong nonce = 0;

            TxPoolConfig txPoolConfig = new() { BlobsSupport = poolMode, Size = 10 };
            _txPool = CreatePool(txPoolConfig, provider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            IReleaseSpec v1Spec = provider.GetSpec(new ForkActivation(0, _blockTree.Head!.Timestamp + 1));

            foreach (TestAction action in testActions)
            {
                switch (action)
                {
                    case TestAction.AddV0:
                        _txPool.SubmitTx(CreateBlobTx(TestItem.PrivateKeyA, nonce++), TxHandlingOptions.None);
                        break;
                    case TestAction.AddV1:
                        _txPool.SubmitTx(CreateBlobTx(TestItem.PrivateKeyA, nonce++, releaseSpec: v1Spec), TxHandlingOptions.None);
                        break;
                    case TestAction.Fork:
                        await AddEmptyBlock();
                        Assert.That(
                            () => _txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader),
                            Is.True.After(Timeout, 10));
                        break;
                    case TestAction.ResetNonce:
                        nonce = 0;
                        break;
                }
            }

            return _txPool.GetPendingBlobTransactionsCount();
        }

        public enum TestAction
        {
            AddV0,
            AddV1,
            Fork,
            ResetNonce,
        }

        public static IEnumerable BlobScheduleActivationsTestCaseSource
        {
            get
            {
                static TestCaseData MakeTestCase(string testName, int finalCount, BlobsSupportMode mode, params TestAction[] testActions)
                    => new(mode, testActions) { TestName = $"EvictProofVersion({mode}): {testName}", ExpectedResult = finalCount };

                foreach (BlobsSupportMode mode in new[] { BlobsSupportMode.InMemory, BlobsSupportMode.Storage })
                {
                    yield return MakeTestCase("V0 should be evicted in Osaka", 0, mode, TestAction.AddV0, TestAction.Fork);
                    yield return MakeTestCase("Take only V0 ones before Osaka", 2, mode, TestAction.AddV0, TestAction.AddV0, TestAction.AddV1);
                    yield return MakeTestCase("Evict old proof and later sparse txs", 0, mode, TestAction.AddV0, TestAction.AddV0, TestAction.Fork, TestAction.AddV1);
                    yield return MakeTestCase("Replace with new proof", 1, mode, TestAction.AddV0, TestAction.Fork, TestAction.ResetNonce, TestAction.AddV1);
                    yield return MakeTestCase("Ignore V1 before Osaka, no gaps", 0, mode, TestAction.AddV1);
                }
            }
        }

        private async Task AddEmptyBlock()
        {
            BlockHeader bh = new(_blockTree.Head!.Hash!, Keccak.EmptyTreeHash, TestItem.AddressA, 0, _blockTree.Head.Number + 1, _blockTree.Head.GasLimit, _blockTree.Head.Timestamp + 1, []);
            _blockTree.BestSuggestedHeader = bh;
            Block block = new(bh, new BlockBody([], []));
            await RaiseBlockAddedToMainAndWaitForNewHead(block, _blockTree.Head);
        }

        private sealed class TrackingBlobTxStorage : IBlobTxStorage, ISpecChangeValidationStorage
        {
            private readonly BlobTxStorage _storage = new();

            public int FullReadCount { get; private set; }

            public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction)
            {
                FullReadCount++;
                return _storage.TryGet(hash, sender, timestamp, out transaction);
            }

            public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results)
            {
                FullReadCount += count;
                return _storage.TryGetMany(keys, count, results);
            }

            public IEnumerable<MempoolTransaction> GetAll() => _storage.GetAll();

            public void Add(MempoolTransaction transaction) => _storage.Add(transaction);

            public void Delete(in ValueHash256 hash, in UInt256 timestamp) => _storage.Delete(hash, timestamp);

            public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions) =>
                _storage.TryGetBlobTransactionsFromBlock(blockNumber, out blockBlobTransactions);

            public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions) =>
                _storage.AddBlobTransactionsFromBlock(blockNumber, blockBlobTransactions);

            public void DeleteBlobTransactionsFromBlock(ulong blockNumber) =>
                _storage.DeleteBlobTransactionsFromBlock(blockNumber);

            string? ISpecChangeValidationStorage.GetSpecChangeValidationMarker() =>
                ((ISpecChangeValidationStorage)_storage).GetSpecChangeValidationMarker();

            void ISpecChangeValidationStorage.SetSpecChangeValidationMarker(string? marker) =>
                ((ISpecChangeValidationStorage)_storage).SetSpecChangeValidationMarker(marker);

            public void ResetFullReadCount() => FullReadCount = 0;
        }

        private sealed class FailingAtomicBlobTxStorage : IBlobTxStorage, IBlobTxMetadataStorage, IAtomicBlobTxStorage, ISpecChangeValidationStorage
        {
            private readonly BlobTxStorage _storage = new();

            public ConcurrentQueue<int> DeleteBatchSizes { get; } = [];

            public ConcurrentQueue<int> ReplaceDeleteBatchSizes { get; } = [];

            public int DeleteManyFailuresRemaining { get; set; } = 1;

            public int ReplaceFailuresRemaining { get; set; }

            public int ReplaceFailuresAfterWriteRemaining { get; set; }

            public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction) =>
                _storage.TryGet(hash, sender, timestamp, out transaction);

            public bool TryGetWithoutBlobs(in ValueHash256 hash, Address sender, [NotNullWhen(true)] out MempoolTransaction? transaction) =>
                _storage.TryGetWithoutBlobs(hash, sender, out transaction);

            public void AddWithoutBlobs(MempoolTransaction transaction) => _storage.AddWithoutBlobs(transaction);

            public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results) =>
                _storage.TryGetMany(keys, count, results);

            public IEnumerable<MempoolTransaction> GetAll() => _storage.GetAll();

            public void Add(MempoolTransaction transaction) => _storage.Add(transaction);

            public void Delete(in ValueHash256 hash, in UInt256 timestamp) => _storage.Delete(hash, timestamp);

            public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions) =>
                _storage.TryGetBlobTransactionsFromBlock(blockNumber, out blockBlobTransactions);

            public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions) =>
                _storage.AddBlobTransactionsFromBlock(blockNumber, blockBlobTransactions);

            public void DeleteBlobTransactionsFromBlock(ulong blockNumber) =>
                _storage.DeleteBlobTransactionsFromBlock(blockNumber);

            string? ISpecChangeValidationStorage.GetSpecChangeValidationMarker() =>
                ((ISpecChangeValidationStorage)_storage).GetSpecChangeValidationMarker();

            void ISpecChangeValidationStorage.SetSpecChangeValidationMarker(string? marker) =>
                ((ISpecChangeValidationStorage)_storage).SetSpecChangeValidationMarker(marker);

            void IAtomicBlobTxStorage.DeleteMany(scoped ReadOnlySpan<BlobTxDeleteKey> keys)
            {
                DeleteBatchSizes.Enqueue(keys.Length);
                if (DeleteManyFailuresRemaining > 0)
                {
                    DeleteManyFailuresRemaining--;
                    throw new InvalidOperationException();
                }

                ((IAtomicBlobTxStorage)_storage).DeleteMany(keys);
            }

            void IAtomicBlobTxStorage.Replace(MempoolTransaction transaction, scoped ReadOnlySpan<UInt256> obsoleteTimestamps)
            {
                ReplaceDeleteBatchSizes.Enqueue(obsoleteTimestamps.Length);
                if (ReplaceFailuresRemaining > 0)
                {
                    ReplaceFailuresRemaining--;
                    throw new InvalidOperationException();
                }

                ((IAtomicBlobTxStorage)_storage).Replace(transaction, obsoleteTimestamps);
                if (ReplaceFailuresAfterWriteRemaining > 0)
                {
                    ReplaceFailuresAfterWriteRemaining--;
                    throw new InvalidOperationException();
                }
            }
        }

        private static void RemoveAllTransactions(
            in AccountStruct account,
            EnhancedSortedSet<MempoolTransaction> transactions,
            ref MempoolTransaction? lastElement,
            TxDistinctSortedPool.UpdateTransactionDelegate updateTransaction)
        {
            foreach (MempoolTransaction tx in transactions)
            {
                updateTransaction(transactions, tx, changedGasBottleneck: null, lastElement);
            }
        }

        private static void KeepAllTransactions(
            in AccountStruct account,
            EnhancedSortedSet<MempoolTransaction> transactions,
            ref MempoolTransaction? lastElement,
            TxDistinctSortedPool.UpdateTransactionDelegate updateTransaction)
        {
        }

        private sealed class NamedReleaseSpec(IReleaseSpec spec, string name) : ReleaseSpecDecorator(spec)
        {
            public override string Name => name;
        }

        private MempoolTransaction CreateBlobTx(PrivateKey sender, ulong nonce = default, int blobCount = 1, IReleaseSpec? releaseSpec = default) => Build.A.Transaction
                .WithShardBlobTxTypeAndFields(blobCount: blobCount, spec: releaseSpec)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(nonce)
                .SignedAndResolved(_ethereumEcdsa, sender).MempoolTestObject;

        private static MempoolTransaction ForBlobPool(MempoolTransaction blobTx) =>
            blobTx with { Transaction = new LightTransaction(blobTx) { PendingInsert = blobTx }, NetworkWrapper = null };

        private static Transaction[] Canonical(MempoolTransaction[] txs) => Array.ConvertAll(txs, static tx => tx.Transaction);

        [Test]
        public async Task should_evict_txs_with_too_many_blobs_per_tx_after_fork()
        {
            const int regularMaxBlobCount = 9;

            TestSpecProvider provider = new(new ReleaseSpec
            {
                IsEip4844Enabled = true,
                MaxBlobCount = regularMaxBlobCount,
            })
            {
                NextForkSpec = new ReleaseSpec
                {
                    IsEip4844Enabled = true,
                    IsEip7594Enabled = true,
                    MaxBlobCount = regularMaxBlobCount,
                },
                ForkOnBlockNumber = _blockTree.Head!.Number + 1,
            };

            Block head = _blockTree.Head;
            _blockTree.BestSuggestedHeader = head.Header;

            _txPool = CreatePool(specProvider: provider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _txPool.SubmitTx(CreateBlobTx(TestItem.PrivateKeyA, 0, regularMaxBlobCount), TxHandlingOptions.None);
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));

            await AddEmptyBlock();
            Assert.That(() => _txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader), Is.True.After(Timeout, 10));

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
        }

        [Test]
        public async Task should_evict_txs_with_too_many_blobs_per_block_after_fork()
        {
            const int regularMaxBlobCount = 9;
            const int decreasedMaxBlobCount = regularMaxBlobCount - 1;

            TestSpecProvider provider = new(new ReleaseSpec
            {
                IsEip4844Enabled = true,
                MaxBlobCount = regularMaxBlobCount,
            })
            {
                NextForkSpec = new ReleaseSpec
                {
                    IsEip4844Enabled = true,
                    MaxBlobCount = decreasedMaxBlobCount,
                },
                ForkOnBlockNumber = _blockTree.Head!.Number + 1,
            };

            Block head = _blockTree.Head;
            _blockTree.BestSuggestedHeader = head.Header;

            _txPool = CreatePool(specProvider: provider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _txPool.SubmitTx(CreateBlobTx(TestItem.PrivateKeyA, 0, regularMaxBlobCount), TxHandlingOptions.None);
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));

            await AddEmptyBlock();
            Assert.That(() => _txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader), Is.True.After(Timeout, 10));

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
        }

        [Test]
        public void max_blobs_per_tx_should_not_exceed_max_blobs_per_block()
        {
            const ulong regularMaxBlobCount = Eip7594Constants.MaxBlobsPerTx - 1;

            TestSpecProvider provider = new(new ReleaseSpec
            {
                IsEip4844Enabled = true,
                IsEip7594Enabled = true,
                MaxBlobCount = regularMaxBlobCount,
            });

            ulong maxBlobsPerTx = provider.GetSpec(_blockTree.Head!.Header).MaxBlobsPerTx;

            Assert.That(maxBlobsPerTx, Is.EqualTo(regularMaxBlobCount));
        }

        [Test]
        public void should_batch_return_blobs_and_proofs_v1_from_persistent_storage([Values(1, 2)] int blobCount, [Values(1, 2, 16, 256, 257)] int repetitions)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            CountingBlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            MempoolTransaction tx1 = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(blobCount, spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            ShardBlobNetworkWrapper tx2Sidecar = null!;
            Transaction tx2Canonical = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(blobCount, spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .With(tx => tx2Sidecar = ReplaceBlobSidecar(tx, firstBlobByte: 3))
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
            MempoolTransaction tx2 = new(tx2Canonical, tx2Sidecar);

            int expectedSlot = new TxLookupKey(tx1.Hash!, tx1.SenderAddress!, tx1.Timestamp).GetHashCode() & 1023;
            for (uint timestamp = 0; timestamp < 100_000; timestamp++)
            {
                tx2.Timestamp = timestamp;
                if ((new TxLookupKey(tx2.Hash!, tx2.SenderAddress!, tx2.Timestamp).GetHashCode() & 1023) == expectedSlot)
                    break;
            }
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(new TxLookupKey(tx2.Hash!, tx2.SenderAddress!, tx2.Timestamp).GetHashCode() & 1023, Is.EqualTo(expectedSlot));
#pragma warning restore NUnit2045

            Assert.That(tx2.BlobVersionedHashes![0], Is.Not.EqualTo(tx1.BlobVersionedHashes![0]));
            Assert.That(_txPool.SubmitTx(tx1, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(tx2, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            ShardBlobNetworkWrapper cacheEvictorSidecar = null!;
            Transaction cacheEvictorCanonical = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(1)
                .With(tx => cacheEvictorSidecar = ReplaceBlobSidecar(tx, firstBlobByte: 4))
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
            MempoolTransaction cacheEvictor = new(cacheEvictorCanonical, cacheEvictorSidecar);
            Assert.That(_txPool.SubmitTx(cacheEvictor, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            byte[][] requestedHashes = new byte[repetitions * (blobCount + 1)][];
            for (int i = 0; i < requestedHashes.Length; i++)
            {
                int index = i % (blobCount + 1);
                requestedHashes[i] = index == blobCount ? tx2.BlobVersionedHashes![0]! : tx1.BlobVersionedHashes![index]!;
            }
            byte[]?[] blobs = new byte[requestedHashes.Length][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[requestedHashes.Length];

            int found = _txPool.TryGetBlobsAndProofsV1(requestedHashes, blobs, proofs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.EqualTo(requestedHashes.Length));
                for (int i = 0; i < requestedHashes.Length; i++)
                {
                    int blobIndex = i % (blobCount + 1);
                    ShardBlobNetworkWrapper wrapper = (blobIndex == blobCount ? tx2 : tx1).NetworkWrapper!;
                    int index = blobIndex == blobCount ? 0 : blobIndex;
                    Assert.That(blobs[i].AsSpan().SequenceEqual(wrapper.Blobs[index]), Is.True, $"Blob at index {i}");
                    Assert.That(proofs[i].ToArray(), Is.EqualTo(wrapper.Proofs.AsSpan(index * Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof, Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof).ToArray()));
                }
                Assert.That(blobTxStorage.LastTryGetManyCount, Is.EqualTo(2));
            }
        }

        [Test]
        public void should_batch_return_partial_blobs_when_some_missing()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction tx1 = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            Assert.That(_txPool.SubmitTx(tx1, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            byte[] fakeBlobHash = new byte[32];
            fakeBlobHash[0] = 0x01; // versioned hash prefix
            byte[][] requestedHashes = [tx1.BlobVersionedHashes![0]!, fakeBlobHash];
            byte[]?[] blobs = new byte[2][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[2];

            int found = _txPool.TryGetBlobsAndProofsV1(requestedHashes, blobs, proofs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.EqualTo(1));
                Assert.That(blobs[0], Is.Not.Null);
                Assert.That(blobs[1], Is.Null);
            }
        }

        [Test]
        public void should_return_blob_cells_from_persistent_storage_after_cache_eviction()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            MempoolTransaction tx1 = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            MempoolTransaction tx2 = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(tx1, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(tx2, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            BlobCellMask requestedMask = BlobCellMask.FromIndices([3]);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(_txPool.TryGetBlobCells(tx1.Hash!, requestedMask, out BlobCellMask availableMask, out byte[][]? cells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(availableMask, Is.EqualTo(requestedMask));
            Assert.That(cells, Is.Not.Null);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(cells!.Length, Is.EqualTo(tx1.BlobVersionedHashes!.Length * requestedMask.Count));
#pragma warning restore NUnit2045

            Assert.That(_txPool.TryGetBlobCellsAndProofsV1(tx1.BlobVersionedHashes[0]!, requestedMask, out availableMask, out cells, out byte[][]? proofs), Is.True);
            Assert.That(availableMask, Is.EqualTo(requestedMask));
            Assert.That(cells, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cells!.Length, Is.EqualTo(requestedMask.Count));
                Assert.That(proofs, Is.Not.Null);
            }
            Assert.That(proofs!.Length, Is.EqualTo(requestedMask.Count));
        }

        [Test]
        public void should_use_later_full_candidate_when_first_matching_blob_hash_is_sparse([Values(true, false)] bool isPersistentStorage)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                BlobCacheSize = 1,
                Size = 10
            };
            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider(), txStorage: new BlobTxStorage());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            MempoolTransaction txWithSparseCells = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            MempoolTransaction txWithFullBlob = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).MempoolTestObject;

            Assert.That(txWithFullBlob.BlobVersionedHashes![0], Is.EqualTo(txWithSparseCells.BlobVersionedHashes![0]));

            ShardBlobNetworkWrapper fullWrapper = txWithSparseCells.NetworkWrapper!;
            BlobCellMask sparseMask = BlobCellMask.FromIndices([1]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, sparseMask, out byte[][] sparseCells), Is.True);
            byte[][] emptyBlobs = new byte[fullWrapper.Blobs.Length][];
            Array.Fill(emptyBlobs, []);
            txWithSparseCells = txWithSparseCells with
            {
                NetworkWrapper = fullWrapper with
                {
                    Blobs = emptyBlobs,
                    CellMask = sparseMask,
                    Cells = sparseCells,
                }
            };

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(txWithSparseCells, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(txWithFullBlob, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            BlobCellMask requestedMask = BlobCellMask.FromIndices([1, 3]);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(_txPool.TryGetBlobCellsAndProofsV1(txWithSparseCells.BlobVersionedHashes[0]!, requestedMask, out BlobCellMask availableMask, out byte[][]? cells, out byte[][]? proofs), Is.True);
#pragma warning restore NUnit2045
            Assert.That(availableMask, Is.EqualTo(requestedMask));
            Assert.That(cells, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cells!.Length, Is.EqualTo(requestedMask.Count));
                Assert.That(proofs, Is.Not.Null);
            }
            Assert.That(proofs!.Length, Is.EqualTo(requestedMask.Count));

            byte[] requestedHash = txWithSparseCells.BlobVersionedHashes[0]!;
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(TryGetBlobAndProofV1(requestedHash, out byte[] fullBlob, out ReadOnlyMemory<byte> fullProofs), Is.True);
#pragma warning restore NUnit2045
            Assert.That(fullBlob, Is.EqualTo(txWithFullBlob.NetworkWrapper!.Blobs[0]));
            Assert.That(fullProofs.Length, Is.EqualTo(Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof));

            byte[]?[] batchBlobs = new byte[1][];
            ReadOnlyMemory<byte>[] batchProofs = new ReadOnlyMemory<byte>[1];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetBlobsAndProofsV1([requestedHash], batchBlobs, batchProofs), Is.EqualTo(1));
                Assert.That(batchBlobs[0], Is.EqualTo(fullBlob));
                Assert.That(batchProofs[0].Length, Is.EqualTo(Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof));
            }
        }

        [Test]
        public void should_use_persisted_full_candidate_after_more_than_four_sparse_cache_misses()
        {
            const int sparseCandidateCount = 5;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            CountingBlobTxStorage storage = new();
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            BlobCellMask sparseMask = BlobCellMask.FromIndices([1]);
            byte[] requestedBlobVersionedHash = null!;

            for (int i = 0; i < sparseCandidateCount; i++)
            {
                MempoolTransaction sparseTx = Build.A.Transaction
                    .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                    .WithMaxFeePerGas(1.GWei + (UInt256)i)
                    .WithMaxPriorityFeePerGas(1.GWei + (UInt256)i)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i]).MempoolTestObject;

                sparseTx = ConvertToSparseBlobTransaction(sparseTx, sparseMask);
                requestedBlobVersionedHash ??= sparseTx.BlobVersionedHashes![0]!;
#pragma warning disable NUnit2045 // The blob-hash precondition is checked before inserting into the pool.
                Assert.That(sparseTx.BlobVersionedHashes![0], Is.EqualTo(requestedBlobVersionedHash));
#pragma warning restore NUnit2045
                Assert.That(blobPool.TryInsert(sparseTx.Hash, ForBlobPool(sparseTx), out _), Is.True);
            }

            MempoolTransaction fullTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei + (UInt256)sparseCandidateCount)
                .WithMaxPriorityFeePerGas(1.GWei + (UInt256)sparseCandidateCount)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[sparseCandidateCount]).MempoolTestObject;
#pragma warning disable NUnit2045 // The blob-hash precondition is checked before inserting into the pool.
            Assert.That(fullTx.BlobVersionedHashes![0], Is.EqualTo(requestedBlobVersionedHash));
#pragma warning restore NUnit2045
            Assert.That(blobPool.TryInsert(fullTx.Hash, ForBlobPool(fullTx), out _), Is.True);

            MempoolTransaction cacheEvictor = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei + (UInt256)(sparseCandidateCount + 1))
                .WithMaxPriorityFeePerGas(1.GWei + (UInt256)(sparseCandidateCount + 1))
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[sparseCandidateCount + 1]).MempoolTestObject;
            cacheEvictor = cacheEvictor with { NetworkWrapper = ReplaceBlobSidecar(cacheEvictor.Transaction, firstBlobByte: 42) };
#pragma warning disable NUnit2045 // The eviction precondition is checked before inserting into the pool.
            Assert.That(cacheEvictor.BlobVersionedHashes![0], Is.Not.EqualTo(requestedBlobVersionedHash));
#pragma warning restore NUnit2045
            Assert.That(blobPool.TryInsert(cacheEvictor.Hash, ForBlobPool(cacheEvictor), out _), Is.True);

            byte[][] requestedHashes = [requestedBlobVersionedHash!];
            byte[]?[] blobs = new byte[1][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[1];

            int found = blobPool.TryGetBlobsAndProofsV1(requestedHashes, blobs, proofs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.EqualTo(1));
                Assert.That(blobs[0], Is.Not.Null);
                Assert.That(proofs[0].Length, Is.EqualTo(Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof));
                Assert.That(storage.LastTryGetManyCount, Is.EqualTo(1));
            }
        }

        [Test]
        public void persistent_v1_cell_lookup_should_not_report_v0_blob_as_available()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using PersistentBlobTxDistinctSortedPool blobPool = new(new BlobTxStorage(), txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction v0Tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Cancun.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            Assert.That(blobPool.TryInsert(v0Tx.Hash, ForBlobPool(v0Tx), out _), Is.True);

            bool found = blobPool.TryGetBlobCellsAndProofsV1(
                v0Tx.BlobVersionedHashes![0]!,
                BlobCellMask.FromIndices([1]),
                out _,
                out _,
                out _);

            Assert.That(found, Is.False);
        }

        [Test]
        public void should_accept_valid_copy_after_invalid_blob_proofs()
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            BlobCellMask cellMask = BlobCellMask.FromIndices([4]);
            MempoolTransaction invalid = CloneSparseBlobTransaction(template, 0, cellMask);
            invalid.NetworkWrapper!.Cells![0][0] ^= 1;
            MempoolTransaction valid = CloneSparseBlobTransaction(template, 0, cellMask);
            IMessageHandler<PooledTransactionRequestMessage> firstPeer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();
            IMessageHandler<PooledTransactionRequestMessage> alternatePeer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();
            IMessageHandler<PooledTransactionRequestMessage> latePeer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.NotifyAboutTx(invalid.Hash!, firstPeer), Is.EqualTo(AnnounceResult.RequestRequired));
#pragma warning restore NUnit2045
            Assert.That(_txPool.NotifyAboutTx(invalid.Hash!, alternatePeer), Is.EqualTo(AnnounceResult.Delayed));
            Assert.That(_txPool.SubmitTx(invalid, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.InvalidBlobProofs));
            Assert.That(_txPool.NotifyAboutTx(invalid.Hash!, latePeer), Is.EqualTo(AnnounceResult.Delayed));
            Assert.That(_txPool.SubmitTx(valid, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        [Test]
        public void should_keep_removed_blob_transaction_known_after_forgetting_rejected_hash()
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.RemoveTransaction(tx.Hash), Is.True);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.AlreadyKnown));

            _txPool.ForgetRejectedBlobTransaction(tx.Hash!);

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.AlreadyKnown));
        }

        public enum SidecarCorruption
        {
            Proof,
            CommitmentCount,
            Commitment,
            ProofVersion
        }

        [Test]
        public void should_forget_full_blob_hash_rejected_for_its_sidecar([Values] SidecarCorruption corruption, [Values] bool translateProofs)
        {
            _txPool = CreatePool(
                new TxPoolConfig
                {
                    BlobsSupport = BlobsSupportMode.InMemory,
                    InMemoryBlobPoolSize = 4,
                    ProofsTranslationEnabled = translateProofs,
                },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction valid = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            MempoolTransaction invalid = CloneFullBlobTransactionWithSameSidecar(valid, 0);
            ShardBlobNetworkWrapper wrapper = valid.NetworkWrapper!;
            invalid = invalid with
            {
                NetworkWrapper = corruption switch
                {
                    SidecarCorruption.Proof => wrapper with { Proofs = [(byte)(wrapper.Proofs[0] ^ 1), .. wrapper.Proofs[1..]] },
                    SidecarCorruption.CommitmentCount => wrapper with { Commitments = [] },
                    SidecarCorruption.Commitment => wrapper with { Commitments = WithFirstByteFlipped(wrapper.Commitments) },
                    SidecarCorruption.ProofVersion => wrapper with { Version = ProofVersion.V0 },
                    _ => throw new ArgumentOutOfRangeException(nameof(corruption))
                }
            };
            AcceptTxResult expected = corruption is SidecarCorruption.Proof ? AcceptTxResult.InvalidBlobProofs : AcceptTxResult.Invalid;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(invalid.Hash, Is.EqualTo(valid.Hash));
            Assert.That(_txPool.SubmitTx(invalid, TxHandlingOptions.None), Is.EqualTo(expected));
            Assert.That(_txPool.IsKnown(valid.Hash), Is.False);

            Assert.That(_txPool.SubmitTx(valid, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.TryGetPendingBlobTransaction(valid.Hash!, out MempoolTransaction? pending), Is.True);
            Assert.That(pending!.NetworkWrapper, Is.InstanceOf<ShardBlobNetworkWrapper>());
            Assert.That(_txPool.SubmitTx(valid, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.AlreadyKnown), "a pooled transaction stays known");
#pragma warning restore NUnit2045
        }

        [Test]
        public async Task should_allow_resubmission_of_blob_tx_evicted_after_fork_for_bad_blob_hash()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Osaka.Instance)
            {
                NextForkSpec = Amsterdam.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            // The built-in spec-change rules cannot fail blob hashes; a plugin's fork-sensitive rule can.
            ISpecChangeTxValidator specChangeTxValidator = Substitute.For<ISpecChangeTxValidator>();
            specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(new ValidationResult(TxErrorMessages.InvalidBlobHashes));
            specChangeTxValidator.IsWellFormedAfterFullValidation(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(ValidationResult.Success);
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                provider,
                specChangeTxValidator: specChangeTxValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithGasLimit(1_000_000)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045

            await AddEmptyBlock();
            Assert.That(() => _txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader), Is.True.After(Timeout, 10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
                Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        public enum OtherRejection
        {
            NonceGap,
            IntrinsicGas,
            IntrinsicGasAndProofVersion,
            // The sender is recovered before the sidecar is checked, so the hash-covered defect is the one reported.
            UnrecoverableSenderAndProofVersion
        }

        [Test]
        public void should_not_forget_blob_hash_rejected_for_another_reason([Values] OtherRejection rejection)
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            TransactionBuilder<Transaction> builder = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei);
            builder = rejection switch
            {
                OtherRejection.NonceGap => builder.WithNonce(2UL),
                OtherRejection.UnrecoverableSenderAndProofVersion => builder,
                _ => builder.WithGasLimit(1)
            };
            MempoolTransaction rejected = builder.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            if (rejection is OtherRejection.UnrecoverableSenderAndProofVersion)
            {
                // r = 5 is not the x-coordinate of a secp256k1 point, so no sender can be recovered.
                rejected.Transaction.Signature = new Signature(5, 1, 27);
                rejected.SenderAddress = null;
                rejected.Hash = rejected.Transaction.CalculateHash();
            }
            if (rejection is OtherRejection.IntrinsicGasAndProofVersion or OtherRejection.UnrecoverableSenderAndProofVersion)
            {
                rejected = rejected with { NetworkWrapper = rejected.NetworkWrapper! with { Version = ProofVersion.V0 } };
            }

            AcceptTxResult expected = rejection switch
            {
                OtherRejection.NonceGap => AcceptTxResult.NonceGap,
                OtherRejection.UnrecoverableSenderAndProofVersion => AcceptTxResult.FailedToResolveSender,
                _ => AcceptTxResult.Invalid
            };

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(rejected, TxHandlingOptions.None), Is.EqualTo(expected));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(rejected, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.AlreadyKnown));
        }

        [Test]
        public void should_request_blob_tx_announced_after_a_copy_failed_its_sidecar_checks()
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction valid = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            MempoolTransaction invalid = WithInvalidProof(valid);
            IMessageHandler<PooledTransactionRequestMessage> peer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();

            AcceptTxResult rejected = _txPool.SubmitTx(invalid, TxHandlingOptions.None);
            bool known = _txPool.IsKnown(valid.Hash!);
            AnnounceResult announced = _txPool.NotifyAboutTx(valid.Hash!, peer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rejected, Is.EqualTo(AcceptTxResult.InvalidBlobProofs));
                Assert.That(known, Is.False);
                Assert.That(announced, Is.EqualTo(AnnounceResult.RequestRequired));
            }
        }

        [Test]
        public void should_accept_local_blob_tx_after_a_copy_failed_its_sidecar_checks()
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction valid = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            MempoolTransaction invalid = WithInvalidProof(valid);

            AcceptTxResult rejected = _txPool.SubmitTx(invalid, TxHandlingOptions.None);
            AcceptTxResult local = _txPool.SubmitTx(valid, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rejected, Is.EqualTo(AcceptTxResult.InvalidBlobProofs));
                Assert.That(local, Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        [Test]
        public void should_accept_blob_tx_with_nonce_gap_after_the_gap_is_filled()
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction first = BlobTx(0);
            MempoolTransaction second = BlobTx(1);

            AcceptTxResult early = _txPool.SubmitTx(second, TxHandlingOptions.None);
            AcceptTxResult filled = _txPool.SubmitTx(first, TxHandlingOptions.None);
            AcceptTxResult again = _txPool.SubmitTx(second, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(early, Is.EqualTo(AcceptTxResult.NonceGap));
                Assert.That(filled, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(again, Is.EqualTo(AcceptTxResult.Accepted));
            }

            MempoolTransaction BlobTx(ulong nonce) => Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithNonce(nonce)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
        }

        [Test]
        public void should_accept_blob_tx_with_nonce_gap_after_a_blob_frame_tx_fills_the_gap([Values] bool gappedIsFrame)
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction first = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            MempoolTransaction second = gappedIsFrame
                ? BuildBlobFrameTx(nonce: 1, blobCount: 1, withSidecar: true)
                : Build.A.Transaction
                    .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                    .WithNonce(1UL)
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            AcceptTxResult early = _txPool.SubmitTx(second, TxHandlingOptions.None);
            AcceptTxResult filled = _txPool.SubmitTx(first, TxHandlingOptions.None);
            AcceptTxResult again = _txPool.SubmitTx(second, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(early, Is.EqualTo(AcceptTxResult.NonceGap));
                Assert.That(filled, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(again, Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        private MempoolTransaction FrameTxWithProof(byte proofFill)
        {
            Transaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 0).Transaction;
            tx.Frames = [FrameTxTestFrames.Proof(TestItem.AddressB, [0x01], [0xab], new byte[65].Select(_ => proofFill).ToArray(), gasLimit: 40_000), .. tx.Frames!];
            tx.Hash = tx.CalculateHash();
            return new MempoolTransaction(tx, null);
        }

        [Test]
        public void should_reject_a_proof_swapped_twin_as_already_known_and_serve_the_first_by_full_hash()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction first = FrameTxWithProof(0x11);
            MempoolTransaction twin = FrameTxWithProof(0x22);
            Hash256 firstFullHash = FrameTxHash.GetFullHash(first.Transaction);
            Hash256 twinFullHash = FrameTxHash.GetFullHash(twin.Transaction);

            AcceptTxResult accepted = _txPool.SubmitTx(first, TxHandlingOptions.None);
            AcceptTxResult twinResult = _txPool.SubmitTx(twin, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(twin.Hash, Is.EqualTo(first.Hash));
                Assert.That(twinFullHash, Is.Not.EqualTo(firstFullHash));
                Assert.That(accepted, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(twinResult, Is.EqualTo(AcceptTxResult.AlreadyKnown));
                Assert.That(_txPool.IsKnown(firstFullHash), Is.True);
                Assert.That(_txPool.TryGetPendingTransactionByFullHash(firstFullHash.ValueHash256, out MempoolTransaction? served), Is.True);
                Assert.That(served!.Hash, Is.EqualTo(first.Hash));
                Assert.That(_txPool.TryGetPendingTransactionByFullHash(twinFullHash.ValueHash256, out _), Is.False);
                Assert.That(_txPool.TryGetPendingTransaction(firstFullHash.ValueHash256, out _), Is.False, "the transaction hash alone resolves for RPC");
            }
        }

        private MempoolTransaction FrameTxWithSecp256k1Proof(bool signed)
        {
            Transaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 0).Transaction;
            tx.Frames = [FrameTxTestFrames.Secp256k1Proof(TestItem.AddressB), .. tx.Frames!];
            tx.Hash = tx.CalculateHash();
            if (signed) FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyB);
            return new MempoolTransaction(tx, null);
        }

        [Test]
        public void should_accept_the_valid_copy_after_an_invalid_proof_twin_is_rejected()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction invalidTwin = FrameTxWithSecp256k1Proof(signed: false);
            MempoolTransaction valid = FrameTxWithSecp256k1Proof(signed: true);
            Hash256 invalidFullHash = FrameTxHash.GetFullHash(invalidTwin.Transaction);
            Hash256 validFullHash = FrameTxHash.GetFullHash(valid.Transaction);

            AcceptTxResult invalidResult = _txPool.SubmitTx(invalidTwin, TxHandlingOptions.None);
            AcceptTxResult validResult = _txPool.SubmitTx(valid, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(invalidTwin.Hash, Is.EqualTo(valid.Hash));
                Assert.That(invalidFullHash, Is.Not.EqualTo(validFullHash));
                Assert.That(invalidResult, Is.EqualTo(AcceptTxResult.Invalid));
                Assert.That(validResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.TryGetPendingTransactionByFullHash(validFullHash.ValueHash256, out _), Is.True);
                Assert.That(_txPool.TryGetPendingTransactionByFullHash(invalidFullHash.ValueHash256, out _), Is.False, "a rejected copy is not mapped");
            }
        }

        [Test]
        public void should_not_request_an_announced_full_hash_of_a_pooled_frame_tx_but_request_its_proof_swapped_twin()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction pooled = FrameTxWithProof(0x11);
            MempoolTransaction twin = FrameTxWithProof(0x22);
            IMessageHandler<PooledTransactionRequestMessage> peer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();

            AcceptTxResult added = _txPool.SubmitTx(pooled, TxHandlingOptions.None);
            AnnounceResult pooledAnnounced = _txPool.NotifyAboutTx(FrameTxHash.GetFullHash(pooled.Transaction).ValueHash256, peer);
            AnnounceResult twinAnnounced = _txPool.NotifyAboutTx(FrameTxHash.GetFullHash(twin.Transaction).ValueHash256, peer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(added, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(pooledAnnounced, Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(twinAnnounced, Is.EqualTo(AnnounceResult.RequestRequired));
            }
        }

        [Test]
        public void should_map_the_full_hash_of_a_pooled_frame_tx_only_while_it_is_pooled()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction tx = FrameTxWithProof(0x11);
            ValueHash256 fullHash = FrameTxHash.GetFullHash(tx.Transaction).ValueHash256;

            AcceptTxResult added = _txPool.SubmitTx(tx, TxHandlingOptions.None);
            bool servedWhilePooled = _txPool.TryGetPendingTransactionByFullHash(fullHash, out _);
            _txPool.EvictTransaction(tx);
            bool servedAfterRemoval = _txPool.TryGetPendingTransactionByFullHash(fullHash, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(added, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(servedWhilePooled, Is.True);
                Assert.That(servedAfterRemoval, Is.False);
                Assert.That(_txPool.PooledFullHashMappingCount, Is.Zero);
            }
        }

        [Test]
        public void should_serve_a_frame_tx_kept_only_by_the_broadcaster_by_full_hash()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, Size = 1 }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            MempoolTransaction better = BuildBlobFrameTx(nonce: 0, blobCount: 0, maxFee: FrameTxValidation.MaxAllowedFee, sender: TestItem.PrivateKeyB);
            better.DecodedMaxFeePerGas = 100.GWei;
            better.GasPrice = 100.GWei;
            better.Hash = better.Transaction.CalculateHash();
            MempoolTransaction local = FrameTxWithProof(0x11);
            ValueHash256 fullHash = FrameTxHash.GetFullHash(local.Transaction).ValueHash256;

            AcceptTxResult localResult = _txPool.SubmitTx(local, TxHandlingOptions.PersistentBroadcast);
            AcceptTxResult betterResult = _txPool.SubmitTx(better, TxHandlingOptions.None);
            bool pooled = _txPool.GetPendingTransactions().Any(tx => tx.Hash == local.Hash);
            bool served = _txPool.TryGetPendingTransactionByFullHash(fullHash, out MempoolTransaction? found);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(betterResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(localResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(pooled, Is.False);
                Assert.That(served, Is.True);
                Assert.That(found!.Hash, Is.EqualTo(local.Hash));
            }
        }

        [Test]
        public void should_keep_a_frame_tx_rejected_before_proof_verification_known()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction tx = FrameTxWithProof(0x11);
            tx.Transaction.ChainId = 999;
            tx.Transaction.Hash = tx.Transaction.CalculateHash();

            AcceptTxResult first = _txPool.SubmitTx(tx, TxHandlingOptions.None);
            AcceptTxResult second = _txPool.SubmitTx(tx, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first, Is.EqualTo(AcceptTxResult.Invalid));
                Assert.That(second, Is.EqualTo(AcceptTxResult.AlreadyKnown));
                Assert.That(_txPool.IsKnown(FrameTxHash.GetFullHash(tx.Transaction).ValueHash256), Is.True);
            }
        }

        [Test]
        public void should_serve_a_restored_frame_blob_tx_by_its_full_hash()
        {
            MempoolTransaction restored = RestorableFrameBlobTx(nonce: 0, payer: TestItem.AddressC);
            ValueHash256 fullHash = FrameTxHash.GetFullHash(restored.Transaction).ValueHash256;

            IReadOnlyStateProvider state = Substitute.For<IReadOnlyStateProvider>();
            state.TryGetAccount(Arg.Any<Address>(), out Arg.Any<AccountStruct>()).Returns(callInfo =>
            {
                callInfo[1] = new AccountStruct(0, UInt256.MaxValue);
                return true;
            });
            state.GetCode(Arg.Any<Address>()).Returns(Array.Empty<byte>());
            ChainHeadInfoProvider headInfo = new(new ChainHeadSpecProvider(GetBogotaSpecProvider(), _blockTree), _blockTree, state, _blockProcessing);
            IBlobTxStorage storage = StorageServing(restored);
            storage.TryGet(Arg.Any<ValueHash256>(), Arg.Any<Address>(), Arg.Any<UInt256>(), out Arg.Any<MempoolTransaction?>())
                .Returns(callInfo =>
                {
                    callInfo[3] = restored;
                    return true;
                });

            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage, PersistentBlobStorageSize = 10 },
                GetBogotaSpecProvider(),
                chainHeadInfoProvider: headInfo,
                txStorage: storage);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.IsKnown(fullHash), Is.True);
                Assert.That(_txPool.TryGetPendingTransactionByFullHash(fullHash, out MempoolTransaction? served), Is.True);
                Assert.That(served!.Hash, Is.EqualTo(restored.Hash));
            }
        }

        [Test]
        public async Task Blob_frame_tx_keeps_its_max_gas_rank_after_a_new_head([Values] bool restart, [Values] bool shortOfBlobFee)
        {
            const ulong baseFee = 7;
            _blockTree.Head = Build.A.Block.WithNumber(_blockTree.Head!.Number).WithBaseFeePerGas(baseFee).WithExcessBlobGas(0).TestObject;
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.Storage };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            // The pooled record has no frames, so the head update can only rank it by what admission left on it.
            // Short of the blob fee, max_fee covers max_gas * base_fee and the blob fee each, but not their sum.
            MempoolTransaction budgetShort = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            budgetShort.Transaction.GasLimit = FrameTxValidation.TotalGasLimit(budgetShort.Transaction.Frames);
            budgetShort.Transaction.FrameCalldataStats = FrameTxNonceCalldata.Measure(budgetShort.Transaction);
            FrameTxValidation.TryCalculateGasBudget(budgetShort.Transaction, Eip8141Prototype.Instance, out _, out _, out ulong maxGas);
            UInt256 blobFee = (UInt256)budgetShort.Transaction.GetBlobGas() * _headInfo.CurrentFeePerBlobGas;
            budgetShort.Transaction.MaxFee = (UInt256)maxGas * baseFee + (shortOfBlobFee ? blobFee : UInt256.Zero) - 1;
            budgetShort.Transaction.Hash = budgetShort.Transaction.CalculateHash();

            Assert.That(_txPool.SubmitTx(budgetShort, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            if (restart)
            {
                // The reloaded record is decoded from storage, so only what the record persisted can cap its rank.
                await _txPool.DisposeAsync();
                _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            }

            Block head = Build.A.Block.WithNumber(_blockTree.Head!.Number + 1).WithBaseFeePerGas(baseFee).WithExcessBlobGas(0).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);
            Assert.That(() => _txPool.IsRevalidatedFor(head.Header), Is.True.After(Timeout, 10));

            _txPool.TryGetBlobTxSortingEquivalent(budgetShort.Transaction.Hash!, out MempoolTransaction? pooled);
            PendingTransactionsView ready = _txPool.GetPendingForProduction(head.Header, filterToReadyTx: true, baseFee);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_headInfo.CurrentBaseFee, Is.EqualTo((UInt256)baseFee), "the budget is priced at this base fee, or this pins nothing");
                Assert.That(blobFee, Is.Not.Zero, "the blob fee must count, or this pins nothing");
                Assert.That((UInt256)budgetShort.GasLimit * baseFee, Is.LessThanOrEqualTo(budgetShort.MaxFee), "the frame gas sum must be covered, or this pins nothing");
                Assert.That(ready.BlobTransactions.ContainsKey(TestItem.AddressA), Is.EqualTo(shortOfBlobFee),
                    "readiness checks max_gas * base_fee and leaves the blob fee to block building");
                Assert.That(pooled!.Transaction.Frames, Is.Null, "the record must lack the frames, or this pins nothing");
                Assert.That(pooled.GasBottleneck, Is.LessThan((UInt256)baseFee), "a max_fee short of required_max_fee ranks below the base fee");
            }
        }

        // A keyed record is ranked by its own price, with no running minimum over the sender's other transactions to
        // hide a cap that is above it.
        [Test]
        public async Task Keyed_blob_frame_tx_with_an_ample_max_fee_ranks_by_its_effective_gas_price_after_a_new_head()
        {
            const ulong baseFee = 7;
            _blockTree.Head = Build.A.Block.WithNumber(_blockTree.Head!.Number).WithBaseFeePerGas(baseFee).WithExcessBlobGas(0).TestObject;
            ISpecProvider specProvider = KeyedNonceSpecProvider();
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, specProvider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction ample = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, nonceKeys: [0xbeef]);
            ample.Transaction.FrameCalldataStats = FrameTxNonceCalldata.Measure(ample.Transaction);
            FrameTxValidation.TryCalculateGasBudget(ample.Transaction, specProvider.GenesisSpec, out _, out _, out ulong maxGas);
            ample.Transaction.MaxFee = (UInt256)maxGas * 1000 + (UInt256)ample.Transaction.GetBlobGas() * _headInfo.CurrentFeePerBlobGas;
            ample.Transaction.Hash = ample.Transaction.CalculateHash();
            Assert.That(_txPool.SubmitTx(ample, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block head = Build.A.Block.WithNumber(_blockTree.Head!.Number + 1).WithBaseFeePerGas(baseFee).WithExcessBlobGas(0).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);
            Assert.That(() => _txPool.IsRevalidatedFor(head.Header), Is.True.After(Timeout, 10));

            _txPool.TryGetBlobTxSortingEquivalent(ample.Transaction.Hash!, out MempoolTransaction? pooled);
            Assert.That(pooled!.GasBottleneck, Is.EqualTo((UInt256)baseFee + ample.Transaction.MaxPriorityFeePerGas));
        }

        // Below the current blob fee, a blob frame tx is refused only as a type-3 tx is: when the current blob base fee is required.
        [Test]
        public void Blob_frame_tx_short_of_the_current_blob_fee_is_refused_only_when_the_blob_base_fee_is_required([Values] bool blobBaseFeeRequired)
        {
            _blockTree.Head = Build.A.Block.WithNumber(_blockTree.Head!.Number).WithBaseFeePerGas(1).WithExcessBlobGas(0).TestObject;
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, CurrentBlobBaseFeeRequired = blobBaseFeeRequired }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            tx.Transaction.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx.Transaction);
            FrameTxValidation.TryCalculateGasBudget(tx.Transaction, Eip8141Prototype.Instance, out _, out _, out ulong maxGas);
            UInt256 blobFee = (UInt256)tx.Transaction.GetBlobGas() * _headInfo.CurrentFeePerBlobGas;
            tx.Transaction.MaxFee = blobFee - 1;
            tx.Transaction.Hash = tx.Transaction.CalculateHash();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobFee - 1, Is.GreaterThanOrEqualTo((UInt256)maxGas), "max_fee must price max_gas above zero without the blob fee, or this pins nothing");
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(blobBaseFeeRequired ? AcceptTxResult.FeeTooLow : AcceptTxResult.Accepted));
            }
        }

        // The rank cap of a blob frame tx is not its max_fee_per_gas: the replacement rule compares the decoded fee, in the
        // up-front check and on insert alike, so the two cannot disagree.
        [Test]
        public void Blob_frame_tx_and_type_3_blob_tx_replace_each_other_by_the_decoded_max_fee_per_gas([Values] bool frameReplacesBlob)
        {
            _blockTree.Head = Build.A.Block.WithNumber(_blockTree.Head!.Number).WithBaseFeePerGas(7).WithExcessBlobGas(0).TestObject;
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction frameTx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            frameTx.Transaction.FrameCalldataStats = FrameTxNonceCalldata.Measure(frameTx.Transaction);
            FrameTxValidation.TryCalculateGasBudget(frameTx.Transaction, Eip8141Prototype.Instance, out _, out _, out ulong maxGas);
            frameTx.Transaction.DecodedMaxFeePerGas = 2.GWei;
            frameTx.Transaction.GasPrice = frameReplacesBlob ? 2.GWei : 1.GWei;
            frameTx.Transaction.MaxFee = (UInt256)maxGas * 1.GWei;
            frameTx.Transaction.Hash = frameTx.Transaction.CalculateHash();

            MempoolTransaction blobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithNonce(0)
                .WithMaxFeePerGas(frameReplacesBlob ? 1.GWei : 3.GWei)
                .WithMaxPriorityFeePerGas(frameReplacesBlob ? 1.GWei : 2.GWei)
                .WithMaxFeePerBlobGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            (MempoolTransaction pending, MempoolTransaction replacement) = frameReplacesBlob ? (blobTx, frameTx) : (frameTx, blobTx);
            Assert.That(_txPool.SubmitTx(pending, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            AcceptTxResult result = _txPool.SubmitTx(replacement, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(FrameTxValidation.ImpliedMaxFeePerGas(frameTx.MaxFee, maxGas), Is.EqualTo(1.GWei), "the cap must sit below the decoded fee, or this pins nothing");
                Assert.That(result, Is.EqualTo(frameReplacesBlob ? AcceptTxResult.Accepted : AcceptTxResult.ReplacementNotAllowed));
                Assert.That(_txPool.TryGetPendingTransaction(replacement.Hash!, out _), Is.EqualTo(frameReplacesBlob));
            }
        }

        [Test]
        public void should_not_request_blob_tx_with_nonce_gap_again_while_the_gap_is_open()
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction gapped = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithNonce(1UL)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            IMessageHandler<PooledTransactionRequestMessage> firstPeer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();
            IMessageHandler<PooledTransactionRequestMessage> secondPeer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();

            AcceptTxResult rejected = _txPool.SubmitTx(gapped, TxHandlingOptions.None);
            bool known = _txPool.IsKnown(gapped.Hash!);
            AnnounceResult first = _txPool.NotifyAboutTx(gapped.Hash!, firstPeer);
            AnnounceResult second = _txPool.NotifyAboutTx(gapped.Hash!, secondPeer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rejected, Is.EqualTo(AcceptTxResult.NonceGap));
                Assert.That(known, Is.True);
                Assert.That(first, Is.Not.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(second, Is.Not.EqualTo(AnnounceResult.RequestRequired));
            }
        }

        [Test]
        public void A_blob_nonce_gap_is_released_when_the_predecessor_arrives_during_rejection()
        {
            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsTrace.Returns(true);
            _logManager = new OneLoggerLogManager(new ILogger(logger));
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction predecessor = OrdinaryBlobTx(TestItem.PrivateKeyA, 0);
            MempoolTransaction gapped = OrdinaryBlobTx(TestItem.PrivateKeyA, 1);
            List<AcceptTxResult> predecessorResults = [];
            logger.When(l => l.Trace(Arg.Is<string>(line => line.Contains("nonce in future", StringComparison.Ordinal))))
                .Do(_ => predecessorResults.Add(_txPool.SubmitTx(predecessor, TxHandlingOptions.None)));

            AcceptTxResult early = _txPool.SubmitTx(gapped, TxHandlingOptions.None);
            bool stillKnown = _txPool.IsKnown(gapped.Hash!);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(early, Is.EqualTo(AcceptTxResult.NonceGap));
                Assert.That(predecessorResults, Is.EqualTo(new[] { AcceptTxResult.Accepted }));
                Assert.That(stillKnown, Is.False);
            }
        }

        [Test]
        public void A_keyed_blob_frame_does_not_release_an_account_nonce_gap()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, KeyedNonceSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction gapped = OrdinaryBlobTx(TestItem.PrivateKeyA, 1);
            MempoolTransaction keyed = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, nonceKeys: [0xbeef]);

            AcceptTxResult early = _txPool.SubmitTx(gapped, TxHandlingOptions.None);
            AcceptTxResult keyedResult = _txPool.SubmitTx(keyed, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(early, Is.EqualTo(AcceptTxResult.NonceGap));
                Assert.That(keyedResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.IsKnown(gapped.Hash!), Is.True);
            }
        }

        private static MempoolTransaction WithInvalidProof(MempoolTransaction valid)
        {
            MempoolTransaction invalid = CloneFullBlobTransactionWithSameSidecar(valid, 0);
            ShardBlobNetworkWrapper wrapper = valid.NetworkWrapper!;
            return invalid with { NetworkWrapper = wrapper with { Proofs = [(byte)(wrapper.Proofs[0] ^ 1), .. wrapper.Proofs[1..]] } };
        }

        [Test]
        public void should_reject_blob_sender_whose_first_nonce_is_in_the_future()
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction gap = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithNonce(2UL)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .MempoolTestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(gap, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.NonceGap));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingLightBlobTransactionsBySender(), Does.Not.ContainKey((AddressAsKey)TestItem.AddressA));
        }

        [Test]
        public async Task production_view_excludes_a_blob_removed_while_the_producer_is_waiting()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage },
                GetCancunSpecProvider(), txStorage: new BlobTxStorage());
            MempoolTransaction stale = CreateBlobTx(TestItem.PrivateKeyA);
            MempoolTransaction valid = CreateBlobTx(TestItem.PrivateKeyB);
            foreach (MempoolTransaction tx in new[] { stale, valid })
            {
                EnsureSenderBalance(tx.SenderAddress!, UInt256.MaxValue);
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            PendingTransactionsView Read() => _txPool.GetPendingForProduction(_blockTree.Head!.Header, false, UInt256.Zero);
            Assert.That(Read().BlobTransactions, Has.Count.EqualTo(2));

            Task<PendingTransactionsView> read = new(Read);
            Thread producer = new(() => read.RunSynchronously(TaskScheduler.Default)) { IsBackground = true };
            BlobPool().UpdatePool(Substitute.For<IAccountStateProvider>(),
                (in AccountStruct _, EnhancedSortedSet<MempoolTransaction> bucket, ref MempoolTransaction? last, TxDistinctSortedPool.UpdateTransactionDelegate update) =>
                {
                    if (bucket.Min!.Hash != stale.Hash) return;
                    producer.Start();
                    Assert.That(SpinWait.SpinUntil(() => read.IsCompleted || (producer.ThreadState & ThreadState.WaitSleepJoin) != 0,
                        TimeSpan.FromSeconds(10)), Is.True);
                    update(bucket, bucket.Min, changedGasBottleneck: null, last);
                });

            PendingTransactionsView view = await read.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(view.BlobTransactions.Keys, Is.EquivalentTo(new AddressAsKey[] { valid.SenderAddress! }));
        }

        [Test]
        public void should_filter_unready_blob_senders_from_production_view()
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, InMemoryBlobPoolSize = 4 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .MempoolTestObject;
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            UInt256 baseFee = 2.GWei;

            PendingTransactionsView unfiltered = _txPool.GetPendingForProduction(_blockTree.Head!.Header, filterToReadyTx: false, baseFee);
            PendingTransactionsView filtered = _txPool.GetPendingForProduction(_blockTree.Head.Header, filterToReadyTx: true, baseFee);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(unfiltered.BlobTransactions, Does.ContainKey((AddressAsKey)TestItem.AddressA));
                Assert.That(filtered.BlobTransactions, Does.Not.ContainKey((AddressAsKey)TestItem.AddressA));
            }
        }

        [Test]
        public void should_merge_complementary_blob_cell_candidates([Values(true, false)] bool isPersistentStorage)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                BlobCacheSize = 1,
                Size = 10
            };
            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider(), txStorage: new BlobTxStorage());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            MempoolTransaction first = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            MempoolTransaction second = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).MempoolTestObject;

            Assert.That(second.BlobVersionedHashes![0], Is.EqualTo(first.BlobVersionedHashes![0]));
            first = ConvertToSparseBlobTransaction(first, BlobCellMask.FromIndices([1]));
            second = ConvertToSparseBlobTransaction(second, BlobCellMask.FromIndices([3]));

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(first, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(second, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            BlobCellMask requestedMask = BlobCellMask.FromIndices([1, 3]);
            Assert.That(_txPool.TryGetBlobCellsAndProofsV1(first.BlobVersionedHashes![0]!, requestedMask, out BlobCellMask availableMask, out byte[][]? cells, out byte[][]? proofs), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(availableMask, Is.EqualTo(requestedMask));
                Assert.That(cells, Has.Length.EqualTo(requestedMask.Count));
                Assert.That(proofs, Has.Length.EqualTo(requestedMask.Count));
            }
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        public void should_return_unavailable_for_malformed_blob_cell_candidate(bool fullBlobs, bool truncateProofs)
        {
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(GetOsakaSpecProvider(), _blockTree).GetDefaultComparer();
            BlobTxDistinctSortedPool blobPool = new(4, comparer, LimboLogs.Instance);
            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
            byte[] requestedBlobVersionedHash = [.. tx.BlobVersionedHashes![0]!];
            requestedBlobVersionedHash[^1] ^= 1;
            tx.BlobVersionedHashes = [tx.BlobVersionedHashes[0], requestedBlobVersionedHash];
            byte[][] commitments = [wrapper.Commitments[0], wrapper.Commitments[0]];
            byte[] proofs = truncateProofs ? wrapper.Proofs : [.. wrapper.Proofs, .. wrapper.Proofs];

            if (fullBlobs)
            {
                byte[][] blobs = truncateProofs
                    ? [wrapper.Blobs[0], wrapper.Blobs[0]]
                    : wrapper.Blobs;
                tx = tx with { NetworkWrapper = wrapper with { Blobs = blobs, Commitments = commitments, Proofs = proofs } };
            }
            else
            {
                BlobCellMask cellMask = BlobCellMask.FromIndices([1]);
                Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, cellMask, out byte[][] sparseCells), Is.True);
                tx = tx with
                {
                    NetworkWrapper = wrapper with
                    {
                        Blobs = [],
                        Commitments = commitments,
                        Proofs = proofs,
                        CellMask = cellMask,
                        Cells = sparseCells,
                    }
                };
            }

            tx.Transaction.ClearLengthCache();
            Assert.That(blobPool.TryInsert(tx.Hash, ForBlobPool(tx), out _), Is.True);

            bool found = blobPool.TryGetBlobCellsAndProofsV1(
                requestedBlobVersionedHash,
                BlobCellMask.FromIndices([1]),
                out BlobCellMask availableMask,
                out byte[][]? cells,
                out byte[][]? cellProofs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.False);
                Assert.That(availableMask, Is.EqualTo(BlobCellMask.Empty));
                Assert.That(cells, Is.Null);
                Assert.That(cellProofs, Is.Null);
            }
        }

        [Test]
        public void should_not_let_redundant_persistent_candidates_hide_complementary_cells()
        {
            const int redundantCandidateCount = BlobCellMask.CellCount;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = redundantCandidateCount + 1,
                Size = redundantCandidateCount + 1,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using PersistentBlobTxDistinctSortedPool blobPool = new(new BlobTxStorage(), txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            byte[] requestedBlobVersionedHash = template.BlobVersionedHashes![0]!;
            BlobCellMask redundantMask = BlobCellMask.FromIndices([1]);
            BlobCellMask complementaryMask = BlobCellMask.FromIndices([3]);

            for (int i = 0; i < redundantCandidateCount; i++)
            {
                MempoolTransaction candidate = CloneSparseBlobTransaction(template, i, redundantMask);
                Assert.That(blobPool.TryInsert(candidate.Hash, ForBlobPool(candidate), out _), Is.True);
            }

            MempoolTransaction complementaryCandidate = CloneSparseBlobTransaction(template, redundantCandidateCount, complementaryMask);
            Assert.That(blobPool.TryInsert(complementaryCandidate.Hash, ForBlobPool(complementaryCandidate), out _), Is.True);

            BlobCellMask requestedMask = redundantMask | complementaryMask;
            Assert.That(blobPool.TryGetBlobCellsAndProofsV1(
                requestedBlobVersionedHash,
                requestedMask,
                out BlobCellMask availableMask,
                out byte[][]? cells,
                out byte[][]? proofs), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(availableMask, Is.EqualTo(requestedMask));
                Assert.That(cells, Has.Length.EqualTo(requestedMask.Count));
                Assert.That(proofs, Has.Length.EqualTo(requestedMask.Count));
            }
        }

        [Test]
        public void should_return_known_blob_when_no_requested_cells_are_available([Values(true, false)] bool isPersistentStorage)
        {
            _txPool = CreatePool(
                new TxPoolConfig
                {
                    BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                    BlobCacheSize = 1,
                    Size = 10
                },
                GetOsakaSpecProvider(),
                txStorage: new BlobTxStorage());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction sparseTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            sparseTx = ConvertToSparseBlobTransaction(sparseTx, BlobCellMask.FromIndices([1]));
            Assert.That(_txPool.SubmitTx(sparseTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            bool found = _txPool.TryGetBlobCellsAndProofsV1(
                sparseTx.BlobVersionedHashes![0]!,
                BlobCellMask.FromIndices([3]),
                out BlobCellMask availableMask,
                out byte[][]? cells,
                out byte[][]? proofs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.True);
                Assert.That(availableMask, Is.EqualTo(BlobCellMask.Empty));
                Assert.That(cells, Is.Empty);
                Assert.That(proofs, Is.Empty);
            }
        }

        [Test]
        public void should_not_return_sparse_blob_from_persistent_storage_full_blob_lookup()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            BlobCellMask cellMask = BlobCellMask.FromIndices([1]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, cellMask, out byte[][] cells), Is.True);

            byte[][] emptyBlobs = new byte[fullWrapper.Blobs.Length][];
            Array.Fill(emptyBlobs, []);

            MempoolTransaction sparseBlobTx = fullBlobTx with
            {
                NetworkWrapper = fullWrapper with
                {
                    Blobs = [],
                    CellMask = BlobCellMask.Empty,
                    Cells = null,
                }
            };
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.ValidateTxForBlobSampling(sparseBlobTx), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(sparseBlobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.IncompleteBlobData));

            sparseBlobTx = sparseBlobTx with
            {
                NetworkWrapper = fullWrapper with
                {
                    Blobs = emptyBlobs,
                    CellMask = cellMask,
                    Cells = cells,
                }
            };

            Assert.That(_txPool.SubmitTx(sparseBlobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            byte[][] requestedHashes = [sparseBlobTx.BlobVersionedHashes![0]!];
            byte[]?[] blobs = new byte[1][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[1];

            int found = _txPool.TryGetBlobsAndProofsV1(requestedHashes, blobs, proofs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.EqualTo(0));
                Assert.That(blobs[0], Is.Null);
                Assert.That(proofs[0].IsEmpty, Is.True);
            }
        }

        [Test]
        public void should_read_network_form_only_for_a_blob_tx_held_in_storage_alone()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            MempoolTransaction storedTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper cachedSidecar = null!;
            Transaction cachedCanonical = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .With(tx => cachedSidecar = ReplaceBlobSidecar(tx, firstBlobByte: 2))
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
            MempoolTransaction cachedTx = new(cachedCanonical, cachedSidecar);
            Transaction plainTx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyC).TestObject;

            AcceptTxResult storedResult = _txPool.SubmitTx(storedTx, TxHandlingOptions.None);
            AcceptTxResult cachedResult = _txPool.SubmitTx(cachedTx, TxHandlingOptions.None);
            bool cachedFound = _txPool.TryGetPendingBlobCellMaskAndNetworkForm(cachedTx.Hash!, out BlobCellMask cachedMask, out IOwnedReadOnlyList<byte>? cachedForm);
            bool plainFound = _txPool.TryGetPendingBlobCellMaskAndNetworkForm(plainTx.Hash!, out _, out IOwnedReadOnlyList<byte>? plainForm);

            bool storedFound = _txPool.TryGetPendingBlobCellMaskAndNetworkForm(storedTx.Hash!, out BlobCellMask storedMask, out IOwnedReadOnlyList<byte>? networkForm);
            using (networkForm)
            {
                // Decoding puts the transaction in the cache, so a later read is served from memory.
                bool decodedFound = _txPool.TryGetPendingTransaction(storedTx.Hash!, out MempoolTransaction? decoded);
                bool foundAfterDecoding = _txPool.TryGetPendingBlobCellMaskAndNetworkForm(storedTx.Hash!, out _, out IOwnedReadOnlyList<byte>? formAfterDecoding);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(storedResult, Is.EqualTo(AcceptTxResult.Accepted));
                    Assert.That(cachedResult, Is.EqualTo(AcceptTxResult.Accepted));
                    Assert.That(cachedFound, Is.True, "cached");
                    Assert.That(cachedMask.IsFull, Is.True, "cached mask");
                    Assert.That(cachedForm, Is.Null, "cached");
                    Assert.That(plainFound, Is.False, "not in the blob pool");
                    Assert.That(plainForm, Is.Null, "not in the blob pool");
                    Assert.That(storedFound, Is.True, "stored");
                    Assert.That(storedMask.IsFull, Is.True, "stored mask");
                    Assert.That(decodedFound, Is.True);
                    Assert.That(networkForm?.AsSpan().ToArray(),
                        Is.EqualTo(MempoolTxDecoder.Instance.Encode(decoded, RlpBehaviors.SkipTypedWrapping)));
                    Assert.That(foundAfterDecoding, Is.True, "decoded");
                    Assert.That(formAfterDecoding, Is.Null, "decoded");
                }
            }
        }

        [Test]
        public void should_batch_return_blobs_from_cache_and_db()
        {
            // BlobCacheSize = 1: after inserting tx1 and tx2, only tx2 remains in cache.
            // Accessing tx1 via single lookup re-populates it, evicting tx2.
            // Batch lookup then exercises: tx1 from cache, tx2 from DB (TryGetMany).
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            CountingBlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetOsakaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            MempoolTransaction tx1 = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            ShardBlobNetworkWrapper tx2Sidecar = null!;
            Transaction tx2Canonical = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .With(tx => tx2Sidecar = ReplaceBlobSidecar(tx, firstBlobByte: 2))
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
            MempoolTransaction tx2 = new(tx2Canonical, tx2Sidecar);

#pragma warning disable NUnit2045 // Submission must succeed before the cache access changes eviction order.
            Assert.That(tx2.BlobVersionedHashes![0], Is.Not.EqualTo(tx1.BlobVersionedHashes![0]));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(tx1, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(tx2, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // Access tx1 via single lookup — this re-populates tx1 in cache, evicting tx2
            Assert.That(_txPool.TryGetPendingBlobTransaction(tx1.Hash!, out _), Is.True);

            // Now batch lookup: tx1 from cache (just accessed), tx2 from DB
            byte[][] requestedHashes = [tx1.BlobVersionedHashes![0]!, tx2.BlobVersionedHashes![0]!];
            byte[]?[] blobs = new byte[2][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[2];

            int found = _txPool.TryGetBlobsAndProofsV1(requestedHashes, blobs, proofs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.EqualTo(2));
                Assert.That(blobs[0], Is.Not.Null);
                Assert.That(blobs[1], Is.Not.Null);
                Assert.That(proofs[0].Length, Is.EqualTo(Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof));
                Assert.That(proofs[1].Length, Is.EqualTo(Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof));
                Assert.That(blobTxStorage.LastTryGetManyCount, Is.EqualTo(1));
            }
        }

        [Test]
        public void should_accept_sparse_osaka_blob_tx_and_merge_sampled_cells()
        {
            _txPool = CreatePool(
                new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory, Size = 10 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask additionalMask = BlobCellMask.FromIndices([7]);
            BlobCellMask requestedMask = initialMask | additionalMask;
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, initialMask, out byte[][] initialCells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, additionalMask, out byte[][] additionalCells), Is.True);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, requestedMask, out byte[][] mergedCellsExpected), Is.True);

            byte[][] emptyBlobs = new byte[fullWrapper.Blobs.Length][];
            for (int i = 0; i < emptyBlobs.Length; i++)
            {
                emptyBlobs[i] = [];
            }

            MempoolTransaction sparseBlobTx = fullBlobTx with
            {
                NetworkWrapper = fullWrapper with
                {
                    Blobs = emptyBlobs,
                    CellMask = initialMask,
                    Cells = initialCells,
                }
            };

            AcceptTxResult result = _txPool.SubmitTx(sparseBlobTx, TxHandlingOptions.None);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted), result.ToString());
#pragma warning restore NUnit2045
            Assert.That(_txPool.TryGetPendingBlobTransaction(sparseBlobTx.Hash!, out MempoolTransaction? storedSparseBlobTx), Is.True);
            ShardBlobNetworkWrapper storedWrapper = storedSparseBlobTx!.NetworkWrapper!;
#pragma warning disable NUnit2045 // The initial wrapper state is checked before merging additional cells.
            Assert.That(storedWrapper.HasFullBlobs(), Is.False);
#pragma warning restore NUnit2045
            Assert.That(storedWrapper.CellMask, Is.EqualTo(initialMask));
            Assert.That(storedWrapper.Cells, Is.EquivalentTo(initialCells));

            Assert.That(_txPool.MergeBlobCells(sparseBlobTx.Hash!, additionalMask, additionalCells, out BlobCellMask addedMask), Is.EqualTo(BlobCellMergeResult.Accepted));
            Assert.That(addedMask, Is.EqualTo(additionalMask));
            byte[][] duplicateCells = Array.ConvertAll(additionalCells, static cell => new byte[cell.Length]);
            MempoolTransaction? mergedSparseBlobTx;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.MergeBlobCells(sparseBlobTx.Hash!, additionalMask, duplicateCells, out BlobCellMask duplicateMask), Is.EqualTo(BlobCellMergeResult.Accepted));
                Assert.That(duplicateMask, Is.EqualTo(BlobCellMask.Empty));
                Assert.That(_txPool.TryGetPendingBlobTransaction(sparseBlobTx.Hash!, out mergedSparseBlobTx), Is.True);
            }

            ShardBlobNetworkWrapper mergedWrapper = mergedSparseBlobTx!.NetworkWrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(mergedWrapper.CellMask, Is.EqualTo(requestedMask));
                Assert.That(mergedWrapper.Cells, Is.EquivalentTo(mergedCellsExpected));

                Assert.That(_txPool.TryGetBlobCells(sparseBlobTx.Hash!, requestedMask, out BlobCellMask availableMask, out byte[][]? mergedCells), Is.True);
                Assert.That(availableMask, Is.EqualTo(requestedMask));
                Assert.That(mergedCells, Is.EquivalentTo(mergedCellsExpected));
            }
        }

        [Test]
        public void should_merge_cells_after_equivalent_sidecar_rehydration()
        {
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            RehydratingBlobTxDistinctSortedPool blobPool = new(4, comparer, LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = template.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask additionalMask = BlobCellMask.FromIndices([3]);
            MempoolTransaction sparseTx = CloneSparseBlobTransaction(template, 0, initialMask);
#pragma warning disable NUnit2045 // Cell extraction must succeed before the pool setup proceeds.
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, additionalMask, out byte[][] additionalCells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(blobPool.TryInsert(sparseTx.Hash, ForBlobPool(sparseTx), out _), Is.True);
            blobPool.RehydrateOnSecondLookup = true;

#pragma warning disable NUnit2045 // The merge and lookup must succeed before the returned wrapper is accessed.
            Assert.That(
                blobPool.MergeCells(sparseTx.Hash!.ValueHash256, additionalMask, additionalCells),
                Is.EqualTo(BlobCellMergeResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(blobPool.TryGetMempoolTransaction(sparseTx.Hash!.ValueHash256, out MempoolTransaction? merged), Is.True);
            Assert.That(merged!.NetworkWrapper!.CellMask, Is.EqualTo(initialMask | additionalMask));
        }

        [Test]
        public void should_apply_cheap_balance_filter_before_blob_proof_validation()
        {
            _txPool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, Size = 10 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, 1);
            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithValue(2)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
            byte[] invalidProofs = [.. wrapper.Proofs];
            invalidProofs[0] ^= 1;
            tx = tx with { NetworkWrapper = wrapper with { Proofs = invalidProofs } };

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.InsufficientFunds));
        }

        [Test]
        public void should_distinguish_recovery_failure_from_invalid_incoming_cells()
        {
            _txPool = CreatePool(
                new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory, Size = 10 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper ?? throw new AssertionException("Missing wrapper.");
            BlobCellMask initialMask = BlobCellMask.FromIndices([0]);
            BlobCellMask mergeMask = BlobCellMask.FromIndices(Enumerable.Range(1, 63).ToArray());
            if (!BlobCellsHelper.TryGetFlattenedCells(fullWrapper, initialMask, out byte[][] initialCells) ||
                !BlobCellsHelper.TryGetFlattenedCells(fullWrapper, mergeMask, out byte[][] mergeCells))
                throw new AssertionException("Expected cells for both masks.");

            byte[] proofs = [.. fullWrapper.Proofs];
            proofs[^1] ^= 1;
            MempoolTransaction sparse = fullBlobTx with
            {
                NetworkWrapper = fullWrapper with { Blobs = [[]], CellMask = initialMask, Cells = initialCells, Proofs = proofs }
            };

            AcceptTxResult submitted = _txPool.SubmitTx(sparse, TxHandlingOptions.None);
            BlobCellMergeResult merged = _txPool.MergeBlobCells(sparse.Hash ?? throw new AssertionException("Missing hash."), mergeMask, mergeCells);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(submitted, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(merged, Is.EqualTo(BlobCellMergeResult.RecoveryFailed));
            }
        }

        [Test]
        public void should_validate_only_new_cells_when_merging_sparse_blob_cells()
        {
            _txPool = CreatePool(
                new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory, Size = 10 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask mergeMask = BlobCellMask.FromIndices([1, 7]);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, initialMask, out byte[][] initialCells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, mergeMask, out byte[][] mergeCells), Is.True);
            mergeCells[0] = (byte[])mergeCells[0].Clone();
            mergeCells[0][0] ^= 0x01;

            MempoolTransaction sparseBlobTx = fullBlobTx with
            {
                NetworkWrapper = fullWrapper with
                {
                    Blobs = [[]],
                    CellMask = initialMask,
                    Cells = initialCells,
                }
            };

#pragma warning disable NUnit2045 // Submission must succeed before additional cells are merged.
            Assert.That(_txPool.SubmitTx(sparseBlobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.MergeBlobCells(sparseBlobTx.Hash!, mergeMask, mergeCells), Is.EqualTo(BlobCellMergeResult.Accepted));
            Assert.That(_txPool.TryGetBlobCells(sparseBlobTx.Hash!, mergeMask, out BlobCellMask availableMask, out byte[][]? storedCells), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(availableMask, Is.EqualTo(mergeMask));
                Assert.That(storedCells![0], Is.EqualTo(initialCells[0]));
                Assert.That(storedCells[1], Is.EqualTo(mergeCells[1]));
            }
        }

        [Test]
        public void should_reconstruct_full_blob_after_sixty_four_verified_cells(
            [Values(true, false)] bool isPersistentStorage,
            [Values(1, 2)] int blobCount,
            [Values(true, false)] bool cellsArriveBeforeInsertion)
        {
            _txPool = CreatePool(
                new TxPoolConfig
                {
                    BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                    BlobCacheSize = 1,
                    Size = 10
                },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(blobCount: blobCount, spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            int initialCellCount = cellsArriveBeforeInsertion ? BlobCellsHelper.RequiredCellsForRecovery : 32;
            int[] initialIndices = new int[initialCellCount];
            for (int i = 0; i < initialCellCount; i++)
            {
                initialIndices[i] = i * 2;
            }

            BlobCellMask initialMask = BlobCellMask.FromIndices(initialIndices);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, initialMask, out byte[][] initialCells), Is.True);

            byte[][] emptyBlobs = new byte[blobCount][];
            Array.Fill(emptyBlobs, []);
            MempoolTransaction sparseBlobTx = fullBlobTx with
            {
                NetworkWrapper = fullWrapper with
                {
                    Blobs = emptyBlobs,
                    CellMask = initialMask,
                    Cells = initialCells,
                }
            };

            int recoveries = 0;
            _txPool.BlobDataReady += (_, e) => { if (e.Transaction.Hash == sparseBlobTx.Hash) recoveries++; };
            Assert.That(_txPool.SubmitTx(sparseBlobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            if (!cellsArriveBeforeInsertion)
            {
                int[] additionalIndices = new int[32];
                for (int i = 0; i < additionalIndices.Length; i++)
                {
                    additionalIndices[i] = 64 + i * 2;
                }

                BlobCellMask additionalMask = BlobCellMask.FromIndices(additionalIndices);
#pragma warning disable NUnit2045 // Cell extraction must succeed before those cells are merged.
                Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, additionalMask, out byte[][] additionalCells), Is.True);
#pragma warning restore NUnit2045
                Assert.That(_txPool.MergeBlobCells(sparseBlobTx.Hash!, additionalMask, additionalCells), Is.EqualTo(BlobCellMergeResult.Accepted));
                Assert.That(_txPool.MergeBlobCells(sparseBlobTx.Hash!, additionalMask, additionalCells), Is.EqualTo(BlobCellMergeResult.Accepted));
            }

            Assert.That(_txPool.TryGetPendingBlobTransaction(sparseBlobTx.Hash!, out MempoolTransaction? reconstructedTx), Is.True);

            ShardBlobNetworkWrapper reconstructed = reconstructedTx!.NetworkWrapper!;
            Assert.That(TryGetBlobAndProofV1(sparseBlobTx.BlobVersionedHashes![0]!, out byte[] blob, out ReadOnlyMemory<byte> proofs), Is.True);
            IBlobProofsBuilder verifier = IBlobProofsManager.For(ProofVersion.V1);
            ShardBlobNetworkWrapper recomputed = verifier.AllocateWrapper(reconstructed.Blobs);
            verifier.ComputeProofsAndCommitments(recomputed);
            byte[][] recoveredHashes = verifier.ComputeHashes(recomputed);
            MempoolTransaction[] lightBlobTransactions = _txPool.GetPendingLightBlobTransactionsBySender(TestItem.AddressA);
            Assert.That(lightBlobTransactions, Has.Length.EqualTo(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reconstructed.HasFullBlobs(), Is.True);
                Assert.That(recoveries, Is.EqualTo(cellsArriveBeforeInsertion ? 0 : 1));
                Assert.That(reconstructed.Blobs, Is.EqualTo(fullWrapper.Blobs));
                Assert.That(recomputed.Commitments, Is.EqualTo(reconstructed.Commitments));
                Assert.That(recoveredHashes, Is.EqualTo(sparseBlobTx.BlobVersionedHashes));
                Assert.That(reconstructed.CellMask, Is.EqualTo(BlobCellMask.Empty));
                Assert.That(reconstructed.Cells, Is.Null);
                Assert.That(blob, Is.EqualTo(fullWrapper.Blobs[0]));
                Assert.That(proofs.ToArray(), Is.EqualTo(recomputed.GetProofs(0, Ckzg.CellsPerExtBlob).ToArray()));
                Assert.That(lightBlobTransactions[0].GetLength(), Is.EqualTo(fullBlobTx.GetLength()));
            }
        }

        [Test]
        public void should_not_reconstruct_full_blob_after_sixty_three_verified_cells(
            [Values(true, false)] bool isPersistentStorage)
        {
            _txPool = CreatePool(
                new TxPoolConfig
                {
                    BlobsSupport = isPersistentStorage ? BlobsSupportMode.Storage : BlobsSupportMode.InMemory,
                    BlobCacheSize = 1,
                    Size = 10
                },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            int[] cellIndices = new int[BlobCellsHelper.RequiredCellsForRecovery - 1];
            for (int i = 0; i < cellIndices.Length; i++)
            {
                cellIndices[i] = i;
            }

            BlobCellMask cellMask = BlobCellMask.FromIndices(cellIndices);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, cellMask, out byte[][] cells), Is.True);
            MempoolTransaction sparseBlobTx = fullBlobTx with
            {
                NetworkWrapper = fullWrapper with
                {
                    Blobs = [[]],
                    CellMask = cellMask,
                    Cells = cells,
                }
            };

#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(_txPool.SubmitTx(sparseBlobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.TryGetPendingBlobTransaction(sparseBlobTx.Hash!, out MempoolTransaction? storedTx), Is.True);
            ShardBlobNetworkWrapper storedWrapper = storedTx!.NetworkWrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(storedWrapper.HasFullBlobs(), Is.False);
                Assert.That(storedWrapper.CellMask.Count, Is.EqualTo(BlobCellsHelper.RequiredCellsForRecovery - 1));
                Assert.That(storedWrapper.Cells, Has.Length.EqualTo(BlobCellsHelper.RequiredCellsForRecovery - 1));
            }
        }

        [Test]
        public void should_refresh_pending_blob_cell_mask_after_merging_cells_in_persistent_pool()
        {
            _txPool = CreatePool(
                new TxPoolConfig() { BlobsSupport = BlobsSupportMode.Storage, Size = 10 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask additionalMask = BlobCellMask.FromIndices([7]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, additionalMask, out byte[][] additionalCells), Is.True);

            MempoolTransaction sparseBlobTx = ConvertToSparseBlobTransaction(fullBlobTx, initialMask);

#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(_txPool.SubmitTx(sparseBlobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.TryGetPendingBlobCellMask(sparseBlobTx.Hash!, out BlobCellMask lightMask), Is.True);
            Assert.That(lightMask, Is.EqualTo(initialMask));
            Assert.That(_txPool.TryGetPendingBlobCellMetadata(
                sparseBlobTx.Hash!,
                out BlobCellMask metadataMask,
                out int blobCount,
                out int materializationWork), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(metadataMask, Is.EqualTo(initialMask));
                Assert.That(blobCount, Is.EqualTo(sparseBlobTx.BlobVersionedHashes!.Length));
                Assert.That(materializationWork, Is.EqualTo(blobCount * initialMask.Count));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.MergeBlobCells(sparseBlobTx.Hash!, additionalMask, additionalCells), Is.EqualTo(BlobCellMergeResult.Accepted));
                Assert.That(_txPool.TryGetPendingBlobCellMask(sparseBlobTx.Hash!, out lightMask), Is.True);
                Assert.That(lightMask, Is.EqualTo(initialMask | additionalMask));
                Assert.That(_txPool.TryGetPendingBlobCellMetadata(
                    sparseBlobTx.Hash!,
                    out metadataMask,
                    out blobCount,
                    out materializationWork), Is.True);
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(metadataMask, Is.EqualTo(initialMask | additionalMask));
                Assert.That(blobCount, Is.EqualTo(sparseBlobTx.BlobVersionedHashes!.Length));
                Assert.That(materializationWork, Is.EqualTo(blobCount * (initialMask | additionalMask).Count));
            }
        }

        [Test]
        public void should_reconstruct_blob_when_new_columns_need_regenerated_proofs([Values] bool matchingCommitment)
        {
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            BlobTxDistinctSortedPool blobPool = new(10, comparer, LimboLogs.Instance);
            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = transaction.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices(Enumerable.Range(0, 32).ToArray());
            BlobCellMask updateMask = BlobCellMask.FromIndices(Enumerable.Range(32, 32).ToArray());
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, updateMask, out byte[][] updateCells), Is.True);

            transaction = ConvertToSparseBlobTransaction(transaction, initialMask);
            ShardBlobNetworkWrapper sparseWrapper = transaction.NetworkWrapper!;
            byte[] cachedProofs = sparseWrapper.Proofs.ToArray();
            for (int blob = 0; blob < sparseWrapper.Commitments.Length; blob++)
            {
                int offset = (blob * Ckzg.CellsPerExtBlob + 32) * Ckzg.BytesPerProof;
                cachedProofs.AsSpan(offset, 32 * Ckzg.BytesPerProof).Clear();
            }
            ShardBlobNetworkWrapper retainedWrapper = sparseWrapper with { Proofs = cachedProofs };
            transaction = transaction with { NetworkWrapper = retainedWrapper };
#pragma warning disable NUnit2045 // The merge requires an inserted transaction.
            Assert.That(blobPool.TryInsert(transaction.Hash!, ForBlobPool(transaction), out _), Is.True);
#pragma warning restore NUnit2045

            if (!matchingCommitment)
            {
                byte[] differentCell = updateCells[0].ToArray();
                differentCell[^1] ^= 1;
                updateCells[0] = differentCell;
            }

            BlobCellMergeResult result = blobPool.MergeCells(transaction.Hash!.ValueHash256, updateMask, updateCells);
            Assert.That(blobPool.TryGetMempoolTransaction(transaction.Hash!.ValueHash256, out MempoolTransaction? recovered), Is.True);
            ShardBlobNetworkWrapper recoveredWrapper = recovered!.NetworkWrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(matchingCommitment ? BlobCellMergeResult.Accepted : BlobCellMergeResult.InvalidCells));
                if (matchingCommitment)
                {
                    Assert.That(recoveredWrapper.Blobs, Is.EqualTo(fullWrapper.Blobs));
                    Assert.That(recoveredWrapper.Proofs, Is.EqualTo(fullWrapper.Proofs));
                }
                else
                {
                    Assert.That(recoveredWrapper, Is.SameAs(retainedWrapper));
                    Assert.That(recoveredWrapper.Proofs, Is.SameAs(cachedProofs));
                }
            }
        }

        [Test]
        public void should_merge_cells_with_independent_proofs_below_recovery_threshold()
        {
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            BlobTxDistinctSortedPool blobPool = new(10, comparer, LimboLogs.Instance);
            MempoolTransaction transaction = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = transaction.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([7]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, updateMask, out byte[][] updateCells), Is.True);
            transaction = ConvertToSparseBlobTransaction(transaction, initialMask);
            ShardBlobNetworkWrapper sparseWrapper = transaction.NetworkWrapper!;
            byte[] cachedProofs = sparseWrapper.Proofs.ToArray();
            for (int blobIndex = 0; blobIndex < sparseWrapper.Commitments.Length; blobIndex++)
            {
                int offset = (blobIndex * Ckzg.CellsPerExtBlob + 7) * Ckzg.BytesPerProof;
                cachedProofs.AsSpan(offset, Ckzg.BytesPerProof).Clear();
            }

            transaction = transaction with { NetworkWrapper = sparseWrapper with { Proofs = cachedProofs } };
#pragma warning disable NUnit2045 // The merge requires an inserted transaction.
            Assert.That(blobPool.TryInsert(transaction.Hash!, ForBlobPool(transaction), out _), Is.True);
#pragma warning restore NUnit2045
            BlobCellMergeResult result = blobPool.MergeCells(transaction.Hash!.ValueHash256, updateMask, updateCells, out BlobCellMask addedMask, out _, fullWrapper.Proofs);
            Assert.That(blobPool.TryGetMempoolTransaction(transaction.Hash!.ValueHash256, out MempoolTransaction? pooled), Is.True);
            ShardBlobNetworkWrapper retained = pooled!.NetworkWrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(BlobCellMergeResult.Accepted));
                Assert.That(addedMask, Is.EqualTo(updateMask));
                Assert.That(retained.CellMask, Is.EqualTo(initialMask | updateMask));
                Assert.That(retained.Proofs, Is.EqualTo(fullWrapper.Proofs));
                Assert.That(BlobCellsHelper.ValidateCells(retained), Is.True);
            }
        }

        [Test]
        public async Task should_persist_latest_sparse_blob_update_when_writes_complete_out_of_order(
            [Values(true, false)] bool firstWriteFails)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using BlockingBlobTxStorage storage = new(firstWriteFails ? 1 : 0);
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask firstUpdateMask = BlobCellMask.FromIndices([3]);
            BlobCellMask secondUpdateMask = BlobCellMask.FromIndices([5]);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, firstUpdateMask, out byte[][] firstUpdateCells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, secondUpdateMask, out byte[][] secondUpdateCells), Is.True);

            fullBlobTx = ConvertToSparseBlobTransaction(fullBlobTx, initialMask);
            Assert.That(blobPool.TryInsert(fullBlobTx.Hash, ForBlobPool(fullBlobTx), out _), Is.True);

            Task<BlobCellMergeResult> firstUpdate = RunOnDedicatedThread(() => blobPool.MergeCells(fullBlobTx.Hash!.ValueHash256, firstUpdateMask, firstUpdateCells));
            Assert.That(storage.WaitForFirstUpdate(TimeSpan.FromSeconds(5)), Is.True);
            try
            {
                Task<BlobCellMergeResult> secondUpdate = RunOnDedicatedThread(() =>
                    blobPool.MergeCells(fullBlobTx.Hash!.ValueHash256, secondUpdateMask, secondUpdateCells));
                Assert.That(
                    await secondUpdate.WaitAsync(TimeSpan.FromSeconds(5)),
                    Is.EqualTo(BlobCellMergeResult.Accepted));
            }
            finally
            {
                storage.ReleaseFirstUpdate();
            }

#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(await firstUpdate, Is.EqualTo(BlobCellMergeResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(storage.TryGet(fullBlobTx.Hash!.ValueHash256, fullBlobTx.Transaction.SenderAddress!, fullBlobTx.Timestamp, out MempoolTransaction? storedTx), Is.True);
            ShardBlobNetworkWrapper storedWrapper = storedTx!.NetworkWrapper!;
            Assert.That(storedWrapper.CellMask, Is.EqualTo(initialMask | firstUpdateMask | secondUpdateMask));
        }

        [Test]
        public async Task should_read_pending_sparse_update_before_stale_storage_after_cache_eviction()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using BlockingBlobTxStorage storage = new();
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = template.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, updateMask, out byte[][] updateCells), Is.True);
            MempoolTransaction sparseTx = CloneSparseBlobTransaction(template, 0, initialMask);
            Assert.That(blobPool.TryInsert(sparseTx.Hash, ForBlobPool(sparseTx), out _), Is.True);

            Task<BlobCellMergeResult> update = RunOnDedicatedThread(() => blobPool.MergeCells(sparseTx.Hash!.ValueHash256, updateMask, updateCells));
            Assert.That(storage.WaitForFirstUpdate(TimeSpan.FromSeconds(5)), Is.True);
            try
            {
                MempoolTransaction cacheEvictor = CloneFullBlobTransaction(template, 1, firstBlobByte: 1);
                Task<bool> insert = RunOnDedicatedThread(() => blobPool.TryInsert(cacheEvictor.Hash, ForBlobPool(cacheEvictor), out _));
                Assert.That(await insert.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
                MempoolTransaction? latestTx = null;
                Task<bool> lookup = RunOnDedicatedThread(() => blobPool.TryGetMempoolTransaction(sparseTx.Hash!.ValueHash256, out latestTx));
#pragma warning disable NUnit2045 // The asynchronous lookup must succeed before its returned transaction is dereferenced.
                Assert.That(await lookup.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
#pragma warning restore NUnit2045
                Assert.That(
                    latestTx!.NetworkWrapper!.CellMask,
                    Is.EqualTo(initialMask | updateMask));
            }
            finally
            {
                storage.ReleaseFirstUpdate();
            }

            Assert.That(await update, Is.EqualTo(BlobCellMergeResult.Accepted));
        }

        [Test]
        public async Task should_retry_sparse_blob_update_after_immediate_storage_retries_fail()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            ManualTimeProvider timeProvider = new();
            using BlockingBlobTxStorage storage = new(failedUpdateCount: 2);
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance, timeProvider);
            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask firstUpdateMask = BlobCellMask.FromIndices([3]);
            BlobCellMask secondUpdateMask = BlobCellMask.FromIndices([5]);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, firstUpdateMask, out byte[][] firstUpdateCells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, secondUpdateMask, out byte[][] secondUpdateCells), Is.True);
            fullBlobTx = ConvertToSparseBlobTransaction(fullBlobTx, initialMask);
            Assert.That(blobPool.TryInsert(fullBlobTx.Hash, ForBlobPool(fullBlobTx), out _), Is.True);

            Task<BlobCellMergeResult> update = RunOnDedicatedThread(() =>
                blobPool.MergeCells(fullBlobTx.Hash!.ValueHash256, firstUpdateMask, firstUpdateCells));
#pragma warning disable NUnit2045 // Completion must be confirmed before inspecting or advancing the operation.
            Assert.That(storage.WaitForFirstUpdate(TimeSpan.FromSeconds(5)), Is.True);
#pragma warning restore NUnit2045
            Assert.That(
                blobPool.MergeCells(fullBlobTx.Hash!.ValueHash256, secondUpdateMask, secondUpdateCells),
                Is.EqualTo(BlobCellMergeResult.Accepted));
            storage.ReleaseFirstUpdate();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await update, Is.EqualTo(BlobCellMergeResult.Accepted));
                Assert.That(storage.WaitForSuccessfulUpdate(TimeSpan.FromMilliseconds(100)), Is.False);
            }

            timeProvider.AdvanceAndFireTimer(TimeSpan.FromSeconds(1));
#pragma warning disable NUnit2045 // The update must complete before checking persisted storage.
            Assert.That(storage.WaitForSuccessfulUpdate(TimeSpan.FromSeconds(1)), Is.True);
#pragma warning restore NUnit2045

            Assert.That(storage.TryGet(fullBlobTx.Hash!.ValueHash256, fullBlobTx.Transaction.SenderAddress!, fullBlobTx.Timestamp, out MempoolTransaction? storedTx), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    storedTx!.NetworkWrapper!.CellMask,
                    Is.EqualTo(initialMask | firstUpdateMask | secondUpdateMask));
                Assert.That(storage.ReplaceDeleteBatchSizes, Is.EqualTo(new[] { 0, 0, 0 }));
            }
        }

        [Test]
        public void should_evict_sparse_blob_update_when_persistence_retry_capacity_is_exhausted()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using PersistentBlobTxDistinctSortedPool blobPool = new(
                new FailingBlobTxUpdateStorage(),
                txPoolConfig,
                comparer,
                LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = template.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, updateMask, out byte[][] updateCells), Is.True);
            MempoolTransaction retainedTx = CloneSparseBlobTransaction(template, 0, initialMask);
            MempoolTransaction excessTx = CloneSparseBlobTransaction(template, 1, initialMask);
#pragma warning disable NUnit2045 // Insertion must succeed before cells are merged into the inserted transactions.
            Assert.That(blobPool.TryInsert(retainedTx.Hash, ForBlobPool(retainedTx), out _), Is.True);
#pragma warning restore NUnit2045
            Assert.That(blobPool.TryInsert(excessTx.Hash, ForBlobPool(excessTx), out _), Is.True);

            Assert.That(
                blobPool.MergeCells(retainedTx.Hash!.ValueHash256, updateMask, updateCells),
                Is.EqualTo(BlobCellMergeResult.Accepted));
            Assert.That(
                blobPool.MergeCells(excessTx.Hash!.ValueHash256, updateMask, updateCells),
                Is.EqualTo(BlobCellMergeResult.Accepted));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobPool.TryGetValue(retainedTx.Hash!.ValueHash256, out _), Is.True);
                Assert.That(blobPool.TryGetValue(excessTx.Hash!.ValueHash256, out _), Is.False);
            }
        }

        [Test]
        public void should_not_evict_same_hash_replacement_for_stale_unpersistable_update()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using InterceptingPersistentBlobTxDistinctSortedPool blobPool = new(
                new FailingBlobTxUpdateStorage(),
                txPoolConfig,
                comparer,
                LimboLogs.Instance,
                new ManualTimeProvider());
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = template.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, updateMask, out byte[][] updateCells), Is.True);
            MempoolTransaction retainedTx = CloneSparseBlobTransaction(template, 0, initialMask);
            MempoolTransaction replacementTx = CloneSparseBlobTransaction(template, 1, initialMask);
#pragma warning disable NUnit2045 // Insertion must succeed before cells are merged into the inserted transaction.
            Assert.That(blobPool.TryInsert(retainedTx.Hash, ForBlobPool(retainedTx), out _), Is.True);
#pragma warning restore NUnit2045
            Assert.That(blobPool.TryInsert(replacementTx.Hash, ForBlobPool(replacementTx), out _), Is.True);
            Assert.That(
                blobPool.MergeCells(retainedTx.Hash!.ValueHash256, updateMask, updateCells),
                Is.EqualTo(BlobCellMergeResult.Accepted));

            blobPool.InterceptNextUpdate(replacementTx.Hash!.ValueHash256, () =>
            {
#pragma warning disable NUnit2045 // Removal must succeed before reinserting the replacement.
                Assert.That(blobPool.TryRemove(replacementTx.Hash!.ValueHash256), Is.True);
#pragma warning restore NUnit2045
                Assert.That(blobPool.TryInsert(replacementTx.Hash, ForBlobPool(replacementTx), out _), Is.True);
            });

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    blobPool.MergeCells(replacementTx.Hash!.ValueHash256, updateMask, updateCells),
                    Is.EqualTo(BlobCellMergeResult.Accepted));
                Assert.That(blobPool.TryGetValue(replacementTx.Hash!.ValueHash256, out _), Is.True);
            }
        }

        [Test]
        public async Task should_converge_removal_during_in_flight_sparse_blob_update()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using BlockingBlobTxStorage storage = new();
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, updateMask, out byte[][] updateCells), Is.True);
            fullBlobTx = ConvertToSparseBlobTransaction(fullBlobTx, initialMask);
            Assert.That(blobPool.TryInsert(fullBlobTx.Hash, ForBlobPool(fullBlobTx), out _), Is.True);

            Task<BlobCellMergeResult> update = RunOnDedicatedThread(() => blobPool.MergeCells(fullBlobTx.Hash!.ValueHash256, updateMask, updateCells));
            Assert.That(storage.WaitForFirstUpdate(TimeSpan.FromSeconds(5)), Is.True);
            IAccountStateProvider accounts = Substitute.For<IAccountStateProvider>();
            Task<bool> removal = RunOnDedicatedThread(() =>
            {
                blobPool.UpdatePoolForRevalidation(accounts, RemoveAllTransactions);
                return true;
            });
            try
            {
                await removal.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(blobPool.TryFlushPendingRevalidationDeletes(), Is.False);
            }
            finally
            {
                storage.ReleaseFirstUpdate();
            }

            BlobCellMergeResult updated = await update;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(updated, Is.EqualTo(BlobCellMergeResult.Accepted));
                Assert.That(blobPool.Count, Is.Zero);
                Assert.That(blobPool.TryFlushPendingRevalidationDeletes(), Is.True);
                Assert.That(storage.WaitForDelete(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(storage.TryGet(
                    fullBlobTx.Hash!.ValueHash256,
                    fullBlobTx.SenderAddress!,
                    fullBlobTx.Timestamp,
                    out _), Is.False);
            }
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(true, true, false)]
        [TestCase(true, true, true)]
        public async Task should_apply_pending_removal_before_same_hash_reinsertion(
            bool changeTimestamp,
            bool failReinsertion,
            bool removeAfterFailedReinsertion)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                Size = 10
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            ManualTimeProvider timeProvider = new();
            using BlockingBlobTxStorage storage = new(failedDeleteCount: failReinsertion ? 3 : 2);
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance, timeProvider);
            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, updateMask, out byte[][] updateCells), Is.True);
            fullBlobTx = ConvertToSparseBlobTransaction(fullBlobTx, initialMask);
            UInt256 removedTimestamp = fullBlobTx.Timestamp;
            Assert.That(blobPool.TryInsert(fullBlobTx.Hash, ForBlobPool(fullBlobTx), out _), Is.True);

            Task<BlobCellMergeResult> update = RunOnDedicatedThread(() =>
                blobPool.MergeCells(fullBlobTx.Hash!.ValueHash256, updateMask, updateCells));
            Assert.That(storage.WaitForFirstUpdate(TimeSpan.FromSeconds(5)), Is.True);
            Task<bool> removal = RunOnDedicatedThread(() => blobPool.TryRemove(fullBlobTx.Hash!.ValueHash256));
            try
            {
                Assert.That(await removal.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            }
            finally
            {
                storage.ReleaseFirstUpdate();
            }

            Assert.That(await update, Is.EqualTo(BlobCellMergeResult.Accepted));
            if (changeTimestamp)
            {
                fullBlobTx.Timestamp = removedTimestamp + 1;
            }

            if (failReinsertion)
            {
                Assert.That(
                    () => blobPool.TryInsert(fullBlobTx.Hash, ForBlobPool(fullBlobTx), out _),
                    Throws.TypeOf<InvalidOperationException>());
                if (removeAfterFailedReinsertion)
                {
                    Assert.That(blobPool.TryRemove(fullBlobTx.Hash!.ValueHash256), Is.True);
                }
            }
            else
            {
                Assert.That(blobPool.TryInsert(fullBlobTx.Hash, ForBlobPool(fullBlobTx), out _), Is.True);
            }

            // Advance beyond the maximum backoff so every pending retry is due.
            timeProvider.AdvanceAndFireTimer(TimeSpan.FromMinutes(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    storage.WaitForSuccessfulDeletes(removeAfterFailedReinsertion ? 2 : 1, TimeSpan.FromSeconds(5)),
                    Is.True);
                if (failReinsertion && !removeAfterFailedReinsertion)
                {
                    Assert.That(SpinWait.SpinUntil(
                        () => storage.TryGet(
                            fullBlobTx.Hash!.ValueHash256,
                            fullBlobTx.SenderAddress!,
                            fullBlobTx.Timestamp,
                            out _),
                        TimeSpan.FromSeconds(5)), Is.True);
                }

                Assert.That(storage.TryGet(
                    fullBlobTx.Hash!.ValueHash256,
                    fullBlobTx.SenderAddress!,
                    fullBlobTx.Timestamp,
                    out _), Is.EqualTo(!removeAfterFailedReinsertion));
                if (changeTimestamp)
                {
                    Assert.That(storage.TryGet(
                        fullBlobTx.Hash!.ValueHash256,
                        fullBlobTx.SenderAddress!,
                        removedTimestamp,
                        out _), Is.False);
                }

                Assert.That(storage.ReplaceDeleteBatchSizes, Does.Contain(1));
                if (changeTimestamp && failReinsertion && removeAfterFailedReinsertion)
                {
                    Assert.That(storage.DeleteBatchSizes, Does.Contain(2));
                }
            }
        }

        [Test]
        public async Task should_not_cache_stale_persistent_read_over_newer_cell_merge()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using BlockingReadBlobTxStorage storage = new();
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask additionalMask = BlobCellMask.FromIndices([3]);
            MempoolTransaction sparseTx = CloneSparseBlobTransaction(template, 0, initialMask);
#pragma warning disable NUnit2045 // Cell extraction must succeed before the pool setup proceeds.
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(
                template.NetworkWrapper!,
                additionalMask,
                out byte[][] additionalCells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(blobPool.TryInsert(sparseTx.Hash, ForBlobPool(sparseTx), out _), Is.True);

            MempoolTransaction firstEvictor = CloneFullBlobTransaction(template, 1, firstBlobByte: 1);
            Assert.That(blobPool.TryInsert(firstEvictor.Hash, ForBlobPool(firstEvictor), out _), Is.True);
            storage.BlockNextRead();
            Task firstRead = RunOnDedicatedThread(() => blobPool.TryGetBlobCellsAndProofsV1(
                sparseTx.BlobVersionedHashes![0]!,
                initialMask,
                out _,
                out _,
                out _));
            Assert.That(storage.WaitForBlockedRead(TimeSpan.FromSeconds(5)), Is.True);
            try
            {
                Assert.That(
                    blobPool.MergeCells(sparseTx.Hash!.ValueHash256, additionalMask, additionalCells),
                    Is.EqualTo(BlobCellMergeResult.Accepted));
                MempoolTransaction secondEvictor = CloneFullBlobTransaction(template, 2, firstBlobByte: 2);
                Assert.That(blobPool.TryInsert(secondEvictor.Hash, ForBlobPool(secondEvictor), out _), Is.True);
            }
            finally
            {
                storage.ReleaseBlockedRead();
            }

            await firstRead;
            BlobCellMask requestedMask = initialMask | additionalMask;
            Assert.That(blobPool.TryGetBlobCellsAndProofsV1(
                sparseTx.BlobVersionedHashes![0]!,
                requestedMask,
                out BlobCellMask availableMask,
                out byte[][]? cells,
                out byte[][]? proofs), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(availableMask, Is.EqualTo(requestedMask));
                Assert.That(cells, Has.Length.EqualTo(requestedMask.Count));
                Assert.That(proofs, Has.Length.EqualTo(requestedMask.Count));
            }
        }

        [Test]
        public async Task should_not_hold_pool_lock_while_loading_transaction_for_cell_merge()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using BlockingReadBlobTxStorage storage = new();
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask updateMask = BlobCellMask.FromIndices([3]);
            MempoolTransaction sparseTx = CloneSparseBlobTransaction(template, 0, initialMask);
#pragma warning disable NUnit2045 // Cell extraction must succeed before the pool setup proceeds.
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(
                template.NetworkWrapper!,
                updateMask,
                out byte[][] updateCells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(blobPool.TryInsert(sparseTx.Hash, ForBlobPool(sparseTx), out _), Is.True);
            MempoolTransaction cacheEvictor = CloneFullBlobTransaction(template, 1, firstBlobByte: 1);
            Assert.That(blobPool.TryInsert(cacheEvictor.Hash, ForBlobPool(cacheEvictor), out _), Is.True);

            storage.BlockNextRead();
            Task<BlobCellMergeResult> merge = RunOnDedicatedThread(() =>
                blobPool.MergeCells(sparseTx.Hash!.ValueHash256, updateMask, updateCells));
            Assert.That(storage.WaitForBlockedRead(TimeSpan.FromSeconds(5)), Is.True);
            using ManualResetEventSlim lookupCompleted = new();
            Task<bool> concurrentLookup = RunOnDedicatedThread(() =>
            {
                try
                {
                    return blobPool.TryGetValue(cacheEvictor.Hash!.ValueHash256, out _);
                }
                finally
                {
                    lookupCompleted.Set();
                }
            });
            bool lookupCompletedBeforeRelease;
            try
            {
                lookupCompletedBeforeRelease = lookupCompleted.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                storage.ReleaseBlockedRead();
            }

            await Task.WhenAll(merge, concurrentLookup);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lookupCompletedBeforeRelease, Is.True);
                Assert.That(await concurrentLookup, Is.True);
                Assert.That(await merge, Is.EqualTo(BlobCellMergeResult.Accepted));
            }
        }

        [Test]
        public async Task should_not_return_or_restore_sidecar_free_record_after_concurrent_removal([Values] bool legacyRecord)
        {
            (BlockingReadBlobTxStorage storage, PersistentBlobTxDistinctSortedPool blobPool, MempoolTransaction storedTx) =
                CreatePersistentBlobPoolWithBlockingReadStorage();
            using (storage)
            using (blobPool)
            {
                if (legacyRecord)
                {
                    storage.RemoveWithoutBlobs(storedTx.Hash);
                    storage.BlockNextRead();
                }
                else
                {
                    storage.BlockNextElidedRead();
                }

                Task<bool> staleRead = RunOnDedicatedThread(() =>
                    blobPool.TryGetValueWithoutBlobs(storedTx.Hash!.ValueHash256, out _));
                Assert.That(storage.WaitForBlockedRead(TimeSpan.FromSeconds(5)), Is.True);
                Task<bool>? duplicateRead = null;
                if (legacyRecord)
                {
                    duplicateRead = RunOnDedicatedThread(() =>
                        blobPool.TryGetValueWithoutBlobs(storedTx.Hash!.ValueHash256, out _));
#pragma warning disable NUnit2045 // The synchronization checkpoint must be reached before awaiting the duplicate read.
                    Assert.That(storage.WaitForSecondElidedRead(TimeSpan.FromSeconds(5)), Is.True);
#pragma warning restore NUnit2045
                    Assert.That(await duplicateRead.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
                    Assert.That(storage.FullReadCount, Is.EqualTo(1));
                }

                try
                {
                    Assert.That(blobPool.TryRemove(storedTx.Hash!.ValueHash256), Is.True);
                }
                finally
                {
                    storage.ReleaseBlockedRead();
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(await staleRead, Is.False);
                    Assert.That(storage.ContainsWithoutBlobs(storedTx.Hash), Is.False);
                }
            }
        }

        [Test]
        public async Task should_not_block_concurrent_legacy_sidecar_read()
        {
            (BlockingReadBlobTxStorage storage, PersistentBlobTxDistinctSortedPool blobPool, MempoolTransaction storedTx) =
                CreatePersistentBlobPoolWithBlockingReadStorage();
            using (storage)
            using (blobPool)
            {
                storage.RemoveWithoutBlobs(storedTx.Hash);
                storage.BlockNextRead();

                Task<bool> firstRead = RunOnDedicatedThread(() =>
                    blobPool.TryGetValueWithoutBlobs(storedTx.Hash!.ValueHash256, out _));
                Assert.That(storage.WaitForBlockedRead(TimeSpan.FromSeconds(5)), Is.True);
                Task<bool> duplicateRead = RunOnDedicatedThread(() =>
                    blobPool.TryGetValueWithoutBlobs(storedTx.Hash!.ValueHash256, out _));
                try
                {
#pragma warning disable NUnit2045 // The synchronization checkpoint must be reached before awaiting the duplicate read.
                    Assert.That(storage.WaitForSecondElidedRead(TimeSpan.FromSeconds(5)), Is.True);
#pragma warning restore NUnit2045
                    Assert.That(await duplicateRead.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
                    Assert.That(storage.FullReadCount, Is.EqualTo(1));
                }
                finally
                {
                    storage.ReleaseBlockedRead();
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(await firstRead, Is.True);
                    Assert.That(storage.FullReadCount, Is.EqualTo(1));
                }
            }
        }

        [Test]
        public async Task should_not_accept_stale_persistent_read_after_same_hash_replacement([Values] bool loadFullTransaction)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using BlockingReadBlobTxStorage storage = new();
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            MempoolTransaction original = CloneSparseBlobTransaction(template, 0, initialMask);
            Assert.That(blobPool.TryInsert(original.Hash, ForBlobPool(original), out _), Is.True);
            MempoolTransaction firstEvictor = CloneFullBlobTransaction(template, 1, firstBlobByte: 1);
            Assert.That(blobPool.TryInsert(firstEvictor.Hash, ForBlobPool(firstEvictor), out _), Is.True);

            storage.BlockNextRead();
            Task<bool> staleRead = RunOnDedicatedThread(() => loadFullTransaction
                ? blobPool.TryGetMempoolTransaction(original.Hash!.ValueHash256, out _)
                : blobPool.TryGetCells(original.Hash!.ValueHash256, initialMask, out _, out _));
            Assert.That(storage.WaitForBlockedRead(TimeSpan.FromSeconds(5)), Is.True);
            byte replacementFirstByte;
            try
            {
                Assert.That(blobPool.TryRemove(original.Hash!.ValueHash256), Is.True);
                MempoolTransaction replacement = CloneSparseBlobTransaction(template, 0, initialMask);
                ShardBlobNetworkWrapper replacementWrapper = replacement.NetworkWrapper!;
                byte[][] replacementCells = new byte[replacementWrapper.Cells!.Length][];
                for (int i = 0; i < replacementCells.Length; i++)
                {
                    replacementCells[i] = [.. replacementWrapper.Cells[i]];
                }
                replacementCells[0][0] ^= 0xff;
                replacementFirstByte = replacementCells[0][0];
                replacement = replacement with { NetworkWrapper = replacementWrapper with { Cells = replacementCells } };
#pragma warning disable NUnit2045 // The replacement hash precondition is checked before insertion.
                Assert.That(replacement.Hash, Is.EqualTo(original.Hash));
#pragma warning restore NUnit2045
                Assert.That(blobPool.TryInsert(replacement.Hash, ForBlobPool(replacement), out _), Is.True);
                MempoolTransaction secondEvictor = CloneFullBlobTransaction(template, 2, firstBlobByte: 2);
                Assert.That(blobPool.TryInsert(secondEvictor.Hash, ForBlobPool(secondEvictor), out _), Is.True);
            }
            finally
            {
                storage.ReleaseBlockedRead();
            }

#pragma warning disable NUnit2045 // The cell lookup must succeed before its returned array is indexed.
            Assert.That(await staleRead, Is.False);
#pragma warning restore NUnit2045
            Assert.That(blobPool.TryGetCells(
                original.Hash!.ValueHash256,
                initialMask,
                out _,
                out byte[][]? replacementResult), Is.True);
            Assert.That(replacementResult![0][0], Is.EqualTo(replacementFirstByte));
        }

        [Test]
        public async Task should_not_return_stale_persistent_batch_read_after_removal()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using BlockingReadBlobTxStorage storage = new();
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            MempoolTransaction storedTx = CloneFullBlobTransaction(template, 0, firstBlobByte: 0);
            Assert.That(blobPool.TryInsert(storedTx.Hash, ForBlobPool(storedTx), out _), Is.True);
            MempoolTransaction cacheEvictor = CloneFullBlobTransaction(template, 1, firstBlobByte: 1);
            Assert.That(blobPool.TryInsert(cacheEvictor.Hash, ForBlobPool(cacheEvictor), out _), Is.True);
            byte[][] requestedHashes = [storedTx.BlobVersionedHashes![0]!];
            byte[]?[] blobs = new byte[1][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[1];
            int found = -1;

            storage.BlockNextRead();
            Task batchRead = RunOnDedicatedThread(() => found = blobPool.TryGetBlobsAndProofsV1(requestedHashes, blobs, proofs));
            Assert.That(storage.WaitForBlockedRead(TimeSpan.FromSeconds(5)), Is.True);
            try
            {
                Assert.That(blobPool.TryRemove(storedTx.Hash, out _), Is.True);
            }
            finally
            {
                storage.ReleaseBlockedRead();
            }

            await batchRead;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.Zero);
                Assert.That(blobs[0], Is.Null);
                Assert.That(proofs[0].IsEmpty, Is.True);
            }
        }

        [Test]
        public async Task should_fall_back_to_second_persistent_candidate_after_first_is_removed()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            using BlockingReadBlobTxStorage storage = new();
            using PersistentBlobTxDistinctSortedPool blobPool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            MempoolTransaction first = CloneFullBlobTransactionWithSameSidecar(template, 0);
            MempoolTransaction second = CloneFullBlobTransactionWithSameSidecar(template, 1);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobPool.TryInsert(first.Hash, ForBlobPool(first), out _), Is.True);
                Assert.That(blobPool.TryInsert(second.Hash, ForBlobPool(second), out _), Is.True);
            }
            System.Reflection.FieldInfo cacheField = typeof(PersistentBlobTxDistinctSortedPool).GetField(
                "_blobTxCache",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            ((Nethermind.Core.Caching.LruCache<ValueHash256, MempoolTransaction>)cacheField.GetValue(blobPool)!).Clear();
            byte[][] requestedHashes = [template.BlobVersionedHashes![0]!];
            byte[]?[] blobs = new byte[1][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[1];

            storage.BlockNextRead();
            Task<int> read = RunOnDedicatedThread(() => blobPool.TryGetBlobsAndProofsV1(requestedHashes, blobs, proofs));
            Assert.That(storage.WaitForBlockedRead(TimeSpan.FromSeconds(5)), Is.True);
            try
            {
                Assert.That(blobPool.TryRemove(first.Hash!.ValueHash256), Is.True);
            }
            finally
            {
                storage.ReleaseBlockedRead();
            }

            Assert.That(await read, Is.EqualTo(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(blobs[0], Is.EqualTo(second.NetworkWrapper!.Blobs[0]));
                Assert.That(proofs[0].Length, Is.EqualTo(Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof));
            }
        }

        [Test]
        public void should_reject_invalid_sparse_cells_merge()
        {
            _txPool = CreatePool(
                new TxPoolConfig() { BlobsSupport = BlobsSupportMode.InMemory, Size = 10 },
                GetOsakaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction fullBlobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            ShardBlobNetworkWrapper fullWrapper = fullBlobTx.NetworkWrapper!;
            BlobCellMask initialMask = BlobCellMask.FromIndices([1]);
            BlobCellMask additionalMask = BlobCellMask.FromIndices([7]);
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, initialMask, out byte[][] initialCells), Is.True);
#pragma warning restore NUnit2045
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, additionalMask, out byte[][] invalidCells), Is.True);

            invalidCells[0] = (byte[])invalidCells[0].Clone();
            invalidCells[0][0] ^= 0x01;

            byte[][] emptyBlobs = new byte[fullWrapper.Blobs.Length][];
            for (int i = 0; i < emptyBlobs.Length; i++)
            {
                emptyBlobs[i] = [];
            }

            MempoolTransaction sparseBlobTx = fullBlobTx with
            {
                NetworkWrapper = fullWrapper with
                {
                    Blobs = emptyBlobs,
                    CellMask = initialMask,
                    Cells = initialCells,
                }
            };

#pragma warning disable NUnit2045 // Submission must succeed before the invalid-cell merge is attempted.
            Assert.That(_txPool.SubmitTx(sparseBlobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.MergeBlobCells(sparseBlobTx.Hash!, additionalMask, invalidCells), Is.EqualTo(BlobCellMergeResult.UnverifiedProofs));
            Assert.That(_txPool.TryGetPendingBlobTransaction(sparseBlobTx.Hash!, out MempoolTransaction? storedSparseBlobTx), Is.True);

            ShardBlobNetworkWrapper storedWrapper = storedSparseBlobTx!.NetworkWrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(storedWrapper.CellMask, Is.EqualTo(initialMask));
                Assert.That(storedWrapper.Cells, Is.EquivalentTo(initialCells));
            }
        }

        private static MempoolTransaction ConvertToSparseBlobTransaction(MempoolTransaction tx, BlobCellMask cellMask)
        {
            ShardBlobNetworkWrapper wrapper = tx.NetworkWrapper!;
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, cellMask, out byte[][] cells), Is.True);
            byte[][] emptyBlobs = new byte[wrapper.Blobs.Length][];
            Array.Fill(emptyBlobs, []);
            return tx with
            {
                NetworkWrapper = wrapper with
                {
                    Blobs = emptyBlobs,
                    CellMask = cellMask,
                    Cells = cells,
                }
            };
        }

        private static MempoolTransaction CloneSparseBlobTransaction(MempoolTransaction template, int id, BlobCellMask cellMask) =>
            ConvertToSparseBlobTransaction(CloneFullBlobTransactionWithSameSidecar(template, id), cellMask);

        private static MempoolTransaction CloneFullBlobTransaction(MempoolTransaction template, int id, byte firstBlobByte)
        {
            Transaction clone = new();
            template.CopyTo(clone);
            clone.Nonce = (ulong)id;
            ShardBlobNetworkWrapper replaced = ReplaceBlobSidecar(clone, firstBlobByte);
            clone.Hash = clone.CalculateHash();
            return new MempoolTransaction(clone, replaced);
        }

        private static MempoolTransaction CloneFullBlobTransactionWithSameSidecar(MempoolTransaction template, int id)
        {
            Transaction clone = new();
            template.CopyTo(clone);
            clone.Nonce = (ulong)id;
            clone.Hash = clone.CalculateHash();
            return template with { Transaction = clone };
        }

        private static byte[][] WithFirstByteFlipped(byte[][] items)
        {
            byte[][] copy = new byte[items.Length][];
            for (int i = 0; i < items.Length; i++)
            {
                copy[i] = [.. items[i]];
            }

            copy[0][0] ^= 1;
            return copy;
        }

        private static ShardBlobNetworkWrapper ReplaceBlobSidecar(Transaction tx, byte firstBlobByte)
        {
            byte[] blob = new byte[Ckzg.BytesPerBlob];
            blob[0] = firstBlobByte;
            IBlobProofsBuilder blobProofsBuilder = IBlobProofsManager.For(ProofVersion.V1);
            ShardBlobNetworkWrapper wrapper = blobProofsBuilder.AllocateWrapper(blob);
            blobProofsBuilder.ComputeProofsAndCommitments(wrapper);
            tx.BlobVersionedHashes = blobProofsBuilder.ComputeHashes(wrapper);
            tx.ClearLengthCache();
            return wrapper;
        }

        private static Task<TResult> RunOnDedicatedThread<TResult>(Func<TResult> action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private bool TryGetBlobAndProofV1(byte[] blobVersionedHash, out byte[] blob, out ReadOnlyMemory<byte> proofs)
        {
            byte[]?[] blobs = new byte[1][];
            ReadOnlyMemory<byte>[] proofsByBlob = new ReadOnlyMemory<byte>[1];
            bool found = _txPool!.TryGetBlobsAndProofsV1([blobVersionedHash], blobs, proofsByBlob) == 1;
            blob = blobs[0]!;
            proofs = proofsByBlob[0];
            return found;
        }

        private (BlockingReadBlobTxStorage Storage, PersistentBlobTxDistinctSortedPool Pool, MempoolTransaction Target)
            CreatePersistentBlobPoolWithBlockingReadStorage()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                BlobCacheSize = 1,
                PersistentBlobStorageSize = 4,
                Size = 4,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            BlockingReadBlobTxStorage storage = new();
            PersistentBlobTxDistinctSortedPool pool = new(storage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction template = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            MempoolTransaction target = CloneFullBlobTransaction(template, 0, firstBlobByte: 0);
            Assert.That(pool.TryInsert(target.Hash, ForBlobPool(target), out _), Is.True);
            MempoolTransaction cacheEvictor = CloneFullBlobTransaction(template, 1, firstBlobByte: 1);
            Assert.That(pool.TryInsert(cacheEvictor.Hash, ForBlobPool(cacheEvictor), out _), Is.True);
            return (storage, pool, target);
        }

        private (CountingBlobTxStorage Storage, PersistentBlobTxDistinctSortedPool Pool, MempoolTransaction Target)
            CreatePersistentBlobPoolWithEvictedCacheEntry(bool supportsMetadata = true)
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.Storage,
                PersistentBlobStorageSize = 10,
                BlobCacheSize = 1,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            CountingBlobTxStorage storage = new();
            ITxStorage poolStorage = supportsMetadata ? storage : new BlobTxStorageWithoutMetadata(storage);
            PersistentBlobTxDistinctSortedPool pool = new(poolStorage, txPoolConfig, comparer, LimboLogs.Instance);
            MempoolTransaction target = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            target.Timestamp = 42;
            MempoolTransaction cacheEvictor = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
                .WithMaxFeePerGas(1.GWei + UInt256.One)
                .WithMaxPriorityFeePerGas(1.GWei + UInt256.One)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).MempoolTestObject;
            cacheEvictor.Timestamp = 43;
#pragma warning disable NUnit2045 // The target must be inserted before the cache-evicting insertion.
            Assert.That(pool.TryInsert(target.Hash, ForBlobPool(target), out _), Is.True);
#pragma warning restore NUnit2045
            Assert.That(pool.TryInsert(cacheEvictor.Hash, ForBlobPool(cacheEvictor), out _), Is.True);
            return (storage, pool, target);
        }

        private sealed class CountingBlobTxStorage : IBlobTxStorage, IBlobTxMetadataStorage, IBlobTxElidedReadStorage
        {
            private readonly MemColumnsDb<BlobTxsColumns> _columnsDb = new();
            private readonly BlobTxStorage _inner;

            public CountingBlobTxStorage() => _inner = new BlobTxStorage(_columnsDb);

            public int LastTryGetManyCount { get; private set; }
            public int LastTryGetManyFound { get; private set; }
            public int TryGetCount { get; private set; }

            public void ResetTryGetCount() => TryGetCount = 0;

            public void RemoveWithoutBlobs(in ValueHash256 hash)
            {
                Span<byte> key = stackalloc byte[33];
                key[0] = 0x01;
                hash.Bytes.CopyTo(key[1..]);
                _columnsDb.GetColumnDb(BlobTxsColumns.FullBlobTxs).Remove(key);
            }

            public bool ContainsWithoutBlobs(in ValueHash256 hash)
            {
                Span<byte> key = stackalloc byte[33];
                key[0] = 0x01;
                hash.Bytes.CopyTo(key[1..]);
                return _columnsDb.GetColumnDb(BlobTxsColumns.FullBlobTxs).KeyExists(key);
            }

            public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction)
            {
                TryGetCount++;
                return _inner.TryGet(hash, sender, timestamp, out transaction);
            }

            public bool TryGetFullRecordWithoutBlobs(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction)
            {
                TryGetCount++;
                return ((IBlobTxElidedReadStorage)_inner).TryGetFullRecordWithoutBlobs(hash, sender, timestamp, out transaction);
            }

            public bool TryGetWithoutBlobs(in ValueHash256 hash, Address sender, [NotNullWhen(true)] out MempoolTransaction? transaction)
                => _inner.TryGetWithoutBlobs(hash, sender, out transaction);

            public void AddWithoutBlobs(MempoolTransaction transaction) => _inner.AddWithoutBlobs(transaction);

            public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results)
            {
                LastTryGetManyCount = count;
                return LastTryGetManyFound = _inner.TryGetMany(keys, count, results);
            }

            public IEnumerable<MempoolTransaction> GetAll() => _inner.GetAll();

            public void Add(MempoolTransaction transaction) => _inner.Add(transaction);

            public void Delete(in ValueHash256 hash, in UInt256 timestamp) => _inner.Delete(hash, timestamp);

            public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions)
                => _inner.TryGetBlobTransactionsFromBlock(blockNumber, out blockBlobTransactions);

            public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions)
                => _inner.AddBlobTransactionsFromBlock(blockNumber, blockBlobTransactions);

            public void DeleteBlobTransactionsFromBlock(ulong blockNumber) => _inner.DeleteBlobTransactionsFromBlock(blockNumber);
        }

        private sealed class BlobTxStorageWithoutMetadata(CountingBlobTxStorage inner) : IBlobTxStorage
        {
            public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction)
                => inner.TryGet(hash, sender, timestamp, out transaction);

            public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results)
                => inner.TryGetMany(keys, count, results);

            public IEnumerable<MempoolTransaction> GetAll() => inner.GetAll();

            public void Add(MempoolTransaction transaction) => inner.Add(transaction);

            public void Delete(in ValueHash256 hash, in UInt256 timestamp) => inner.Delete(hash, timestamp);

            public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions)
                => inner.TryGetBlobTransactionsFromBlock(blockNumber, out blockBlobTransactions);

            public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions)
                => inner.AddBlobTransactionsFromBlock(blockNumber, blockBlobTransactions);

            public void DeleteBlobTransactionsFromBlock(ulong blockNumber) => inner.DeleteBlobTransactionsFromBlock(blockNumber);
        }

        private sealed class NonAtomicBlobTxStorage(BlockingBlobTxStorage inner) : IBlobTxStorage
        {
            public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction) =>
                inner.TryGet(hash, sender, timestamp, out transaction);

            public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results) =>
                inner.TryGetMany(keys, count, results);

            public IEnumerable<MempoolTransaction> GetAll() => inner.GetAll();

            public void Add(MempoolTransaction transaction) => inner.Add(transaction);

            public void Delete(in ValueHash256 hash, in UInt256 timestamp) => inner.Delete(hash, timestamp);

            public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions) =>
                inner.TryGetBlobTransactionsFromBlock(blockNumber, out blockBlobTransactions);

            public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions) =>
                inner.AddBlobTransactionsFromBlock(blockNumber, blockBlobTransactions);

            public void DeleteBlobTransactionsFromBlock(ulong blockNumber) => inner.DeleteBlobTransactionsFromBlock(blockNumber);
        }

        private sealed class RehydratingBlobTxDistinctSortedPool(
            int capacity,
            IComparer<MempoolTransaction> comparer,
            ILogManager logManager)
            : BlobTxDistinctSortedPool(capacity, comparer, logManager)
        {
            private int _lookupCount;

            public bool RehydrateOnSecondLookup { get; set; }

            protected override bool TryGetMempoolTransactionNonLocked(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
            {
                bool found = base.TryGetMempoolTransactionNonLocked(hash, out blobTx);
                if (found
                    && RehydrateOnSecondLookup
                    && ++_lookupCount == 2
                    && blobTx!.NetworkWrapper is { } wrapper)
                {
                    blobTx = blobTx with
                    {
                        NetworkWrapper = wrapper with
                        {
                            Commitments = CloneByteArrays(wrapper.Commitments),
                            Proofs = [.. wrapper.Proofs],
                        }
                    };
                    OnBlobTransactionUpdatedNonLocked(blobTx);
                    RehydrateOnSecondLookup = false;
                }

                return found;
            }

            private static byte[][] CloneByteArrays(byte[][] values)
            {
                byte[][] clone = new byte[values.Length][];
                for (int i = 0; i < values.Length; i++)
                {
                    clone[i] = [.. values[i]];
                }

                return clone;
            }
        }

        private sealed class FailingBlobTxUpdateStorage : IBlobTxStorage, IBlobTxMetadataStorage
        {
            private readonly BlobTxStorage _inner = new();
            private readonly HashSet<ValueHash256> _insertedHashes = [];

            public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction)
                => _inner.TryGet(hash, sender, timestamp, out transaction);

            public bool TryGetWithoutBlobs(in ValueHash256 hash, Address sender, [NotNullWhen(true)] out MempoolTransaction? transaction)
                => _inner.TryGetWithoutBlobs(hash, sender, out transaction);

            public void AddWithoutBlobs(MempoolTransaction transaction) => _inner.AddWithoutBlobs(transaction);

            public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results)
                => _inner.TryGetMany(keys, count, results);

            public IEnumerable<MempoolTransaction> GetAll() => _inner.GetAll();

            public void Add(MempoolTransaction transaction)
            {
                lock (_insertedHashes)
                {
                    if (!_insertedHashes.Add(transaction.Hash!.ValueHash256))
                    {
                        throw new InvalidOperationException("Persistent sparse blob update failure.");
                    }
                }

                _inner.Add(transaction);
            }

            public void DeletePersistedTransaction(MempoolTransaction transaction) =>
                _inner.Delete(transaction.Hash!, transaction.Timestamp);

            public void Delete(in ValueHash256 hash, in UInt256 timestamp)
            {
                lock (_insertedHashes)
                {
                    _insertedHashes.Remove(hash);
                }

                _inner.Delete(hash, timestamp);
            }

            public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions)
                => _inner.TryGetBlobTransactionsFromBlock(blockNumber, out blockBlobTransactions);

            public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions)
                => _inner.AddBlobTransactionsFromBlock(blockNumber, blockBlobTransactions);

            public void DeleteBlobTransactionsFromBlock(ulong blockNumber) => _inner.DeleteBlobTransactionsFromBlock(blockNumber);
        }

        private sealed class InterceptingPersistentBlobTxDistinctSortedPool(
            ITxStorage blobTxStorage,
            ITxPoolConfig txPoolConfig,
            IComparer<MempoolTransaction> comparer,
            ILogManager logManager,
            TimeProvider timeProvider)
            : PersistentBlobTxDistinctSortedPool(blobTxStorage, txPoolConfig, comparer, logManager, timeProvider)
        {
            private Action? _nextUpdate;
            private ValueHash256 _nextUpdateHash;

            public void InterceptNextUpdate(in ValueHash256 hash, Action action)
            {
                _nextUpdateHash = hash;
                Volatile.Write(ref _nextUpdate, action);
            }

            protected override void OnBlobTransactionUpdated(ValueHash256 hash, in UInt256 timestamp)
            {
                if (hash == _nextUpdateHash)
                {
                    Interlocked.Exchange(ref _nextUpdate, null)?.Invoke();
                }

                base.OnBlobTransactionUpdated(hash, timestamp);
            }
        }

        private sealed class BlockingBlobTxStorage(int failedUpdateCount = 0, int failedDeleteCount = 0) :
            IBlobTxStorage,
            IBlobTxMetadataStorage,
            IAtomicBlobTxStorage,
            ISpecChangeValidationStorage,
            IDisposable
        {
            private readonly BlobTxStorage _inner = new();
            private readonly ManualResetEventSlim _firstUpdateEntered = new();
            private readonly ManualResetEventSlim _releaseFirstUpdate = new();
            private readonly ManualResetEventSlim _deleteEntered = new();
            private readonly ManualResetEventSlim _successfulUpdate = new();
            private int _remainingUpdateFailures = failedUpdateCount;
            private int _remainingDeleteFailures = failedDeleteCount;
            private int _successfulDeleteCount;
            private int _addCount;
            private int _releaseTimedOut;

            public ConcurrentQueue<int> DeleteBatchSizes { get; } = [];

            public ConcurrentQueue<int> ReplaceDeleteBatchSizes { get; } = [];

            public bool ReleaseTimedOut => Volatile.Read(ref _releaseTimedOut) != 0;

            public bool WaitForFirstUpdate(TimeSpan timeout) => _firstUpdateEntered.Wait(timeout);

            public void ReleaseFirstUpdate() => _releaseFirstUpdate.Set();

            public bool WaitForDelete(TimeSpan timeout) => _deleteEntered.Wait(timeout);

            public bool WaitForSuccessfulDeletes(int count, TimeSpan timeout) =>
                SpinWait.SpinUntil(() => Volatile.Read(ref _successfulDeleteCount) >= count, timeout);

            public bool WaitForSuccessfulUpdate(TimeSpan timeout) => _successfulUpdate.Wait(timeout);

            public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction)
                => _inner.TryGet(hash, sender, timestamp, out transaction);

            public bool TryGetWithoutBlobs(in ValueHash256 hash, Address sender, [NotNullWhen(true)] out MempoolTransaction? transaction)
                => _inner.TryGetWithoutBlobs(hash, sender, out transaction);

            public void AddWithoutBlobs(MempoolTransaction transaction) => _inner.AddWithoutBlobs(transaction);

            public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results)
                => _inner.TryGetMany(keys, count, results);

            public IEnumerable<MempoolTransaction> GetAll() => _inner.GetAll();

            public void Add(MempoolTransaction transaction) => Persist(transaction, [], replace: false);

            void IAtomicBlobTxStorage.Replace(MempoolTransaction transaction, scoped ReadOnlySpan<UInt256> obsoleteTimestamps)
            {
                ReplaceDeleteBatchSizes.Enqueue(obsoleteTimestamps.Length);
                if (!obsoleteTimestamps.IsEmpty)
                {
                    BeforeDelete();
                }

                Persist(transaction, obsoleteTimestamps, replace: true);
                if (!obsoleteTimestamps.IsEmpty)
                {
                    Interlocked.Add(ref _successfulDeleteCount, obsoleteTimestamps.Length);
                }
            }

            private void Persist(
                MempoolTransaction transaction,
                scoped ReadOnlySpan<UInt256> obsoleteTimestamps,
                bool replace)
            {
                int addCount = Interlocked.Increment(ref _addCount);
                if (addCount == 2)
                {
                    _firstUpdateEntered.Set();
                    if (!_releaseFirstUpdate.Wait(BlockedStorageReleaseTimeout))
                    {
                        Volatile.Write(ref _releaseTimedOut, 1);
                        throw new TimeoutException("Timed out waiting to release the first sparse blob update.");
                    }

                }

                if (addCount > 1 && Interlocked.Decrement(ref _remainingUpdateFailures) >= 0)
                {
                    throw new InvalidOperationException("Transient sparse blob update failure.");
                }

                if (replace)
                {
                    ((IAtomicBlobTxStorage)_inner).Replace(transaction, obsoleteTimestamps);
                }
                else
                {
                    _inner.Add(transaction);
                }

                if (addCount > 1)
                {
                    _successfulUpdate.Set();
                }
            }

            public void Delete(in ValueHash256 hash, in UInt256 timestamp)
            {
                BeforeDelete();
                _inner.Delete(hash, timestamp);
                Interlocked.Increment(ref _successfulDeleteCount);
            }

            void IAtomicBlobTxStorage.DeleteMany(scoped ReadOnlySpan<BlobTxDeleteKey> keys)
            {
                DeleteBatchSizes.Enqueue(keys.Length);
                BeforeDelete();
                ((IAtomicBlobTxStorage)_inner).DeleteMany(keys);
                Interlocked.Add(ref _successfulDeleteCount, keys.Length);
            }

            private void BeforeDelete()
            {
                _deleteEntered.Set();
                if (Interlocked.Decrement(ref _remainingDeleteFailures) >= 0)
                {
                    throw new InvalidOperationException("Transient sparse blob delete failure.");
                }
            }

            public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions)
                => _inner.TryGetBlobTransactionsFromBlock(blockNumber, out blockBlobTransactions);

            public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions)
                => _inner.AddBlobTransactionsFromBlock(blockNumber, blockBlobTransactions);

            public void DeleteBlobTransactionsFromBlock(ulong blockNumber) => _inner.DeleteBlobTransactionsFromBlock(blockNumber);

            string? ISpecChangeValidationStorage.GetSpecChangeValidationMarker() =>
                ((ISpecChangeValidationStorage)_inner).GetSpecChangeValidationMarker();

            void ISpecChangeValidationStorage.SetSpecChangeValidationMarker(string? marker) =>
                ((ISpecChangeValidationStorage)_inner).SetSpecChangeValidationMarker(marker);

            public void Dispose()
            {
                _releaseFirstUpdate.Set();
                _firstUpdateEntered.Dispose();
                _releaseFirstUpdate.Dispose();
                _deleteEntered.Dispose();
                _successfulUpdate.Dispose();
            }
        }

        private sealed class BlockingReadBlobTxStorage : IBlobTxStorage, IBlobTxMetadataStorage, IBlobTxElidedReadStorage, IDisposable
        {
            private readonly MemColumnsDb<BlobTxsColumns> _columnsDb = new();
            private readonly BlobTxStorage _inner;
            private readonly ManualResetEventSlim _readEntered = new();
            private readonly ManualResetEventSlim _releaseRead = new();
            private readonly ManualResetEventSlim _secondElidedReadEntered = new();
            private int _blockNextRead;
            private int _blockNextElidedRead;
            private int _elidedReadCount;
            private int _fullReadCount;

            public BlockingReadBlobTxStorage() => _inner = new BlobTxStorage(_columnsDb);

            public void BlockNextRead() => Volatile.Write(ref _blockNextRead, 1);

            public void BlockNextElidedRead() => Volatile.Write(ref _blockNextElidedRead, 1);

            public int FullReadCount => Volatile.Read(ref _fullReadCount);

            public bool WaitForBlockedRead(TimeSpan timeout) => _readEntered.Wait(timeout);

            public bool WaitForSecondElidedRead(TimeSpan timeout) => _secondElidedReadEntered.Wait(timeout);

            public void ReleaseBlockedRead() => _releaseRead.Set();

            public bool ContainsWithoutBlobs(in ValueHash256 hash) => GetElidedDb().KeyExists(GetElidedKey(hash));

            public void RemoveWithoutBlobs(in ValueHash256 hash) => GetElidedDb().Remove(GetElidedKey(hash));

            public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction)
                => ReadFullRecord(hash, sender, timestamp, withoutBlobs: false, out transaction);

            public bool TryGetFullRecordWithoutBlobs(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction)
                => ReadFullRecord(hash, sender, timestamp, withoutBlobs: true, out transaction);

            private bool ReadFullRecord(in ValueHash256 hash, Address sender, in UInt256 timestamp, bool withoutBlobs, out MempoolTransaction? transaction)
            {
                Interlocked.Increment(ref _fullReadCount);
                bool block = Interlocked.Exchange(ref _blockNextRead, 0) != 0;
                bool found = withoutBlobs
                    ? ((IBlobTxElidedReadStorage)_inner).TryGetFullRecordWithoutBlobs(hash, sender, timestamp, out transaction)
                    : _inner.TryGet(hash, sender, timestamp, out transaction);
                if (block)
                {
                    _readEntered.Set();
                    if (!_releaseRead.Wait(BlockedStorageReleaseTimeout))
                    {
                        throw new TimeoutException("Timed out waiting to release the stale blob transaction read.");
                    }
                }

                return found;
            }

            public bool TryGetWithoutBlobs(in ValueHash256 hash, Address sender, out MempoolTransaction transaction)
            {
                if (Interlocked.Increment(ref _elidedReadCount) == 2)
                {
                    _secondElidedReadEntered.Set();
                }

                bool found = _inner.TryGetWithoutBlobs(hash, sender, out MempoolTransaction? snapshot);
                if (Interlocked.Exchange(ref _blockNextElidedRead, 0) != 0)
                {
                    _readEntered.Set();
                    if (!_releaseRead.Wait(BlockedStorageReleaseTimeout))
                    {
                        throw new TimeoutException("Timed out waiting to release the sidecar-free transaction read.");
                    }
                }

                transaction = snapshot!;
                return found;
            }

            public void AddWithoutBlobs(MempoolTransaction transaction) => _inner.AddWithoutBlobs(transaction);

            public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results)
            {
                if (Interlocked.Exchange(ref _blockNextRead, 0) == 0)
                {
                    return _inner.TryGetMany(keys, count, results);
                }

                int found = _inner.TryGetMany(keys, count, results);
                _readEntered.Set();
                if (!_releaseRead.Wait(BlockedStorageReleaseTimeout))
                {
                    throw new TimeoutException("Timed out waiting to release the stale blob transaction batch read.");
                }

                return found;
            }

            public IEnumerable<MempoolTransaction> GetAll() => _inner.GetAll();

            public void Add(MempoolTransaction transaction) => _inner.Add(transaction);

            public void Delete(in ValueHash256 hash, in UInt256 timestamp) => _inner.Delete(hash, timestamp);

            public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions)
                => _inner.TryGetBlobTransactionsFromBlock(blockNumber, out blockBlobTransactions);

            public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions)
                => _inner.AddBlobTransactionsFromBlock(blockNumber, blockBlobTransactions);

            public void DeleteBlobTransactionsFromBlock(ulong blockNumber) => _inner.DeleteBlobTransactionsFromBlock(blockNumber);

            private IDb GetElidedDb() => _columnsDb.GetColumnDb(BlobTxsColumns.FullBlobTxs);

            private static byte[] GetElidedKey(in ValueHash256 hash)
            {
                byte[] key = new byte[33];
                key[0] = 0x01;
                hash.Bytes.CopyTo(key.AsSpan(1));
                return key;
            }

            public void Dispose()
            {
                _readEntered.Dispose();
                _releaseRead.Dispose();
                _secondElidedReadEntered.Dispose();
            }
        }

        // EIP-8141: a frame tx (type 6) routes by whether it carries versioned hashes — to the blob pool
        // when it does, mirroring type-3 routing and inheriting blob-pool rules, and to the normal pool otherwise.
        [TestCase(1, 1, 0, TestName = "blob_carrying_frame_tx_is_routed_to_blob_pool")]
        [TestCase(0, 0, 1, TestName = "non_blob_frame_tx_is_routed_to_normal_pool")]
        public void Frame_tx_pool_routing_follows_the_blob_count(int blobCount, int expectedBlobPool, int expectedNormalPool)
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction frameTx = BuildBlobFrameTx(nonce: 0, blobCount, withSidecar: blobCount > 0);

            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(expectedBlobPool));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedNormalPool));
            }
        }

        // EIP-8141: the retry budget follows the transaction, not the pool its blob count routed it to, so a
        // blob-carrying frame tx is kept across the same number of heads as a frameless one.
        [Test]
        [NonParallelizable]
        public async Task Blob_carrying_frame_tx_spends_its_eviction_retry_budget_per_head()
        {
            long held = Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries);
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory, FrameTxEvictionRetryBudget = 2 };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction frameTx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            long whilePooled = Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries);

            bool droppedOnFirstHead = _txPool.EvictTransaction(frameTx.Transaction);
            int keptForRetry = _txPool.GetPendingBlobTransactionsCount();

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);
            bool droppedOnSecondHead = _txPool.EvictTransaction(frameTx.Transaction);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(droppedOnFirstHead, Is.False, "the first production failure on a head is kept");
                Assert.That(keptForRetry, Is.EqualTo(1), "the blob pool is where a blob-carrying frame tx is kept");
                Assert.That(droppedOnSecondHead, Is.True, "failing on a second head spends the last unit and evicts");
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero, "it leaves the blob pool once its budget is spent");
                Assert.That(whilePooled, Is.EqualTo(held + 1), "the blob pool's insert opens the record");
                Assert.That(Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries), Is.EqualTo(held),
                    "and the blob pool's removal releases it");
            }
        }

        // EIP-8141: at the shipped blob mode the pool stores a frameless light record, so this is the only
        // shape that exercises the cap's counting path end to end.
        [Test]
        public void Blob_carrying_frame_txs_sharing_a_paymaster_are_bound_by_the_pending_cap()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyC.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressD);

            MempoolTransaction first = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, paymaster: TestItem.AddressD, sender: TestItem.PrivateKeyA);
            MempoolTransaction second = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, paymaster: TestItem.AddressD, sender: TestItem.PrivateKeyB);
            MempoolTransaction third = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, paymaster: TestItem.AddressD, sender: TestItem.PrivateKeyC);

            AcceptTxResult firstResult = _txPool.SubmitTx(first, TxHandlingOptions.None);
            AcceptTxResult secondResult = _txPool.SubmitTx(second, TxHandlingOptions.None);

            _txPool.RemoveTransaction(first.Hash);
            AcceptTxResult afterRemoval = _txPool.SubmitTx(third, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(secondResult, Is.EqualTo(AcceptTxResult.NonCanonicalPaymasterLimitReached), "the light record still counts against its sponsor");
                Assert.That(afterRemoval, Is.EqualTo(AcceptTxResult.Accepted), "removing the record frees the sponsor's slot");
            }
        }

        // EIP-8141: the persistent blob pool takes the light record before it writes the body, so a throwing
        // storage leaves the record pooled. The reservations are the pooled record's from that point on, and
        // releasing them on the way out would free a slot the record still holds.
        [Test]
        public async Task Blob_carrying_frame_tx_pooled_by_a_throwing_storage_write_keeps_its_reservations()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs };
            ThrowingBlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyC.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressD);

            MempoolTransaction Sponsored(PrivateKey sender) =>
                BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, paymaster: TestItem.AddressD, sender: sender);

            MempoolTransaction pooled = Sponsored(TestItem.PrivateKeyA);
            blobTxStorage.ThrowOnAdd = true;
            Assert.That(() => _txPool.SubmitTx(pooled, TxHandlingOptions.None), Throws.InstanceOf<InvalidOperationException>());
            blobTxStorage.ThrowOnAdd = false;

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "the failed write leaves the record pooled");

            // The ledgers are only checked against pool membership on a head change.
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            AcceptTxResult whilePooled = _txPool.SubmitTx(Sponsored(TestItem.PrivateKeyB), TxHandlingOptions.None);

            _txPool.RemoveTransaction(pooled.Hash);
            AcceptTxResult afterRemoval = _txPool.SubmitTx(Sponsored(TestItem.PrivateKeyC), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(whilePooled, Is.EqualTo(AcceptTxResult.NonCanonicalPaymasterLimitReached),
                    "the pooled record still holds its sponsor's slot");
                Assert.That(afterRemoval, Is.EqualTo(AcceptTxResult.Accepted), "and frees it once, on removal");
            }
        }

        [Test]
        public async Task Restored_blob_carrying_frame_tx_follows_its_senders_delegate_by_code_hash_once_judged_again()
        {
            Address delegateAddress = TestItem.AddressE;
            byte[] delegateCode = [(byte)Instruction.STOP];
            _stateProvider.InsertCode(delegateCode, delegateAddress);
            MempoolTransaction tx = SponsoredBlobFrameTx(TestItem.PrivateKeyA);
            _stateProvider.InsertCode([.. Eip7702Constants.DelegationHeader, .. delegateAddress.Bytes], TestItem.AddressA);
            EnsureSenderBalance(TestItem.AddressF, UInt256.MaxValue);
            FrameTxSimulationResult accepted = FrameTxSimulationResult.Accept(TestItem.AddressF,
                senderDelegate: new FrameTxCodeDependency(delegateAddress, ValueKeccak.Compute(delegateCode)));
            TxPoolConfig config = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, FrameTxMaxVerifyGas = 200_000, FrameTxRevalidationDeferralBudget = 0 };
            BlobTxStorage storage = new();
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, accepted);
            _txPool = CreatePool(config, GetBogotaSpecProvider(), txStorage: storage, frameTxPrefixSimulator: simulator);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await _txPool.DisposeAsync();
            _txPool = CreatePool(config, GetBogotaSpecProvider(), txStorage: storage, frameTxPrefixSimulator: simulator);
            SimulatesAs(simulator, FrameTxSimulationResult.RejectIndeterminate("budget exhausted"));
            Block head = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);
            SimulatesAs(simulator, accepted);

            int touchedUnjudged = await TouchDelegate();
            int touchedJudged = await TouchDelegate();
            _stateProvider.InsertCode([(byte)Instruction.INVALID], delegateAddress);
            int changed = await TouchDelegate();

            Assert.That((touchedUnjudged, touchedJudged, changed), Is.EqualTo((1, 0, 1)));

            async Task<int> TouchDelegate()
            {
                simulator.ClearReceivedCalls();
                head = Build.A.Block.WithNumber(head.Number + 1).WithParent(head).TestObject;
                head.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { delegateAddress };
                await RaiseBlockAddedToMainAndWaitForNewHead(head);
                return simulator.ReceivedCalls().Count();
            }
        }

        // EIP-8141: the cap is summed over the pending set, so a record that survived a restart has to keep
        // holding its sponsor's slot, and to free it on removal.
        [Test]
        public async Task Restored_blob_carrying_frame_tx_keeps_its_sponsor_slot_across_a_restart()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, PersistentBlobStorageSize = 10, BlobCacheSize = 10 };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            foreach (PrivateKey sender in new[] { TestItem.PrivateKeyA, TestItem.PrivateKeyB, TestItem.PrivateKeyC })
            {
                EnsureSenderBalance(sender.Address, UInt256.MaxValue);
            }

            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressF);
            MempoolTransaction Sponsored(PrivateKey sender) =>
                BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, paymaster: TestItem.AddressF, sender: sender);

            MempoolTransaction restored = Sponsored(TestItem.PrivateKeyA);
            Assert.That(_txPool.SubmitTx(restored, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // A fresh pool over the same storage stands in for a node restart, and the old one is disposed so
            // that only one of them answers the head below.
            await _txPool.DisposeAsync();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "the reloaded record is what the rest reads against");

            // The bookkeeping check runs only on a head change, and the restore is the one place a slot is taken
            // that the accumulator never sees being taken, so the seeded ledger needs a head to be checked at all.
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "a new head must not disturb what the cap is read against");

            AcceptTxResult afterRestart = _txPool.SubmitTx(Sponsored(TestItem.PrivateKeyB), TxHandlingOptions.None);

            _txPool.RemoveTransaction(restored.Hash);
            AcceptTxResult afterRestoredRemoval = _txPool.SubmitTx(Sponsored(TestItem.PrivateKeyC), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterRestart, Is.EqualTo(AcceptTxResult.NonCanonicalPaymasterLimitReached), "the reloaded record still holds its sponsor's slot");
                Assert.That(afterRestoredRemoval, Is.EqualTo(AcceptTxResult.Accepted), "removing it frees the slot it kept");
            }
        }

        // A sponsored record persisted by a run with FrameTxPaymastersEnabled must not come back pending, or be
        // announced, once a restart turns the flag off; a self-paying one is restored as before.
        [Test]
        public async Task Restart_with_paymasters_off_drops_a_restored_sponsored_blob_frame_tx()
        {
            static TxPoolConfig Config(bool paymasters) => new()
            {
                BlobsSupport = BlobsSupportMode.StorageWithReorgs,
                PersistentBlobStorageSize = 10,
                BlobCacheSize = 10,
                FrameTxPaymastersEnabled = paymasters,
            };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(Config(true), GetBogotaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressF);

            MempoolTransaction sponsored = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, paymaster: TestItem.AddressF, sender: TestItem.PrivateKeyA);
            MempoolTransaction selfPaying = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, sender: TestItem.PrivateKeyB);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(sponsored, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(selfPaying, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            await _txPool.DisposeAsync();
            _paymastersAdmitted = false;
            _txPool = CreatePool(Config(false), GetBogotaSpecProvider(), txStorage: blobTxStorage);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(sponsored.Hash!, out _), Is.False, "the sponsored record is not pending");
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "the self-paying record is");
                Assert.That(blobTxStorage.GetAll().Select(static tx => tx.Hash), Is.EquivalentTo(new[] { selfPaying.Hash }), "the sponsored record is gone from storage too");
            }
        }

        // eth/72 GetCells serves cells by hash, so a peer that learns a sponsored tx's hash elsewhere must still not get
        // its blob data; a self-paying one is served as before.
        [Test]
        public void TryGetBlobCells_withholds_a_sponsored_blob_frame_tx([Values] bool persistent)
        {
            _txPool = CreatePool(new TxPoolConfig
            {
                BlobsSupport = persistent ? BlobsSupportMode.StorageWithReorgs : BlobsSupportMode.InMemory,
                PersistentBlobStorageSize = 10,
                BlobCacheSize = 10,
            }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressF);

            MempoolTransaction sponsored = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, paymaster: TestItem.AddressF, sender: TestItem.PrivateKeyA);
            MempoolTransaction selfPaying = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, sender: TestItem.PrivateKeyB);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(sponsored, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(selfPaying, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            BlobCellMask requestedMask = BlobCellMask.FromIndices([3]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetBlobCells(sponsored.Hash!, requestedMask, out _, out _), Is.False);
                Assert.That(_txPool.TryGetBlobCells(selfPaying.Hash!, requestedMask, out _, out byte[][]? cells), Is.True);
                Assert.That(cells, Has.Length.EqualTo(requestedMask.Count));
            }
        }

        // EIP-8141: MalformedTxFilter skips blob proofs, so BlobProofsTxFilter is the only thing verifying
        // them. Gated on the type alone it would let a type-6 carrier into the pool with unverified proofs.
        [Test]
        public void blob_carrying_frame_tx_with_corrupt_proofs_is_rejected()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction frameBlobTx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            frameBlobTx.NetworkWrapper!.Proofs[0] ^= 1;

            AcceptTxResult result = _txPool.SubmitTx(frameBlobTx, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.InvalidBlobProofs));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0));
            }
        }

        // EIP-8141: a blob-carrying frame tx must clear the same blob-pool fee floor as a type-3 tx, so one whose max_fee
        // cannot cover its blob gas at the current blob base fee is rejected as FeeTooLow rather than admitted via the
        // SupportsBlobs gate.
        [Test]
        public void Blob_carrying_frame_tx_below_current_blob_base_fee_is_rejected()
        {
            ISpecProvider specProvider = GetBogotaSpecProvider();
            ChainHeadInfoProvider chainHeadInfoProvider = new(new ChainHeadSpecProvider(specProvider, _blockTree), _blockTree, _stateProvider, _blockProcessing)
            {
                CurrentFeePerBlobGas = 100
            };

            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory, CurrentBlobBaseFeeRequired = true };
            _txPool = CreatePool(config: txPoolConfig, specProvider: specProvider, chainHeadInfoProvider: chainHeadInfoProvider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            // Short of the blob gas alone at the current blob base fee, so no execution or state gas could be covered either.
            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, maxFee: (UInt256)Eip4844Constants.GasPerBlob * 100 - 1, withSidecar: true);

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FeeTooLow));
        }

        [Test]
        public void type3_blob_tx_routing_is_unchanged_alongside_frame_txs()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            MempoolTransaction type3Tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(1, spec: new ReleaseSpec() { IsEip7594Enabled = true })
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).MempoolTestObject;

            AcceptTxResult result = _txPool.SubmitTx(type3Tx, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
            }
        }

        // The blob pool feeds the same expiry counter as the normal pool, so the on-head pass scans both.
        [Test]
        public async Task Expired_blob_carrying_frame_tx_is_evicted_from_blob_pool_on_new_head()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, deadline: FixtureHeadTimestamp + 1_000, withSidecar: true);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(FixtureHeadTimestamp + 1_500).TestObject);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0),
                "an expired blob-carrying frame tx must be evicted from the blob pool on a new head");
        }

        [Test]
        public async Task Local_blob_carrying_frame_tx_is_rebroadcast_only_when_payable([Values] bool budgetShort,
            [Values(BlobsSupportMode.InMemory, BlobsSupportMode.StorageWithReorgs)] BlobsSupportMode blobsSupport)
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = blobsSupport }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            RecordingTxPoolPeer peer = new(TestItem.PublicKeyA);
            _txPool.AddPeer(peer);

            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            tx.Transaction.GasLimit = FrameTxValidation.TotalGasLimit(tx.Transaction.Frames);
            tx.Transaction.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx.Transaction);
            FrameTxValidation.TryCalculateGasBudget(tx.Transaction, GetBogotaSpecProvider().GenesisSpec, out _, out _, out ulong maxGas);
            tx.Transaction.MaxFee = (UInt256)(budgetShort ? (ulong)tx.GasLimit + 1_000 : maxGas) * 1.GWei + tx.Transaction.GetBlobGas();
            tx.Transaction.Hash = tx.Transaction.CalculateHash();
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(FixtureHeadTimestamp + 12).WithBaseFeePerGas(1.GWei).TestObject);

            Assert.That(peer.Sent, Has.Exactly(budgetShort ? 1 : 2).Matches<Transaction>(sent => sent!.Hash == tx.Transaction.Hash));
        }

        [Test]
        public async Task Local_blob_rebroadcast_priority_follows_pool_repricing([Values] bool frame,
            [Values(BlobsSupportMode.InMemory, BlobsSupportMode.StorageWithReorgs)] BlobsSupportMode blobsSupport)
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = blobsSupport, PeerNotificationThreshold = 5 }, GetBogotaSpecProvider());
            RecordingTxPoolPeer peer = new(TestItem.PublicKeyA);
            _txPool.AddPeer(peer);

            MempoolTransaction BuildLocalBlob(PrivateKey sender, UInt256 cap, UInt256 tip)
            {
                EnsureSenderBalance(sender.Address, UInt256.MaxValue);
                if (!frame)
                {
                    return Build.A.Transaction.WithShardBlobTxTypeAndFields(spec: Eip8141Prototype.Instance)
                        .WithMaxFeePerGas(cap).WithMaxPriorityFeePerGas(tip)
                        .SignedAndResolved(_ethereumEcdsa, sender).MempoolTestObject;
                }

                MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, sender: sender);
                tx.Transaction.GasLimit = FrameTxValidation.TotalGasLimit(tx.Transaction.Frames);
                tx.Transaction.GasPrice = tip;
                tx.Transaction.DecodedMaxFeePerGas = cap;
                tx.Transaction.MaxFee = (UInt256)(1_000_000 + Eip4844Constants.GasPerBlob) * cap;
                tx.Transaction.Hash = tx.Transaction.CalculateHash();
                return tx;
            }

            MempoolTransaction first = BuildLocalBlob(TestItem.PrivateKeyA, 4.GWei, 4.GWei);
            MempoolTransaction second = BuildLocalBlob(TestItem.PrivateKeyB, 10.GWei, 2.GWei);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(first, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(second, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(FixtureHeadTimestamp + 12).WithBaseFeePerGas(3.GWei).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(peer.Sent, Has.Exactly(1).Matches<Transaction>(sent => sent!.Hash == first.Hash));
                Assert.That(peer.Sent, Has.Exactly(2).Matches<Transaction>(sent => sent!.Hash == second.Hash));
            }
        }

        /// <summary>Head timestamp the expiry cases below are stated against, so each deadline names its own
        /// side of the boundary rather than repeating a literal the head could drift away from.</summary>
        private const ulong ExpiryHeadTimestamp = FixtureHeadTimestamp + 1_500;

        // With persistent storage the pool holds the frameless light record, not the submitted transaction, so
        // the sweep reads the deadline that record carries: built at admission, or decoded off disk after a restart.
        [TestCase(ExpiryHeadTimestamp - 1, 0, false, TestName = "a live light record behind the head expires")]
        [TestCase(ExpiryHeadTimestamp, 1, false, TestName = "a live light record at the head timestamp survives")]
        [TestCase(ExpiryHeadTimestamp + 1, 1, false, TestName = "a live light record ahead of the head survives")]
        [TestCase(ExpiryHeadTimestamp - 1, 0, true, TestName = "a reloaded deadline behind the head still expires")]
        [TestCase(ExpiryHeadTimestamp, 1, true, TestName = "a reloaded deadline at the head timestamp survives")]
        [TestCase(ExpiryHeadTimestamp + 1, 1, true, TestName = "a reloaded deadline ahead of the head survives")]
        public async Task Expiring_blob_carrying_frame_tx_expires_on_the_deadline_its_record_carries(ulong deadline, int expectedPending, bool restart)
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, PersistentBlobStorageSize = 10, BlobCacheSize = 10 };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, deadline: deadline, withSidecar: true);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            if (restart)
            {
                // A fresh pool over the same storage stands in for a node restart, and the old one is disposed
                // so that only one of them answers the head below.
                await _txPool.DisposeAsync();
                _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            }

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "the transaction must be pooled before the head moves");

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(ExpiryHeadTimestamp).TestObject);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(expectedPending),
                "the pooled record must expire on exactly the deadline it carries");
        }

        // Restoring the pool evicts as it goes and each eviction decrements the expiry count, so the count must be
        // seeded from the restored records before the removal handler is attached or the sweep never runs again.
        [Test]
        public async Task Expiring_blob_carrying_frame_tx_still_expires_when_the_restart_evicts_another_one()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, PersistentBlobStorageSize = 10, BlobCacheSize = 10 };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            // Separate senders: evicting a blob tx also evicts the rest of its own bucket, to leave no nonce gap.
            foreach (Address sender in (Address[])[TestItem.AddressA, TestItem.AddressB])
            {
                MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, deadline: FixtureHeadTimestamp + 1_000, withSidecar: true);
                tx.SenderAddress = sender;
                tx.Transaction.Hash = tx.Transaction.CalculateHash();
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            // AddressA's record goes stale once that account moves on, so restoring the pool evicts it. The old
            // pool is disposed so that only one of them answers the head below.
            _stateProvider.IncrementNonce(TestItem.AddressA);
            await _txPool.DisposeAsync();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "the restart must evict the stale record and keep the other");

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(FixtureHeadTimestamp + 1_500).TestObject);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0),
                "the surviving transaction must still expire out of the pool");
        }

        // The mempool form is the sidecar wrapper, so a record without one cannot be read back. Everything off the
        // wire passes that decoder, but an eth_sendTransaction request builds its transaction field by field.
        [Test]
        public void Blob_carrying_frame_tx_without_a_sidecar_is_rejected_rather_than_stored_unreadable()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, PersistentBlobStorageSize = 10, BlobCacheSize = 10 };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(BuildBlobFrameTx(nonce: 0, blobCount: 1), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.FrameTxMissingSidecar));
                Assert.That(blobTxStorage.GetAll(), Is.Empty, "a record the decoder cannot read must never reach storage");
            }
        }

        [Test]
        public void In_memory_blob_pool_light_record_carries_the_recipient_and_calldata([Values(BlobsSupportMode.InMemory, BlobsSupportMode.Storage)] BlobsSupportMode mode)
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = mode, Size = 10 }, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction blobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .To(TestItem.AddressB)
                .WithData([0xa9, 0x05, 0x9c, 0xbb])
                .WithGasLimit(100_000)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
            Assert.That(_txPool.SubmitTx(blobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Transaction pooled = _txPool.GetPendingForProduction(_blockTree.Head!.Header, filterToReadyTx: false, UInt256.Zero)
                .BlobTransactions[TestItem.AddressA][0].Transaction;

            bool inMemory = mode == BlobsSupportMode.InMemory;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pooled, Is.InstanceOf<LightTransaction>());
                Assert.That(pooled.To, Is.EqualTo(inMemory ? TestItem.AddressB : null));
                Assert.That(pooled.Data.ToArray(), Is.EqualTo(inMemory ? blobTx.Transaction.Data.ToArray() : Array.Empty<byte>()));
            }
        }

        [Test]
        public void Blob_tx_without_a_sidecar_is_rejected_and_its_hash_stays_unknown([Values(BlobsSupportMode.InMemory, BlobsSupportMode.Storage)] BlobsSupportMode mode)
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = mode, Size = 10 };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction blobTx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            AcceptTxResult withoutSidecar = _txPool.SubmitTx(blobTx with { NetworkWrapper = null }, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(withoutSidecar, Is.EqualTo(AcceptTxResult.BlobTxMissingSidecar));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
                Assert.That(blobTxStorage.GetAll(), Is.Empty);
                Assert.That(_txPool.SubmitTx(blobTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted),
                    "the same transaction with its sidecar must not be answered as already known");
            }
        }

        // EIP-8141: with blobs disabled the blob-pool routing has zero capacity, so a blob-carrying frame tx must be
        // rejected as an unsupported type at ingress rather than silently dropped as too-low-fee.
        [Test]
        public void Blob_carrying_frame_tx_is_rejected_when_blobs_disabled()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.Disabled };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(BuildBlobFrameTx(nonce: 0, blobCount: 1), TxHandlingOptions.None);

            Assert.That(result, Is.EqualTo(AcceptTxResult.NotSupportedTxType));
        }

        [TestCase(BlobsSupportMode.Storage)]
        [TestCase(BlobsSupportMode.StorageWithReorgs)]
        public void Blob_carrying_frame_tx_is_accepted_under_persistent_blob_pool(BlobsSupportMode blobsSupport)
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = blobsSupport };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
            }
        }

        // EIP-8141 "Revalidation". The persistent pool swaps the transaction for a frameless light record, but
        // the prefix it was admitted with is still in blob storage, so the sweep reloads it in every blob mode.
        [Test]
        public async Task Blob_carrying_frame_tx_whose_prefix_stops_validating_is_evicted_on_a_new_head(
            [Values(BlobsSupportMode.InMemory, BlobsSupportMode.Storage, BlobsSupportMode.StorageWithReorgs)] BlobsSupportMode blobsSupport)
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(FrameTxSimulationResult.Accept(TestItem.AddressF));
            TxPoolConfig txPoolConfig = new() { BlobsSupport = blobsSupport, FrameTxMaxVerifyGas = 200_000 };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), frameTxPrefixSimulator: simulator);

            // A code-carrying pay target, so the payer only resolves through the simulator: resolved natively
            // the stub would never be consulted and neither arm would exercise revalidation.
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressF);
            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, paymaster: TestItem.AddressF);
            EnsureSenderBalance(TestItem.AddressA, tx.MaxFee);
            EnsureSenderBalance(TestItem.AddressF, UInt256.MaxValue);

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // The reload is the claim under test, so a persistent pool must answer from storage rather than
            // from the cache it would only have on the first few hundred blob transactions after a restart.
            if (blobsSupport.IsPersistentStorage()) DropCachedBlobTransactions();

            // The prefix stops validating; only the dependency index decides whether that is ever noticed.
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(FrameTxSimulationResult.Reject("prefix reverts"));

            // A complete change list naming the sender, so only the dependency index decides whether the
            // transaction is revalidated at all.
            Block block = Build.A.Block.WithNumber(1).TestObject;
            block.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressA };
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero,
                "a pooled prefix that no longer validates must be evicted");
        }

        // EIP-8141 "Revalidation". The payer is admission metadata, carried on the pooled light record but not
        // on the wire form blob storage keeps, so the verdict must not be read off the reloaded copy.
        [Test]
        public async Task Blob_carrying_frame_tx_whose_payer_moved_is_evicted_on_a_new_head([Values] bool reloadedFromStorage)
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, FrameTxMaxVerifyGas = 200_000 };
            IFrameTxPrefixSimulator simulator = SponsorNamingSimulator();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), frameTxPrefixSimulator: simulator);

            // Both solvent, so only the move can decide the eviction rather than a bound either side failed.
            EnsureSenderBalance(TestItem.AddressF, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            MempoolTransaction tx = SponsoredBlobFrameTx(TestItem.PrivateKeyA);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(tx.PayerAddress, Is.EqualTo(TestItem.AddressF), "nothing is reserved unless the payer resolves");

            if (reloadedFromStorage) DropCachedBlobTransactions();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(BlobTransactionIsCached(tx.Hash!), Is.EqualTo(!reloadedFromStorage),
                    "the arm under test is which copy the sweep reads back");
                Assert.That(BlobTransactionMetadataIsCached(tx.Hash!), Is.EqualTo(!reloadedFromStorage),
                    "the sweep reads the sidecar-free copy, so that is the cache the storage arm has to miss");
            }

            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), token: Arg.Any<CancellationToken>(), preempt: Arg.Any<Func<bool>>())
                .Returns(FrameTxSimulationResult.Accept(TestItem.AddressD));

            Block block = Build.A.Block.WithNumber(1).TestObject;
            block.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressA };
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero,
                "a moved payer evicts rather than rewrites, or its old reservation is held for good");
        }

        // EIP-8141 "Revalidation". The sidecar-free read also declines when the record behind the light one is
        // gone, and that decline repeats every head: carrying it alone would leave the transaction pending,
        // unjudged and still holding its payer's reservation, which is the exemption the sweep exists to close.
        [Test]
        public async Task Blob_carrying_frame_tx_whose_record_cannot_be_read_is_judged_rather_than_deferred_for_good(
            [Values] bool recordDeleted)
        {
            const int deferralBudget = 2;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.StorageWithReorgs,
                FrameTxMaxVerifyGas = 200_000,
                FrameTxRevalidationDeferralBudget = deferralBudget
            };
            BlobTxStorage blobTxStorage = new();
            IFrameTxPrefixSimulator simulator = SponsorNamingSimulator();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.AddressF, UInt256.MaxValue);

            MempoolTransaction tx = SponsoredBlobFrameTx(TestItem.PrivateKeyA);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(tx.PayerAddress, Is.EqualTo(TestItem.AddressF), "nothing is reserved unless the payer resolves");

            // The light record stays pooled either way, so readability is the single variable. The simulator keeps
            // accepting, so an arm that can read its record has nothing to evict it for.
            DropCachedBlobTransactions();
            if (recordDeleted) blobTxStorage.Delete(tx.Hash!.ValueHash256, tx.Timestamp);

            Assert.That(BlobPool().TryGetValueWithoutBlobs(tx.Hash!.ValueHash256, out _), Is.EqualTo(!recordDeleted),
                "the arm under test is whether the sweep can read the record back at all");
            DropCachedBlobTransactions();

            // One head per carry, then one more, on which the carry is spent and a verdict has to be reached.
            for (int i = 1; i <= deferralBudget + 1; i++)
            {
                Block block = Build.A.Block.WithNumber(i).TestObject;
                block.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressA };
                await RaiseBlockAddedToMainAndWaitForNewHead(block);
            }

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(recordDeleted ? 0 : 1),
                "a record no head can read must not outlast the carry, and one every head can read must");

            // What the drop is for: the payer takes one pending transaction at a time, so the slot coming back
            // is the reservation having been released rather than stranded on an unjudgeable record.
            AcceptTxResult next = _txPool.SubmitTx(SponsoredBlobFrameTx(TestItem.PrivateKeyB), TxHandlingOptions.None);
            Assert.That(next, recordDeleted ? Is.EqualTo(AcceptTxResult.Accepted) : Is.Not.EqualTo(AcceptTxResult.Accepted),
                "the payer's reservation leaves with the record, and only with it");
        }

        // The deferral budget is one allowance per transaction, not one per reason it was deferred: a
        // sidecar-free read that declines spends the same carry the simulation site later reads.
        [Test]
        public async Task Blob_frame_tx_carry_spent_by_declined_reads_is_already_gone_when_the_simulator_defers()
        {
            const int deferralBudget = 2;
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.StorageWithReorgs,
                FrameTxMaxVerifyGas = 200_000,
                FrameTxRevalidationDeferralBudget = deferralBudget
            };
            BlobTxStorage blobTxStorage = new();
            IFrameTxPrefixSimulator simulator = SponsorNamingSimulator();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.AddressF, UInt256.MaxValue);

            MempoolTransaction tx = SponsoredBlobFrameTx(TestItem.PrivateKeyA);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // Unreadable for exactly the budget, so the carry is spent without one simulation having run.
            DropCachedBlobTransactions();
            blobTxStorage.Delete(tx.Hash!.ValueHash256, tx.Timestamp);
            simulator.ClearReceivedCalls();

            Block head = Build.A.Block.WithNumber(1).TestObject;
            head.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressA };
            await RaiseBlockAddedToMainAndWaitForNewHead(head);
            for (int number = 2; number <= deferralBudget; number++)
            {
                head = Build.A.Block.WithNumber(number).WithParent(head).TestObject;
                head.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressE };
                await RaiseBlockAddedToMainAndWaitForNewHead(head);
            }

            simulator.DidNotReceive().Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());

            // Readable again, and now the simulator is the one that cannot decide. Only the carry can reach the
            // transaction from here, so every later simulation is one the carry paid for.
            blobTxStorage.Add(tx);
            DropCachedBlobTransactions();
            SimulatesAs(simulator, FrameTxSimulationResult.RejectIndeterminate("budget exhausted"));

            for (int number = deferralBudget + 1; number <= deferralBudget + 3; number++)
            {
                head = Build.A.Block.WithNumber(number).WithParent(head).TestObject;
                head.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressE };
                await RaiseBlockAddedToMainAndWaitForNewHead(head);
            }

            // One: the carry the declined reads spent is already gone, so the first node-bound simulation
            // exhausts it rather than opening a fresh allowance. A per-path carry would have run three.
            simulator.Received(1).Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1),
                "an exhausted carry leaves the transaction pending and unjudged, it does not evict");
        }

        // The persistent pool recreates its light records inside its own constructor, so a restart is the one
        // path on which nothing raises Inserted and the index would otherwise never hear about them.
        [Test]
        public async Task Restored_blob_carrying_frame_tx_is_revalidated_against_a_new_head()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, FrameTxMaxVerifyGas = 200_000 };
            BlobTxStorage blobTxStorage = new();
            IFrameTxPrefixSimulator simulator = SponsorNamingSimulator();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.AddressF, UInt256.MaxValue);

            Assert.That(_txPool.SubmitTx(SponsoredBlobFrameTx(TestItem.PrivateKeyA), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted));

            // A fresh pool over the same storage stands in for a node restart, and the old one is disposed so
            // that only one of them answers the head below.
            await _txPool.DisposeAsync();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "the reloaded record is what the sweep reads against");

            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), token: Arg.Any<CancellationToken>(), preempt: Arg.Any<Func<bool>>())
                .Returns(FrameTxSimulationResult.Reject("prefix reverts"));

            Block block = Build.A.Block.WithNumber(1).TestObject;
            block.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressA };
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero,
                "a record restored at startup must be indexed, or a restart exempts it from revalidation");
        }

        // A reorg's change list does not describe what the abandoned branch reverted, so the sweep falls back
        // from CollectAffected to CollectAll and queues every indexed frame transaction at once. That fan-out,
        // not the single-transaction case, is what a reload under the head write lock is paid for.
        [Test]
        public async Task Reorg_revalidates_every_indexed_blob_carrying_frame_tx([Values] bool reorged)
        {
            const int pooled = 8;
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, FrameTxMaxVerifyGas = 200_000 };
            IFrameTxPrefixSimulator simulator = SponsorNamingSimulator();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.AddressF, UInt256.MaxValue);

            for (int i = 0; i < pooled; i++)
            {
                Assert.That(_txPool.SubmitTx(SponsoredBlobFrameTx(TestItem.PrivateKeys[i], TestItem.Addresses[200 + i]), TxHandlingOptions.None),
                    Is.EqualTo(AcceptTxResult.Accepted));
            }

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(pooled), "the fan-out has to have something to reach");

            // The pool has no last head yet, so until one lands even a change-list-carrying block counts as
            // non-sequential and takes the fallback. This head is the parent the sequential arm needs.
            Block parent = Build.A.Block.WithNumber(1).TestObject;
            parent.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.Addresses[100] };
            await RaiseBlockAddedToMainAndWaitForNewHead(parent);
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(pooled),
                "the parent head still resolves the same payer, so nothing may leave on it");

            // Every reload then goes to blob storage, which is the per-transaction cost the fan-out multiplies.
            DropCachedBlobTransactions();

            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), token: Arg.Any<CancellationToken>(), preempt: Arg.Any<Func<bool>>())
                .Returns(FrameTxSimulationResult.Reject("prefix reverts"));

            // Named by nothing these transactions depend on, so the sequential arm's change list reaches none of
            // them and only the reorg's CollectAll fallback can. Both arms are the same sequential block, so a
            // reported previous branch is the single variable between them.
            Block block = Build.A.Block.WithNumber(2).WithParent(parent).TestObject;
            block.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.Addresses[100] };
            await RaiseBlockAddedToMainAndWaitForNewHead(block, reorged ? parent : null);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(reorged ? 0 : pooled),
                "a reorg must revalidate every indexed frame transaction, and a sequential head only those its change list names");
        }

        /// <summary>Drops every cached blob transaction, full and sidecar-free, so the pool has to answer from
        /// blob storage.</summary>
        /// <remarks>Both caches, because revalidation reads the sidecar-free one: leaving it populated would
        /// let the storage arm answer from memory and stop discriminating.</remarks>
        private void DropCachedBlobTransactions()
        {
            BlobTxCache("_blobTxCache").Clear();
            BlobTxCache("_blobTxMetadataCache").Clear();
        }

        private bool BlobTransactionIsCached(Hash256 hash) => BlobTxCache("_blobTxCache").Contains(hash.ValueHash256);

        private bool BlobTransactionMetadataIsCached(Hash256 hash) => BlobTxCache("_blobTxMetadataCache").Contains(hash.ValueHash256);

        /// <summary>The pool's blob collection and its caches, which no public surface exposes.</summary>
        /// <remarks>Reached by field name, so a rename of either field throws here rather than passing quietly —
        /// these two helpers are the only place it has to be followed to.</remarks>
        private PersistentBlobTxDistinctSortedPool BlobPool() =>
            (PersistentBlobTxDistinctSortedPool)PrivateField(typeof(TxPool), "_blobTransactions").GetValue(_txPool)!;

        private Nethermind.Core.Caching.LruCache<ValueHash256, MempoolTransaction> BlobTxCache(string field) =>
            (Nethermind.Core.Caching.LruCache<ValueHash256, MempoolTransaction>)
                PrivateField(typeof(PersistentBlobTxDistinctSortedPool), field).GetValue(BlobPool())!;

        private static System.Reflection.FieldInfo PrivateField(Type declaring, string field) =>
            declaring.GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new MissingFieldException(declaring.Name, field);

        [Test]
        // The gauge asserted below is a process-wide static and this fixture is ParallelScope.All, so any frame
        // transaction admitted alongside would move it.
        [NonParallelizable]
        public void Blob_carrying_frame_tx_releases_its_payer_exposure_when_it_leaves_the_persistent_pool()
        {
            // The prefix ceiling has to clear the verify frame plus its proof frame, or no payer resolves natively.
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, FrameTxMaxVerifyGas = 200_000 };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());

            MempoolTransaction SignedBlobFrameTx(ulong? deadline)
            {
                MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, deadline: deadline, withSidecar: true);
                SignFrameTx(tx.Transaction);
                return tx;
            }

            MempoolTransaction first = SignedBlobFrameTx(deadline: null);
            EnsureSenderBalance(TestItem.AddressA, first.MaxFee);

            // The gauge, not a second submission: the payer here is the sender, whose balance already covers
            // several such reservations, so nothing it submits later can observe the leak. The baseline absorbs
            // residue from the pools that earlier tests left undisposed.
            long payersBefore = Metrics.FrameTxPayersWithReservedExposure;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(first, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(first.PayerAddress, Is.EqualTo(TestItem.AddressA), "no reservation is taken unless the payer resolves");
            Assert.That(Metrics.FrameTxPayersWithReservedExposure, Is.EqualTo(payersBefore + 1), "admission must reserve against the payer");

            Assert.That(_txPool.RemoveTransaction(first.Hash), Is.True);
            Assert.That(Metrics.FrameTxPayersWithReservedExposure, Is.EqualTo(payersBefore), "the light record's removal must release the whole reservation");
        }

        // The bound is summed over the pending set, and the persistent blob pool is exactly what carries that
        // set across a restart, so a restored record has to keep counting against its payer. Persisting the
        // fields without seeding the ledger would be worse than not persisting them: the record's removal
        // would subtract against another transaction's reservation for the same payer.
        [Test]
        public async Task Restored_blob_carrying_frame_tx_still_counts_against_its_payer()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, FrameTxMaxVerifyGas = 200_000 };
            BlobTxStorage blobTxStorage = new();
            IFrameTxPrefixSimulator simulator = SponsorNamingSimulator();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);

            // Distinct senders through one sponsor, so only the sponsor's bound can refuse the second.
            MempoolTransaction first = SponsoredBlobFrameTx(TestItem.PrivateKeyA);
            MempoolTransaction second = SponsoredBlobFrameTx(TestItem.PrivateKeyB);
            // One wei short of two transactions, so the second fits only if the restored reservation is
            // wrong or missing: a merely non-zero seeded amount would leave room and admit it.
            Assert.That(FrameTxValidation.TryCalculateMaxCost(second.Transaction, GetBogotaSpecProvider().GetSpec((ForkActivation)(1, 1)), out UInt256 oneTx), Is.True);
            EnsureSenderBalance(TestItem.AddressF, oneTx * 2 - 1);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(first, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(first.PayerAddress, Is.EqualTo(TestItem.AddressF), "nothing is reserved unless the payer resolves");

            // A fresh pool over the same storage stands in for a node restart, and the old one is disposed so
            // that only one of them holds the reservations the bound is read against.
            await _txPool.DisposeAsync();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "the reloaded record is what the rest reads against");
#pragma warning restore NUnit2045

            Assert.That(_txPool.SubmitTx(second, TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.FrameTxPayerExposureExceeded),
                "the restored record must still count against its payer's bound, at the amount it reserved");
        }

        // The round trip the seeding exists for: a restored record's removal has to release what admission
        // took, or the sponsor stays locked out for the life of the pool.
        [Test]
        public async Task Removing_a_restored_blob_carrying_frame_tx_releases_its_payer_exposure()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, FrameTxMaxVerifyGas = 200_000 };
            BlobTxStorage blobTxStorage = new();
            IFrameTxPrefixSimulator simulator = SponsorNamingSimulator();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);

            MempoolTransaction first = SponsoredBlobFrameTx(TestItem.PrivateKeyA);
            MempoolTransaction second = SponsoredBlobFrameTx(TestItem.PrivateKeyB);
            // One wei short of two, so the second fits only once the restored reservation is released.
            Assert.That(FrameTxValidation.TryCalculateMaxCost(second.Transaction, GetBogotaSpecProvider().GetSpec((ForkActivation)(1, 1)), out UInt256 oneTx), Is.True);
            EnsureSenderBalance(TestItem.AddressF, oneTx * 2 - 1);

            Assert.That(_txPool.SubmitTx(first, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // The old pool is disposed so that only one of them holds the reservations the bound is read against.
            await _txPool.DisposeAsync();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.RemoveTransaction(first.Hash), Is.True);
#pragma warning restore NUnit2045

            Assert.That(_txPool.SubmitTx(second, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted),
                "removing the restored record must hand its sponsor's reservation back");
        }

        private IFrameTxPrefixSimulator SponsorNamingSimulator()
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), token: Arg.Any<CancellationToken>(), preempt: Arg.Any<Func<bool>>())
                .Returns(FrameTxSimulationResult.Accept(TestItem.AddressF));
            return simulator;
        }

        // A code-carrying pay target, so the payer resolves only through the simulator rather than natively.
        private MempoolTransaction SponsoredBlobFrameTx(PrivateKey sender, Address? paymaster = null)
        {
            // One pending transaction per non-canonical pay target, so pooling several needs a target each.
            paymaster ??= TestItem.AddressF;
            _stateProvider.InsertCode([0x60, 0x00], paymaster);
            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, paymaster: paymaster, sender: sender);
            EnsureSenderBalance(sender.Address, tx.MaxFee);
            return tx;
        }


        // The persistent pool swaps the tx for a light record, so it is that record the DEBUG bookkeeping check
        // walks; a field the record drops makes it price differently from the ledger admission wrote.
        [Test]
        public async Task Blob_carrying_frame_tx_keeps_its_bookkeeping_across_a_head_it_survives_and_one_it_expires_on()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, FrameTxMaxVerifyGas = 200_000 };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());

            MempoolTransaction SignedBlobFrameTx(ulong deadline)
            {
                MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, deadline: deadline, withSidecar: true);
                SignFrameTx(tx.Transaction);
                return tx;
            }

            await AssertExpiredFrameTxReleasesItsPayerExposure(SignedBlobFrameTx, TxHandlingOptions.None);
        }

        // EIP-8141: a blob-carrying frame tx counts against the per-sender blob limit (MaxPendingBlobTxsPerSender),
        // not the unlimited normal-pool default, so a nonce beyond that window is rejected as too far in the future.
        [Test]
        public void Blob_carrying_frame_tx_respects_per_sender_blob_limit()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory, MaxPendingBlobTxsPerSender = 2 };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            using (Assert.EnterMultipleScope())
            {
                // Consecutive nonces within the window [current, current + 2] are admitted; the first beyond it is not.
                Assert.That(_txPool.SubmitTx(BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(BuildBlobFrameTx(nonce: 1, blobCount: 1, withSidecar: true), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(BuildBlobFrameTx(nonce: 2, blobCount: 1, withSidecar: true), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(BuildBlobFrameTx(nonce: 3, blobCount: 1, withSidecar: true), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.NonceTooFarInFuture));
            }
        }

        // Nothing re-adds a reorged blob-frame tx in memory, so an un-marked hash is what lets it resend.
        [Test]
        public async Task Reorged_blob_carrying_frame_tx_can_be_resubmitted()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory };
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block blockA = Build.A.Block.WithNumber(1).WithTransactions(tx.Transaction).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockA);
            Block blockB = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockB, blockA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0));
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted),
                    "a blob-carrying frame tx dropped on reorg must not stay AlreadyKnown");
            }
        }

        [Test]
        public async Task Frame_tx_first_seen_after_its_block_is_readded_when_that_block_is_reorged_out()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction tx = FrameTxWithProof(0x11);
            Block blockA = Build.A.Block.WithNumber(1).WithTransactions(tx.Transaction).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockA);
            _stateProvider.IncrementNonce(TestItem.AddressA);

            AcceptTxResult afterInclusion = _txPool.SubmitTx(tx, TxHandlingOptions.None);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject, blockA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterInclusion, Is.EqualTo(AcceptTxResult.OldNonce));
                Assert.That(_txPool.TryGetPendingTransaction(tx.Hash!, out _), Is.True);
            }
        }

        [Test]
        public async Task Reorg_readds_the_stored_frame_tx_variant_resubmitted_after_its_block()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.StorageWithReorgs, HashCacheSize = 0 }, GetBogotaSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction pooled = BlobFrameTxWithProof(0x11);
            MempoolTransaction included = BlobFrameTxWithProof(0x22);
            Hash256 pooledFullHash = FrameTxHash.GetFullHash(pooled.Transaction);

            AcceptTxResult added = _txPool.SubmitTx(pooled, TxHandlingOptions.None);
            Block blockA = Build.A.Block.WithNumber(1).WithTransactions(included.Transaction).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockA);
            _stateProvider.IncrementNonce(TestItem.AddressA);

            AcceptTxResult afterInclusion = _txPool.SubmitTx(BlobFrameTxWithProof(0x11), TxHandlingOptions.None);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject, blockA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(included.Hash, Is.EqualTo(pooled.Hash));
                Assert.That(FrameTxHash.GetFullHash(included.Transaction), Is.Not.EqualTo(pooledFullHash));
                Assert.That(added, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(afterInclusion, Is.EqualTo(AcceptTxResult.OldNonce));
                Assert.That(_txPool.TryGetPendingTransactionByFullHash(pooledFullHash.ValueHash256, out _), Is.True);
            }
        }

        private MempoolTransaction BlobFrameTxWithProof(byte proofFill)
        {
            MempoolTransaction built = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            Transaction tx = built.Transaction;
            tx.Frames = [FrameTxTestFrames.Proof(TestItem.AddressB, [0x01], [0xab], new byte[65].Select(_ => proofFill).ToArray(), gasLimit: 40_000), .. tx.Frames!];
            tx.Hash = tx.CalculateHash();
            return new MempoolTransaction(tx, built.NetworkWrapper);
        }

        // Without the sidecar surviving the reload the transaction is neither producible nor servable.
        [Test]
        public void Blob_carrying_frame_tx_sidecar_survives_restart_and_is_servable()
        {
            TxPoolConfig txPoolConfig = new()
            {
                BlobsSupport = BlobsSupportMode.StorageWithReorgs,
                PersistentBlobStorageSize = 10,
                BlobCacheSize = 10,
            };
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
            BlobTxStorage blobTxStorage = new();

            MempoolTransaction frameBlobTx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);

            using (PersistentBlobTxDistinctSortedPool poolBeforeRestart = new(blobTxStorage, txPoolConfig, comparer, LimboLogs.Instance))
            {
                Assert.That(poolBeforeRestart.TryInsert(frameBlobTx.Hash, ForBlobPool(frameBlobTx), out _), Is.True);
            }

            // A fresh pool over the same storage stands in for a node restart.
            using PersistentBlobTxDistinctSortedPool poolAfterRestart = new(blobTxStorage, txPoolConfig, comparer, LimboLogs.Instance);

            byte[]?[] blobs = new byte[1][];
            ReadOnlyMemory<byte>[] proofs = new ReadOnlyMemory<byte>[1];
            int found = poolAfterRestart.TryGetBlobsAndProofsV1([frameBlobTx.BlobVersionedHashes![0]!], blobs, proofs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(poolAfterRestart.TryGetMempoolTransaction(frameBlobTx.Hash, out MempoolTransaction? reloaded), Is.True);
                Assert.That(reloaded!.Type, Is.EqualTo(TxType.FrameTx));
                Assert.That(reloaded.NetworkWrapper, Is.InstanceOf<ShardBlobNetworkWrapper>());
                Assert.That(found, Is.EqualTo(1));
                Assert.That(blobs[0], Is.Not.Null);
                Assert.That(proofs[0].Length, Is.EqualTo(Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof));
            }
        }

        private static ISpecProvider GetBogotaSpecProvider() => new TestSpecProvider(Eip8141Prototype.Instance);

        // The pool holds a light record, not the full transaction, and UpdateBucket reads its nonce. Without the
        // keys that read is an account-nonce comparison, which a keyed sequence has no relation to.
        [Test]
        public async Task Keyed_blob_carrying_frame_tx_is_not_evicted_as_stale_after_a_restart()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, PersistentBlobStorageSize = 10, BlobCacheSize = 10 };
            BlobTxStorage blobTxStorage = new();
            _txPool = CreatePool(txPoolConfig, KeyedNonceSpecProvider(), txStorage: blobTxStorage);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            // The account nonce advances independently of key 0xbeef, whose sequence stays at 0 and stays includable.
            _stateProvider.IncrementNonce(TestItem.AddressA);

            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, nonceKeys: [0xbeef]);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            // A fresh pool over the same storage stands in for a node restart, and the old one is disposed so
            // that only one of them answers the head below.
            await _txPool.DisposeAsync();
            _txPool = CreatePool(txPoolConfig, KeyedNonceSpecProvider(), txStorage: blobTxStorage);
            MempoolTransaction[] restored = _txPool.GetPendingLightBlobTransactionsBySender(TestItem.AddressA);
            Assert.That(restored, Has.Length.EqualTo(1), "the restart must not evict a keyed transaction whose sequence is current");
            Assert.That(restored[0].NonceKeys, Is.EqualTo(tx.NonceKeys), "the reloaded record must still select the keyed nonce domain");

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1),
                "a new head must not evict a reloaded keyed transaction whose sequence is current");
        }

        // The pool tracks a blob transaction through its light record, so what admission recorded has to move onto
        // that record, and the persisted part of it has to come back with the record after a restart.
        [Test]
        public async Task Light_blob_record_keeps_admission_tracking_across_a_restart()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.StorageWithReorgs, PersistentBlobStorageSize = 10, BlobCacheSize = 10 };
            BlobTxStorage blobTxStorage = new();
            // The fixture's frame carries no signature, so the payer is resolved by simulation.
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressA));
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            MempoolTransaction pooled = _txPool.GetPendingLightBlobTransactionsBySender(TestItem.AddressA)[0];

            await _txPool.DisposeAsync();
            _txPool = CreatePool(txPoolConfig, GetBogotaSpecProvider(), txStorage: blobTxStorage, frameTxPrefixSimulator: simulator);
            MempoolTransaction reloaded = _txPool.GetPendingLightBlobTransactionsBySender(TestItem.AddressA)[0];
            bool foundFull = _txPool.TryGetPendingBlobTransaction(tx.Hash!, out MempoolTransaction? reloadedFull);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(pooled.Transaction, Is.InstanceOf<LightTransaction>());
                Assert.That(pooled.PoolIndex, Is.Not.Zero);
                Assert.That(pooled.GasBottleneck, Is.Not.Null);
                Assert.That(pooled.PayerAddress, Is.EqualTo(TestItem.AddressA));
                Assert.That(pooled.PayerExposure, Is.Not.Null);
                Assert.That(reloaded.PoolIndex, Is.EqualTo(pooled.PoolIndex));
                Assert.That(reloaded.PayerAddress, Is.EqualTo(pooled.PayerAddress));
                Assert.That(reloaded.PayerExposure, Is.EqualTo(pooled.PayerExposure));
                Assert.That(pooled.FrameMaxGas, Is.Not.Null);
                Assert.That(reloaded.FrameMaxGas, Is.EqualTo(pooled.FrameMaxGas));
                Assert.That(foundFull, Is.True);
                Assert.That(reloadedFull!.FrameMaxGas, Is.EqualTo(pooled.FrameMaxGas));
            }
        }

        // Block production takes the ready-filtered blob snapshot, and an EIP-8250 keyed sequence is unrelated to the
        // account nonce, so comparing the two would keep the transaction out of every block it is otherwise ready for.
        [Test]
        public void Keyed_blob_carrying_frame_tx_is_ready_for_block_production()
        {
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory };
            _txPool = CreatePool(txPoolConfig, KeyedNonceSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            // The account nonce advances independently of key 0xbeef, whose sequence stays at 0 and stays includable.
            _stateProvider.IncrementNonce(TestItem.AddressA);

            MempoolTransaction tx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, nonceKeys: [0xbeef]);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            IDictionary<AddressAsKey, MempoolTransaction[]> ready = _txPool.GetPendingLightBlobTransactionsBySender(filterToReadyTx: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ready.TryGetValue(TestItem.AddressA, out MempoolTransaction[]? readyForSender), Is.True,
                    "a bucket whose lowest entry is keyed must not be filtered out wholesale");
                Assert.That(readyForSender, Has.Length.EqualTo(1));
            }
        }

        /// <remarks>A keyed sequence starts at 0, so a blob-carrying frame transaction sorts ahead of the sender's
        /// type-3 transactions; evicting it consumes no account nonce, so it leaves no gap for them to cascade over.</remarks>
        [Test]
        public async Task Evicting_a_keyed_blob_carrying_frame_tx_does_not_cascade_into_the_senders_blob_txs()
        {
            const ulong nonceKey = 0xbeef;
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory, Size = 128 };
            _txPool = CreatePool(txPoolConfig, KeyedNonceSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressC, UInt256.MaxValue);

            // The account nonce advances independently of the key, whose sequence stays at 0 and sorts first.
            _stateProvider.IncrementNonce(TestItem.AddressA);

            MempoolTransaction keyed = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, nonceKeys: [nonceKey]);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(OrdinaryBlobTx(TestItem.PrivateKeyA, 1), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(OrdinaryBlobTx(TestItem.PrivateKeyA, 2), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            // Control: an all-ordinary sender whose lowest entry goes stale must still cascade into the rest of its bucket.
            Assert.That(_txPool.SubmitTx(OrdinaryBlobTx(TestItem.PrivateKeyB, 0), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(OrdinaryBlobTx(TestItem.PrivateKeyB, 1), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            // Control: the empty set selects the account nonce, so this blob-carrying frame tx does spend it and must
            // cascade like any other type-3 entry — the exemption is the keyed domain, not the frame format.
            MempoolTransaction accountDomainFrame = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true,
                nonceKeys: [], sender: TestItem.PrivateKeyC);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(accountDomainFrame, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(OrdinaryBlobTx(TestItem.PrivateKeyC, 1), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            _stateProvider.Set(KeyedNonceManager.StorageSlot(TestItem.AddressA, nonceKey), UInt256.One);
            _stateProvider.IncrementNonce(TestItem.AddressB);
            _stateProvider.IncrementNonce(TestItem.AddressC);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(keyed.Hash!, out _), Is.False,
                    "the keyed entry must be evicted, or this pins nothing");
                Assert.That(_txPool.GetPendingLightBlobTransactionsBySender(TestItem.AddressA), Has.Length.EqualTo(2),
                    "a keyed eviction must not take the sender's unrelated blob transactions with it");
                Assert.That(_txPool.GetPendingLightBlobTransactionsBySender(TestItem.AddressB), Is.Empty,
                    "an ordinary sender's stale lowest entry must still cascade");
                Assert.That(_txPool.GetPendingLightBlobTransactionsBySender(TestItem.AddressC), Is.Empty,
                    "a stale account-domain frame transaction must still cascade");
            }
        }

        /// <remarks>GapNonceFilter sizes a sender's nonce window by its pending count, and a keyed frame transaction
        /// shares the sender's bucket while spending no account nonce — counting it would admit a gap nothing fills.</remarks>
        [TestCase(true, TestName = "a keyed frame transaction shares the sender's bucket")]
        [TestCase(false, TestName = "the sender's bucket is empty")]
        public void Keyed_blob_carrying_frame_tx_does_not_widen_the_senders_nonce_gap_window(bool submitKeyed)
        {
            const ulong nonceKey = 0xbeef;
            TxPoolConfig txPoolConfig = new() { BlobsSupport = BlobsSupportMode.InMemory, Size = 128 };
            _txPool = CreatePool(txPoolConfig, KeyedNonceSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            if (submitKeyed)
            {
                MempoolTransaction keyed = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, nonceKeys: [nonceKey]);
                Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(OrdinaryBlobTx(TestItem.PrivateKeyA, 1), TxHandlingOptions.PersistentBroadcast),
                    Is.EqualTo(AcceptTxResult.NonceGap),
                    "nothing sits at the account nonce, so nonce 1 is a gap however the bucket is filled");
                Assert.That(_txPool.SubmitTx(OrdinaryBlobTx(TestItem.PrivateKeyA, 0), TxHandlingOptions.PersistentBroadcast),
                    Is.EqualTo(AcceptTxResult.Accepted),
                    "the account's own nonce must still be admitted");
            }
        }

        private MempoolTransaction OrdinaryBlobTx(PrivateKey sender, ulong nonce) => Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Eip8141Prototype.Instance)
            .WithNonce(nonce)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .SignedAndResolved(_ethereumEcdsa, sender).MempoolTestObject;

        private MempoolTransaction BuildBlobFrameTx(ulong nonce, int blobCount, ulong? deadline = null, UInt256? maxFee = null, bool withSidecar = false, UInt256[]? nonceKeys = null, Address? paymaster = null, PrivateKey? sender = null, bool withRecentRoot = false)
        {
            ShardBlobNetworkWrapper? wrapper = null;
            byte[][]? versionedHashes = null;
            if (withSidecar && blobCount > 0)
            {
                if (!KzgPolynomialCommitments.IsInitialized)
                {
                    KzgPolynomialCommitments.InitializeAsync().Wait();
                }

                IBlobProofsManager proofsManager = IBlobProofsManager.For(ProofVersion.V1);
                byte[][] rawBlobs = new byte[blobCount][];
                for (int i = 0; i < blobCount; i++)
                {
                    byte[] blob = new byte[Ckzg.BytesPerBlob];
                    blob[0] = (byte)(i % 256);
                    rawBlobs[i] = blob;
                }

                wrapper = proofsManager.AllocateWrapper(rawBlobs);
                proofsManager.ComputeProofsAndCommitments(wrapper);
                versionedHashes = proofsManager.ComputeHashes(wrapper);
            }
            else if (blobCount > 0)
            {
                versionedHashes = new byte[blobCount][];
                for (int i = 0; i < blobCount; i++)
                {
                    byte[] hash = new byte[Eip4844Constants.BytesPerBlobVersionedHash];
                    hash[0] = KzgPolynomialCommitments.KzgBlobHashVersionV1;
                    hash[1] = (byte)i;
                    versionedHashes[i] = hash;
                }
            }

            // An expiry verifier frame may only lead the frame list; behind self_verify it would also be
            // a VERIFY frame past the validation prefix.
            List<TxFrame> frames = [];
            if (deadline is not null)
            {
                frames.Add(FrameTxTestFrames.ExpiryAt(deadline.Value, gasLimit: 40_000));
            }

            if (withRecentRoot)
            {
                frames.Add(FrameTxTestFrames.RecentRootVerify(20_000, RecentRootTuple));
            }

            // Sized to leave the prefix headroom under the verify-gas ceiling once an expiry frame and
            // signature verification gas join it.
            if (paymaster is null)
            {
                frames.Add(FrameTxTestFrames.SelfVerify(gasLimit: 40_000));
            }
            else
            {
                frames.Add(FrameTxTestFrames.OnlyVerify(gasLimit: 40_000));
                frames.Add(FrameTxTestFrames.Pay(paymaster, gasLimit: 40_000));
            }

            Transaction tx = new()
            {
                Type = TxType.FrameTx,
                ChainId = _specProvider.ChainId,
                SenderAddress = (sender ?? TestItem.PrivateKeyA).Address,
                Nonce = nonce,
                GasLimit = 1_000_000,
                GasPrice = 1,
                // 1 gwei per gas and per blob gas.
                MaxFee = maxFee ?? (UInt256)(1_000_000 + Eip4844Constants.GasPerBlob * (ulong)blobCount) * 1.GWei,
                DecodedMaxFeePerGas = 1.GWei,
                Frames = [.. frames],
                BlobVersionedHashes = versionedHashes,
                NonceKeys = nonceKeys,
            };
            tx.Hash = tx.CalculateHash();
            return new MempoolTransaction(tx, wrapper);
        }

        [Test]
        public void blob_pool_serves_systematic_cells_without_caching_extended_and_caches_extended_cells_lazily(
            [Values] bool persistent)
        {
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(GetOsakaSpecProvider(), _blockTree).GetDefaultComparer();
            BlobTxDistinctSortedPool blobPool = persistent
                ? new PersistentBlobTxDistinctSortedPool(
                    new BlobTxStorage(),
                    new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage, BlobCacheSize = 8, PersistentBlobStorageSize = 8, Size = 8 },
                    comparer,
                    LimboLogs.Instance)
                : new BlobTxDistinctSortedPool(8, comparer, LimboLogs.Instance);

            try
            {
                MempoolTransaction tx = Build.A.Transaction
                    .WithShardBlobTxTypeAndFields(blobCount: 3, spec: Osaka.Instance)
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
                ShardBlobNetworkWrapper wrapper = (ShardBlobNetworkWrapper)tx.NetworkWrapper!;
                byte[][] hashes = tx.BlobVersionedHashes!;

                Assert.That(blobPool.TryInsert(tx.Hash, ForBlobPool(tx), out _), Is.True);

                BlobCellMask systematicMask = BlobCellMask.FromIndices([0, 15, 63]);
                BlobCellMask[] masks = new BlobCellMask[hashes.Length];
                byte[][][] batchCells = new byte[hashes.Length][][];
                byte[][][] batchProofs = new byte[hashes.Length][][];

                int systematicFound = blobPool.TryGetBlobCellsAndProofsV1(hashes, systematicMask, masks, batchCells, batchProofs);
                bool systematicGetCells = blobPool.TryGetCells(tx.Hash!.ValueHash256, systematicMask, out BlobCellMask systematicAvail, out byte[][]? flattenedSystematic);
                bool expectedSystematicOk = BlobCellsHelper.TryGetFlattenedCells(wrapper, systematicMask, out byte[][] expectedSystematic);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(expectedSystematicOk, Is.True);
                    Assert.That(systematicFound, Is.EqualTo(hashes.Length));
                    Assert.That(systematicGetCells, Is.True);
                    Assert.That(systematicAvail, Is.EqualTo(systematicMask));
                    Assert.That(blobPool.ExtendedCellsCache.Count, Is.Zero, "systematic-only requests must not run or cache extended FFTs");
                    Assert.That(flattenedSystematic, Is.EqualTo(expectedSystematic));
                    for (int b = 0; b < hashes.Length; b++)
                    {
                        Assert.That(masks[b], Is.EqualTo(systematicMask));
                        Assert.That(batchProofs[b], Is.EqualTo(BlobCellsHelper.SelectProofs(wrapper, b, systematicMask)));
                        for (int c = 0; c < systematicMask.Count; c++)
                        {
                            Assert.That(batchCells[b]![c], Is.EqualTo(expectedSystematic[b * systematicMask.Count + c]));
                        }
                    }
                }

                BlobCellMask mixedMask = BlobCellMask.FromIndices([0, 63, 64, 127]);
                int mixedFound = blobPool.TryGetBlobCellsAndProofsV1(hashes, mixedMask, masks, batchCells, batchProofs);
                bool mixedGetCells = blobPool.TryGetCells(tx.Hash!.ValueHash256, mixedMask, out BlobCellMask mixedAvail, out byte[][]? flattenedMixed);

                BlobCellMask cachedExtendedMask = BlobCellMask.FromIndices([1, 65, 95, 96, 126]);
                bool cachedGetCells = blobPool.TryGetCells(tx.Hash!.ValueHash256, cachedExtendedMask, out BlobCellMask cachedAvail, out byte[][]? flattenedCached);

                bool expectedMixedOk = BlobCellsHelper.TryGetFlattenedCells(wrapper, mixedMask, out byte[][] expectedMixed);
                bool expectedCachedOk = BlobCellsHelper.TryGetFlattenedCells(wrapper, cachedExtendedMask, out byte[][] expectedCached);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(expectedMixedOk, Is.True);
                    Assert.That(expectedCachedOk, Is.True);
                    Assert.That(mixedFound, Is.EqualTo(hashes.Length));
                    Assert.That(mixedGetCells, Is.True);
                    Assert.That(mixedAvail, Is.EqualTo(mixedMask));
                    Assert.That(cachedGetCells, Is.True);
                    Assert.That(cachedAvail, Is.EqualTo(cachedExtendedMask));
                    Assert.That(blobPool.ExtendedCellsCache.Count, Is.EqualTo(hashes.Length), "extended requests lazily cache extended cells per versioned hash");
                    Assert.That(flattenedMixed, Is.EqualTo(expectedMixed));
                    Assert.That(flattenedCached, Is.EqualTo(expectedCached));
                    for (int b = 0; b < hashes.Length; b++)
                    {
                        Assert.That(blobPool.ExtendedCellsCache.TryGet(new ValueHash256(hashes[b]), out BlobTxDistinctSortedPool.ExtendedBlobCells cachedEntry), Is.True);
                        Assert.That(cachedEntry.LowHalf.Length, Is.EqualTo(BlobTxDistinctSortedPool.ExtendedBlobCells.HalfByteLength));
                        Assert.That(cachedEntry.HighHalf.Length, Is.EqualTo(BlobTxDistinctSortedPool.ExtendedBlobCells.HalfByteLength));
                        Assert.That(cachedEntry.LowHalf.Length, Is.LessThan(85_000), "cached extended halves must stay below the LOH threshold");
                        Assert.That(masks[b], Is.EqualTo(mixedMask));
                        Assert.That(batchProofs[b], Is.EqualTo(BlobCellsHelper.SelectProofs(wrapper, b, mixedMask)));
                        for (int c = 0; c < mixedMask.Count; c++)
                        {
                            Assert.That(batchCells[b]![c], Is.EqualTo(expectedMixed[b * mixedMask.Count + c]));
                        }
                    }
                }
            }
            finally
            {
                (blobPool as IDisposable)?.Dispose();
            }
        }

        [Test]
        public void blob_pool_bounds_extended_cells_cache_capacity_by_pool_config([Values] bool persistent)
        {
            const int configuredCacheCapacity = 2;
            IComparer<MempoolTransaction> comparer = new TransactionComparerProvider(GetOsakaSpecProvider(), _blockTree).GetDefaultComparer();
            BlobTxDistinctSortedPool blobPool = persistent
                ? new PersistentBlobTxDistinctSortedPool(
                    new BlobTxStorage(),
                    new TxPoolConfig
                    {
                        BlobsSupport = BlobsSupportMode.Storage,
                        BlobCacheSize = configuredCacheCapacity,
                        PersistentBlobStorageSize = 8,
                        Size = 8
                    },
                    comparer,
                    LimboLogs.Instance)
                : new BlobTxDistinctSortedPool(configuredCacheCapacity, comparer, LimboLogs.Instance);

            try
            {
                MempoolTransaction tx = Build.A.Transaction
                    .WithShardBlobTxTypeAndFields(blobCount: 3, spec: Osaka.Instance)
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

                Assert.That(blobPool.TryInsert(tx.Hash, ForBlobPool(tx), out _), Is.True);

                BlobCellMask extendedMask = BlobCellMask.FromIndices([64, 127]);
                bool getCellsOk = blobPool.TryGetCells(tx.Hash!.ValueHash256, extendedMask, out _, out _);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(getCellsOk, Is.True);
                    Assert.That(blobPool.ExtendedCellsCache.Count, Is.EqualTo(configuredCacheCapacity));
                }
            }
            finally
            {
                (blobPool as IDisposable)?.Dispose();
            }
        }

        [Test]
        public void multi_blob_proof_translator_converts_between_v0_and_v1_and_validates()
        {
            MempoolTransaction tx = Build.A.Transaction
                .WithShardBlobTxTypeAndFields(blobCount: 4, spec: Cancun.Instance)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            ShardBlobNetworkWrapper? wrapper = tx.NetworkWrapper!;
            AcceptTxResult toV1 = BlobProofsTranslator.TranslateToCurrentProofVersion(tx.Transaction, ref wrapper, ProofVersion.V1, IBlobProofsManager.For);
            ShardBlobNetworkWrapper v1Wrapper = wrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(toV1, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(v1Wrapper.Version, Is.EqualTo(ProofVersion.V1));
                Assert.That(IBlobProofsManager.For(ProofVersion.V1).ValidateProofs(v1Wrapper), Is.True);
            }

            AcceptTxResult toV0 = BlobProofsTranslator.TranslateToCurrentProofVersion(tx.Transaction, ref wrapper, ProofVersion.V0, IBlobProofsManager.For);
            ShardBlobNetworkWrapper v0Wrapper = wrapper!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(toV0, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(v0Wrapper.Version, Is.EqualTo(ProofVersion.V0));
                Assert.That(IBlobProofsManager.For(ProofVersion.V0).ValidateProofs(v0Wrapper), Is.True);
            }
        }

        /// <summary>A blob tx storage counting the processed rows it is asked to read.</summary>
        /// <remarks>Reads go through a second storage over the same database, because a re-implemented interface member
        /// cannot call the explicit implementation it replaces.</remarks>
        private sealed class ProcessedRowReadCountingStorage : BlobTxStorage, IProcessedBlobTxStorage
        {
            private readonly IProcessedBlobTxStorage _rows;

            public ProcessedRowReadCountingStorage() : this(new MemColumnsDb<BlobTxsColumns>()) { }

            private ProcessedRowReadCountingStorage(IColumnsDb<BlobTxsColumns> database) : base(database) => _rows = new BlobTxStorage(database);

            public int ProcessedRowReads { get; set; }

            bool IProcessedBlobTxStorage.TryGetProcessedTransaction(ulong blockNumber, int position, [NotNullWhen(true)] out MempoolTransaction? transaction)
            {
                ProcessedRowReads++;
                return _rows.TryGetProcessedTransaction(blockNumber, position, out transaction);
            }

            int IProcessedBlobTxStorage.TryGetProcessedTransactions(scoped ReadOnlySpan<ProcessedBlobTxKey> keys, scoped Span<MempoolTransaction?> results)
            {
                ProcessedRowReads += keys.Length;
                return _rows.TryGetProcessedTransactions(keys, results);
            }
        }

        /// <summary>A blob tx storage whose processed blob tx write can be made to fail, standing in for a disk error.</summary>
        /// <remarks>Re-implements only that member of <see cref="IBlobTxStorage"/>, so it still serves processed rows.</remarks>
        private sealed class FailingProcessedBlobTxWriteStorage : BlobTxStorage, IBlobTxStorage
        {
            public bool FailBlockWrites { get; set; }

            void IBlobTxStorage.AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions)
            {
                if (FailBlockWrites) throw new InvalidOperationException("processed blob tx write failed");

                AddBlobTransactionsFromBlock(blockNumber, in blockBlobTransactions);
            }
        }

        /// <summary>A blob tx storage whose body write can be made to fail, standing in for a disk error.</summary>
        /// <remarks>A decorator rather than a subclass: the pool reaches the write through the interface, and
        /// deliberately not an <see cref="IAtomicBlobTxStorage"/>, so a fresh insert takes the plain add path.</remarks>
        private sealed class ThrowingBlobTxStorage : IBlobTxStorage
        {
            private readonly BlobTxStorage _inner = new();

            public bool ThrowOnAdd { get; set; }

            public bool ThrowOnGet { get; set; }

            public void Add(MempoolTransaction transaction)
            {
                if (ThrowOnAdd) throw new InvalidOperationException("blob tx storage write failed");

                _inner.Add(transaction);
            }

            public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction) =>
                ThrowOnGet ? throw new InvalidOperationException("blob tx storage read failed") : _inner.TryGet(hash, sender, timestamp, out transaction);

            public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results) =>
                _inner.TryGetMany(keys, count, results);

            public IEnumerable<MempoolTransaction> GetAll() => _inner.GetAll();

            public void Delete(in ValueHash256 hash, in UInt256 timestamp) => _inner.Delete(hash, timestamp);

            public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions) =>
                _inner.TryGetBlobTransactionsFromBlock(blockNumber, out blockBlobTransactions);

            public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions) =>
                _inner.AddBlobTransactionsFromBlock(blockNumber, in blockBlobTransactions);

            public void DeleteBlobTransactionsFromBlock(ulong blockNumber) => _inner.DeleteBlobTransactionsFromBlock(blockNumber);
        }
    }
}
