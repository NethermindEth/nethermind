// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Spec;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Scheduler;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Transactions;
using Nethermind.Consensus.Validators;
using Nethermind.Core.Test.Modules;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Events;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Threading;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.Contract.Messages;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State;
using Nethermind.TxPool.Filters;
using NSubstitute;
using NSubstitute.ReceivedExtensions;
using NUnit.Framework;

namespace Nethermind.TxPool.Test
{
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    [FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
    public partial class TxPoolTests
    {
        private const int Timeout = 10000;
        private static readonly TimeSpan HeadChangeTimeout = TimeSpan.FromMinutes(1);
        private ILogManager _logManager = null!;
        private IEthereumEcdsa _ethereumEcdsa = null!;
        private ISpecProvider _specProvider = null!;
        private TxPool? _txPool = null!;
        private TestReadOnlyStateProvider _stateProvider = null!;
        private TestBlockTree _blockTree = null!;
        private BlockProcessingTracker _blockProcessing = null!;

        private const int TxGasLimit = 1_000_000;
        /// <summary>Gas limit of the head the fixture starts from, which the pool reads at construction.
        /// Mainnet-sized rather than the block builder's default, so only the cases that set their own
        /// ceiling are bounded by one.</summary>
        private const ulong FixtureHeadGasLimit = 30_000_000;
        /// <summary>Timestamp of the head the fixture starts from, which the pool reads at construction, so the
        /// expiry cases below state their deadlines relative to it rather than against an empty head.</summary>
        private const ulong FixtureHeadTimestamp = 1_000_000;
        // Deliberately below Amsterdam's intrinsic gas requirement for the access list built below.
        private const ulong UnderGassedTransactionGasLimit = 42_400;

        private static AccessList BuildUnderGassedAccessList()
        {
            AccessList.Builder accessListBuilder = new();
            accessListBuilder.AddAddress(TestItem.AddressC);
            for (int i = 0; i < 10; i++)
            {
                accessListBuilder.AddStorage((UInt256)i);
            }

            return accessListBuilder.Build();
        }

        private static Signature FlipSignature(Signature signature)
        {
            UInt256 s = new(signature.SAsSpan, isBigEndian: true);
            UInt256 flippedS = SecP256k1Curve.N - s;
            return new Signature(signature.RAsSpan, flippedS.ToBigEndian(), signature.V == Signature.VOffset ? 28UL : 27UL);
        }

        [OneTimeSetUp]
        public static void OneTimeSetup() => KzgPolynomialCommitments.InitializeAsync().Wait();

        [SetUp]
        public void Setup()
        {
            _logManager = LimboLogs.Instance;
            _specProvider = MainnetSpecProvider.Instance;
            _ethereumEcdsa = new EthereumEcdsa(_specProvider.ChainId);
            _stateProvider = new TestReadOnlyStateProvider();
            _blockTree = new TestBlockTree();
            _blockProcessing = new BlockProcessingTracker();
            Block block = Build.A.Block.WithNumber(10000000 - 1).WithBaseFeePerGas(0)
                .WithGasLimit(FixtureHeadGasLimit).WithTimestamp(FixtureHeadTimestamp).TestObject;
            _blockTree.Head = block;
            _blockTree.BestSuggestedHeader = Build.A.BlockHeader.WithNumber(10000000).WithBaseFee(0).TestObject;
        }

        // The fixture is parallelizable and the pool's ledgers feed process-wide gauges, so an undisposed pool
        // keeps sweeping heads and mutating those gauges while sibling tests assert on them.
        [TearDown]
        public async Task TearDown()
        {
            if (_txPool is not null)
            {
                await _txPool.DisposeAsync();
            }
        }

        internal void AssertRejectedBlobBuffersAreReusedOnlyWhenOwned(bool pooled, bool ownsTransaction, string rejection)
        {
            if (rejection == "syncing")
            {
                _blockTree.Head = Build.A.Block.WithNumber(1).TestObject;
            }
            _txPool = CreatePool(new TxPoolConfig { MaxBlobTxSize = rejection == "translation" ? int.MaxValue : 1, ProofsTranslationEnabled = rejection == "translation" },
                rejection == "translation" ? GetOsakaSpecProvider() : null);
            MempoolTransaction tx = DecodeReceivedBlob(0x11, pooled);
            byte[] original = tx.NetworkWrapper!.Blobs[0];

            AcceptTxResult result = ownsTransaction
                ? ((IRecyclableTxPool)_txPool).SubmitOwnedTx(tx, peer: null, out _)
                : _txPool.SubmitTx(tx, TxHandlingOptions.None);
            Assert.That(result, Is.EqualTo(rejection switch
            {
                "syncing" => AcceptTxResult.Syncing,
                "translation" => AcceptTxResult.Invalid,
                _ => AcceptTxResult.MaxTxSizeExceeded
            }));

            MempoolTransaction next = DecodeReceivedBlob(0x22, pooled);
            byte[] nextBlob = next.NetworkWrapper!.Blobs[0];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ReferenceEquals(original, nextBlob), Is.EqualTo(ownsTransaction && pooled));
                Assert.That(nextBlob, Is.All.EqualTo(0x22));
                if (!ownsTransaction)
                {
                    Assert.That(tx.NetworkWrapper.Blobs[0], Is.SameAs(original));
                    Assert.That(original, Is.All.EqualTo(0x11));
                }
            }
            TxDecoder.TxObjectPool.Return(next.Transaction);
        }

        internal void AssertTrySubmitKnownSettlesOnlyAKnownHashThatNeedsNoBody(string scenario)
        {
            if (scenario == "syncing")
            {
                _blockTree.Head = Build.A.Block.WithNumber(1).TestObject;
            }
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            // A local transaction is accepted while syncing, so the hash is known to a syncing pool.
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            ValueHash256 hash = scenario == "unknown" ? TestItem.KeccakH : tx.Hash!;
            long known = Metrics.PendingTransactionsKnown;

            bool settled = ((IRecyclableTxPool)_txPool).TrySubmitKnown(in hash);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(settled, Is.EqualTo(scenario == "known"));
                Assert.That(Metrics.PendingTransactionsKnown - known, Is.EqualTo(settled ? 1 : 0));
            }
        }

        [Test, NonParallelizable]
        public void Duplicate_blob_returns_buffers_but_validation_rejection_keeps_them()
        {
            _txPool = CreatePool();
            MempoolTransaction first = DecodeReceivedBlob(0x11, pooled: true);
            byte[] firstBlob = first.NetworkWrapper!.Blobs[0];
            Assert.That((bool)_txPool.SubmitTx(first, TxHandlingOptions.None), Is.False);

            MempoolTransaction duplicate = DecodeReceivedBlob(0x11, pooled: true);
            byte[] duplicateBlob = duplicate.NetworkWrapper!.Blobs[0];
            Assert.That(((IRecyclableTxPool)_txPool).SubmitOwnedTx(duplicate, peer: null, out _), Is.EqualTo(AcceptTxResult.AlreadyKnown));

            MempoolTransaction next = DecodeReceivedBlob(0x22, pooled: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(next.NetworkWrapper!.Blobs[0], Is.SameAs(duplicateBlob));
                Assert.That(firstBlob, Is.All.EqualTo(0x11));
                Assert.That(first.NetworkWrapper, Is.Not.Null);
            }
            TxDecoder.TxObjectPool.Return(next.Transaction);
        }

        internal void AssertEarlyRejectionKeepsTransactionIntactAndReportsOwnership()
        {
            _txPool = CreatePool(new TxPoolConfig { MaxTxSize = 1 });
            Transaction tx = Build.A.Transaction.WithNonce(17).SignedAndResolved().TestObject;
            Hash256 hash = tx.Hash!;

            AcceptTxResult result = ((IRecyclableTxPool)_txPool).SubmitOwnedTx(tx, peer: null, out bool canRecycle);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.MaxTxSizeExceeded));
                Assert.That(canRecycle, Is.True);
                Assert.That(tx.Nonce, Is.EqualTo(17));
                Assert.That(tx.Hash, Is.EqualTo(hash));
                Assert.That(tx.Signature, Is.Not.Null);
            }

            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsTrace.Returns(true);
            ILogManager logManager = new OneLoggerLogManager(new ILogger(logger));
            bool logged = false;
            logger.When(l => l.Trace(Arg.Any<string>())).Do(_ =>
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(tx.Signature, Is.Not.Null);
                    Assert.That(tx.Nonce, Is.EqualTo(17));
                }
                logged = true;
            });
            using RecyclingProtocolHandler handler = new(_txPool, logManager);
            handler.Submit(tx);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(logged, Is.True);
                Assert.That(tx.Signature, Is.Null);
                Assert.That(tx.Nonce, Is.EqualTo(0));
            }
        }

        private sealed class RecyclingProtocolHandler(ITxPool pool, ILogManager logManager) : Eth62ProtocolHandler(
            Substitute.For<ISession>(), Substitute.For<Nethermind.Network.IMessageSerializationService>(),
            Substitute.For<INodeStatsManager>(), Substitute.For<ISyncServer>(),
            Substitute.For<IBackgroundTaskScheduler>(), pool, Substitute.For<IGossipPolicy>(), logManager)
        {
            internal void Submit(Transaction tx) => PrepareAndSubmitTransaction(tx, isTrace: true);
        }

        [Test]
        public void Accepted_transaction_is_not_recyclable()
        {
            _txPool = CreatePool();
            Transaction tx = GetTransaction(TestItem.PrivateKeyA, Address.Zero);
            AcceptTxResult result = ((IRecyclableTxPool)_txPool).SubmitOwnedTx(tx, peer: null, out bool canRecycle);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(canRecycle, Is.False);
                Assert.That(_txPool.TryGetPendingTransaction(tx.Hash, out MempoolTransaction? pending), Is.True);
                Assert.That(pending!.Transaction, Is.SameAs(tx));
            }
        }

        [Test]
        public void Plugin_filter_rejection_cannot_recycle_retained_transaction([Values] bool runBeforeHash)
        {
            RetainingRejectingFilter filter = new(runBeforeHash);
            _txPool = CreatePool(incomingTxFilter: filter);
            Transaction tx = GetTransaction(TestItem.PrivateKeyA, Address.Zero);

            AcceptTxResult result = ((IRecyclableTxPool)_txPool).SubmitOwnedTx(tx, peer: null, out bool canRecycle);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
                Assert.That(filter.Retained, Is.SameAs(tx));
                Assert.That(canRecycle, Is.False);
            }
        }

        private sealed class RetainingRejectingFilter(bool runBeforeHash) : IIncomingTxFilter
        {
            public Transaction Retained = null!;

            public bool RunBeforeHash => runBeforeHash;

            public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
            {
                Retained = tx.Transaction;
                return AcceptTxResult.Invalid;
            }
        }

        [Test]
        public async Task Derived_pool_rejection_cannot_recycle_retained_transaction()
        {
            _txPool = CreatePool();
            await _txPool.DisposeAsync();
            RetainingTxPool derived = new(_ethereumEcdsa, _headInfo, _logManager);
            _txPool = derived;
            Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;

            AcceptTxResult result = ((IRecyclableTxPool)derived).SubmitOwnedTx(tx, peer: null, out bool canRecycle);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
                Assert.That(derived.Retained.Transaction, Is.SameAs(tx));
                Assert.That(canRecycle, Is.False);
            }
        }

        private sealed class RetainingTxPool(IEthereumEcdsa ecdsa, IChainHeadInfoProvider headInfo, ILogManager logManager)
            : TxPool(ecdsa, new BlobTxStorage(), headInfo, new TxPoolConfig(),
                new TxValidator(TestBlockchainIds.ChainId), new SpecChangeTxValidator(TestBlockchainIds.ChainId),
                logManager, Comparer<MempoolTransaction>.Create(static (_, _) => 0), TestFrameTxWidthLedger.For(new TxPoolConfig())), ITxPool
        {
            public MempoolTransaction Retained = null!;

            AcceptTxResult ITxPool.SubmitTx(MempoolTransaction tx, TxHandlingOptions handlingOptions)
            {
                Retained = tx.Transaction;
                return AcceptTxResult.Invalid;
            }
        }

        [Test]
        public void Validation_rejection_is_not_recyclable_but_its_duplicate_is()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction.WithGasLimit(1).SignedAndResolved().TestObject;
            byte[] encoded = TxDecoder.Instance.Encode(tx);
            RlpReader reader = new(encoded);
            Transaction duplicate = TxDecoder.Instance.Decode(ref reader)!;

            AcceptTxResult invalid = ((IRecyclableTxPool)_txPool).SubmitOwnedTx(tx, peer: null, out bool canRecycleInvalid);
            AcceptTxResult known = ((IRecyclableTxPool)_txPool).SubmitOwnedTx(duplicate, peer: null, out bool canRecycleDuplicate);

            using (Assert.EnterMultipleScope())
            {
                Assert.That((bool)invalid, Is.False);
                Assert.That(canRecycleInvalid, Is.False);
                Assert.That(known, Is.EqualTo(AcceptTxResult.AlreadyKnown));
                Assert.That(canRecycleDuplicate, Is.True);
                Assert.That(tx.Signature, Is.Not.Null);
            }
        }

        private static MempoolTransaction DecodeReceivedBlob(byte fill, bool pooled)
        {
            byte[] blob = new byte[CkzgLib.Ckzg.BytesPerBlob];
            Array.Fill(blob, fill);
            Transaction source = Build.A.Transaction.WithType(TxType.Blob)
                .WithMaxFeePerGas(1.GWei).WithMaxPriorityFeePerGas(1.GWei)
                .WithMaxFeePerBlobGas(1).WithBlobVersionedHashes(1).TestObject;
            source.Signature = new Signature(1, 2, 27);
            RlpReader reader = new(MempoolTxDecoder.Instance.Encode(new MempoolTransaction(source, new ShardBlobNetworkWrapper([blob], [], [], ProofVersion.V0))));
            return MempoolTxDecoder.Instance.Decode(ref reader, pooled ? RlpBehaviors.PoolBlobBuffers : RlpBehaviors.None)!;
        }

        [TestCase(false, TestName = "should_add_peers")]
        [TestCase(true, TestName = "should_add_and_delete_peers")]
        public void should_manage_peers(bool removePeers)
        {
            _txPool = CreatePool();
            IDictionary<ITxPoolPeer, PrivateKey> peers = GetPeers();

            foreach ((ITxPoolPeer peer, _) in peers)
            {
                _txPool.AddPeer(peer);
            }

            if (removePeers)
            {
                foreach ((ITxPoolPeer peer, _) in peers)
                {
                    _txPool.RemovePeer(peer.Id);
                }
            }
        }

        [Test]
        public void should_ignore_transactions_with_different_chain_id()
        {
            _txPool = CreatePool(null, new TestSpecProvider(Shanghai.Instance));
            EthereumEcdsa ecdsa = new(BlockchainIds.Sepolia); // default is mainnet, we're passing sepolia
            Transaction tx = Build.A.Transaction.SignedAndResolved(ecdsa, TestItem.PrivateKeyA).TestObject;
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
            }
        }

        [Test]
        public void should_ignore_transactions_with_insufficient_intrinsic_gas()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction
                .WithData(new byte[]
                {
                    127, 243, 106, 181, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 145, 162, 136, 9, 81, 126, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                    0, 128, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 188, 120, 128, 96, 158, 141, 79, 126, 233, 131, 209, 47, 215, 166, 85, 190, 220, 187, 180, 115, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                    0, 0, 0, 96, 44, 207, 221, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 233, 29, 21, 62, 11, 65, 81, 138, 44, 232, 221, 61, 121,
                    68, 250, 134, 52, 99, 169, 125, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 183, 211, 17, 226, 235, 85, 242, 246, 138, 148, 64, 218, 56, 231, 152, 146, 16, 185, 160, 94, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 22, 226, 139,
                    67, 163, 88, 22, 43, 150, 247, 11, 77, 225, 76, 152, 164, 70, 95, 37
                })
                .SignedAndResolved()
                .TestObject;

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
            }
        }

        [Test]
        public void should_validate_eip2780_intrinsic_gas_after_sender_recovery([Values] bool selfTransfer, [Values] bool valueTransfer)
        {
            _txPool = CreatePool(null, new TestSpecProvider(Amsterdam.Instance));
            Address sender = TestItem.PrivateKeyA.Address;
            Transaction tx = Build.A.Transaction
                .WithTo(selfTransfer ? sender : TestItem.AddressB)
                .WithValue(valueTransfer ? 1 : 0)
                .WithGasLimit(GasCostOf.TransactionEip2780)
                .Signed(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            EnsureSenderBalance(sender, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            AcceptTxResult expected = selfTransfer ? AcceptTxResult.Accepted : AcceptTxResult.Invalid;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tx.SenderAddress, Is.EqualTo(sender));
                Assert.That(result, Is.EqualTo(expected));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(selfTransfer ? 1 : 0));
                Assert.That(tx.IntrinsicGasMemo, Is.Null);
            }
        }

        [Test]
        public void should_reject_irrecoverable_eip2780_intrinsic_gas_before_sender_recovery()
        {
            Address sender = TestItem.PrivateKeyA.Address;
            Transaction tx = Build.A.Transaction
                .WithTo(sender)
                .WithValue(0)
                .WithGasLimit(GasCostOf.TransactionEip2780 - 1)
                .Signed(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            _txPool = CreatePool(
                specProvider: new TestSpecProvider(Amsterdam.Instance),
                ethereumEcdsa: NullEthereumEcdsa.Instance);

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

            Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
        }

        [Test]
        public void should_reject_wrong_chain_id_before_sender_recovery()
        {
            ulong wrongChainId = TestBlockchainIds.ChainId + 1;
            EthereumEcdsa wrongChainEcdsa = new(wrongChainId);
            Address sender = TestItem.PrivateKeyA.Address;
            Transaction tx = Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithTo(sender)
                .WithValue(0)
                .WithGasLimit(GasCostOf.TransactionEip2780)
                .Signed(wrongChainEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            _txPool = CreatePool(
                specProvider: new TestSpecProvider(Amsterdam.Instance),
                ethereumEcdsa: NullEthereumEcdsa.Instance);

            Assert.That(tx.ChainId, Is.EqualTo(wrongChainId), "precondition: the transaction targets a different chain");
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

            Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
        }

        [TestCase(true, GasCostOf.TransactionEip2780)]
        [TestCase(false, GasCostOf.TransactionEip2780 + Eip8038Constants.ColdAccountAccess)]
        public async Task should_build_eip2780_transaction_with_intrinsic_gas_after_txpool_sender_recovery(
            bool selfTransfer,
            ulong expectedGasUsed)
        {
            TestSpecProvider specProvider = new(Amsterdam.Instance) { AllowTestChainOverride = false };
            using BasicTestBlockchain chain = await BasicTestBlockchain.Create(b => b.AddSingleton<ISpecProvider>(specProvider));
            _txPool = CreatePool(null, specProvider);
            Address sender = TestItem.PrivateKeyB.Address;
            ulong nonce = chain.StateReader.GetNonce(chain.BlockTree.Head!.Header, sender);
            Transaction tx = Build.A.Transaction
                .WithTo(selfTransfer ? sender : TestItem.AddressC)
                .WithValue(0)
                .WithNonce(nonce)
                .WithGasLimit(100_000)
                .Signed(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;
            EnsureSenderBalance(sender, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            Block block = await chain.AddBlock(_txPool.GetPendingTransactions().Single().Transaction);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(tx.SenderAddress, Is.EqualTo(sender));
                Assert.That(chain.ReceiptStorage.Get(block)[0].GasUsed, Is.EqualTo(expectedGasUsed));
                Assert.That(block.GasUsed, Is.EqualTo(expectedGasUsed));
            }
        }

        [Test]
        public void should_reject_unsigned_eip2780_transaction_before_sender_recovery()
        {
            Transaction tx = Build.A.Transaction
                .WithTo(TestItem.AddressA)
                .WithValue(0)
                .WithGasLimit(GasCostOf.TransactionEip2780)
                .Signed(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            _ = tx.Hash;
            tx.Signature = null;
            _txPool = CreatePool(
                specProvider: new TestSpecProvider(Amsterdam.Instance),
                ethereumEcdsa: NullEthereumEcdsa.Instance);

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

            Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
        }

        [Test]
        public void should_only_format_intrinsic_cap_details_for_local_transactions(
            [Values(TxHandlingOptions.None, TxHandlingOptions.PersistentBroadcast)] TxHandlingOptions handlingOptions)
        {
            byte[] data = new byte[262_000];
            data.AsSpan().Fill(0xff);
            _txPool = CreatePool(new TxPoolConfig { MaxTxSize = 1_100_000 }, new TestSpecProvider(Amsterdam.Instance));
            Transaction tx = Build.A.Transaction
                .WithTo(TestItem.AddressC)
                .WithData(data)
                .WithGasLimit(Eip7825Constants.DefaultTxGasLimitCap)
                .Signed(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;

            AcceptTxResult result = _txPool.SubmitTx(tx, handlingOptions);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
                Assert.That(result.ToString(), Does.Contain("intrinsic gas too low"));
                Assert.That(tx.IntrinsicGasMemo, Is.Null);
                Assert.That(result.ToString(), handlingOptions == TxHandlingOptions.PersistentBroadcast
                    ? Does.Contain("exceeded cap of 16777216")
                    : Does.Not.Contain("exceeded cap"));
            }
        }

        [Test]
        public void should_validate_eip2780_intrinsic_cap_after_sender_recovery([Values(TxHandlingOptions.None, TxHandlingOptions.PersistentBroadcast)] TxHandlingOptions handlingOptions)
        {
            const long maxTxSize = 1_100_000;
            OverridableReleaseSpec spec = new(Amsterdam.Instance)
            {
                IsEip7623Enabled = false,
                IsEip7976Enabled = false,
            };
            ulong dataCostPerByte = GasCostOf.TxDataZero * spec.GasCosts.TxDataNonZeroMultiplier;
            int dataLength = checked((int)((Eip7825Constants.DefaultTxGasLimitCap - GasCostOf.TransactionEip2780) / dataCostPerByte));
            byte[] data = new byte[dataLength];
            data.AsSpan().Fill(1);
            _txPool = CreatePool(new TxPoolConfig { MaxTxSize = maxTxSize }, new TestSpecProvider(spec));
            Address sender = TestItem.PrivateKeyA.Address;
            Transaction tx = Build.A.Transaction
                .WithTo(sender)
                .WithValue(0)
                .WithData(data)
                .WithGasLimit(Eip7825Constants.DefaultTxGasLimitCap)
                .Signed(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            EnsureSenderBalance(sender, UInt256.MaxValue);

            TxValidator validator = new(_specProvider.ChainId);
            ValidationResult beforeRecovery = validator.IsWellFormed(tx, spec);
            AcceptTxResult result = _txPool.SubmitTx(tx, handlingOptions);
            ValidationResult afterRecovery = validator.IsWellFormed(tx, spec);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(beforeRecovery.AsBool(), Is.False);
                Assert.That(tx.SenderAddress, Is.EqualTo(sender));
                Assert.That(afterRecovery.AsBool(), Is.True);
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }
        }

        [Test]
        public async Task should_evict_transactions_that_become_under_gassed_after_fork()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            TestSpecProvider provider = new(Osaka.Instance)
            {
                NextForkSpec = Amsterdam.Instance,
                ForkOnBlockNumber = head.Number + 1
            };

            Transaction transaction = Build.A.Transaction
                .WithType(TxType.AccessList)
                .WithAccessList(BuildUnderGassedAccessList())
                .WithGasLimit(UnderGassedTransactionGasLimit)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            Transaction followUpTransaction = Build.A.Transaction
                .WithType(TxType.AccessList)
                .WithAccessList(BuildUnderGassedAccessList())
                .WithGasLimit(TxGasLimit)
                .WithNonce(transaction.Nonce + 1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _txPool = CreatePool(specProvider: provider);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(followUpTransaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2));

            await AddEmptyBlock();
            AssertRevalidatedForHead();

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);

            _blockTree.BestSuggestedHeader = head.Header;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);
            AssertRevalidatedForHead();

            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        [Test]
        public async Task should_revalidate_when_head_spec_changes_during_construction()
        {
            BlobTxStorage storage = new();
            _txPool = CreatePool(specProvider: new TestSpecProvider(Prague.Instance), txStorage: storage);
            Assert.That(
                () => ((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker(),
                Is.Not.Null.After(Timeout, 10));
            await _txPool.DisposeAsync();

            IChainHeadSpecProvider changingSpecProvider = Substitute.For<IChainHeadSpecProvider>();
            // Both pools are empty, so UpdateBucketsWithoutRevalidation consumes no head-spec read:
            // ObserveHeadSpec and InitializeValidatedSpec see Prague; the final startup check sees Osaka.
            changingSpecProvider.GetCurrentHeadSpec().Returns(Prague.Instance, Prague.Instance, Osaka.Instance);
            changingSpecProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(Osaka.Instance);
            ChainHeadInfoProvider headInfo = new(changingSpecProvider, _blockTree, _stateProvider, _blockProcessing);

            _txPool = CreatePool(
                specProvider: new TestSpecProvider(Prague.Instance),
                chainHeadInfoProvider: headInfo,
                txStorage: storage);

            Assert.That(
                () => _txPool.IsRevalidatedFor(Build.A.BlockHeader.TestObject),
                Is.True.After(Timeout, 10));
        }

        [Test]
        public async Task should_remember_fork_invalidated_transaction_when_insufficient_balance_dumps_bucket()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Osaka.Instance)
            {
                NextForkSpec = Amsterdam.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            Transaction transaction = Build.A.Transaction
                .WithType(TxType.AccessList)
                .WithAccessList(BuildUnderGassedAccessList())
                .WithGasLimit(UnderGassedTransactionGasLimit)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            _txPool = CreatePool(specProvider: provider);
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            EnsureSenderBalance(TestItem.AddressA, UInt256.Zero);
            await AddEmptyBlock();
            AssertRevalidatedForHead();
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            int pendingTransactionsCount = _txPool.GetPendingTransactionsCount();
            AcceptTxResult resubmissionResult = _txPool.SubmitTx(transaction, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(pendingTransactionsCount, Is.Zero);
                Assert.That(resubmissionResult, Is.EqualTo(AcceptTxResult.AlreadyKnown));
            }
        }

        [Test]
        public async Task should_evict_transactions_that_exceed_the_gas_limit_cap_after_fork()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 1
            };

            _txPool = CreatePool(new TxPoolConfig { GasLimit = long.MaxValue }, provider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            Transaction transaction = Build.A.Transaction
                .WithGasLimit(Eip7825Constants.DefaultTxGasLimitCap + 1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));

            await AddEmptyBlock();
            AssertRevalidatedForHead();

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
        }

        [Test]
        public async Task should_evict_transaction_type_disabled_by_reorg()
        {
            Block preForkHead = _blockTree.Head!;
            Block forkHead = Build.A.Block.WithNumber(preForkHead.Number + 1).TestObject;
            TestSpecProvider provider = new(Cancun.Instance)
            {
                NextForkSpec = Prague.Instance,
                ForkOnBlockNumber = forkHead.Number
            };
            _blockTree.BestSuggestedHeader = forkHead.Header;

            _txPool = CreatePool(specProvider: provider);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            Transaction transaction = Build.A.Transaction
                .WithType(TxType.SetCode)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(100_000)
                .WithAuthorizationCode(_ethereumEcdsa.Sign(TestItem.PrivateKeyA, provider.ChainId, TestItem.AddressC, 0))
                .WithTo(TestItem.AddressA)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;

            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            _blockTree.BestSuggestedHeader = preForkHead.Header;
            await RaiseBlockAddedToMainAndWaitForNewHead(preForkHead, forkHead);
            Assert.That(() => _txPool.IsRevalidatedFor(preForkHead.Header), Is.True.After(Timeout, 10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
            }
        }

        [Test]
        public void should_recover_authorities_only_for_set_code_replacement_that_can_replace([Values] bool bumpsFee)
        {
            TestSpecProvider provider = new(Prague.Instance);
            _txPool = CreatePool(specProvider: provider);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            Transaction SetCodeTx(UInt256 fee, UInt256 value) => Build.A.Transaction
                .WithType(TxType.SetCode)
                .WithMaxFeePerGas(fee)
                .WithMaxPriorityFeePerGas(fee)
                .WithGasLimit(100_000)
                .WithValue(value)
                .WithAuthorizationCode(_ethereumEcdsa.Sign(TestItem.PrivateKeyA, provider.ChainId, TestItem.AddressC, 0))
                .WithTo(TestItem.AddressA)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;

            Assert.That(_txPool.SubmitTx(SetCodeTx(9.GWei, 1), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Transaction replacement = SetCodeTx(bumpsFee ? 10.GWei : 9.GWei, 2);
            AcceptTxResult result = _txPool.SubmitTx(replacement, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(bumpsFee ? AcceptTxResult.Accepted : AcceptTxResult.ReplacementNotAllowed));
                Assert.That(replacement.AuthorizationList![0].Authority, bumpsFee ? Is.EqualTo(TestItem.AddressA) : Is.Null);
            }
        }

        [Test]
        public async Task should_evict_transaction_above_init_code_limit_after_fork()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            OverridableReleaseSpec preForkSpec = new(Shanghai.Instance) { IsEip3860Enabled = false };
            OverridableReleaseSpec postForkSpec = new(Shanghai.Instance) { IsEip3860Enabled = true };
            TestSpecProvider provider = new(preForkSpec)
            {
                NextForkSpec = postForkSpec,
                ForkOnBlockNumber = head.Number + 1
            };
            Transaction transaction = Build.A.Transaction
                .WithTo(null)
                .WithValue(0)
                .WithData(new byte[checked((int)postForkSpec.MaxInitCodeSize + 1)])
                .WithGasLimit(TxGasLimit)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            _txPool = CreatePool(specProvider: provider);

            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await AddEmptyBlock();
            AssertRevalidatedForHead();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
                Assert.That(_txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader), Is.True);
            }
        }

        [Test]
        public async Task should_evict_high_s_signature_after_eip2_fork()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            OverridableReleaseSpec preForkSpec = new(Homestead.Instance) { IsEip2Enabled = false };
            OverridableReleaseSpec postForkSpec = new(Homestead.Instance) { IsEip2Enabled = true };
            TestSpecProvider provider = new(preForkSpec)
            {
                NextForkSpec = postForkSpec,
                ForkOnBlockNumber = head.Number + 1
            };
            Transaction transaction = Build.A.Transaction
                .WithTo(TestItem.AddressB)
                .WithValue(0)
                .Signed(_ethereumEcdsa, TestItem.PrivateKeyA, isEip155Enabled: false)
                .With(tx => tx.Signature = FlipSignature(tx.Signature!))
                .WithSenderAddress(TestItem.AddressA)
                .TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            _txPool = CreatePool(specProvider: provider);

            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await AddEmptyBlock();
            AssertRevalidatedForHead();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
                Assert.That(_txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader), Is.True);
            }
        }

        [Test]
        public async Task should_evict_wrong_chain_signature_after_eip155_fork()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            OverridableReleaseSpec preForkSpec = new(SpuriousDragon.Instance)
            {
                IsEip155Enabled = false,
                ValidateChainId = false
            };
            OverridableReleaseSpec postForkSpec = new(SpuriousDragon.Instance)
            {
                IsEip155Enabled = true,
                ValidateChainId = true
            };
            TestSpecProvider provider = new(preForkSpec)
            {
                NextForkSpec = postForkSpec,
                ForkOnBlockNumber = head.Number + 1
            };
            EthereumEcdsa wrongChainEcdsa = new(_specProvider.ChainId + 1);
            Transaction transaction = Build.A.Transaction
                .WithTo(TestItem.AddressB)
                .WithValue(0)
                .Signed(wrongChainEcdsa, TestItem.PrivateKeyA)
                .WithSenderAddress(TestItem.AddressA)
                .TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            _txPool = CreatePool(specProvider: provider);

            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await AddEmptyBlock();
            AssertRevalidatedForHead();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
                Assert.That(_txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader), Is.True);
            }
        }

        /// <remarks>
        /// Where the spec does not validate chain ids, the pool accepts a legacy signature made for another chain, and block
        /// processing recovers its signer over the chain id the signature carries.
        /// </remarks>
        [Test]
        public void Legacy_signature_for_another_chain_is_pooled_as_its_signer_where_chain_ids_are_not_validated()
        {
            TestSpecProvider provider = new(new OverridableReleaseSpec(SpuriousDragon.Instance) { ValidateChainId = false });
            Transaction transaction = Build.A.Transaction
                .WithTo(TestItem.AddressB)
                .WithValue(0)
                .Signed(new EthereumEcdsa(_specProvider.ChainId + 1), TestItem.PrivateKeyA)
                .TestObject;
            // The address the signature gives when recovered without its own chain id; funded, so only the sender decides.
            Address otherAddress = _ethereumEcdsa.RecoverAddress(transaction)!;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(otherAddress, UInt256.MaxValue);
            _txPool = CreatePool(specProvider: provider);

            AcceptTxResult result = _txPool.SubmitTx(transaction, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(otherAddress, Is.Not.EqualTo(TestItem.AddressA), "precondition: without its chain id the signature recovers another address");
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(transaction.SenderAddress, Is.EqualTo(TestItem.AddressA));
            }
        }

        [Test]
        public async Task should_run_spec_change_validation_only_at_fork_boundary()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 2
            };
            ISpecChangeTxValidator specChangeTxValidator = Substitute.For<ISpecChangeTxValidator>();
            specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(ValidationResult.Success);
            specChangeTxValidator.IsWellFormedAfterFullValidation(
                    Arg.Any<Transaction>(),
                    Arg.Any<IReleaseSpec>())
                .Returns(ValidationResult.Success);

            _txPool = CreatePool(specProvider: provider, specChangeTxValidator: specChangeTxValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            Transaction transaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;

            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            specChangeTxValidator.Received(1).IsWellFormedAfterFullValidation(
                transaction,
                Prague.Instance);
            specChangeTxValidator.ClearReceivedCalls();
            Assert.That(_txPool.IsRevalidatedFor(Build.A.BlockHeader.WithNumber(head.Number + 1).TestObject), Is.True);

            await AddEmptyBlock();

            specChangeTxValidator.DidNotReceiveWithAnyArgs().IsWellFormed(default!, default!);

            Block nextBlock = Build.A.Block.WithNumber(head.Number + 2).TestObject;
            _blockTree.BestSuggestedHeader = nextBlock.Header;
            Assert.That(_txPool.IsRevalidatedFor(nextBlock.Header), Is.False);
            await RaiseBlockAddedToMainAndWaitForNewHead(nextBlock);
            Assert.That(() => _txPool.IsRevalidatedFor(nextBlock.Header), Is.True.After(Timeout, 10));

            specChangeTxValidator.Received(1).IsWellFormed(transaction, Osaka.Instance);
            Assert.That(_txPool.IsRevalidatedFor(nextBlock.Header), Is.True);
        }

        [Test]
        public async Task should_report_fork_state_safe_after_empty_pool_crosses_fork()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            _txPool = CreatePool(specProvider: provider);

            await AddEmptyBlock();

            AssertRevalidatedForHead();
        }

        [Test]
        public async Task should_drop_revalidated_state_when_transaction_is_accepted_under_another_spec()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            _txPool = CreatePool(specProvider: provider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            Assert.That(_txPool.SubmitTx(Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject,
                TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await AddEmptyBlock();
            BlockHeader forkHeader = _blockTree.BestSuggestedHeader;
            Assert.That(() => _txPool.IsRevalidatedFor(forkHeader), Is.True.After(Timeout, 10));

            // A reorg back below the fork makes the pool accept transactions under the previous rules again,
            // which stops the mark left by the walk for the fork spec from covering the pool.
            _blockTree.BestSuggestedHeader = head.Header;
            Assert.That(_txPool.SubmitTx(Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject,
                TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            _blockTree.BestSuggestedHeader = forkHeader;
            Assert.That(_txPool.IsRevalidatedFor(forkHeader), Is.False);
        }

        [Test]
        public void should_keep_latest_revalidation_request_when_an_older_request_arrives_last()
        {
            LatestRevalidationRequest request = new();

            request.Update(2);
            request.Update(1);

            Assert.That(request.Generation, Is.EqualTo(2));
        }

        [Test]
        public async Task should_retry_spec_change_revalidation_after_failure()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            ITxValidator specChangeTxValidator = Substitute.For<ITxValidator>();
            TaskCompletionSource revalidationFailureTriggered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim allowRevalidation = new(false);
            int validationAttempts = 0;
            specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(callInfo =>
            {
                if (!ReferenceEquals(callInfo.Arg<IReleaseSpec>(), Osaka.Instance))
                {
                    return ValidationResult.Success;
                }

                Interlocked.Increment(ref validationAttempts);
                if (!allowRevalidation.IsSet)
                {
                    revalidationFailureTriggered.TrySetResult();
                    throw new InvalidOperationException();
                }

                return ValidationResult.Success;
            });

            _txPool = CreatePool(specProvider: provider, specChangeTxValidator: specChangeTxValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            Transaction transaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            Transaction unaffordableTransaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(unaffordableTransaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            EnsureSenderBalance(TestItem.AddressB, UInt256.Zero);

            Block forkBlock = Build.A.Block.WithNumber(head.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = forkBlock.Header;
            Task forkHeadProcessed = Wait.ForEventCondition<Block>(
                CancellationToken.None,
                handler => _txPool.TxPoolHeadChanged += handler,
                handler => _txPool.TxPoolHeadChanged -= handler,
                block => block.Hash == forkBlock.Hash);
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(forkBlock));
            await revalidationFailureTriggered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await forkHeadProcessed.WaitAsync(TimeSpan.FromSeconds(10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.IsRevalidatedFor(forkBlock.Header), Is.False);
                Assert.That(() => _txPool.GetPendingTransactionsCount(), Is.EqualTo(1).After(Timeout, 10));
                Assert.That(_txPool.ContainsTx(transaction.Hash!, transaction.Type), Is.True);
            }

            allowRevalidation.Set();

            Block nextBlock = Build.A.Block.WithNumber(forkBlock.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = nextBlock.Header;
            await RaiseBlockAddedToMainAndWaitForNewHead(nextBlock);
            Assert.That(() => _txPool.IsRevalidatedFor(nextBlock.Header), Is.True.After(Timeout, 10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.IsRevalidatedFor(nextBlock.Header), Is.True);
                Assert.That(validationAttempts, Is.GreaterThanOrEqualTo(2));
            }
        }

        [Test]
        public async Task should_reconcile_buckets_when_spec_change_revalidation_is_abandoned()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            Transaction retainedTransaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            Transaction unaffordableTransaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;
            TaskCompletionSource firstPassStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource secondPassStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> firstPassReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> secondPassReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim releaseFirstPass = new(false);
            using ManualResetEventSlim releaseSecondPass = new(false);
            int retainedTransactionValidations = 0;
            ISpecChangeTxValidator specChangeTxValidator = Substitute.For<ISpecChangeTxValidator>();
            specChangeTxValidator.IsWellFormedAfterFullValidation(
                    Arg.Any<Transaction>(),
                    Arg.Any<IReleaseSpec>())
                .Returns(ValidationResult.Success);
            specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(callInfo =>
            {
                if (ReferenceEquals(callInfo.Arg<Transaction>(), retainedTransaction))
                {
                    int validation = Interlocked.Increment(ref retainedTransactionValidations);
                    if (validation == 1)
                    {
                        firstPassStarted.TrySetResult();
                        firstPassReleased.TrySetResult(releaseFirstPass.Wait(TimeSpan.FromSeconds(10)));
                    }
                    else if (validation == 2)
                    {
                        secondPassStarted.TrySetResult();
                        secondPassReleased.TrySetResult(releaseSecondPass.Wait(TimeSpan.FromSeconds(10)));
                    }
                }

                return ValidationResult.Success;
            });

            _txPool = CreatePool(specProvider: provider, specChangeTxValidator: specChangeTxValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(retainedTransaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(unaffordableTransaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            EnsureSenderBalance(TestItem.AddressB, UInt256.Zero);

            Block forkBlock = Build.A.Block.WithNumber(head.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = forkBlock.Header;
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(forkBlock));
            await firstPassStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Block rollbackBlock = Build.A.Block.WithNumber(head.Number).TestObject;
            _blockTree.BestSuggestedHeader = rollbackBlock.Header;
            Task rollbackProcessed = Wait.ForEventCondition<Block>(
                CancellationToken.None,
                handler => _txPool.TxPoolHeadChanged += handler,
                handler => _txPool.TxPoolHeadChanged -= handler,
                block => block.Hash == rollbackBlock.Hash);
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(rollbackBlock));

            try
            {
                await rollbackProcessed.WaitAsync(TimeSpan.FromSeconds(10));
                releaseFirstPass.Set();
                await secondPassStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(await firstPassReleased.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(_txPool.ContainsTx(retainedTransaction.Hash!, retainedTransaction.Type), Is.True);
                    Assert.That(_txPool.ContainsTx(unaffordableTransaction.Hash!, unaffordableTransaction.Type), Is.False);
                    Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                }
            }
            finally
            {
                releaseFirstPass.Set();
                releaseSecondPass.Set();
            }

            Assert.That(await secondPassReleased.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(() => _txPool.IsRevalidatedFor(rollbackBlock.Header), Is.True.After(Timeout, 10));
        }

        [Test]
        public async Task should_apply_revalidation_evictions_when_head_advances_during_pass()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            TaskCompletionSource revalidationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim releaseRevalidation = new(false);
            int validationAttempts = 0;
            Transaction invalidTransaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            Transaction validTransaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;
            ITxValidator specChangeTxValidator = Substitute.For<ITxValidator>();
            specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(callInfo =>
            {
                if (!ReferenceEquals(callInfo.Arg<IReleaseSpec>(), Osaka.Instance))
                {
                    return ValidationResult.Success;
                }

                Interlocked.Increment(ref validationAttempts);
                revalidationStarted.TrySetResult();
                Assert.That(
                    releaseRevalidation.Wait(TimeSpan.FromSeconds(10)),
                    Is.True,
                    "Timed out waiting to release fork revalidation.");
                return ReferenceEquals(callInfo.Arg<Transaction>(), invalidTransaction)
                    ? new ValidationResult("fork rejection")
                    : ValidationResult.Success;
            });

            _txPool = CreatePool(specProvider: provider, specChangeTxValidator: specChangeTxValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(invalidTransaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(validTransaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block forkBlock = Build.A.Block.WithNumber(head.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = forkBlock.Header;
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(forkBlock));
            await revalidationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Block nextBlock = Build.A.Block.WithNumber(forkBlock.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = nextBlock.Header;
            Task nextHeadProcessed = Wait.ForEventCondition<Block>(
                CancellationToken.None,
                handler => _txPool.TxPoolHeadChanged += handler,
                handler => _txPool.TxPoolHeadChanged -= handler,
                block => block.Hash == nextBlock.Hash);
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(nextBlock));
            releaseRevalidation.Set();

            await nextHeadProcessed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(() => _txPool.IsRevalidatedFor(nextBlock.Header), Is.True.After(Timeout, 10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(validationAttempts, Is.EqualTo(2));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.ContainsTx(invalidTransaction.Hash!, invalidTransaction.Type), Is.False);
                Assert.That(_txPool.ContainsTx(validTransaction.Hash!, validTransaction.Type), Is.True);
                Assert.That(_txPool.IsRevalidatedFor(nextBlock.Header), Is.True);
            }
        }

        [Test]
        public async Task should_restart_revalidation_after_head_spec_changes_and_returns_during_pass()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            TaskCompletionSource revalidationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim releaseRevalidation = new(false);
            Transaction existingTransaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            Transaction invalidUnderOsaka = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;
            ITxValidator specChangeTxValidator = Substitute.For<ITxValidator>();
            specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(callInfo =>
            {
                if (!ReferenceEquals(callInfo.Arg<IReleaseSpec>(), Osaka.Instance))
                {
                    return ValidationResult.Success;
                }

                revalidationStarted.TrySetResult();
                Assert.That(
                    releaseRevalidation.Wait(TimeSpan.FromSeconds(10)),
                    Is.True,
                    "Timed out waiting to release fork revalidation.");
                return ReferenceEquals(callInfo.Arg<Transaction>(), invalidUnderOsaka)
                    ? new ValidationResult("fork rejection")
                    : ValidationResult.Success;
            });

            _txPool = CreatePool(specProvider: provider, specChangeTxValidator: specChangeTxValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            Assert.That(_txPool.SubmitTx(existingTransaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block forkBlock = Build.A.Block.WithNumber(head.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = forkBlock.Header;
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(forkBlock));
            await revalidationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Block rollbackBlock = Build.A.Block.WithNumber(head.Number).TestObject;
            _blockTree.BestSuggestedHeader = rollbackBlock.Header;
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(rollbackBlock));
            Assert.That(_txPool.SubmitTx(invalidUnderOsaka, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block finalBlock = Build.A.Block.WithNumber(forkBlock.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = finalBlock.Header;
            Task finalHeadProcessed = Wait.ForEventCondition<Block>(
                CancellationToken.None,
                handler => _txPool.TxPoolHeadChanged += handler,
                handler => _txPool.TxPoolHeadChanged -= handler,
                block => block.Hash == finalBlock.Hash);
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(finalBlock));
            releaseRevalidation.Set();

            await finalHeadProcessed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(() => _txPool.IsRevalidatedFor(finalBlock.Header), Is.True.After(Timeout, 10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.ContainsTx(invalidUnderOsaka.Hash!, invalidUnderOsaka.Type), Is.False);
                Assert.That(_txPool.IsRevalidatedFor(finalBlock.Header), Is.True);
            }
        }

        [Test]
        [NonParallelizable]
        public async Task should_revalidate_after_queued_fork_reorg()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            ITxValidator specChangeTxValidator = Substitute.For<ITxValidator>();
            specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(ValidationResult.Success);

            _txPool = CreatePool(specProvider: provider, specChangeTxValidator: specChangeTxValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            Transaction transaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;

            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            ReaderWriterLockSlim newHeadLock = GetNewHeadLock();
            Block forkBlock = Build.A.Block.WithNumber(head.Number + 1).TestObject;
            Transaction forkSpecTransaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;
            Task finalHeadProcessed = Wait.ForEventCondition<Block>(
                CancellationToken.None,
                handler => _txPool.TxPoolHeadChanged += handler,
                handler => _txPool.TxPoolHeadChanged -= handler,
                block => block.Hash == head.Hash);

            // Holding the read lock keeps both head changes queued, so the pool accepts a transaction under the
            // fork rules and then falls back below the fork without ever being walked in between.
            newHeadLock.EnterReadLock();
            try
            {
                _blockTree.BestSuggestedHeader = forkBlock.Header;
                _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(forkBlock));
                Assert.That(_txPool.SubmitTx(forkSpecTransaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                specChangeTxValidator.ClearReceivedCalls();

                _blockTree.BestSuggestedHeader = head.Header;
                _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(head, forkBlock));

                Assert.That(_txPool.IsRevalidatedFor(head.Header), Is.False);
            }
            finally
            {
                newHeadLock.ExitReadLock();
            }

            await finalHeadProcessed.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(() => _txPool.IsRevalidatedFor(head.Header), Is.True.After(Timeout, 10));

            using (Assert.EnterMultipleScope())
            {
                specChangeTxValidator.Received(1).IsWellFormed(transaction, Prague.Instance);
                specChangeTxValidator.Received(1).IsWellFormed(forkSpecTransaction, Prague.Instance);
                Assert.That(_txPool.IsRevalidatedFor(head.Header), Is.True);
            }
        }

        [Test]
        [NonParallelizable]
        public async Task should_keep_submission_production_and_head_processing_responsive_during_revalidation()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Prague.Instance)
            {
                NextForkSpec = Osaka.Instance,
                ForkOnBlockNumber = head.Number + 1
            };
            Transaction transaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            Transaction concurrentTransaction = Build.A.Transaction
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;
            TaskCompletionSource revalidationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim releaseRevalidation = new(false);
            ITxValidator specChangeTxValidator = Substitute.For<ITxValidator>();
            specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(callInfo =>
            {
                if (ReferenceEquals(callInfo.Arg<Transaction>(), transaction)
                    && ReferenceEquals(callInfo.Arg<IReleaseSpec>(), Osaka.Instance))
                {
                    revalidationStarted.TrySetResult();
                    Assert.That(
                        releaseRevalidation.Wait(TimeSpan.FromSeconds(10)),
                        Is.True,
                        "Timed out waiting to release fork revalidation.");
                }

                return ValidationResult.Success;
            });

            _txPool = CreatePool(specProvider: provider, specChangeTxValidator: specChangeTxValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block forkBlock = Build.A.Block.WithNumber(head.Number + 1).TestObject;
            _blockTree.BestSuggestedHeader = forkBlock.Header;
            Task headProcessed = Wait.ForEventCondition<Block>(
                CancellationToken.None,
                handler => _txPool.TxPoolHeadChanged += handler,
                handler => _txPool.TxPoolHeadChanged -= handler,
                block => block.Hash == forkBlock.Hash);
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(forkBlock));

            try
            {
                await headProcessed.WaitAsync(TimeSpan.FromSeconds(10));
                await revalidationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

                Task<(PendingTransactionsView View, AcceptTxResult Result)> concurrentAccess = RunOnDedicatedThread(() =>
                {
                    PendingTransactionsView view = _txPool.GetPendingForProduction(forkBlock.Header, filterToReadyTx: false, UInt256.Zero);
                    AcceptTxResult result = _txPool.SubmitTx(concurrentTransaction, TxHandlingOptions.None);
                    return (view, result);
                });

                (PendingTransactionsView view, AcceptTxResult result) = await concurrentAccess.WaitAsync(TimeSpan.FromSeconds(5));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(view.IsRevalidated, Is.False);
                    Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                }

                Block nextBlock = Build.A.Block
                    .WithNumber(forkBlock.Number + 1)
                    .WithTransactions(concurrentTransaction)
                    .TestObject;
                _blockTree.BestSuggestedHeader = nextBlock.Header;
                Task nextHeadProcessed = Wait.ForEventCondition<Block>(
                    CancellationToken.None,
                    handler => _txPool.TxPoolHeadChanged += handler,
                    handler => _txPool.TxPoolHeadChanged -= handler,
                    block => block.Hash == nextBlock.Hash);
                _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(nextBlock));

                await nextHeadProcessed.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(_txPool.ContainsTx(concurrentTransaction.Hash!, concurrentTransaction.Type), Is.False);
            }
            finally
            {
                releaseRevalidation.Set();
            }

            Assert.That(
                () => _txPool.IsRevalidatedFor(_blockTree.BestSuggestedHeader),
                Is.True.After(Timeout, 10));
        }

        [Test]
        public void should_not_ignore_old_scheme_signatures()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, false).TestObject;
            EnsureSenderBalance(tx);
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        [Test]
        public void should_ignore_already_known()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            AcceptTxResult result1 = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            AcceptTxResult result2 = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(result1, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(result2, Is.EqualTo(AcceptTxResult.AlreadyKnown));
            }
        }

        [Test]
        public async Task Disposed_pool_rejects_submissions()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction
                .WithGasLimit(TxGasLimit)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            await _txPool.DisposeAsync();

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Syncing));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
            }
        }

        [Test]
        public void should_add_valid_transactions_recovering_its_address()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction
                .WithGasLimit(TxGasLimit)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            tx.SenderAddress = null;
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        [Test]
        public void should_reject_transactions_from_contract_address()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction
                .WithGasLimit(TxGasLimit)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            _stateProvider.InsertCode(TestItem.AddressA, "A"u8.ToArray(), _specProvider.GetSpec((ForkActivation)1));
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.SenderIsContract));
        }


        [Test]
        public void should_accept_1559_transactions_only_when_eip1559_enabled([Values(false, true)] bool eip1559Enabled)
        {
            ISpecProvider? specProvider = null;
            if (eip1559Enabled)
            {
                specProvider = Substitute.For<ISpecProvider>();
                specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(London.Instance);
            }
            TxPool txPool = _txPool = CreatePool(null, specProvider);
            Transaction tx = Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithChainId(TestBlockchainIds.ChainId)
                .WithMaxFeePerGas(10.GWei)
                .WithMaxPriorityFeePerGas(5.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(Build.A.Block.WithGasLimit(10000000).TestObject));
            AcceptTxResult result = txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(txPool.GetPendingTransactionsCount(), Is.EqualTo(eip1559Enabled ? 1 : 0));
                Assert.That(result, Is.EqualTo(eip1559Enabled ? AcceptTxResult.Accepted : AcceptTxResult.Invalid));
            }
        }

        [Test]
        public void should_not_ignore_insufficient_funds_for_eip1559_transactions()
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            TxPool txPool = _txPool = CreatePool(null, specProvider);
            Transaction tx = Build.A.Transaction
                .WithType(TxType.EIP1559).WithMaxFeePerGas(20)
                .WithChainId(TestBlockchainIds.ChainId)
                .WithValue(5).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx.SenderAddress!, tx.Value - 1); // we should have InsufficientFunds if balance < tx.Value + fee
            AcceptTxResult result = txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.InsufficientFunds));
            }
            EnsureSenderBalance(tx.SenderAddress!, tx.Value);

            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(Build.A.Block.WithGasLimit(10000000).TestObject));

            // Head processing runs async via Task.Run; poll for hash cache to be cleared
            // (the observable side effect) rather than waiting for the TxPoolHeadChanged event
            SpinWait.SpinUntil(() => !txPool.IsKnown(tx.Hash), TimeSpan.FromSeconds(30));

            result = txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.InsufficientFunds));
                Assert.That(txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
            }
        }

        [TestCaseSource(nameof(Eip3607RejectionsTestCases))]
        public AcceptTxResult should_reject_transactions_with_deployed_code_when_eip3607_enabled(bool eip3607Enabled, bool hasCode)
        {
            ISpecProvider specProvider = new OverridableSpecProvider(new TestSpecProvider(London.Instance), r => new OverridableReleaseSpec(r) { IsEip3607Enabled = eip3607Enabled });
            TxPool txPool = _txPool = CreatePool(null, specProvider);

            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            _stateProvider.InsertCode(TestItem.AddressA, hasCode ? "H"u8.ToArray() : System.Text.Encoding.UTF8.GetBytes(""), London.Instance);

            return txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
        }

        public static IEnumerable<TestCaseData> Eip3607RejectionsTestCases()
        {
            yield return new TestCaseData(false, false).Returns(AcceptTxResult.Accepted);
            yield return new TestCaseData(false, true).Returns(AcceptTxResult.Accepted);
            yield return new TestCaseData(true, false).Returns(AcceptTxResult.Accepted);
            yield return new TestCaseData(true, true).Returns(AcceptTxResult.SenderIsContract);
        }

        [Test]
        public void should_ignore_insufficient_funds_transactions()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.InsufficientFunds));
            }
        }

        [Test]
        public void should_ignore_old_nonce_transactions()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            _stateProvider.IncrementNonce(tx.SenderAddress!);
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.OldNonce));
            }
        }

        [Test]
        public void pending_admissions_distinguish_new_tails_from_replacements_and_gap_fills()
        {
            _txPool = CreatePool(null, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            List<bool> tailChanges = [];
            _txPool.NewPending += (_, args) => tailChanges.Add(args.ChangesOnlySenderTail);
            foreach ((ulong nonce, ulong price) in new (ulong, ulong)[] { (0, 2), (2, 2), (1, 2), (2, 4) })
            {
                Transaction tx = GetTransaction(nonce, GasCostOf.Transaction, price, TestItem.AddressB, [], TestItem.PrivateKeyA);
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            Assert.That(tailChanges, Is.EqualTo(new[] { true, true, false, false }));
        }

        [Test]
        public void get_next_pending_nonce()
        {
            _txPool = CreatePool();

            // LatestPendingNonce=0, when account does not exist
            _ = _txPool.GetLatestPendingNonce(TestItem.AddressA);

            _stateProvider.CreateAccount(TestItem.AddressA, 10.Ether);

            // LatestPendingNonce=0, for a new account
            UInt256 latestNonce = _txPool.GetLatestPendingNonce(TestItem.AddressA);
            Assert.That((UInt256)0, Is.EqualTo(latestNonce));

            // LatestPendingNonce=1, when the current nonce of the account=1 and no pending transactions
            _stateProvider.IncrementNonce(TestItem.AddressA);
            _txPool.ResetAddress(TestItem.AddressA);
            latestNonce = _txPool.GetLatestPendingNonce(TestItem.AddressA);
            Assert.That((UInt256)1, Is.EqualTo(latestNonce));

            // LatestPendingNonce=1, when a pending transaction added to the pool with a gap in nonce (skipping nonce=1)
            Transaction tx = Build.A.Transaction.WithNonce(2).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            latestNonce = _txPool.GetLatestPendingNonce(TestItem.AddressA);
            Assert.That((UInt256)1, Is.EqualTo(latestNonce));

            // LatestPendingNonce=5, when added pending transactions up to nonce=4
            tx = Build.A.Transaction.WithNonce(1).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            tx = Build.A.Transaction.WithNonce(3).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            tx = Build.A.Transaction.WithNonce(4).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            latestNonce = _txPool.GetLatestPendingNonce(TestItem.AddressA);
            Assert.That((UInt256)5, Is.EqualTo(latestNonce));

            //LatestPendingNonce=5, when added a new pending transaction with a gap in nonce (skipped nonce=5)
            tx = Build.A.Transaction.WithNonce(6).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            latestNonce = _txPool.GetLatestPendingNonce(TestItem.AddressA);
            Assert.That((UInt256)5, Is.EqualTo(latestNonce));
        }

        // A nonce read before a head update evicted the sender must not be cached after it: the next bucket update
        // would judge the sender's next transaction against it and drop it as a nonce gap.
        [Test]
        public async Task Nonce_read_that_overlaps_a_head_update_does_not_drop_the_next_tx()
        {
            Address sender = TestItem.AddressA;
            ISpecProvider specProvider = GetCancunSpecProvider();
            using PausingReadOnlyStateProvider state = new(_stateProvider);
            _txPool = CreatePool(
                specProvider: specProvider,
                chainHeadInfoProvider: new ChainHeadInfoProvider(new ChainHeadSpecProvider(specProvider, _blockTree), _blockTree, state, _blockProcessing));
            EnsureSenderBalance(sender, UInt256.MaxValue);
            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseCanonicalHeadAndWait(first);

            // The lookup reads nonce 0 and waits while the next head moves the sender to nonce 1 and evicts it.
            Task<ulong> racing = state.StartPausedRead(sender, () => _txPool.GetLatestPendingNonce(sender));
            _stateProvider.IncrementNonce(sender);
            Block second = Build.A.Block.WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { sender };
            await RaiseCanonicalHeadAndWait(second);
            ulong racedNonce = state.ResumeAndJoin(racing);
            ulong nextNonce = _txPool.GetLatestPendingNonce(sender);

            Transaction tx = Build.A.Transaction
                .WithNonce(1)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            List<Transaction> evicted = [];
            _txPool.EvictedPending += (_, e) => evicted.Add(e.Transaction);
            AcceptTxResult submitted = _txPool.SubmitTx(tx, TxHandlingOptions.None);

            Block third = Build.A.Block.WithParent(second).TestObject;
            third.AccountChanges = new ArrayPoolList<AddressAsKey>(0);
            await RaiseCanonicalHeadAndWait(third);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(racedNonce, Is.Zero, "racing lookup");
                Assert.That(nextNonce, Is.EqualTo(1), "lookup after the head update");
                Assert.That(submitted, Is.EqualTo(AcceptTxResult.Accepted), "submission");
                Assert.That(_txPool.TryGetPendingTransaction(tx.Hash!, out _), Is.True, "tx pending after the next head");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "pending count");
                Assert.That(evicted, Is.Empty, "evicted");
            }
        }

        [TestCase(false, TestName = "should_ignore_overflow_transactions")]
        [TestCase(true, TestName = "should_ignore_overflow_transactions_gas_premium_and_fee_cap")]
        public void should_ignore_overflow_transactions(bool eip1559)
        {
            ISpecProvider specProvider = eip1559 ? GetLondonSpecProvider() : _specProvider;
            TxPool txPool = _txPool = CreatePool(null, specProvider);

            TransactionBuilder<Transaction> builder = Build.A.Transaction
                .WithGasPrice(UInt256.MaxValue / Transaction.BaseTxGasCost)
                .WithGasLimit(Transaction.BaseTxGasCost)
                .WithValue(Transaction.BaseTxGasCost);

            if (eip1559)
            {
                builder
                    .WithMaxFeePerGas(UInt256.MaxValue - 10)
                    .WithMaxPriorityFeePerGas((UInt256)15)
                    .WithType(TxType.EIP1559);
            }

            Transaction tx = builder.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            if (eip1559)
                EnsureSenderBalance(tx.SenderAddress!, UInt256.MaxValue);
            else
                EnsureSenderBalance(tx);
            AcceptTxResult result = txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.Int256Overflow));
            }
        }

        [Test]
        public void should_ignore_block_gas_limit_exceeded()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction
                .WithGasLimit(Transaction.BaseTxGasCost * 5)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            _headInfo.BlockGasLimit = Transaction.BaseTxGasCost * 4;
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.GasLimitExceeded));
            }
        }

        // With TxPool.GasLimit unset - the shipped default - the head's block gas limit is the only bound
        // GasLimitTxFilter has, so an unseeded one lifts the filter until the first head change.
        [Test]
        public void Over_block_gas_limit_transaction_is_rejected_before_the_first_head_change()
        {
            const ulong headGasLimit = 100_000;
            _blockTree.Head = Build.A.Block.WithNumber(10000000 - 1).WithBaseFeePerGas(0)
                .WithGasLimit(headGasLimit).TestObject;
            _txPool = CreatePool(new TxPoolConfig { GasLimit = null });
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            Transaction tx = Build.A.Transaction.WithGasLimit(headGasLimit + 1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.GasLimitExceeded));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
            }
        }

        [Test]
        public void Head_facts_are_seeded_from_the_canonical_head_at_construction()
        {
            const ulong headGasLimit = 12_345_678;
            _blockTree.Head = Build.A.Block.WithNumber(10000000 - 1)
                .WithGasLimit(headGasLimit).WithBaseFeePerGas(7).WithExcessBlobGas(0).TestObject;
            _txPool = CreatePool(null, GetOsakaSpecProvider());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_headInfo.BlockGasLimit, Is.EqualTo(headGasLimit));
                Assert.That(_headInfo.CurrentBaseFee, Is.EqualTo((UInt256)7));
                Assert.That(_headInfo.CurrentFeePerBlobGas, Is.EqualTo(Eip4844Constants.MinBlobGasPrice));
                Assert.That(_headInfo.CurrentProofVersion, Is.EqualTo(ProofVersion.V1));
            }
        }

        // A node still syncing to the tip sits on genesis, whose facts describe no chain it will build on, so
        // the seed skips it and the filters keep their defaults until the first head change.
        [Test]
        public void Head_facts_are_not_seeded_from_a_genesis_head()
        {
            _blockTree.Head = Build.A.Block.WithNumber(0).WithBaseFeePerGas(0).WithGasLimit(5_000).TestObject;
            _txPool = CreatePool(new TxPoolConfig { GasLimit = null });
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            // Local submission, the only kind that reaches the filters while the node reads as syncing
            Transaction tx = Build.A.Transaction.WithGasLimit(TxGasLimit)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_headInfo.BlockGasLimit, Is.Null);
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        [Test]
        public void should_reject_tx_if_max_size_is_exceeded([Values(true, false)] bool sizeExceeded)
        {
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);

            TxPoolConfig txPoolConfig = new() { MaxTxSize = tx.GetLength() - (sizeExceeded ? 1 : 0) };
            _txPool = CreatePool(txPoolConfig);

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(sizeExceeded ? AcceptTxResult.MaxTxSizeExceeded : AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(sizeExceeded ? 0 : 1));
            }
        }

        [Test]
        public void should_accept_tx_when_base_fee_is_high()
        {
            ISpecProvider specProvider = new OverridableSpecProvider(new TestSpecProvider(London.Instance), static r => new OverridableReleaseSpec(r) { Eip1559TransitionBlock = 1 });
            BlocksConfig blocksConfig = new()
            {
                MinGasPrice = 1.GWei
            };
            IIncomingTxFilter incomingTxFilter = new TxFilterAdapter(_blockTree, new MinGasPriceTxFilter(blocksConfig), LimboLogs.Instance, specProvider);
            _txPool = CreatePool(specProvider: specProvider, incomingTxFilter: incomingTxFilter);
            Transaction tx = Build.A.Transaction
                .WithGasLimit(Transaction.BaseTxGasCost)
                .WithGasPrice(2.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }
        }

        [Test]
        public void should_ignore_tx_gas_limit_exceeded()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction
                .WithGasLimit(TxGasLimit + 1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.GasLimitExceeded));
            }
        }

        [Test]
        public void should_ignore_tx_gas_limit_exceeded_for_eip7825()
        {
            ISpecProvider specProvider = new OverridableSpecProvider(
                new TestSpecProvider(London.Instance),
                static r => new OverridableReleaseSpec(r) { IsEip7825Enabled = true });

            TxPoolConfig config = new() { GasLimit = long.MaxValue };
            _txPool = CreatePool(config, specProvider);
            Transaction tx = Build.A.Transaction
                .WithGasLimit(Eip7825Constants.DefaultTxGasLimitCap + 1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
            }
        }

        private static IEnumerable<TestCaseData> FullTxPoolCases()
        {
            yield return new TestCaseData(4, 0, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(4, 11, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(4, 12, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(5, 0, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(5, 10, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(5, 11, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(9, 0, AcceptTxResult.Accepted);
            yield return new TestCaseData(9, 6, AcceptTxResult.Accepted);
            yield return new TestCaseData(9, 7, AcceptTxResult.InsufficientFunds);
            yield return new TestCaseData(9, 45, AcceptTxResult.InsufficientFunds);
            yield return new TestCaseData(11, 0, AcceptTxResult.Accepted);
            yield return new TestCaseData(11, 4, AcceptTxResult.Accepted);
            yield return new TestCaseData(11, 5, AcceptTxResult.InsufficientFunds);
            yield return new TestCaseData(15, 0, AcceptTxResult.Accepted);
            yield return new TestCaseData(16, 0, AcceptTxResult.InsufficientFunds);
            yield return new TestCaseData(16, 90, AcceptTxResult.InsufficientFunds);
        }

        [TestCaseSource(nameof(FullTxPoolCases))]
        public void should_handle_adding_tx_to_full_txPool_properly(int gasPrice, int value, AcceptTxResult expected)
        {
            _txPool = CreatePool(new TxPoolConfig() { Size = 30 });
            Transaction[] transactions = GetTransactions(GetPeers(3), true, false);

            foreach (Address address in transactions.Select(static t => t.SenderAddress!).Distinct())
            {
                EnsureSenderBalance(address!, UInt256.MaxValue);
            }

            UInt256 txGasPrice = 10;
            UInt256 minGasPrice = 5;
            foreach (Transaction transaction in transactions)
            {
                transaction.GasPrice = txGasPrice;
                if (txGasPrice > minGasPrice)
                {
                    txGasPrice -= 1;
                }
                _txPool.SubmitTx(transaction, TxHandlingOptions.PersistentBroadcast);
            }

            Transaction tx = Build.A.Transaction
                .WithGasPrice((UInt256)gasPrice)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            tx.Value = (ulong)value * tx.GasLimit;
            EnsureSenderBalance(tx.SenderAddress!, (UInt256)(15UL * tx.GasLimit));
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(30));
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.None);
            Assert.That(result, Is.EqualTo(expected));
        }

        private static IEnumerable<TestCaseData> Full1559TxPoolCases()
        {
            yield return new TestCaseData(5, 10, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(5, 11, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(10, 0, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(10, 5, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(10, 6, AcceptTxResult.FeeTooLow);
            yield return new TestCaseData(11, 0, AcceptTxResult.Accepted);
            yield return new TestCaseData(11, 4, AcceptTxResult.Accepted);
            yield return new TestCaseData(11, 5, AcceptTxResult.InsufficientFunds);
            yield return new TestCaseData(15, 0, AcceptTxResult.Accepted);
            yield return new TestCaseData(15, 1, AcceptTxResult.InsufficientFunds);
            yield return new TestCaseData(16, 0, AcceptTxResult.Invalid);
            yield return new TestCaseData(16, 15, AcceptTxResult.Invalid);
            yield return new TestCaseData(50, 16, AcceptTxResult.Invalid);
        }

        [TestCaseSource(nameof(Full1559TxPoolCases))]
        public void should_handle_adding_1559_tx_to_full_txPool_properly(int gasPremium, int value, AcceptTxResult expected)
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            _txPool = CreatePool(new TxPoolConfig() { Size = 30 }, specProvider);
            Transaction[] transactions = GetTransactions(GetPeers(3), true, false);

            foreach (Address address in transactions.Select(static t => t.SenderAddress!).Distinct())
            {
                EnsureSenderBalance(address!, UInt256.MaxValue);
            }

            foreach (Transaction transaction in transactions)
            {
                transaction.GasPrice = 10;
                _txPool.SubmitTx(transaction, TxHandlingOptions.PersistentBroadcast);
            }

            Transaction tx = Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas((UInt256)gasPremium < 15 ? (UInt256)gasPremium : 15)
                .WithMaxPriorityFeePerGas((UInt256)gasPremium)
                .WithChainId(TestBlockchainIds.ChainId)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            tx.Value = (ulong)value * tx.GasLimit;
            EnsureSenderBalance(tx.SenderAddress!, (UInt256)(15UL * tx.GasLimit));
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(30));
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(30));
                Assert.That(result, Is.EqualTo(expected));
            }
        }

        [Test]
        public void should_add_underpaid_txs_to_full_TxPool_only_if_local([Values] bool isLocal)
        {
            TxHandlingOptions txHandlingOptions = isLocal ? TxHandlingOptions.PersistentBroadcast : TxHandlingOptions.None;

            _txPool = CreatePool(new TxPoolConfig() { Size = 30 });
            Transaction[] transactions = GetTransactions(GetPeers(3), true, false);

            foreach (Address address in transactions.Select(static t => t.SenderAddress!).Distinct())
            {
                EnsureSenderBalance(address!, UInt256.MaxValue);
            }

            foreach (Transaction transaction in transactions)
            {
                transaction.GasPrice = 10;
                _txPool.SubmitTx(transaction, TxHandlingOptions.None);
            }

            Transaction tx = Build.A.Transaction
                .WithGasPrice(UInt256.Zero)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            EnsureSenderBalance(tx.SenderAddress!, UInt256.MaxValue);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(30));
                Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(0));
            }
            AcceptTxResult result = _txPool.SubmitTx(tx, txHandlingOptions);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(30));
                Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(isLocal ? 1 : 0));
                Assert.That(result, Is.EqualTo(isLocal ? AcceptTxResult.Accepted : AcceptTxResult.FeeTooLow));
            }
        }

        [Test]
        public void SubmitTx_FreeRemoteTxIntoFullPool_PassesTheFeeCheck()
        {
            _txPool = CreatePool(new TxPoolConfig() { Size = 30 });
            Transaction[] transactions = GetTransactions(GetPeers(3), true, false);

            foreach (Address address in transactions.Select(static t => t.SenderAddress!).Distinct())
            {
                EnsureSenderBalance(address!, UInt256.MaxValue);
            }

            foreach (Transaction transaction in transactions)
            {
                transaction.GasPrice = 10;
                _txPool.SubmitTx(transaction, TxHandlingOptions.None);
            }

            Transaction tx = Build.A.Transaction
                .WithGasPrice(UInt256.Zero)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            tx.IsServiceTransaction = true;
            EnsureSenderBalance(tx.SenderAddress!, UInt256.MaxValue);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(30));

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.None);

            // The fee check lets a free transaction through; the default ordering then ranks it last and evicts it.
            Assert.That(result, Is.EqualTo(AcceptTxResult.FeeTooLowToCompete));
        }

        [Test]
        public void should_not_add_tx_if_already_pending_lower_nonces_are_exhausting_balance([Values(0, 1, 2, 10)] int numberOfTxsPossibleToExecuteBeforeGasExhaustion)
        {
            const int gasPrice = 10;
            const int value = 1;
            int oneTxPrice = TxGasLimit * gasPrice + value;
            _txPool = CreatePool();
            Transaction[] transactions = new Transaction[10];

            EnsureSenderBalance(TestItem.AddressA, (UInt256)(oneTxPrice * numberOfTxsPossibleToExecuteBeforeGasExhaustion));

            Parallel.For(0, 10, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithSenderAddress(TestItem.AddressA)
                    .WithNonce(i)
                    .WithGasPrice((UInt256)gasPrice)
                    .WithGasLimit(TxGasLimit)
                    .WithValue(value)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            });

            for (int i = 0; i < 10; i++)
            {
                _txPool.SubmitTx(transactions[i], TxHandlingOptions.PersistentBroadcast);
            }

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(numberOfTxsPossibleToExecuteBeforeGasExhaustion));
        }

        [TestCase(1, 0)]
        [TestCase(2, 1)]
        [TestCase(5, 5)]
        [TestCase(10, 3)]
        public void should_not_count_txs_with_stale_nonces_when_calculating_cumulative_cost(int numberOfTxsPossibleToExecuteBeforeGasExhaustion, int numberOfStaleTxsInBucket)
        {
            const int gasPrice = 10;
            const int value = 1;
            int oneTxPrice = TxGasLimit * gasPrice + value;
            _txPool = CreatePool();

            EnsureSenderBalance(TestItem.AddressA, (UInt256)(oneTxPrice * numberOfTxsPossibleToExecuteBeforeGasExhaustion));

            int count = numberOfTxsPossibleToExecuteBeforeGasExhaustion * 2;
            using ArrayPoolList<Transaction> transactions = new(count, count);
            Parallel.For(0, count, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithSenderAddress(TestItem.AddressA)
                    .WithNonce(i)
                    .WithGasPrice((UInt256)gasPrice)
                    .WithGasLimit(TxGasLimit)
                    .WithValue(value)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            });

            for (int i = 0; i < count; i++)
            {
                _txPool.SubmitTx(transactions[i], TxHandlingOptions.PersistentBroadcast);

                if (i < numberOfStaleTxsInBucket)
                {
                    _stateProvider.IncrementNonce(TestItem.AddressA);
                    _txPool.ResetAddress(TestItem.AddressA);
                }
            }

            int numberOfTxsInTxPool = _txPool.GetPendingTransactionsCount();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(numberOfTxsInTxPool, Is.EqualTo(numberOfTxsPossibleToExecuteBeforeGasExhaustion));
                Assert.That(_txPool.GetPendingTransactions()[numberOfTxsInTxPool - 1].Nonce, Is.EqualTo((ulong)(numberOfTxsInTxPool - 1 + numberOfStaleTxsInBucket)));
            }
        }

        [Test]
        public void should_add_tx_if_cost_of_executing_all_txs_in_bucket_exceeds_balance_but_these_with_lower_nonces_do_not()
        {
            const int count = 10;
            const int gasPrice = 10;
            const int value = 1;
            int oneTxPrice = TxGasLimit * gasPrice + value;
            _txPool = CreatePool();
            Transaction[] transactions = new Transaction[count];

            EnsureSenderBalance(TestItem.AddressA, (UInt256)(oneTxPrice * 8));

            Parallel.For(0, count, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithSenderAddress(TestItem.AddressA)
                    .WithNonce(i)
                    .WithGasPrice((UInt256)gasPrice)
                    .WithGasLimit(TxGasLimit)
                    .WithValue(value)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            });

            for (int i = 0; i < count; i++)
            {
                if (i != 7)
                {
                    _txPool.SubmitTx(transactions[i], TxHandlingOptions.PersistentBroadcast);
                }
            }

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(8)); // nonces 0-6 and 8
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingTransactions().Last().Nonce, Is.EqualTo(8UL));

            Assert.That(_txPool.SubmitTx(transactions[8], TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.AlreadyKnown));
            Assert.That(_txPool.SubmitTx(transactions[7], TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(8)); // nonces 0-7 - 8 was removed because of not enough balance
            Assert.That(_txPool.GetPendingTransactions().Last().Nonce, Is.EqualTo(7UL));
            Assert.That(_txPool.GetPendingTransactions().Select(static tx => tx.Transaction), Is.EqualTo(transactions.SkipLast(2)));
        }

        [TestCase(0, true, TestName = "a replacement that leaves the later nonces funded is accepted")]
        [TestCase(1, false, TestName = "a replacement one wei short of the later nonces is refused")]
        [TestCase(9 * TxGasLimit * 10, false, TestName = "a replacement that spends the later nonces' balance is refused")]
        public void should_add_replacement_only_if_txs_with_higher_nonces_stay_funded(int replacementValue, bool accepted)
        {
            const int count = 10;
            const int gasPrice = 10;
            _txPool = CreatePool();
            // Pays for the ten transactions and the fee the replacement adds to the first of them.
            EnsureSenderBalance(TestItem.AddressA, (UInt256)(TxGasLimit * gasPrice * (count + 1)));

            for (int i = 0; i < count; i++)
            {
                Transaction tx = Build.A.Transaction
                    .WithSenderAddress(TestItem.AddressA)
                    .WithNonce((ulong)i)
                    .WithGasPrice(gasPrice)
                    .WithGasLimit(TxGasLimit)
                    .WithValue(0)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            Transaction replacement = Build.A.Transaction
                .WithSenderAddress(TestItem.AddressA)
                .WithNonce(0)
                .WithGasPrice(gasPrice * 2)
                .WithGasLimit(TxGasLimit)
                .WithValue((UInt256)replacementValue)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

            AcceptTxResult result = _txPool.SubmitTx(replacement, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(accepted ? AcceptTxResult.Accepted : AcceptTxResult.InsufficientFunds));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(count), "no later nonce may be dropped");
                Assert.That(_txPool.GetPendingTransactions().Any(tx => tx.Hash == replacement.Hash), Is.EqualTo(accepted));
            }
        }

        [Test]
        public void should_discard_tx_because_of_overflow_of_cumulative_cost_of_this_tx_and_all_txs_with_lower_nonces()
        {
            _txPool = CreatePool();

            Transaction[] transactions = new Transaction[3];

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            UInt256.MaxValue.Divide(GasCostOf.Transaction * 2, out UInt256 halfOfMaxGasPriceWithoutOverflow);

            Parallel.For(0, 3, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithSenderAddress(TestItem.AddressA)
                    .WithNonce(i)
                    .WithGasPrice(halfOfMaxGasPriceWithoutOverflow)
                    .WithGasLimit(GasCostOf.Transaction)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            });

            _txPool.SubmitTx(transactions[0], TxHandlingOptions.PersistentBroadcast);
            _txPool.SubmitTx(transactions[1], TxHandlingOptions.PersistentBroadcast);

            transactions[2].GasPrice = 5;
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(transactions[2], TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Int256Overflow));
        }

        [Test]
        public async Task should_not_dump_GasBottleneck_of_all_txs_in_bucket_if_first_tx_in_bucket_has_insufficient_balance_but_has_old_nonce()
        {
            _txPool = CreatePool();
            Transaction[] transactions = new Transaction[5];

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            Parallel.For(0, 5, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithSenderAddress(TestItem.AddressA)
                    .WithNonce(i)
                    .WithGasPrice((UInt256)(i + 2))
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
                _txPool.SubmitTx(transactions[i], TxHandlingOptions.PersistentBroadcast);
            });

            for (int i = 0; i < 3; i++)
            {
                _stateProvider.IncrementNonce(TestItem.AddressA);
            }

            transactions[0].Value = 100000;

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactions().Count(static t => t.GasBottleneck == 0), Is.EqualTo(0));
                Assert.That(_txPool.GetPendingTransactions().Max(static t => t.GasBottleneck), Is.EqualTo((UInt256)5));
            }
        }

        [Test]
        public async Task should_not_fail_if_there_is_no_current_nonce_in_bucket()
        {
            _txPool = CreatePool();
            Transaction[] transactions = new Transaction[5];

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            Parallel.For(0, 3, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithSenderAddress(TestItem.AddressA)
                    .WithNonce(i + 4)
                    .WithGasPrice((UInt256)(i + 2))
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
                _txPool.SubmitTx(transactions[i], TxHandlingOptions.PersistentBroadcast);
            });

            for (int i = 0; i < 3; i++)
            {
                _stateProvider.IncrementNonce(TestItem.AddressA);
            }

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.TestObject);
            Assert.That(_txPool.GetPendingTransactions().Count(static t => t.GasBottleneck == 0), Is.EqualTo(0));
        }

        [Test]
        public async Task should_remove_txHash_from_hashCache_when_tx_removed_because_of_txPool_size_exceeded()
        {
            _txPool = CreatePool(new TxPoolConfig() { Size = 1 });
            Transaction transaction = Build.A.Transaction
                .WithSenderAddress(TestItem.AddressA)
                .WithGasPrice(2)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(transaction);
            _txPool.SubmitTx(transaction, TxHandlingOptions.PersistentBroadcast);

            Assert.That(_txPool.IsKnown(transaction.Hash), Is.True);

            Transaction higherPriorityTx = Build.A.Transaction
                .WithSenderAddress(TestItem.AddressB)
                .WithGasPrice(100)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
            EnsureSenderBalance(higherPriorityTx);
            _txPool.SubmitTx(higherPriorityTx, TxHandlingOptions.PersistentBroadcast);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.IsKnown(higherPriorityTx.Hash), Is.True);
                Assert.That(_txPool.IsKnown(transaction.Hash), Is.False);
            }
        }

        [Test]
        public async Task EvictTransaction_surfaces_a_drop_and_clears_the_hash_cache_so_the_tx_can_re_enter()
        {
            _txPool = CreatePool();
            Transaction transaction = Build.A.Transaction
                .WithSenderAddress(TestItem.AddressA)
                .WithGasPrice(2)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(transaction);
            _txPool.SubmitTx(transaction, TxHandlingOptions.PersistentBroadcast);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.TestObject);
            Assert.That(_txPool.IsKnown(transaction.Hash), Is.True);

            Transaction? dropped = null;
            _txPool.EvictedPending += (_, e) => dropped = e.Transaction;

            Assert.That(_txPool.EvictTransaction(transaction), Is.True);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(dropped, Is.SameAs(transaction), "the drop is surfaced to EvictedPending subscribers");
                Assert.That(_txPool.IsKnown(transaction.Hash), Is.False, "the long-term cache is cleared so the tx can re-enter");
            }
        }

        public enum NonceTakenBy { CompetitorInBlock, PooledTxInBlock, NoTxInBlock }

        [Test]
        public async Task Pending_tx_is_surfaced_as_evicted_only_when_a_different_block_tx_takes_its_nonce([Values] bool isBlob, [Values] NonceTakenBy takenBy)
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, Size = 128 }, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            Transaction[] pooled = new Transaction[2];
            for (int nonce = 0; nonce < pooled.Length; nonce++)
            {
                MempoolTransaction pooledTx = Build.A.Transaction
                    .WithNonce((ulong)nonce)
                    .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
                    .WithShardBlobTxTypeAndFieldsIfBlobTx()
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
                pooled[nonce] = pooledTx.Transaction;
                Assert.That(_txPool.SubmitTx(pooledTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            Transaction competitor = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(2.GWei)
                .WithMaxPriorityFeePerGas(2.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

            List<Transaction> evicted = [];
            List<Transaction> removed = [];
            _txPool.EvictedPending += (_, e) => evicted.Add(e.Transaction);
            _txPool.RemovedPending += (_, e) => removed.Add(e.Transaction);

            _stateProvider.IncrementNonce(TestItem.AddressA);
            Transaction[] blockTxs = takenBy switch
            {
                NonceTakenBy.CompetitorInBlock => [competitor],
                NonceTakenBy.PooledTxInBlock => [pooled[0]],
                _ => [],
            };
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTransactions(blockTxs).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(pooled[0].Hash!, out _), Is.False, "the nonce-0 tx leaves the pool in every case");
                Assert.That(evicted.Select(static tx => tx.Hash),
                    Is.EqualTo(takenBy switch
                    {
                        NonceTakenBy.CompetitorInBlock => new[] { pooled[0].Hash },
                        // Dropping the stale blob tx drops the next blob tx too, which no block includes.
                        NonceTakenBy.NoTxInBlock when isBlob => new[] { pooled[1].Hash },
                        _ => Array.Empty<Hash256>(),
                    }),
                    "the nonce-0 tx is surfaced as a drop only when a different included tx took its nonce");
                Assert.That(removed.Select(static tx => tx.Hash),
                    Is.EqualTo(takenBy == NonceTakenBy.NoTxInBlock ? Array.Empty<Hash256>() : new[] { pooled[0].Hash }));
            }
        }

        [TestCase(null, 0ul, 0xbeeful, false, TestName = "account-nonce tx pending, keyed tx included")]
        [TestCase(0xbeeful, 0ul, null, false, TestName = "keyed tx pending, account-nonce tx included")]
        [TestCase(0xbeeful, 0ul, 0xbeeful, true, TestName = "keyed txs sharing a key and sequence")]
        [TestCase(0xbeeful, 1ul, 0xbeeful, false, TestName = "keyed tx pending at the shared key's next sequence")]
        [TestCase(0xbeeful, 0ul, 0xcafeul, false, TestName = "keyed txs on different keys")]
        public async Task Pending_tx_is_evicted_by_an_included_tx_only_at_its_sequence_in_a_shared_nonce_domain(ulong? pendingKey, ulong pendingSeq, ulong? includedKey, bool expectEvicted)
        {
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, 100.Ether);
            // The pool admits a keyed tx only at its key's current sequence.
            if (pendingKey is { } advancedKey && pendingSeq > 0)
            {
                _stateProvider.Set(KeyedNonceManager.StorageSlot(sender, advancedKey), (UInt256)pendingSeq);
            }

            Transaction pending = pendingKey is { } key
                ? BuildKeyedFrameTx(sender, nonceKey: key, seq: pendingSeq, value: UInt256.Zero, maxFee: 1.GWei)
                : PlainTx(1.GWei);
            Transaction included = includedKey is { } blockKey
                ? BuildKeyedFrameTx(sender, nonceKey: blockKey, seq: 0, value: UInt256.Zero, maxFee: 2.GWei)
                : PlainTx(2.GWei);
            Assert.That(_txPool.SubmitTx(pending, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            List<Transaction> evicted = [];
            _txPool.EvictedPending += (_, e) => evicted.Add(e.Transaction);

            if (includedKey is { } consumedKey)
            {
                _stateProvider.Set(KeyedNonceManager.StorageSlot(sender, consumedKey), UInt256.One);
            }
            else
            {
                _stateProvider.IncrementNonce(sender);
            }

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTransactions(included).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(evicted, Is.EqualTo(expectEvicted ? new[] { pending } : Array.Empty<Transaction>()));
                Assert.That(_txPool.TryGetPendingTransaction(pending.Hash!, out _), Is.EqualTo(!expectEvicted));
            }

            Transaction PlainTx(UInt256 fee) => Build.A.Transaction
                .WithNonce(0)
                .WithMaxFeePerGas(fee)
                .WithMaxPriorityFeePerGas(fee)
                .WithGasLimit(21_000)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
        }

        public enum HeadDropCause { NonceGap, InsufficientBalance, InvalidUnderNewFork }

        [TestCase(HeadDropCause.NonceGap, false, false, false, true, TestName = "nonce gap")]
        [TestCase(HeadDropCause.InsufficientBalance, false, false, false, true, TestName = "insufficient balance")]
        [TestCase(HeadDropCause.InsufficientBalance, true, false, false, true, TestName = "blob tx with insufficient balance")]
        [TestCase(HeadDropCause.NonceGap, false, true, false, false, TestName = "nonce gap, tx in a block the pool has not processed")]
        [TestCase(HeadDropCause.NonceGap, false, true, true, false, TestName = "nonce gap against a cached account, tx in a block the pool has not processed")]
        [TestCase(HeadDropCause.InsufficientBalance, false, true, false, false, TestName = "insufficient balance, tx in a block the pool has not processed")]
        public async Task Tx_dropped_on_a_new_head_is_surfaced_as_evicted_unless_a_block_up_to_the_head_includes_it(
            HeadDropCause cause, bool isBlob, bool includedAhead, bool senderCached, bool expectEvicted)
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory, Size = 128 }, GetCancunSpecProvider());
            Address sender = TestItem.AddressA;
            EnsureSenderBalance(sender, UInt256.MaxValue);
            Block head = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);

            ulong firstNonce = cause == HeadDropCause.NonceGap ? 1ul : 0ul;
            Transaction[] txs = new Transaction[2];
            for (int i = 0; i < txs.Length; i++)
            {
                MempoolTransaction mempoolTx = Build.A.Transaction
                    .WithNonce(firstNonce + (ulong)i)
                    .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
                    .WithShardBlobTxTypeAndFieldsIfBlobTx()
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;
                txs[i] = mempoolTx.Transaction;
                Assert.That(_txPool.SubmitTx(mempoolTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            List<Transaction> evicted = [];
            _txPool.EvictedPending += (_, e) => evicted.Add(e.Transaction);

            // A balance that covers the value but not the gas fails the running-cost check, where a blob tx also
            // evicts the ones behind it. The head state is past the block the pool processes next when a later block
            // has included the txs.
            _stateProvider.CreateAccount(
                sender,
                cause == HeadDropCause.InsufficientBalance ? txs[0].Value : UInt256.MaxValue,
                includedAhead ? firstNonce + (ulong)txs.Length : 0);
            Block next = Build.A.Block.WithParent(head).TestObject;
            // A complete change list that leaves the sender out keeps the account the pool cached on admission.
            if (senderCached) next.AccountChanges = new ArrayPoolList<AddressAsKey>(0);
            await RaiseBlockAddedToMainAndWaitForNewHead(next);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount() + _txPool.GetPendingBlobTransactionsCount(), Is.Zero);
                Assert.That(evicted.Select(static tx => tx.Hash), Is.EquivalentTo(expectEvicted ? txs.Select(static tx => tx.Hash) : []), "each drop is surfaced once");
            }
        }

        [Test]
        public async Task Tx_dropped_by_the_fork_revalidation_pass_is_surfaced_as_evicted_unless_a_block_up_to_the_head_includes_it(
            [Values] HeadDropCause cause, [Values] bool includedAhead)
        {
            _blockTree.BestSuggestedHeader = _blockTree.Head!.Header;
            _txPool = CreatePool(specProvider: new TestSpecProvider(Osaka.Instance)
            {
                NextForkSpec = Amsterdam.Instance,
                ForkOnBlockNumber = _blockTree.Head.Number + 1
            });
            Address sender = TestItem.AddressA;
            EnsureSenderBalance(sender, UInt256.MaxValue);

            ulong firstNonce = cause == HeadDropCause.NonceGap ? 1ul : 0ul;
            // Only the first tx is invalid under the new fork, so the follower is dropped behind it while still valid.
            Transaction[] txs = new Transaction[2];
            for (int i = 0; i < txs.Length; i++)
            {
                txs[i] = Build.A.Transaction
                    .WithType(TxType.AccessList)
                    .WithAccessList(BuildUnderGassedAccessList())
                    .WithGasLimit(cause == HeadDropCause.InvalidUnderNewFork && i == 0 ? UnderGassedTransactionGasLimit : TxGasLimit)
                    .WithNonce(firstNonce + (ulong)i)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
                Assert.That(_txPool.SubmitTx(txs[i], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            List<Transaction> evicted = [];
            _txPool.EvictedPending += (_, e) => evicted.Add(e.Transaction);

            _stateProvider.CreateAccount(
                sender,
                cause == HeadDropCause.InsufficientBalance ? txs[0].Value : UInt256.MaxValue,
                includedAhead ? firstNonce + (ulong)txs.Length : 0);
            await AddEmptyBlock();
            AssertRevalidatedForHead();
            // A later head must not surface the same drops again.
            await AddEmptyBlock();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
                Assert.That(evicted, Is.EquivalentTo(includedAhead ? Array.Empty<Transaction>() : txs), "each drop is surfaced once");
            }
        }

        [Test]
        public async Task Keyed_tx_dropped_on_a_new_head_is_surfaced_as_evicted_unless_its_sequence_is_spent([Values] bool sequenceSpent)
        {
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, 100.Ether);
            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: 1.GWei);
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            List<Transaction> evicted = [];
            _txPool.EvictedPending += (_, e) => evicted.Add(e.Transaction);

            EnsureSenderBalance(sender, UInt256.Zero);
            if (sequenceSpent) _stateProvider.Set(KeyedNonceManager.StorageSlot(sender, UInt256.One), UInt256.One);
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
                Assert.That(evicted, Is.EqualTo(sequenceSpent ? Array.Empty<Transaction>() : new[] { keyed }));
            }
        }

        [Test]
        public async Task Head_update_completes_when_the_head_state_of_a_dropped_tx_sender_is_missing([Values] bool senderAStateMissing)
        {
            Address? missingSender = null;
            IReadOnlyStateProvider state = Substitute.For<IReadOnlyStateProvider>();
            state.TryGetAccount(Arg.Any<Address>(), out Arg.Any<AccountStruct>()).Returns(callInfo =>
            {
                callInfo[1] = new AccountStruct(0, UInt256.MaxValue);
                return true;
            });
            state.GetNonce(Arg.Any<Address>()).Returns(callInfo =>
                callInfo.Arg<Address>() == missingSender ? throw MissingHeadState() : 0ul);
            _txPool = CreatePool(
                specProvider: GetCancunSpecProvider(),
                chainHeadInfoProvider: new ChainHeadInfoProvider(new ChainHeadSpecProvider(GetCancunSpecProvider(), _blockTree), _blockTree, state, _blockProcessing));

            // Nonces 1 and 2 leave a gap behind the account nonce, so the bucket update drops all four on the next
            // head. A second drop per sender takes the cached nonce, which must stay unknown for the missing sender
            // and must not carry over from the sender before it.
            PrivateKey[] keys = [TestItem.PrivateKeyA, TestItem.PrivateKeyB];
            Transaction[][] txs = [.. keys.Select(key => Enumerable.Range(1, 2).Select(nonce => Build.A.Transaction
                .WithNonce((ulong)nonce)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, key).TestObject).ToArray())];
            foreach (Transaction tx in txs.SelectMany(senderTxs => senderTxs))
            {
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            List<Transaction> evicted = [];
            _txPool.EvictedPending += (_, e) => evicted.Add(e.Transaction);

            int missing = senderAStateMissing ? 0 : 1;
            missingSender = keys[missing].Address;
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
                Assert.That(evicted, Is.EqualTo(txs[1 - missing]), "only the drops whose inclusion the head state rules out are surfaced");
            }
        }

        [Test]
        public async Task Head_drops_read_each_senders_head_nonce_once()
        {
            IReadOnlyStateProvider state = Substitute.For<IReadOnlyStateProvider>();
            state.TryGetAccount(Arg.Any<Address>(), out Arg.Any<AccountStruct>()).Returns(callInfo =>
            {
                callInfo[1] = new AccountStruct(0, UInt256.MaxValue);
                return true;
            });
            _txPool = CreatePool(
                specProvider: GetCancunSpecProvider(),
                chainHeadInfoProvider: new ChainHeadInfoProvider(new ChainHeadSpecProvider(GetCancunSpecProvider(), _blockTree), _blockTree, state, _blockProcessing));

            // Nonces 1 to 3 leave a gap behind the account nonce, so the bucket update drops all three on the next head.
            Transaction[] txs = [.. Enumerable.Range(1, 3).Select(nonce => Build.A.Transaction
                .WithNonce((ulong)nonce)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject)];
            foreach (Transaction tx in txs)
            {
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            List<Transaction> evicted = [];
            _txPool.EvictedPending += (_, e) => evicted.Add(e.Transaction);

            state.ClearReceivedCalls();
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(evicted, Is.EqualTo(txs), "each drop is surfaced once, in nonce order");
                state.Received(1).GetNonce(TestItem.AddressA);
            }
        }

        [Test]
        public async Task Head_drops_are_judged_against_one_head_when_the_head_moves_during_the_loop()
        {
            Block fork = Build.A.Block.WithNumber(2).WithExtraData([0xF]).TestObject;
            IStateReader stateReader = Substitute.For<IStateReader>();
            // On the fork, every sender's nonce is past its pending tx, as if the fork included it. On any other head it is 0.
            stateReader.TryGetAccount(Arg.Any<BlockHeader>(), Arg.Any<Address>(), out Arg.Any<AccountStruct>()).Returns(callInfo =>
            {
                callInfo[2] = new AccountStruct(ReferenceEquals(callInfo.Arg<BlockHeader>(), fork.Header) ? 5ul : 0ul, UInt256.MaxValue);
                return true;
            });
            _txPool = CreatePool(
                specProvider: GetCancunSpecProvider(),
                chainHeadInfoProvider: new ChainHeadInfoProvider(new ChainHeadSpecProvider(GetCancunSpecProvider(), _blockTree), _blockTree, stateReader, _blockProcessing));

            // Nonce 1 leaves a gap behind the account nonce, so the bucket update drops both on the next head.
            Transaction[] txs = [.. new[] { TestItem.PrivateKeyA, TestItem.PrivateKeyB }.Select(key => Build.A.Transaction
                .WithNonce(1)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(_ethereumEcdsa, key).TestObject)];
            foreach (Transaction tx in txs)
            {
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            List<Transaction> evicted = [];
            _txPool.EvictedPending += (_, e) =>
            {
                evicted.Add(e.Transaction);
                // The block tree moves to another chain while the pool is still reporting its drops.
                _blockTree.Head = fork;
            };

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            Assert.That(evicted, Is.EquivalentTo(txs), "the second drop is judged against the same head as the first");
        }

        [Test]
        public void should_calculate_gasBottleneck_properly()
        {
            _txPool = CreatePool();
            Transaction[] transactions = new Transaction[5];

            Parallel.For(0, 5, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithSenderAddress(TestItem.AddressA)
                    .WithNonce(i)
                    .WithGasPrice((UInt256)(i + 2))
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            });

            for (int i = 0; i < 5; i++)
            {
                EnsureSenderBalance(transactions[i]);
                _txPool.SubmitTx(transactions[i], TxHandlingOptions.PersistentBroadcast);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactions().Min(static t => t.GasBottleneck), Is.EqualTo((UInt256)2));
                Assert.That(_txPool.GetPendingTransactions().Max(static t => t.GasBottleneck), Is.EqualTo((UInt256)2));
            }
        }

        [Test]
        public async Task should_remove_txs_with_old_nonces_when_updating_GasBottleneck()
        {
            _txPool = CreatePool();
            Transaction[] transactions = new Transaction[5];
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            Parallel.For(0, 5, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithSenderAddress(TestItem.AddressA)
                    .WithNonce(i)
                    .WithGasPrice((UInt256)(i + 2))
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
                _txPool.SubmitTx(transactions[i], TxHandlingOptions.PersistentBroadcast);
            });
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(5));

            for (int i = 0; i < 3; i++)
            {
                _stateProvider.IncrementNonce(TestItem.AddressA);
            }

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.TestObject);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2));
                Assert.That(_txPool.GetPendingTransactions().Count(static t => t.GasBottleneck == 0), Is.EqualTo(0));
                Assert.That(_txPool.GetPendingTransactions().Max(static t => t.GasBottleneck), Is.EqualTo((UInt256)5));
            }
        }

        [TestCase(false, 1, TestName = "should_broadcast_own_transactions")]
        [TestCase(true, 0, TestName = "should_not_broadcast_own_transactions_that_faded_out_and_came_back")]
        public void should_handle_own_transaction_broadcasting(bool removeAndResubmit, int expectedOwnCount)
        {
            _txPool = CreatePool();
            Transaction transaction = AddTransactionToPool();

            if (removeAndResubmit)
            {
                _txPool.RemoveTransaction(transaction.Hash);
                _txPool.RemoveTransaction(TestItem.KeccakA);
                _txPool.SubmitTx(transaction, TxHandlingOptions.None);
            }

            Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(expectedOwnCount));
        }

        [TestCase(1, 0)]
        [TestCase(2, 0)]
        [TestCase(2, 1)]
        [TestCase(10, 0)]
        [TestCase(10, 1)]
        [TestCase(10, 5)]
        [TestCase(10, 8)]
        [TestCase(10, 9)]
        public async Task should_remove_stale_txs_from_persistent_transactions(int numberOfTxs, int nonceIncludedInBlock)
        {
            _txPool = CreatePool();

            Transaction[] transactions = new Transaction[numberOfTxs];
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            Parallel.For(0, numberOfTxs, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithNonce(i)
                    .WithGasLimit(GasCostOf.Transaction)
                    .WithGasPrice(10.GWei)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                    .TestObject;
                _txPool.SubmitTx(transactions[i], TxHandlingOptions.PersistentBroadcast);
            });
            Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(numberOfTxs));

            Block block = Build.A.Block.WithTransactions(transactions[nonceIncludedInBlock]).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            // transactions[nonceIncludedInBlock] was included in the block and should be removed, as well as all lower nonces.
            Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(numberOfTxs - nonceIncludedInBlock - 1));
        }

        [Test]
        public async Task broadcaster_should_work_well_when_there_are_no_txs_in_persistent_txs_from_sender_of_tx_included_in_block()
        {
            _txPool = CreatePool();

            Transaction transactionA = Build.A.Transaction
                .WithNonce(0)
                .WithGasLimit(GasCostOf.Transaction)
                .WithGasPrice(10.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
            EnsureSenderBalance(transactionA);
            _txPool.SubmitTx(transactionA, TxHandlingOptions.None);

            Transaction transactionB = Build.A.Transaction
                .WithNonce(0)
                .WithGasLimit(GasCostOf.Transaction)
                .WithGasPrice(10.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB)
                .TestObject;
            EnsureSenderBalance(transactionB);
            _txPool.SubmitTx(transactionB, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2));
                Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(1));
            }

            Block block = Build.A.Block.WithTransactions(transactionA).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task should_remove_transactions_concurrently()
        {
            int maxTryCount = 5;
            for (int i = 0; i < maxTryCount; ++i)
            {
                // TearDown reaches only the last iteration's pool.
                if (_txPool is not null) await _txPool.DisposeAsync();
                _txPool = CreatePool();
                int transactionsPerPeer = 5;
                Transaction[] transactions = AddTransactionsToPool(true, false, transactionsPerPeer);
                Transaction[] transactionsForFirstTask = transactions.Where(t => t.Nonce == 8).ToArray();
                Transaction[] transactionsForSecondTask = transactions.Where(t => t.Nonce == 6).ToArray();
                Transaction[] transactionsForThirdTask = transactions.Where(t => t.Nonce == 7).ToArray();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(transactions, Has.Length.EqualTo(transactionsPerPeer * 10));
                    Assert.That(transactionsForFirstTask, Has.Length.EqualTo(transactionsPerPeer));
                }
                Task firstTask = Task.Run(() => DeleteTransactionsFromPool(transactionsForFirstTask));
                Task secondTask = Task.Run(() => DeleteTransactionsFromPool(transactionsForSecondTask));
                Task thirdTask = Task.Run(() => DeleteTransactionsFromPool(transactionsForThirdTask));
                await Task.WhenAll(firstTask, secondTask, thirdTask);
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(transactionsPerPeer * 7));
            }
        }

        [Test]
        public void should_add_transactions_concurrently()
        {
            int size = 3;
            TxPoolConfig config = new() { GasLimit = TxGasLimit, Size = size };
            _txPool = CreatePool(config);

            foreach (PrivateKey privateKey in TestItem.PrivateKeys)
            {
                EnsureSenderBalance(privateKey.Address, 10.Ether);
            }

            Parallel.ForEach(TestItem.PrivateKeys, k =>
            {
                for (uint i = 0; i < 100; i++)
                {
                    Transaction tx = GetTransaction(i, GasCostOf.Transaction, 10.GWei, TestItem.AddressA, [], k);
                    _txPool.SubmitTx(tx, TxHandlingOptions.None);
                }
            });

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(size));
        }

        [TestCase(true, true, 10)]
        [TestCase(false, true, 100)]
        [TestCase(true, false, 100)]
        [TestCase(false, false, 100)]
        public void should_add_pending_transactions(bool sameTransactionSenderPerPeer, bool sameNoncePerPeer, int expectedTransactions)
        {
            _txPool = CreatePool();
            AddTransactionsToPool(sameTransactionSenderPerPeer, sameNoncePerPeer);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedTransactions));
        }

        [TestCase(true, true, 10)]
        [TestCase(false, true, 100)]
        [TestCase(true, false, 100)]
        [TestCase(false, false, 100)]
        public async Task should_remove_tx_from_txPool_when_included_in_block(bool sameTransactionSenderPerPeer, bool sameNoncePerPeer, int expectedTransactions)
        {
            _txPool = CreatePool();

            AddTransactionsToPool(sameTransactionSenderPerPeer, sameNoncePerPeer);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedTransactions));

            Transaction[] transactions = [.. _txPool.GetPendingTransactions().Select(static tx => tx.Transaction)];
            Block block = Build.A.Block.WithTransactions(transactions).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
        }

        [TestCase(true, true, 10)]
        [TestCase(false, true, 100)]
        [TestCase(true, false, 100)]
        [TestCase(false, false, 100)]
        public async Task should_not_remove_txHash_from_hashCache_when_tx_removed_because_of_including_in_block(bool sameTransactionSenderPerPeer, bool sameNoncePerPeer, int expectedTransactions)
        {
            _txPool = CreatePool();

            AddTransactionsToPool(sameTransactionSenderPerPeer, sameNoncePerPeer);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedTransactions));

            Transaction[] transactions = [.. _txPool.GetPendingTransactions().Select(static tx => tx.Transaction)];
            Block block = Build.A.Block.WithTransactions(transactions).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            foreach (Transaction transaction in transactions)
            {
                Assert.That(_txPool.IsKnown(transaction.Hash), Is.True);
            }
        }

        [Test]
        public void should_delete_pending_transactions()
        {
            _txPool = CreatePool();
            Transaction[] transactions = AddTransactionsToPool();
            DeleteTransactionsFromPool(transactions);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactions(), Is.Empty);
                Assert.That(_txPool.GetOwnPendingTransactions(), Is.Empty);
            }
        }

        [Test]
        public void should_return_ReplacementNotAllowed_when_trying_to_send_transaction_with_same_nonce_and_same_fee_for_same_address()
        {
            _txPool = CreatePool();
            AcceptTxResult result1 = _txPool.SubmitTx(GetTransaction(TestItem.PrivateKeyA, TestItem.AddressA), TxHandlingOptions.PersistentBroadcast | TxHandlingOptions.ManagedNonce);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result1, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(1));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }
            AcceptTxResult result2 = _txPool.SubmitTx(GetTransaction(TestItem.PrivateKeyA, TestItem.AddressB), TxHandlingOptions.PersistentBroadcast | TxHandlingOptions.ManagedNonce);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result2, Is.EqualTo(AcceptTxResult.ReplacementNotAllowed));
                Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(1));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }
        }

        [Test]
        public void should_retrieve_added_transaction_correctly()
        {
            Transaction transaction = Build.A.Transaction.SignedAndResolved().TestObject;
            EnsureSenderBalance(transaction);
            _specProvider = Substitute.For<ISpecProvider>();
            _specProvider.ChainId.Returns(transaction.Signature!.ChainId!.Value);
            _txPool = CreatePool();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.TryGetPendingTransaction(transaction.Hash, out MempoolTransaction? retrievedTransaction), Is.True);
                Assert.That(retrievedTransaction!.Transaction, Is.EqualTo(transaction));
            }
        }

        [Test]
        public void should_not_retrieve_not_added_transaction()
        {
            Transaction transaction = Build.A.Transaction.SignedAndResolved().TestObject;
            _txPool = CreatePool();
            bool found = _txPool.TryGetPendingTransaction(transaction.Hash, out MempoolTransaction? retrievedTransaction);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.False);
                Assert.That(retrievedTransaction, Is.Null);
            }
        }

        [Test]
        public void should_retrieve_added_persistent_transaction_correctly_even_if_was_evicted()
        {
            Transaction transaction = Build.A.Transaction
                .WithGasPrice(10)
                .WithSenderAddress(TestItem.AddressA)
                .SignedAndResolved().TestObject;
            Transaction transactionWithHigherFee = Build.A.Transaction
                .WithGasPrice(11)
                .WithSenderAddress(TestItem.AddressB)
                .SignedAndResolved().TestObject;
            _specProvider = Substitute.For<ISpecProvider>();
            _specProvider.ChainId.Returns(transaction.Signature!.ChainId!.Value);
            _txPool = CreatePool(config: new TxPoolConfig() { Size = 1 });

            EnsureSenderBalance(transaction);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(transaction, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.TryGetPendingTransaction(transaction.Hash, out MempoolTransaction? retrievedTransaction), Is.True);
                Assert.That(retrievedTransaction!.Transaction, Is.EqualTo(transaction));
            }

            EnsureSenderBalance(transactionWithHigherFee);
            _txPool.ResetAddress(transactionWithHigherFee.SenderAddress!);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(transactionWithHigherFee, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.TryGetPendingTransaction(transactionWithHigherFee.Hash, out MempoolTransaction? retrievedTransactionWithHigherFee), Is.True);
                Assert.That(retrievedTransactionWithHigherFee!.Transaction, Is.EqualTo(transactionWithHigherFee));

                // now transaction with lower fee should be evicted from pending txs and should still be present in persistentTxs
                Assert.That(_txPool.TryGetPendingTransaction(transaction.Hash, out MempoolTransaction? retrievedTransactionWithLowerFee), Is.True);
                Assert.That(retrievedTransactionWithLowerFee!.Transaction, Is.EqualTo(transaction));
            }
        }

        /// <summary>
        /// Local transactions submitted over RPC are held by the pending pool and by the persistent broadcast pool, which
        /// share the instances. Replacements make the pending pool rewrite the gas bottleneck of a sender's later
        /// transactions, which the persistent pool sorts by.
        /// </summary>
        [Test]
        public void Local_tx_spam_with_replacements_does_not_livelock_persistent_broadcast_eviction()
        {
            // The Hoodi preset's TxPool.Size, which also caps the persistent broadcast pool.
            const int capacity = 1024;
            const int senders = 64;
            const int operations = 8_000;
            _txPool = CreatePool(new TxPoolConfig { Size = capacity, GasLimit = TxGasLimit });

            PrivateKey[] keys = TestItem.PrivateKeys[..senders];
            foreach (PrivateKey key in keys)
            {
                EnsureSenderBalance(key.Address, UInt256.MaxValue);
            }

            Random random = new(1);
            ulong[] nextNonce = new ulong[senders];
            Dictionary<(int Sender, ulong Nonce), UInt256> prices = [];
            int submitted = 0;
            int accepted = 0;
            int acceptedReplacements = 0;
            int acceptedOnceFull = 0;
            bool persistentPoolFull = false;

            bool completed = TestThread.CompletesWithin(() =>
            {
                for (int i = 0; i < operations; i++)
                {
                    int sender = random.Next(senders);
                    ulong nonce;
                    UInt256 price;
                    bool replacement = nextNonce[sender] > 0 && random.Next(4) == 0;
                    if (replacement)
                    {
                        // Replace a pending nonce with a fee bump above the 10% the pool requires.
                        nonce = (ulong)random.Next((int)nextNonce[sender]);
                        price = prices[(sender, nonce)] * 12 / 10 + 1;
                    }
                    else
                    {
                        nonce = nextNonce[sender]++;
                        price = random.Next(1, 100).GWei;
                    }

                    prices[(sender, nonce)] = price;
                    Transaction tx = Build.A.Transaction
                        .WithNonce(nonce)
                        .WithGasPrice(price)
                        .SignedAndResolved(_ethereumEcdsa, keys[sender])
                        .TestObject;
                    if (_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast) == AcceptTxResult.Accepted)
                    {
                        accepted++;
                        if (replacement) acceptedReplacements++;
                        if (persistentPoolFull) acceptedOnceFull++;
                        else persistentPoolFull = _txPool.GetOwnPendingTransactions().Length == capacity;
                    }

                    submitted++;
                }
            }, TimeSpan.FromSeconds(30));

            if (!completed)
            {
                // The livelocked submission holds the pool's locks, so disposing it would hang the teardown too.
                _txPool = null;
            }

            Assert.That(completed, Is.True, $"local tx submission livelocked on submission {submitted + 1} of {operations} ({accepted} accepted before it)");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(persistentPoolFull, Is.True, "the workload never filled the persistent broadcast pool");
                Assert.That(acceptedOnceFull, Is.GreaterThan(0), "no local tx was accepted into the full persistent broadcast pool");
                Assert.That(acceptedReplacements, Is.GreaterThan(0), "no same-sender, same-nonce replacement was accepted");
                Assert.That(_txPool!.GetOwnPendingTransactions(), Has.Length.LessThanOrEqualTo(capacity));
            }
        }

        [Test]
        public void should_notify_added_peer_of_own_tx_when_we_are_synced([Values(0u, 1u)] uint headNumber) =>
            AssertAnnouncementsToAddedPeer(peerHeadNumber: headNumber, expectedAnnouncements: (int)headNumber);

        private void AssertAnnouncementsToAddedPeer(ulong peerHeadNumber, int expectedAnnouncements)
        {
            _txPool = CreatePool();
            _ = AddTransactionToPool();
            RecordingTxPoolPeer txPoolPeer = new(TestItem.PublicKeyA, peerHeadNumber);
            _txPool.AddPeer(txPoolPeer);
            Assert.That(txPoolPeer.BatchCount(sendFullTx: false), Is.EqualTo(expectedAnnouncements));
        }

        [TestCase(12_000_000UL, 0, TestName = "should_not_notify_added_peer_at_the_tip_while_syncing")]
        [TestCase(10_000_000UL, 1, TestName = "should_notify_added_peer_at_the_tip_when_synced")]
        public void should_notify_added_peer_based_on_processed_head(ulong tipNumber, int expectedAnnouncements)
        {
            // Setup leaves the processed head at 9_999_999; the tip carries both the best downloaded block and the peer
            _blockTree.BestKnownNumberOverride = tipNumber;
            AssertAnnouncementsToAddedPeer(peerHeadNumber: tipNumber, expectedAnnouncements);
        }

        [Test]
        public void Retry_cache_counts_the_connected_peers()
        {
            _txPool = CreatePool();

            RecordingTxPoolPeer peerB = new(TestItem.PublicKeyB);
            _txPool.AddPeer(new RecordingTxPoolPeer(TestItem.PublicKeyA));
            _txPool.AddPeer(peerB);
            _txPool.AddPeer(new RecordingTxPoolPeer(TestItem.PublicKeyB));
            int connected = _txPool.RetryCache.ConnectedPeers;
            _txPool.RemovePeer(TestItem.PublicKeyA);
            _txPool.RemovePeer(TestItem.PublicKeyA);
            int afterKeyRemoval = _txPool.RetryCache.ConnectedPeers;
            _txPool.RemovePeer(peerB);
            _txPool.RemovePeer(peerB);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(connected, Is.EqualTo(2), "a peer added twice counts once");
                Assert.That(afterKeyRemoval, Is.EqualTo(1), "a peer removed twice counts once");
                Assert.That(_txPool.RetryCache.ConnectedPeers, Is.EqualTo(0), "a session removed by its peer instance stops counting");
            }
        }

        [Test]
        public void should_notify_peer_only_once()
        {
            _txPool = CreatePool();
            RecordingTxPoolPeer txPoolPeer = new(TestItem.PublicKeyA);
            _txPool.AddPeer(txPoolPeer);
            _ = AddTransactionToPool();
            Assert.That(() => txPoolPeer.BatchCount(sendFullTx: true), Is.Not.Zero.After(500, 10));
            Assert.That(txPoolPeer.BatchCount(sendFullTx: false), Is.Zero);
        }

        [Test]
        public void should_keep_notifying_peer_after_another_connection_with_its_id_is_removed()
        {
            _txPool = CreatePool();
            RecordingTxPoolPeer registered = new(TestItem.PublicKeyA);
            _txPool.AddPeer(registered);
            _txPool.RemovePeer(new RecordingTxPoolPeer(TestItem.PublicKeyA));
            _ = AddTransactionToPool();
            Assert.That(() => registered.BatchCount(sendFullTx: true), Is.Not.Zero.After(500, 10));
        }

        [TestCase(true, TestName = "should_send_to_peers_full_newly_added_local_tx")]
        [TestCase(false, TestName = "should_not_send_to_peers_full_newly_added_external_tx")]
        public void should_handle_sending_newly_added_tx_to_peers(bool isLocal)
        {
            _txPool = CreatePool();
            ITxPoolPeer txPoolPeer = Substitute.For<ITxPoolPeer>();
            txPoolPeer.Id.Returns(TestItem.PublicKeyA);
            _txPool.AddPeer(txPoolPeer);
            Transaction tx = AddTransactionToPool(isLocal);

            if (isLocal)
            {
                txPoolPeer.Received().SendNewTransaction(tx);
            }
            else
            {
                txPoolPeer.DidNotReceive().SendNewTransaction(tx);
            }
        }

        [Test]
        public void should_accept_access_list_transactions_only_when_eip2930_enabled([Values(false, true)] bool eip2930Enabled)
        {
            if (!eip2930Enabled)
            {
                _blockTree.BestSuggestedHeader = Build.A.BlockHeader.WithNumber(MainnetSpecProvider.BerlinBlockNumber - 1).TestObject;
                Block block = Build.A.Block.WithNumber(MainnetSpecProvider.BerlinBlockNumber - 2).TestObject;
                _blockTree.Head = block;
            }

            _txPool = CreatePool(null, new TestSpecProvider(eip2930Enabled ? Berlin.Instance : Istanbul.Instance));
            Transaction tx = Build.A.Transaction
                .WithType(TxType.AccessList)
                .WithChainId(TestBlockchainIds.ChainId)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(eip2930Enabled ? 1 : 0));
                Assert.That(result, Is.EqualTo(eip2930Enabled ? AcceptTxResult.Accepted : AcceptTxResult.Invalid));
            }
        }

        [Test]
        public void should_accept_only_when_synced([Values(false, true)] bool isSynced, [Values(false, true)] bool isLocal, [Values(false, true)] bool acceptTxWhenNotSynced)
        {
            if (!isSynced)
            {
                _blockTree.BestSuggestedHeader = Build.A.BlockHeader.WithNumber(MainnetSpecProvider.BerlinBlockNumber - 1).TestObject;
                Block block = Build.A.Block.WithNumber(1).TestObject;
                _blockTree.Head = block;
            }

            _txPool = CreatePool(new TxPoolConfig { GasLimit = TxGasLimit, AcceptTxWhenNotSynced = acceptTxWhenNotSynced }, new TestSpecProvider(Berlin.Instance));
            Transaction tx = Build.A.Transaction
                .WithChainId(TestBlockchainIds.ChainId)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            AcceptTxResult result = _txPool.SubmitTx(tx, isLocal ? TxHandlingOptions.PersistentBroadcast : TxHandlingOptions.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo((isSynced || isLocal || acceptTxWhenNotSynced) ? 1 : 0));
                Assert.That(result, Is.EqualTo((isSynced || isLocal || acceptTxWhenNotSynced) ? AcceptTxResult.Accepted : AcceptTxResult.Syncing));
            }
        }

        [Test]
        public void When_MaxFeePerGas_is_lower_than_MaxPriorityFeePerGas_tx_is_invalid()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .WithMaxPriorityFeePerGas(10.GWei)
                .WithMaxFeePerGas(5.GWei)
                .WithType(TxType.EIP1559)
                .TestObject;
            EnsureSenderBalance(tx);
            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
                Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
            }
        }

        [TestCase(0u, 1, TestName = "should_accept_zero_MaxFeePerGas_and_zero_MaxPriorityFee_1559_tx")]
        [TestCase(1u, 0, TestName = "should_reject_zero_MaxFeePerGas_and_positive_MaxPriorityFee_1559_tx")]
        public void should_handle_zero_MaxFeePerGas_1559_tx(uint maxPriorityFeePerGas, int expectedPending)
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            _txPool = CreatePool(null, specProvider);
            Transaction tx = Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(UInt256.Zero)
                .WithMaxPriorityFeePerGas((UInt256)maxPriorityFeePerGas)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedPending));
        }

        [TestCase(true, TestName = "should_return_true_when_asking_for_txHash_existing_in_pool")]
        [TestCase(false, TestName = "should_return_false_when_asking_for_not_known_txHash")]
        public void should_check_if_txHash_is_known(bool addTxFirst)
        {
            _txPool = CreatePool();
            if (addTxFirst)
            {
                Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
                EnsureSenderBalance(tx);
                _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(_txPool.IsKnown(tx.Hash), Is.EqualTo(true));
                    Assert.That(_txPool.IsKnown(in tx.Hash!.ValueHash256), Is.True);
                    Assert.That(_txPool.RemoveTransaction(tx.Hash), Is.EqualTo(true));
                }
            }
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(_txPool.IsKnown(TestItem.KeccakA), Is.EqualTo(false));
                    Assert.That(_txPool.IsKnown(in TestItem.KeccakA.ValueHash256), Is.False);
                }
                Transaction tx = Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject;
                Assert.That(_txPool.RemoveTransaction(tx.Hash), Is.EqualTo(false));
            }
        }

        [Test]
        public async Task HashCacheSize_sizes_the_long_term_cache_of_known_tx_hashes([Values(0, 1024)] int hashCacheSize)
        {
            _txPool = CreatePool(new TxPoolConfig { HashCacheSize = hashCacheSize });
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(_txPool.IsKnown(tx.Hash), Is.True, "the per-block cache must know a just-submitted tx whatever the long-term size");

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.TestObject);

            Assert.That(_txPool.IsKnown(tx.Hash), Is.EqualTo(hashCacheSize > 0));
        }

        [Test]
        public async Task HashCacheSize_bounds_the_known_tx_hashes_kept_after_a_new_head()
        {
            // Capacity eight is a single eight-way set that fills vacant ways before evicting, so once more than
            // eight hashes are pooled it holds exactly eight of them.
            const int hashCacheSize = 8;
            const int txCount = 64;
            _txPool = CreatePool(new TxPoolConfig { HashCacheSize = hashCacheSize });
            Transaction[] txs = new Transaction[txCount];
            for (int i = 0; i < txCount; i++)
            {
                txs[i] = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i]).TestObject;
                EnsureSenderBalance(txs[i]);
                Assert.That(_txPool.SubmitTx(txs[i], TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.TestObject);

            Assert.That(txs.Count(tx => _txPool.IsKnown(tx.Hash)), Is.EqualTo(hashCacheSize));
        }

        [Test]
        public void should_return_false_when_trying_to_remove_tx_with_null_txHash()
        {
            _txPool = CreatePool();
            Assert.That(_txPool.RemoveTransaction(null), Is.EqualTo(false));
        }

        [Test]
        public void should_refresh_pending_transactions_snapshot_after_removing_transaction()
        {
            _txPool = CreatePool();
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingTransactions(), Has.One.Matches<MempoolTransaction>(transaction => transaction!.Transaction.Hash == tx.Hash));
            Assert.That(_txPool.RemoveTransaction(tx.Hash), Is.True);

            MempoolTransaction[] snapshot = _txPool.GetPendingTransactions();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshot, Is.Empty);
                Assert.That(snapshot.Length, Is.EqualTo(_txPool.GetPendingTransactionsCount()));
            }
        }

        [TestCase(0, 0, false)]
        [TestCase(0, 1, true)]
        [TestCase(1, 2, true)]
        [TestCase(10, 11, true)]
        [TestCase(100, 0, false)]
        [TestCase(100, 80, false)]
        [TestCase(100, 109, false)]
        [TestCase(100, 110, true)]
        [TestCase(1_000_000_000, 1_099_999_999, false)]
        [TestCase(1_000_000_000, 1_100_000_000, true)]
        public void should_replace_tx_with_same_sender_and_nonce_only_if_new_fee_is_at_least_10_percent_higher_than_old(int oldGasPrice, int newGasPrice, bool replaced)
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            _txPool = CreatePool(null, specProvider);
            Transaction oldTx = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(0).WithGasPrice((UInt256)oldGasPrice).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction newTx = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(0).WithGasPrice((UInt256)newGasPrice).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _txPool.SubmitTx(oldTx, TxHandlingOptions.PersistentBroadcast);
            _txPool.SubmitTx(newTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.GetPendingTransactions().First().Transaction, Is.EqualTo(replaced ? newTx : oldTx));
            }
        }

        [TestCase(0, 0, 0, 0, false)]
        [TestCase(0, 1, 0, 1, true)]
        [TestCase(1, 2, 1, 1, false)]
        [TestCase(1, 1, 1, 2, false)]
        [TestCase(1, 2, 1, 2, true)]
        [TestCase(10, 11, 10, 11, true)]
        [TestCase(100, 0, 100, 100, false)]
        [TestCase(100, 80, 100, 80, false)]
        [TestCase(100, 109, 100, 120, false)]
        [TestCase(100, 120, 100, 109, false)]
        [TestCase(100, 110, 100, 110, true)]
        [TestCase(1_000_000_000, 1_099_999_999, 1_000_000_000, 1_099_999_999, false)]
        [TestCase(1_000_000_000, 1_100_000_000, 1_000_000_000, 1_100_000_000, true)]
        public void should_replace_1559tx_with_same_sender_and_nonce_only_if_both_new_maxPriorityFeePerGas_and_new_maxFeePerGas_are_at_least_10_percent_higher_than_old(int oldMaxFeePerGas, int newMaxFeePerGas, int oldMaxPriorityFeePerGas, int newMaxPriorityFeePerGas, bool replaced)
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            _txPool = CreatePool(null, specProvider);
            Transaction oldTx = Build.A.Transaction
                .WithSenderAddress(TestItem.AddressA)
                .WithNonce(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas((UInt256)oldMaxFeePerGas)
                .WithMaxPriorityFeePerGas((UInt256)oldMaxPriorityFeePerGas)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction newTx = Build.A.Transaction
                .WithSenderAddress(TestItem.AddressA)
                .WithNonce(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas((UInt256)newMaxFeePerGas)
                .WithMaxPriorityFeePerGas((UInt256)newMaxPriorityFeePerGas)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _txPool.SubmitTx(oldTx, TxHandlingOptions.PersistentBroadcast);
            _txPool.SubmitTx(newTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.GetPendingTransactions().First().Transaction, Is.EqualTo(replaced ? newTx : oldTx));
            }
        }

        [Test]
        public void should_always_replace_zero_fee_tx([Values(TxType.Legacy, TxType.EIP1559)] TxType txType, [Values(0, 1, 1000000)] int newFee)
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            _txPool = CreatePool(null, specProvider);

            TransactionBuilder<Transaction> oldBuilder = Build.A.Transaction
                .WithNonce(0)
                .WithType(txType)
                .WithTo(TestItem.AddressB);
            TransactionBuilder<Transaction> newBuilder = Build.A.Transaction
                .WithNonce(0)
                .WithType(txType)
                .WithTo(TestItem.AddressC);

            if (txType == TxType.EIP1559)
            {
                oldBuilder.WithMaxFeePerGas(UInt256.Zero).WithMaxPriorityFeePerGas(UInt256.Zero);
                newBuilder.WithMaxFeePerGas((UInt256)newFee).WithMaxPriorityFeePerGas(UInt256.Zero);
            }
            else
            {
                oldBuilder.WithGasPrice(UInt256.Zero);
                newBuilder.WithGasPrice((UInt256)newFee);
            }

            Transaction oldTx = oldBuilder.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction newTx = newBuilder.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

            _txPool.SubmitTx(oldTx, TxHandlingOptions.PersistentBroadcast);
            _txPool.SubmitTx(newTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.GetPendingTransactions().First().Transaction, Is.EqualTo(newTx));
            }
        }

        [Test]
        public void TooExpensiveTxFilter_correctly_calculates_cumulative_cost()
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            _txPool = CreatePool(null, specProvider);
            EnsureSenderBalance(TestItem.AddressF, 1);

            Transaction zeroCostTx = Build.A.Transaction
                .WithNonce(0)
                .WithValue(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(0)
                .WithMaxPriorityFeePerGas(0)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyF).TestObject;

            Assert.That(_txPool.SubmitTx(zeroCostTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            // Cumulative cost should be 1
            Transaction expensiveTx = Build.A.Transaction
                .WithNonce(1)
                .WithValue(1)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(0)
                .WithMaxPriorityFeePerGas(0)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyF).TestObject;
            Assert.That(_txPool.SubmitTx(expensiveTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
        }

        [Test]
        public void should_increase_nonce_when_transaction_not_included_in_txPool_but_broadcasted()
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            _txPool = CreatePool(new TxPoolConfig { Size = 2 }, specProvider);

            ITxPoolPeer peer = Substitute.For<ITxPoolPeer>();
            peer.Id.Returns(TestItem.PublicKeyA);

            _txPool.AddPeer(peer);

            // Add two transactions with high gas price
            Transaction firstTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(100)
                .WithMaxPriorityFeePerGas(100)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction secondTx = Build.A.Transaction
                .WithNonce(1)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(100)
                .WithMaxPriorityFeePerGas(100)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(firstTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(secondTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactions().Select(static tx => tx.Transaction), Does.Contain(firstTx));
                Assert.That(_txPool.GetPendingTransactions().Select(static tx => tx.Transaction), Does.Contain(secondTx));
                Assert.That(_txPool.GetOwnPendingTransactions().Select(static tx => tx.Transaction), Does.Not.Contain(firstTx));
                Assert.That(_txPool.GetOwnPendingTransactions().Select(static tx => tx.Transaction), Does.Not.Contain(secondTx));
            }

            // Send cheap transaction => Not included in txPool
            Transaction cheapTx = Build.A.Transaction
                .WithNonce(2)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(1)
                .WithMaxPriorityFeePerGas(1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Assert.That(_txPool.SubmitTx(cheapTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactions().Select(static tx => tx.Transaction), Does.Not.Contain(cheapTx));
                Assert.That(_txPool.GetOwnPendingTransactions().Select(static tx => tx.Transaction), Does.Contain(cheapTx));
            }
            peer.Received().SendNewTransaction(cheapTx);

            // Send transaction with increased nonce => NonceGap should not appear as previous transaction is broadcasted, should be accepted
            Transaction fourthTx = Build.A.Transaction
                .WithNonce(3)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(1)
                .WithMaxPriorityFeePerGas(1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Assert.That(_txPool.SubmitTx(fourthTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactions().Select(static tx => tx.Transaction), Does.Not.Contain(fourthTx));
                Assert.That(_txPool.GetOwnPendingTransactions().Select(static tx => tx.Transaction), Does.Contain(fourthTx));
            }
            peer.Received().SendNewTransaction(fourthTx);
        }

        [Test]
        [NonParallelizable]
        public void should_include_transaction_after_removal()
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            _txPool = CreatePool(new TxPoolConfig { Size = 2 }, specProvider);

            Transaction txA = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(1)
                .WithMaxPriorityFeePerGas(1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            Assert.That(_txPool.SubmitTx(txA, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Transaction expensiveTx1 = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(100)
                .WithMaxPriorityFeePerGas(100)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction expensiveTx2 = Build.A.Transaction
                .WithNonce(1)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(100)
                .WithMaxPriorityFeePerGas(100)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(expensiveTx1, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(expensiveTx2, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            ManualResetEventSlim headProcessed = new();
            _txPool.TxPoolHeadChanged += (_, _) => headProcessed.Set();
            _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(Build.A.Block.WithTransactions(expensiveTx1).TestObject));
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(headProcessed.Wait(TimeSpan.FromSeconds(30)), Is.True, "Pool did not finish processing head change");
#pragma warning restore NUnit2045

            Assert.That(_txPool.SubmitTx(txA, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        [TestCase(true, 1, 1, true)]
        [TestCase(true, 1, 0, true)]
        [TestCase(true, 0, 0, true)]
        [TestCase(false, 1, 1, true)]
        [TestCase(false, 1, 0, false)]
        [TestCase(false, 0, 0, false)]
        public void Should_filter_txs_depends_on_priority_contract(bool thereIsPriorityContract, int balance, int fee, bool shouldBeAccepted)
        {
            ISpecProvider specProvider = GetLondonSpecProvider();
            _txPool = CreatePool(specProvider: specProvider, thereIsPriorityContract: thereIsPriorityContract);
            EnsureSenderBalance(TestItem.AddressF, (UInt256)balance * GasCostOf.Transaction);

            Transaction zeroCostTx = Build.A.Transaction
                .WithNonce(0)
                .WithValue(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas((UInt256)fee)
                .WithMaxPriorityFeePerGas((UInt256)fee)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyF).TestObject;

            AcceptTxResult result = _txPool.SubmitTx(zeroCostTx, TxHandlingOptions.None);
            if (shouldBeAccepted)
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            }
            else
            {
                Assert.That(result, Is.Not.EqualTo(AcceptTxResult.Accepted));
            }
        }

        [Test]
        public void Should_not_replace_better_txs_by_worse_ones()
        {
            TxPoolConfig txPoolConfig = new() { Size = 128 };
            _txPool = CreatePool(txPoolConfig);

            using ArrayPoolList<Transaction> transactions = new(txPoolConfig.Size, txPoolConfig.Size);
            // send (size - 1) standard txs from different senders
            Parallel.For(0, txPoolConfig.Size, i =>
            {
                transactions[i] = Build.A.Transaction
                    .WithNonce(0)
                    .WithValue(0)
                    .WithGasPrice(10)
                    .WithTo(TestItem.AddressB)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i]).TestObject;
            });

            for (int i = 0; i < txPoolConfig.Size - 1; i++)
            {
                Transaction tx = transactions[i];
                EnsureSenderBalance(TestItem.PrivateKeys[i].Address, UInt256.MaxValue);
                AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txPoolConfig.Size - 1));
                Assert.That(_txPool.GetPendingTransactionsBySender().Keys.Count, Is.EqualTo(txPoolConfig.Size - 1));
            }

            // send 1 cheap tx from sender X
            PrivateKey privateKeyOfAttacker = TestItem.PrivateKeys[txPoolConfig.Size];
            Transaction cheapTx = Build.A.Transaction
                .WithNonce(0)
                .WithValue(0)
                .WithGasPrice(1)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, privateKeyOfAttacker).TestObject;

            EnsureSenderBalance(privateKeyOfAttacker.Address, UInt256.MaxValue);
            AcceptTxResult cheapTxResult = _txPool.SubmitTx(cheapTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(cheapTxResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txPoolConfig.Size));
                Assert.That(_txPool.GetPendingTransactionsBySender().Keys.Count, Is.EqualTo(txPoolConfig.Size));
            }

            using ArrayPoolList<Transaction> txs = new(txPoolConfig.Size, txPoolConfig.Size);
            // send (size - 1) standard txs from different senders
            Parallel.For(0, txPoolConfig.Size, i =>
            {
                txs[i] = Build.A.Transaction
                    .WithNonce(i + 1)
                    .WithValue(0)
                    .WithGasPrice(1000)
                    .WithTo(TestItem.AddressB)
                    .SignedAndResolved(_ethereumEcdsa, privateKeyOfAttacker).TestObject;
            });

            // send (size - 1) expensive txs from sender X
            for (int i = 0; i < txPoolConfig.Size - 1; i++)
            {
                Transaction tx = txs[i];

                AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result, Is.EqualTo(AcceptTxResult.FeeTooLowToCompete));

                    // newly coming txs should evict themselves
                    Assert.That(_txPool.GetPendingTransactionsBySender().Keys.Count, Is.EqualTo(txPoolConfig.Size));
                }
            }

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txPoolConfig.Size));
        }

        [Test]
        public void Should_not_replace_ready_txs_by_nonce_gap_ones()
        {
            TxPoolConfig txPoolConfig = new() { Size = 128 };
            _txPool = CreatePool(txPoolConfig);

            using ArrayPoolList<Transaction> txs = new(txPoolConfig.Size, txPoolConfig.Size);
            // send (size - 1) standard txs from different senders
            Parallel.For(0, txPoolConfig.Size, i =>
            {
                txs[i] = Build.A.Transaction
                    .WithNonce(0)
                    .WithGasPrice(10)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i]).TestObject;
            });

            // send (size - 1) standard txs from different senders
            for (int i = 0; i < txPoolConfig.Size - 1; i++)
            {
                Transaction tx = txs[i];

                EnsureSenderBalance(TestItem.PrivateKeys[i].Address, UInt256.MaxValue);
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txPoolConfig.Size - 1));
                Assert.That(_txPool.GetPendingTransactionsBySender().Keys.Count, Is.EqualTo(txPoolConfig.Size - 1));
            }

            const int nonceGap = 100;
            // send 1 expensive nonce-gap tx from sender X
            PrivateKey privateKeyOfAttacker = TestItem.PrivateKeys[txPoolConfig.Size];
            Transaction nonceGapTx = Build.A.Transaction
                .WithNonce(nonceGap)
                .WithGasPrice(1000)
                .SignedAndResolved(_ethereumEcdsa, privateKeyOfAttacker).TestObject;

            EnsureSenderBalance(privateKeyOfAttacker.Address, UInt256.MaxValue);
            Assert.That(_txPool.SubmitTx(nonceGapTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txPoolConfig.Size));
                Assert.That(_txPool.GetPendingTransactionsBySender().Keys.Count, Is.EqualTo(txPoolConfig.Size));
            }

            using ArrayPoolList<Transaction> txs2 = new(txPoolConfig.Size, txPoolConfig.Size);
            Parallel.For(0, txPoolConfig.Size, i =>
            {
                txs2[i] = Build.A.Transaction
                    .WithNonce(i + 1 + nonceGap)
                    .WithGasPrice(1000)
                    .SignedAndResolved(_ethereumEcdsa, privateKeyOfAttacker).TestObject;
            });
            // send (size - 1) expensive txs from sender X with consecutive nonces
            for (int i = 0; i < txPoolConfig.Size - 1; i++)
            {
                Transaction tx = txs2[i];
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.FeeTooLowToCompete));
#pragma warning restore NUnit2045

                // newly coming txs should evict themselves
                Assert.That(_txPool.GetPendingTransactionsBySender().Keys.Count, Is.EqualTo(txPoolConfig.Size));
            }

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txPoolConfig.Size));
        }

        [TestCase(9, false)]
        [TestCase(11, true)]
        public void Should_not_add_underpaid_tx_even_if_lower_nonces_are_expensive(int gasPrice, bool expectedResult)
        {
            TxPoolConfig txPoolConfig = new() { Size = 128 };
            _txPool = CreatePool(txPoolConfig);

            using ArrayPoolList<Transaction> txs = new(txPoolConfig.Size, txPoolConfig.Size);
            Parallel.For(1, txPoolConfig.Size, i =>
            {
                txs[i] = Build.A.Transaction
                    .WithNonce(0)
                    .WithValue(0)
                    .WithGasPrice(10)
                    .WithTo(TestItem.AddressB)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i]).TestObject;
            });

            // send standard txs from different senders
            for (int i = 1; i < txPoolConfig.Size; i++)
            {
                Transaction tx = txs[i];
                EnsureSenderBalance(TestItem.PrivateKeys[i].Address, UInt256.MaxValue);
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txPoolConfig.Size - 1));

            // send first tx from sender X - expensive
            Transaction firstTx = Build.A.Transaction
                .WithNonce(0)
                .WithValue(0)
                .WithGasPrice(11)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[0]).TestObject;

            EnsureSenderBalance(TestItem.PrivateKeys[0].Address, UInt256.MaxValue);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(firstTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txPoolConfig.Size));

            // sender X is sending another tx with different gasprice
            Transaction secondTx = Build.A.Transaction
                .WithNonce(1)
                .WithValue(0)
                .WithGasPrice((UInt256)gasPrice)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[0]).TestObject;

            AcceptTxResult result = _txPool.SubmitTx(secondTx, TxHandlingOptions.PersistentBroadcast);

            Assert.That(result, Is.EqualTo(expectedResult ? AcceptTxResult.Accepted : AcceptTxResult.FeeTooLowToCompete));
        }

        [Test]
        public void Should_correctly_add_tx_to_local_pool_when_underpaid([Values] TxType txType)
        {
            // Should only add non-blob transactions to local pool when underpaid
            bool expectedResult = txType != TxType.Blob;

            // Frame txs are rejected at ingress under Prague; EIP-8141 activates at Bogota
            if (txType == TxType.FrameTx) return;

            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 30, PersistentBlobStorageSize = 0 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            Transaction[] transactions = GetTransactions(GetPeers(3), true, false);

            foreach (Address address in transactions.Select(static t => t.SenderAddress!).Distinct())
            {
                EnsureSenderBalance(address!, UInt256.MaxValue);
            }

            // setup full tx pool
            foreach (Transaction transaction in transactions)
            {
                transaction.GasPrice = 10.GWei;
                _txPool.SubmitTx(transaction, TxHandlingOptions.None);
            }

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(30));

            MempoolTransaction testTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(txType)
                .WithShardBlobTxTypeAndFieldsIfBlobTx()
                .WithAuthorizationCodeIfAuthorizationListTx()
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(txType != TxType.SetCode ? GasCostOf.Transaction : GasCostOf.Transaction + GasCostOf.NewAccount)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(testTx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(expectedResult ? AcceptTxResult.Accepted : AcceptTxResult.FeeTooLowToCompete));
                Assert.That(_txPool.GetOwnPendingTransactions().Length, Is.EqualTo(expectedResult ? 1 : 0));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0));
                Assert.That(_txPool.GetPendingTransactions().Select(static tx => tx.Transaction), Does.Not.Contain(testTx.Transaction));
            }
        }

        [Test]
        public void SubmitTx_FrameTransaction_RejectedAtIngressAsNotSupported()
        {
            _txPool = CreatePool();
            Transaction frameTx = Build.A.Transaction
                .WithType(TxType.FrameTx)
                .WithNonce(0)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithGasLimit(100_000)
                .WithTo(TestItem.AddressB)
                .WithSenderAddress(TestItem.AddressA)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.NotSupportedTxType), "frame transactions must be rejected at pool ingress");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0), "no frame transaction may enter the pool");
            }
        }

        [Test]
        public async Task SubmitTx_PluginTxType_RejectedByRegisteredIncomingFilter()
        {
            // Like a deposit: unsigned, its sender a field, and valid for block validation, so only the plugin's pre-hash filter keeps it out.
            const TxType pluginTxType = (TxType)0x7D;
            using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
                .AddSingleton<IIncomingTxFilter>(new RejectTxTypeFilter(pluginTxType)));
            chain.Container.Resolve<TxValidator>().RegisterValidator(pluginTxType, Always.Valid);
            TxDecoder.Instance.RegisterDecoder(pluginTxType, new EIP1559TxDecoder());
            try
            {
                Transaction tx = Build.A.Transaction
                    .WithType(pluginTxType)
                    .WithNonce(0)
                    .WithGasLimit(100_000)
                    .WithTo(TestItem.AddressB)
                    .WithSenderAddress(TestItem.AddressB)
                    .TestObject;

                AcceptTxResult first = chain.TxPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
                AcceptTxResult second = chain.TxPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(first, Is.EqualTo(AcceptTxResult.NotSupportedTxType));
                    Assert.That(second, Is.EqualTo(AcceptTxResult.NotSupportedTxType));
                    Assert.That(chain.TxPool.GetPendingTransactionsCount(), Is.Zero);
                }
            }
            finally
            {
                TxDecoder.Instance.RegisterDecoder(pluginTxType, null!);
            }
        }

        private sealed class RejectTxTypeFilter(TxType txType) : IIncomingTxFilter
        {
            public bool RunBeforeHash => true;

            public AcceptTxResult Accept(MempoolTransaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions) =>
                tx.Transaction.Type == txType ? AcceptTxResult.NotSupportedTxType : AcceptTxResult.Accepted;
        }

        [Test]
        public void SubmitTx_FrameTransaction_AcceptedWhenEip8141Active()
        {
            // MAX_VERIFY_GAS disabled: this covers payer resolution, not the verify-gas bound.
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance));
            // A default-code self_verify frame tx: the sender is its own payer, resolved natively.
            Transaction frameTx = SelfVerifyFrameTx();

            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted), "frame transactions must enter the pool once the EIP-8141 fork is active");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "the frame transaction must be pending");
                Assert.That(Pooled(frameTx)!.PayerAddress, Is.EqualTo(TestItem.PrivateKeyA.Address), "the self_verify payer must be resolved to the sender");
            }
        }

        [Test]
        public void EvictTransaction_drops_a_frame_tx_on_the_first_failure_under_the_default_budget()
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction frameTx = SelfVerifyFrameTx();
            _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.EvictTransaction(frameTx), Is.True, "the default budget evicts on the first failed attempt");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "the frame transaction leaves the pool at once");
            }
        }

        [Test]
        public async Task EvictTransaction_spends_one_retry_budget_unit_per_head()
        {
            const int budget = 2;
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>()).Returns(FrameTxSimulationResult.Accept(TestItem.AddressD));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxEvictionRetryBudget = budget }, new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Transaction frameTx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            int evicted = 0;
            _txPool.EvictedPending += (_, _) => evicted++;

            Assert.That(_txPool.EvictTransaction(frameTx), Is.False, "the first production failure on a head is kept");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.EvictTransaction(frameTx), Is.False, "a second failure on the same head spends no further unit");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "the frame transaction stays pending while its budget lasts");
            }

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);
            Assert.That(_txPool.EvictTransaction(frameTx), Is.True, "failing on a second head spends the last unit and evicts");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(evicted, Is.EqualTo(1), "eviction is surfaced exactly once");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "the frame transaction leaves the pool once its budget is spent");
            }
        }

        // The retry ledger's only cleanup is removal, so an entry created after one has run would never be
        // reclaimed. Pinning creation to admission is what makes that unreachable, rather than unlikely.
        [Test]
        [NonParallelizable]
        public void EvictTransaction_never_opens_a_retry_record_of_its_own()
        {
            long held = Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries);
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxEvictionRetryBudget = 2 }, new TestSpecProvider(Eip8141Prototype.Instance));

            Transaction frameTx = SelfVerifyFrameTx();
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            long afterAdmission = Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries);
            Assert.That(_txPool.RemoveTransaction(frameTx.Hash), Is.True);

            long afterRemoval = Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries);
            _txPool.EvictTransaction(frameTx);
            long afterEviction = Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterAdmission, Is.EqualTo(held + 1), "admission opens the record, under the same lock removal drops it under");
                Assert.That(afterRemoval, Is.EqualTo(held), "the removal that cleans the record up has a record to clean up");
                Assert.That(afterEviction, Is.EqualTo(held), "a transaction the pool no longer holds leaves no record behind");
            }
        }

        // Disposal unsubscribes the handler the records are released by while the pools still hold what they
        // were opened for, so it is the one exit from the pool that has to release them itself.
        [Test]
        [NonParallelizable]
        public async Task Disposing_the_pool_releases_the_retry_records_it_still_holds()
        {
            long held = Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries);
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxEvictionRetryBudget = 2 }, new TestSpecProvider(Eip8141Prototype.Instance));

            Assert.That(_txPool.SubmitTx(SelfVerifyFrameTx(), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            long whilePooled = Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries);

            await _txPool.DisposeAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(whilePooled, Is.EqualTo(held + 1), "the transaction is still pooled when disposal starts");
                Assert.That(Volatile.Read(ref Metrics.FrameTxEvictionRetryLedgerEntries), Is.EqualTo(held),
                    "disposal releases the records no removal can reach any more");
            }
        }

        // The budget is per pool residency: eviction clears the long-term hash cache so the same transaction may
        // come back, and coming back is what grants it a fresh one. Pins the semantics the config documents.
        [Test]
        public async Task Resubmitting_an_evicted_frame_tx_opens_a_fresh_retry_budget()
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxEvictionRetryBudget = 2 }, new TestSpecProvider(Eip8141Prototype.Instance));

            Transaction frameTx = SelfVerifyFrameTx();
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            bool droppedOnFirstHead = _txPool.EvictTransaction(frameTx);
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);
            bool droppedOnSecondHead = _txPool.EvictTransaction(frameTx);

            AcceptTxResult resubmitted = _txPool.SubmitTx(frameTx, TxHandlingOptions.None);
            bool droppedOnResubmission = _txPool.EvictTransaction(frameTx);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(droppedOnFirstHead, Is.False, "the first production failure on a head is kept");
                Assert.That(droppedOnSecondHead, Is.True, "failing on a second head spends the last unit and evicts");
                Assert.That(resubmitted, Is.EqualTo(AcceptTxResult.Accepted), "eviction is a drop, not a verdict");
                Assert.That(droppedOnResubmission, Is.False, "re-entering the pool opens a record with nothing spent against it");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "and the transaction is kept on that budget");
            }
        }

        // Both filters are wired into the pool, and the placement filter runs ahead of the one that would
        // otherwise claim the same layout — deleting either line leaves every filter fixture green.
        [Test]
        public void SubmitTx_FrameTransactionWithAVerifyFrameBehindThePrefix_IsRejected()
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction frameTx = SelfVerifyFrameTx(
                new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, gasLimit: 1_000, UInt256.Zero, Array.Empty<byte>()),
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 1_000, UInt256.Zero, Array.Empty<byte>()));

            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast),
                Is.EqualTo(AcceptTxResult.FrameTxVerifyAfterPrefix));
        }

        [Test]
        public void SubmitTx_FrameTransactionWithAMisplacedExpiryFrame_IsRejectedOnItsPlacement()
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction frameTx = SelfVerifyFrameTx(FrameTxTestFrames.ExpiryAt(deadline: 1_000));

            // The placement verdict, not the one the trailing VERIFY frame would otherwise earn.
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast),
                Is.EqualTo(AcceptTxResult.FrameTxMisplacedExpiryFrame));
        }

        [Test]
        public void SubmitTx_FrameTransactionWithAMisplacedRecentRootFrame_IsRejectedOnItsPlacement()
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction frameTx = SelfVerifyFrameTx(FrameTxTestFrames.RecentRootVerify(20_000, RecentRootTuple));

            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast),
                Is.EqualTo(AcceptTxResult.FrameTxMisplacedRecentRootFrame));
        }

        private const ulong RecentRootSlot = 1_000;

        private static readonly (ValueHash256 SourceId, ulong Slot, ValueHash256 Root) RecentRootTuple =
            (TestItem.KeccakA.ValueHash256, RecentRootSlot, TestItem.KeccakB.ValueHash256);

        [TestCase(RecentRootSlot, true, true, 1, false, TestName = "recent_root_frame_is_retained_while_its_entry_verifies")]
        [TestCase(RecentRootSlot + Eip8272Constants.RecentRootLength - 2, true, true, 1, false, TestName = "recent_root_frame_is_retained_at_the_window_edge")]
        [TestCase(RecentRootSlot + Eip8272Constants.RecentRootLength - 1, true, true, 0, true, TestName = "recent_root_frame_is_evicted_resubmittably_once_its_slot_ages_out")]
        [TestCase(RecentRootSlot, false, true, 0, true, TestName = "recent_root_frame_is_evicted_resubmittably_when_its_entry_is_missing")]
        [TestCase(RecentRootSlot, true, false, 0, true, TestName = "recent_root_frame_is_evicted_resubmittably_when_the_contract_code_differs")]
        public async Task Recent_root_frame_transaction_is_rechecked_on_new_head(ulong headSlot, bool committed, bool recentRootCode, int expectedPending, bool resubmittable)
        {
            _txPool = CreatePool(null, new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true }));
            _stateProvider.InsertCode(recentRootCode ? Eip8272Constants.RecentRootCode.ToArray() : [0x00], Eip8272Constants.RecentRootAddress);
            Transaction frameTx = SignedFrameTx([FrameTxTestFrames.RecentRootVerify(20_000, RecentRootTuple), SelfVerifyPrefixFrame()]);
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            if (committed)
            {
                _stateProvider.Set(RecentRootStore.ReferenceCell(RecentRootTuple.SourceId, RecentRootSlot),
                    RecentRootStore.EntryHash(RecentRootTuple.SourceId, RecentRootSlot, RecentRootTuple.Root).ToUInt256());
            }

            await RaiseCanonicalHeadAndWait(Build.A.Block.WithNumber(1).WithSlotNumber(headSlot).TestObject);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedPending));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast) == AcceptTxResult.Accepted, Is.EqualTo(resubmittable));
        }

        [TestCase(1UL, 1, TestName = "recent_root_frame_is_not_reread_on_a_head_extending_the_previous_one")]
        [TestCase(Eip8272Constants.RecentRootLength - 1, 0, TestName = "recent_root_frame_ages_out_on_a_head_extending_the_previous_one")]
        public async Task Recent_root_frame_transaction_on_an_extending_head_is_checked_for_age_only(ulong slotsAfterWrite, int expectedPending)
        {
            _txPool = CreatePool(null, new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true }));
            _stateProvider.InsertCode(Eip8272Constants.RecentRootCode.ToArray(), Eip8272Constants.RecentRootAddress);
            StorageCell cell = RecentRootStore.ReferenceCell(RecentRootTuple.SourceId, RecentRootSlot);
            _stateProvider.Set(cell, RecentRootStore.EntryHash(RecentRootTuple.SourceId, RecentRootSlot, RecentRootTuple.Root).ToUInt256());
            Transaction frameTx = SignedFrameTx([FrameTxTestFrames.RecentRootVerify(20_000, RecentRootTuple), SelfVerifyPrefixFrame()]);
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            Block head = Build.A.Block.WithNumber(1).WithSlotNumber(RecentRootSlot).TestObject;
            await RaiseCanonicalHeadAndWait(head);
            _stateProvider.Set(cell, UInt256.Zero);

            await RaiseCanonicalHeadAndWait(Build.A.Block.WithNumber(2).WithParent(head).WithSlotNumber(RecentRootSlot + slotsAfterWrite).TestObject);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedPending));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast) == AcceptTxResult.Accepted, Is.EqualTo(expectedPending == 0));
        }

        [Test]
        public async Task Recent_root_frame_transaction_aged_out_is_readmitted_after_a_rollback_to_an_earlier_slot()
        {
            _txPool = CreatePool(null, new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true }));
            _stateProvider.InsertCode(Eip8272Constants.RecentRootCode.ToArray(), Eip8272Constants.RecentRootAddress);
            _stateProvider.Set(RecentRootStore.ReferenceCell(RecentRootTuple.SourceId, RecentRootSlot),
                RecentRootStore.EntryHash(RecentRootTuple.SourceId, RecentRootSlot, RecentRootTuple.Root).ToUInt256());
            Transaction frameTx = SignedFrameTx([FrameTxTestFrames.RecentRootVerify(20_000, RecentRootTuple), SelfVerifyPrefixFrame()]);
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            Block agedOutHead = Build.A.Block.WithNumber(1).WithSlotNumber(RecentRootSlot + Eip8272Constants.RecentRootLength - 1).TestObject;
            await RaiseCanonicalHeadAndWait(agedOutHead);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);

            await RaiseCanonicalHeadAndWait(Build.A.Block.WithNumber(1).WithSlotNumber(RecentRootSlot).TestObject, agedOutHead);

            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
        }

        [Test]
        public async Task Recent_root_frame_transaction_admitted_against_a_newer_head_survives_a_queued_reorg_event_of_an_earlier_slot()
        {
            _txPool = CreatePool(null, new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true }));
            _stateProvider.InsertCode(Eip8272Constants.RecentRootCode.ToArray(), Eip8272Constants.RecentRootAddress);
            _stateProvider.Set(RecentRootStore.ReferenceCell(RecentRootTuple.SourceId, RecentRootSlot),
                RecentRootStore.EntryHash(RecentRootTuple.SourceId, RecentRootSlot, RecentRootTuple.Root).ToUInt256());
            Block reorgedIn = Build.A.Block.WithNumber(1).WithSlotNumber(RecentRootSlot - 1).TestObject;
            Block canonicalHead = Build.A.Block.WithNumber(2).WithParent(reorgedIn).WithSlotNumber(RecentRootSlot).TestObject;
            SetCanonicalHead(canonicalHead);
            Transaction frameTx = SignedFrameTx([FrameTxTestFrames.RecentRootVerify(20_000, RecentRootTuple), SelfVerifyPrefixFrame()]);
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            await RaiseCanonicalHeadAndWait(reorgedIn, Build.A.Block.WithNumber(1).WithSlotNumber(RecentRootSlot - 2).TestObject, canonicalHead);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
        }

        [Test]
        public async Task Recent_root_frame_transaction_is_evicted_resubmittably_by_a_head_before_activation()
        {
            OverridableReleaseSpec spec = new(Eip8141Prototype.Instance) { IsEip8272Enabled = true };
            _txPool = CreatePool(null, new TestSpecProvider(spec));
            _stateProvider.InsertCode(Eip8272Constants.RecentRootCode.ToArray(), Eip8272Constants.RecentRootAddress);
            _stateProvider.Set(RecentRootStore.ReferenceCell(RecentRootTuple.SourceId, RecentRootSlot),
                RecentRootStore.EntryHash(RecentRootTuple.SourceId, RecentRootSlot, RecentRootTuple.Root).ToUInt256());
            Transaction frameTx = SignedFrameTx([FrameTxTestFrames.RecentRootVerify(20_000, RecentRootTuple), SelfVerifyPrefixFrame()]);
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            spec.IsEip8272Enabled = false;

            await RaiseCanonicalHeadAndWait(Build.A.Block.WithNumber(1).WithSlotNumber(RecentRootSlot).TestObject);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
        }

        [Test]
        public async Task Recent_root_dependency_of_a_transaction_the_pool_no_longer_holds_is_dropped_on_new_head()
        {
            _txPool = CreatePool(null, new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true }));
            _stateProvider.InsertCode(Eip8272Constants.RecentRootCode.ToArray(), Eip8272Constants.RecentRootAddress);
            RecentRootDependencyIndex dependencies = (RecentRootDependencyIndex)typeof(TxPool)
                .GetField("_recentRootDependencies", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(_txPool)!;
            dependencies.Add(SignedFrameTx([FrameTxTestFrames.RecentRootVerify(20_000, RecentRootTuple), SelfVerifyPrefixFrame()]));

            await RaiseCanonicalHeadAndWait(Build.A.Block.WithNumber(1).WithSlotNumber(RecentRootSlot).TestObject);

            Assert.That(dependencies.Count, Is.Zero);
        }

        [TestCase(true, 1, TestName = "blob_carrying_recent_root_frame_is_retained_while_its_entry_verifies")]
        [TestCase(false, 0, TestName = "blob_carrying_recent_root_frame_is_evicted_when_its_entry_is_missing")]
        public async Task Blob_carrying_recent_root_frame_transaction_is_rechecked_on_new_head(bool committed, int expectedPending)
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory },
                new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true }));
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            _stateProvider.InsertCode(Eip8272Constants.RecentRootCode.ToArray(), Eip8272Constants.RecentRootAddress);
            MempoolTransaction frameTx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, withRecentRoot: true);
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            if (committed)
            {
                _stateProvider.Set(RecentRootStore.ReferenceCell(RecentRootTuple.SourceId, RecentRootSlot),
                    RecentRootStore.EntryHash(RecentRootTuple.SourceId, RecentRootSlot, RecentRootTuple.Root).ToUInt256());
            }

            await RaiseCanonicalHeadAndWait(Build.A.Block.WithNumber(1).WithSlotNumber(RecentRootSlot).TestObject);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(expectedPending));
        }

        [Test]
        public void SubmitTx_BlobCarryingRecentRootFrameTransaction_IsRejectedByAPersistentBlobPool()
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage },
                new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true }));
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            MempoolTransaction frameTx = BuildBlobFrameTx(nonce: 0, blobCount: 1, withSidecar: true, withRecentRoot: true);

            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FrameTxRecentRootWithPersistentBlobs));
        }

        // The decoder bounds the frame count off the wire; a locally submitted transaction never meets it,
        // so the transaction validator is the pool's only gate on the count, which includes the proof frame.
        [TestCase(Eip8141Constants.MaxFrames - 2, true, TestName = "SubmitTx_FrameTransactionAtTheMaximumFrameCount_IsAccepted")]
        [TestCase(Eip8141Constants.MaxFrames - 1, false, TestName = "SubmitTx_FrameTransactionBeyondTheMaximumFrameCount_IsRejected")]
        public void SubmitTx_FrameTransactionFrameCount_IsBoundedAtIngress(int trailingFrames, bool expectedAccepted)
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance));
            TxFrame[] trailing = new TxFrame[trailingFrames];
            for (int i = 0; i < trailing.Length; i++)
            {
                trailing[i] = new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, gasLimit: 0, UInt256.Zero, Array.Empty<byte>());
            }

            AcceptTxResult result = _txPool.SubmitTx(SelfVerifyFrameTx(trailing), TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result == AcceptTxResult.Accepted, Is.EqualTo(expectedAccepted), result.ToString());
                // Accepted carries no message, so only the rejection has a reason to name.
                if (!expectedAccepted) Assert.That(result.ToString(), Does.Contain(FrameTxValidation.MissingFrames));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedAccepted ? 1 : 0));
            }
        }

        private static IEnumerable<TestCaseData> MalformedFrameLayoutCases()
        {
            static TxFrame Sender(FrameFlags flags = FrameFlags.None, UInt256 value = default) =>
                new(FrameMode.Sender, flags, TestItem.AddressB, gasLimit: 1_000, value, Array.Empty<byte>());

            yield return new TestCaseData(new[] { Sender(FrameFlags.AtomicBatch) }, FrameTxValidation.AtomicBatchOnLastFrame)
                .SetName("SubmitTx_AtomicBatchFlagOnTheLastFrame_IsRejected");
            yield return new TestCaseData(new[] { Sender(FrameFlags.AtomicBatch), Sender(FrameFlags.ApprovePayment) }, FrameTxValidation.ApprovalScopeInAtomicBatch)
                .SetName("SubmitTx_ApprovalScopeOnABatchedFrame_IsRejected");
            yield return new TestCaseData(
                    new[] { new TxFrame(FrameMode.Default, FrameFlags.None, TestItem.AddressB, gasLimit: 1_000, UInt256.One, Array.Empty<byte>()) },
                    FrameTxValidation.ValueOutsideSenderMode)
                .SetName("SubmitTx_ValueOnANonSenderFrame_IsRejected");
            yield return new TestCaseData(
                    new[] { new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, TestItem.AddressB, gasLimit: 1_000, UInt256.Zero, Array.Empty<byte>()) },
                    FrameTxValidation.ExecutionApprovalWrongTarget)
                .SetName("SubmitTx_ExecutionApprovalNamingAThirdParty_IsRejected");
        }

        // Frame-shape rules reach the pool through the transaction validator, so each must reject at ingress
        // rather than waiting for block production to discover it.
        [TestCaseSource(nameof(MalformedFrameLayoutCases))]
        public void SubmitTx_MalformedFrameLayout_IsRejectedAtIngress(TxFrame[] trailingFrames, string expectedError)
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance));

            AcceptTxResult result = _txPool.SubmitTx(SelfVerifyFrameTx(trailingFrames), TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result == AcceptTxResult.Accepted, Is.False, result.ToString());
                Assert.That(result.ToString(), Does.Contain(expectedError));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
            }
        }

        // A successful simulation does not make an unrecognized prefix eligible for the public pool.
        [TestCase(false, TestName = "SubmitTx_UnrecognizedPrefixWithATrailingSenderFrame_IsRejected")]
        [TestCase(true, TestName = "SubmitTx_UnrecognizedPrefixWithATrailingVerifyFrame_IsRejected")]
        public void SubmitTx_FrameTransactionWithAnUnrecognizedPrefix_IsRejected(bool trailingVerify)
        {
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.PrivateKeyA.Address));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            TxFrame trailing = trailingVerify
                ? new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 1_000, UInt256.Zero, Array.Empty<byte>())
                : new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, gasLimit: 1_000, UInt256.Zero, Array.Empty<byte>());

            AcceptTxResult result = _txPool!.SubmitTx(UnrecognizedPrefixFrameTx(trailing), TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.FrameTxUnrecognizedPrefix));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0));
            }
        }

        /// <summary>A leading VERIFY frame carrying no approval scope, which the prefix grammar does not name.</summary>
        private Transaction UnrecognizedPrefixFrameTx(params TxFrame[] trailingFrames) =>
            SignedFrameTx([FrameTxTestFrames.ExtraVerify(), SelfVerifyPrefixFrame(), .. trailingFrames]);

        private Transaction SelfVerifyFrameTx(params TxFrame[] trailingFrames) =>
            SignedFrameTx([SelfVerifyPrefixFrame(), .. trailingFrames]);

        private static TxFrame SelfVerifyPrefixFrame(ulong executionGasLimit = 60_000) =>
            new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: executionGasLimit, UInt256.Zero, Array.Empty<byte>());

        private Transaction SignedFrameTx(TxFrame[] frames, FrameSignatureDefect defect = FrameSignatureDefect.None)
        {
            Transaction frameTx = new()
            {
                Type = TxType.FrameTx,
                ChainId = _specProvider.ChainId,
                Nonce = 0,
                SenderAddress = TestItem.PrivateKeyA.Address,
                Frames = frames,
                GasLimit = 1_000_000,
                GasPrice = 1.GWei,
                DecodedMaxFeePerGas = 1.GWei,
                MaxFee = (UInt256)1_000_000 * 1.GWei,
            };
            SignFrameTx(frameTx, defect);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            return frameTx;
        }

        /// <summary>The frame-transaction properties a change of head specification can turn from valid to invalid.</summary>
        public enum FrameForkGate { Assert, ExecutionGasCap }

        // Each is admitted under a head that allows it, and the block that included it under the next head would
        // be invalid, so the pool must drop it at the transition. The retained rows hold the same transaction
        // across the same transition with the gate untouched, so the flipped flag is the only variable.
        [TestCase(FrameForkGate.Assert, true, TestName = "assert_frame_is_evicted_when_the_new_head_drops_eip7906")]
        [TestCase(FrameForkGate.Assert, false, TestName = "assert_frame_is_retained_while_eip7906_stays_active")]
        [TestCase(FrameForkGate.ExecutionGasCap, true, TestName = "frame_execution_reservation_is_evicted_when_repriced_over_the_cap")]
        [TestCase(FrameForkGate.ExecutionGasCap, false, TestName = "frame_execution_reservation_is_retained_while_the_price_holds")]
        public async Task Frame_transaction_invalidated_by_the_new_head_is_evicted(FrameForkGate gate, bool revokedAtFork)
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;

            OverridableReleaseSpec preForkSpec = new(Eip8141Prototype.Instance)
            {
                IsEip7906Enabled = gate == FrameForkGate.Assert,
                IsEip2780Enabled = false
            };
            OverridableReleaseSpec postForkSpec = new(Eip8141Prototype.Instance)
            {
                IsEip7906Enabled = preForkSpec.IsEip7906Enabled && !(revokedAtFork && gate == FrameForkGate.Assert),
                IsEip2780Enabled = revokedAtFork && gate == FrameForkGate.ExecutionGasCap
            };
            TestSpecProvider provider = new(preForkSpec)
            {
                NextForkSpec = postForkSpec,
                ForkOnBlockNumber = head.Number + 1
            };

            _txPool = CreatePool(new TxPoolConfig { GasLimit = long.MaxValue, FrameTxMaxVerifyGas = 0 }, provider);
            _headInfo.BlockGasLimit = long.MaxValue;
            Transaction frameTx = ForkGatedFrameTx(gate, preForkSpec, postForkSpec, revokedAtFork);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));

            await AddEmptyBlock();
            AssertRevalidatedForHead();

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(revokedAtFork ? 0 : 1));
        }

        // EIP-7851: the fork's head also disables the sender's ECDSA authority, so its ECDSA-authenticated transaction is
        // dropped; the frame transaction kept in the same bucket must still be revalidated against the new head.
        [Test]
        public async Task Fork_revalidation_reaches_frame_transactions_kept_beside_dropped_ecdsa_ones([Values] bool revokedAtFork)
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            OverridableReleaseSpec preForkSpec = new(Eip8141Prototype.Instance) { IsEip7906Enabled = true, IsEip2780Enabled = false, IsEip7851Enabled = true };
            OverridableReleaseSpec postForkSpec = new(Eip8141Prototype.Instance) { IsEip7906Enabled = !revokedAtFork, IsEip2780Enabled = false, IsEip7851Enabled = true };
            TestSpecProvider provider = new(preForkSpec) { NextForkSpec = postForkSpec, ForkOnBlockNumber = head.Number + 1 };
            _txPool = CreatePool(new TxPoolConfig { GasLimit = long.MaxValue, FrameTxMaxVerifyGas = 0 }, provider);
            _headInfo.BlockGasLimit = long.MaxValue;
            Transaction frameTx = ForkGatedFrameTx(FrameForkGate.Assert, preForkSpec, postForkSpec, revokedAtFork);
            Transaction ecdsaTx = Build.A.Transaction
                .WithNonce(1)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(100_000)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(ecdsaTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045

            _stateProvider.InsertCode(TestItem.PrivateKeyA.Address, Eip7851Constants.CreateEcdsaDisabledDelegation(TestItem.AddressB), preForkSpec);
            await AddEmptyBlock();
            AssertRevalidatedForHead();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(ecdsaTx.Hash!, out _), Is.False, "ECDSA-authenticated transaction");
                Assert.That(_txPool.TryGetPendingTransaction(frameTx.Hash!, out _), Is.EqualTo(!revokedAtFork), "frame transaction");
            }
        }

        private Transaction ForkGatedFrameTx(FrameForkGate gate, IReleaseSpec preForkSpec, IReleaseSpec postForkSpec, bool revokedAtFork)
        {
            switch (gate)
            {
                case FrameForkGate.Assert:
                    return SelfVerifyFrameTx(
                        new TxFrame(FrameMode.Assert, FrameFlags.None, TestItem.AddressB, gasLimit: 1_000, UInt256.Zero, Array.Empty<byte>()));
                default:
                    // Reserving half the EIP-2780 transfer charge below the cap, so pricing the transfer at the
                    // next head is the whole difference. The half also absorbs the few tokens by which a fresh
                    // signature's own byte pattern moves the reservation.
                    Transaction probe = ValueTransferFrameTx(executionGasLimit: 0);
                    Assert.That(FrameTxValidation.TryCalculateBlockGasReservations(probe, preForkSpec, out ulong baseline, out _), Is.True);

                    Transaction nearCap = ValueTransferFrameTx(
                        Eip7825Constants.DefaultTxGasLimitCap - baseline - GasCostOf.TxValueCostEip2780 / 2);
                    // Pins the arithmetic here rather than through the pool sweep it feeds.
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(FrameTxHeadFieldsTxValidator.Instance.IsWellFormed(nearCap, preForkSpec).AsBool(), Is.True);
                        Assert.That(FrameTxHeadFieldsTxValidator.Instance.IsWellFormed(nearCap, postForkSpec).AsBool(), Is.EqualTo(!revokedAtFork));
                    }

                    return nearCap;
            }
        }

        private Transaction ValueTransferFrameTx(ulong executionGasLimit) =>
            SignedFrameTx([
                SelfVerifyPrefixFrame(),
                new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, executionGasLimit, UInt256.One, Array.Empty<byte>())
            ]);

        [TestCase(100_000UL, 0UL, 0, true)]
        [TestCase(121_000UL, 0UL, 0, false)]
        [TestCase(10_000UL, 0UL, 4000, false)]
        [TestCase(70_000UL, 70_000UL, 0, true)]
        public void SubmitTx_FrameTransaction_IsGatedOnBlockDimensions(
            ulong executionGasLimit,
            ulong stateGasLimit,
            int frameDataLength,
            bool expectedAccepted)
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            _headInfo.BlockGasLimit = 130_000;

            byte[] frameData = new byte[frameDataLength];
            Array.Fill(frameData, (byte)1);
            Transaction frameTx = new()
            {
                Type = TxType.FrameTx,
                ChainId = _specProvider.ChainId,
                Nonce = 0,
                SenderAddress = TestItem.PrivateKeyA.Address,
                Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, executionGasLimit, stateGasLimit, UInt256.Zero, frameData)],
                GasLimit = executionGasLimit + stateGasLimit,
                GasPrice = 1.GWei,
                DecodedMaxFeePerGas = 1.GWei,
                MaxFee = (UInt256)(executionGasLimit + stateGasLimit) * 1.GWei,
            };
            frameTx.Hash = frameTx.CalculateHash();
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);

            Assert.That(result, expectedAccepted
                ? Is.EqualTo(AcceptTxResult.Accepted)
                : Is.EqualTo(AcceptTxResult.GasLimitExceeded));
        }

        // The expiry frame's only admitted slot is directly behind the proof frames; ahead of one it breaks the rule
        // that proof frames lead the frame list, so the transaction is malformed rather than merely misplaced.
        [TestCase(false, TestName = "Frame_transaction_with_its_expiry_frame_behind_the_proof_frame_is_accepted")]
        [TestCase(true, TestName = "Frame_transaction_with_its_expiry_frame_ahead_of_the_proof_frame_is_rejected")]
        public void Frame_transaction_expiry_frame_is_placed_behind_the_proof_frames(bool ahead)
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            Transaction tx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: ulong.MaxValue);
            TxFrame expiry = tx.Frames![0];
            TxFrame proof = FrameTxTestFrames.Secp256k1Proof(TestItem.PrivateKeyA.Address);
            byte proofIndex = ahead ? (byte)1 : (byte)0;
            tx.Frames = ahead
                ? [expiry, proof, FrameTxTestFrames.SelfVerify(30_000)]
                : [proof, expiry, FrameTxTestFrames.SelfVerify(30_000)];
            FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA, proofIndex);
            tx.Hash = tx.CalculateHash();

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(ahead ? AcceptTxResult.Invalid : AcceptTxResult.Accepted), result.ToString());
                if (ahead) Assert.That(result.ToString(), Does.Contain(FrameTxValidation.ProofFrameNotLeading));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(ahead ? 0 : 1));
            }
        }

        // EIP-8141: expired frame txs must be evicted on the new head; deadline == timestamp is still valid
        // (the predeploy reverts only on strictly greater-than).
        [TestCase(FixtureHeadTimestamp + 1_000UL, FixtureHeadTimestamp + 1_500UL, 0, TestName = "deadline in the past is dropped")]
        [TestCase(FixtureHeadTimestamp + 2_000UL, FixtureHeadTimestamp + 1_500UL, 1, TestName = "deadline in the future is retained")]
        [TestCase(FixtureHeadTimestamp + 1_500UL, FixtureHeadTimestamp + 1_500UL, 1, TestName = "deadline equal to head timestamp is retained")]
        public async Task Expired_frame_transaction_is_dropped_on_new_head(ulong deadline, ulong headTimestamp, int expectedPending)
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted), "the frame transaction must first enter the pool");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(headTimestamp).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedPending),
                "expired frame transactions must be evicted on the new head, unexpired ones retained");
        }

        // The on-head expiry sweep is a removal path like any other: a reservation outliving the transaction
        // locks the payer out of the pool until restart.
        [Test]
        public async Task Expired_frame_transaction_releases_its_payer_exposure_on_eviction()
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 300_000 }, new TestSpecProvider(Eip8141Prototype.Instance));

            MempoolTransaction SignedFrameTx(ulong deadline)
            {
                Transaction tx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline);
                SignFrameTx(tx);
                return tx;
            }

            await AssertExpiredFrameTxReleasesItsPayerExposure(SignedFrameTx, TxHandlingOptions.PersistentBroadcast);
        }

        // A head under the deadline first, so the DEBUG bookkeeping check meets a live reservation rather than an
        // empty ledger; then one past it, and a resubmission only a leaked reservation would reject.
        private async Task AssertExpiredFrameTxReleasesItsPayerExposure(Func<ulong, MempoolTransaction> signedFrameTx, TxHandlingOptions options)
        {
            MempoolTransaction first = signedFrameTx(FixtureHeadTimestamp + 1_000);
            int Pending() => first.CarriesBlobs ? _txPool.GetPendingBlobTransactionsCount() : _txPool.GetPendingTransactionsCount();

            // Balance for exactly one such transaction, so a reservation outliving the first rejects the second.
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, first.MaxFee);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(first, options), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(first.PayerAddress, Is.EqualTo(TestItem.PrivateKeyA.Address), "no reservation is taken unless the payer resolves");

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(FixtureHeadTimestamp + 500).TestObject);
            Assert.That(Pending(), Is.EqualTo(1), "a deadline ahead of the head must not be swept");

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(2).WithTimestamp(FixtureHeadTimestamp + 1_500).TestObject);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(Pending(), Is.EqualTo(0), "the expired frame transaction must be evicted");
#pragma warning restore NUnit2045

            // Same payer and same cost, told apart only by its deadline: only a leaked reservation rejects it.
            Assert.That(_txPool.SubmitTx(signedFrameTx(FixtureHeadTimestamp + 2_000), options), Is.EqualTo(AcceptTxResult.Accepted));
        }

        // No expiry frame means no deadline, so the expiry pass (and the count guard that gates it) must never
        // evict it, whatever the head timestamp.
        [Test]
        public async Task Frame_transaction_without_expiry_frame_survives_new_head()
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted), "the frame transaction must first enter the pool");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(ulong.MaxValue).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1),
                "a frame transaction without an expiry frame has no deadline and must never be evicted by the expiry pass");
        }

        // Fast path: a non-frame tx is never counted or evicted by the expiry pass, even with the fork active
        // and an extreme head timestamp.
        [Test]
        public async Task Regular_transaction_survives_expiry_pass_when_fork_active()
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(ulong.MaxValue).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1),
                "the expiry pass must only ever touch frame transactions carrying a deadline");
        }

        // Replacing A with B fires Removed(A) and Inserted(B) in one InsertCore call; if those netted
        // _expiringFrameTxCount to zero the expiry pass would be skipped and B would outlive its deadline.
        [Test]
        public async Task Replaced_expiring_frame_transaction_is_still_evicted_on_new_head()
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            Transaction a = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: FixtureHeadTimestamp + 1_000);
            Assert.That(_txPool.SubmitTx(a, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted),
                "the original expiring frame transaction must first enter the pool");

            // Same sender + nonce + deadline, both fees bumped well past the 10% replacement threshold.
            Transaction b = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: FixtureHeadTimestamp + 1_000, maxPriorityFeePerGas: 2.GWei, maxFeePerGas: 2.GWei);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(b, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted),
                "the fee-bumped replacement must be accepted");
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "the replacement must displace the original");

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(FixtureHeadTimestamp + 1_500).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0),
                "the replacement inherits the deadline and must still be evicted by the expiry pass");
        }

        // EIP-8141: a deadline already behind the head is rejected at submit, mirroring the on-head eviction
        // predicate; deadline == head timestamp is the boundary the expiry verifier still accepts (strict >).
        [TestCase(1_000UL, 1_500UL, false, TestName = "already-expired frame tx is rejected at ingress")]
        [TestCase(2_000UL, 1_500UL, true, TestName = "not-yet-expired frame tx is accepted at ingress")]
        [TestCase(1_500UL, 1_500UL, true, TestName = "boundary deadline equal to head timestamp is accepted at ingress")]
        public async Task Expired_frame_transaction_is_rejected_at_ingress(ulong deadline, ulong headTimestamp, bool expectedAccepted)
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            ITxPoolPeer peer = Substitute.For<ITxPoolPeer>();
            peer.Id.Returns(TestItem.PublicKeyA);
            _txPool.AddPeer(peer);

            // Advance the head so the ingress filter has a current timestamp to compare the deadline against.
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(headTimestamp).TestObject);

            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline);
            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(expectedAccepted ? AcceptTxResult.Accepted : AcceptTxResult.FrameTxExpired));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedAccepted ? 1 : 0),
                    "an already-expired frame transaction must not enter the pool");
            }

            if (expectedAccepted)
            {
                peer.Received().SendNewTransaction(frameTx);
            }
            else
            {
                peer.DidNotReceive().SendNewTransaction(frameTx);
            }
        }

        // A node that is syncing or idle sees no BlockAddedToMain for as long as that lasts, so the ingress
        // filter has to read the head the pool was built on rather than wait to be told about the next one.
        [Test]
        public void Expired_frame_transaction_is_rejected_before_the_first_head_change()
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: FixtureHeadTimestamp - 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.FrameTxExpired));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
            }
        }

        [Test]
        public async Task Full_pool_ranks_a_frame_tx_by_max_fee_over_max_gas([Values] bool afterNewHead, [Values] bool keyed)
        {
            const ulong baseFee = 7;
            _blockTree.Head = Build.A.Block.WithNumber(_blockTree.Head!.Number).WithBaseFeePerGas(baseFee).TestObject;
            ISpecProvider specProvider = KeyedNonceSpecProvider();
            _txPool = CreatePool(new TxPoolConfig { Size = 1 }, specProvider);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);

            // The per-gas view over the frame gas alone outranks the honest transaction, while max_fee is one wei
            // short of max_gas * base_fee, so the transaction can never be included at this base fee.
            Transaction budgetShort = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null, maxPriorityFeePerGas: 100, maxFeePerGas: 100,
                nonceKeys: keyed ? [UInt256.One] : null);
            budgetShort.FrameCalldataStats = FrameTxNonceCalldata.Measure(budgetShort);
            FrameTxValidation.TryCalculateGasBudget(budgetShort, specProvider.GenesisSpec, out _, out _, out ulong maxGas);
            budgetShort.MaxFee = (UInt256)maxGas * baseFee - 1;
            budgetShort.Hash = budgetShort.CalculateHash();

            Assert.That(_txPool.SubmitTx(budgetShort, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            if (afterNewHead)
            {
                Block head = Build.A.Block.WithNumber(_blockTree.Head!.Number + 1).WithBaseFeePerGas(baseFee).TestObject;
                await RaiseBlockAddedToMainAndWaitForNewHead(head);
                Assert.That(() => _txPool.IsRevalidatedFor(head.Header), Is.True.After(Timeout, 10));
            }

            Transaction honest = Build.A.Transaction.WithType(TxType.EIP1559)
                .WithMaxFeePerGas(baseFee + 1).WithMaxPriorityFeePerGas(1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_headInfo.CurrentBaseFee, Is.EqualTo((UInt256)baseFee), "the budget is priced at this base fee, or this pins nothing");
                Assert.That(budgetShort.CanPayBaseFee(baseFee), Is.True, "the per-gas view must clear the base fee, or this pins nothing");
                Assert.That(Pooled(budgetShort)!.GasBottleneck, Is.LessThan((UInt256)baseFee), "a max_fee short of required_max_fee ranks below the base fee");
                Assert.That(_txPool.SubmitTx(honest, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.TryGetPendingTransaction(budgetShort.Hash!, out _), Is.False, "the never-includable frame transaction is evicted first");
            }
        }

        // The fee filter and the insert both price a frame tx by max_fee over max_gas. A local transaction skips the filter,
        // so only the insert keeps it from evicting an includable one.
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Frame_tx_short_of_max_gas_is_refused_without_evicting_an_includable_tx(bool poolFull, bool local)
        {
            const ulong baseFee = 7;
            _blockTree.Head = Build.A.Block.WithNumber(_blockTree.Head!.Number).WithBaseFeePerGas(baseFee).TestObject;
            ISpecProvider specProvider = KeyedNonceSpecProvider();
            _txPool = CreatePool(new TxPoolConfig { Size = 1 }, specProvider);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);

            Transaction honest = Build.A.Transaction.WithType(TxType.EIP1559)
                .WithMaxFeePerGas(baseFee + 1).WithMaxPriorityFeePerGas(1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
            if (poolFull)
            {
                Assert.That(_txPool.SubmitTx(honest, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            // With room in the pool only a zero price is refused, so there max_fee is one wei short of max_gas.
            Transaction budgetShort = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null, maxPriorityFeePerGas: 100, maxFeePerGas: 100);
            budgetShort.FrameCalldataStats = FrameTxNonceCalldata.Measure(budgetShort);
            FrameTxValidation.TryCalculateGasBudget(budgetShort, specProvider.GenesisSpec, out _, out _, out ulong maxGas);
            budgetShort.MaxFee = (UInt256)maxGas * (poolFull ? baseFee : 1) - 1;
            budgetShort.Hash = budgetShort.CalculateHash();

            AcceptTxResult result = _txPool.SubmitTx(budgetShort, local ? TxHandlingOptions.PersistentBroadcast : TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(budgetShort.CanPayBaseFee(baseFee), Is.True, "the per-gas view must clear the base fee, or this pins nothing");
                if (!local)
                {
                    Assert.That(result, Is.EqualTo(AcceptTxResult.FeeTooLow));
                    Assert.That(_txPool.TryGetPendingTransaction(budgetShort.Hash!, out _), Is.False);
                }

                Assert.That(_txPool.TryGetPendingTransaction(honest.Hash!, out _), Is.EqualTo(poolFull), "the includable transaction stays");
            }
        }

        [Test]
        public async Task Shedding_reads_the_pressure_left_after_the_head_s_own_bucket_cleanup()
        {
            // The slot UpdateBuckets is about to free is not pressure, so nothing should be shed for it.
            _txPool = CreatePool(new TxPoolConfig { Size = 2 }, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(1_000).TestObject);
            Transaction nearlyExpired = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: 1_005);
            // No deadline, so it is never itself a shed candidate: it is only here to fill the pool.
            Transaction staleNonce = BuildFrameTx(nonce: 0, TestItem.PrivateKeyB.Address, deadline: null);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(nearlyExpired, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(staleNonce, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2), "the pool must be full, or nothing would be shed either way");

            // The new head consumes B's nonce, so UpdateBuckets drops that transaction and the pool is
            // no longer full by the time shedding runs.
            _stateProvider.IncrementNonce(TestItem.PrivateKeyB.Address);
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(2).WithTimestamp(1_000).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(nearlyExpired.Hash!, out _), Is.True,
                    "nothing needed the slot, so the near-expiry frame transaction keeps it");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "the stale-nonce transaction still leaves");
            }
        }

        [Test]
        public async Task Shedding_breaks_an_equal_deadline_on_the_lower_priority_fee()
        {
            // The spec's second key: among equal deadlines the lowest effective priority fee yields first.
            _txPool = CreatePool(new TxPoolConfig { Size = 2 }, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(1_000).TestObject);
            _txPool.SubmitTx(BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: 1_005,
                maxPriorityFeePerGas: 1.GWei, maxFeePerGas: 1.GWei), TxHandlingOptions.None);
            Transaction richer = BuildFrameTx(nonce: 0, TestItem.PrivateKeyB.Address, deadline: 1_005,
                maxPriorityFeePerGas: 5.GWei, maxFeePerGas: 5.GWei);
            _txPool.SubmitTx(richer, TxHandlingOptions.None);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(2).WithTimestamp(1_000).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.TryGetPendingTransaction(richer.Hash!, out _), Is.True, "the higher priority fee keeps its slot");
            }
        }

        [Test]
        public async Task Shedding_takes_the_nearest_deadline_first_and_stops_at_the_freed_slot()
        {
            // Only as many as the pressure needs, in the spec's order: the later deadline keeps its place.
            _txPool = CreatePool(new TxPoolConfig { Size = 2 }, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(1_000).TestObject);
            _txPool.SubmitTx(BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: 1_005), TxHandlingOptions.None);
            Transaction later = BuildFrameTx(nonce: 0, TestItem.PrivateKeyB.Address, deadline: 1_015);
            _txPool.SubmitTx(later, TxHandlingOptions.None);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(2).WithTimestamp(1_000).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(_txPool.TryGetPendingTransaction(later.Hash!, out _), Is.True, "the later deadline keeps its slot");
            }
        }

        [TestCase(1, true, TestName = "a full pool sheds the frame tx closest to expiry")]
        [TestCase(4, false, TestName = "a pool with room keeps it")]
        public async Task Nearly_expired_frame_transaction_is_shed_only_under_capacity_pressure(int poolSize, bool shed)
        {
            // The spec's second eviction tier: a frame tx with almost no life left yields its slot first.
            _txPool = CreatePool(new TxPoolConfig { Size = poolSize }, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(1_000).TestObject);
            Assert.That(_txPool.SubmitTx(BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: 1_010), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted));

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(2).WithTimestamp(1_000).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(shed ? 0 : 1));
        }

        [Test]
        public async Task Shedding_leaves_the_transaction_resubmittable()
        {
            // Capacity pressure decided the shed, not expiry, so the transaction is still includable.
            _txPool = CreatePool(new TxPoolConfig { Size = 1 }, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTimestamp(1_000).TestObject);
            _txPool.SubmitTx(BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: 1_010), TxHandlingOptions.None);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(2).WithTimestamp(1_000).TestObject);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0), "the transaction must have been shed");
#pragma warning restore NUnit2045

            Assert.That(_txPool.SubmitTx(BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: 1_010), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted));
        }

        [Test]
        public void Frame_transaction_from_a_contract_sender_is_not_rejected_by_eip3607()
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            // A smart-account sender is the normal case for a frame transaction: its code runs in the
            // validation prefix and authorises the transaction there.
            _stateProvider.InsertCode(TestItem.AddressA, "A"u8.ToArray(), Eip8141Prototype.Instance);

            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.AddressA, deadline: null);
            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);

            // A legacy transaction from the same sender under the same spec pins that the exemption is
            // by transaction type, not a disabled filter.
            Transaction legacyTx = Build.A.Transaction
                .WithGasLimit(TxGasLimit)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            AcceptTxResult legacyResult = _txPool.SubmitTx(legacyTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(legacyResult, Is.EqualTo(AcceptTxResult.SenderIsContract));
            }
        }

        [Test]
        public void SubmitTx_rejects_a_malformed_proof_claim_with_a_supplied_hash()
        {
            _txPool = CreatePool(new TxPoolConfig(), new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction tx = SelfVerifyFrameTx();
            tx.Frames = [FrameTxTestFrames.Secp256k1Proof(Address.Zero), SelfVerifyPrefixFrame()];

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Invalid));
        }

        [Test]
        public void SubmitTx_rejects_fees_of_2_to_the_128_before_hashing()
        {
            _txPool = CreatePool(new TxPoolConfig(), new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction tx = SelfVerifyFrameTx();
            tx.MaxFee = UInt256.One << 128;

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Invalid));
        }

        [Test]
        public void SubmitTx_rejects_a_malformed_blob_versioned_hash_before_hashing([Values] bool missing)
        {
            _txPool = CreatePool(new TxPoolConfig(), new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction tx = SelfVerifyFrameTx();
            tx.BlobVersionedHashes = [missing ? null : new byte[41]];

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Invalid));
        }

        [Test]
        public void SubmitTx_rejects_a_missing_sender_before_hashing()
        {
            _txPool = CreatePool(new TxPoolConfig(), new TestSpecProvider(Eip8141Prototype.Instance));
            Transaction tx = SelfVerifyFrameTx();
            tx.SenderAddress = null;

            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Invalid));
        }

        // A claim a protocol verifier refutes is invalid for every future chain state, so pooling one and
        // gossiping it costs peers work they must repeat and can only end in a peer-side rejection.
        [TestCase(FrameSignatureDefect.None, true)]
        [TestCase(FrameSignatureDefect.HighS, false)]
        [TestCase(FrameSignatureDefect.LegacyRecoveryId, false)]
        [TestCase(FrameSignatureDefect.ForeignSigner, false)]
        [TestCase(FrameSignatureDefect.TamperedProof, false)]
        [TestCase(FrameSignatureDefect.FrameEditedAfterSigning, false)]
        public void Frame_transaction_signatures_are_verified_at_ingress(FrameSignatureDefect defect, bool expectedAccepted)
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null);
            SignFrameTx(frameTx, defect);

            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result == AcceptTxResult.Accepted, Is.EqualTo(expectedAccepted), result.ToString());
                if (!expectedAccepted) Assert.That(result.ToString(), Does.Contain(FrameTxValidation.ProofClaimDoesNotHold));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedAccepted ? 1 : 0));
            }
        }

        [Test]
        public void Frame_transaction_with_a_lean_sphincs_proof_frame_is_verified_at_ingress([Values] bool valid)
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null);
            frameTx.Frames = [FrameTxTestFrames.LeanSphincsDigestProof(fill: 1, valid), .. frameTx.Frames!];
            SignFrameTx(frameTx);

            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result == AcceptTxResult.Accepted, Is.EqualTo(valid), result.ToString());
                if (!valid) Assert.That(result.ToString(), Does.Contain(FrameTxValidation.ProofClaimDoesNotHold));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(valid ? 1 : 0));
            }
        }

        public enum FrameSignatureDefect { None, HighS, LegacyRecoveryId, ForeignSigner, TamperedProof, FrameEditedAfterSigning }

        /// <summary>Leads <paramref name="tx"/> with a secp256k1 proof frame by its sender, the claim the sender's default code
        /// approves on, and signs it with <paramref name="defect"/> applied.</summary>
        private static void SignFrameTx(Transaction tx, FrameSignatureDefect defect = FrameSignatureDefect.None)
        {
            tx.Frames = [FrameTxTestFrames.Secp256k1Proof(tx.SenderAddress!), .. tx.Frames!];
            FrameTxTestFrames.SignSecp256k1(tx, defect == FrameSignatureDefect.ForeignSigner ? TestItem.PrivateKeyB : TestItem.PrivateKeyA);
            TxFrame proof = tx.Frames[0];
            byte[] bytes = proof.Proof.ToArray();
            switch (defect)
            {
                case FrameSignatureDefect.HighS:
                    bytes[0] ^= 1;
                    UInt256 s = new(bytes.AsSpan(33, 32), isBigEndian: true);
                    (SecP256k1Curve.N - s).ToBigEndian(bytes.AsSpan(33, 32));
                    break;
                case FrameSignatureDefect.LegacyRecoveryId:
                    bytes[0] += 27;
                    break;
                case FrameSignatureDefect.TamperedProof:
                    bytes[^1] ^= 1;
                    break;
                // The signature hash covers the frame list, so a payload edited after signing no longer matches its proof.
                case FrameSignatureDefect.FrameEditedAfterSigning:
                    TxFrame last = tx.Frames[^1];
                    tx.Frames[^1] = new TxFrame(last.Mode, last.Flags, last.Target, last.ExecutionGasLimit + 1, last.StateGasLimit, last.Value, last.Data);
                    break;
            }

            tx.Frames[0] = new TxFrame(proof.Mode, proof.Flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value,
                FrameTxTestFrames.ProofData(proof.GetProofKey(), proof.GetProofMsg(), bytes));
            tx.Hash = tx.CalculateHash();
        }

        // MAX_VERIFY_GAS is a public-mempool DoS bound, not a validity rule: a prefix over the ceiling is
        // still consensus-valid, so the pool must refuse it at ingress rather than the validator.
        [TestCase(100_000UL, false, true, TestName = "prefix exactly at MAX_VERIFY_GAS is accepted")]
        [TestCase(100_001UL, false, false, TestName = "prefix one gas over MAX_VERIFY_GAS is rejected")]
        [TestCase(100_000UL, true, false, TestName = "a proof frame's limit pushes the prefix over the ceiling")]
        [TestCase(100_000UL - FrameTxTestFrames.Secp256k1ProofGas, true, true, TestName = "prefix plus a proof frame's limit exactly at the ceiling is accepted")]
        public void Frame_transaction_prefix_is_bounded_by_max_verify_gas(ulong verifyGasLimit, bool withSignature, bool expectedAccepted)
        {
            _txPool = CreatePool(new TxPoolConfig(), new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            ITxPoolPeer peer = Substitute.For<ITxPoolPeer>();
            peer.Id.Returns(TestItem.PublicKeyA);
            _txPool.AddPeer(peer);

            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null, verifyGasLimit: verifyGasLimit);
            if (withSignature)
            {
                // The proof frame's limit decides the outcome on its own at the ceiling. It must actually verify:
                // the pool rejects a refuted claim regardless of the budget.
                SignFrameTx(frameTx);
            }

            AcceptTxResult result = _txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(expectedAccepted ? AcceptTxResult.Accepted : AcceptTxResult.FrameTxVerifyGasTooHigh));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedAccepted ? 1 : 0));
            }

            // Propagation is what the bound exists to stop, so the non-broadcast half is asserted too.
            if (expectedAccepted)
            {
                peer.Received().SendNewTransaction(frameTx);
            }
            else
            {
                peer.DidNotReceive().SendNewTransaction(frameTx);
            }
        }

        [Test]
        public void Frame_transaction_verify_gas_limit_of_zero_lifts_the_bound()
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null, verifyGasLimit: 15_000_000);

            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
        }

        [Test]
        public void Frame_transaction_execution_gas_is_outside_the_verify_budget()
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 100_000 }, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            // The validation prefix ends at the frame that approves payment; the execution frame after it
            // is paid for out of the transaction's own gas and must not count against the budget.
            Transaction frameTx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null, verifyGasLimit: 100_000);
            frameTx.Frames =
            [
                frameTx.Frames![0],
                new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, gasLimit: 5_000_000, UInt256.Zero, default),
            ];
            frameTx.Hash = frameTx.CalculateHash();

            Assert.That(_txPool.SubmitTx(frameTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
        }

        /// <summary>Block production takes the ready-filtered bucket snapshot, so a sender's EIP-8250 keyed
        /// transactions must all appear there; filtering on the account nonce drops the whole bucket.</summary>
        [Test]
        public void Keyed_transactions_of_one_sender_are_all_ready_for_block_production()
        {
            _txPool = CreatePool(null, new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8250Enabled = true }));
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, UInt256.MaxValue);
            _stateProvider.CreateAccount(sender, UInt256.MaxValue, AccountNonceUnrelatedToKeyedSequences);

            Transaction[] keyed =
            [
                BuildFrameTx(nonce: 0, sender, deadline: null, nonceKeys: [1]),
                BuildFrameTx(nonce: 0, sender, deadline: null, nonceKeys: [2]),
            ];

            foreach (Transaction tx in keyed)
            {
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            IDictionary<AddressAsKey, MempoolTransaction[]> ready = _txPool.GetPendingTransactionsBySender(filterToReadyTx: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ready.TryGetValue(sender, out MempoolTransaction[]? readyForSender), Is.True,
                    "a bucket whose lowest entry is keyed must not be filtered out wholesale");
                Assert.That(readyForSender, Has.Length.EqualTo(keyed.Length));
            }
        }

        /// <summary>
        /// Keyed sequences start at 0 per key while account nonces grow, so the bucket's nonce ordering puts a keyed
        /// frame transaction ahead of the sender's ordinary ones. The whole bucket is then admitted on that entry's
        /// keyed currency, which is why a consumer cannot read the first survivor as the next account nonce.
        /// </summary>
        [Test]
        public void Keyed_frame_tx_heads_the_bucket_ahead_of_an_ordinary_tx_at_the_account_nonce()
        {
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, UInt256.MaxValue);
            _stateProvider.CreateAccount(sender, UInt256.MaxValue, AccountNonceAheadOfKeyedSequences);

            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: 1.GWei);
            Transaction atAccountNonce = Build.A.Transaction
                .WithNonce(AccountNonceAheadOfKeyedSequences)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithGasLimit(21_000)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(atAccountNonce, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            IDictionary<AddressAsKey, MempoolTransaction[]> ready = _txPool.GetPendingTransactionsBySender(filterToReadyTx: true);

            Assert.That(ready.TryGetValue(sender, out MempoolTransaction[]? readyForSender), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(readyForSender![0].Hash, Is.EqualTo(keyed.Hash), "the keyed sequence number sorts ahead of the account nonce");
                Assert.That(readyForSender[1].Hash, Is.EqualTo(atAccountNonce.Hash));
            }
        }

        public enum SpentEntry { AccountNonce, KeyedNonce, AccountNonceBehindKeyed }

        /// <remarks>Without <paramref name="headUpdateStarted"/> the block tree has moved to the new head, but the pool
        /// has not started to process it yet, so its membership still holds the included transaction.</remarks>
        [Test]
        public async Task Production_read_after_a_new_head_uses_the_pre_head_snapshot_without_spent_entries(
            [Values] SpentEntry spentEntry, [Values] bool headUpdateStarted)
        {
            ISpecProvider spec = KeyedNonceSpecProvider();
            Address sender = TestItem.AddressA;
            Address otherSender = TestItem.AddressB;
            Block previous = _blockTree.Head!;
            bool keyed = spentEntry == SpentEntry.KeyedNonce;
            bool behindKeyed = spentEntry == SpentEntry.AccountNonceBehindKeyed;
            // A keyed sequence starts at 0, so account nonces from 1 put the spent entry behind a usable keyed one.
            ulong firstNonce = behindKeyed ? 1UL : 0UL;
            Transaction included = keyed
                ? BuildKeyedFrameTx(sender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: 1.GWei)
                : Build.A.Transaction.WithNonce(firstNonce).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction[] keyedAhead = behindKeyed
                ? [BuildKeyedFrameTx(sender, nonceKey: 2, seq: 0, value: UInt256.Zero, maxFee: 1.GWei)]
                : [];
            Transaction successor = Build.A.Transaction.WithNonce(firstNonce + 1).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction other = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
            Block head = Build.A.Block.WithParent(previous).WithGasLimit(FixtureHeadGasLimit).WithTransactions(included).TestObject;
            BlockHeader target = Build.A.BlockHeader.WithParent(head.Header).TestObject;
            BlockHeader otherTarget = Build.A.BlockHeader.WithParent(previous.Header).TestObject;
            TxPoolTxSource? source = null;
            Transaction[]? selected = null;
            Transaction[]? differentParent = null;
            Exception? unfilteredRead = null;
            bool armed = false;
            IStateReader state = Substitute.For<IStateReader>();
            state.TryGetAccount(Arg.Any<BlockHeader>(), Arg.Any<Address>(), out Arg.Any<AccountStruct>()).Returns(call =>
            {
                BlockHeader block = call.Arg<BlockHeader>();
                Address address = call.Arg<Address>();
                if (armed && address == otherSender)
                {
                    armed = false;
                    // Reading on the updater thread makes any attempt to re-enter the standard pool lock fail immediately.
                    ReadForProduction();
                }
                ulong nonce = address != sender ? 0UL : firstNonce + (keyed || block == head.Header ? 1UL : 0UL);
                call[2] = new AccountStruct(nonce, UInt256.MaxValue);
                return true;
            });
            StorageCell slot = KeyedNonceManager.StorageSlot(sender, UInt256.One);
            state.When(reader => reader.GetStorage(head.Header, slot.Address, slot.Index, out Arg.Any<UInt256>()))
                .Do(call => call[3] = UInt256.One);
            _txPool = CreatePool(specProvider: spec, chainHeadInfoProvider: new ChainHeadInfoProvider(
                new ChainHeadSpecProvider(spec, _blockTree), _blockTree, state, blockProcessingTracker: _blockProcessing));
            ITxFilterPipeline filters = Substitute.For<ITxFilterPipeline>();
            filters.Execute(Arg.Any<Transaction>(), Arg.Any<TxFilterContext>()).Returns(call => call.Arg<Transaction>() != included);
            source = new TxPoolTxSource(_txPool, spec, new TransactionComparerProvider(spec, _blockTree), _logManager,
                filters, new BlocksConfig(), new SpecChangeTxValidator(_specProvider.ChainId));

            foreach (Transaction tx in new[] { included, successor, other }.Concat(keyedAhead))
            {
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            Assert.That(_txPool.GetPendingForProduction(otherTarget, true, UInt256.Zero).Transactions, Has.Count.EqualTo(2));
            if (headUpdateStarted)
            {
                armed = true;
            }
            else
            {
                SetCanonicalHead(head);
                ReadForProduction();
            }
            await RaiseCanonicalHeadAndWait(head);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(selected, Is.EquivalentTo(keyedAhead.Concat([successor, other])));
                Assert.That(differentParent, Is.EqualTo(keyedAhead.Concat([included, successor])));
                Assert.That(unfilteredRead, headUpdateStarted ? Is.TypeOf<InvalidOperationException>() : Is.Null);
                Assert.That(source.GetTransactions(head.Header, target, target.GasLimit, filterSource: false).Select(static tx => tx.Transaction),
                    Is.EquivalentTo(keyedAhead.Concat([successor, other])));
            }

            void ReadForProduction()
            {
                selected = source!.GetTransactions(head.Header, target, target.GasLimit, filterSource: true).Select(static tx => tx.Transaction).ToArray();
                differentParent = _txPool!.GetPendingForProduction(otherTarget, true, UInt256.Zero).Transactions[sender].Select(static tx => tx.Transaction).ToArray();
                try { _txPool.GetPendingForProduction(target, false, UInt256.Zero); }
                catch (InvalidOperationException e) { unfilteredRead = e; }
            }
        }

        [Test]
        public void Production_reads_reuse_parent_nonces_until_the_parent_changes()
        {
            Block parent = _blockTree.Head!;
            Block nextParent = Build.A.Block.WithParent(parent).WithGasLimit(FixtureHeadGasLimit).TestObject;
            ConcurrentDictionary<(BlockHeader, Address), int> nonceReads = [];
            IStateReader state = Substitute.For<IStateReader>();
            state.TryGetAccount(Arg.Any<BlockHeader>(), Arg.Any<Address>(), out Arg.Any<AccountStruct>()).Returns(call =>
            {
                nonceReads.AddOrUpdate((call.Arg<BlockHeader>(), call.Arg<Address>()), 1, static (_, reads) => reads + 1);
                call[2] = new AccountStruct(0, UInt256.MaxValue);
                return true;
            });
            // A pool of one transaction caps the parent's nonce cache at one sender.
            _txPool = CreatePool(new TxPoolConfig { Size = 1 }, chainHeadInfoProvider: new ChainHeadInfoProvider(
                new ChainHeadSpecProvider(_specProvider, _blockTree), _blockTree, state, blockProcessingTracker: _blockProcessing));
            Transaction txA = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Assert.That(_txPool.SubmitTx(txA, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            nonceReads.Clear();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ReadsForProductionOn(parent, TestItem.AddressA), Is.EqualTo(1));
                Assert.That(ReadsForProductionOn(parent, TestItem.AddressA), Is.EqualTo(1), "same parent reuses its nonces");
                SetCanonicalHead(nextParent);
                Assert.That(ReadsForProductionOn(nextParent, TestItem.AddressA), Is.EqualTo(1), "a new parent reads its own state");

                Assert.That(_txPool.RemoveTransaction(txA.Hash), Is.True);
                Transaction txB = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
                Assert.That(_txPool.SubmitTx(txB, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                int readsOfB = ReadsForProductionOn(nextParent, TestItem.AddressB);
                Assert.That(ReadsForProductionOn(nextParent, TestItem.AddressB), Is.EqualTo(readsOfB + 1), "a full cache keeps no new sender");
            }

            int ReadsForProductionOn(Block block, Address sender)
            {
                BlockHeader target = Build.A.BlockHeader.WithParent(block.Header).TestObject;
                Assert.That(_txPool.GetPendingForProduction(target, true, UInt256.Zero).Transactions.ContainsKey(sender), Is.True);
                return nonceReads.GetValueOrDefault((block.Header, sender));
            }
        }

        /// <remarks>A fork head skips the bucket update, so the head loop is the only place that releases the
        /// pre-head snapshot. The held fork revalidation runs outside the pool lock and has no bucket pass yet.</remarks>
        [Test]
        public async Task Production_read_after_a_head_without_a_bucket_update_sees_later_transactions()
        {
            Block head = _blockTree.Head!;
            _blockTree.BestSuggestedHeader = head.Header;
            TestSpecProvider provider = new(Prague.Instance) { NextForkSpec = Osaka.Instance, ForkOnBlockNumber = head.Number + 1 };
            Transaction pending = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction later = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
            using ManualResetEventSlim revalidating = new();
            using ManualResetEventSlim releaseRevalidation = new();
            ITxValidator specChangeTxValidator = Substitute.For<ITxValidator>();
            specChangeTxValidator.IsWellFormed(Arg.Any<Transaction>(), Arg.Any<IReleaseSpec>()).Returns(call =>
            {
                if (ReferenceEquals(call.Arg<IReleaseSpec>(), Osaka.Instance) && call.Arg<Transaction>() == pending)
                {
                    revalidating.Set();
                    releaseRevalidation.Wait(TimeSpan.FromSeconds(10));
                }

                return ValidationResult.Success;
            });
            _txPool = CreatePool(specProvider: provider, specChangeTxValidator: specChangeTxValidator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            Assert.That(_txPool.SubmitTx(pending, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Block forkBlock = Build.A.Block.WithNumber(head.Number + 1).TestObject;
            BlockHeader target = Build.A.BlockHeader.WithParent(forkBlock.Header).TestObject;
            _txPool.GetPendingForProduction(target, true, UInt256.Zero);

            try
            {
                _blockTree.BestSuggestedHeader = forkBlock.Header;
                await RaiseBlockAddedToMainAndWaitForNewHead(forkBlock);
                if (!revalidating.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fork revalidation did not start.");
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
                Assert.That(_txPool.SubmitTx(later, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045

                Assert.That(_txPool.GetPendingForProduction(target, true, UInt256.Zero).Transactions.ContainsKey(TestItem.AddressB), Is.True);
            }
            finally
            {
                releaseRevalidation.Set();
            }
        }

        /// <summary>
        /// The bucket is judged on whether anything in it is includable, not on its lowest entry: a keyed frame
        /// transaction sorts ahead of the sender's ordinary ones and says nothing about their domain, so its own
        /// fee must not delete an ordinary transaction that can pay.
        /// </summary>
        /// <remarks>Run through both readiness callers: the block producer reads the pool through
        /// <see cref="ITxPool.GetPendingForProduction"/>, which must not judge a bucket on its lowest entry
        /// either.</remarks>
        [Test]
        public void Keyed_frame_tx_below_the_base_fee_does_not_hide_an_ordinary_tx_that_can_pay([Values] bool forProduction)
        {
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, UInt256.MaxValue);
            _stateProvider.CreateAccount(sender, UInt256.MaxValue, AccountNonceAheadOfKeyedSequences);

            const int baseFee = 2;
            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: baseFee - 1);
            Transaction atAccountNonce = Build.A.Transaction
                .WithNonce(AccountNonceAheadOfKeyedSequences)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithGasLimit(21_000)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(atAccountNonce, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> ready = forProduction
                ? _txPool.GetPendingForProduction(_blockTree.Head!.Header, filterToReadyTx: true, baseFee).Transactions
                : _txPool.GetPendingTransactionsBySender(filterToReadyTx: true, baseFee: baseFee).AsReadOnly();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(keyed.CanPayBaseFee(baseFee), Is.False, "the keyed entry must be the one below the base fee, or this pins nothing");
                Assert.That(ready.TryGetValue(sender, out MempoolTransaction[]? readyForSender), Is.True);
                Assert.That(readyForSender!.Select(static tx => tx.Transaction), Does.Contain(atAccountNonce));
            }
        }

        /// <summary>
        /// A bucket of nothing but keyed frame transactions, which is what the readiness scan has to get right on
        /// its own: no ordinary entry is present to satisfy an account-nonce test by accident.
        /// </summary>
        /// <remarks>
        /// Pins both halves of readiness at once, because either half alone also passes the mixed-bucket cases.
        /// Dropping the keyed branch of <c>IsNonceReady</c> and comparing every entry to the account nonce loses
        /// the payable sender, whose sequences never equal it; dropping the fee test keeps the unpayable one.
        /// </remarks>
        [Test]
        public void Keyed_only_bucket_is_ready_when_a_keyed_tx_is_both_current_and_payable([Values] bool forProduction)
        {
            const int baseFee = 2;

            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address payableSender = TestItem.PrivateKeyA.Address;
            Address unpayableSender = TestItem.PrivateKeyB.Address;
            Address budgetShortSender = TestItem.PrivateKeyC.Address;
            foreach (Address sender in new[] { payableSender, unpayableSender, budgetShortSender })
            {
                EnsureSenderBalance(sender, UInt256.MaxValue);
                _stateProvider.CreateAccount(sender, UInt256.MaxValue, AccountNonceAheadOfKeyedSequences);
            }

            // Sequence 0 is what an untouched NONCE_MANAGER slot reads, so both are current in their own domain.
            Transaction payable = BuildKeyedFrameTx(payableSender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: 1.GWei);
            Transaction unpayable = BuildKeyedFrameTx(unpayableSender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: baseFee - 1);
            Transaction budgetShort = BuildBudgetShortKeyedFrameTx(budgetShortSender, baseFee);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(payable, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(unpayable, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(budgetShort, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> ready = forProduction
                ? _txPool.GetPendingForProduction(_blockTree.Head!.Header, filterToReadyTx: true, baseFee).Transactions
                : _txPool.GetPendingTransactionsBySender(filterToReadyTx: true, baseFee: baseFee).AsReadOnly();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(payable.Nonce, Is.Not.EqualTo(AccountNonceAheadOfKeyedSequences), "a keyed sequence must not equal the account nonce, or this pins nothing");
                Assert.That(payable.CanPayBaseFee(baseFee), Is.True);
                Assert.That(unpayable.CanPayBaseFee(baseFee), Is.False);
                Assert.That(ready.TryGetValue(payableSender, out MempoolTransaction[]? readyForSender), Is.True, "a current, payable keyed sequence is includable");
                Assert.That(readyForSender!.Select(static tx => tx.Transaction), Does.Contain(payable));
                Assert.That(ready.ContainsKey(unpayableSender), Is.False, "a keyed sequence that cannot pay the base fee is not includable");
                Assert.That(budgetShort.CanPayBaseFee(baseFee), Is.True, "the per-gas view must clear the base fee, or this pins nothing");
                Assert.That(ready.ContainsKey(budgetShortSender), Is.False, "a max_fee short of required_max_fee is not includable");
            }
        }

        [Test]
        public void Production_readiness_prices_multi_entry_bucket_with_target_spec()
        {
            Eip8141Prototype headSpec = new() { IsEip7623Enabled = false };
            TestSpecProvider specProvider = new(headSpec)
            {
                NextForkSpec = Eip8141Prototype.Instance,
                ForkOnBlockNumber = _blockTree.Head!.Number + 1,
            };
            _txPool = CreatePool(new TxPoolConfig { GasLimit = 10_000_000 }, specProvider);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            for (ulong nonce = 0; nonce < 2; nonce++)
            {
                Transaction tx = BuildKeyedFrameTx(TestItem.AddressA, nonceKey: 1, seq: nonce, value: UInt256.Zero, maxFee: 1.GWei);
                tx.NonceKeys = null;
                tx.Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 100_000, UInt256.Zero, new byte[20_000])];
                tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);
                tx.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx);
                FrameTxValidation.TryCalculateGasBudget(tx, headSpec, out _, out _, out ulong maxGas);
                tx.MaxFee = (UInt256)maxGas * 1.GWei;
                tx.Hash = tx.CalculateHash();
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            BlockHeader target = Build.A.BlockHeader.WithNumber(_blockTree.Head.Number + 1).TestObject;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingForProduction(_blockTree.Head.Header, true, 1.GWei).Transactions[TestItem.AddressA], Has.Length.EqualTo(2));
                Assert.That(_txPool.GetPendingForProduction(target, true, 1.GWei).Transactions, Is.Empty);
                Assert.That(_txPool.GetPendingForProduction(target, false, 1.GWei).Transactions[TestItem.AddressA], Has.Length.EqualTo(2));
            }
        }

        /// <summary>
        /// The mirror case: a keyed sequence past the sender's account nonce sorts behind the ordinary entries, so
        /// the scan cannot stop at the first of those. Its domain is current whatever that entry's fee says.
        /// </summary>
        [Test]
        public void Ordinary_tx_below_the_base_fee_does_not_hide_a_keyed_frame_tx_behind_it()
        {
            const ulong accountNonce = 3;
            const ulong keyedSequence = 5;
            const int baseFee = 2;

            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, UInt256.MaxValue);
            _stateProvider.CreateAccount(sender, UInt256.MaxValue, accountNonce);
            // A sequence above the account nonce, so the keyed entry sorts behind the ordinary one.
            _stateProvider.Set(KeyedNonceManager.StorageSlot(sender, (UInt256)1), (UInt256)keyedSequence);

            Transaction atAccountNonce = Build.A.Transaction
                .WithNonce(accountNonce)
                .WithMaxFeePerGas(baseFee - 1)
                .WithMaxPriorityFeePerGas(baseFee - 1)
                .WithGasLimit(21_000)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey: 1, seq: keyedSequence, value: UInt256.Zero, maxFee: 1.GWei);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(atAccountNonce, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            IDictionary<AddressAsKey, MempoolTransaction[]> ready = _txPool.GetPendingTransactionsBySender(filterToReadyTx: true, baseFee: baseFee);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(atAccountNonce.CanPayBaseFee(baseFee), Is.False, "the ordinary entry must be the one below the base fee, or this pins nothing");
                Assert.That(atAccountNonce.Nonce, Is.LessThan(keyed.Nonce), "the ordinary entry must sort first, or this pins nothing");
                Assert.That(ready.TryGetValue(sender, out MempoolTransaction[]? readyForSender), Is.True);
                Assert.That(readyForSender!.Select(static tx => tx.Transaction), Does.Contain(keyed));
            }
        }

        /// <summary>
        /// Head processing drops the sender from the account cache before it clears the mined transactions out of
        /// the bucket, and the ready-filtered snapshot takes no lock against it. A reader in that window sees a
        /// stale entry ahead of one already at the account nonce, and must read it as spent rather than as a gap
        /// blocking everything behind it.
        /// </summary>
        /// <remarks>Run through both readiness callers: this is the only one of these shapes with no keyed
        /// transaction in it, so it is what pins the production path when EIP-8250 is off.</remarks>
        [Test]
        public void Stale_ordinary_tx_does_not_hide_the_next_one_at_the_account_nonce([Values] bool forProduction)
        {
            _txPool = CreatePool();
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, UInt256.MaxValue);

            Transaction mined = Build.A.Transaction.WithNonce(0)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Transaction next = Build.A.Transaction.WithNonce(1)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(mined, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(next, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            // The account cache half of a head change, which runs before the bucket is cleaned.
            _stateProvider.IncrementNonce(sender);
            _txPool.ResetAddress(sender);

            IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> ready = forProduction
                ? _txPool.GetPendingForProduction(_blockTree.Head!.Header, filterToReadyTx: true, UInt256.Zero).Transactions
                : _txPool.GetPendingTransactionsBySender(filterToReadyTx: true).AsReadOnly();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ready.TryGetValue(sender, out MempoolTransaction[]? readyForSender), Is.True);
                Assert.That(readyForSender!.Select(static tx => tx.Transaction), Does.Contain(next));
            }
        }

        /// <summary>An account nonce past the keyed sequences, which is the ordinary shape once a sender has sent anything.</summary>
        private const ulong AccountNonceAheadOfKeyedSequences = 100;

        /// <summary>The sender's account nonce, deliberately unequal to the sequence the keyed transactions declare.</summary>
        private const ulong AccountNonceUnrelatedToKeyedSequences = 7;

        [Test]
        public void SubmitTx_FrameTransactions_SharingSimulatedPayer_BoundByPayerBalance_ReleasedOnRemoval()
        {
            // Distinct senders share one opaque-prefix sponsor, so the exposure gate bounds its summed
            // pending cost to its balance, and removing a tx releases the reservation.
            Address sponsor = TestItem.AddressD;
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(sponsor));

            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyC.Address, UInt256.MaxValue);

            Transaction first = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Transaction second = SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD);
            Transaction third = SponsoredFrameTx(TestItem.PrivateKeyC, TestItem.PrivateKeyD);

            Assert.That(FrameTxValidation.TryCalculateMaxCost(first, Eip8141Prototype.Instance, out UInt256 maxCost), Is.True);
            EnsureSenderBalance(sponsor, maxCost + maxCost / 2); // fits one tx, not two

            AcceptTxResult firstResult = _txPool!.SubmitTx(first, TxHandlingOptions.PersistentBroadcast);
            AcceptTxResult secondResult = _txPool.SubmitTx(second, TxHandlingOptions.PersistentBroadcast);

            _txPool.RemoveTransaction(first.Hash);
            AcceptTxResult thirdResult = _txPool.SubmitTx(third, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstResult, Is.EqualTo(AcceptTxResult.Accepted), "first sponsored frame tx is within the sponsor's balance");
                Assert.That(secondResult, Is.EqualTo(AcceptTxResult.FrameTxPayerExposureExceeded), "the summed exposure of both txs exceeds the sponsor's balance");
                Assert.That(thirdResult, Is.EqualTo(AcceptTxResult.Accepted), "removing the first tx released the reservation");
            }
        }

        // A foreign signer fails signature verification, so a deferral instead of Invalid proves no recovery ran.
        internal void AssertFrameTxSkipsSignaturesWhenTheHeadBudgetIsSpent(bool budgetSpent, bool local, bool deferred)
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.PrivateKeyA.Address));
            simulator.IsHeadBudgetSpent.Returns(budgetSpent);
            // One gas below its entry charge, so the native shortcut declines it and it needs the simulator.
            Transaction tx = SignedFrameTx([
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, Eip8038Constants.WarmAccess - 1, UInt256.Zero, Array.Empty<byte>())
            ], defect: FrameSignatureDefect.ForeignSigner);

            long budgetExhaustedBefore = Volatile.Read(ref Metrics.FrameTxSimulationsBudgetExhausted);
            long deferredBefore = Volatile.Read(ref Metrics.PendingTransactionsFrameTxSimulationDeferred);

            AcceptTxResult result = _txPool!.SubmitTx(tx, local ? TxHandlingOptions.PersistentBroadcast : TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(deferred ? AcceptTxResult.FrameSimulationDeferred : AcceptTxResult.Invalid));
                Assert.That(Volatile.Read(ref Metrics.FrameTxSimulationsBudgetExhausted) - budgetExhaustedBefore, Is.EqualTo(deferred ? 1 : 0));
                Assert.That(Volatile.Read(ref Metrics.PendingTransactionsFrameTxSimulationDeferred) - deferredBefore, Is.EqualTo(deferred ? 1 : 0));
            }
        }

        // The native shortcut skips simulation, so it may only name a payer for a frame that provably
        // succeeds. One that cannot pay the access charge its own dispatch owes does not, and admitting
        // it hands the pool a transaction execution rejects.
        [TestCase(0UL, false, TestName = "SubmitTx_SelfVerifyFrameBelowItsEntryCharge_IsSimulated")]
        [TestCase(Eip8038Constants.WarmAccess - 1, false, TestName = "SubmitTx_SelfVerifyFrameOneGasBelowItsEntryCharge_IsSimulated")]
        [TestCase(Eip8038Constants.WarmAccess, true, TestName = "SubmitTx_SelfVerifyFrameCoveringItsEntryCharge_TakesTheNativeShortcut")]
        public void SubmitTx_NativeSelfVerifyFrame_IsSimulatedUnlessItCanPayItsEntryCharge(ulong executionGasLimit, bool shortcut)
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Reject("validation prefix frame reverted"));
            Transaction tx = SignedFrameTx([
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, executionGasLimit, UInt256.Zero, Array.Empty<byte>())
            ]);

            AcceptTxResult result = _txPool!.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(shortcut ? AcceptTxResult.Accepted : AcceptTxResult.FrameSimulationFailed));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(shortcut ? 1 : 0));
                Assert.That(Pooled(tx)?.PayerAddress, shortcut ? Is.EqualTo(TestItem.PrivateKeyA.Address) : Is.Null);
                simulator.Received(shortcut ? 0 : 1).Simulate(tx, Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
            }
        }

        [Test]
        public void SubmitTx_ValidCopyAfterAContractProofTwinFailsSimulation_IsAccepted()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.PrivateKeyA.Address));
            Transaction invalidTwin = SignedFrameTx([FrameTxTestFrames.Proof(TestItem.AddressB, [0x01], [0xab], [0x22, 0x22], gasLimit: 40_000), SelfVerifyPrefixFrame(executionGasLimit: 0)]);
            Transaction valid = SignedFrameTx([FrameTxTestFrames.Proof(TestItem.AddressB, [0x01], [0xab], [0x11, 0x11], gasLimit: 40_000), SelfVerifyPrefixFrame(executionGasLimit: 0)]);
            invalidTwin.Hash = invalidTwin.CalculateHash();
            valid.Hash = valid.CalculateHash();
            simulator.Simulate(invalidTwin, Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(FrameTxSimulationResult.Reject("contract verifier rejected the proof"));

            AcceptTxResult invalidResult = _txPool!.SubmitTx(invalidTwin, TxHandlingOptions.None);
            AcceptTxResult validResult = _txPool.SubmitTx(valid, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(invalidTwin.Hash, Is.EqualTo(valid.Hash));
                Assert.That(invalidResult, Is.EqualTo(AcceptTxResult.FrameSimulationFailed));
                Assert.That(validResult, Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        [Test]
        public void SubmitTx_ValidCopyAfterAContractProofTwinIsDeferredByNodeBounds_IsAccepted()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.PrivateKeyA.Address));
            Transaction deferredTwin = SignedFrameTx([FrameTxTestFrames.Proof(TestItem.AddressB, [0x01], [0xab], [0x22, 0x22], gasLimit: 40_000), SelfVerifyPrefixFrame(executionGasLimit: 0)]);
            Transaction valid = SignedFrameTx([FrameTxTestFrames.Proof(TestItem.AddressB, [0x01], [0xab], [0x11, 0x11], gasLimit: 40_000), SelfVerifyPrefixFrame(executionGasLimit: 0)]);
            deferredTwin.Hash = deferredTwin.CalculateHash();
            valid.Hash = valid.CalculateHash();
            simulator.Simulate(deferredTwin, Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(FrameTxSimulationResult.RejectIndeterminate("simulation budget spent"));

            AcceptTxResult deferredResult = _txPool!.SubmitTx(deferredTwin, TxHandlingOptions.None);
            bool twinBytesKnown = _txPool.IsKnown(FrameTxHash.GetFullHash(deferredTwin).ValueHash256);
            AcceptTxResult validResult = _txPool.SubmitTx(valid, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(deferredTwin.Hash, Is.EqualTo(valid.Hash));
                Assert.That(deferredResult, Is.EqualTo(AcceptTxResult.FrameSimulationDeferred));
                Assert.That(twinBytesKnown, Is.True);
                Assert.That(validResult, Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        // A skipped leading expiry frame still has to run successfully ahead of the approving one, and its
        // predeploy target owes a cold account access plus the verifier's own draw before it can.
        [TestCase(Eip8141Constants.ExpiryFrameExecutionGas - 1, false, TestName = "SubmitTx_LeadingExpiryFrameBelowItsEntryCharge_IsSimulated")]
        [TestCase(Eip8141Constants.ExpiryFrameExecutionGas, true, TestName = "SubmitTx_LeadingExpiryFrameCoveringItsEntryCharge_TakesTheNativeShortcut")]
        public void SubmitTx_SelfVerifyBehindALeadingExpiryFrame_IsSimulatedUnlessThatFrameCanPayItsEntryCharge(ulong expiryGasLimit, bool shortcut)
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Reject("validation prefix frame reverted"));
            Transaction tx = SignedFrameTx([FrameTxTestFrames.ExpiryAt(ulong.MaxValue, expiryGasLimit), SelfVerifyPrefixFrame()]);

            AcceptTxResult result = _txPool!.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(shortcut ? AcceptTxResult.Accepted : AcceptTxResult.FrameSimulationFailed));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(shortcut ? 1 : 0));
                Assert.That(Pooled(tx)?.PayerAddress, shortcut ? Is.EqualTo(TestItem.PrivateKeyA.Address) : Is.Null);
                simulator.Received(shortcut ? 0 : 1).Simulate(tx, Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
            }
        }

        // The whole point of EIP-8141 sponsorship: the payer covers the fee, so pricing it against the
        // sender turns every sponsored transaction away before the payer is resolved at all.
        [TestCase(true, TestName = "SubmitTx_SponsoredFrameTx_IsAdmittedWithAnUnfundedSender")]
        [TestCase(false, TestName = "SubmitTx_UnfundedSender_WhoseSponsorCannotCoverTheMaxCost_IsRejected")]
        public void SubmitTx_UnfundedSender_IsPricedAgainstItsSponsor(bool sponsorCoversMaxCost)
        {
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.Zero);

            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            EnsureSenderBalance(TestItem.AddressD, sponsorCoversMaxCost ? MaxCostOf(tx) : MaxCostOf(tx) - 1);

            Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None),
                Is.EqualTo(sponsorCoversMaxCost ? AcceptTxResult.Accepted : AcceptTxResult.FrameTxPayerExposureExceeded));
        }

        // A prefix that approves and then fails a later filter cost the full validation, so the sending peer pays for it;
        // a duplicate is turned away before any validation work and costs it nothing.
        [TestCase(true, TestName = "SubmitOwnedTx_ChargesThePeer_ForARejectionAfterProofsAndSimulation")]
        [TestCase(false, TestName = "SubmitOwnedTx_ChargesThePeer_ForARejectionAfterSimulationAlone")]
        public void SubmitOwnedTx_ChargesThePeer_ForARejectionAfterValidationButNotForADuplicate(bool withProofs)
        {
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD),
                config: new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxPeerSimulationFairShare = true });
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.Zero);
            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            if (!withProofs)
            {
                tx.Frames = tx.Frames![FrameTxValidation.ProofFrameCount(tx.Frames)..];
                tx.Hash = tx.CalculateHash();
            }
            EnsureSenderBalance(TestItem.AddressD, MaxCostOf(tx) - 1);
            object peer = new();
            PeerValidationShares shares = _txPool!.PeerValidationShares!;

            AcceptTxResult rejected = ((IRecyclableTxPool)_txPool).SubmitOwnedTx(tx, peer, out _);
            long spentAfterRejection = shares.SpentTicks(peer);
            AcceptTxResult duplicate = ((IRecyclableTxPool)_txPool).SubmitOwnedTx(tx, peer, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rejected, Is.EqualTo(AcceptTxResult.FrameTxPayerExposureExceeded));
                Assert.That(spentAfterRejection, Is.GreaterThan(0), "the prefix ran before the exposure filter rejected the transaction");
                Assert.That(duplicate, Is.EqualTo(AcceptTxResult.AlreadyKnown));
                Assert.That(shares.SpentTicks(peer), Is.EqualTo(spentAfterRejection), "a duplicate costs no validation");
            }
        }

        // Under spam an attacker spends the per-head budget, and honest transactions are deferred after their
        // signatures verified; charging that to the honest peer would hand the attacker its share too.
        [Test]
        public void SubmitOwnedTx_DeferralForTheNodesOwnBound_IsNotChargedToThePeer()
        {
            CreatePoolWithSimulator(FrameTxSimulationResult.RejectIndeterminate("validation-prefix simulation budget exhausted for this head"),
                config: new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxPeerSimulationFairShare = true });
            object peer = new();
            // One gas below its entry charge, so the native shortcut declines it and it reaches the simulator.
            Transaction tx = SignedFrameTx([
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, Eip8038Constants.WarmAccess - 1, UInt256.Zero, Array.Empty<byte>())
            ]);

            AcceptTxResult result = ((IRecyclableTxPool)_txPool!).SubmitOwnedTx(tx, peer, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.FrameSimulationDeferred));
                Assert.That(_txPool.PeerValidationShares!.SpentTicks(peer), Is.Zero);
            }
        }

        // The share's charge sits beside the accept/reject branches of submission, never between them: an accepted
        // transaction must not run the rejection cleanup.
        internal void AssertAcceptedTransactionIsNotCountedAsDiscarded(bool fairShare)
        {
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.PrivateKeyA.Address),
                config: new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxPeerSimulationFairShare = fairShare });
            Transaction tx = Build.A.Transaction.WithNonce(0).WithGasPrice(1.GWei).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            EnsureSenderBalance(tx);
            long discarded = Metrics.PendingTransactionsDiscarded;

            AcceptTxResult result = ((IRecyclableTxPool)_txPool!).SubmitOwnedTx(tx, new object(), out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(Metrics.PendingTransactionsDiscarded, Is.EqualTo(discarded));
            }
        }

        [Test]
        public void SubmitOwnedTx_PeerThatSpentItsShare_IsDroppedBeforeValidation()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Reject("validation prefix frame reverted"),
                config: new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxPeerSimulationFairShare = true });
            object spent = new();
            object fresh = new();
            PeerValidationShares shares = _txPool!.PeerValidationShares!;
            shares.HasShare(spent, headGeneration: 0);
            shares.Charge(spent, headGeneration: 0, ticks: long.MaxValue / 2);
            // One gas below its entry charge, so the native shortcut declines it and it is simulated.
            Transaction first = SignedFrameTx([
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, Eip8038Constants.WarmAccess - 1, UInt256.Zero, Array.Empty<byte>())
            ]);

            AcceptTxResult dropped = ((IRecyclableTxPool)_txPool).SubmitOwnedTx(first, spent, out _);
            AcceptTxResult simulated = ((IRecyclableTxPool)_txPool).SubmitOwnedTx(first, fresh, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(dropped, Is.EqualTo(AcceptTxResult.FramePeerValidationBudgetSpent));
                Assert.That(simulated, Is.EqualTo(AcceptTxResult.FrameSimulationFailed), "a peer with share left is still validated");
                simulator.Received(1).Simulate(first, Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
            }
        }

        [Test]
        public void SubmitTx_UnfundedSender_WithNoPayerResolved_IsRejected()
        {
            // No verdict leaves nothing to reserve against, so the sender is what the payer gate prices:
            // taking frame txs out of the sender-balance filters must not make an unpriced one free to pool.
            CreatePoolWithSimulator(FrameTxSimulationResult.Undecided("simulator unavailable"));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.Zero);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);

            Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.InsufficientFunds));
        }

        [Test]
        public void SubmitTx_UnfundedSender_PayingForItsOwnFrameTx_IsRejected()
        {
            // An unfunded sender reads back as the empty account, which the resolver cannot tell from one
            // execution has to create, so it takes the simulated verdict — the sender either way.
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.PrivateKeyA.Address));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.Zero);

            Assert.That(_txPool!.SubmitTx(SelfPayingFrameTx(nonce: 0, feePerGas: 1), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.InsufficientFunds));
        }

        [TestCase(false, TestName = "the sender covers both")]
        [TestCase(true, TestName = "the sender is one wei short of both")]
        public void SubmitTx_PayerlessFrameTxs_CannotEachBookTheWholeSenderBalance(bool rejected)
        {
            // A payer-less prefix reserves nothing and BalanceTooLowFilter no longer sums frame txs, so
            // without a cumulative sender bound one balance admits an unbounded run of them.
            CreatePoolWithSimulator(FrameTxSimulationResult.Undecided("simulator unavailable"));

            Transaction first = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Transaction second = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonce: 1);
            // As FrameTxDecoder sets it: the helper's stand-in gas limit would price these above any balance
            // the gate under test can be given, and the bucket sweep would evict them before it binds.
            second.GasLimit = first.GasLimit = FrameTxValidation.TotalGasLimit(first.Frames);
            UInt256 both = MaxCostOf(first) + MaxCostOf(second);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, rejected ? both - 1 : both);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(first, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(second, TxHandlingOptions.None),
                Is.EqualTo(rejected ? AcceptTxResult.InsufficientFunds : AcceptTxResult.Accepted));
        }

        [TestCase(false, TestName = "the sender covers both")]
        [TestCase(true, TestName = "the sender is one wei short of both")]
        public void SubmitTx_PayerlessFrameTx_CannotRebookWhatTheSenderReservedForItself(bool rejected)
        {
            // The self-paid one holds a reservation, and the cumulative walk skips exactly the transactions
            // the ledger holds, so only reading the ledger stops the payer-less one booking the balance twice.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.PrivateKeyA.Address));

            Transaction selfPaid = SelfPayingFrameTx(nonce: 0, feePerGas: 1_000_000_000);
            Transaction payerless = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonce: 1);
            // As FrameTxDecoder sets it: on the builder's stand-in the bucket sweep prices it above the
            // balance this gate is given and evicts it before the assertion runs.
            payerless.GasLimit = FrameTxValidation.TotalGasLimit(payerless.Frames);
            UInt256 both = MaxCostOf(selfPaid) + MaxCostOf(payerless);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, rejected ? both - 1 : both);

            Assert.That(_txPool!.SubmitTx(selfPaid, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            SimulatesAs(simulator, FrameTxSimulationResult.Undecided("simulator unavailable"));

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(Pooled(selfPaid)!.PayerAddress, Is.EqualTo(TestItem.PrivateKeyA.Address),
                "the incumbent must be self-paid, or the walk sees it and the ledger is not what binds");
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(payerless, TxHandlingOptions.None),
                Is.EqualTo(rejected ? AcceptTxResult.InsufficientFunds : AcceptTxResult.Accepted));
        }

        [TestCase(false, TestName = "the sender still covers the priced cost")]
        [TestCase(true, TestName = "the sender covers only the gas-limit product")]
        public async Task Sender_charged_frame_transaction_is_swept_on_the_price_admission_recorded(bool evicted)
        {
            // Admission and the retention sweep have to agree on what a frame transaction costs, or a balance
            // between the two readings retains one the admission bound would now refuse.
            CreatePoolWithSimulator(FrameTxSimulationResult.Undecided("simulator unavailable"));

            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);
            UInt256 priced = MaxCostOf(tx);
            UInt256 product = tx.MaxFeePerGas * (UInt256)tx.GasLimit;
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, priced);

            Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            EnsureSenderBalance(TestItem.PrivateKeyA.Address, evicted ? product : priced);
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(product, Is.LessThan(priced), "the product must understate the price, or neither arm pins anything");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(evicted ? 0 : 1));
            }
        }

        [TestCase(1, false, TestName = "a funded sender")]
        [TestCase(0, true, TestName = "a zero-balance sender")]
        public void SubmitTx_LocalZeroFeeFrameTx_StillNeedsANonZeroSenderBalance(int balance, bool rejected)
        {
            // A local submission skips FeeTooLowFilter and a zero max cost clears every summed bound, so the
            // BalanceZeroFilter backstop is all that stands between a zero-fee prefix and a free pool slot.
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, (UInt256)balance);

            Assert.That(_txPool.SubmitTx(SelfPayingFrameTx(nonce: 0, feePerGas: 0), TxHandlingOptions.PersistentBroadcast),
                Is.EqualTo(rejected ? AcceptTxResult.InsufficientFunds : AcceptTxResult.Accepted));
        }

        [TestCase(false, TestName = "account nonce")]
        [TestCase(true, TestName = "keyed nonce")]
        public async Task Sponsored_frame_transaction_is_retained_when_its_unfunded_sender_bucket_is_updated(bool keyedNonce)
        {
            // The bucket update prices the whole bucket against the sender: without the payer carve-out it
            // evicts on the next head what admission just accepted. Both nonce arms take separate branches.
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD), keyedNonce ? KeyedNonceSpecProvider() : null);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.Zero);

            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: keyedNonce ? [UInt256.One] : null);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "the payer still covers it, so the sender's balance must not evict it");
                // Without the payer carve-out the seed is clamped to zero by the sender's balance, and the
                // running minimum spreads that over the bucket: first to be evicted, and blocking the rest.
                Assert.That(Pooled(tx)!.GasBottleneck, Is.EqualTo(tx.CalculateEffectiveGasPrice(eip1559Enabled: true, _headInfo.CurrentBaseFee)).And.Not.Zero,
                    "a sponsored transaction must keep its ordering key");
            }
        }

        [Test]
        public async Task Frame_transaction_is_evicted_when_its_prefix_stops_validating_against_the_new_head()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Assert.That(_txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted));

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("prefix reverts"));
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
        }

        [Test]
        public async Task Revalidation_evicts_a_transaction_whose_payer_moved()
        {
            // The payer is never rewritten in place: RemoveTransaction runs without the head lock, so a removal
            // landing between the payer and exposure writes would release the wrong figure from the wrong payer.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            // Solvent, so an in-place move would succeed and keep the transaction: eviction is the policy
            // under test, not a reservation that happened to fail.
            EnsureSenderBalance(TestItem.AddressF, UInt256.MaxValue);

            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Transaction next = SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD);
            // Exactly one transaction's worth, so the eviction must have released D for the next to be admitted.
            Assert.That(FrameTxValidation.TryCalculateMaxCost(next, Eip8141Prototype.Instance, out UInt256 oneTx), Is.True);
            EnsureSenderBalance(TestItem.AddressD, oneTx);

            Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressF));
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "a moved payer evicts rather than rewrites");

            // Back to the original sponsor, so the follow-up measures D's ledger rather than F's empty balance.
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            Assert.That(_txPool.SubmitTx(next, TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted), "the eviction must have released the original payer");
        }

        private static readonly FrameTxCodeDependency[] DelegatingCodeDependency = [new(TestItem.AddressE, TestItem.KeccakA)];

        // EIP-8298: a prefix relying on code that can change by delegating is admitted, but only up to the cap
        // per account, so one code change can invalidate a bounded number of pending transactions.
        [Test]
        public async Task Shared_code_dependencies_are_revalidated_and_only_capped_uses_take_slots([Values] bool capped)
        {
            byte[] code = [(byte)Instruction.STOP];
            _stateProvider.InsertCode(code, TestItem.AddressE);
            FrameTxCodeDependency dependency = new(TestItem.AddressE, ValueKeccak.Compute(code), CountsTowardAccountLimit: capped);
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD, [dependency]),
                config: new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxMaxPendingPerDelegatingCode = 2 });
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            PrivateKey[] senders = [TestItem.PrivateKeyA, TestItem.PrivateKeyB, TestItem.PrivateKeyC];
            foreach (PrivateKey sender in senders) EnsureSenderBalance(sender.Address, UInt256.MaxValue);

            AcceptTxResult[] results = Array.ConvertAll(senders, sender => _txPool.SubmitTx(SponsoredFrameTx(sender, TestItem.PrivateKeyD), TxHandlingOptions.None));

            Assert.That(results, Is.EqualTo(new[] { AcceptTxResult.Accepted, AcceptTxResult.Accepted, capped ? AcceptTxResult.FrameTxCodeDependencyLimitReached : AcceptTxResult.Accepted }));

            Block parent = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(parent);
            _stateProvider.InsertCode([(byte)Instruction.INVALID], TestItem.AddressE);
            SimulatesAs(simulator, FrameTxSimulationResult.Reject("callee code changed"));
            simulator.ClearReceivedCalls();
            Block changed = Build.A.Block.WithNumber(2).WithParent(parent).TestObject;
            changed.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressE };
            await RaiseBlockAddedToMainAndWaitForNewHead(changed);

            using (Assert.EnterMultipleScope())
            {
                simulator.ReceivedWithAnyArgs(capped ? 2 : 3).Simulate(Arg.Any<Transaction>());
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
            }
        }

        // SETCODEFROM rewrites only the account it runs as, so proxies sharing bytecode do not share a budget.
        [Test]
        public void Frame_transactions_relying_on_distinct_accounts_with_the_same_delegating_code_are_capped_separately()
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxMaxPendingPerDelegatingCode = 1 },
                new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            PrivateKey[] senders = [TestItem.PrivateKeyA, TestItem.PrivateKeyB, TestItem.PrivateKeyC];
            foreach (PrivateKey sender in senders) EnsureSenderBalance(sender.Address, UInt256.MaxValue);

            Address[] proxies = [TestItem.AddressE, TestItem.AddressF, TestItem.AddressE];
            AcceptTxResult[] results = new AcceptTxResult[senders.Length];
            for (int i = 0; i < senders.Length; i++)
            {
                SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD, [new FrameTxCodeDependency(proxies[i], TestItem.KeccakA)]));
                results[i] = _txPool.SubmitTx(SponsoredFrameTx(senders[i], TestItem.PrivateKeyD), TxHandlingOptions.None);
            }

            Assert.That(results, Is.EqualTo(new[] { AcceptTxResult.Accepted, AcceptTxResult.Accepted, AcceptTxResult.FrameTxCodeDependencyLimitReached }));
        }

        [Test]
        public void Frame_transaction_rejected_after_reserving_a_delegating_code_dependency_releases_it()
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD, DelegatingCodeDependency));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxMaxPendingPerDelegatingCode = 1 },
                new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);

            // The payer cannot cover it, so a filter after the simulation rejects it once the slot is taken.
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None),
                Is.Not.EqualTo(AcceptTxResult.Accepted));

            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted), "the rejected transaction must have released its slot");
        }

        [Test]
        public async Task Revalidation_is_triggered_by_a_change_at_a_delegating_code_dependency()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD, DelegatingCodeDependency));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            Assert.That(_txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted));

            // A baseline head first, so the following change list is trusted as complete.
            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(first);

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("the implementation now holds SETCODEFROM"));
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressE };
            await RaiseBlockAddedToMainAndWaitForNewHead(second);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "the delegating code must be a tracked dependency");
        }

        // A prefix that relied on no delegating code at admission can come to on a later head, e.g. by branching on
        // sender storage; revalidation must then track it like admission would.
        [Test]
        public async Task Revalidation_tracks_a_delegating_code_dependency_admission_did_not_see()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            Assert.That(_txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted));

            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD, DelegatingCodeDependency));
            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(first);

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("the implementation now holds SETCODEFROM"));
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressE };
            await RaiseBlockAddedToMainAndWaitForNewHead(second);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "the dependency revalidation found must be indexed");
        }

        [Test]
        public async Task Revalidation_evicts_a_transaction_whose_new_delegating_code_dependency_is_over_the_cap()
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxMaxPendingPerDelegatingCode = 1 },
                new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            Transaction untracked = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            Assert.That(_txPool.SubmitTx(untracked, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD, DelegatingCodeDependency));
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted));

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "only the slot holder survives");
                Assert.That(_txPool.TryGetPendingTransaction(untracked.Hash!, out _), Is.False, "the newly dependent transaction is over the cap");
            }
        }

        private static readonly PrivateKey[] Paymasters = [TestItem.PrivateKeys[20], TestItem.PrivateKeys[21], TestItem.PrivateKeys[22]];

        // A full set must not stop a transaction from replacing itself, e.g. to raise its fee: the slots of the replaced
        // transaction count as free.
        [Test]
        public void Frame_transaction_holding_a_full_code_dependency_slot_can_be_replaced()
        {
            CreatePoolPaidByPayFrameTargets(maxPendingPerCode: 1, DelegatingCodeDependency);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            Transaction replaced = SponsoredFrameTx(TestItem.PrivateKeyA, Paymasters[0]);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(replaced, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, Paymasters[1]), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.FrameTxCodeDependencyLimitReached), "the only slot must be taken");

            AcceptTxResult result = _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, Paymasters[1], feePerGas: 2.GWei), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.TryGetPendingTransaction(replaced.Hash!, out _), Is.False);
                Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, Paymasters[2]), TxHandlingOptions.None),
                    Is.EqualTo(AcceptTxResult.FrameTxCodeDependencyLimitReached), "the replacement must hold the slot the replaced transaction freed");
            }
        }

        public enum Departure
        {
            Evicted,
            Included,
            Replaced,
        }

        // A leaked slot would block the account for good.
        [Test]
        public async Task Code_dependency_slot_is_released_when_its_transaction_leaves_the_pool([Values] Departure departure)
        {
            IFrameTxPrefixSimulator simulator = CreatePoolPaidByPayFrameTargets(maxPendingPerCode: 1, DelegatingCodeDependency);
            PrivateKey[] senders = [TestItem.PrivateKeyA, TestItem.PrivateKeyB, TestItem.PrivateKeyC];
            foreach (PrivateKey sender in senders) EnsureSenderBalance(sender.Address, UInt256.MaxValue);
            Transaction holder = SponsoredFrameTx(TestItem.PrivateKeyA, Paymasters[0]);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(holder, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, Paymasters[1]), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.FrameTxCodeDependencyLimitReached), "the only slot must be taken");

            switch (departure)
            {
                case Departure.Evicted:
                    SimulatesAs(simulator, FrameTxSimulationResult.Reject("prefix reverts"));
                    await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);
                    break;
                case Departure.Included:
                    await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).WithTransactions(holder).TestObject);
                    break;
                case Departure.Replaced:
                    SimulatesAs(simulator, FrameTxSimulationResult.Accept(Paymasters[0].Address));
                    Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, Paymasters[0], feePerGas: 2.GWei), TxHandlingOptions.None),
                        Is.EqualTo(AcceptTxResult.Accepted));
                    break;
            }

            Assert.That(_txPool.TryGetPendingTransaction(holder.Hash!, out _), Is.False);
            SimulatesAsPaidByPayFrameTarget(simulator, DelegatingCodeDependency);
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyC, Paymasters[1]), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted), "the departed transaction must have released its slot");
        }

        /// <summary>A pool whose simulator accepts every prefix as paid by its pay frame's target, relying on <paramref name="dependencies"/>.</summary>
        /// <remarks>The <see cref="Paymasters"/> hold code, so the paymaster pending limit applies to them.</remarks>
        private IFrameTxPrefixSimulator CreatePoolPaidByPayFrameTargets(int maxPendingPerCode, params FrameTxCodeDependency[] dependencies)
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAsPaidByPayFrameTarget(simulator, dependencies);
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxMaxPendingPerDelegatingCode = maxPendingPerCode },
                new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            foreach (PrivateKey paymaster in Paymasters)
            {
                EnsureSenderBalance(paymaster.Address, UInt256.MaxValue);
                _stateProvider.InsertCode([0x60, 0x00], paymaster.Address);
            }

            return simulator;
        }

        private static void SimulatesAsPaidByPayFrameTarget(IFrameTxPrefixSimulator simulator, FrameTxCodeDependency[] dependencies) =>
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(call => FrameTxSimulationResult.Accept(call.ArgAt<Transaction>(0).Frames![^1].Target!, dependencies));

        public enum EcRecoverSignerChange
        {
            UnrelatedAccountGainsCode,
            SignerGainsCode,
            SignerDelegates,
        }

        // EIP-8151: an owner check in the prefix turns on the code of the account ecRecover recovers. The prefix runs
        // in a real EVM here, so it is the tracer, not a stub, that names the signer the pool revalidates on.
        [TestCase(EcRecoverSignerChange.UnrelatedAccountGainsCode, true, true, false)]
        [TestCase(EcRecoverSignerChange.SignerGainsCode, true, false, true)]
        [TestCase(EcRecoverSignerChange.SignerDelegates, true, true, true)]
        // Without EIP-8298 the signer is not a dependency: a code change there (infeasible on such a chain) goes unnoticed.
        [TestCase(EcRecoverSignerChange.SignerGainsCode, false, true, false)]
        [TestCase(EcRecoverSignerChange.SignerDelegates, false, true, false)]
        public async Task Revalidation_follows_the_code_of_the_signer_an_ecrecover_owner_check_recovered(EcRecoverSignerChange change, bool eip8298, bool stays, bool resimulated)
        {
            PrivateKey owner = TestItem.PrivateKeys[9];
            ISpecProvider specProvider = new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = true, IsEip8298Enabled = eip8298 });
            IReleaseSpec spec = specProvider.GenesisSpec;
            IWorldState state = TestWorldStateFactory.CreateForTest();
            Address paymaster = TestItem.AddressE;
            byte[] senderCode = ApproveCode(FrameFlags.ApproveExecution);
            byte[] paymasterCode = OwnerCheckCode(owner, FrameFlags.ApprovePayment);
            BlockHeader stateHead = WithCode(state, spec, IWorldState.PreGenesis!, TestItem.AddressA, senderCode, 1.Ether);
            stateHead = WithCode(state, spec, stateHead, paymaster, paymasterCode, 1.Ether);
            using FrameTxPrefixSimulator realSimulator = EvmFrameTxPrefixSimulator(state, specProvider, () => stateHead);
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(call => realSimulator.Simulate(call.ArgAt<Transaction>(0), call.ArgAt<bool>(1), call.ArgAt<bool>(2), call.ArgAt<CancellationToken>(3), call.ArgAt<Func<bool>>(4)));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, specProvider, frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            _stateProvider.InsertCode(senderCode, TestItem.AddressA);
            EnsureSenderBalance(paymaster, UInt256.MaxValue);
            _stateProvider.InsertCode(paymasterCode, paymaster);

            Transaction tx = OpaqueFrameTx(TestItem.AddressA, paymaster);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // A baseline head first, so the following change list is trusted as complete.
            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(first);
            simulator.ClearReceivedCalls();

            Address touched = change == EcRecoverSignerChange.UnrelatedAccountGainsCode ? TestItem.AddressF : owner.Address;
            byte[] code = change == EcRecoverSignerChange.SignerDelegates
                ? [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressF.Bytes]
                : [(byte)Instruction.STOP];
            stateHead = WithCode(state, spec, stateHead, touched, code);
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { touched };
            await RaiseBlockAddedToMainAndWaitForNewHead(second);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(stays ? 1 : 0));
                simulator.Received(resimulated ? 1 : 0).Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
            }
        }

        [Test]
        public void Pay_frame_recovery_of_a_signer_counts_against_the_same_pending_limit()
        {
            int cap = new TxPoolConfig().FrameTxMaxPendingPerDelegatingCode;
            PrivateKey signer = TestItem.PrivateKeys[9];
            Address paymaster = TestItem.AddressE;
            Address[] fillers = TestItem.Addresses[20..(20 + cap)];
            Address[] fillerPaymasters = TestItem.Addresses[(20 + cap)..(20 + 2 * cap)];
            List<(Address, byte[])> accounts =
            [
                (TestItem.AddressA, ApproveCode(FrameFlags.ApproveExecution)),
                (paymaster, OwnerCheckCode(signer, FrameFlags.ApprovePayment)),
                .. fillers.Select(filler => (filler, ApproveCode(FrameFlags.ApproveExecution))),
                .. fillerPaymasters.Select(fillerPaymaster => (fillerPaymaster, OwnerCheckCode(signer, FrameFlags.ApprovePayment))),
            ];
            using FrameTxPrefixSimulator simulator = CreatePoolWithEvmSimulator(Eip8151And8298SpecProvider(), accounts);

            AcceptTxResult[] fillerResults = Array.ConvertAll(Enumerable.Range(0, cap - 1).ToArray(),
                i => _txPool!.SubmitTx(OpaqueFrameTx(fillers[i], fillerPaymasters[i]), TxHandlingOptions.None));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(fillerResults, Is.All.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool!.SubmitTx(OpaqueFrameTx(TestItem.AddressA, paymaster), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(OpaqueFrameTx(fillers[^1], fillerPaymasters[^1]), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FrameTxCodeDependencyLimitReached));
            }
        }

        // A signer ecRecover withheld takes no slot: its regular code can't become empty code or a delegation.
        [Test]
        public void Prefix_recovering_a_withheld_signer_takes_no_code_dependency_slot([Values] bool withheld)
        {
            PrivateKey signer = TestItem.PrivateKeys[9];
            byte[] recoverAndApprove = [.. EcRecoverCode(signer), .. ApproveCode(FrameFlags.ApprovePayment)];
            List<(Address, byte[])> accounts =
            [
                (TestItem.AddressA, ApproveCode(FrameFlags.ApproveExecution)),
                (TestItem.AddressB, ApproveCode(FrameFlags.ApproveExecution)),
                (TestItem.AddressD, recoverAndApprove),
                (TestItem.AddressE, recoverAndApprove),
            ];
            if (withheld) accounts.Add((signer.Address, [(byte)Instruction.STOP]));
            using FrameTxPrefixSimulator simulator = CreatePoolWithEvmSimulator(Eip8151And8298SpecProvider(), accounts, maxPendingPerCode: 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool!.SubmitTx(OpaqueFrameTx(TestItem.AddressA, TestItem.AddressD), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(OpaqueFrameTx(TestItem.AddressB, TestItem.AddressE), TxHandlingOptions.None),
                    Is.EqualTo(withheld ? AcceptTxResult.Accepted : AcceptTxResult.FrameTxCodeDependencyLimitReached));
            }
        }

        // FrameTxMaxCodeDependencies counts returned signers and delegating helpers alike.
        [Test]
        public void Frame_transaction_relying_on_more_accounts_than_the_code_dependency_limit_is_rejected([Values] bool overTheLimit)
        {
            int limit = new TxPoolConfig().FrameTxMaxCodeDependencies;
            byte[] helperCode = [(byte)Instruction.STOP, (byte)Instruction.DELEGATECALL];
            Address[] helpers = TestItem.Addresses[20..(20 + limit - 1 + (overTheLimit ? 1 : 0))];
            Prepare touchHelpers = Prepare.EvmCode;
            foreach (Address helper in helpers) touchHelpers = touchHelpers.PushData(helper).Op(Instruction.EXTCODESIZE).Op(Instruction.POP);
            byte[] paymasterCode = [.. touchHelpers.Done, .. OwnerCheckCode(TestItem.PrivateKeys[9], FrameFlags.ApprovePayment)];
            List<(Address, byte[])> accounts =
            [
                (TestItem.AddressA, ApproveCode(FrameFlags.ApproveExecution)),
                (TestItem.AddressE, paymasterCode),
                .. helpers.Select(helper => (helper, helperCode)),
            ];
            using FrameTxPrefixSimulator simulator = CreatePoolWithEvmSimulator(Eip8151And8298SpecProvider(), accounts);

            AcceptTxResult result = _txPool!.SubmitTx(OpaqueFrameTx(TestItem.AddressA, TestItem.AddressE), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(overTheLimit ? AcceptTxResult.FrameSimulationFailed : AcceptTxResult.Accepted));
                Assert.That(result.ToString(), overTheLimit ? Does.Contain($"relies on the code of more than {limit} accounts") : Does.Not.Contain("relies on the code"));
            }
        }

        // A delegated paymaster stays capped under EIP-8141 as a non-canonical paymaster (1 pending tx), and its
        // delegate takes a slot in the code dependency cache to bound shared-delegate revalidation.
        [Test]
        public void Delegated_paymaster_preserves_non_canonical_cap_and_tracks_delegate_code()
        {
            Address delegateAddress = TestItem.AddressE;
            Address paymaster1 = Paymasters[0].Address;
            Address paymaster2 = Paymasters[1].Address;
            byte[] delegateCode = ApproveCode(FrameFlags.ApprovePayment);
            byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. delegateAddress.Bytes];
            List<(Address, byte[])> accounts =
            [
                (TestItem.AddressA, ApproveCode(FrameFlags.ApproveExecution)),
                (TestItem.AddressB, ApproveCode(FrameFlags.ApproveExecution)),
                (TestItem.AddressC, ApproveCode(FrameFlags.ApproveExecution)),
                (delegateAddress, delegateCode),
                (paymaster1, delegation),
                (paymaster2, delegation),
            ];
            using FrameTxPrefixSimulator simulator = CreatePoolWithEvmSimulator(Eip8151And8298SpecProvider(), accounts, maxPendingPerCode: 1);

            AcceptTxResult first = _txPool!.SubmitTx(OpaqueFrameTx(TestItem.AddressA, paymaster1), TxHandlingOptions.None);
            AcceptTxResult samePaymaster = _txPool.SubmitTx(OpaqueFrameTx(TestItem.AddressB, paymaster1), TxHandlingOptions.None);
            AcceptTxResult secondPaymasterSameDelegate = _txPool.SubmitTx(OpaqueFrameTx(TestItem.AddressC, paymaster2), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(samePaymaster, Is.EqualTo(AcceptTxResult.NonCanonicalPaymasterLimitReached));
                Assert.That(secondPaymasterSameDelegate, Is.EqualTo(AcceptTxResult.FrameTxCodeDependencyLimitReached));
            }
        }

        [Test]
        public async Task Revalidation_tracks_delegated_paymaster_delegate_code([Values] bool delegatedAfterAdmission)
        {
            ISpecProvider specProvider = new TestSpecProvider(Eip8141Prototype.Instance);
            IReleaseSpec spec = specProvider.GenesisSpec;
            IWorldState state = TestWorldStateFactory.CreateForTest();
            Address delegateAddress = TestItem.AddressE;
            Address paymaster = TestItem.AddressD;
            byte[] senderCode = ApproveCode(FrameFlags.ApproveExecution);
            byte[] delegateCode = ApproveCode(FrameFlags.ApprovePayment);
            byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. delegateAddress.Bytes];
            byte[] initialPaymasterCode = delegatedAfterAdmission ? delegateCode : delegation;

            BlockHeader stateHead = WithCode(state, spec, IWorldState.PreGenesis!, TestItem.AddressA, senderCode, 1.Ether);
            stateHead = WithCode(state, spec, stateHead, delegateAddress, delegateCode);
            stateHead = WithCode(state, spec, stateHead, paymaster, initialPaymasterCode, 1.Ether);

            using FrameTxPrefixSimulator simulator = EvmFrameTxPrefixSimulator(state, specProvider, () => stateHead);
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, specProvider, frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(paymaster, UInt256.MaxValue);
            _stateProvider.InsertCode(senderCode, TestItem.AddressA);
            _stateProvider.InsertCode(delegateCode, delegateAddress);
            _stateProvider.InsertCode(initialPaymasterCode, paymaster);

            Assert.That(_txPool.SubmitTx(OpaqueFrameTx(TestItem.AddressA, paymaster), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // Baseline head so the subsequent change list is trusted as complete; when delegatedAfterAdmission is true,
            // the paymaster installs its delegation here so revalidation must record the new delegate dependency.
            if (delegatedAfterAdmission)
            {
                stateHead = WithCode(state, spec, stateHead, paymaster, delegation, 1.Ether);
                _stateProvider.InsertCode(delegation, paymaster);
            }

            Block first = Build.A.Block.WithNumber(1).TestObject;
            if (delegatedAfterAdmission) first.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { paymaster };
            await RaiseBlockAddedToMainAndWaitForNewHead(first);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));

            // Only the delegate changes now: without tracking the paymaster's delegate, the tx would not revalidate.
            byte[] revertingCode = [(byte)Instruction.INVALID];
            stateHead = WithCode(state, spec, stateHead, delegateAddress, revertingCode);
            _stateProvider.InsertCode(revertingCode, delegateAddress);
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { delegateAddress };
            await RaiseBlockAddedToMainAndWaitForNewHead(second);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
        }

        private static ISpecProvider Eip8151And8298SpecProvider() =>
            new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = true, IsEip8298Enabled = true });

        /// <summary>A pool simulating prefixes in a real EVM, with each of <paramref name="accounts"/> holding its code and a
        /// balance in both the simulated and the pool's state.</summary>
        private FrameTxPrefixSimulator CreatePoolWithEvmSimulator(ISpecProvider specProvider, IEnumerable<(Address Address, byte[] Code)> accounts, int? maxPendingPerCode = null)
        {
            IWorldState state = TestWorldStateFactory.CreateForTest();
            BlockHeader stateHead = IWorldState.PreGenesis!;
            foreach ((Address address, byte[] code) in accounts)
            {
                stateHead = WithCode(state, specProvider.GenesisSpec, stateHead, address, code, 1.Ether);
                EnsureSenderBalance(address, UInt256.MaxValue);
                _stateProvider.InsertCode(code, address);
            }

            FrameTxPrefixSimulator simulator = EvmFrameTxPrefixSimulator(state, specProvider, () => stateHead);
            TxPoolConfig config = new() { FrameTxMaxVerifyGas = 0 };
            if (maxPendingPerCode is int cap) config.FrameTxMaxPendingPerDelegatingCode = cap;
            _txPool = CreatePool(config, specProvider, frameTxPrefixSimulator: simulator);
            return simulator;
        }

        /// <summary>A frame transaction whose validation prefix runs <paramref name="sender"/>'s code, paid by the sender or,
        /// with <paramref name="paymaster"/>, by that paymaster's pay frame.</summary>
        private Transaction OpaqueFrameTx(Address sender, Address? paymaster = null)
        {
            Transaction tx = new()
            {
                Type = TxType.FrameTx,
                ChainId = _specProvider.ChainId,
                SenderAddress = sender,
                Frames = paymaster is null
                    ? [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>())]
                    :
                    [
                        new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>()),
                        new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, paymaster, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>()),
                    ],
                GasLimit = 1_000_000,
                GasPrice = 1.GWei,
                DecodedMaxFeePerGas = 1.GWei,
                MaxFee = 1_000_000 * 1.GWei,
            };
            tx.Hash = tx.CalculateHash();
            return tx;
        }

        private static byte[] ApproveCode(FrameFlags scope) =>
            Prepare.EvmCode.PushData((byte)scope).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;

        /// <summary>A static call to ecRecover over a signature by <paramref name="signer"/>, leaving its output in the return buffer.</summary>
        private static byte[] EcRecoverCode(PrivateKey signer)
        {
            ValueHash256 message = ValueKeccak.Compute("owner check"u8);
            Signature signature = new Ecdsa().Sign(signer, in message);
            byte[] input = new byte[128];
            message.Bytes.CopyTo(input);
            input[63] = (byte)signature.V;
            signature.Bytes.CopyTo(input.AsSpan(64));
            return Prepare.EvmCode.DynamicCallWithInput(Instruction.STATICCALL, PrecompiledAddresses.ECRecover, 50_000, input).Op(Instruction.POP).Done;
        }

        /// <summary>Code approving <paramref name="scope"/> only when ecRecover returns <paramref name="owner"/>'s address.</summary>
        /// <remarks>The output is copied past the input, so a withheld (empty) one compares as zero, and an approval of
        /// scope zero reverts the frame.</remarks>
        private static byte[] OwnerCheckCode(PrivateKey owner, FrameFlags scope = FrameFlags.ApproveExecutionAndPayment)
        {
            const int outputOffset = 256;
            byte[] check = Prepare.EvmCode
                .Op(Instruction.RETURNDATASIZE).PushData(0).PushData(outputOffset).Op(Instruction.RETURNDATACOPY)
                .PushData(outputOffset).Op(Instruction.MLOAD).PushData(owner.Address).Op(Instruction.EQ)
                .PushData((byte)scope).Op(Instruction.MUL).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
            return [.. EcRecoverCode(owner), .. check];
        }

        /// <summary>Installs <paramref name="code"/> at <paramref name="address"/> over the state at <paramref name="parent"/>.</summary>
        /// <returns>A header at the resulting state.</returns>
        private static BlockHeader WithCode(IWorldState state, IReleaseSpec spec, BlockHeader parent, Address address, byte[] code, UInt256 balance = default)
        {
            using IDisposable scope = state.BeginScope(parent);
            state.CreateAccountIfNotExists(address, balance);
            state.InsertCode(address, code, spec);
            state.Commit(spec);
            ulong number = parent is null ? 0 : parent.Number + 1;
            state.CommitTree(number);
            return Build.A.BlockHeader.WithNumber(number).WithStateRoot(state.StateRoot).TestObject;
        }

        /// <summary>The production simulator, running each prefix over <paramref name="state"/> at <paramref name="stateAt"/>.</summary>
        private static FrameTxPrefixSimulator EvmFrameTxPrefixSimulator(IWorldState state, ISpecProvider specProvider, Func<BlockHeader> stateAt)
        {
            EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(specProvider), specProvider, LimboLogs.Instance);
            ITransactionProcessor processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, specProvider, state, virtualMachine, new EthereumCodeInfoRepository(state), LimboLogs.Instance);
            IReadOnlyTxProcessorSource source = Substitute.For<IReadOnlyTxProcessorSource>();
            source.TryBuild(Arg.Any<BlockHeader>(), out Arg.Any<IReadOnlyTxProcessingScope?>())
                .Returns(call => call.Succeed(1, new WorldStateProcessingScope(processor, state, state.BeginScope(stateAt()))));
            IReadOnlyTxProcessingEnvFactory envFactory = Substitute.For<IReadOnlyTxProcessingEnvFactory>();
            envFactory.Create().Returns(source);
            IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
            blockFinder.Head.Returns(Build.A.Block.WithNumber(1).WithBaseFeePerGas(0).WithGasLimit(30_000_000).TestObject);
            return new FrameTxPrefixSimulator(envFactory, blockFinder, specProvider,
                new TxPoolConfig { FrameTxSimulationTimeoutMs = 0, FrameTxSimulationBudgetPerHeadMs = int.MaxValue }, LimboLogs.Instance);
        }

        /// <remarks>Closes the world-state scope it was opened over on the thread that disposes it, the simulating one.</remarks>
        private sealed class WorldStateProcessingScope(ITransactionProcessor transactionProcessor, IWorldState worldState, IDisposable closer) : IReadOnlyTxProcessingScope
        {
            public ITransactionProcessor TransactionProcessor => transactionProcessor;
            public IWorldState WorldState => worldState;
            public void Dispose() => closer.Dispose();
        }

        [Test]
        public async Task Revalidation_leaves_an_unresolved_payer_as_admitted()
        {
            // Admitted without a payer it holds no reservation, so there is nothing to move and nothing unsafe
            // about leaving it: evicting would drop a transaction that has become better attributed, not worse.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Undecided("simulator unavailable"));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressF));
            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(first);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                Assert.That(Pooled(tx)!.PayerAddress, Is.Null, "the record is left exactly as admission wrote it");
            }

            // The payer was indexed even though it was not recorded, so a head touching only it revalidates.
            simulator.ClearReceivedCalls();
            SimulatesAs(simulator, FrameTxSimulationResult.Reject("the payer revoked its approval"));
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
            await RaiseBlockAddedToMainAndWaitForNewHead(second);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "the resolved payer must be a tracked dependency");
        }

        // Block.AccountChanges is a touched set, so any block running an expiry-bearing frame transaction names
        // the verifier; indexing it would make every such block collect the whole expiring population.
        [Test]
        public async Task Revalidation_ignores_a_block_that_only_touched_the_expiry_verifier()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, deadline: 9_000_000);
            Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // A sequential baseline first, so the following change list is trusted as complete.
            Block parent = Build.A.Block.WithNumber(1).TestObject;
            parent.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
            await RaiseBlockAddedToMainAndWaitForNewHead(parent);
            simulator.ClearReceivedCalls();

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("prefix reverts"));
            Block block = Build.A.Block.WithNumber(2).WithParent(parent).TestObject;
            block.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { Eip8141Constants.ExpiryVerifierAddress };
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "the verifier is not a tracked dependency");
                simulator.DidNotReceive().Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
            }
        }

        [Test]
        public async Task Revalidation_timed_out_by_the_prefix_is_not_requeued()
        {
            // A timeout is the prefix's own wall clock, not a bound this node spent, so re-queueing it would
            // have it reclaim the per-head budget on every head with nothing to break the loop.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            _txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None);

            SimulatesAs(simulator, FrameTxSimulationResult.RejectTimedOut("timed out"));
            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(first);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "a timeout must not evict");

            // A head touching nothing it depends on, so only a carried deferral could bring it back.
            simulator.ClearReceivedCalls();
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
            await RaiseBlockAddedToMainAndWaitForNewHead(second);

            simulator.DidNotReceive().Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
        }

        [Test]
        public async Task Revalidation_deferred_by_an_admission_bound_is_retried_on_a_later_head()
        {
            // A bound this node spent judges nothing, so the transaction has to stay queued: a one-off
            // change leaves no later head whose change list would mention its dependencies again.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            _txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None);

            SimulatesAs(simulator, FrameTxSimulationResult.RejectIndeterminate("budget exhausted"));
            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(first);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1), "an admission bound must not evict");

            // The next head touches nothing this transaction depends on, so only the carried-forward
            // deferral can bring it back to the simulator.
            SimulatesAs(simulator, FrameTxSimulationResult.Reject("prefix reverts"));
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
            await RaiseBlockAddedToMainAndWaitForNewHead(second);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "the deferred revalidation must be retried");
        }

        [Test]
        public async Task Revalidation_deferred_by_an_admission_bound_spends_no_width()
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxWidthEnabled = true, FrameTxRevalidationDeferralBudget = 4 },
                KeyedNonceSpecProvider(), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Transaction first = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)1]);
            Transaction second = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2]);
            UInt256 charge = WidthChargeOf(second);
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(first).TestObject, [new TxReceipt { GasUsed = (ulong)(charge * 2) }]);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(first, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(second, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            SimulatesAs(simulator, FrameTxSimulationResult.RejectIndeterminate("budget exhausted"));
            Block head = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);
            head = Build.A.Block.WithNumber(2).WithParent(head).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);

            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            head = Build.A.Block.WithNumber(3).WithParent(head).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2));
        }

        [Test]
        public async Task Revalidation_short_of_width_keeps_only_the_admitted_baseline([Values] bool reversed, [Values] bool baselineLeft)
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxWidthEnabled = true }, KeyedNonceSpecProvider(), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Transaction[] txs =
            [
                SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)1]),
                SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2]),
            ];
            if (reversed) Array.Reverse(txs);
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(txs[0]).TestObject, [new TxReceipt { GasUsed = (ulong)WidthChargeOf(txs[1]) }]);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(txs[0], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(txs[1], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            if (baselineLeft) Assert.That(_txPool.RemoveTransaction(txs[0].Hash), Is.True);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            Assert.That(_txPool.GetPendingTransactions().Select(static tx => tx.Hash), Is.EqualTo(baselineLeft ? Array.Empty<Hash256>() : new[] { txs[0].Hash }));
        }

        [Test]
        public void Disallowed_replacement_spends_no_width()
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxWidthEnabled = true }, KeyedNonceSpecProvider(), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Transaction baseline = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)1]);
            Transaction additional = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2]);
            Transaction underbid = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2], feePerGas: 1.GWei + 1);
            Transaction bumped = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2], feePerGas: 2.GWei);
            UInt256 earned = WidthChargeOf(additional) + WidthChargeOf(bumped);
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(baseline).TestObject, [new TxReceipt { GasUsed = (ulong)earned }]);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(baseline, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(additional, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(underbid, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.ReplacementNotAllowed));
            Assert.That(_txPool.SubmitTx(bumped, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        [Test]
        public void Additional_admission_below_the_next_base_fee_spends_no_width()
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            _blockTree.Head = Build.A.Block.WithNumber(10000000 - 1).WithBaseFeePerGas(2.GWei).WithGasLimit(30_000_000).WithGasUsed(0).TestObject;
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxWidthEnabled = true }, KeyedNonceSpecProvider(), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            UInt256 nextBaseFee = BaseFeeCalculator.Calculate(_blockTree.Head.Header, KeyedNonceSpecProvider().GenesisSpec);

            Transaction baseline = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)1], feePerGas: 2.GWei);
            Transaction belowNextBaseFee = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2], feePerGas: nextBaseFee - 1);
            Transaction atNextBaseFee = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2], feePerGas: nextBaseFee);
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(baseline).TestObject, [new TxReceipt { GasUsed = (ulong)WidthChargeOf(atNextBaseFee) }]);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(nextBaseFee, Is.LessThan(2.GWei), "the child block's base fee, not the head's, is the boundary");
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(baseline, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(belowNextBaseFee, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FeeTooLow));
            Assert.That(_txPool.SubmitTx(atNextBaseFee, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted), "the refused admission spent no width");
        }

        [Test]
        public void Admission_rejected_after_the_payer_reservation_releases_it([Values] bool overlapping)
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxWidthEnabled = true }, KeyedNonceSpecProvider(), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            Transaction baseline = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)1]);
            Transaction rejected = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: overlapping ? [(UInt256)1, (UInt256)2] : [(UInt256)2]);
            Transaction additional = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)3]);
            EnsureSenderBalance(TestItem.AddressD, KeyedMaxCostOf(baseline) + KeyedMaxCostOf(rejected) + KeyedMaxCostOf(additional) - 1);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(baseline, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(rejected, TxHandlingOptions.None), Is.EqualTo(overlapping ? AcceptTxResult.KeyedNonceOverlap : AcceptTxResult.WidthUnmet));
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(baseline).TestObject, [new TxReceipt { GasUsed = (ulong)WidthChargeOf(additional) }]);

            Assert.That(_txPool.SubmitTx(additional, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted), "the refused admission holds no payer exposure");

            static UInt256 KeyedMaxCostOf(Transaction tx)
            {
                tx.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx);
                Assert.That(FrameTxValidation.TryCalculateMaxCost(tx, KeyedNonceSpecProvider().GenesisSpec, out UInt256 maxCost), Is.True);
                return maxCost;
            }
        }

        // Each carried deferral costs a simulation under the head write lock, so an unbounded carry lets a
        // backlog the per-head budget cannot clear hold that lock for the whole budget on every later head.
        [TestCase(0, 1)]
        [TestCase(1, 2)]
        [TestCase(2, 3)]
        public async Task Revalidation_is_deferred_across_at_most_the_configured_number_of_heads(int budget, int expectedSimulations)
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxRevalidationDeferralBudget = budget },
                new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None);
            SimulatesAs(simulator, FrameTxSimulationResult.RejectIndeterminate("budget exhausted"));
            simulator.ClearReceivedCalls();

            // The first head collects everything; the rest touch nothing this transaction depends on, so only
            // a carried deferral can bring it back to the simulator.
            Block head = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);
            for (int number = 2; number <= 5; number++)
            {
                head = Build.A.Block.WithNumber(number).WithParent(head).TestObject;
                head.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
                await RaiseBlockAddedToMainAndWaitForNewHead(head);
            }

            simulator.Received(expectedSimulations).Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1),
                "an exhausted deferral budget leaves the transaction pending and unjudged, it does not evict");
        }

        // The budget counts consecutive heads: a head that revalidates without re-deferring clears the count, so
        // a block naming the transaction's dependencies re-arms it rather than leaving it permanently unjudged.
        [Test]
        public async Task Deferral_budget_is_rearmed_by_a_revalidation_the_carry_did_not_queue()
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxRevalidationDeferralBudget = 1 },
                new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None);
            SimulatesAs(simulator, FrameTxSimulationResult.RejectIndeterminate("budget exhausted"));
            simulator.ClearReceivedCalls();

            // A head with no change list revalidates everything, so it stands in for a block naming the
            // transaction's dependencies; the rest touch nothing it depends on.
            Block head = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(head);
            for (int number = 2; number <= 6; number++)
            {
                head = Build.A.Block.WithNumber(number).WithParent(head).TestObject;
                // Head 4 re-collects the transaction; heads 2, 3, 5 and 6 can only reach it through the carry.
                if (number != 4) head.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
                await RaiseBlockAddedToMainAndWaitForNewHead(head);
            }

            // Heads 1 and 2, then the budget is spent; heads 4 and 5 again once head 4 re-armed it. A budget
            // counted over the transaction's whole residency instead would have stopped at three.
            simulator.Received(4).Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
        }

        [Test]
        public async Task Frame_transaction_survives_a_simulation_that_failed_on_a_resource_bound()
        {
            // An exhausted budget says nothing about validity, so it must not turn into a mass eviction.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            _txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None);

            SimulatesAs(simulator, FrameTxSimulationResult.RejectIndeterminate("budget exhausted"));
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
        }

        [Test]
        public async Task Revalidation_eviction_releases_the_payer_reservation()
        {
            // A leaked reservation would be permanent: the sponsor could never fund another frame tx.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);

            Transaction evicted = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Transaction next = SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD);
            // Exactly one transaction's worth, or a leaked reservation could not refuse the second one.
            Assert.That(FrameTxValidation.TryCalculateMaxCost(next, Eip8141Prototype.Instance, out UInt256 oneTx), Is.True);
            EnsureSenderBalance(TestItem.AddressD, oneTx);

            _txPool!.SubmitTx(evicted, TxHandlingOptions.None);

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("prefix reverts"));
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            Assert.That(_txPool.SubmitTx(next, TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted), "the evicted transaction must have released its sponsor reservation");
        }

        [Test]
        public async Task Revalidation_does_not_reindex_a_transaction_evicted_while_its_prefix_simulated()
        {
            // Block production evicts without the head lock, so the removal can land while the head loop is
            // inside the simulation. Re-indexing the accepted result would leave a dependency entry behind a
            // transaction the pool no longer holds, and no later head removes it.
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>()).Returns(FrameTxSimulationResult.Accept(TestItem.AddressD));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // Stands in for the concurrent eviction, pinned to the one interleaving that matters: it lands
            // after the sweep read the transaction and before the accepted result is indexed.
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(_ =>
                {
                    _txPool.EvictTransaction(tx);
                    return FrameTxSimulationResult.Accept(TestItem.AddressD);
                });
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "the eviction must have taken, or nothing was raced");
                Assert.That(TrackedFrameTxDependencies(), Is.Zero, "the finished simulation must not recreate the removed entry");
            }
        }

        [TestCase(true, true, 2)]
        [TestCase(true, false, 3)]
        [TestCase(false, true, 1)]
        [TestCase(false, false, 1)]
        public void Gossiped_frame_tx_whose_simulation_yielded_is_refetchable_once_per_request(bool yielded, bool announced, int expectedSimulations)
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(yielded
                ? FrameTxSimulationResult.RejectYielded("validation-prefix simulation preempted")
                : FrameTxSimulationResult.RejectIndeterminate("budget exhausted"));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            IMessageHandler<PooledTransactionRequestMessage> peer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();
            if (announced) Assert.That(_txPool!.NotifyAboutTx(FrameTxHash.GetFullHash(tx), peer), Is.EqualTo(AnnounceResult.RequestRequired));

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FrameSimulationDeferred));
#pragma warning restore NUnit2045
            Hash256 knownHash = FrameTxHash.GetFullHash(tx);
            Assert.That(_txPool.IsKnown(knownHash), Is.EqualTo(!(yielded && announced)));
            if (yielded && !announced)
            {
                // The push was not requested, so it owes nothing until a later announcement makes the one request.
                IMessageHandler<PooledTransactionRequestMessage> laterPeer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
                Assert.That(_txPool.NotifyAboutTx(FrameTxHash.GetFullHash(tx), peer), Is.EqualTo(AnnounceResult.RequestRequired));
#pragma warning restore NUnit2045
                Assert.That(_txPool.NotifyAboutTx(FrameTxHash.GetFullHash(tx), laterPeer), Is.EqualTo(AnnounceResult.Delayed));
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FrameSimulationDeferred));
                Assert.That(_txPool.IsKnown(knownHash), Is.False);
            }

            for (int resend = 0; resend < 3; resend++)
            {
                _txPool.SubmitTx(tx, TxHandlingOptions.None);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(simulator.ReceivedCalls().Count(static c => c.GetMethodInfo().Name == nameof(IFrameTxPrefixSimulator.Simulate)),
                    Is.EqualTo(expectedSimulations));
                Assert.That(_txPool.IsKnown(knownHash), Is.True);
                Assert.That(_txPool.NotifyAboutTx(FrameTxHash.GetFullHash(tx), peer), Is.EqualTo(AnnounceResult.Delayed));
            }
        }

        // Asserts against the shared preemption counter, so it runs from TxPoolProcessWideStateTests.
        internal void AssertGossipedFrameTxWhoseSignatureVerificationYieldedIsRefetchableOncePerRequest(bool announced, int expectedYields)
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            Transaction tx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null);
            // The first claim evaluated is never preempted and a held claim is not evaluated again, so three proof frames
            // leave the retry a claim to yield on.
            tx.Frames = [FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1), FrameTxTestFrames.DigestProof(TestItem.PrivateKeyC, 2),
                FrameTxTestFrames.DigestProof(TestItem.PrivateKeyD, 3), .. tx.Frames!];
            tx.Hash = tx.CalculateHash();
            IMessageHandler<PooledTransactionRequestMessage> peer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();
            if (announced) Assert.That(_txPool.NotifyAboutTx(FrameTxHash.GetFullHash(tx), peer), Is.EqualTo(AnnounceResult.RequestRequired));
            long before = Metrics.FrameTxProofVerificationsPreempted;
            _blockProcessing.IsProcessingBlock = true;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FrameSimulationDeferred));
#pragma warning restore NUnit2045
            Assert.That(_txPool.IsKnown(FrameTxHash.GetFullHash(tx)), Is.EqualTo(!announced));
            for (int resend = 0; resend < 3; resend++)
            {
                _txPool.SubmitTx(tx, TxHandlingOptions.None);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Metrics.FrameTxProofVerificationsPreempted - before, Is.EqualTo(expectedYields));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
                Assert.That(_txPool.IsKnown(FrameTxHash.GetFullHash(tx)), Is.True);
                // A yielded push waits for its first announcement to refetch it; an announced one spent its retry.
                Assert.That(_txPool.NotifyAboutTx(FrameTxHash.GetFullHash(tx), peer), Is.EqualTo(announced ? AnnounceResult.Delayed : AnnounceResult.RequestRequired));
            }
        }

        internal void AssertValidCopyAfterAYieldedBadProofTwinIsAccepted()
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            Transaction valid = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null);
            Transaction badTwin = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null);
            TxFrame validProof = FrameTxTestFrames.DigestProof(TestItem.PrivateKeyD, 3);
            byte[] digest = new byte[Hash256.Size];
            digest[31] = 3;
            TxFrame badProof = FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress, TestItem.PrivateKeyD.Address.Bytes, digest,
                new byte[validProof.Proof.Length], FrameTxTestFrames.Secp256k1ProofGas);
            TxFrame[] head = [FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1), FrameTxTestFrames.DigestProof(TestItem.PrivateKeyC, 2)];
            valid.Frames = [.. head, validProof, .. valid.Frames!];
            badTwin.Frames = [.. head, badProof, .. badTwin.Frames!];
            valid.Hash = valid.CalculateHash();
            badTwin.Hash = badTwin.CalculateHash();
            _blockProcessing.IsProcessingBlock = true;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(badTwin, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FrameSimulationDeferred));
#pragma warning restore NUnit2045
            _blockProcessing.IsProcessingBlock = false;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(badTwin.Hash, Is.EqualTo(valid.Hash));
                Assert.That(_txPool.IsKnown(FrameTxHash.GetFullHash(badTwin)), Is.True);
                Assert.That(_txPool.SubmitTx(valid, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        [Test]
        public void Repushed_frame_tx_whose_simulation_yielded_is_not_simulated_again()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.RejectYielded("validation-prefix simulation preempted"));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);

            Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.FrameSimulationDeferred));
            for (int resend = 0; resend < 3; resend++)
            {
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.AlreadyKnown));
            }

            // eth/68 pushes to several peers, so resends can arrive before the first announcement: they must not
            // consume the entry that announcement claims.
            IMessageHandler<PooledTransactionRequestMessage> peer = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(simulator.ReceivedCalls().Count(static c => c.GetMethodInfo().Name == nameof(IFrameTxPrefixSimulator.Simulate)), Is.EqualTo(1));
                Assert.That(_txPool.NotifyAboutTx(FrameTxHash.GetFullHash(tx), peer), Is.EqualTo(AnnounceResult.RequestRequired));
            }
        }

        [Test]
        public async Task Locally_unsent_transaction_retries_through_the_original_announcer()
        {
            _txPool = CreatePool();
            FieldInfo retryField = typeof(TxPool).GetField("_retryCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await ((RetryCache<PooledTransactionRequestMessage, ValueHash256>)retryField.GetValue(_txPool)!).DisposeAsync();
            ManualTimeProvider clock = new();
            RetryCache<PooledTransactionRequestMessage, ValueHash256> cache = new(LimboLogs.Instance, clock, timeoutMs: 500);
            retryField.SetValue(_txPool, cache);
            IMessageHandler<PooledTransactionRequestMessage> source = Substitute.For<IMessageHandler<PooledTransactionRequestMessage>>();
            ValueHash256 hash = TestItem.KeccakA.ValueHash256;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.NotifyAboutTx(in hash, source), Is.EqualTo(AnnounceResult.RequestRequired));
                Assert.That(_txPool.TryDeferTransactionRequest(in hash, source), Is.True);
                Assert.That(_txPool.NotifyAboutTx(in hash, source), Is.EqualTo(AnnounceResult.Delayed));
            }

            clock.Advance(TimeSpan.FromMilliseconds(500));
            cache.ProcessRetryTick();
            source.Received(1).HandleMessage(Arg.Is<PooledTransactionRequestMessage>(request => request.TxHash == hash));
            cache.Received(in hash);
            Assert.That(_txPool.TryDeferTransactionRequest(in hash, source), Is.False);
        }

        // Asserts against the shared preemption counter, so it runs from TxPoolProcessWideStateTests.
        internal async Task AssertFrameTxReaddedFromAReorgDuringBlockWorkIsNotDeferred()
        {
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            Transaction tx = BuildFrameTx(nonce: 0, TestItem.PrivateKeyA.Address, deadline: null);
            // Two proof frames: only a claim after the first can yield, so this tx would be deferred if gossiped now.
            tx.Frames = [FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1), FrameTxTestFrames.DigestProof(TestItem.PrivateKeyC, 2), .. tx.Frames!];
            tx.Hash = tx.CalculateHash();
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block blockA = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockA);
            Assert.That(_txPool.TryGetPendingTransaction(tx.Hash!, out _), Is.False, "the included tx must have left the pool");

            long before = Metrics.FrameTxProofVerificationsPreempted;
            _blockProcessing.IsProcessingBlock = true;
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject, blockA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(tx.Hash!, out _), Is.True,
                    "a re-added tx has no peer to refetch it from, so block work must not defer it");
                Assert.That(Metrics.FrameTxProofVerificationsPreempted, Is.EqualTo(before));
            }
        }

        private int TrackedFrameTxDependencies() => ((FrameTxDependencyIndex)typeof(TxPool)
            .GetField("_frameDependencies", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_txPool)!).Count;

        [Test]
        public async Task Revalidation_eviction_leaves_the_transaction_resubmittable()
        {
            // Unlike expiry, invalidity against a head reverses, so the hash must not stay in the cache.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            _txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None);

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("payer over its exposure"));
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None),
                Is.EqualTo(AcceptTxResult.Accepted), "the same transaction must be admissible once its payer is solvent again");
        }

        [Test]
        public async Task Revalidation_tracks_a_delegation_installed_after_admission([Values] bool redelegatedBeforeTimeout)
        {
            // The delegate is a head-state snapshot, so a sender that delegates after admission must be
            // re-indexed or the account whose code its prefix runs stops being watched.
            FrameTxCodeDependency? previous = redelegatedBeforeTimeout ? new(TestItem.AddressB, TestItem.KeccakA) : null;
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD, senderDelegate: previous));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            if (redelegatedBeforeTimeout) _stateProvider.InsertCode([.. Eip7702Constants.DelegationHeader, .. TestItem.AddressB.Bytes], TestItem.AddressA);
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            if (redelegatedBeforeTimeout) SimulatesAs(simulator, FrameTxSimulationResult.RejectTimedOut("timed out"));
            simulator.ClearReceivedCalls();

            byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressC.Bytes];
            _stateProvider.InsertCode(TestItem.PrivateKeyA.Address, delegation, Eip8141Prototype.Instance);
            Block delegating = Build.A.Block.WithNumber(1).TestObject;
            delegating.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.PrivateKeyA.Address };
            await RaiseBlockAddedToMainAndWaitForNewHead(delegating);
            simulator.ReceivedWithAnyArgs(1).Simulate(Arg.Any<Transaction>());
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));

            // Only the delegate moves now: without the re-index the transaction would not be revalidated.
            _stateProvider.InsertCode([(byte)Instruction.STOP], TestItem.AddressC);
            SimulatesAs(simulator, FrameTxSimulationResult.Reject("delegate code changed"));
            Block delegateChanged = Build.A.Block.WithNumber(2).WithParent(delegating).TestObject;
            delegateChanged.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressC };
            await RaiseBlockAddedToMainAndWaitForNewHead(delegateChanged);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
        }

        [Test]
        public async Task Keystore_change_revalidates_only_senders_on_the_default_code([Values] bool onDefaultCode)
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            if (onDefaultCode)
            {
                _stateProvider.InsertCode(TestItem.PrivateKeyA.Address, Eip7851Constants.CreateEcdsaDisabledDelegation(Eip8141Constants.DefaultAccountAddress), Eip8141Prototype.Instance);
            }

            Assert.That(_txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block parent = Build.A.Block.WithNumber(1).TestObject;
            parent.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
            await RaiseBlockAddedToMainAndWaitForNewHead(parent);

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("keystore row cleared"));
            Block keyCleared = Build.A.Block.WithNumber(2).WithParent(parent).TestObject;
            keyCleared.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { Eip8141Constants.KeystoreAddress };
            await RaiseBlockAddedToMainAndWaitForNewHead(keyCleared);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(onDefaultCode ? 0 : 1));
        }

        [Test]
        public async Task Keystore_change_revalidates_a_sender_that_became_keyed_after_admission()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            _stateProvider.InsertCode(TestItem.PrivateKeyA.Address, Eip7851Constants.CreateEcdsaDisabledDelegation(Eip8141Constants.DefaultAccountAddress), Eip8141Prototype.Instance);
            Block migrating = Build.A.Block.WithNumber(1).TestObject;
            migrating.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.PrivateKeyA.Address };
            await RaiseBlockAddedToMainAndWaitForNewHead(migrating);

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("keystore row removed"));
            Block keyRemoved = Build.A.Block.WithNumber(2).WithParent(migrating).TestObject;
            keyRemoved.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { Eip8141Constants.KeystoreAddress };
            await RaiseBlockAddedToMainAndWaitForNewHead(keyRemoved);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
        }

        [TestCase(true, true, true)]
        [TestCase(false, true, true)]
        [TestCase(true, false, false)]
        [TestCase(false, false, false)]
        public async Task Keystore_change_revalidates_a_transaction_whose_last_simulation_made_a_keystore_call(bool atAdmission, bool afterResimulation, bool evicted)
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD, madeKeystoreCall: atAdmission));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD, madeKeystoreCall: afterResimulation));
            Block senderChanged = Build.A.Block.WithNumber(1).TestObject;
            senderChanged.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.PrivateKeyA.Address };
            await RaiseBlockAddedToMainAndWaitForNewHead(senderChanged);

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("keystore row removed"));
            Block rowRemoved = Build.A.Block.WithNumber(2).WithParent(senderChanged).TestObject;
            rowRemoved.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { Eip8141Constants.KeystoreAddress };
            await RaiseBlockAddedToMainAndWaitForNewHead(rowRemoved);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(evicted ? 0 : 1));
            if (!evicted) return;

            simulator.ClearReceivedCalls();
            Block nextRowRemoved = Build.A.Block.WithNumber(3).WithParent(rowRemoved).TestObject;
            nextRowRemoved.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { Eip8141Constants.KeystoreAddress };
            await RaiseBlockAddedToMainAndWaitForNewHead(nextRowRemoved);

            simulator.DidNotReceiveWithAnyArgs().Simulate(Arg.Any<Transaction>());
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        public async Task Keystore_change_revalidates_a_deploy_frame_transaction_whose_initcode_called_the_keystore(bool madeKeystoreCall, bool timeOut)
        {
            byte[] initCode = [(byte)Instruction.STOP];
            Address deployed = ContractAddress.From(Eip8141Constants.Eip7997FactoryAddress, new byte[32], initCode);
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(deployed, madeKeystoreCall: madeKeystoreCall));
            EnsureSenderBalance(deployed, UInt256.MaxValue);
            Transaction tx = new()
            {
                Type = TxType.FrameTx,
                ChainId = _specProvider.ChainId,
                Nonce = 0,
                SenderAddress = deployed,
                Frames =
                [
                    new TxFrame(FrameMode.Default, FrameFlags.None, Eip8141Constants.Eip7997FactoryAddress, executionGasLimit: 100_000, stateGasLimit: 100_000, UInt256.Zero, (byte[])[.. new byte[32], .. initCode]),
                    new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>()),
                ],
                GasLimit = 1_000_000,
                GasPrice = 1.GWei,
                DecodedMaxFeePerGas = 1.GWei,
                MaxFee = (UInt256)1_000_000 * 1.GWei,
            };
            tx.Hash = tx.CalculateHash();
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block parent = Build.A.Block.WithNumber(1).TestObject;
            parent.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
            await RaiseBlockAddedToMainAndWaitForNewHead(parent);

            if (timeOut)
            {
                parent = await TimeOutOnSenderChange(simulator, deployed, parent);
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }
            await RejectOnKeystoreChange(simulator, parent);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(madeKeystoreCall ? 0 : 1));
        }

        [Test]
        public async Task Blob_frame_transaction_keeps_its_last_accepted_keystore_dependency_after_a_timeout(
            [Values(BlobsSupportMode.InMemory, BlobsSupportMode.StorageWithReorgs)] BlobsSupportMode mode)
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressF),
                config: new TxPoolConfig { BlobsSupport = mode, FrameTxMaxVerifyGas = 200_000 });
            EnsureSenderBalance(TestItem.AddressF, UInt256.MaxValue);
            MempoolTransaction tx = SponsoredBlobFrameTx(TestItem.PrivateKeyA);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressF, madeKeystoreCall: true));
            Block parent = Build.A.Block.WithNumber(1).TestObject;
            parent.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressA };
            await RaiseBlockAddedToMainAndWaitForNewHead(parent);
            if (mode.IsPersistentStorage()) DropCachedBlobTransactions();

            Block timedOut = await TimeOutOnSenderChange(simulator, TestItem.AddressA, parent);
            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
            await RejectOnKeystoreChange(simulator, timedOut);

            Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.Zero);
        }

        private async Task<Block> TimeOutOnSenderChange(IFrameTxPrefixSimulator simulator, Address sender, Block parent)
        {
            SimulatesAs(simulator, FrameTxSimulationResult.RejectTimedOut("timed out"));
            simulator.ClearReceivedCalls();
            Block changed = Build.A.Block.WithNumber(parent.Number + 1).WithParent(parent).TestObject;
            changed.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { sender };
            await RaiseBlockAddedToMainAndWaitForNewHead(changed);
            simulator.ReceivedWithAnyArgs(1).Simulate(Arg.Any<Transaction>());
            return changed;
        }

        private async Task RejectOnKeystoreChange(IFrameTxPrefixSimulator simulator, Block parent)
        {
            SimulatesAs(simulator, FrameTxSimulationResult.Reject("keystore row changed"));
            Block keystoreChanged = Build.A.Block.WithNumber(parent.Number + 1).WithParent(parent).TestObject;
            keystoreChanged.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { Eip8141Constants.KeystoreAddress };
            await RaiseBlockAddedToMainAndWaitForNewHead(keystoreChanged);
        }

        [Test]
        public async Task Reorg_revalidates_frame_transactions_its_change_list_does_not_mention()
        {
            // A reorg reports the new branch's changes but not what the abandoned one reverted.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            _txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None);

            SimulatesAs(simulator, FrameTxSimulationResult.Reject("prefix reverts"));
            Block block = Build.A.Block.WithNumber(1).TestObject;
            block.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
            await RaiseBlockAddedToMainAndWaitForNewHead(block, Build.A.Block.WithNumber(1).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
        }

        [Test]
        public async Task Frame_transaction_is_not_revalidated_when_the_block_touched_no_tracked_dependency()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            _txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None);

            // A change list is trusted to describe everything that moved only after a sequential baseline.
            Block parent = Build.A.Block.WithNumber(1).TestObject;
            parent.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
            await RaiseBlockAddedToMainAndWaitForNewHead(parent);
            simulator.ClearReceivedCalls();

            Block block = Build.A.Block.WithNumber(2).WithParent(parent).TestObject;
            block.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressF };
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
                simulator.DidNotReceive().Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>());
            }
        }

        [Test]
        public async Task Revalidation_reapplies_the_noncanonical_paymaster_cap(
            [Values] bool gainsCode, [Values] bool simulationIndeterminate, [Values] bool admittedUnresolved)
        {
            FrameTxSimulationResult acceptD = FrameTxSimulationResult.Accept(TestItem.AddressD);
            FrameTxSimulationResult undecided = FrameTxSimulationResult.Undecided("simulator unavailable");
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(admittedUnresolved ? undecided : acceptD);
            Block baseline = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(baseline);
            PrivateKey[] senders = [TestItem.PrivateKeyA, TestItem.PrivateKeyB, TestItem.PrivateKeyC];
            Transaction[] sponsored = new Transaction[senders.Length];
            UInt256 totalCost = UInt256.Zero;
            for (int i = 0; i < senders.Length; i++)
            {
                EnsureSenderBalance(senders[i].Address, UInt256.MaxValue);
                sponsored[i] = SponsoredFrameTx(senders[i], TestItem.PrivateKeyD);
                Assert.That(FrameTxValidation.TryCalculateMaxCost(sponsored[i], Eip8141Prototype.Instance, out UInt256 cost), Is.True);
                totalCost += cost;
            }
            EnsureSenderBalance(TestItem.AddressD, totalCost);
            foreach (Transaction tx in sponsored)
            {
                Assert.That(_txPool!.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            if (gainsCode) _stateProvider.InsertCode([0x60, 0x01, 0x60, 0x00, 0x60, 0x00, 0xaa, 0x00], TestItem.AddressD);
            SimulatesAs(simulator, simulationIndeterminate ? undecided : acceptD);
            Block head = Build.A.Block.WithNumber(2).WithParent(baseline).TestObject;
            head.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressD };
            await RaiseBlockAddedToMainAndWaitForNewHead(head);

            MempoolTransaction[] pending = _txPool!.GetPendingTransactions();
            int expectedCount = gainsCode ? Eip8141Constants.MaxPendingTxsUsingNonCanonicalPaymaster : sponsored.Length;
            Assert.That(pending, Has.Length.EqualTo(expectedCount));
            if (!gainsCode) return;

            SimulatesAs(simulator, acceptD);
            Transaction[] evicted = sponsored.Where(tx => tx.Hash != pending[0].Hash).ToArray();
            Assert.That(_txPool.SubmitTx(evicted[0], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.NonCanonicalPaymasterLimitReached));
            _txPool.RemoveTransaction(pending[0].Hash);
            Assert.That(FrameTxValidation.TryCalculateMaxCost(evicted[1], Eip8141Prototype.Instance, out UInt256 remainingCost), Is.True);
            EnsureSenderBalance(TestItem.AddressD, remainingCost);
            _txPool.ResetAddress(TestItem.AddressD);
            Assert.That(_txPool.SubmitTx(evicted[1], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted),
                "head eviction releases payer exposure and the paymaster slot, leaving the transaction resubmittable");
        }

        [Test]
        public void SubmitTx_FrameTransactions_SharingNonCanonicalPaymaster_BoundByPendingCap_ReleasedOnRemoval()
        {
            // Distinct senders share one code-carrying pay target, so the non-canonical paymaster cap
            // bounds how many of its sponsored transactions may be pending at once.
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));

            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyC.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressD);

            Transaction first = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Transaction second = SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD);
            Transaction third = SponsoredFrameTx(TestItem.PrivateKeyC, TestItem.PrivateKeyD);

            AcceptTxResult firstResult = _txPool!.SubmitTx(first, TxHandlingOptions.PersistentBroadcast);
            AcceptTxResult secondResult = _txPool.SubmitTx(second, TxHandlingOptions.PersistentBroadcast);

            _txPool.RemoveTransaction(first.Hash);
            AcceptTxResult thirdResult = _txPool.SubmitTx(third, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(secondResult, Is.EqualTo(AcceptTxResult.NonCanonicalPaymasterLimitReached));
                Assert.That(thirdResult, Is.EqualTo(AcceptTxResult.Accepted), "removing the first tx freed the paymaster's slot");
            }
        }

        [Test]
        public void SubmitTx_ConcurrentFrameTransactions_SharingNonCanonicalPaymaster_AdmitsOnlyTheCap()
        {
            // Reading the count and then inserting would let every submission observe the same free slot,
            // leaving the sponsor over its cap for as long as the transactions stay pending.
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));

            PrivateKey[] senders = [TestItem.PrivateKeyA, TestItem.PrivateKeyB, TestItem.PrivateKeyC, TestItem.PrivateKeyE, TestItem.PrivateKeyF];
            foreach (PrivateKey sender in senders)
            {
                EnsureSenderBalance(sender.Address, UInt256.MaxValue);
            }

            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressD);

            Transaction[] sponsored = new Transaction[senders.Length];
            for (int i = 0; i < senders.Length; i++)
            {
                sponsored[i] = SponsoredFrameTx(senders[i], TestItem.PrivateKeyD);
            }

            AcceptTxResult[] results = new AcceptTxResult[sponsored.Length];

            Parallel.For(0, sponsored.Length, i => results[i] = _txPool!.SubmitTx(sponsored[i], TxHandlingOptions.PersistentBroadcast));

            int accepted = 0;
            foreach (AcceptTxResult result in results)
            {
                if (result == AcceptTxResult.Accepted)
                {
                    accepted++;
                }
            }

            Assert.That(accepted,
                Is.EqualTo(Eip8141Constants.MaxPendingTxsUsingNonCanonicalPaymaster),
                "concurrent submissions must not admit more than the cap");
        }

        [Test]
        public void SubmitTx_BeyondThePaymasterBaseline_IsAdmittedOnlyAgainstEarnedPaymasterWidth()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithPaymasterWidth(new TestSpecProvider(Eip8141Prototype.Instance), TestItem.PrivateKeyA, TestItem.PrivateKeyB, TestItem.PrivateKeyC, TestItem.PrivateKeyE);
            Transaction baseline = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Transaction additional = SponsoredFrameTx(TestItem.PrivateKeyC, TestItem.PrivateKeyD);

            AcceptTxResult baselineResult = _txPool!.SubmitTx(baseline, TxHandlingOptions.None);
            AcceptTxResult withoutWidth = _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD), TxHandlingOptions.None);
            int simulations = simulator.ReceivedCalls().Count(static c => c.GetMethodInfo().Name == nameof(IFrameTxPrefixSimulator.Simulate));
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(baseline).TestObject, [new TxReceipt { Payer = TestItem.PrivateKeyD.Address, GasUsed = (ulong)WidthChargeOf(additional, Eip8141Prototype.Instance) }]);
            AcceptTxResult withWidth = _txPool.SubmitTx(additional, TxHandlingOptions.None);
            _txPool.RemoveTransaction(additional.Hash);
            AcceptTxResult afterRemoval = _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyE, TestItem.PrivateKeyD), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(baselineResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(withoutWidth, Is.EqualTo(AcceptTxResult.PaymasterWidthUnmet));
                Assert.That(simulations, Is.EqualTo(1), "a paymaster short of width is refused before the prefix is simulated");
                Assert.That(withWidth, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(afterRemoval, Is.EqualTo(AcceptTxResult.PaymasterWidthUnmet), "removal returns no width");
                Assert.That(_frameTxWidthLedger.PaymasterWidth.GetWidth(TestItem.AddressD), Is.EqualTo(UInt256.Zero));
                Assert.That(_frameTxWidthLedger.PaymasterWidth.Count, Is.Zero, "a settled reservation releases the drained paymaster");
            }
        }

        [Test]
        public async Task Revalidation_beyond_the_paymaster_baseline_spends_paymaster_width_until_it_is_gone()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithPaymasterWidth(new TestSpecProvider(Eip8141Prototype.Instance), TestItem.PrivateKeyA, TestItem.PrivateKeyB);
            Transaction baseline = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Transaction additional = SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD);
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(baseline).TestObject, [new TxReceipt { Payer = TestItem.PrivateKeyD.Address, GasUsed = (ulong)(WidthChargeOf(additional, Eip8141Prototype.Instance) * 2) }]);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(baseline, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(additional, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(first);
            int pendingWhileWidthLasts = _txPool.GetPendingTransactionsCount();
            UInt256 widthAfterOneRevalidation = _frameTxWidthLedger.PaymasterWidth.GetWidth(TestItem.AddressD);
            int paymastersHeldAfterOneRevalidation = _frameTxWidthLedger.PaymasterWidth.Count;
            simulator.ClearReceivedCalls();
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressD };
            await RaiseBlockAddedToMainAndWaitForNewHead(second);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(pendingWhileWidthLasts, Is.EqualTo(2), "width, not the pending cap, decides");
                Assert.That(widthAfterOneRevalidation, Is.EqualTo(UInt256.Zero), "the rerun prefix spent the paymaster's charge");
                Assert.That(paymastersHeldAfterOneRevalidation, Is.Zero, "a settled reservation releases the drained paymaster");
                Assert.That(_txPool.GetPendingTransactions().Select(static tx => tx.Hash), Is.EqualTo(new[] { baseline.Hash }), "the baseline survives without width");
                Assert.That(simulator.ReceivedCalls().Count(static c => c.GetMethodInfo().Name == nameof(IFrameTxPrefixSimulator.Simulate)), Is.EqualTo(1), "a paymaster short of width evicts without rerunning the prefix");
            }
        }

        [Test]
        public async Task Revalidation_deferred_by_an_admission_bound_spends_no_paymaster_width()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithPaymasterWidth(new TestSpecProvider(Eip8141Prototype.Instance), TestItem.PrivateKeyA, TestItem.PrivateKeyB);
            Transaction baseline = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Transaction additional = SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD);
            UInt256 charge = WidthChargeOf(additional, Eip8141Prototype.Instance);
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(baseline).TestObject, [new TxReceipt { Payer = TestItem.PrivateKeyD.Address, GasUsed = (ulong)(charge * 2) }]);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(baseline, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(additional, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            SimulatesAs(simulator, FrameTxSimulationResult.RejectIndeterminate("budget exhausted"));
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2));
                Assert.That(_frameTxWidthLedger.PaymasterWidth.GetWidth(TestItem.AddressD), Is.EqualTo(charge));
            }
        }

        [Test]
        public async Task Revalidation_whose_sender_is_drained_during_the_prefix_refunds_the_paymaster()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithPaymasterWidth(KeyedNonceSpecProvider(), TestItem.PrivateKeyA);
            Transaction baseline = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)1]);
            Transaction additional = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2]);
            UInt256 charge = WidthChargeOf(additional);
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(baseline).TestObject, [new TxReceipt { Payer = TestItem.PrivateKeyD.Address, GasUsed = (ulong)(charge * 2) }]);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(baseline, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(additional, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            simulator.Simulate(Arg.Is<Transaction>(tx => tx.Hash == additional.Hash), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(_ =>
                {
                    _frameTxWidthLedger.SenderWidth.TrySpend(TestItem.AddressA, charge);
                    return FrameTxSimulationResult.Accept(TestItem.AddressD);
                });
            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactions().Select(static tx => tx.Hash), Is.EqualTo(new[] { baseline.Hash }));
                Assert.That(_frameTxWidthLedger.SenderWidth.GetWidth(TestItem.AddressA), Is.EqualTo(UInt256.Zero));
                Assert.That(_frameTxWidthLedger.PaymasterWidth.GetWidth(TestItem.AddressD), Is.EqualTo(charge));
            }
        }

        [Test]
        public void SubmitTx_BeyondBothBaselines_WithASenderShortOfWidth_CostsThePaymasterNothing()
        {
            CreatePoolWithPaymasterWidth(KeyedNonceSpecProvider(), TestItem.PrivateKeyA);
            Transaction baseline = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)1]);
            Transaction additional = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2]);
            UInt256 charge = WidthChargeOf(additional);
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD)).TestObject, [new TxReceipt { Payer = TestItem.PrivateKeyD.Address, GasUsed = (ulong)charge }]);
            Assert.That(_txPool!.SubmitTx(baseline, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            AcceptTxResult result = _txPool.SubmitTx(additional, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.WidthUnmet));
                Assert.That(_frameTxWidthLedger.PaymasterWidth.GetWidth(TestItem.AddressD), Is.EqualTo(charge));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }
        }

        [Test]
        public async Task Revalidation_of_a_transaction_sponsored_by_a_target_without_code_spends_no_paymaster_width()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithPaymasterWidth(new TestSpecProvider(Eip8141Prototype.Instance), TestItem.PrivateKeyA, TestItem.PrivateKeyB);
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressE));
            EnsureSenderBalance(TestItem.AddressE, UInt256.MaxValue);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyE), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyE), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2));
        }

        [Test]
        public void SubmitTx_RemovedBeforeItsPaymasterBaselineIsRecorded_LeavesNoBaseline()
        {
            CreatePoolWithPaymasterWidth(new TestSpecProvider(Eip8141Prototype.Instance), TestItem.PrivateKeyA);
            Transaction sponsored = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Thread remover = new(() => _txPool!.RemoveTransaction(sponsored.Hash));
            bool removerQueuedOnThePoolLock = false;
            PendingPool().Inserted += (_, _) =>
            {
                remover.Start();
                removerQueuedOnThePoolLock = SpinWait.SpinUntil(() => remover.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(30));
            };

            AcceptTxResult result = _txPool!.SubmitTx(sponsored, TxHandlingOptions.None);
            remover.Join();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(removerQueuedOnThePoolLock, Is.True);
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero);
                Assert.That(RecordedPaymasterBaselines(), Is.Zero, "a transaction removed ahead of the record must not stay the baseline");
            }
        }

        private Nethermind.TxPool.Collections.TxDistinctSortedPool PendingPool() => (Nethermind.TxPool.Collections.TxDistinctSortedPool)typeof(TxPool)
            .GetField("_transactions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_txPool)!;

        private int RecordedPaymasterBaselines() => ((System.Collections.ICollection)typeof(TxPool)
            .GetField("_paymasterBaselines", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_txPool)!).Count;

        [Test]
        public async Task Paymaster_baseline_that_left_the_pool_is_charged_like_any_other_when_it_returns()
        {
            IFrameTxPrefixSimulator simulator = CreatePoolWithPaymasterWidth(new TestSpecProvider(Eip8141Prototype.Instance), TestItem.PrivateKeyA, TestItem.PrivateKeyB);
            Transaction baseline = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            Transaction additional = SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD);
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(baseline).TestObject, [new TxReceipt { Payer = TestItem.PrivateKeyD.Address, GasUsed = (ulong)(WidthChargeOf(additional, Eip8141Prototype.Instance) * 3) }]);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(baseline, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(additional, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            simulator.Simulate(Arg.Is<Transaction>(tx => tx.Hash == baseline.Hash), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(FrameTxSimulationResult.Reject("prefix reverts"));
            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(first);
            Hash256?[] pendingAfterTheBaselineLeft = _txPool.GetPendingTransactions().Select(static tx => tx.Hash).ToArray();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            AcceptTxResult returned = _txPool.SubmitTx(baseline, TxHandlingOptions.None);
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { TestItem.AddressD };
            await RaiseBlockAddedToMainAndWaitForNewHead(second);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(pendingAfterTheBaselineLeft, Is.EqualTo(new[] { additional.Hash }));
                Assert.That(returned, Is.EqualTo(AcceptTxResult.Accepted), "the last of the width admits it beyond the baseline");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "neither is the baseline, and no width is left to revalidate them");
            }
        }

        [Test]
        [Repeat(20)]
        public void SubmitTx_ConcurrentSponsoredSubmissions_AdmitTheBaselineAndWhatThePaymasterWidthCovers()
        {
            const int submissions = 16;
            const int covered = 3;
            PrivateKey[] senders = TestItem.PrivateKeys.Skip(16).Take(submissions).ToArray();
            IFrameTxPrefixSimulator simulator = CreatePoolWithPaymasterWidth(KeyedNonceSpecProvider(), senders);
            Transaction[] sponsored = senders.Select(sender => SponsoredFrameTx(sender, TestItem.PrivateKeyD, nonceKeys: [(UInt256)1])).ToArray();
            UInt256[] charges = sponsored.Select(static tx => WidthChargeOf(tx)).ToArray();
            UInt256 earned = charges.Max() * covered;
            _frameTxWidthLedger.EarnWidthOnFinalization(Build.A.Block.WithTransactions(sponsored[0]).TestObject, [new TxReceipt { Payer = TestItem.PrivateKeyD.Address, GasUsed = (ulong)earned }]);

            using Barrier start = new(submissions);
            AcceptTxResult[] results = SubmitTogether(start, i => _txPool!.SubmitTx(sponsored[i], TxHandlingOptions.None));

            using (Assert.EnterMultipleScope())
            {
                UInt256 left = _frameTxWidthLedger.PaymasterWidth.GetWidth(TestItem.AddressD);
                UInt256[] acceptedCharges = Enumerable.Range(0, submissions).Where(i => results[i] == AcceptTxResult.Accepted).Select(i => charges[i]).ToArray();
                UInt256 acceptedTotal = acceptedCharges.Aggregate(UInt256.Zero, static (sum, charge) => sum + charge);
                Assert.That(results.Count(static r => r == AcceptTxResult.Accepted), Is.EqualTo(1 + covered));
                Assert.That(results.Count(static r => r == AcceptTxResult.PaymasterWidthUnmet), Is.EqualTo(submissions - 1 - covered));
                Assert.That(_txPool!.GetPendingTransactionsCount(), Is.EqualTo(1 + covered));
                Assert.That(simulator.ReceivedCalls().Count(static c => c.GetMethodInfo().Name == nameof(IFrameTxPrefixSimulator.Simulate)), Is.EqualTo(1 + covered), "paymaster width bounds the prefixes simulated at once");
                Assert.That(left, Is.LessThan(charges.Min()), "no refusal left width that covered it");
                Assert.That(acceptedCharges.Any(baseline => earned - left == acceptedTotal - baseline), Is.True, "every admission but the baseline spent exactly its charge");
            }
        }

        [Test]
        public void SubmitTx_FrameTransaction_RejectedAfterTheCapIsCounted_ReleasesThePaymasterSlot()
        {
            // The cap counts ahead of the filters that resolve the payer, so a rejection there must hand the
            // slot back or the sponsor is locked out for the life of the pool.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Reject("declined"));

            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressD);

            AcceptTxResult rejected = _txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.PersistentBroadcast);

            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            AcceptTxResult afterRelease = _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD), TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rejected, Is.Not.EqualTo(AcceptTxResult.Accepted));
                Assert.That(afterRelease, Is.EqualTo(AcceptTxResult.Accepted), "the refused transaction must have released the slot it counted");
            }
        }

        [Test]
        public async Task Frame_transaction_parked_past_the_cap_gate_holds_the_sponsor_slot_until_it_is_refused()
        {
            // Counting is the reservation, so the slot stays taken for the rest of the filter chain — that
            // hold is what bounds the per-sponsor simulation work — and is handed back once the refusal lands.
            Address sponsor = TestItem.PrivateKeyD.Address;
            using ManualResetEventSlim reachedSimulator = new(false);
            using ManualResetEventSlim releaseSimulator = new(false);

            Transaction doomed = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>())
                .Returns(call =>
                {
                    if (((Transaction)call[0]).Hash != doomed.Hash) return FrameTxSimulationResult.Accept(sponsor);

                    reachedSimulator.Set();
                    releaseSimulator.Wait(TimeSpan.FromSeconds(10));
                    return FrameTxSimulationResult.Reject("declined");
                });

            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0 }, new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyC.Address, UInt256.MaxValue);
            EnsureSenderBalance(sponsor, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], sponsor);

            Task<AcceptTxResult> doomedResult = Task.Run(() => _txPool.SubmitTx(doomed, TxHandlingOptions.None));
            bool reached;
            AcceptTxResult whileHeld;
            AcceptTxResult doomedOutcome = default;
            Exception? drainFailure = null;
            try
            {
                reached = reachedSimulator.Wait(TimeSpan.FromSeconds(10));

                // Submitted while the doomed one is parked past the cap gate and has not been refused yet.
                whileHeld = _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD), TxHandlingOptions.None);
            }
            finally
            {
                // On every path, including a failure above: the events and the pool are disposed when this
                // method returns, so the parked submission has to be let go and drained before that.
                releaseSimulator.Set();
                try
                {
                    doomedOutcome = await doomedResult;
                }
                catch (Exception e)
                {
                    // Stashed rather than thrown: out of a finally it would replace the failure being unwound.
                    drainFailure = e;
                }
            }

            AcceptTxResult afterRelease = _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyC, TestItem.PrivateKeyD), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(reached, Is.True, "the doomed submission never reached the simulator");
                Assert.That(drainFailure, Is.Null, "the parked submission faulted");
                Assert.That(whileHeld, Is.EqualTo(AcceptTxResult.NonCanonicalPaymasterLimitReached),
                    "the slot must stay reserved while the filters that follow the cap gate run");
                Assert.That(doomedOutcome, Is.EqualTo(AcceptTxResult.FrameSimulationFailed));
                Assert.That(afterRelease, Is.EqualTo(AcceptTxResult.Accepted),
                    "the refused submission must have handed the slot back");
            }
        }

        [Test]
        public void Frame_transaction_prefix_simulation_is_told_the_signatures_are_already_verified()
        {
            // Pins the guarantee, not the registration order: whatever the chain looks like, the prefix
            // may only be told "pre-validated" when the signature filter has actually accepted this tx.
            IFrameTxPrefixSimulator simulator = CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));

            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);

            Transaction tx = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD);
            AcceptTxResult result = _txPool!.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                simulator.Received(1).Simulate(tx, proofsPreVerified: true, local: Arg.Any<bool>(), token: Arg.Any<CancellationToken>(), preempt: Arg.Any<Func<bool>>());
            }
        }

        [Test]
        public void Frame_transaction_payer_reservation_is_taken_through_the_pool_and_released_on_removal()
        {
            // With a single pending nonce, a same-nonce replacement is the one shape reaching the exposure
            // gate here.
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));

            Transaction first = SelfPayingFrameTx(nonce: 0, feePerGas: 6);
            Transaction bumped = SelfPayingFrameTx(nonce: 0, feePerGas: 7);
            Transaction afterRelease = SelfPayingFrameTx(nonce: 0, feePerGas: 8);

            // Priced with the gate's own helper: enough for either transaction alone, never for both.
#pragma warning disable NUnit2045 // Keep output variables in the enclosing scope for subsequent checks and actions.
            Assert.That(FrameTxValidation.TryCalculateMaxCost(first, Eip8141Prototype.Instance, out UInt256 firstCost), Is.True);
#pragma warning restore NUnit2045
            Assert.That(FrameTxValidation.TryCalculateMaxCost(bumped, Eip8141Prototype.Instance, out UInt256 bumpedCost), Is.True);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, firstCost + bumpedCost - 1);

            AcceptTxResult firstResult = _txPool.SubmitTx(first, TxHandlingOptions.None);
            // 6 + 7 exceeds the balance, but the bump displaces the incumbent rather than joining it, so
            // the pending set never holds both and the payer's exposure ends at 7.
            AcceptTxResult bumpedResult = _txPool.SubmitTx(bumped, TxHandlingOptions.None);
            // Within the bound but too small a bump to replace: no Removed fires, so only AddCore's
            // explicit release keeps the payer from leaking.
            AcceptTxResult unreplaceableResult = _txPool.SubmitTx(SelfPayingFrameTx(nonce: 0, feePerGas: 6, distinctHash: true), TxHandlingOptions.None);
            _txPool.RemoveTransaction(bumped.Hash);
            AcceptTxResult afterReleaseResult = _txPool.SubmitTx(afterRelease, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(bumpedResult, Is.EqualTo(AcceptTxResult.Accepted), "a fee bump must not be gated on the reservation it displaces");
                Assert.That(unreplaceableResult, Is.EqualTo(AcceptTxResult.ReplacementNotAllowed));
                Assert.That(afterReleaseResult, Is.EqualTo(AcceptTxResult.Accepted), "both the refused replacement and the removed tx must have released");
            }
        }

        [Test]
        public void Frame_transaction_payer_exposure_counts_pending_nonces_above_the_replaced_one()
        {
            // The gate's teeth beyond BalanceTooLowFilter, which sums only nonces below tx.Nonce: here it
            // admits the bump on its own count while the payer's summed pending cost exceeds the balance.
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));

            // Sized off the reservation itself, so a repricing of max_cost moves the balance with it:
            // 3 pending at fee 3 fit within 10, the bump's 3 undiscounted plus its own 7 do not.
            Assert.That(FrameTxValidation.TryCalculateMaxCost(SelfPayingFrameTx(nonce: 0, feePerGas: 1), Eip8141Prototype.Instance, out UInt256 unitCost), Is.True);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, (UInt256)10 * unitCost);

            for (ulong nonce = 0; nonce < 3; nonce++)
            {
                Assert.That(_txPool.SubmitTx(SelfPayingFrameTx(nonce, feePerGas: 3), TxHandlingOptions.None),
                    Is.EqualTo(AcceptTxResult.Accepted), $"pending nonce {nonce} is within the payer's balance");
            }

            // Displacing the nonce-0 tx frees only its 3 of the 9 pending, so the bump is priced at 6 + 7.
            AcceptTxResult overBound = _txPool.SubmitTx(SelfPayingFrameTx(nonce: 0, feePerGas: 7), TxHandlingOptions.None);

            // A self-paying sender's over-exposure is its own insolvency, and reads back as such.
            Assert.That(overBound, Is.EqualTo(AcceptTxResult.InsufficientFunds));
        }

        [Test]
        public void Frame_transaction_replacement_releases_only_the_reservation_it_displaced()
        {
            // Admission adds the bump on top of the incumbent's reservation and leaves the displacement to
            // the pool, so the ledger settles only once the replaced transaction's removal releases it.
            _txPool = CreatePool(null, new TestSpecProvider(Eip8141Prototype.Instance));

            // Priced from the transactions themselves rather than scaled off one of them: the reservation
            // is not linear in the fee, and a balance guessed from a unit cost would not sit on the bound.
            UInt256 balance = MaxCostOf(SelfPayingFrameTx(nonce: 0, feePerGas: 3)) + MaxCostOf(SelfPayingFrameTx(nonce: 1, feePerGas: 2));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, balance);

            Assert.That(_txPool.SubmitTx(SelfPayingFrameTx(nonce: 0, feePerGas: 2), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            AcceptTxResult bump = _txPool.SubmitTx(SelfPayingFrameTx(nonce: 0, feePerGas: 3), TxHandlingOptions.None);

            // The balance leaves room for the bump and one more nonce, and nothing beyond it. Holding the
            // displaced reservation as well would refuse the second nonce.
            AcceptTxResult withinBalance = _txPool.SubmitTx(SelfPayingFrameTx(nonce: 1, feePerGas: 2), TxHandlingOptions.None);
            AcceptTxResult overBalance = _txPool.SubmitTx(SelfPayingFrameTx(nonce: 2, feePerGas: 1), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(bump, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(withinBalance, Is.EqualTo(AcceptTxResult.Accepted), "the displaced reservation must have been released");
                Assert.That(overBalance, Is.EqualTo(AcceptTxResult.InsufficientFunds), "the bound must still bind, or the case above proves nothing");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2), "the bump must have displaced the incumbent rather than joined it");
            }
        }

        [Test]
        public void Frame_transaction_replacement_leaves_its_paymaster_holding_exactly_one_slot()
        {
            // The cap counts the bump before the pool displaces the incumbent, so the sponsor is briefly at
            // two. Settling at anything but one locks it out the moment the survivor leaves.
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));

            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressD);

            Transaction bump = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, feePerGas: 2.GWei);

            AcceptTxResult admitted = _txPool!.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD), TxHandlingOptions.None);
            AcceptTxResult replaced = _txPool.SubmitTx(bump, TxHandlingOptions.None);
            // One pending, so the sponsor is still at the cap: another sender must be turned away.
            AcceptTxResult whileHeld = _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD), TxHandlingOptions.None);

            _txPool.RemoveTransaction(bump.Hash);
            // Repriced so it is a new hash: the one turned away above is remembered as already known.
            AcceptTxResult afterRemoval = _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD, feePerGas: 3.GWei), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(admitted, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(replaced, Is.EqualTo(AcceptTxResult.Accepted), "a fee bump discounts the slot the incumbent holds");
                Assert.That(whileHeld, Is.EqualTo(AcceptTxResult.NonCanonicalPaymasterLimitReached), "the survivor still owes the sponsor a slot");
                Assert.That(afterRemoval, Is.EqualTo(AcceptTxResult.Accepted), "the displaced transaction must not have kept a slot");
            }
        }

        [Test]
        public async Task Frame_transactions_surviving_a_head_leave_both_ledgers_empty_when_drained()
        {
            // Drives the pool's own bookkeeping check, which walks both ledgers per head and is compiled
            // into debug builds only; the release-observable half is that a drained pool re-admits.
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD));

            EnsureSenderBalance(TestItem.PrivateKeyB.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressD);

            // Exactly one self-paying transaction's worth, so a reservation left behind refuses the next one.
            // The varied shape is not the cheaper of the two, so the plain resubmission below fits it.
            Transaction selfPaying = SelfPayingFrameTx(nonce: 0, feePerGas: 2, distinctHash: true);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, MaxCostOf(selfPaying));

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool!.SubmitTx(selfPaying, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD), TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2), "both must still be pending, or the check walked an empty pool");

            foreach (MempoolTransaction pending in _txPool.GetPendingTransactions())
            {
                _txPool.RemoveTransaction(pending.Hash);
            }

            // Both re-priced or re-shaped, since the pool remembers what it has already seen.
            AcceptTxResult resubmitted = _txPool.SubmitTx(SelfPayingFrameTx(nonce: 0, feePerGas: 2), TxHandlingOptions.None);
            AcceptTxResult responsored = _txPool.SubmitTx(SponsoredFrameTx(TestItem.PrivateKeyB, TestItem.PrivateKeyD, feePerGas: 3.GWei), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resubmitted, Is.EqualTo(AcceptTxResult.Accepted), "the payer's whole balance is free again");
                Assert.That(responsored, Is.EqualTo(AcceptTxResult.Accepted), "the sponsor's cap slot is free again");
            }
        }

        private static UInt256 MaxCostOf(Transaction tx)
        {
            Assert.That(FrameTxValidation.TryCalculateMaxCost(tx, Eip8141Prototype.Instance, out UInt256 maxCost), Is.True);
            return maxCost;
        }

        /// <summary>A self_verify frame tx the payer resolver settles natively, so the exposure gate sees a payer.</summary>
        private Transaction SelfPayingFrameTx(ulong nonce, uint feePerGas, bool distinctHash = false, UInt256[]? nonceKeys = null)
        {
            Transaction tx = BuildFrameTx(nonce, TestItem.PrivateKeyA.Address, deadline: null,
                maxPriorityFeePerGas: feePerGas, maxFeePerGas: feePerGas, nonceKeys: nonceKeys);
            // The hash commits the resolved target, so naming the sender would not vary it; the frame gas limit does.
            if (distinctHash)
            {
                int i = Array.FindIndex(tx.Frames!, f => f.Flags == FrameFlags.ApproveExecutionAndPayment);
                Assert.That(i, Is.GreaterThanOrEqualTo(0), "the helper must still build a self_verify frame to vary");
                TxFrame frame = tx.Frames![i];
                Hash256 originalHash = tx.CalculateHash();
                tx.Frames[i] = new TxFrame(frame.Mode, frame.Flags, frame.Target, frame.GasLimit + 1, frame.Value, frame.Data);
                Assert.That(tx.CalculateHash(), Is.Not.EqualTo(originalHash), "the varied transaction must not be the same payload");
            }
            SignFrameTx(tx);
            // As FrameTxDecoder sets it: the frame-gas sum, so the sender-balance filters price below the
            // payer gate and the exposure bound is what binds.
            ulong frameGas = 0;
            foreach (TxFrame frame in tx.Frames!) frameGas += frame.GasLimit;
            tx.GasLimit = frameGas;
            tx.Hash = tx.CalculateHash();
            return tx;
        }
        private Transaction BuildFrameTx(ulong nonce, Address sender, ulong? deadline, UInt256? maxPriorityFeePerGas = null, UInt256? maxFeePerGas = null, ulong verifyGasLimit = 50_000, UInt256[]? nonceKeys = null)
        {
            List<TxFrame> frames =
            [
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: verifyGasLimit, UInt256.Zero, default),
            ];

            if (deadline is not null)
            {
                // An expiry verifier frame may appear only as the first frame (EIP-8141 "Expiry Verifier Frame").
                frames.Insert(0, FrameTxTestFrames.ExpiryAt(deadline.Value, gasLimit: 50_000));
            }

            Transaction tx = new()
            {
                Type = TxType.FrameTx,
                ChainId = _specProvider.ChainId,
                Nonce = nonce,
                SenderAddress = sender,
                Frames = [.. frames],
                NonceKeys = nonceKeys,
                GasLimit = TxGasLimit,
                GasPrice = maxPriorityFeePerGas ?? 1.GWei,
                DecodedMaxFeePerGas = maxFeePerGas ?? 1.GWei,
                MaxFee = (UInt256)TxGasLimit * (maxFeePerGas ?? 1.GWei),
            };
            tx.Hash = tx.CalculateHash();
            return tx;
        }

        [Test]
        public void Frame_transaction_payer_exposure_is_the_max_fee_of_a_keyed_transaction()
        {
            // eth_sendTransaction builds the transaction field by field, so it never reaches the decoder that
            // measures the EIP-8250 nonce-key calldata. The bound is max_fee whatever max_gas the calldata makes,
            // but the pool still measures it for the checks that price max_gas.
            IReleaseSpec spec = new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8250Enabled = true };
            _txPool = CreatePool(null, new TestSpecProvider(spec));
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            Transaction tx = SelfPayingFrameTx(nonce: 0, feePerGas: 3, nonceKeys: [(UInt256)0xbeef]);
            Assert.That(tx.FrameCalldataStats, Is.EqualTo(default((int ZeroBytes, int NonZeroBytes))), "nothing on this path measured it");

            AcceptTxResult result = _txPool.SubmitTx(tx, TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(tx.FrameCalldataStats, Is.Not.EqualTo(default((int ZeroBytes, int NonZeroBytes))), "the pool measured it");
                Assert.That(Pooled(tx)!.PayerExposure, Is.EqualTo(tx.MaxFee));
            }
        }

        [Test]
        public void Frame_transaction_payer_exposure_does_not_discount_a_different_keyed_nonce_domain()
        {
            // EIP-8250: a same-nonce transaction in another nonce-key domain does not compete, so both stay
            // pending and the payer owes both. Discounting it would admit exposure beyond the balance.
            _txPool = CreatePool(null, KeyedNonceSpecProvider());

            // The probe carries no nonce keys, so its max cost does not depend on the EIP-8250 surcharge.
            Assert.That(FrameTxValidation.TryCalculateMaxCost(SelfPayingFrameTx(nonce: 0, feePerGas: 1), Eip8141Prototype.Instance, out UInt256 unitCost), Is.True);
            EnsureSenderBalance(TestItem.PrivateKeyA.Address, (UInt256)4 * unitCost); // fits one at fee 3, not two

            AcceptTxResult first = _txPool.SubmitTx(
                SelfPayingFrameTx(nonce: 0, feePerGas: 3, nonceKeys: [(UInt256)0]), TxHandlingOptions.None);
            AcceptTxResult second = _txPool.SubmitTx(
                SelfPayingFrameTx(nonce: 0, feePerGas: 3, nonceKeys: [(UInt256)0xbeef]), TxHandlingOptions.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(second, Is.EqualTo(AcceptTxResult.InsufficientFunds),
                    "the keyed transaction joins the pending set rather than displacing the account-domain one");
            }
        }

        [Test]
        public void SubmitTx_FrameTransactions_SharingAPaymasterAcrossKeyedNonceDomains_BothCountAgainstTheCap()
        {
            // EIP-8250: two nonce-key domains at one nonce do not compete, so both stay pending and both
            // owe the paymaster a slot. Discounting one against the other would double the cap per sender.
            CreatePoolWithSimulator(FrameTxSimulationResult.Accept(TestItem.AddressD), KeyedNonceSpecProvider());

            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressD);

            Transaction first = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)1]);
            Transaction second = SponsoredFrameTx(TestItem.PrivateKeyA, TestItem.PrivateKeyD, nonceKeys: [(UInt256)2]);

            AcceptTxResult firstResult = _txPool!.SubmitTx(first, TxHandlingOptions.PersistentBroadcast);
            AcceptTxResult secondResult = _txPool.SubmitTx(second, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstResult, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(secondResult, Is.EqualTo(AcceptTxResult.NonCanonicalPaymasterLimitReached),
                    "the second domain joins the pending set rather than displacing the first");
            }
        }

        // An only_verify|pay prefix naming the sponsor: opaque to native resolution, so it is simulated.
        private Transaction SponsoredFrameTx(PrivateKey senderKey, PrivateKey sponsorKey, UInt256[]? nonceKeys = null, ulong? deadline = null, UInt256? feePerGas = null, ulong nonce = 0)
        {
            // An expiry verifier frame may appear only as the first frame after the proof frames (EIP-8141 "Expiry Verifier Frame").
            TxFrame[] frames = deadline is null
                ?
                [
                    new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>()),
                    new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, target: sponsorKey.Address, gasLimit: 0, UInt256.Zero, Array.Empty<byte>()),
                ]
                :
                [
                    FrameTxTestFrames.ExpiryAt(deadline.Value, gasLimit: 50_000),
                    new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>()),
                    new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, target: sponsorKey.Address, gasLimit: 0, UInt256.Zero, Array.Empty<byte>()),
                ];
            Transaction tx = new()
            {
                Type = TxType.FrameTx,
                ChainId = _specProvider.ChainId,
                Nonce = nonce,
                SenderAddress = senderKey.Address,
                NonceKeys = nonceKeys,
                Frames = [FrameTxTestFrames.Secp256k1Proof(senderKey.Address), FrameTxTestFrames.Secp256k1Proof(sponsorKey.Address), .. frames],
                GasLimit = 1_000_000,
                GasPrice = feePerGas ?? 1.GWei,
                DecodedMaxFeePerGas = feePerGas ?? 1.GWei,
                MaxFee = (UInt256)1_000_000 * (feePerGas ?? 1.GWei),
            };
            FrameTxTestFrames.SignSecp256k1(tx, senderKey, proofIndex: 0);
            FrameTxTestFrames.SignSecp256k1(tx, sponsorKey, proofIndex: 1);
            tx.Hash = tx.CalculateHash();
            return tx;
        }

        private const ulong KeyedFrameTxGasLimit = 1_000_000;

        private static ISpecProvider KeyedNonceSpecProvider() =>
            new TestSpecProvider(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8250Enabled = true });

        private static UInt256 WidthChargeOf(Transaction tx, IReleaseSpec? spec = null)
        {
            tx.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx);
            return FrameTxWidthCharge.For(tx, spec ?? KeyedNonceSpecProvider().GenesisSpec, 1000);
        }

        private Transaction BuildKeyedFrameTx(Address sender, UInt256 nonceKey, ulong seq, UInt256 value, UInt256 maxFee)
        {
            Transaction tx = new()
            {
                Type = TxType.FrameTx,
                ChainId = _specProvider.ChainId,
                Nonce = seq,
                SenderAddress = sender,
                NonceKeys = [nonceKey],
                Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, default)],
                GasLimit = KeyedFrameTxGasLimit,
                Value = value,
                GasPrice = maxFee,
                DecodedMaxFeePerGas = maxFee,
                MaxFee = (UInt256)KeyedFrameTxGasLimit * maxFee,
            };
            tx.Hash = tx.CalculateHash();
            return tx;
        }

        /// <summary>A keyed frame tx whose per-gas view clears <paramref name="baseFee"/> while its <c>max_fee</c> is one
        /// wei short of <c>required_max_fee</c> at it, which also prices intrinsic gas.</summary>
        private Transaction BuildBudgetShortKeyedFrameTx(Address sender, UInt256 baseFee)
        {
            Transaction tx = BuildKeyedFrameTx(sender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: baseFee);
            tx.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx);
            FrameTxValidation.TryCalculateGasBudget(tx, KeyedNonceSpecProvider().GenesisSpec, out _, out _, out ulong maxGas);
            tx.MaxFee = (UInt256)maxGas * baseFee - 1;
            tx.Hash = tx.CalculateHash();
            return tx;
        }

        [Test]
        public async Task Over_value_keyed_tx_does_not_dump_a_valid_plain_tx_from_the_same_sender()
        {
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, 100.Ether);

            Transaction plain = Build.A.Transaction
                .WithNonce(0)
                .WithValue(1.Ether)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithGasLimit(21_000)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Assert.That(_txPool.SubmitTx(plain, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey: 0xbeef, seq: 0, value: 10.Ether, maxFee: 10.GWei);
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            EnsureSenderBalance(sender, 5.Ether);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            Assert.That(_txPool.IsKnown(plain.Hash), Is.True,
                "a valid plain transaction must survive an over-value keyed transaction sharing its sender bucket");
        }

        /// <remarks>Feeds <c>eth_getTransactionCount(pending)</c> and the <c>eth_sendTransaction</c> auto-nonce. A keyed
        /// transaction's <c>Nonce</c> is a nonce_seq in its own domain, so counting it hands a wallet a nonce gap.</remarks>
        [TestCase(1, 4ul, 4ul, TestName = "keyed sequence sorting behind the account nonce")]
        [TestCase(1, 0ul, 4ul, TestName = "keyed sequence sorting ahead of the account nonce")]
        [TestCase(3, 0ul, 6ul, TestName = "keyed sequence sorting ahead of a contiguous run")]
        [TestCase(3, 4ul, 6ul, TestName = "keyed sequence sorting inside a contiguous run")]
        [TestCase(3, 5ul, 6ul, TestName = "keyed sequence tying the highest nonce of a contiguous run")]
        public void Pending_nonce_ignores_a_keyed_frame_tx_sharing_the_senders_bucket(int plainCount, ulong keyedSequence, ulong expectedPendingNonce)
        {
            const ulong accountNonce = 3;
            const ulong nonceKey = 1;
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            _stateProvider.CreateAccount(sender, 100.Ether, accountNonce);
            if (keyedSequence > 0)
            {
                _stateProvider.Set(KeyedNonceManager.StorageSlot(sender, nonceKey), (UInt256)keyedSequence);
            }

            for (int i = 0; i < plainCount; i++)
            {
                Transaction plain = Build.A.Transaction
                    .WithNonce(accountNonce + (ulong)i)
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .WithGasLimit(21_000)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
                Assert.That(_txPool.SubmitTx(plain, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey, seq: keyedSequence, value: UInt256.Zero, maxFee: 1.GWei);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045

            // The bucket's tie-break decides whether a keyed entry sorting at a plain nonce is seen before or after
            // it, so a run the keyed entry only interrupts must come out the same either way.
            Assert.That(_txPool.GetLatestPendingNonce(sender), Is.EqualTo(expectedPendingNonce));
        }

        /// <remarks>A keyed frame transaction can make a bucket ready for the full snapshot while providing
        /// nothing the inclusion-list builder can use.</remarks>
        [TestCase(false, TestName = "sender holding only a keyed frame transaction")]
        [TestCase(true, TestName = "sender holding a keyed frame transaction and an ordinary one")]
        public void Non_frame_snapshot_keeps_only_senders_with_an_ordinary_ready_transaction(bool hasOrdinaryTx)
        {
            const ulong accountNonce = 3;
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            _stateProvider.CreateAccount(sender, 100.Ether, accountNonce);

            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: 1.GWei);
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            if (hasOrdinaryTx)
            {
                Transaction plain = Build.A.Transaction
                    .WithNonce(accountNonce)
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .WithGasLimit(21_000)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
                Assert.That(_txPool.SubmitTx(plain, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            Assert.That(_txPool.GetPendingTransactionsBySender(true, UInt256.Zero), Does.ContainKey(new AddressAsKey(sender)));

            IDictionary<AddressAsKey, MempoolTransaction[]> nonFrame = _txPool.GetPendingTransactionsBySenderWithReadyNonFrameTx(UInt256.Zero);

            Assert.That(nonFrame.ContainsKey(sender), Is.EqualTo(hasOrdinaryTx));
            if (hasOrdinaryTx)
            {
                Assert.That(nonFrame[sender], Has.Length.EqualTo(2), "kept buckets include their frame transactions");
            }
        }

        /// <remarks>A frame-only bucket should need no account read; a mixed bucket should need one.</remarks>
        [TestCase(false, 0, TestName = "a frame-only bucket is judged without an account read")]
        [TestCase(true, 1, TestName = "a bucket with an ordinary transaction pays for one")]
        public void Non_frame_snapshot_reads_an_account_only_for_a_non_frame_entry(bool hasOrdinaryTx, int expectedReads)
        {
            ISpecProvider specProvider = KeyedNonceSpecProvider();
            CountingReadOnlyStateProvider counting = new(_stateProvider);
            _txPool = CreatePool(null, specProvider,
                new ChainHeadInfoProvider(new ChainHeadSpecProvider(specProvider, _blockTree), _blockTree, counting, _blockProcessing));
            Address sender = TestItem.PrivateKeyA.Address;
            _stateProvider.CreateAccount(sender, 100.Ether);

            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: 1.GWei);
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            if (hasOrdinaryTx)
            {
                Transaction plain = Build.A.Transaction
                    .WithNonce(0)
                    .WithMaxFeePerGas(1.GWei)
                    .WithMaxPriorityFeePerGas(1.GWei)
                    .WithGasLimit(21_000)
                    .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
                Assert.That(_txPool.SubmitTx(plain, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            _txPool.ResetAddress(sender);
            counting.ResetCounts();

            _txPool.GetPendingTransactionsBySenderWithReadyNonFrameTx(UInt256.Zero);

            Assert.That(counting.AccountReads(sender), Is.EqualTo(expectedReads));
        }

        /// <remarks>Admission sums a sender's keyed and account-domain liabilities against one balance; the
        /// per-head sweep has to price them the same way, or a balance drop leaves both pending and announced.</remarks>
        [TestCase(true, 1, TestName = "the balance covers each alone but not both")]
        [TestCase(false, 2, TestName = "the balance covers both")]
        public async Task Retention_sums_a_senders_keyed_and_account_domain_costs_against_one_balance(bool underfunded, int expectedPending)
        {
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, 100.Ether);

            Transaction plain = Build.A.Transaction
                .WithNonce(0)
                .WithValue(1.Ether)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithGasLimit(21_000)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Assert.That(_txPool.SubmitTx(plain, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey: 0xbeef, seq: 0, value: 1.Ether, maxFee: 1.GWei);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045

            Assert.That(Pooled(keyed)!.PayerExposure, Is.Not.Null, "admission must have recorded the price the sweep reads");
            UInt256 keyedCost = Pooled(keyed)!.PayerExposure!.Value;
            UInt256 plainCost = 1.Ether + 21_000 * 1.GWei;
            EnsureSenderBalance(sender, underfunded ? UInt256.Max(keyedCost, plainCost) : keyedCost + plainCost);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(expectedPending));
        }

        [Test]
        public async Task Keyed_tx_that_can_no_longer_fund_its_gas_is_evicted_and_may_re_enter()
        {
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, 100.Ether);

            UInt256 maxFee = 1.GWei;
            Transaction keyed = BuildKeyedFrameTx(sender, nonceKey: 0xbeef, seq: 0, value: UInt256.Zero, maxFee: maxFee);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(keyed, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));

            // The builder's stand-in gas limit is not the frame-gas sum FrameTxDecoder sets, so the gas-limit
            // product is not what the sweep measures: the threshold is the price admission recorded.
            Assert.That(Pooled(keyed)!.PayerExposure, Is.Not.Null, "admission must have recorded the price the sweep reads");
            EnsureSenderBalance(sender, Pooled(keyed)!.PayerExposure!.Value - UInt256.One);

            await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(0),
                    "a keyed transaction the sender can no longer fund must be evicted, not left pending until block production");
                Assert.That(_txPool.IsKnown(keyed.Hash), Is.False,
                    "the eviction clears the long-term cache so the transaction can re-enter once the balance recovers");
            }
        }

        [Test]
        public void SubmitTx_KeyedNonce_DoesNotPipelineTheNextSequence()
        {
            _txPool = CreatePool(null, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, 100.Ether);

            Transaction current = BuildKeyedFrameTx(sender, nonceKey: 0xbeef, seq: 0, value: UInt256.Zero, maxFee: 1.GWei);
            Assert.That(_txPool.SubmitTx(current, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            Transaction next = BuildKeyedFrameTx(sender, nonceKey: 0xbeef, seq: 1, value: UInt256.Zero, maxFee: 1.GWei);
            AcceptTxResult result = _txPool.SubmitTx(next, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ToString(), Does.Contain(TxPoolErrorMessages.KeyedNonceUnmet),
                    "a keyed sequence past the current one is rejected outright, not queued the way the account nonce lane queues a future successor");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1),
                    "only the current keyed sequence pends, so the keyed lane admits at most one transaction per key per block");
            }
        }

        [TestCase(false, TestName = "overlapping nonce keys pend while MATCHA width is off")]
        [TestCase(true, TestName = "overlapping nonce keys are rejected once MATCHA width is on")]
        public void SubmitTx_KeyedNonceOverlap_IsRejectedOnlyWithWidthEnabled(bool widthEnabled)
        {
            _txPool = CreatePool(new TxPoolConfig { FrameTxWidthEnabled = widthEnabled }, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, 100.Ether);

            Transaction single = BuildKeyedFrameTx(sender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: 1.GWei);
            Transaction overlapping = BuildKeyedFrameTx(sender, nonceKey: 1, seq: 0, value: UInt256.Zero, maxFee: 1.GWei);
            overlapping.NonceKeys = [(UInt256)1, (UInt256)2];
            overlapping.Hash = overlapping.CalculateHash();

            AcceptTxResult first = _txPool.SubmitTx(single, TxHandlingOptions.PersistentBroadcast);
            AcceptTxResult second = _txPool.SubmitTx(overlapping, TxHandlingOptions.PersistentBroadcast);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(second, Is.EqualTo(widthEnabled ? AcceptTxResult.KeyedNonceOverlap : AcceptTxResult.Accepted));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(widthEnabled ? 1 : 2));
            }
        }

        [Test]
        [Repeat(20)]
        public void SubmitTx_ConcurrentKeyedSubmissionsFromOneSender_TakeTheFreeBaselineOnce()
        {
            const int submissions = 16;
            _txPool = CreatePool(new TxPoolConfig { FrameTxWidthEnabled = true }, KeyedNonceSpecProvider());
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, 100.Ether);

            Transaction[] txs = Enumerable.Range(1, submissions)
                .Select(key => BuildKeyedFrameTx(sender, nonceKey: (UInt256)key, seq: 0, value: UInt256.Zero, maxFee: 1.GWei))
                .ToArray();
            using Barrier start = new(submissions);
            AcceptTxResult[] results = SubmitTogether(start, i => _txPool.SubmitTx(txs[i], TxHandlingOptions.PersistentBroadcast));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(results.Count(static r => r == AcceptTxResult.Accepted), Is.EqualTo(1));
                Assert.That(results.Count(static r => r == AcceptTxResult.WidthUnmet), Is.EqualTo(submissions - 1));
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(1));
            }
        }

        /// <summary>Runs one submission per <paramref name="start"/> participant, released together.</summary>
        /// <remarks>On dedicated threads: thread-pool threads parked on the barrier would starve the head and revalidation
        /// loops of every other test in the process for the seconds the pool takes to inject enough threads.</remarks>
        private static AcceptTxResult[] SubmitTogether(Barrier start, Func<int, AcceptTxResult> submit)
        {
            Task<AcceptTxResult>[] submissions = Enumerable.Range(0, start.ParticipantCount).Select(i => RunOnDedicatedThread(() =>
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Not every submitter reached the barrier.");
                return submit(i);
            })).ToArray();
            return Task.WhenAll(submissions).GetAwaiter().GetResult();
        }

        static IEnumerable<(byte[], AcceptTxResult)> CodeCases()
        {
            yield return (new byte[16], AcceptTxResult.SenderIsContract);
            //Delegation code
            yield return ([.. Eip7702Constants.DelegationHeader, .. new byte[20]], AcceptTxResult.Accepted);
            // EIP-7851 ECDSA-disabled delegation
            yield return (Eip7851Constants.CreateEcdsaDisabledDelegation(TestItem.AddressB), AcceptTxResult.SenderIsContract);
        }
        [TestCaseSource(nameof(CodeCases))]
        public void Sender_account_has_delegation_and_normal_code((byte[] code, AcceptTxResult expected) testCase)
        {
            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 30, PersistentBlobStorageSize = 0 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            Transaction testTx = Build.A.Transaction
                .WithNonce(0)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(100_000)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

            EnsureSenderBalance(TestItem.PrivateKeyA.Address, UInt256.MaxValue);

            _stateProvider.InsertCode(TestItem.PrivateKeyA.Address, testCase.code, Prague.Instance);

            AcceptTxResult result = _txPool.SubmitTx(testTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(testCase.expected));
        }

        [Test]
        public async Task Head_that_disables_the_senders_ecdsa_evicts_its_pending_transactions_only_under_eip7851([Values] bool eip7851)
        {
            ISpecProvider specProvider = new TestSpecProvider(new OverridableReleaseSpec(Bogota.Instance) { IsEip7851Enabled = eip7851 });
            _txPool = CreatePool(new TxPoolConfig { Size = 30, PersistentBlobStorageSize = 0 }, specProvider);
            Address sender = TestItem.PrivateKeyA.Address;
            EnsureSenderBalance(sender, UInt256.MaxValue);
            _stateProvider.InsertCode(sender, (byte[])[.. Eip7702Constants.DelegationHeader, .. TestItem.AddressB.Bytes], Bogota.Instance);
            Transaction tx = Build.A.Transaction
                .WithNonce(0)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(100_000)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            Block first = Build.A.Block.WithNumber(1).TestObject;
            await RaiseCanonicalHeadAndWait(first);

            _stateProvider.InsertCode(sender, Eip7851Constants.CreateEcdsaDisabledDelegation(TestItem.AddressB), Bogota.Instance);
            Block second = Build.A.Block.WithNumber(2).WithParent(first).TestObject;
            second.AccountChanges = new ArrayPoolList<AddressAsKey>(1) { sender };
            await RaiseCanonicalHeadAndWait(second);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(eip7851 ? 0 : 1), "pool");
                Assert.That(_txPool.TryGetPendingTransaction(tx.Hash!, out _), Is.EqualTo(!eip7851), "pool or persistent broadcast");
            }
        }

        private static IEnumerable<object> DifferentOrderNonces()
        {
            yield return new object[] { 0UL, 1UL, AcceptTxResult.Accepted, AcceptTxResult.NotCurrentNonceForDelegation };
            yield return new object[] { 2UL, 5UL, AcceptTxResult.NotCurrentNonceForDelegation, AcceptTxResult.NotCurrentNonceForDelegation };
            yield return new object[] { 1UL, 0UL, AcceptTxResult.NotCurrentNonceForDelegation, AcceptTxResult.Accepted };
            yield return new object[] { 5UL, 0UL, AcceptTxResult.NotCurrentNonceForDelegation, AcceptTxResult.Accepted };
        }

        [TestCaseSource(nameof(DifferentOrderNonces))]
        public void Delegated_account_can_only_have_one_tx_with_current_account_nonce(ulong firstNonce, ulong secondNonce, AcceptTxResult firstExpectation, AcceptTxResult secondExpectation)
        {
            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 30, PersistentBlobStorageSize = 0 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            PrivateKey signer = TestItem.PrivateKeyA;
            _stateProvider.CreateAccount(signer.Address, UInt256.MaxValue);
            byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressC.Bytes];
            _stateProvider.InsertCode(signer.Address, delegation.AsMemory(), Prague.Instance);

            Transaction firstTx = Build.A.Transaction
                .WithNonce(firstNonce)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, signer).TestObject;

            AcceptTxResult result = _txPool.SubmitTx(firstTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(firstExpectation));

            Transaction secondTx = Build.A.Transaction
                .WithNonce(secondNonce)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, signer).TestObject;

            result = _txPool.SubmitTx(secondTx, TxHandlingOptions.PersistentBroadcast);

            Assert.That(result, Is.EqualTo(secondExpectation));
        }


        private static readonly object[] NonceAndRemovedCases =
        {
            new object[]{ true, 1UL, AcceptTxResult.Accepted },
            new object[]{ true, 0UL, AcceptTxResult.Accepted},
            new object[]{ false, 0UL, AcceptTxResult.Accepted},
            new object[]{ false, 1UL, AcceptTxResult.NotCurrentNonceForDelegation},
        };

        [TestCaseSource(nameof(NonceAndRemovedCases))]
        public void Tx_with_conflicting_pending_delegation_is_rejected_then_is_accepted_after_delegation_removal(bool withRemoval, ulong secondNonce, AcceptTxResult expected)
        {
            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 30, PersistentBlobStorageSize = 0 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            PrivateKey signer = TestItem.PrivateKeyA;
            PrivateKey sponsor = TestItem.PrivateKeyB;
            _stateProvider.CreateAccount(signer.Address, UInt256.MaxValue);
            _stateProvider.CreateAccount(sponsor.Address, UInt256.MaxValue);

            EthereumEcdsa ecdsa = new(_specProvider.ChainId);

            Transaction firstTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.SetCode)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(100_000)
                .WithAuthorizationCode(ecdsa.Sign(signer, specProvider.ChainId, TestItem.AddressC, 0))
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, sponsor).TestObject;

            AcceptTxResult result = _txPool.SubmitTx(firstTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));

            if (withRemoval)
            {
                _txPool.RemoveTransaction(firstTx.Hash);
            }

            Transaction secondTx = Build.A.Transaction
                .WithNonce(secondNonce)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(12.GWei)
                .WithMaxPriorityFeePerGas(12.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, signer).TestObject;

            result = _txPool.SubmitTx(secondTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(expected));
        }

        [Test]
        public void SetCode_tx_has_authority_with_pending_transaction_is_rejected_then_is_accepted_after_tx_removal([Values] bool withRemoval, [Values] bool sentByAuthority)
        {
            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 30, PersistentBlobStorageSize = 0 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            PrivateKey signer = TestItem.PrivateKeyA;
            PrivateKey sponsor = sentByAuthority ? signer : TestItem.PrivateKeyB;
            _stateProvider.CreateAccount(signer.Address, UInt256.MaxValue);
            _stateProvider.CreateAccount(TestItem.PrivateKeyB.Address, UInt256.MaxValue);

            EthereumEcdsa ecdsa = new(_specProvider.ChainId);

            Transaction firstTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, signer).TestObject;

            AcceptTxResult result = _txPool.SubmitTx(firstTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));

            if (withRemoval)
            {
                _txPool.RemoveTransaction(firstTx.Hash);
            }

            if (!sentByAuthority)
            {
                Transaction sponsorTx = Build.A.Transaction
                    .WithNonce(0)
                    .WithType(TxType.EIP1559)
                    .WithMaxFeePerGas(9.GWei)
                    .WithMaxPriorityFeePerGas(9.GWei)
                    .WithGasLimit(GasCostOf.Transaction)
                    .WithTo(TestItem.AddressB)
                    .SignedAndResolved(_ethereumEcdsa, sponsor).TestObject;
                Assert.That(_txPool.SubmitTx(sponsorTx, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            Transaction secondTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.SetCode)
                .WithMaxFeePerGas(10.GWei)
                .WithMaxPriorityFeePerGas(10.GWei)
                .WithGasLimit(100_000)
                .WithAuthorizationCode(ecdsa.Sign(signer, specProvider.ChainId, TestItem.AddressC, 0))
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, sponsor).TestObject;

            result = _txPool.SubmitTx(secondTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(withRemoval || sentByAuthority ? AcceptTxResult.Accepted : AcceptTxResult.DelegatorHasPendingTx));
        }

        [TestCase(TxType.SetCode, 1, 0ul, true)]
        [TestCase(TxType.EIP1559, 2, 0ul, false)]
        [TestCase(TxType.EIP1559, 1, 1ul, false)]
        public void Self_sponsored_SetCode_tx_replaces_pending_tx_only_when_it_is_the_authority_only_one(TxType pendingTxType, int pendingTxCount, ulong newTxNonce, bool accepted)
        {
            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 30, PersistentBlobStorageSize = 0 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            PrivateKey signer = TestItem.PrivateKeyA;
            _stateProvider.CreateAccount(signer.Address, UInt256.MaxValue);

            EthereumEcdsa ecdsa = new(_specProvider.ChainId);

            Transaction Tx(ulong nonce, TxType type, UInt256 fee)
            {
                TransactionBuilder<Transaction> builder = Build.A.Transaction
                    .WithNonce(nonce)
                    .WithType(type)
                    .WithMaxFeePerGas(fee)
                    .WithMaxPriorityFeePerGas(fee)
                    .WithGasLimit(100_000)
                    .WithTo(TestItem.AddressB);
                if (type == TxType.SetCode)
                {
                    builder = builder.WithAuthorizationCode(ecdsa.Sign(signer, specProvider.ChainId, TestItem.AddressC, nonce + 1));
                }
                return builder.SignedAndResolved(_ethereumEcdsa, signer).TestObject;
            }

            for (int nonce = 0; nonce < pendingTxCount; nonce++)
            {
                Assert.That(_txPool.SubmitTx(Tx((ulong)nonce, pendingTxType, 10.GWei), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            }

            AcceptTxResult result = _txPool.SubmitTx(Tx(newTxNonce, TxType.SetCode, 20.GWei), TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(accepted ? AcceptTxResult.Accepted : AcceptTxResult.DelegatorHasPendingTx));
        }

        [Test]
        public void Tx_is_accepted_if_conflicting_pending_delegation_is_only_local([Values] bool isLocalDelegation)
        {
            // tx pool capacity is only 1. As a first step, we add a transaction named poolTxFiller to fill the transaction pool, but it is not related to the test.
            // Then sending firstTx with delegation which is underpaid if isLocalDelegation is true.
            // when isLocalDelegation is false (not underpaid), tx is added to standard tx pool and secondTx is rejected
            // when isLocalDelegation is true (underpaid), tx is added only to local txs. Expensive secondTx is accepted
            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 1, PersistentBlobStorageSize = 0 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            PrivateKey signer = TestItem.PrivateKeyA;
            PrivateKey sponsor = TestItem.PrivateKeyB;
            _stateProvider.CreateAccount(signer.Address, UInt256.MaxValue);
            _stateProvider.CreateAccount(sponsor.Address, UInt256.MaxValue);

            EthereumEcdsa ecdsa = new(_specProvider.ChainId);

            // filling transaction pool
            _stateProvider.CreateAccount(TestItem.PrivateKeyC.Address, UInt256.MaxValue);
            Transaction poolFillerTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(15.GWei)
                .WithMaxPriorityFeePerGas(15.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyC).TestObject;

            AcceptTxResult result = _txPool.SubmitTx(poolFillerTx, TxHandlingOptions.None);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));

            // should be added only to local txs if isLocalDelegation is true
            Transaction firstTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.SetCode)
                .WithMaxFeePerGas((isLocalDelegation ? 10 : 20).GWei)
                .WithMaxPriorityFeePerGas((isLocalDelegation ? 10 : 20).GWei)
                .WithGasLimit(100_000)
                .WithAuthorizationCode(ecdsa.Sign(signer, specProvider.ChainId, TestItem.AddressC, 0))
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, sponsor).TestObject;

            result = _txPool.SubmitTx(firstTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));

            // should be accepted if pending delegation is only local
            Transaction secondTx = Build.A.Transaction
                .WithNonce(1) // nonce is 1 otherwise it would always be accepted
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(25.GWei)
                .WithMaxPriorityFeePerGas(25.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, signer).TestObject;

            result = _txPool.SubmitTx(secondTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(isLocalDelegation ? AcceptTxResult.Accepted : AcceptTxResult.NotCurrentNonceForDelegation));
        }

        private static IEnumerable<TestCaseData> SetCodeReplacedTxCases()
        {
            yield return new TestCaseData(
                TestItem.PrivateKeyB,
                (TestReadOnlyStateProvider state, Address account, IReleaseSpec spec) =>
                {
                    state.CreateAccount(account, UInt256.MaxValue);
                    state.CreateAccount(TestItem.AddressB, UInt256.MaxValue);
                },
                AcceptTxResult.Accepted
            ).SetName("Not self sponsored - Accepted");
            yield return new TestCaseData(
                TestItem.PrivateKeyA,
                (TestReadOnlyStateProvider state, Address account, IReleaseSpec spec) =>
                {
                    state.CreateAccount(account, UInt256.MaxValue);
                },
                AcceptTxResult.Accepted
            ).SetName("Self sponsored - Accepted");
            yield return new TestCaseData(
                TestItem.PrivateKeyA,
                (TestReadOnlyStateProvider state, Address account, IReleaseSpec spec) =>
                {
                    state.CreateAccount(account, UInt256.MaxValue);
                    byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressB.Bytes];
                    state.InsertCode(account, delegation, spec);
                },
                AcceptTxResult.NotCurrentNonceForDelegation
            ).SetName("Self sponsored delegated - NotCurrentNonceForDelegation");
        }

        [TestCaseSource(nameof(SetCodeReplacedTxCases))]
        public void SetCode_tx_can_be_replaced_and_remove_pending_delegation_restriction(
            PrivateKey sponsor, Action<TestReadOnlyStateProvider, Address, IReleaseSpec> accountSetup, AcceptTxResult lastExpectation)
        {
            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 30, PersistentBlobStorageSize = 0 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            PrivateKey signer = TestItem.PrivateKeyA;
            accountSetup(_stateProvider, signer.Address, Prague.Instance);

            EthereumEcdsa ecdsa = new(_specProvider.ChainId);

            Transaction firstSetcodeTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.SetCode)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(100_000)
                .WithAuthorizationCode(ecdsa.Sign(signer, specProvider.ChainId, TestItem.AddressC, 0))
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, sponsor).TestObject;

            AcceptTxResult result = _txPool.SubmitTx(firstSetcodeTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));

            Transaction replacementTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(12.GWei)
                .WithMaxPriorityFeePerGas(12.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, sponsor).TestObject;

            result = _txPool.SubmitTx(replacementTx, TxHandlingOptions.PersistentBroadcast);

            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));

            Transaction thirdTx = Build.A.Transaction
                .WithNonce(1)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, signer).TestObject;

            result = _txPool.SubmitTx(thirdTx, TxHandlingOptions.PersistentBroadcast);

            Assert.That(result, Is.EqualTo(lastExpectation));
        }

        [Test]
        public void Pending_delegation_guard_survives_removing_one_of_two_same_authority_delegations()
        {
            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 30, PersistentBlobStorageSize = 0 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            PrivateKey authority = TestItem.PrivateKeyA;
            PrivateKey sponsorA = TestItem.PrivateKeyB;
            PrivateKey sponsorB = TestItem.PrivateKeyC;
            _stateProvider.CreateAccount(authority.Address, UInt256.MaxValue);
            _stateProvider.CreateAccount(sponsorA.Address, UInt256.MaxValue);
            _stateProvider.CreateAccount(sponsorB.Address, UInt256.MaxValue);

            EthereumEcdsa ecdsa = new(_specProvider.ChainId);

            Transaction Delegation(PrivateKey sponsor) => Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.SetCode)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(100_000)
                .WithAuthorizationCode(ecdsa.Sign(authority, specProvider.ChainId, TestItem.AddressD, 0))
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, sponsor).TestObject;

            Transaction firstDelegation = Delegation(sponsorA);
            Transaction secondDelegation = Delegation(sponsorB);
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(firstDelegation, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(secondDelegation, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

            _txPool.RemoveTransaction(firstDelegation.Hash);

            Transaction AuthorityTx(ulong nonce) => Build.A.Transaction
                .WithNonce(nonce)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, authority).TestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(AuthorityTx(0), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(AuthorityTx(1), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.NotCurrentNonceForDelegation));
        }

        // The authority's account nonce is 1.
        [TestCase(0UL, 1UL, true)]
        [TestCase(TestBlockchainIds.ChainId, 1UL, true)]
        [TestCase(TestBlockchainIds.ChainId, 2UL, true)]
        [TestCase(TestBlockchainIds.ChainId, 0UL, false, TestName = "Stale authorization nonce")]
        [TestCase(TestBlockchainIds.ChainId + 1, 1UL, false, TestName = "Foreign chain id")]
        public void Authorization_restricts_authority_only_when_it_can_still_apply(ulong authChainId, ulong authNonce, bool restrictsAuthority)
        {
            ISpecProvider specProvider = GetPragueSpecProvider();
            _txPool = CreatePool(new TxPoolConfig { Size = 30, PersistentBlobStorageSize = 0 }, specProvider);

            PrivateKey authority = TestItem.PrivateKeyA;
            PrivateKey sponsorA = TestItem.PrivateKeyB;
            PrivateKey sponsorB = TestItem.PrivateKeyC;
            _stateProvider.CreateAccount(authority.Address, UInt256.MaxValue, nonce: 1);
            _stateProvider.CreateAccount(sponsorA.Address, UInt256.MaxValue);
            _stateProvider.CreateAccount(sponsorB.Address, UInt256.MaxValue);

            EthereumEcdsa ecdsa = new(_specProvider.ChainId);

            Transaction Delegation(PrivateKey sponsor) => Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.SetCode)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(100_000)
                .WithAuthorizationCode(ecdsa.Sign(authority, authChainId, TestItem.AddressD, authNonce))
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, sponsor).TestObject;

            Transaction AuthorityTx(ulong nonce) => Build.A.Transaction
                .WithNonce(nonce)
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(9.GWei)
                .WithMaxPriorityFeePerGas(9.GWei)
                .WithGasLimit(GasCostOf.Transaction)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, authority).TestObject;

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(Delegation(sponsorA), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(AuthorityTx(1), TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(AuthorityTx(2), TxHandlingOptions.PersistentBroadcast),
                Is.EqualTo(restrictsAuthority ? AcceptTxResult.NotCurrentNonceForDelegation : AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(Delegation(sponsorB), TxHandlingOptions.PersistentBroadcast),
                Is.EqualTo(restrictsAuthority ? AcceptTxResult.DelegatorHasPendingTx : AcceptTxResult.Accepted));
        }

        [TestCase(1ul, 2ul)]
        [TestCase(0ul, 0ul)]
        [TestCase(ulong.MaxValue, ulong.MaxValue)]
        [TestCase(0ul, ulong.MaxValue)]
        [TestCase(ulong.MaxValue, 0ul)]
        public void when_delegation_is_pending_sender_can_always_replace_tx_with_current_nonce(ulong authNonce, ulong authChainId)
        {
            ISpecProvider specProvider = GetPragueSpecProvider();
            TxPoolConfig txPoolConfig = new() { Size = 10, PersistentBlobStorageSize = 10 };
            _txPool = CreatePool(txPoolConfig, specProvider);

            PrivateKey signer = TestItem.PrivateKeyA;
            PrivateKey sponsor = TestItem.PrivateKeyB;
            _stateProvider.CreateAccount(signer.Address, UInt256.MaxValue);
            _stateProvider.CreateAccount(sponsor.Address, UInt256.MaxValue);

            EthereumEcdsa ecdsa = new(_specProvider.ChainId);

            AuthorizationTuple authTuple = ecdsa.Sign(signer, authChainId, TestItem.AddressC, authNonce);

            Transaction setCodeTx = Build.A.Transaction
                .WithNonce(0)
                .WithType(TxType.SetCode)
                .WithMaxFeePerGas((20).GWei)
                .WithMaxPriorityFeePerGas((20).GWei)
                .WithGasLimit(100_000)
                .WithAuthorizationCode(authTuple)
                .WithTo(TestItem.AddressB)
                .SignedAndResolved(_ethereumEcdsa, sponsor).TestObject;

            //Submit SetCode tx so signer has pending delegation
            AcceptTxResult result = _txPool.SubmitTx(setCodeTx, TxHandlingOptions.PersistentBroadcast);
            Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));

            //Submit a replacement tx of each type with current nonce
            foreach (byte type in ((byte[])Enum.GetValues(typeof(TxType))))
            {
                1.GWei.Multiply((UInt256)type, out UInt256 feeCap);
                TransactionBuilder<Transaction> builder = Build.A.Transaction
                .WithNonce(0)
                .WithType((TxType)type)
                .WithMaxFeePerGas(feeCap)
                .WithMaxPriorityFeePerGas(feeCap)
                .WithGasLimit(100_000)
                .WithTo(TestItem.AddressB);
                switch ((TxType)type)
                {
                    case TxType.Legacy:
                        break;
                    case TxType.EIP1559:
                        break;
                    case TxType.Blob:
                        //Blob tx are not allowed when another type is already in the pool
                        continue;
                    case TxType.SetCode:
                        builder.WithAuthorizationCodeIfAuthorizationListTx();
                        break;
                    case TxType.FrameTx:
                        //Frame txs are rejected at ingress under Prague; EIP-8141 activates at Bogota
                        continue;
                }
                builder.SignedAndResolved(_ethereumEcdsa, signer);

                //Signer submits a tx of all every type with current nonce
                result = _txPool.SubmitTx(builder.TestObject, TxHandlingOptions.PersistentBroadcast);
                Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
            }
        }

        private IDictionary<ITxPoolPeer, PrivateKey> GetPeers(int limit = 100)
        {
            Dictionary<ITxPoolPeer, PrivateKey> peers = [];
            for (int i = 0; i < limit; i++)
            {
                PrivateKey privateKey = Build.A.PrivateKey.TestObject;
                peers.Add(GetPeer(privateKey.PublicKey), privateKey);
            }

            return peers;
        }

        private ChainHeadInfoProvider _headInfo = null!;
        private FrameTxWidthLedger _frameTxWidthLedger = null!;

        // The marker decides whether a restart may skip revalidation, so any spec flag that can change a
        // validator verdict must change it too. Swept rather than listed, so a new validator cannot slip past.
        [Test]
        public async Task Spec_change_marker_moves_with_every_spec_flag_the_validator_can_act_on()
        {
            SpecChangeTxValidator validator = new(TestBlockchainIds.ChainId);
            Transaction[] corpus = SpecChangeMarkerCorpus();

            // Every type gate on, or a rule behind one is never reached and its flag looks unguarded-but-harmless.
            ReleaseSpec baseline = SpecChangeMarkerBaseline();
            string baselineMarker = await MarkerFor(baseline);
            string baselineVerdicts = Verdicts(validator, baseline, corpus);

            List<string> unguarded = [];
            foreach (PropertyInfo flag in typeof(ReleaseSpec).GetProperties())
            {
                if (flag.PropertyType != typeof(bool) || !flag.CanRead || !flag.CanWrite)
                {
                    continue;
                }

                ReleaseSpec flipped = SpecChangeMarkerBaseline();
                flag.SetValue(flipped, !(bool)flag.GetValue(baseline)!);

                if (Verdicts(validator, flipped, corpus) != baselineVerdicts
                    && await MarkerFor(flipped) == baselineMarker)
                {
                    unguarded.Add(flag.Name);
                }
            }

            Assert.That(unguarded, Is.Empty,
                $"these flags change a validation verdict without moving the marker, so a restart across them skips revalidation: {string.Join(", ", unguarded)}");
        }

        private static ReleaseSpec SpecChangeMarkerBaseline() => new()
        {
            IsEip1559Enabled = true,
            IsEip2930Enabled = true,
            IsEip4844Enabled = true,
            IsEip7702Enabled = true,
            IsEip8141Enabled = true,
            IsEip8250Enabled = true,
        };

        /// <summary>Transactions spanning the shapes the spec-change validator judges differently.</summary>
        private static Transaction[] SpecChangeMarkerCorpus() =>
        [
            Build.A.Transaction.WithChainId(TestBlockchainIds.ChainId).SignedAndResolved().TestObject,
            Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(TestBlockchainIds.ChainId).SignedAndResolved().TestObject,
            Build.A.Transaction.WithShardBlobTxTypeAndFields().WithChainId(TestBlockchainIds.ChainId).SignedAndResolved().TestObject,
            Build.A.Transaction.WithType(TxType.SetCode).WithChainId(TestBlockchainIds.ChainId).SignedAndResolved().TestObject,
            new Transaction
            {
                Type = TxType.FrameTx,
                ChainId = TestBlockchainIds.ChainId,
                SenderAddress = TestItem.AddressA,
                Frames = [FrameTxTestFrames.SelfVerify(FrameTxTestFrames.PrefixFrameGas)],
                NonceKeys = [UInt256.One],
            },
            // The optional frame extensions carry their own fork gates, and each needs a transaction that
            // uses it before the sweep can see the gate move a verdict.
            new Transaction
            {
                Type = TxType.FrameTx,
                ChainId = TestBlockchainIds.ChainId,
                SenderAddress = TestItem.AddressA,
                Frames =
                [
                    FrameTxTestFrames.SelfVerify(FrameTxTestFrames.PrefixFrameGas),
                    new TxFrame(FrameMode.Assert, FrameFlags.None, TestItem.AddressB, gasLimit: 1_000, UInt256.Zero, Array.Empty<byte>())
                ],
                NonceKeys = [UInt256.One],
            },
            NearCapFrameTx(),
        ];

        /// <summary>A frame transaction reserving execution gas just under the EIP-7825 cap, so a repricing flag
        /// moves it across.</summary>
        /// <remarks>The presence gates above are reached by every corpus entry, but the priced leg of the head
        /// validator reads far more of the specification than they do and no other entry sits near enough to the
        /// cap for a price to move its verdict. Sized half the EIP-2780 transfer charge below the cap, so
        /// enabling that charge is the whole difference between valid and invalid.</remarks>
        private static Transaction NearCapFrameTx()
        {
            ReleaseSpec baseline = SpecChangeMarkerBaseline();
            if (!FrameTxValidation.TryCalculateBlockGasReservations(ValueTransferFrameTx(0), baseline, out ulong reserved, out _))
            {
                throw new InvalidOperationException("the near-cap corpus entry could not be priced");
            }

            return ValueTransferFrameTx(Eip7825Constants.DefaultTxGasLimitCap - reserved - GasCostOf.TxValueCostEip2780 / 2);

            static Transaction ValueTransferFrameTx(ulong executionGasLimit) => new()
            {
                Type = TxType.FrameTx,
                ChainId = TestBlockchainIds.ChainId,
                SenderAddress = TestItem.AddressA,
                Frames =
                [
                    FrameTxTestFrames.SelfVerify(FrameTxTestFrames.PrefixFrameGas),
                    new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, executionGasLimit, UInt256.One, Array.Empty<byte>())
                ],
                NonceKeys = [UInt256.One],
            };
        }

        /// <summary>A stable rendering of how <paramref name="validator"/> judges <paramref name="corpus"/>.</summary>
        private static string Verdicts(ITxValidator validator, IReleaseSpec spec, Transaction[] corpus)
        {
            StringBuilder verdicts = new();
            foreach (Transaction tx in corpus)
            {
                try
                {
                    ValidationResult result = validator.IsWellFormed(tx, spec);
                    verdicts.Append(result.AsBool()).Append(':').Append(result.Error).Append('|');
                }
                catch (Exception e)
                {
                    verdicts.Append(e.GetType().Name).Append('|');
                }
            }

            return verdicts.ToString();
        }

        /// <summary>The marker a pool publishes at construction for <paramref name="spec"/>.</summary>
        private async Task<string> MarkerFor(IReleaseSpec spec)
        {
            BlobTxStorage storage = new();
            await using TxPool pool = CreatePool(
                new TxPoolConfig { BlobsSupport = BlobsSupportMode.Storage, PersistentBlobStorageSize = 1 },
                new TestSingleReleaseSpecProvider(spec),
                txStorage: storage);
            return ((ISpecChangeValidationStorage)storage).GetSpecChangeValidationMarker()!;
        }

        /// <summary>Recreates the pool over a stubbed prefix simulator answering with <paramref name="result"/>.</summary>
        /// <remarks>The verify-gas bound is out of scope for these tests, so it is disabled and whatever
        /// filter the test is about is what binds.</remarks>
        [MemberNotNull(nameof(_txPool))]
        private IFrameTxPrefixSimulator CreatePoolWithSimulator(FrameTxSimulationResult result, ISpecProvider? specProvider = null, TxPoolConfig? config = null)
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, result);
            _txPool = CreatePool(config ?? new TxPoolConfig { FrameTxMaxVerifyGas = 0 },
                specProvider ?? new TestSpecProvider(Eip8141Prototype.Instance), frameTxPrefixSimulator: simulator);
            return simulator;
        }

        /// <remarks>A pool with MATCHA width on, whose simulator approves the code-carrying paymaster <see cref="TestItem.AddressD"/>.</remarks>
        private IFrameTxPrefixSimulator CreatePoolWithPaymasterWidth(ISpecProvider specProvider, params PrivateKey[] senders)
        {
            IFrameTxPrefixSimulator simulator = Substitute.For<IFrameTxPrefixSimulator>();
            SimulatesAs(simulator, FrameTxSimulationResult.Accept(TestItem.AddressD));
            _txPool = CreatePool(new TxPoolConfig { FrameTxMaxVerifyGas = 0, FrameTxWidthEnabled = true, FrameTxRevalidationDeferralBudget = 4 },
                specProvider, frameTxPrefixSimulator: simulator);
            foreach (PrivateKey sender in senders)
            {
                EnsureSenderBalance(sender.Address, UInt256.MaxValue);
            }

            EnsureSenderBalance(TestItem.AddressD, UInt256.MaxValue);
            _stateProvider.InsertCode([0x60, 0x00], TestItem.AddressD);
            return simulator;
        }

        private static void SimulatesAs(IFrameTxPrefixSimulator simulator, FrameTxSimulationResult result) =>
            simulator.Simulate(Arg.Any<Transaction>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<Func<bool>>()).Returns(result);

        private TxPool CreatePool(
            ITxPoolConfig? config = null,
            ISpecProvider? specProvider = null,
            ChainHeadInfoProvider? chainHeadInfoProvider = null,
            IIncomingTxFilter? incomingTxFilter = null,
            IBlobTxStorage? txStorage = null,
            bool thereIsPriorityContract = false,
            IEthereumEcdsa? ethereumEcdsa = null,
            ITxValidator? specChangeTxValidator = null,
            IFrameTxPrefixSimulator? frameTxPrefixSimulator = null,
            IStateHeaderProvider? stateHeaderProvider = null,
            ITxValidator? txValidator = null,
            Func<ProofVersion, IBlobProofsManager>? proofsManager = null)
        {
            specProvider ??= MainnetSpecProvider.Instance;
            ITransactionComparerProvider transactionComparerProvider =
                new TransactionComparerProvider(specProvider, _blockTree);
            txStorage ??= new BlobTxStorage();

            config ??= new TxPoolConfig() { GasLimit = TxGasLimit };
            _frameTxWidthLedger = TestFrameTxWidthLedger.For(config);
            _headInfo = chainHeadInfoProvider!;
            _headInfo ??= new ChainHeadInfoProvider(
                new ChainHeadSpecProvider(specProvider, _blockTree),
                _blockTree,
                _stateProvider,
                blockProcessingTracker: _blockProcessing);

            return new TxPool(
                ethereumEcdsa ?? _ethereumEcdsa,
                txStorage,
                _headInfo,
                config,
                txValidator ?? new TxValidator(_specProvider.ChainId),
                specChangeTxValidator ?? new SpecChangeTxValidator(_specProvider.ChainId),
                _logManager,
                transactionComparerProvider.GetDefaultComparer(),
                _frameTxWidthLedger,
                ShouldGossip.Instance,
                incomingTxFilter is null ? null : [incomingTxFilter],
                thereIsPriorityContract,
                frameTxPrefixSimulator,
                stateHeaderProvider)
            {
                ProofsManager = proofsManager ?? IBlobProofsManager.For
            };
        }

        private ITxPoolPeer GetPeer(PublicKey publicKey)
        {
            ITxPoolPeer peer = Substitute.For<ITxPoolPeer>();
            peer.Id.Returns(publicKey);

            return peer;
        }

        private static ISpecProvider GetLondonSpecProvider() => new TestSpecProvider(London.Instance);

        private static ISpecProvider GetCancunSpecProvider() => new TestSpecProvider(Cancun.Instance);

        private static ISpecProvider GetPragueSpecProvider() => new TestSpecProvider(Prague.Instance);

        private static ISpecProvider GetOsakaSpecProvider() => new TestSpecProvider(Osaka.Instance);

        private Transaction[] AddTransactionsToPool(bool sameTransactionSenderPerPeer = true, bool sameNoncePerPeer = false, int transactionsPerPeer = 10)
        {
            Transaction[] transactions = GetTransactions(GetPeers(transactionsPerPeer), sameTransactionSenderPerPeer, sameNoncePerPeer);

            foreach (Address address in transactions.Select(static t => t.SenderAddress!).Distinct())
            {
                EnsureSenderBalance(address!, UInt256.MaxValue);
            }

            foreach (Transaction transaction in transactions)
            {
                _txPool!.SubmitTx(transaction, TxHandlingOptions.PersistentBroadcast);
            }

            return transactions;
        }

        private Transaction AddTransactionToPool(bool isOwn = true)
        {
            Transaction transaction = GetTransaction(TestItem.PrivateKeyA, Address.Zero);
            _txPool!.SubmitTx(transaction, isOwn ? TxHandlingOptions.PersistentBroadcast : TxHandlingOptions.None);
            return transaction;
        }

        private void DeleteTransactionsFromPool(params Transaction[] transactions)
        {
            foreach (Transaction transaction in transactions)
            {
                _txPool!.RemoveTransaction(transaction.Hash);
            }
        }

        private Transaction[] GetTransactions(IDictionary<ITxPoolPeer, PrivateKey> peers, bool sameTransactionSenderPerPeer = true, bool sameNoncePerPeer = true, int transactionsPerPeer = 10)
        {
            List<Transaction> transactions = [];
            foreach ((_, PrivateKey privateKey) in peers)
            {
                for (int i = 0; i < transactionsPerPeer; i++)
                {
                    transactions.Add(GetTransaction(sameTransactionSenderPerPeer ? privateKey : Build.A.PrivateKey.TestObject, Address.FromNumber((UInt256)i), sameNoncePerPeer ? UInt256.Zero : (UInt256?)i));
                }
            }

            return transactions.ToArray();
        }

        [Test]
        public async Task Rpc_counts_follow_nonce_changes_without_membership_changes([Values] bool processHead)
        {
            CountingReadOnlyStateProvider state = new(_stateProvider);
            _txPool = CreatePool(chainHeadInfoProvider: new ChainHeadInfoProvider(
                new ChainHeadSpecProvider(_specProvider, _blockTree), _blockTree, state, _blockProcessing));
            Address sender = TestItem.AddressA;
            Transaction tx = GetTransaction(TestItem.PrivateKeyA, Address.Zero, nonce: 1);
            EnsureSenderBalance(sender, UInt256.MaxValue);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            TxPoolInfoProvider rpc = new(_headInfo, _txPool);
            state.ResetCounts();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(0, 1)));
                Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(0, 1)));
                Assert.That(state.AccountReads(sender), Is.Zero);
            }

            _txPool.ResetAddress(sender);
            rpc.GetSenderInfo(sender);
            rpc.GetInfo();
            Assert.That(state.AccountReads(sender), Is.EqualTo(1), "both content calls share the account loaded after eviction");

            _stateProvider.IncrementNonce(sender);
            if (processHead)
                await RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);
            else
                _txPool.ResetAddress(sender);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(1, 0)));
                Assert.That(rpc.GetInfo().Pending[sender].Values, Is.EqualTo(new[] { tx }));
                Assert.That(rpc.GetSenderInfo(sender).Pending.Values, Is.EqualTo(new[] { tx }));
            }
        }

        [Test]
        public void Rpc_classifies_transactions_against_the_supplied_state([Values] bool useHeadProvider)
        {
            _txPool = CreatePool();
            Address sender = TestItem.AddressA;
            Transaction tx = GetTransaction(TestItem.PrivateKeyA, Address.Zero, nonce: 1);
            Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            TestReadOnlyStateProvider state = new();
            TxPoolInfoProvider rpc = useHeadProvider
                ? new(new ChainHeadInfoProvider(new ChainHeadSpecProvider(_specProvider, _blockTree), _blockTree, state, _blockProcessing), _txPool)
                : new(state, _txPool);
            Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(0, 1)));
            state.IncrementNonce(sender);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(1, 0)));
                Assert.That(rpc.GetInfo().Pending, Does.ContainKey(new AddressAsKey(sender)));
                Assert.That(rpc.GetSenderInfo(sender).Pending.Values, Is.EqualTo(new[] { tx }));
            }
        }

        private ReaderWriterLockSlim GetNewHeadLock() => (ReaderWriterLockSlim)typeof(TxPool)
            .GetField("_newHeadLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_txPool)!;

        [Test]
        public async Task Rpc_nonce_read_overlapping_a_head_update_cannot_repopulate_old_state()
        {
            long nonce = 0;
            int pauseRead = 0;
            TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim resume = new();
            ChainHeadInfoProvider head = CreateHeadInfoWithState(call =>
            {
                ulong accountNonce = call.ArgAt<Address>(0) == TestItem.AddressA ? (ulong)Volatile.Read(ref nonce) : 0;
                call[1] = new AccountStruct(accountNonce, UInt256.MaxValue);
                if (Interlocked.Exchange(ref pauseRead, 0) == 1)
                {
                    reading.SetResult();
                    if (!resume.Wait(HeadChangeTimeout)) throw new TimeoutException();
                }
                return true;
            });
            _txPool = CreatePool(specProvider: GetCancunSpecProvider(), chainHeadInfoProvider: head);
            TxPoolInfoProvider rpc = new(head, _txPool);
            Transaction first = GetTransaction(TestItem.PrivateKeyA, Address.Zero, nonce: 1);
            Transaction other = GetTransaction(TestItem.PrivateKeyB, Address.Zero);
            Assert.That(_txPool.SubmitTx(first, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            _txPool.ResetAddress(TestItem.AddressA);
            Volatile.Write(ref pauseRead, 1);
            Task<TxPoolCounts> poll = Task.Run(rpc.GetCounts);
            await reading.Task.WaitAsync(HeadChangeTimeout);
            Volatile.Write(ref nonce, 1);
            ReaderWriterLockSlim headLock = GetNewHeadLock();
            Task headChange = RaiseBlockAddedToMainAndWaitForNewHead(Build.A.Block.WithNumber(1).TestObject);
            // Keep the old nonce read paused until the head tries to evict it.
            bool headWaitedForRead = SpinWait.SpinUntil(() => headLock.WaitingWriteCount != 0 || headChange.IsCompleted, HeadChangeTimeout)
                && !headChange.IsCompleted;
            Task<AcceptTxResult> submit = Task.Run(() => _txPool.SubmitTx(other, TxHandlingOptions.None));
            Task content = Task.Run(rpc.GetInfo);
            Task senderInfo = Task.Run(() => rpc.GetSenderInfo(TestItem.AddressA));
            resume.Set();
            await Task.WhenAll(poll, headChange, submit, content, senderInfo).WaitAsync(HeadChangeTimeout);
            Assert.That(await submit, Is.EqualTo(AcceptTxResult.Accepted));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(2, 0)));
                Assert.That(headWaitedForRead, Is.True, "the head update must wait for the in-flight cache fill");
                Assert.That(rpc.GetSenderInfo(TestItem.AddressA).Pending.Values, Is.EqualTo(new[] { first }));
            }
        }

        [Test]
        public void Rpc_counts_follow_standard_and_blob_pool_mutations([Values] bool blob)
        {
            _txPool = CreatePool(new TxPoolConfig { BlobsSupport = BlobsSupportMode.InMemory }, GetCancunSpecProvider());
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            TxPoolInfoProvider rpc = new(_headInfo, _txPool);
            Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(0, 0)));

            MempoolTransaction BuildTx(UInt256 fee) => Build.A.Transaction
                .WithType(blob ? TxType.Blob : TxType.EIP1559)
                .WithShardBlobTxTypeAndFieldsIfBlobTx()
                .WithMaxFeePerBlobGas(blob ? fee : null).WithMaxFeePerGas(fee).WithMaxPriorityFeePerGas(fee)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).MempoolTestObject;

            MempoolTransaction first = BuildTx(1.GWei);
            AcceptTxResult admitted = _txPool.SubmitTx(first, TxHandlingOptions.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(admitted, Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(1, 0)));
            }
            MempoolTransaction replacement = BuildTx(3.GWei);
            Assert.That(_txPool.SubmitTx(replacement, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(1, 0)));
                Assert.That(rpc.GetSenderInfo(TestItem.AddressA).Pending.Values,
                    Is.EqualTo(blob ? Array.Empty<Transaction>() : new[] { replacement.Transaction }));
            }
            bool removed = _txPool.RemoveTransaction(replacement.Hash);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(removed, Is.True);
                Assert.That(rpc.GetCounts(), Is.EqualTo(new TxPoolCounts(0, 0)));
            }
        }

        private Transaction GetTransaction(PrivateKey privateKey, Address? to = null, UInt256? nonce = null)
        {
            Transaction transaction = GetTransaction((ulong)(nonce ?? UInt256.Zero), GasCostOf.Transaction, (nonce ?? 999) + 1, to!, [], privateKey);
            EnsureSenderBalance(transaction);
            return transaction;
        }

        private void EnsureSenderBalance(Transaction transaction)
        {
            UInt256 requiredBalance;
            if (transaction.Supports1559)
            {
                if (UInt256.MultiplyOverflow(transaction.MaxFeePerGas, (UInt256)transaction.GasLimit, out requiredBalance))
                {
                    requiredBalance = UInt256.MaxValue;
                }
                if (UInt256.AddOverflow(requiredBalance, transaction.Value, out requiredBalance))
                {
                    requiredBalance = UInt256.MaxValue;
                }
            }
            else
            {
                if (UInt256.MultiplyOverflow(transaction.GasPrice, (UInt256)transaction.GasLimit, out requiredBalance))
                {
                    requiredBalance = UInt256.MaxValue;
                }
                if (UInt256.AddOverflow(requiredBalance, transaction.Value, out requiredBalance))
                {
                    requiredBalance = UInt256.MaxValue;
                }
            }

            EnsureSenderBalance(transaction.SenderAddress!, requiredBalance);
        }

        private void EnsureSenderBalance(Address address, UInt256 balance) => _stateProvider.CreateAccount(address, balance);

        private MempoolTransaction? Pooled(Transaction transaction) =>
            _txPool!.TryGetPendingTransaction(transaction.Hash!, out MempoolTransaction? pooled) ? pooled : null;

        private Transaction GetTransaction(ulong nonce, ulong gasLimit, UInt256 gasPrice, Address to, byte[] data,
            PrivateKey privateKey)
            => Build.A.Transaction
                .WithNonce(nonce)
                .WithGasLimit(gasLimit)
                .WithGasPrice(gasPrice)
                .WithData(data)
                .To(to)
                .SignedAndResolved(_ethereumEcdsa, privateKey)
                .TestObject;

        private void AssertRevalidatedForHead() =>
            Assert.That(() => _txPool!.IsRevalidatedFor(_blockTree.BestSuggestedHeader!), Is.True.After(Timeout, 10));

        private void SetCanonicalHead(Block head)
        {
            _blockTree.Head = head;
            _blockTree.BestSuggestedHeader = head.Header;
        }

        private async Task RaiseCanonicalHeadAndWait(Block block, Block? previousBlock = null, Block? canonicalHead = null)
        {
            SetCanonicalHead(canonicalHead ?? block);
            await RaiseBlockAddedToMainAndWaitForNewHead(block, previousBlock);
        }

        private async Task RaiseBlockAddedToMainAndWaitForNewHead(Block block, Block? previousBlock = null)
        {
            BlockReplacementEventArgs blockReplacementEventArgs = previousBlock is null
                ? new BlockReplacementEventArgs(block ?? Build.A.Block.TestObject)
                : new BlockReplacementEventArgs(block ?? Build.A.Block.TestObject, previousBlock);

            // The pool skips the event when its head update throws, so an unbounded wait would hang the test host
            // instead of failing the test.
            using CancellationTokenSource timeout = new(HeadChangeTimeout);
            Task waitTask = Wait.ForEventCondition<Block>(
                timeout.Token,
                e => _txPool!.TxPoolHeadChanged += e,
                e => _txPool!.TxPoolHeadChanged -= e,
                e => e.Number == block!.Number
            );

            _blockTree.RaiseBlockAddedToMain(blockReplacementEventArgs);
            try
            {
                await waitTask;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                Assert.Fail($"The pool did not report head {block!.Number} within {HeadChangeTimeout}.");
            }
        }

        [Test]
        public async Task should_bring_back_reorganized_txs()
        {
            const ulong blockNumber = 358;

            ITxPoolConfig txPoolConfig = new TxPoolConfig()
            {
                Size = 128,
                BlobsSupport = BlobsSupportMode.Disabled
            };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressC, UInt256.MaxValue);

            Transaction[] txsA = { GetTx(TestItem.PrivateKeyA), GetTx(TestItem.PrivateKeyB) };
            Transaction[] txsB = { GetTx(TestItem.PrivateKeyC) };

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(txsA[0], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(txsA[1], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(_txPool.SubmitTx(txsB[0], TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txsA.Length + txsB.Length));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0));
            }

            // adding block A
            Block blockA = Build.A.Block.WithNumber(blockNumber).WithTransactions(txsA).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockA);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txsB.Length));
                Assert.That(_txPool.GetPendingBlobTransactionsCount(), Is.EqualTo(0));
                Assert.That(_txPool.TryGetPendingTransaction(txsA[0].Hash!, out _), Is.False);
                Assert.That(_txPool.TryGetPendingTransaction(txsA[1].Hash!, out _), Is.False);
                Assert.That(_txPool.TryGetPendingTransaction(txsB[0].Hash!, out _), Is.True);
            }

            // reorganized from block A to block B
            Block blockB = Build.A.Block.WithNumber(blockNumber).WithTransactions(txsB).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(blockB, blockA);

            // tx from block B should be removed from tx pool
            Assert.That(_txPool.TryGetPendingTransaction(txsB[0].Hash!, out _), Is.False);

            // txs from reorganized blockA should be readded to tx pool
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(txsA.Length));
                Assert.That(_txPool.TryGetPendingTransaction(txsA[0].Hash!, out MempoolTransaction? tx1), Is.True);
                Assert.That(_txPool.TryGetPendingTransaction(txsA[1].Hash!, out MempoolTransaction? tx2), Is.True);

                Assert.That(tx1!.Transaction, Is.EqualTo(txsA[0]).UsingTransactionComparer());

                Assert.That(tx2!.Transaction, Is.EqualTo(txsA[1]).UsingTransactionComparer());
            }
        }

        /// <summary>A forkchoice update to the parent of the head takes the head off the main chain without naming it as
        /// the replaced block of any later head, so its transactions come back only through the removal itself.</summary>
        [Test]
        public async Task should_bring_back_txs_of_block_the_head_moved_back_past()
        {
            _txPool = CreatePool(new TxPoolConfig { Size = 128, BlobsSupport = BlobsSupportMode.Disabled }, GetCancunSpecProvider());
            Transaction a0 = GetTransaction(TestItem.PrivateKeyA, TestItem.AddressC, 0);
            Transaction a1 = GetTransaction(TestItem.PrivateKeyA, TestItem.AddressC, 1);
            Transaction b0 = GetTransaction(TestItem.PrivateKeyB, TestItem.AddressC, 0);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            using (Assert.EnterMultipleScope())
            {
                foreach (Transaction tx in new[] { a0, a1, b0 })
                {
                    Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                }
            }

            Block parent = Build.A.Block.WithNumber(10_000_000).TestObject;
            Block head = Build.A.Block.WithParent(parent).WithTransactions(a0, a1, b0).TestObject;
            await RaiseCanonicalHeadAndWait(head);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "precondition: the head's txs left the pool");

            // Head moves back to the parent, then a sibling of the old head that re-includes only b0 is built on it.
            _blockTree.RaiseBlockRemovedFromMain(head);
            await RaiseCanonicalHeadAndWait(parent);
            Block sibling = Build.A.Block.WithParent(parent).WithTransactions(b0).TestObject;
            await RaiseCanonicalHeadAndWait(sibling);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(a0.Hash!, out _), Is.True);
                Assert.That(_txPool.TryGetPendingTransaction(a1.Hash!, out _), Is.True);
                Assert.That(_txPool.TryGetPendingTransaction(b0.Hash!, out _), Is.False, "re-included by the sibling");
                Assert.That(_txPool.GetPendingTransactionsCount(), Is.EqualTo(2));
            }
        }

        /// <summary>Removed blocks are reported tip first; their transactions must still return in nonce order.</summary>
        [Test]
        public async Task should_bring_back_txs_of_blocks_the_head_moved_back_past_in_nonce_order()
        {
            _txPool = CreatePool(new TxPoolConfig { Size = 128, BlobsSupport = BlobsSupportMode.Disabled }, GetCancunSpecProvider());
            Transaction a0 = GetTransaction(TestItem.PrivateKeyA, TestItem.AddressC, 0);
            Transaction a1 = GetTransaction(TestItem.PrivateKeyA, TestItem.AddressC, 1);
            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(a0, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(a1, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            Block ancestor = Build.A.Block.WithNumber(10_000_000).TestObject;
            Block first = Build.A.Block.WithParent(ancestor).WithTransactions(a0).TestObject;
            Block second = Build.A.Block.WithParent(first).WithTransactions(a1).TestObject;
            await RaiseCanonicalHeadAndWait(first);
            await RaiseCanonicalHeadAndWait(second);
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "precondition: both blocks' txs left the pool");

            List<Hash256> readded = [];
            _txPool.NewPending += (_, e) => readded.Add(e.Transaction.Hash!);
            _blockTree.RaiseBlockRemovedFromMain(second);
            _blockTree.RaiseBlockRemovedFromMain(first);
            await RaiseCanonicalHeadAndWait(ancestor);

            Assert.That(readded, Is.EqualTo(new[] { a0.Hash, a1.Hash }));
        }

        /// <summary>A removed block that cannot be read is skipped: the others are re-added and later heads still apply.</summary>
        [Test]
        public async Task should_skip_unreadable_block_the_head_moved_back_past()
        {
            _txPool = CreatePool(new TxPoolConfig { Size = 128, BlobsSupport = BlobsSupportMode.Disabled }, GetCancunSpecProvider());
            Transaction a0 = GetTransaction(TestItem.PrivateKeyA, TestItem.AddressC, 0);
            Transaction b0 = GetTransaction(TestItem.PrivateKeyB, TestItem.AddressC, 0);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.SubmitTx(a0, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                Assert.That(_txPool.SubmitTx(b0, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            }

            Block ancestor = Build.A.Block.WithNumber(10_000_000).TestObject;
            Block first = Build.A.Block.WithParent(ancestor).WithTransactions(a0).TestObject;
            Block second = Build.A.Block.WithParent(first).WithTransactions(b0).TestObject;
            await RaiseCanonicalHeadAndWait(first);
            await RaiseCanonicalHeadAndWait(second);

            _blockTree.UnreadableBlockHash = second.Hash;
            _blockTree.RaiseBlockRemovedFromMain(second);
            _blockTree.RaiseBlockRemovedFromMain(first);
            // Bounded, so a failed load that skips the head fails the test rather than hanging it.
            await RaiseCanonicalHeadAndWait(ancestor).WaitAsync(TimeSpan.FromSeconds(10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_txPool.TryGetPendingTransaction(a0.Hash!, out _), Is.True, "the readable block's tx is re-added");
                Assert.That(_txPool.TryGetPendingTransaction(b0.Hash!, out _), Is.False, "the unreadable block's tx is skipped");
            }

            await RaiseCanonicalHeadAndWait(Build.A.Block.WithParent(ancestor).WithTransactions(a0).WithExtraData([1]).TestObject)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "a later head still removes the txs it includes");
        }

        /// <summary>A rewind deeper than <see cref="Reorganization.MaxDepth"/> re-adds only the lowest blocks of it, also
        /// when the head completing it is skipped while syncing and a later head re-adds them instead.</summary>
        [Test]
        public async Task should_bring_back_txs_of_only_the_lowest_blocks_of_a_rewind_deeper_than_reorg_depth(
            [Values] bool completingHeadSkippedWhileSyncing)
        {
            _txPool = CreatePool(new TxPoolConfig { Size = 1024, BlobsSupport = BlobsSupportMode.Disabled }, GetCancunSpecProvider());
            int depth = (int)Reorganization.MaxDepth + 2;
            Block ancestor = Build.A.Block.WithNumber(10_000_000).TestObject;
            Block[] removed = new Block[depth];
            Block parent = ancestor;
            for (int i = 0; i < depth; i++)
            {
                Transaction tx = GetTransaction(Build.A.PrivateKey.TestObject, TestItem.AddressC, 0);
                Assert.That(_txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
                parent = removed[i] = Build.A.Block.WithParent(parent).WithTransactions(tx).TestObject;
                await RaiseCanonicalHeadAndWait(parent);
            }

            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "precondition: every block's tx left the pool");

            for (int i = depth - 1; i >= 0; i--)
            {
                _blockTree.RaiseBlockRemovedFromMain(removed[i]);
            }

            if (completingHeadSkippedWhileSyncing)
            {
                _blockTree.Head = ancestor;
                _blockTree.BestSuggestedHeader = Build.A.BlockHeader.WithNumber(parent.Number + 1_000).TestObject;
                _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(ancestor));
                await RaiseCanonicalHeadAndWait(Build.A.Block.WithParent(ancestor).WithExtraData([1]).TestObject);
            }
            else
            {
                await RaiseCanonicalHeadAndWait(ancestor);
            }

            using (Assert.EnterMultipleScope())
            {
                for (int i = 0; i < depth; i++)
                {
                    bool kept = (ulong)i < Reorganization.MaxDepth;
                    Assert.That(_txPool.TryGetPendingTransaction(removed[i].Transactions[0].Hash!, out _), Is.EqualTo(kept), $"tx of rewound block {i}");
                }
            }
        }

        [Test]
        [Category("Flaky"), Retry(3)]
        public async Task should_return_fresh_pending_transactions_snapshot_after_head_change()
        {
            const ulong blockNumber = 358;

            ITxPoolConfig txPoolConfig = new TxPoolConfig()
            {
                Size = 128,
                BlobsSupport = BlobsSupportMode.Disabled
            };
            _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());

            EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
            EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

            Transaction txA = GetTx(TestItem.PrivateKeyA);
            Transaction txB = GetTx(TestItem.PrivateKeyB);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
            Assert.That(_txPool.SubmitTx(txA, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
            Assert.That(_txPool.SubmitTx(txB, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

            // Cache the snapshot before head change
            MempoolTransaction[] snapshotBefore = _txPool.GetPendingTransactions();
            Assert.That(snapshotBefore, Has.Length.EqualTo(2));

            // Process block that includes txA
            Block block = Build.A.Block.WithNumber(blockNumber).WithTransactions(txA).TestObject;
            await RaiseBlockAddedToMainAndWaitForNewHead(block);

            // Snapshot must reflect the updated pool state, not the stale cache
            MempoolTransaction[] snapshotAfter = _txPool.GetPendingTransactions();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshotAfter, Has.Length.EqualTo(1));
                Assert.That(snapshotAfter, Has.One.Matches<MempoolTransaction>(t => t!.Transaction.Hash == txB.Hash));
                Assert.That(snapshotAfter, Has.None.Matches<MempoolTransaction>(t => t!.Transaction.Hash == txA.Hash));
            }
        }

        [Test]
        public async Task should_return_valid_snapshot_when_reading_concurrently_during_head_change()
        {
            const ulong blockNumber = 358;
            const int maxTryCount = 5;

            for (int attempt = 0; attempt < maxTryCount; attempt++)
            {
                ITxPoolConfig txPoolConfig = new TxPoolConfig()
                {
                    Size = 128,
                    BlobsSupport = BlobsSupportMode.Disabled
                };
                _txPool = CreatePool(txPoolConfig, GetCancunSpecProvider());

                EnsureSenderBalance(TestItem.AddressA, UInt256.MaxValue);
                EnsureSenderBalance(TestItem.AddressB, UInt256.MaxValue);

                Transaction txA = GetTx(TestItem.PrivateKeyA);
                Transaction txB = GetTx(TestItem.PrivateKeyB);

#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
                Assert.That(_txPool.SubmitTx(txA, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
#pragma warning restore NUnit2045
                Assert.That(_txPool.SubmitTx(txB, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

                // Warm up the snapshot cache
                Assert.That(_txPool.GetPendingTransactions(), Has.Length.EqualTo(2));

                // Start concurrent readers
                bool stopReading = false;
                Task[] readers = new Task[4];
                for (int i = 0; i < readers.Length; i++)
                {
                    readers[i] = Task.Run(() =>
                    {
                        while (!Volatile.Read(ref stopReading))
                        {
                            _txPool.GetPendingTransactions();
                        }
                    });
                }

                // Process block that includes txA
                Block block = Build.A.Block.WithNumber(blockNumber).WithTransactions(txA).TestObject;
                await RaiseBlockAddedToMainAndWaitForNewHead(block);

                Volatile.Write(ref stopReading, true);
                await Task.WhenAll(readers);

                // After head processing completes, snapshot must be up-to-date
                MempoolTransaction[] snapshot = _txPool.GetPendingTransactions();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(snapshot, Has.Length.EqualTo(1));
                    Assert.That(snapshot, Has.One.Matches<MempoolTransaction>(t => t!.Transaction.Hash == txB.Hash));
                    Assert.That(snapshot, Has.None.Matches<MempoolTransaction>(t => t!.Transaction.Hash == txA.Hash));
                }

                // Re-create test state for the next attempt
                await _txPool.DisposeAsync();
                Setup();
            }
        }

        private Transaction GetTx(PrivateKey sender) => Build.A.Transaction
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithNonce(0UL)
                .SignedAndResolved(_ethereumEcdsa, sender).TestObject;
    }

    public class PendingCodeDependencyCacheTests
    {
        [Test]
        public void Uncapped_dependencies_free_no_slot_on_replacement_or_update()
        {
            PendingCodeDependencyCache cache = new();
            FrameTxCodeDependency capped = new(TestItem.AddressE, TestItem.KeccakA);
            FrameTxCodeDependency uncapped = capped with { CountsTowardAccountLimit = false };
            ValueHash256 holder = TestItem.KeccakA;
            ValueHash256 other = TestItem.KeccakB;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.TryReserve(holder, [capped], null, 1, out _), Is.True);
                Assert.That(cache.TryReserve(other, [uncapped], null, 1, out _), Is.True);
                Assert.That(cache.GetPendingCount(capped.Account), Is.EqualTo(1));
                Assert.That(cache.TryReserve(TestItem.KeccakC, [capped], other, 1, out _), Is.False);
                Assert.That(cache.TryUpdate(other, [capped], 1, out _), Is.False);
                Assert.That(cache.TryUpdate(holder, [uncapped], 1, out _), Is.True);
                Assert.That(cache.GetPendingCount(capped.Account), Is.Zero);
                Assert.That(cache.TryUpdate(other, [capped], 1, out _), Is.True);
                cache.Release(holder);
                Assert.That(cache.GetPendingCount(capped.Account), Is.EqualTo(1));
                cache.Release(other);
                Assert.That(cache.GetPendingCount(capped.Account), Is.Zero);
            }
        }
    }

    [TestFixture, NonParallelizable]
    public class AcceptedTransactionMetricsTests
    {
        [OneTimeSetUp]
        public static void Initialize() => TxPoolTests.OneTimeSetup();

        [TestCase(false, TestName = "SubmitTx_AcceptedTransaction_IsNotCountedAsDiscarded")]
        [TestCase(true, TestName = "SubmitTx_AcceptedTransaction_IsNotCountedAsDiscarded_WithFairShares")]
        public async Task AcceptedTransactionIsNotCountedAsDiscarded(bool fairShare)
        {
            TxPoolTests fixture = new();
            fixture.Setup();
            try
            {
                fixture.AssertAcceptedTransactionIsNotCountedAsDiscarded(fairShare);
            }
            finally
            {
                await fixture.TearDown();
            }
        }
    }
    [TestFixture, NonParallelizable]
    public class FrameTxSimulationBudgetMetricsTests
    {
        [OneTimeSetUp]
        public static void Initialize() => TxPoolTests.OneTimeSetup();

        [TestCase(true, false, true, TestName = "SubmitTx_GossipedFrameTx_IsDeferredBeforeSignatures_OnceTheHeadBudgetIsSpent")]
        [TestCase(false, false, false, TestName = "SubmitTx_GossipedFrameTx_HasItsSignaturesVerified_WhileTheHeadBudgetLasts")]
        [TestCase(true, true, false, TestName = "SubmitTx_LocalFrameTx_HasItsSignaturesVerified_EvenWithTheHeadBudgetSpent")]
        public async Task FrameTxSkipsSignaturesWhenTheHeadBudgetIsSpent(bool budgetSpent, bool local, bool deferred)
        {
            TxPoolTests fixture = new();
            fixture.Setup();
            try
            {
                fixture.AssertFrameTxSkipsSignaturesWhenTheHeadBudgetIsSpent(budgetSpent, local, deferred);
            }
            finally
            {
                await fixture.TearDown();
            }
        }
    }

    // These cases read process-wide state that parallel TxPoolTests change. A method-level [NonParallelizable] does not
    // keep a parameterized test away from its parallel siblings (nunit/nunit#3371); a fixture-level one does.
    [TestFixture, NonParallelizable]
    public class TxPoolProcessWideStateTests
    {
        [OneTimeSetUp]
        public static void Initialize() => TxPoolTests.OneTimeSetup();

        // Asserts buffer identity through the process-wide blob buffer pool.
        [Test]
        public Task Rejected_blob_buffers_are_reused_only_when_owned(
            [Values] bool pooled, [Values] bool ownsTransaction,
            [Values("size", "syncing", "translation")] string rejection) =>
            Run(fixture => fixture.AssertRejectedBlobBuffersAreReusedOnlyWhenOwned(pooled, ownsTransaction, rejection));

        // Every duplicate submission increments Metrics.PendingTransactionsKnown.
        [Test]
        public Task TrySubmitKnown_settles_only_a_known_hash_that_needs_no_body([Values("known", "unknown", "syncing")] string scenario) =>
            Run(fixture => fixture.AssertTrySubmitKnownSettlesOnlyAKnownHashThatNeedsNoBody(scenario));

        // Reads a transaction after it went back to TxDecoder.TxObjectPool, where any concurrent decode can rent it.
        [Test]
        public Task Early_rejection_keeps_transaction_intact_and_reports_ownership() =>
            Run(fixture => fixture.AssertEarlyRejectionKeepsTransactionIntactAndReportsOwnership());

        // Both read Metrics.FrameTxProofVerificationsPreempted, which the first one increments.
        [TestCase(true, 2)]
        [TestCase(false, 1)]
        public Task Gossiped_frame_tx_whose_signature_verification_yielded_is_refetchable_once_per_request(bool announced, int expectedYields) =>
            Run(fixture => fixture.AssertGossipedFrameTxWhoseSignatureVerificationYieldedIsRefetchableOncePerRequest(announced, expectedYields));

        [Test]
        public Task Valid_copy_after_a_yielded_bad_proof_twin_is_accepted() =>
            Run(fixture => fixture.AssertValidCopyAfterAYieldedBadProofTwinIsAccepted());

        [Test]
        public Task Frame_tx_readded_from_a_reorg_during_block_work_is_not_deferred() =>
            RunAsync(static fixture => fixture.AssertFrameTxReaddedFromAReorgDuringBlockWorkIsNotDeferred());

        private static Task Run(Action<TxPoolTests> test) => RunAsync(fixture =>
        {
            test(fixture);
            return Task.CompletedTask;
        });

        private static async Task RunAsync(Func<TxPoolTests, Task> test)
        {
            TxPoolTests fixture = new();
            fixture.Setup();
            try
            {
                await test(fixture);
            }
            finally
            {
                await fixture.TearDown();
            }
        }
    }
}
