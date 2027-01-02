// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Consensus.Comparers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V67;
using Nethermind.Network.P2P.Subprotocols.Eth.V68;
using Nethermind.Network.P2P.Subprotocols.Eth.V68.Messages;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using NSubstitute;
using NUnit.Framework;

[assembly: InternalsVisibleTo("Nethermind.Blockchain.Test")]

namespace Nethermind.TxPool.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class TxBroadcasterTests
{
    private ILogManager _logManager = null!;
    private ISpecProvider _specProvider = null!;
    private IBlockTree _blockTree = null!;
    private IComparer<MempoolTransaction> _comparer = null!;
    private TxBroadcaster _broadcaster = null!;
    private EthereumEcdsa _ethereumEcdsa = null!;
    private TxPoolConfig _txPoolConfig = null!;
    private TestChainHeadInfoProvider _headInfo = null!;

    [SetUp]
    public void Setup()
    {
        _logManager = LimboLogs.Instance;
        _specProvider = MainnetSpecProvider.Instance;
        _ethereumEcdsa = new EthereumEcdsa(_specProvider.ChainId);
        _blockTree = Substitute.For<IBlockTree>();
        _comparer = new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer();
        _txPoolConfig = new TxPoolConfig();
        IChainHeadSpecProvider headSpecProvider = Substitute.For<IChainHeadSpecProvider>();
        headSpecProvider.GetCurrentHeadSpec().Returns(Eip8141Prototype.Instance);
        _headInfo = new TestChainHeadInfoProvider { SpecProvider = headSpecProvider };
    }

    [TearDown]
    public void TearDown() => _broadcaster?.Dispose();

