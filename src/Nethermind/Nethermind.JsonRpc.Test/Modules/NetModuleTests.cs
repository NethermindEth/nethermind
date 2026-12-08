// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Threading.Tasks;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus.ForkChoice;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.History;
using Nethermind.JsonRpc.Modules.Net;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.Synchronization;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules
{
    [Parallelizable(ParallelScope.Self)]
    [TestFixture]
    public class NetModuleTests
    {
        [Test]
        public async Task NetPeerCountSuccessTest()
        {
            Enode enode = new(TestItem.PublicKeyA, IPAddress.Loopback, 30303);
            NetBridge netBridge = new(enode, Substitute.For<ISyncServer>());
            NetRpcModule rpcModule = new(LimboLogs.Instance, netBridge);
            string response = await RpcTest.TestSerializedRequest<INetRpcModule>(rpcModule, "net_peerCount");
            Assert.That(response, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0\",\"id\":67}"));
        }

        [Test]
        public async Task NetVersionSuccessTest()
        {
            Enode enode = new(TestItem.PublicKeyA, IPAddress.Loopback, 30303);
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            blockTree.NetworkId.Returns(TestBlockchainIds.NetworkId);
            blockTree.ChainId.Returns(TestBlockchainIds.ChainId);
            ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
            syncConfig.PivotHash.Returns(Keccak.MaxValue.ToString());
            ISyncServer syncServer = new SyncServer(
                Substitute.For<IWorldStateManager>(),
                Substitute.For<IReadOnlyKeyValueStore>(),
                blockTree,
                Substitute.For<IBlockInfoSkipList>(),
                new TotalDifficultyForkChoice(blockTree, Substitute.For<IBlockInfoSkipList>(), Substitute.For<ISpecProvider>()),
                Substitute.For<IBlockStore>(),
                Substitute.For<IHeaderStore>(),
                new HeaderDecoder(),
                Substitute.For<IReceiptFinder>(),
                Substitute.For<IBlockAccessListStore>(),
                Substitute.For<IBlockValidator>(),
                Substitute.For<ISealValidator>(),
                Substitute.For<ISyncPeerPool>(),
                Substitute.For<ISyncModeSelector>(),
                syncConfig,
                Substitute.For<IGossipPolicy>(),
                Substitute.For<IHistoryPruner>(),
                Substitute.For<ISpecProvider>(),
                Substitute.For<ILogManager>());
            NetBridge netBridge = new(enode, syncServer);
            NetRpcModule rpcModule = new(LimboLogs.Instance, netBridge);
            string response = await RpcTest.TestSerializedRequest<INetRpcModule>(rpcModule, "net_version");
            Assert.That(response, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{TestBlockchainIds.NetworkId}\",\"id\":67}}"));

            _ = blockTree.DidNotReceive().ChainId;
            _ = blockTree.Received().NetworkId;
        }

        [Test]
        public async Task NetListeningSuccessTest()
        {
            Enode enode = new(TestItem.PublicKeyA, IPAddress.Loopback, 30303);
            NetBridge netBridge = new(enode, Substitute.For<ISyncServer>());
            NetRpcModule rpcModule = new(LimboLogs.Instance, netBridge);
            string response = await RpcTest.TestSerializedRequest<INetRpcModule>(rpcModule, "net_listening");
            Assert.That(response, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":true,\"id\":67}"));
        }
    }
}
