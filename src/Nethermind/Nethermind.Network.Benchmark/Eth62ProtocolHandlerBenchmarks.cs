// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using BenchmarkDotNet.Attributes;
using Nethermind.Blockchain;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Validators;
using Nethermind.Core.Test.Modules;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.P2P.Subprotocols.Eth.V62;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Rlpx.Sockets;
using Nethermind.Network.Test;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Stats;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;

namespace Nethermind.Network.Benchmarks
{
    public class Eth62ProtocolHandlerBenchmarks
    {
        private Eth62ProtocolHandler _handler = null!;
        private ZeroPacket _zeroPacket = null!;
        private MessageSerializationService _ser = null!;
        private TransactionsMessage _txMsg = null!;

        [GlobalSetup]
        public void SetUp()
        {
            Console.WriteLine("AAA");
            Session session = new(8545, Substitute.For<IRlpxConnection>(), Substitute.For<IDisconnectsAnalyzer>(), NullLogManager.Instance);
            session.RemoteNodeId = TestItem.PublicKeyA;
            session.RemoteHost = "127.0.0.1";
            session.RemotePort = 30303;
            _ser = new MessageSerializationService(
                SerializerInfo.Create(new TransactionsMessageSerializer()),
                SerializerInfo.Create(new StatusMessageSerializer())
                );
            NodeStatsManager stats = new(TimerFactory.Default, NullLogManager.Instance);
            EthereumEcdsa ecdsa = new(TestBlockchainIds.ChainId);
            BlockTree tree = Build.A.BlockTree().TestObject;
            IWorldState stateProvider = TestWorldStateFactory.CreateForTest(logManager: NullLogManager.Instance);
            MainnetSpecProvider specProvider = MainnetSpecProvider.Instance;
            TxPool.TxPool txPool = new(
                ecdsa,
                new BlobTxStorage(),
                new ChainHeadInfoProvider(new FixedForkActivationChainHeadSpecProvider(MainnetSpecProvider.Instance), tree, stateProvider, new()),
                new TxPoolConfig(),
                new TxValidator(TestBlockchainIds.ChainId),
                new SpecChangeTxValidator(TestBlockchainIds.ChainId),
                NullLogManager.Instance,
                new TransactionComparerProvider(specProvider, tree).GetDefaultComparer(),
                TestFrameTxWidthLedger.For(new TxPoolConfig()));
            ISyncServer syncSrv = Substitute.For<ISyncServer>();
            BlockHeader head = Build.A.BlockHeader.WithNumber(1).TestObject;
            syncSrv.Head.Returns(head);
            _handler = new Eth62ProtocolHandler(session, _ser, stats, syncSrv, RunImmediatelyScheduler.Instance, txPool, Consensus.ShouldGossip.Instance, NullLogManager.Instance);
            _handler.DisableTxFiltering();

            StatusMessage statusMessage = new();
            statusMessage.ProtocolVersion = 63;
            statusMessage.BestHash = Keccak.Compute("1");
            statusMessage.GenesisHash = Keccak.Compute("0");
            statusMessage.TotalDifficulty = 131200;
            statusMessage.NetworkId = 1;
            _zeroPacket = _ser.ToPacket(statusMessage, Eth62MessageCode.Status);

            _handler.HandleMessage(_zeroPacket);

            Transaction tx = Build.A.Transaction.SignedAndResolved(ecdsa, TestItem.PrivateKeyA).TestObject;
            _txMsg = new TransactionsMessage(new MempoolTransaction[] { tx }.ToPooledList());
        }

        [GlobalCleanup]
        public void Cleanup()
        {
        }

        [Benchmark(Baseline = true)]
        public void Current()
        {
            PooledPacket packet = SerializeToPacket();
            _handler.HandleMessage(packet);
            packet.Release();
        }

        [Benchmark]
        public void JustSerialize()
        {
            (byte[] buffer, _) = SocketRlpxConnection.Serialize(_ser, _txMsg, ArrayPool<byte>.Shared);
            ArrayPool<byte>.Shared.Return(buffer);
        }

        [Benchmark]
        public void SerializeAndCreatePacket() => SerializeToPacket().Release();

        private PooledPacket SerializeToPacket()
        {
            (byte[] buffer, int length) = SocketRlpxConnection.Serialize(_ser, _txMsg, ArrayPool<byte>.Shared);
            int offset = Rlp.LengthOf(_txMsg.AdaptivePacketType);
            return new PooledPacket(ArrayPool<byte>.Shared, buffer, offset, length - offset) { PacketType = Eth62MessageCode.Transactions };
        }
    }
}