    [Test]
    public void Only_the_registered_connection_can_remove_a_gossip_peer()
    {
        CreateBroadcasterWithManualTimer(_headInfo);
        RecordingTxPoolPeer registered = new(TestItem.PublicKeyA);
        RecordingTxPoolPeer duplicate = new(TestItem.PublicKeyA);
        _broadcaster.AddPeer(registered);

        bool removedDuplicate = _broadcaster.RemovePeer(duplicate);
        bool removedRegistered = _broadcaster.RemovePeer(registered);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(removedDuplicate, Is.False);
            Assert.That(removedRegistered, Is.True);
        }
    }

    [Test]
    public void Broadcast_failure_restarts_timer()
    {
        IChainHeadInfoProvider headInfo = Substitute.For<IChainHeadInfoProvider>();
        headInfo.IsProcessingBlock.Returns(_ => throw new InvalidOperationException());
        ITimer timer = CreateBroadcasterWithManualTimer(headInfo);

        Assert.Throws<InvalidOperationException>(() => timer.Elapsed += Raise.Event());

        timer.Received(1).Enabled = true;
    }

    [Test]
    public void Broadcast_failure_drops_the_failed_batch()
    {
        ITxGossipPolicy policy = Substitute.For<ITxGossipPolicy>();
        policy.CanGossipTransactions.Returns(_ => throw new InvalidOperationException(), _ => true);
        policy.ShouldGossipTransaction(Arg.Any<Transaction>()).Returns(true);
        ITimer timer = CreateBroadcasterWithManualTimer(Substitute.For<IChainHeadInfoProvider>(), policy);
        RecordingTxPoolPeer peer = new(TestItem.PublicKeyA);
        _broadcaster.AddPeer(peer);
        _broadcaster.Broadcast(Build.A.Transaction.SignedAndResolved().TestObject, isPersistent: false);

        Assert.Throws<InvalidOperationException>(() => timer.Elapsed += Raise.Event());
        timer.Elapsed += Raise.Event();
        timer.Elapsed += Raise.Event();

        Assert.That(peer.Sent, Is.Empty);
    }

    private ITimer CreateBroadcasterWithManualTimer(IChainHeadInfoProvider headInfo, ITxGossipPolicy? policy = null)
    {
        ITimer timer = Substitute.For<ITimer>();
        ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
        timerFactory.CreateTimer(Arg.Any<TimeSpan>()).Returns(timer);
        _broadcaster = new TxBroadcaster(_comparer, timerFactory, _txPoolConfig, headInfo, _logManager, policy);
        timer.ClearReceivedCalls();
        return timer;
    }

    [Test]
    public void should_not_broadcast_persisted_tx_to_peer_too_quickly()
    {
        ManualTimestamper timestamper = new(DateTime.UtcNow);
        _txPoolConfig = new TxPoolConfig() { PeerNotificationThreshold = 100 };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager, timestamper: timestamper);
        _headInfo.CurrentBaseFee = 0.GWei;

        int addedTxsCount = TestItem.PrivateKeys.Length;
        Transaction[] transactions = new Transaction[addedTxsCount];

        Parallel.For(0, addedTxsCount, i =>
        {
            transactions[i] = Build.A.Transaction
                .WithGasPrice(i.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i])
                .TestObject;

            _broadcaster.Broadcast(transactions[i], true);
        });

        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(addedTxsCount));

        RecordingTxPoolPeer peer = new(TestItem.PublicKeyA);

        _broadcaster.AddPeer(peer);

        Assert.That(peer.BatchCount(sendFullTx: true), Is.EqualTo(0));

        _broadcaster.BroadcastPersistentTxs();
        _broadcaster.BroadcastPersistentTxs();
        _broadcaster.BroadcastPersistentTxs();
        _broadcaster.BroadcastPersistentTxs();
        _broadcaster.BroadcastPersistentTxs();

        Assert.That(peer.BatchCount(sendFullTx: true), Is.EqualTo(1));

        // Advance time by 2 seconds (throttle is 1 second)
        timestamper.Add(TimeSpan.FromSeconds(2));

        Assert.That(peer.BatchCount(sendFullTx: true), Is.EqualTo(1));

        _broadcaster.BroadcastPersistentTxs();
        _broadcaster.BroadcastPersistentTxs();
        _broadcaster.BroadcastPersistentTxs();
        _broadcaster.BroadcastPersistentTxs();
        _broadcaster.BroadcastPersistentTxs();

        Assert.That(peer.BatchCount(sendFullTx: true), Is.EqualTo(2));
    }

    [Test]
    public void should_pick_best_persistent_txs_to_broadcast([Values(1, 2, 99, 100, 101, 1000)] int threshold)
    {
        _txPoolConfig = new TxPoolConfig() { PeerNotificationThreshold = threshold };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        _headInfo.CurrentBaseFee = 0.GWei;

        int addedTxsCount = TestItem.PrivateKeys.Length;
        Transaction[] transactions = new Transaction[addedTxsCount];

        Parallel.For(0, addedTxsCount, i =>
        {
            transactions[i] = Build.A.Transaction
                .WithGasPrice(i.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i])
                .TestObject;

            _broadcaster.Broadcast(transactions[i], true);
        });

        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(addedTxsCount));

        IList<Transaction> pickedTxs = _broadcaster.GetPersistentTxsToSend().TransactionsToSend!;

        int expectedCount = Math.Min(addedTxsCount * threshold / 100 + 1, addedTxsCount);
        Assert.That(pickedTxs.Count, Is.EqualTo(expectedCount));

        List<Transaction> expectedTxs = [];

        for (int i = 1; i <= expectedCount; i++)
        {
            expectedTxs.Add(transactions[addedTxsCount - i]);
        }

        Assert.That(pickedTxs, Is.EquivalentTo(expectedTxs).UsingTransactionComparer());
    }

    [Test]
    public void should_add_light_form_of_blob_txs_to_persistent_txs_but_not_return_if_requested([Values(true, false)] bool isBlob)
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        Transaction tx = Build.A.Transaction
            .WithType(isBlob ? TxType.Blob : TxType.EIP1559)
            .WithShardBlobTxTypeAndFieldsIfBlobTx()
            .SignedAndResolved().TestObject;

        _broadcaster.Broadcast(tx, true);
        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_broadcaster.GetSnapshot().FirstOrDefault()?.Transaction, Is.EqualTo(isBlob ? new LightTransaction(tx) : tx).UsingTransactionComparer());

            Assert.That(_broadcaster.TryGetPersistentTx(tx.Hash, out MempoolTransaction? returnedTx), Is.EqualTo(!isBlob));
            Assert.That(returnedTx?.Transaction, Is.EqualTo(isBlob ? null : tx).UsingTransactionComparer());
        }
    }

    [Test]
    public void should_announce_details_of_full_blob_tx()
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields()
            .SignedAndResolved().MempoolTestObject;

        Transaction lightTx = new LightTransaction(tx);
        LightTransaction copiedLightTx = new(lightTx);

        int size = tx.GetLength();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(size, Is.EqualTo(131320));
            Assert.That(lightTx.GetNetworkLength(), Is.EqualTo(size));
            Assert.That(copiedLightTx.NetworkLength, Is.EqualTo(size), "a copy of a light record keeps its network length");
            Assert.That(copiedLightTx.ProofVersion, Is.EqualTo(tx.NetworkWrapper!.Version));
            Assert.That(copiedLightTx.GetElidedNetworkEncodingSize(), Is.EqualTo(((LightTransaction)lightTx).GetElidedNetworkEncodingSize()));
        }

        _broadcaster.Broadcast(lightTx, true);
        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(1));
        Assert.That(_broadcaster.GetSnapshot().FirstOrDefault()?.Transaction, Is.EqualTo(lightTx).UsingTransactionComparer());

        RecordingTxPoolPeer peer = new(TestItem.PublicKeyA);

        _broadcaster.AddPeer(peer);
        _broadcaster.BroadcastPersistentTxs();

        Assert.That(peer.Batches.Count(batch => !batch.SendFullTx && batch.Txs[0].GetNetworkLength() == size), Is.EqualTo(1));
    }

    [Test]
    public void should_reuse_precomputed_blob_announcement_across_peers([Values] bool isPrecomputed)
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        _headInfo.CurrentBaseFee = 0.GWei;
        RecordingTxPoolPeer firstPeer = new(TestItem.PublicKeyA);
        RecordingTxPoolPeer secondPeer = new(TestItem.PublicKeyB);
        _broadcaster.AddPeer(firstPeer);
        _broadcaster.AddPeer(secondPeer);
        MempoolTransaction tx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields()
            .SignedAndResolved()
            .MempoolTestObject;
        MempoolTransaction input = isPrecomputed ? new LightTransaction(tx) : tx;

        _broadcaster.Broadcast(input, isPersistent: true);

        Transaction firstAnnouncement = firstPeer.Sent.Single();
        Transaction secondAnnouncement = secondPeer.Sent.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstAnnouncement, Is.TypeOf<LightTransaction>());
            Assert.That(secondAnnouncement, Is.SameAs(firstAnnouncement));
            Assert.That(firstAnnouncement, isPrecomputed ? Is.SameAs(input.Transaction) : Is.Not.SameAs(input.Transaction));

            LightTransaction announced = (LightTransaction)firstAnnouncement;
            Assert.That(announced.NetworkLength, Is.EqualTo(tx.GetLength()));
            Assert.That(announced.BlobCellMask, Is.EqualTo(tx.NetworkWrapper!.GetAvailableCellMask()));
            Assert.That(announced.ProofVersion, Is.EqualTo(tx.NetworkWrapper.Version));
        }
    }

    // The announcement predicate must be CarriesBlobs, not SupportsBlobs: an EIP-8141 frame transaction carries
    // blobs as a type-6, so the type-only SupportsBlobs check misses it and the full sidecar-bearing tx would be
    // handed to every peer instead of the light record. A master merge has silently reverted this once already.
    [Test]
    public void should_announce_a_blob_carrying_frame_tx_as_a_light_transaction()
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        RecordingTxPoolPeer peer = new(TestItem.PublicKeyA);
        _broadcaster.AddPeer(peer);

        Transaction tx = Build.A.Transaction
            .WithNonce(0UL)
            .WithShardBlobTxTypeAndFields()
            .SignedAndResolved()
            .TestObject;
        tx.Type = TxType.FrameTx;
        tx.Frames = [];
        tx.Hash = tx.CalculateHash();

        // Guards the discrimination this test exists for: the two predicates must disagree on this fixture,
        // or it cannot tell them apart and the regression it covers would pass unnoticed.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.CarriesBlobs, Is.True);
            Assert.That(tx.SupportsBlobs, Is.False);
        }

        _broadcaster.Broadcast(tx, isPersistent: true);

        Assert.That(peer.Sent.Single(), Is.TypeOf<LightTransaction>());
    }

    [Test]
    public void should_skip_large_or_blob_txs_when_picking_best_persistent_txs_to_broadcast(
        [Values(1, 2, 25, 50, 99, 100, 101, 1000)] int threshold,
        [Values(true, false)] bool useBlobTxs)
    {
        _txPoolConfig = new TxPoolConfig() { PeerNotificationThreshold = threshold };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        _headInfo.CurrentBaseFee = 0.GWei;

        // add 256 transactions, 10% of them are not broadcast (large or blob)
        int addedTxsCount = TestItem.PrivateKeys.Length;
        Transaction[] transactions = new Transaction[addedTxsCount];

        Parallel.For(0, addedTxsCount, i =>
        {
            bool isSpecial = i % 10 == 0;
            TransactionBuilder<Transaction> builder = Build.A.Transaction
                .WithGasPrice((addedTxsCount - i - 1).GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i]);

            if (useBlobTxs)
            {
                builder.WithType(isSpecial ? TxType.Blob : TxType.Legacy)
                    .WithShardBlobTxTypeAndFieldsIfBlobTx();
            }
            else
            {
                builder.WithType(TxType.EIP1559)
                    .WithData(isSpecial ? new byte[4 * 1024] : []);
            }

            transactions[i] = builder.TestObject;
            _broadcaster.Broadcast(transactions[i], true);
        });

        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(addedTxsCount));

        // count numbers of expected hashes and full transactions
        int expectedCountTotal = Math.Min(addedTxsCount * threshold / 100 + 1, addedTxsCount);
        int expectedCountOfHashes = expectedCountTotal / 10 + 1;
        int expectedCountOfFullTxs = expectedCountTotal - expectedCountOfHashes;

        // prepare list of expected full transactions and hashes
        (IList<Transaction> expectedFullTxs, IList<Hash256> expectedHashes) = GetTxsAndHashesExpectedToBroadcast(transactions, expectedCountTotal);

        // get hashes and full transactions to broadcast
        (IList<Transaction>? pickedFullTxs, IList<Transaction>? pickedHashes) = _broadcaster.GetPersistentTxsToSend();

        // check if numbers of full transactions and hashes are correct
        CheckCorrectness(pickedFullTxs!, expectedCountOfFullTxs);
        CheckCorrectness(pickedHashes!, expectedCountOfHashes);

        // check if full transactions and hashes returned by broadcaster are as expected
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pickedFullTxs, Is.EquivalentTo(expectedFullTxs).UsingTransactionComparer());
            Assert.That(expectedHashes, Is.EquivalentTo(pickedHashes!.Select(static t => t.Hash).ToArray()));
        }
    }

    [Test]
    public void should_not_pick_txs_with_GasPrice_lower_than_CurrentBaseFee([Values(1, 2, 99, 100, 101, 1000)] int threshold)
    {
        _txPoolConfig = new TxPoolConfig() { PeerNotificationThreshold = threshold };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        const int currentBaseFeeInGwei = 250;
        _headInfo.CurrentBaseFee = currentBaseFeeInGwei.GWei;
        Block headBlock = Build.A.Block
            .WithNumber(MainnetSpecProvider.LondonBlockNumber)
            .WithBaseFeePerGas(currentBaseFeeInGwei.GWei)
            .TestObject;
        _blockTree.Head.Returns(headBlock);

        int addedTxsCount = TestItem.PrivateKeys.Length;
        Transaction[] transactions = new Transaction[addedTxsCount];

        Parallel.For(0, addedTxsCount, i =>
        {
            transactions[i] = Build.A.Transaction
                .WithGasPrice(i.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i])
                .TestObject;

            _broadcaster.Broadcast(transactions[i], true);
        });

        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(addedTxsCount));

        IList<Transaction> pickedTxs = _broadcaster.GetPersistentTxsToSend().TransactionsToSend!;

        int expectedCount = Math.Min(addedTxsCount * threshold / 100 + 1, addedTxsCount - currentBaseFeeInGwei);
        Assert.That(pickedTxs.Count, Is.EqualTo(expectedCount));

        List<Transaction> expectedTxs = [];

        for (int i = 1; i <= expectedCount; i++)
        {
            expectedTxs.Add(transactions[addedTxsCount - i]);
        }

        Assert.That(pickedTxs, Is.EquivalentTo(expectedTxs).UsingTransactionComparer());
    }

    [TestCase(0, false)]
    [TestCase(69, false)]
    [TestCase(70, true)]
    [TestCase(100, true)]
    [TestCase(150, true)]
    public void should_not_broadcast_tx_with_MaxFeePerGas_lower_than_70_percent_of_CurrentBaseFee(int maxFeePerGas, bool shouldBroadcast)
    {
        _headInfo.CurrentBaseFee = (UInt256)100;

        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        ITxPoolPeer peer = Substitute.For<ITxPoolPeer>();
        peer.Id.Returns(TestItem.PublicKeyA);
        _broadcaster.AddPeer(peer);

        Transaction transaction = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithMaxFeePerGas((UInt256)maxFeePerGas)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
            .TestObject;

        _broadcaster.Broadcast(transaction, true);

        // tx should be immediately broadcasted only if MaxFeePerGas is equal at least 70% of current base fee
        peer.Received(shouldBroadcast ? 1 : 0).SendNewTransaction(Arg.Any<Transaction>());

        // tx should only be added to persistent collection, if it is above the fee restriction
        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(shouldBroadcast ? 1 : 0));
    }

    [Test]
    public void should_not_pick_1559_txs_with_MaxFeePerGas_lower_than_CurrentBaseFee([Values(1, 2, 99, 100, 101, 1000)] int threshold)
    {
        _txPoolConfig = new TxPoolConfig() { PeerNotificationThreshold = threshold };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        const int currentBaseFeeInGwei = 250;
        _headInfo.CurrentBaseFee = currentBaseFeeInGwei.GWei;
        Block headBlock = Build.A.Block
            .WithNumber(MainnetSpecProvider.LondonBlockNumber)
            .WithBaseFeePerGas(currentBaseFeeInGwei.GWei)
            .TestObject;
        _blockTree.Head.Returns(headBlock);

        int addedTxsCount = TestItem.PrivateKeys.Length;
        Transaction[] transactions = new Transaction[addedTxsCount];

        Parallel.For(0, addedTxsCount, i =>
        {
            transactions[i] = Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithMaxFeePerGas(i.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i])
                .TestObject;

            _broadcaster.Broadcast(transactions[i], true);
        });

        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(addedTxsCount));

        IList<Transaction> pickedTxs = _broadcaster.GetPersistentTxsToSend().TransactionsToSend!;

        int expectedCount = Math.Min(addedTxsCount * threshold / 100 + 1, addedTxsCount - currentBaseFeeInGwei);
        Assert.That(pickedTxs.Count, Is.EqualTo(expectedCount));

        List<Transaction> expectedTxs = [];

        for (int i = 1; i <= expectedCount; i++)
        {
            expectedTxs.Add(transactions[addedTxsCount - i]);
        }

        Assert.That(pickedTxs, Is.EquivalentTo(expectedTxs).UsingTransactionComparer(nameof(Transaction.MaxFeePerGas)));
    }

    [Test]
    public void should_not_pick_blob_txs_with_MaxFeePerBlobGas_lower_than_CurrentFeePerBlobGas([Values(1, 2, 99, 100, 101, 1000)] int threshold)
    {
        _txPoolConfig = new TxPoolConfig() { PeerNotificationThreshold = threshold };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        const int currentFeePerBlobGas = 250;
        _headInfo.CurrentFeePerBlobGas = currentFeePerBlobGas.GWei;

        // add 256 transactions with MaxFeePerBlobGas 0-255
        int addedTxsCount = TestItem.PrivateKeys.Length;
        Transaction[] transactions = new Transaction[addedTxsCount];

        Parallel.For(0, addedTxsCount, i =>
        {
            transactions[i] = Build.A.Transaction
                .WithShardBlobTxTypeAndFields()
                .WithMaxFeePerBlobGas(i.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeys[i])
                .TestObject;
        });

        for (int i = 0; i < addedTxsCount; i++)
        {
            _broadcaster.Broadcast(transactions[i], true);
        }

        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(addedTxsCount));

        // count number of expected hashes to broadcast
        int expectedCount = Math.Min(addedTxsCount * threshold / 100 + 1, addedTxsCount - currentFeePerBlobGas);

        // prepare list of expected hashes to broadcast
        List<Transaction> expectedTxs = [];
        for (int i = 1; i <= expectedCount; i++)
        {
            expectedTxs.Add(transactions[addedTxsCount - i]);
        }

        // get actual hashes to broadcast
        IList<Transaction> pickedHashes = _broadcaster.GetPersistentTxsToSend().HashesToSend!;

        // check if number of hashes to broadcast is correct
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pickedHashes.Count, Is.EqualTo(expectedCount));

            // check if number of hashes to broadcast (with MaxFeePerBlobGas >= current) is correct
            Assert.That(expectedTxs.Count(static t => t.MaxFeePerBlobGas >= (UInt256)currentFeePerBlobGas), Is.EqualTo(expectedCount));
        }
    }

    [Test]
    public void should_pick_tx_with_lowest_nonce_from_bucket()
    {
        _txPoolConfig = new TxPoolConfig() { PeerNotificationThreshold = 5 };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        _headInfo.CurrentBaseFee = 0.GWei;

        const int addedTxsCount = 5;
        Transaction[] transactions = new Transaction[addedTxsCount];

        Parallel.For(0, addedTxsCount, i =>
        {
            transactions[i] = Build.A.Transaction
                .WithNonce((ulong)i)
                .WithGasPrice(i.GWei)
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;

            _broadcaster.Broadcast(transactions[i], true);
        });
        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(addedTxsCount));

        IList<Transaction> pickedTxs = _broadcaster.GetPersistentTxsToSend().TransactionsToSend!;
        Assert.That(pickedTxs.Count, Is.EqualTo(1));

        List<Transaction> expectedTxs = [transactions[0]];
        Assert.That(pickedTxs, Is.EquivalentTo(expectedTxs).UsingTransactionComparer());
    }

    /// <remarks>EIP-8250 sequences advance per domain, so a persistent transaction whose sequence is numerically
    /// at or below the included one is superseded only when the two share a domain.</remarks>
    [Test]
    public void EnsureStopBroadcastUpToNonce_supersedes_only_the_included_transactions_nonce_domain([Values] bool includeKeyed)
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        Transaction keyOne = PersistentTx(TestItem.KeccakA, 0, [(UInt256)1]);
        Transaction keyTwo = PersistentTx(TestItem.KeccakB, 0, [(UInt256)2]);
        Transaction accountDomain = PersistentTx(TestItem.KeccakC, 0, null);
        foreach (Transaction tx in new[] { keyOne, keyTwo, accountDomain })
        {
            _broadcaster.Broadcast(tx, true);
        }

        _broadcaster.EnsureStopBroadcastUpToNonce(includeKeyed ? keyOne : accountDomain);

        Assert.That(_broadcaster.GetSnapshot().Select(static tx => tx.Transaction),
            Is.EquivalentTo(includeKeyed ? new[] { keyTwo, accountDomain } : new[] { keyOne, keyTwo }));
    }

    /// <remarks>The control for the case above: inside one domain every sequence at or below the included one
    /// is still superseded.</remarks>
    [Test]
    public void EnsureStopBroadcastUpToNonce_stops_the_account_domain_up_to_the_included_nonce()
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        Transaction first = PersistentTx(TestItem.KeccakA, 0, null);
        Transaction included = PersistentTx(TestItem.KeccakB, 1, null);
        Transaction later = PersistentTx(TestItem.KeccakC, 2, null);
        foreach (Transaction tx in new[] { first, included, later })
        {
            _broadcaster.Broadcast(tx, true);
        }

        _broadcaster.EnsureStopBroadcastUpToNonce(included);

        Assert.That(_broadcaster.GetSnapshot().Select(static tx => tx.Transaction), Is.EquivalentTo(new[] { later }));
    }

    /// <remarks>Inclusion consumes every key the transaction names, so a persistent entry that shares one is
    /// permanently unmineable however the two key sets differ; a disjoint one is untouched.</remarks>
    [Test]
    public void EnsureStopBroadcastUpToNonce_supersedes_a_persistent_transaction_sharing_a_nonce_key()
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        Transaction overlapping = PersistentTx(TestItem.KeccakA, 5, [(UInt256)1]);
        Transaction disjoint = PersistentTx(TestItem.KeccakB, 5, [(UInt256)3]);
        foreach (Transaction tx in new[] { overlapping, disjoint })
        {
            _broadcaster.Broadcast(tx, true);
        }

        _broadcaster.EnsureStopBroadcastUpToNonce(PersistentTx(TestItem.KeccakC, 5, [(UInt256)1, (UInt256)2]));

        Assert.That(_broadcaster.GetSnapshot().Select(static tx => tx.Transaction), Is.EquivalentTo(new[] { disjoint }));
    }

    /// <summary>A locally submitted transaction of one sender, distinguished from its siblings by hash and by
    /// which nonce domain <paramref name="nonceKeys"/> selects.</summary>
    private static Transaction PersistentTx(Hash256 hash, ulong nonce, UInt256[]? nonceKeys) =>
        Build.A.Transaction
            .WithType(nonceKeys is null ? TxType.EIP1559 : TxType.FrameTx)
            .WithNonce(nonce)
            .WithNonceKeys(nonceKeys)
            .WithSenderAddress(TestItem.AddressA)
            .WithHash(hash)
            .TestObject;

    [Test]
    public void should_broadcast_local_tx_immediately_after_receiving_it()
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        ITxPoolPeer peer = Substitute.For<ITxPoolPeer>();
        peer.Id.Returns(TestItem.PublicKeyA);
        _broadcaster.AddPeer(peer);

        Transaction localTx = Build.A.Transaction
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
            .TestObject;

        _broadcaster.Broadcast(localTx, true);

        peer.Received().SendNewTransaction(localTx);
    }

    [Test]
    public void should_broadcast_full_local_tx_immediately_after_receiving_it()
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        _headInfo.CurrentBaseFee = 0.GWei;

        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyA, TestItem.IPEndPointA));
        ITxPoolPeer eth68Handler = new Eth68ProtocolHandler(session,
            Substitute.For<IMessageSerializationService>(),
            Substitute.For<INodeStatsManager>(),
            Substitute.For<ISyncServer>(),
            RunImmediatelyScheduler.Instance,
            Substitute.For<ITxPool>(),
            Substitute.For<IGossipPolicy>(),
            Substitute.For<IForkInfo>(),
            Substitute.For<ILogManager>(),
            Substitute.For<ITxPoolConfig>(),
            Substitute.For<IChainHeadSpecProvider>());
        _broadcaster.AddPeer(eth68Handler);

        Transaction localTx = Build.A.Transaction
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
            .TestObject;

        _broadcaster.Broadcast(localTx, true);

        session.Received(1).DeliverMessage(Arg.Any<TransactionsMessage>());
    }

    [Test]
    public void should_broadcast_hash_of_blob_local_tx_to_eth68_peers_immediately_after_receiving_it()
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        ISession session67 = Substitute.For<ISession>();
        session67.Node.Returns(new Node(TestItem.PublicKeyA, TestItem.IPEndPointA));
        ITxPoolPeer eth67Handler = new Eth67ProtocolHandler(session67,
            Substitute.For<IMessageSerializationService>(),
            Substitute.For<INodeStatsManager>(),
            Substitute.For<ISyncServer>(),
            RunImmediatelyScheduler.Instance,
            Substitute.For<ITxPool>(),
            Substitute.For<IGossipPolicy>(),
            Substitute.For<IForkInfo>(),
            Substitute.For<ILogManager>());

        ISession session68 = Substitute.For<ISession>();
        session68.Node.Returns(new Node(TestItem.PublicKeyB, TestItem.IPEndPointB));
        ITxPoolPeer eth68Handler = new Eth68ProtocolHandler(session68,
            Substitute.For<IMessageSerializationService>(),
            Substitute.For<INodeStatsManager>(),
            Substitute.For<ISyncServer>(),
            RunImmediatelyScheduler.Instance,
            Substitute.For<ITxPool>(),
            Substitute.For<IGossipPolicy>(),
            Substitute.For<IForkInfo>(),
            Substitute.For<ILogManager>(),
            Substitute.For<ITxPoolConfig>(),
            Substitute.For<IChainHeadSpecProvider>());

        Transaction localTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields()
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
            .TestObject;

        _broadcaster.AddPeer(eth67Handler);
        _broadcaster.AddPeer(eth68Handler);

        _broadcaster.Broadcast(localTx, true);

        session67.DidNotReceive().DeliverMessage(Arg.Any<TransactionsMessage>());
        session67.DidNotReceive().DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage>());
        session67.DidNotReceive().DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage68>());

        session68.DidNotReceive().DeliverMessage(Arg.Any<TransactionsMessage>());
        session68.DidNotReceive().DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage>());
        session68.Received(1).DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage68>());
    }

    [TestCase(1_000, true)]
    [TestCase(4 * 1024, true)]
    [TestCase(4 * 1024 + 1, false)]
    [TestCase(128 * 1024, false)]
    [TestCase(128 * 1024 + 1, false)]
    [TestCase(1_000_000, false)]
    public void should_broadcast_full_local_tx_up_to_max_size_and_only_announce_if_larger(int txSize, bool shouldBroadcastFullTx)
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        ISession session68 = Substitute.For<ISession>();
        session68.Node.Returns(new Node(TestItem.PublicKeyB, TestItem.IPEndPointB));
        ITxPoolPeer eth68Handler = new Eth68ProtocolHandler(session68,
            Substitute.For<IMessageSerializationService>(),
            Substitute.For<INodeStatsManager>(),
            Substitute.For<ISyncServer>(),
            RunImmediatelyScheduler.Instance,
            Substitute.For<ITxPool>(),
            Substitute.For<IGossipPolicy>(),
            Substitute.For<IForkInfo>(),
            Substitute.For<ILogManager>(),
            Substitute.For<ITxPoolConfig>(),
            Substitute.For<IChainHeadSpecProvider>());

        Transaction localTx = Build.A.Transaction
            .WithData(new byte[txSize])
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
            .TestObject;

        int draftTxSize = localTx.GetLength();
        if (draftTxSize > txSize)
        {
            localTx = Build.A.Transaction
                .WithData(new byte[2 * txSize - draftTxSize])
                .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
                .TestObject;
        }
        Assert.That(localTx.GetLength(), Is.EqualTo(txSize));

        _broadcaster.AddPeer(eth68Handler);
        _broadcaster.Broadcast(localTx, true);

        if (shouldBroadcastFullTx)
        {
            session68.Received(1).DeliverMessage(Arg.Any<TransactionsMessage>());
            session68.DidNotReceive().DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage68>());
        }
        else
        {
            session68.DidNotReceive().DeliverMessage(Arg.Any<TransactionsMessage>());
            session68.Received(1).DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage68>());
        }
        session68.DidNotReceive().DeliverMessage(Arg.Any<NewPooledTransactionHashesMessage>());
    }

    [TestCase(true, true, 1)]
    [TestCase(false, true, 0)]
    [TestCase(true, false, 0)]
    [TestCase(false, false, 0)]
    public void should_check_tx_policy_for_broadcast(bool canGossipTransactions, bool shouldGossipTransaction, int received)
    {
        ITxGossipPolicy txGossipPolicy = Substitute.For<ITxGossipPolicy>();
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager, txGossipPolicy);
        _headInfo.CurrentBaseFee = 0.GWei;

        ISession session = Substitute.For<ISession>();
        session.Node.Returns(new Node(TestItem.PublicKeyA, TestItem.IPEndPointA));
        ITxPoolPeer eth68Handler = new Eth68ProtocolHandler(session,
            Substitute.For<IMessageSerializationService>(),
            Substitute.For<INodeStatsManager>(),
            Substitute.For<ISyncServer>(),
            RunImmediatelyScheduler.Instance,
            Substitute.For<ITxPool>(),
            Substitute.For<IGossipPolicy>(),
            Substitute.For<IForkInfo>(),
            Substitute.For<ILogManager>(),
            Substitute.For<ITxPoolConfig>(),
            Substitute.For<IChainHeadSpecProvider>());
        _broadcaster.AddPeer(eth68Handler);

        Transaction localTx = Build.A.Transaction
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
            .TestObject;

        txGossipPolicy.CanGossipTransactions.Returns(canGossipTransactions);
        txGossipPolicy.ShouldGossipTransaction(localTx).Returns(shouldGossipTransaction);

        _broadcaster.Broadcast(localTx, true);

        session.Received(received).DeliverMessage(Arg.Any<TransactionsMessage>());
    }

    [Test]
    public void should_rebroadcast_all_persistent_transactions_if_PeerNotificationThreshold_is_100([Values(true, false)] bool shouldBroadcastAll)
    {
        _txPoolConfig = new TxPoolConfig() { Size = 100, PeerNotificationThreshold = shouldBroadcastAll ? 100 : 5 };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        Parallel.For(0, _txPoolConfig.Size, i =>
        {
            Transaction tx = Build.A.Transaction
                .WithNonce((ulong)i)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            _broadcaster.Broadcast(tx, true);
        });

        Transaction[] pickedTxs = _broadcaster.GetPersistentTxsToSend().TransactionsToSend!.ToArray();
        Assert.That(pickedTxs.Length, Is.EqualTo(shouldBroadcastAll ? 100 : 1));

        for (int i = 0; i < pickedTxs.Length; i++)
        {
            Assert.That(pickedTxs[i].Nonce, Is.EqualTo((ulong)i));
        }
    }

    [TestCase(0, 0)]
    [TestCase(2, 1)]
    [TestCase(3, 2)]
    [TestCase(7, 4)]
    [TestCase(8, 5)]
    [TestCase(100, 70)]
    [TestCase(9999, 6999)]
    [TestCase(10000, 7000)]
    public void should_calculate_baseFeeThreshold_correctly(int baseFee, int expectedThreshold)
    {
        _headInfo.CurrentBaseFee = (UInt256)baseFee;
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        Assert.That(_broadcaster.CalculateBaseFeeThreshold(), Is.EqualTo((UInt256)expectedThreshold));
    }

    [Test]
    public void calculation_of_baseFeeThreshold_should_handle_overflow_correctly([Values(0, 70, 100, 101, 500)] int threshold, [Values(2, 3, 4, 5, 6, 7, 8, 9, 10, 11)] int divisor)
    {
        UInt256.Divide(UInt256.MaxValue, (UInt256)divisor, out UInt256 baseFee);
        _headInfo.CurrentBaseFee = baseFee;

        _txPoolConfig = new TxPoolConfig() { MinBaseFeeThreshold = threshold };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        UInt256.Divide(baseFee, 100, out UInt256 onePercentOfBaseFee);
        bool overflow = UInt256.MultiplyOverflow(onePercentOfBaseFee, (UInt256)threshold, out UInt256 lessAccurateBaseFeeThreshold);

        Assert.That(_broadcaster.CalculateBaseFeeThreshold(), Is.EqualTo(UInt256.MultiplyOverflow(baseFee, (UInt256)threshold, out UInt256 baseFeeThreshold)
                ? overflow ? UInt256.MaxValue : lessAccurateBaseFeeThreshold
                : baseFeeThreshold));
    }

    [Test]
    public void can_correctly_broadcast_light_transactions_without_wrappers([Values] ProofVersion proofVersion, [Values] bool versionMatches)
    {
        // Arrange
        IChainHeadInfoProvider mockChainHeadInfoProvider = Substitute.For<IChainHeadInfoProvider>();
        mockChainHeadInfoProvider.CurrentProofVersion.Returns(proofVersion);
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.IsEip7594Enabled.Returns(versionMatches ? proofVersion == ProofVersion.V1 : proofVersion == ProofVersion.V0);

        SpecDrivenTxGossipPolicy gossipPolicy = new(mockChainHeadInfoProvider);

        MempoolTransaction blobTransaction = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: spec)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
            .MempoolTestObject;

        LightTransaction lightTransaction = new(blobTransaction);

        // Act
        bool result = gossipPolicy.ShouldGossipTransaction(lightTransaction);

        // Assert
        Assert.That(result, Is.EqualTo(versionMatches), "LightTransaction from blob transaction should be gossiped when proof version matches.");
    }

    [Test]
    public void Gossips_frame_blob_tx_only_with_current_proof_version_sidecar([Values] ProofVersion proofVersion, [Values] bool versionMatches)
    {
        IChainHeadInfoProvider mockChainHeadInfoProvider = Substitute.For<IChainHeadInfoProvider>();
        mockChainHeadInfoProvider.CurrentProofVersion.Returns(proofVersion);
        SpecDrivenTxGossipPolicy gossipPolicy = new(mockChainHeadInfoProvider);

        ProofVersion wrapperVersion = versionMatches
            ? proofVersion
            : proofVersion == ProofVersion.V1 ? ProofVersion.V0 : ProofVersion.V1;

        Transaction frameBlobTx = new()
        {
            Type = TxType.FrameTx,
            SenderAddress = TestItem.AddressA,
            BlobVersionedHashes = [new byte[32]],
        };
        LightTransaction pooledFrameBlobTx = new(new MempoolTransaction(frameBlobTx, new ShardBlobNetworkWrapper([], [], [], wrapperVersion)));

        Assert.That(gossipPolicy.ShouldGossipTransaction(pooledFrameBlobTx), Is.EqualTo(versionMatches));
    }

    [Test]
    public void Withholds_frame_blob_tx_lacking_a_sidecar()
    {
        IChainHeadInfoProvider mockChainHeadInfoProvider = Substitute.For<IChainHeadInfoProvider>();
        mockChainHeadInfoProvider.CurrentProofVersion.Returns(ProofVersion.V1);
        SpecDrivenTxGossipPolicy gossipPolicy = new(mockChainHeadInfoProvider);

        Transaction frameBlobTxNoWrapper = new()
        {
            Type = TxType.FrameTx,
            BlobVersionedHashes = [new byte[32]],
        };
        Transaction bloblessFrameTx = new() { Type = TxType.FrameTx };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gossipPolicy.ShouldGossipTransaction(frameBlobTxNoWrapper), Is.False);
            Assert.That(gossipPolicy.ShouldGossipTransaction(bloblessFrameTx), Is.True);
        }
    }

    // A blob record is announced as a frameless light transaction, so the policy has to read the paymaster it persisted.
    [Test]
    public void Withholds_frame_tx_paid_by_a_paymaster([Values] bool lightRecord)
    {
        FrameTxSponsoredGossipPolicy gossipPolicy = new();
        Transaction FrameTx(params TxFrame[] frames)
        {
            Transaction tx = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = frames };
            return lightRecord ? new LightTransaction(new MempoolTransaction(tx, null)) : tx;
        }

        Transaction sponsored = FrameTx(
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>()),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, TestItem.AddressD, gasLimit: 0, UInt256.Zero, Array.Empty<byte>()));
        Transaction selfPaying = FrameTx(
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, Array.Empty<byte>()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gossipPolicy.ShouldGossipTransaction(sponsored), Is.False);
            Assert.That(gossipPolicy.ShouldGossipTransaction(selfPaying), Is.True);
            Assert.That(gossipPolicy.ShouldGossipTransaction(Build.A.Transaction.TestObject), Is.True);
        }
    }

    // A withheld tx is never sent, so a rebroadcast slot it took would be lost to the per-head quota (one tx here) and
    // starve the node's other local txs.
    [Test]
    public void Withheld_tx_takes_no_rebroadcast_slot()
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager, new FrameTxSponsoredGossipPolicy());
        _headInfo.CurrentBaseFee = 0.GWei;
        Transaction ordinary = Build.A.Transaction.WithGasPrice(1.GWei).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
        Transaction sponsored = new()
        {
            Type = TxType.FrameTx,
            ChainId = _specProvider.ChainId,
            SenderAddress = TestItem.AddressA,
            Frames =
            [
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 50_000, UInt256.Zero, Array.Empty<byte>()),
                new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, TestItem.AddressD, gasLimit: 0, UInt256.Zero, Array.Empty<byte>()),
            ],
            GasLimit = 100_000,
            GasPrice = 10.GWei,
            MaxFee = (UInt256)1_000_000 * 10.GWei,
            DecodedMaxFeePerGas = 10.GWei,
        };
        sponsored.Hash = sponsored.CalculateHash();

        _broadcaster.Broadcast(ordinary, true);
        _broadcaster.Broadcast(sponsored, true);

        Assert.That(_broadcaster.GetPersistentTxsToSend().TransactionsToSend, Is.EqualTo(new[] { ordinary }));
    }

    // A V1 blob tx taken while the canonical head is still pre-Osaka is withheld only until the head moves on, so it
    // stays for rebroadcast, and until then it is skipped without spending the per-head quota (one tx here).
    [Test]
    public void Keeps_a_tx_the_head_withholds_and_rebroadcasts_it_once_the_head_moves()
    {
        ManualTimestamper timestamper = new(DateTime.UtcNow);
        _headInfo.CurrentProofVersion = ProofVersion.V0;
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager, new SpecDrivenTxGossipPolicy(_headInfo), timestamper);
        Transaction ordinary = Build.A.Transaction.WithGasPrice(1.GWei).SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
        MempoolTransaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(spec: Osaka.Instance)
            .WithMaxFeePerGas(10.GWei)
            .WithMaxPriorityFeePerGas(10.GWei)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
            .MempoolTestObject;

        bool keptBlobTx = _broadcaster.Broadcast(blobTx, true);
        _broadcaster.Broadcast(ordinary, true);
        RecordingTxPoolPeer peer = new(TestItem.PublicKeyC);
        _broadcaster.AddPeer(peer);
        _broadcaster.BroadcastPersistentTxs();
        Hash256[] sentBeforeOsaka = [.. peer.Sent.Select(static tx => tx.Hash!)];
        _headInfo.CurrentProofVersion = ProofVersion.V1;
        timestamper.Add(TimeSpan.FromSeconds(2));
        _broadcaster.BroadcastPersistentTxs();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(keptBlobTx, Is.True);
            Assert.That(sentBeforeOsaka, Is.EqualTo(new[] { ordinary.Hash }));
            Assert.That(peer.Sent.Skip(sentBeforeOsaka.Length).Select(static tx => tx.Hash), Is.EqualTo(new[] { blobTx.Transaction.Hash }));
        }
    }

    [Test]
    public void Timer_announces_each_gossipable_tx_once_to_every_peer()
    {
        Transaction[] transactions = new Transaction[6];
        for (int i = 0; i < transactions.Length; i++)
        {
            transactions[i] = Build.A.Transaction.WithNonce((ulong)i).TestObject;
        }
        ITxGossipPolicy gossipPolicy = Substitute.For<ITxGossipPolicy>();
        gossipPolicy.CanGossipTransactions.Returns(true);
        gossipPolicy.ShouldGossipTransaction(Arg.Any<Transaction>()).Returns(static call => call.Arg<Transaction>().Nonce % 2 == 0);
        ITimer timer = CreateManuallyTimedBroadcaster(gossipPolicy);
        RecordingTxPoolPeer[] peers = [new(TestItem.PublicKeyA), new(TestItem.PublicKeyB)];
        foreach (RecordingTxPoolPeer peer in peers) _broadcaster.AddPeer(peer);

        foreach (Transaction tx in transactions) _broadcaster.Broadcast(tx, isPersistent: false);
        timer.Elapsed += Raise.Event<EventHandler>(timer, EventArgs.Empty);

        Transaction[] gossipable = transactions.Where(static tx => tx.Nonce % 2 == 0).ToArray();
        using (Assert.EnterMultipleScope())
        {
            gossipPolicy.Received(transactions.Length).ShouldGossipTransaction(Arg.Any<Transaction>());
            foreach (RecordingTxPoolPeer peer in peers)
            {
                Assert.That(peer.Batches.Select(static batch => batch.SendFullTx), Is.All.False);
                Assert.That(peer.Sent, Is.EquivalentTo(gossipable));
            }
        }
    }

    [Test]
    public void Timer_skips_the_gossip_policy_when_nothing_can_be_sent([Values] bool canGossipTransactions)
    {
        ITxGossipPolicy gossipPolicy = Substitute.For<ITxGossipPolicy>();
        gossipPolicy.CanGossipTransactions.Returns(canGossipTransactions);
        gossipPolicy.ShouldGossipTransaction(Arg.Any<Transaction>()).Returns(true);
        ITimer timer = CreateManuallyTimedBroadcaster(gossipPolicy);
        if (!canGossipTransactions) _broadcaster.AddPeer(new RecordingTxPoolPeer(TestItem.PublicKeyA));
        _broadcaster.Broadcast(Build.A.Transaction.TestObject, isPersistent: false);

        timer.Elapsed += Raise.Event<EventHandler>(timer, EventArgs.Empty);

        gossipPolicy.DidNotReceive().ShouldGossipTransaction(Arg.Any<Transaction>());
    }

    [Test]
    public void Timer_keeps_running_when_the_gossip_policy_throws()
    {
        ITxGossipPolicy gossipPolicy = Substitute.For<ITxGossipPolicy>();
        gossipPolicy.CanGossipTransactions.Returns(true);
        gossipPolicy.ShouldGossipTransaction(Arg.Any<Transaction>()).Returns(static _ => throw new InvalidOperationException());
        ITimer timer = CreateManuallyTimedBroadcaster(gossipPolicy);
        RecordingTxPoolPeer peer = new(TestItem.PublicKeyA);
        _broadcaster.AddPeer(peer);
        _broadcaster.Broadcast(Build.A.Transaction.TestObject, isPersistent: false);

        Assert.That(() => timer.Elapsed += Raise.Event<EventHandler>(timer, EventArgs.Empty), Throws.Nothing);
        timer.Received(1).Enabled = true;
        Assert.That(peer.Sent, Is.Empty);
    }

    private ITimer CreateManuallyTimedBroadcaster(ITxGossipPolicy gossipPolicy)
    {
        ITimer timer = Substitute.For<ITimer>();
        ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
        timerFactory.CreateTimer(Arg.Any<TimeSpan>()).Returns(timer);
        _broadcaster = new TxBroadcaster(_comparer, timerFactory, _txPoolConfig, _headInfo, _logManager, gossipPolicy);
        return timer;
    }

    [Test]
    public async Task Should_not_send_null_tx_when_adding_concurrently_with_timer_swap()
    {
        // Regression for the gossip NRE seen on gnosis+Flat: BroadcastOnce used to lock on the
        // _accumulatedTemporaryTxs instance while the timer swapped that field by reference without taking the same
        // lock. A concurrent Add could then mutate the swapped-out List<T> and leave a null hole, later dereferenced
        // while gossiping (NullReferenceException in CompositeTxGossipPolicy.ShouldGossipTransaction).
        ITimer timer = Substitute.For<ITimer>();
        ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
        timerFactory.CreateTimer(Arg.Any<TimeSpan>()).Returns(timer);

        _broadcaster = new TxBroadcaster(_comparer, timerFactory, _txPoolConfig, _headInfo, _logManager);

        RecordingTxPoolPeer peer = new(TestItem.PublicKeyA);
        _broadcaster.AddPeer(peer);

        const int txCount = 30_000;
        Transaction[] transactions = new Transaction[txCount];
        for (int i = 0; i < txCount; i++)
        {
            transactions[i] = Build.A.Transaction.WithNonce((ulong)i).TestObject;
        }

        using System.Threading.CancellationTokenSource cts = new();

        // Keep firing the timer so NotifyPeers repeatedly swaps and flushes the accumulator while transactions are
        // still being added from other threads - this is the window the old lock failed to guard.
        Task ticker = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                timer.Elapsed += Raise.Event<EventHandler>(timer, EventArgs.Empty);
                System.Threading.Thread.Yield();
            }
        });

        try
        {
            Parallel.For(0, txCount, i => _broadcaster.Broadcast(transactions[i], isPersistent: false));
        }
        finally
        {
            // A failed broadcast must not leave the ticker spinning a core for the rest of the run.
            cts.Cancel();
        }
        await ticker;
        // Final flush of whatever was still accumulated after the adders finished.
        timer.Elapsed += Raise.Event<EventHandler>(timer, EventArgs.Empty);

        Transaction[] sent = peer.Sent.ToArray();
        Assert.That(sent, Has.None.Null, "A null transaction reached the peer - the accumulated tx list was corrupted by a data race.");
        Assert.That(sent.Length, Is.EqualTo(txCount), "Every broadcast transaction should be sent exactly once.");
        Assert.That(sent.Distinct().Count(), Is.EqualTo(txCount), "No transaction should be sent more than once.");
    }

    private (IList<Transaction> expectedTxs, IList<Hash256> expectedHashes) GetTxsAndHashesExpectedToBroadcast(Transaction[] transactions, int expectedCountTotal)
    {
        List<Transaction> expectedTxs = [];
        List<Hash256> expectedHashes = [];

        for (int i = 0; i < expectedCountTotal; i++)
        {
            Transaction tx = transactions[i];

            if (tx.CanBeBroadcast())
            {
                expectedTxs.Add(tx);
            }
            else
            {
                expectedHashes.Add(tx.Hash!);
            }
        }

        return (expectedTxs, expectedHashes);
    }

    private void CheckCorrectness(IList<Transaction> pickedTxs, int expectedCount)
    {
        if (expectedCount > 0)
        {
            Assert.That(pickedTxs.Count, Is.EqualTo(expectedCount));
        }
        else
        {
            Assert.That(pickedTxs, Is.Null);
        }
    }

    // EIP-8141: the pool's expiry pass reaches only the pending pools, so without a sweep here a locally
    // submitted frame tx evicted from them would be re-announced forever. The boundary case pins the strict
    // comparison: at deadline == timestamp the expiry-verifier predeploy still accepts, so the tx must stay.
    [TestCase(999UL, true, false, TestName = "expired frame tx stops being broadcast")]
    [TestCase(1_000UL, false, false, TestName = "frame tx at its deadline keeps being broadcast")]
    [TestCase(1_001UL, false, false, TestName = "unexpired frame tx keeps being broadcast")]
    // A blob-carrying frame tx is held as a LightTransaction, which has no frames: its deadline has to survive
    // as PersistedExpiryDeadline for the sweep to reach it at all.
    [TestCase(999UL, true, true, TestName = "expired blob-carrying frame tx stops being broadcast")]
    public void should_stop_broadcasting_expired_frame_txs_on_new_head(ulong deadline, bool shouldBeDropped, bool carriesBlobs)
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);

        Transaction frameTx = FrameTxWithDeadline(deadline, carriesBlobs);
        Transaction regularTx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;
        _broadcaster.Broadcast(frameTx, true);
        _broadcaster.Broadcast(regularTx, true);
        Assert.That(_broadcaster.GetSnapshot().Length, Is.EqualTo(2));

        _broadcaster.OnNewHead(this, Build.A.Block.WithTimestamp(1_000).TestObject);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_broadcaster.ContainsTx(frameTx.Hash!), Is.EqualTo(!shouldBeDropped));
            Assert.That(_broadcaster.ContainsTx(regularTx.Hash!), Is.True,
                "a transaction without a frame expiry deadline must never be swept");
        }
    }

    [Test]
    public void Persistent_pool_eviction_terminates_after_its_worst_tx_gets_a_higher_gas_bottleneck()
    {
        // The Hoodi preset's TxPool.Size, which also caps the persistent (local) broadcast pool.
        const int capacity = 1024;
        const int senders = 32;
        const int noncesPerSender = capacity / senders;
        _txPoolConfig = new TxPoolConfig { Size = capacity };
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        _headInfo.CurrentBaseFee = 0;

        MempoolTransaction[] cheapestSenderTxs = new MempoolTransaction[noncesPerSender];
        for (int sender = 0; sender < senders; sender++)
        {
            for (int nonce = 0; nonce < noncesPerSender; nonce++)
            {
                MempoolTransaction tx = LocalTx(TestItem.PrivateKeys[sender], (ulong)nonce, (sender + 1).GWei);
                if (sender == 0) cheapestSenderTxs[nonce] = tx;
                Assert.That(_broadcaster.Broadcast(tx, true), Is.True);
            }
        }

        Assert.That(_broadcaster.GetSnapshot(), Has.Length.EqualTo(capacity));

        // Replacing the cheapest sender's nonce-0 tx with a better-paying one makes the pending pool raise the gas
        // bottleneck of every later tx of that sender. The persistent pool holds those same instances, sorted by
        // that field, and is not told.
        foreach (MempoolTransaction tx in cheapestSenderTxs)
        {
            tx.GasBottleneck = 100.GWei;
        }

        // Each further local tx overflows the persistent pool, which then evicts its worst entry.
        MempoolTransaction[] newcomers =
        [
            LocalTx(TestItem.PrivateKeys[senders], 0, 50.GWei),
            LocalTx(TestItem.PrivateKeys[senders + 1], 0, 50.GWei),
            LocalTx(TestItem.PrivateKeys[senders + 2], 0, 50.GWei),
        ];

        bool completed = TestThread.CompletesWithin(() =>
        {
            foreach (MempoolTransaction tx in newcomers)
            {
                _broadcaster.Broadcast(tx, true);
            }
        }, TimeSpan.FromSeconds(10));

        Assert.That(completed, Is.True, "persistent pool eviction livelocked in SortedPool.RemoveLast");
        MempoolTransaction[] snapshot = _broadcaster.GetSnapshot();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot, Has.Length.EqualTo(capacity));
            Assert.That(snapshot.All(tx => _broadcaster.ContainsTx(tx.Hash!)), Is.True);
        }

        MempoolTransaction LocalTx(PrivateKey key, ulong nonce, UInt256 gasPrice)
        {
            MempoolTransaction tx = Build.A.Transaction
                .WithNonce(nonce)
                .WithGasPrice(gasPrice)
                .SignedAndResolved(_ethereumEcdsa, key)
                .TestObject;
            // TxPool.AddCore sets the gas bottleneck before handing a local tx to the broadcaster.
            tx.GasBottleneck = gasPrice;
            return tx;
        }
    }

    [Test]
    public void should_serve_a_persistent_frame_tx_by_full_hash_only_while_it_is_broadcast()
    {
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        Transaction frameTx = FrameTxWithDeadline(ulong.MaxValue);
        ValueHash256 fullHash = FrameTxHash.GetFullHash(frameTx).ValueHash256;

        _broadcaster.Broadcast(frameTx, true);
        bool servedWhileBroadcast = _broadcaster.TryGetPersistentTxByFullHash(fullHash, out MempoolTransaction? served);
        _broadcaster.StopBroadcast(frameTx.Hash!);
        bool servedAfterStop = _broadcaster.TryGetPersistentTxByFullHash(fullHash, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(servedWhileBroadcast, Is.True);
            Assert.That(served!.Hash, Is.EqualTo(frameTx.Hash));
            Assert.That(servedAfterStop, Is.False);
        }
    }

    // EIP-8141: the per-gas view of a max_fee leaves out intrinsic gas, so it can clear the base fee while the budget
    // falls short of required_max_fee, which block building would skip the transaction for in every block.
    [Test]
    public void should_pick_frame_tx_only_when_max_fee_covers_the_required_max_fee(
        [Values(0UL, 1UL, 131_073UL)] ulong shortfall, [Values] bool carriesBlobs, [Values] bool floorDominates)
    {
        UInt256 baseFee = 1.GWei;
        _headInfo.CurrentBaseFee = baseFee;
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        Transaction tx = FrameTxWithDeadline(deadline: ulong.MaxValue, carriesBlobs);
        if (floorDominates)
        {
            tx.Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 100_000, UInt256.Zero, new byte[20_000])];
        }
        _headInfo.CurrentFeePerBlobGas = 1;
        FrameTxValidation.TryCalculateGasBudget(tx, Eip8141Prototype.Instance, out ulong intrinsicGas, out ulong floorGas, out ulong maxGas);
        tx.MaxFee = (UInt256)maxGas * baseFee + (UInt256)tx.GetBlobGas() * _headInfo.CurrentFeePerBlobGas
            - shortfall;
        tx.Hash = tx.CalculateHash();
        _broadcaster.Broadcast(tx, true);

        (IList<Transaction>? pickedFullTxs, IList<Transaction>? pickedHashes) = _broadcaster.GetPersistentTxsToSend();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.CanPayBaseFee(baseFee), Is.True, "the per-gas view must clear the base fee, or this pins nothing");
            Assert.That(floorGas > intrinsicGas + tx.GasLimit, Is.EqualTo(floorDominates));
            Assert.That((pickedFullTxs ?? []).Concat(pickedHashes ?? []).Select(picked => picked.Hash),
                shortfall == 0 ? Does.Contain(tx.Hash) : Does.Not.Contain(tx.Hash));
        }
    }

    [Test]
    public void should_reprice_blob_frame_announcement_after_spec_change()
    {
        Eip8141Prototype beforeFloor = new() { IsEip7623Enabled = false };
        _headInfo.SpecProvider.GetCurrentHeadSpec().Returns(beforeFloor);
        _headInfo.CurrentBaseFee = 1.GWei;
        _broadcaster = new TxBroadcaster(_comparer, TimerFactory.Default, _txPoolConfig, _headInfo, _logManager);
        Transaction tx = FrameTxWithDeadline(ulong.MaxValue, carriesBlobs: true);
        tx.Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 100_000, UInt256.Zero, new byte[20_000])];
        FrameTxValidation.TryCalculateGasBudget(tx, beforeFloor, out _, out _, out ulong maxGas);
        tx.MaxFee = (UInt256)maxGas * _headInfo.CurrentBaseFee;
        tx.Hash = tx.CalculateHash();
        _broadcaster.Broadcast(tx, true);
        Assert.That(_broadcaster.GetPersistentTxsToSend().HashesToSend, Has.Count.EqualTo(1));

        _headInfo.SpecProvider.GetCurrentHeadSpec().Returns(Eip8141Prototype.Instance);

        Assert.That(_broadcaster.GetPersistentTxsToSend().HashesToSend, Is.Null);
    }

    private Transaction FrameTxWithDeadline(ulong deadline, bool carriesBlobs = false)
    {
        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = _specProvider.ChainId,
            SenderAddress = TestItem.AddressA,
            // An expiry verifier frame may appear only as the first frame (EIP-8141 "Expiry Verifier Frame").
            Frames = [FrameTxTestFrames.ExpiryAt(deadline, gasLimit: 50_000), FrameTxTestFrames.SelfVerify(gasLimit: 50_000)],
            BlobVersionedHashes = carriesBlobs ? [new byte[32]] : null,
            GasLimit = 100_000,
            GasPrice = 1.GWei,
            MaxFee = (UInt256)100_000 * 1.GWei,
            DecodedMaxFeePerGas = 1.GWei,
        };
        tx.Hash = tx.CalculateHash();
        return tx;
    }
}
