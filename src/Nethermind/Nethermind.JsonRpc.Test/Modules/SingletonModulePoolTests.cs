// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Logging;
using Nethermind.Facade;
using Nethermind.Consensus.Processing;
using Nethermind.Core.Timers;
using Nethermind.Facade.Filters;
using Nethermind.TxPool;
using Nethermind.Wallet;
using NSubstitute;
using NUnit.Framework;
using BlockTree = Nethermind.Blockchain.BlockTree;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Facade.Eth;
using Nethermind.History;
using Nethermind.JsonRpc.Modules.Eth.FeeHistory;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Nethermind.Config;
using Nethermind.Network;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Repositories;
using Nethermind.State;
using Nethermind.Synchronization;

namespace Nethermind.JsonRpc.Test.Modules
{
    [Parallelizable(ParallelScope.Self)]
    [TestFixture]
    public class SingletonModulePoolTests
    {
        private SingletonModulePool<IEthRpcModule> _modulePool = null!;
        private EthModuleFactory _factory = null!;

        [SetUp]
        public Task Initialize()
        {
            ITxPool txPool = NullTxPool.Instance;
            FilterStore filterStore = new(Substitute.For<ITimerFactory>());

            BlockTree blockTree = Build.A.BlockTree()
                .TestObject;

            _factory = new EthModuleFactory(
                txPool,
                Substitute.For<ITxSender>(),
                NullWallet.Instance,
                blockTree,
                new JsonRpcConfig(),
                LimboLogs.Instance,
                Substitute.For<IStateReader>(),
                Substitute.For<IBlockchainBridgeFactory>(),
                filterStore,
                new FilterManager(filterStore, Substitute.For<IMainProcessingContext>(), txPool, Substitute.For<IReceiptMonitor>(),
                    LimboLogs.Instance, Substitute.For<ISpecProvider>(), blockTree, new ReceiptConfig(), NullBlockTimestampMsProvider.Instance),
                Substitute.For<ISpecProvider>(),
                Substitute.For<IReceiptStorage>(),
                Substitute.For<IGasPriceOracle>(),
                Substitute.For<IEthSyncingInfo>(),
                Substitute.For<IFeeHistoryOracle>(),
                Substitute.For<IProtocolsManager>(),
                new BlocksConfig(),
                Substitute.For<IForkInfo>(),
                new EthCapabilitiesProvider(
                    blockTree.AsReadOnly(),
                    Substitute.For<IStateBoundary>(),
                    new SyncConfig(),
                    new ReceiptConfig(),
                    Substitute.For<IReceiptStorage>(),
                    Substitute.For<ISyncPointers>(),
                    Substitute.For<IHistoryConfig>(),
                    Substitute.For<IHistoryPruner>()),
                new BlockForRpcFactory(blockTree, NullBlockTimestampMsProvider.Instance),
                new HashesOnlyBlockReader(Substitute.For<IBlockStore>(), new HeaderDecoder(), new ChainLevelInfoRepository(new MemDb()), Substitute.For<IHeaderStore>(), blockTree),
                Substitute.For<IReceiptStorage>(),
                NullBlockTimestampMsProvider.Instance);
            return Task.CompletedTask;
        }

        [Test]
        public void Cannot_return_exclusive_if_not_allowed()
        {
            _modulePool = new SingletonModulePool<IEthRpcModule>(_factory.Create(), false);
            Assert.Throws<InvalidOperationException>(() => _modulePool.GetModule(false));
        }

        [Test]
        public void Can_return_exclusive_if_allowed()
        {
            _modulePool = new SingletonModulePool<IEthRpcModule>(_factory.Create(), true);
            _modulePool.GetModule(false);
        }

        [Test]
        public void Ensure_unlimited_shared()
        {
            _modulePool = new SingletonModulePool<IEthRpcModule>(_factory.Create(), true);
            _modulePool.GetModule(true);
        }
    }
}
