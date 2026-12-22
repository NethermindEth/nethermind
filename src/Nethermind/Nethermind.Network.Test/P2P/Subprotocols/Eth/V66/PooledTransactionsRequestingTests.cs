// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Spec;
using Nethermind.Consensus;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Validators;
using Nethermind.Core.Test.Modules;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V65;
using Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V66;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test.Builders;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using PooledTransactionsMessage = Nethermind.Network.P2P.Subprotocols.Eth.V65.Messages.PooledTransactionsMessage;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V66;

[TestFixture, Parallelizable(ParallelScope.Self), FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class PooledTransactionsRequestingTests
{
    private ISession _session = null!;
    private ISession _session2 = null!;
    private Eth66ProtocolHandler _handler = null!;
    private ArrayPoolList<MempoolTransaction> _txs = null!;
    private IMessageSerializationService _svc = null!;
    private Block _genesisBlock = null!;
    private CompositeDisposable _disposables = null!;

    private const int RetryObservationMs = 5000;
    private const int InTimeMs = 1000;

    [SetUp]
    public void Setup()
    {
        _svc = Build.A.SerializationService().WithEth66().TestObject;

        IGossipPolicy _gossipPolicy = Substitute.For<IGossipPolicy>();
        _disposables = [];

        _session = Substitute.For<ISession>();
        _session.Node.Returns(new Node(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Broadcast, 30303)));
        _session.When(s => s.DeliverMessage(Arg.Any<P2PMessage>())).Do(c => c.Arg<P2PMessage>().AddTo(_disposables));
        _session.DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage>())
            .Returns(call => PooledRequestSize(call.Arg<Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage>()));

        _genesisBlock = Build.A.Block.Genesis.TestObject;

        TestSingleReleaseSpecProvider specProvider = new(Osaka.Instance);
        IBlockTree blockTree = Build.A.BlockTree().WithoutSettingHead.WithSpecProvider(specProvider).TestObject;
        (_, IStateReader stateReader, IContainer worldStateContainer) = TestWorldStateFactory.CreateFlatForTestWithStateReader();
        worldStateContainer.AddTo(_disposables);

        TxPool.TxPool txPool = new(
            new EthereumEcdsa(specProvider.ChainId),
            new BlobTxStorage(),
            new ChainHeadInfoProvider(
                new ChainHeadSpecProvider(specProvider, blockTree), blockTree, stateReader, new()),
            new TxPoolConfig() { AcceptTxWhenNotSynced = true },
            new TxValidator(specProvider.ChainId),
            new SpecChangeTxValidator(specProvider.ChainId),
            LimboLogs.Instance,
            new TransactionComparerProvider(specProvider, blockTree).GetDefaultComparer(),
            TestFrameTxWidthLedger.For(new TxPoolConfig()));
        ISyncServer syncManager = Substitute.For<ISyncServer>();
        syncManager.Head.Returns(_genesisBlock.Header);
        syncManager.Genesis.Returns(_genesisBlock.Header);

        ITimerFactory _timerFactory = Substitute.For<ITimerFactory>();

        _handler = new Eth66ProtocolHandler(
            _session,
            _svc,
            new NodeStatsManager(_timerFactory, LimboLogs.Instance),
            syncManager,
            RunImmediatelyScheduler.Instance,
            txPool,
            Substitute.For<IGossipPolicy>(),
            new ForkInfo(specProvider, syncManager),
            LimboLogs.Instance);

        syncManager.AddTo(_disposables);
        _handler.Init();

        MempoolTransaction tx = Build.A.Transaction.WithShardBlobTxTypeAndFields(1).WithMaxPriorityFeePerGas(1).WithGasLimit(100)
            .SignedAndResolved(new EthereumEcdsa(1), TestItem.PrivateKeyA).MempoolTestObject;

        Hash256 _txHash = tx.Transaction.CalculateHash();
        _txs = new(1) { tx };
        _txs.AddTo(_disposables);

        _session2 = Substitute.For<ISession>();
        _session2.Node.Returns(new Node(TestItem.PublicKeyB, new IPEndPoint(IPAddress.Loopback, 30304)));
        _session2.When(s => s.DeliverMessage(Arg.Any<P2PMessage>())).Do(c => c.Arg<P2PMessage>().AddTo(_disposables));
        _session2.DeliverMessage(Arg.Any<Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage>())
            .Returns(call => PooledRequestSize(call.Arg<Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage>()));


        // Create second handler for second peer
        Eth66ProtocolHandler handler2 = new(
            _session2,
            _svc,
            new NodeStatsManager(_timerFactory, LimboLogs.Instance),
            syncManager,
            RunImmediatelyScheduler.Instance,
            txPool,
            _gossipPolicy,
            new ForkInfo(specProvider, syncManager),
            LimboLogs.Instance);
        handler2.Init();
        handler2.AddTo(_disposables);

        // Setup both handlers to receive status messages
        HandleIncomingStatusMessage(_handler);
        HandleIncomingStatusMessage(handler2);

        // Act - Send new pooled transaction hashes from both peers
        using NewPooledTransactionHashesMessage hashesMsg1 = new(new ArrayPoolList<Hash256>(1) { _txHash });
        using NewPooledTransactionHashesMessage hashesMsg2 = new(new ArrayPoolList<Hash256>(1) { _txHash });

        HandleZeroMessage(_handler, hashesMsg1, Eth65MessageCode.NewPooledTransactionHashes);
        HandleZeroMessage(handler2, hashesMsg2, Eth65MessageCode.NewPooledTransactionHashes);
    }

    [TearDown]
    public void TearDown()
    {
        _session.Dispose();
        _session2.Dispose();
        _handler.Dispose();
        _disposables?.Dispose();
    }

    [Test]
    public void Should_request_from_others_after_timeout() =>
        Assert.That(
            () => _session2.Received(1).DeliverMessage(Arg.Is<Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage>(m => m.EthMessage.Hashes.Contains(_txs[0].Hash))),
            Throws.Nothing.After(10_000, 100));


    [Test]
    public async Task Should_not_request_from_others_if_received()
    {
        await Task.Delay(InTimeMs);
        HandleZeroMessage(_handler, new Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage(LastPooledRequestId(), new PooledTransactionsMessage(_txs)), Eth65MessageCode.PooledTransactions);
        await Task.Delay(RetryObservationMs);

        _session2.Received(0).DeliverMessage(Arg.Is<Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage>(m => m.EthMessage.Hashes.Contains(_txs[0].Hash)));
    }


    [Test]
    public async Task Should_not_request_from_others_if_received_immediately()
    {
        HandleZeroMessage(_handler, new Network.P2P.Subprotocols.Eth.V66.Messages.PooledTransactionsMessage(LastPooledRequestId(), new PooledTransactionsMessage(_txs)), Eth65MessageCode.PooledTransactions);
        await Task.Delay(RetryObservationMs);

        _session2.Received(0).DeliverMessage(Arg.Is<Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage>(m => m.EthMessage.Hashes.Contains(_txs[0].Hash)));
    }

    private long LastPooledRequestId() => _session.ReceivedCalls()
        .SelectMany(static call => call.GetArguments().OfType<Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage>())
        .Last().RequestId;

    private int PooledRequestSize(Network.P2P.Subprotocols.Eth.V66.Messages.GetPooledTransactionsMessage message)
    {
        using DisposableByteBuffer packet = _svc.ZeroSerialize(message).AsDisposable();
        return packet.ReadableBytes;
    }

    private void HandleIncomingStatusMessage(Eth66ProtocolHandler handler)
    {
        using StatusMessage statusMsg = new();
        statusMsg.GenesisHash = _genesisBlock.Hash;
        statusMsg.BestHash = _genesisBlock.Hash;

        using DisposableByteBuffer statusPacket = _svc.ZeroSerialize(statusMsg).AsDisposable();
        statusPacket.ReadByte();
        handler.HandleMessage(new NettyBufferPacket(statusPacket) { PacketType = 0 });
    }

    private void HandleZeroMessage<T>(Eth66ProtocolHandler handler, T msg, int messageCode) where T : P2PMessage
    {
        using DisposableByteBuffer packet = _svc.ZeroSerialize(msg).AsDisposable();
        packet.ReadByte();
        handler.HandleMessage(new NettyBufferPacket(packet) { PacketType = (byte)messageCode });
    }
}
