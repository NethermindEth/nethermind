// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NSubstitute;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.KeyStore.Config;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;
using NUnit.Framework;
using NUnit.Framework.Constraints;

namespace Nethermind.Hive.Test
{
    public class HivePluginTests
    {
        [Test]
        public void Can_create() =>
            _ = new HivePlugin(new HiveConfig() { Enabled = true });

        [Test]
        public void Can_resolve_hive_step()
        {
            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule())
                .AddModule(new HiveModule())
                .Build();

            container.Resolve<HiveStep>();
        }

        [Test]
        public void Disables_recent_ip_filtering_for_hive_devp2p()
        {
            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(new NetworkConfig()))
                .AddModule(new HiveModule())
                .Build();

            INetworkConfig networkConfig = container.Resolve<INetworkConfig>();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(networkConfig.FilterPeersByRecentIp, Is.False);
            }
        }

        [Test]
        public void Configures_tx_pool_for_hive()
        {
            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(configProvider: new ConfigProvider(new TxPoolConfig())))
                .AddModule(new HiveModule())
                .Build();

            ITxPoolConfig txPoolConfig = container.Resolve<ITxPoolConfig>();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(txPoolConfig.ProofsTranslationEnabled, Is.True);
                Assert.That(txPoolConfig.AcceptTxWhenNotSynced, Is.True);
            }
        }

        [Test]
        [NonParallelizable]
        public void Configures_flat_db_for_expected_deep_reorgs()
        {
            const string variable = "HIVE_EXPECT_DEEP_REORGS";
            string previous = Environment.GetEnvironmentVariable(variable)!;
            try
            {
                Environment.SetEnvironmentVariable(variable, "1");
                FlatDbConfig config = new();

                using IContainer container = new ContainerBuilder()
                    .AddModule(new TestNethermindModule(config))
                    .AddModule(new HiveModule())
                    .Build();

                Assert.That(container.Resolve<IFlatDbConfig>().MinReorgDepth, Is.EqualTo(544UL));
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }

        [Test]
        public void Skips_warmup_for_hive()
        {
            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(new InitConfig()))
                .AddModule(new HiveModule())
                .Build();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(container.Resolve<IInitConfig>().EvmWarmupEnabled, Is.False);
                Assert.That(container.Resolve<IInitConfig>().PipelineWarmupEnabled, Is.False);
            }
        }

        [Test]
        public void Accepts_an_uncle_whose_seal_passes_only_the_sampled_check([Values] bool hive)
        {
            IBlockTree blockTree = Build.A.BlockTree().OfChainLength(1).TestObject;
            Block genesis = blockTree.FindBlock(0, BlockTreeLookupOptions.None)!;
            Block grandparent = Build.A.Block.WithParent(genesis).TestObject;
            Block parent = Build.A.Block.WithParent(grandparent).TestObject;
            Block block = Build.A.Block.WithParent(parent).TestObject;
            blockTree.SuggestHeader(grandparent.Header);
            blockTree.SuggestHeader(parent.Header);
            blockTree.SuggestHeader(block.Header);
            BlockHeader uncle = Build.A.BlockHeader.WithParent(grandparent.Header).TestObject;

            IHeaderValidator headerValidator = Substitute.For<IHeaderValidator>();
            headerValidator.Validate(uncle, Arg.Is<BlockHeader>(h => h.Hash == grandparent.Hash), true).Returns(true);
            // Like a fake proof-of-work seal: only the full check rejects it.
            ISealValidator sealValidator = Substitute.For<ISealValidator>();
            sealValidator.ValidateSeal(uncle, force: true).Returns(false);
            sealValidator.ValidateSeal(uncle, force: false).Returns(true);

            ContainerBuilder builder = new ContainerBuilder()
                .AddModule(new TestNethermindModule());
            if (hive) builder.AddModule(new HiveModule());
            using IContainer container = builder
                .AddSingleton(blockTree)
                .AddSingleton(headerValidator)
                .AddSingleton(sealValidator)
                .Build();

            Assert.That(container.Resolve<IUnclesValidator>().Validate(block.Header, [uncle]), Is.EqualTo(hive));
            sealValidator.Received(1).ValidateSeal(uncle, force: !hive);
        }

        [Test]
        public void Supplies_an_ephemeral_node_key_when_no_identity_is_configured()
        {
            string nodeKey = ResolveHiveKeyStoreConfig(new KeyStoreConfig()).TestNodeKey!;
            string next = ResolveHiveKeyStoreConfig(new KeyStoreConfig()).TestNodeKey!;

            Assert.That(nodeKey, Is.Not.Empty);

            using PrivateKey parsed = new(nodeKey);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(parsed.ToString(), Is.EqualTo(nodeKey));
                Assert.That(next, Is.Not.EqualTo(nodeKey), "each container gets its own key");
            }
        }

        [Test]
        public void Keeps_a_configured_test_node_key()
        {
            const string configured = "0x3a1076bf45ab87712ad64ccb3b10217737f7faacbf2872e88fdd9a537d8fe266";

            Assert.That(ResolveHiveKeyStoreConfig(new KeyStoreConfig { TestNodeKey = configured }).TestNodeKey, Is.EqualTo(configured));
        }

        // NodeKeyManager.LoadNodeKey prefers TestNodeKey over both, so supplying one would bypass them.
        [TestCaseSource(nameof(ConfiguredEnodeIdentities))]
        public void Defers_to_a_configured_enode_identity(KeyStoreConfig configured) =>
            Assert.That(ResolveHiveKeyStoreConfig(configured).TestNodeKey, Is.Null.Or.Empty);

        private static IEnumerable<TestCaseData> ConfiguredEnodeIdentities()
        {
            yield return new TestCaseData(new KeyStoreConfig { EnodeAccount = TestItem.AddressA.ToString() })
                .SetName("Defers to a configured enode account");
            yield return new TestCaseData(new KeyStoreConfig { EnodeKeyFile = "enode.key" })
                .SetName("Defers to a configured enode key file");
        }

        private static IKeyStoreConfig ResolveHiveKeyStoreConfig(KeyStoreConfig keyStoreConfig)
        {
            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(keyStoreConfig))
                .AddModule(new HiveModule())
                .Build();

            return container.Resolve<IKeyStoreConfig>();
        }

        [Test]
        public void Start_removes_its_handlers([Values] bool chainFileUnreadable)
        {
            IBlockTree blockTree = Substitute.For<IBlockTree>();
            IBlockProcessingQueue blockProcessingQueue = Substitute.For<IBlockProcessingQueue>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();
            IOException readFailure = new("unreadable");
            fileSystem.File.Exists(Arg.Any<string>()).Returns(chainFileUnreadable);
            fileSystem.File.ReadAllBytes(Arg.Any<string>()).Returns(_ => throw readFailure);
            HiveRunner hiveRunner = new(
                blockTree,
                blockProcessingQueue,
                new HiveConfig { BlocksDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) },
                LimboLogs.Instance,
                fileSystem,
                Substitute.For<IBlockValidator>());

            IResolveConstraint startOutcome = chainFileUnreadable ? Throws.Exception.SameAs(readFailure) : Throws.Nothing;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => hiveRunner.Start(CancellationToken.None), startOutcome);
                blockTree.Received(1).NewBestSuggestedBlock -= Arg.Any<EventHandler<BlockEventArgs>>();
                blockProcessingQueue.Received(1).BlockRemoved -= Arg.Any<EventHandler<BlockRemovedEventArgs>>();
            }
        }

        [Test]
        public async Task Invalid_block_in_blocks_dir_does_not_become_parent_for_following_block()
        {
            Block genesis = Build.A.Block.Genesis.TestObject;
            Block invalidBlock = Build.A.Block
                .WithParent(genesis.Header)
                .WithExtraData([0x01])
                .TestObject;
            Block validSibling = Build.A.Block
                .WithParent(genesis.Header)
                .WithExtraData([0x02])
                .WithTimestamp(genesis.Header.Timestamp + 2)
                .TestObject;

            using TempPath blocksDir = TempPath.GetTempDirectory(Path.Combine(nameof(HivePluginTests), Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(blocksDir.Path);

            File.WriteAllBytes(Path.Combine(blocksDir.Path, "0001.rlp"), Rlp.Encode(invalidBlock));
            File.WriteAllBytes(Path.Combine(blocksDir.Path, "0002.rlp"), Rlp.Encode(validSibling));

            IBlockTree blockTree = Substitute.For<IBlockTree>();
            IBlockProcessingQueue blockProcessingQueue = Substitute.For<IBlockProcessingQueue>();
            IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();

            blockTree.Genesis.Returns(genesis.Header);
            blockTree.FindHeader(genesis.Hash!, BlockTreeLookupOptions.None, Arg.Any<ulong?>()).Returns(genesis.Header);
            blockTree.SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(new ValueTask<AddBlockResult>(AddBlockResult.AlreadyKnown));
            fileSystem.File.Exists(Arg.Any<string>()).Returns(false);

            blockValidator
                .ValidateSuggestedBlock(Arg.Any<Block>(), Arg.Any<BlockHeader>(), out Arg.Any<string?>())
                .Returns(callInfo =>
                {
                    Block block = callInfo.ArgAt<Block>(0);
                    bool isValid = block.Hash == validSibling.Hash;
                    callInfo[2] = isValid ? null : "invalid";
                    return isValid;
                });

            HiveRunner hiveRunner = new(
                blockTree,
                blockProcessingQueue,
                new HiveConfig
                {
                    BlocksDir = blocksDir.Path,
                    ChainFile = Path.Combine(blocksDir.Path, "missing.rlp"),
                },
                LimboLogs.Instance,
                fileSystem,
                blockValidator);

            await hiveRunner.Start(CancellationToken.None);

            Received.InOrder(() =>
            {
                blockValidator.ValidateSuggestedBlock(
                    Arg.Is<Block>(b => b.Hash == invalidBlock.Hash),
                    Arg.Is<BlockHeader>(h => h.Hash == genesis.Header.Hash),
                    out Arg.Any<string?>());
                blockValidator.ValidateSuggestedBlock(
                    Arg.Is<Block>(b => b.Hash == validSibling.Hash),
                    Arg.Is<BlockHeader>(h => h.Hash == genesis.Header.Hash),
                    out Arg.Any<string?>());
            });

            _ = blockTree.DidNotReceive()
                .SuggestBlockAsync(Arg.Is<Block>(b => b.Hash == invalidBlock.Hash), Arg.Any<BlockTreeSuggestOptions>());
            _ = blockTree.Received(1)
                .SuggestBlockAsync(Arg.Is<Block>(b => b.Hash == validSibling.Hash), Arg.Any<BlockTreeSuggestOptions>());
        }

        [Test]
        public async Task Side_chain_blocks_in_blocks_dir_are_validated_against_their_own_parent()
        {
            Block genesis = Build.A.Block.Genesis.TestObject;
            Block mainChainBlock = Build.A.Block
                .WithParent(genesis.Header)
                .WithExtraData([0x01])
                .TestObject;
            Block sideChainBlock = Build.A.Block
                .WithParent(genesis.Header)
                .WithExtraData([0x02])
                .TestObject;
            Block sideChainParent = Build.A.Block
                .WithParent(sideChainBlock.Header)
                .WithExtraData([0x03])
                .TestObject;
            Block invalidSideChainBlock = Build.A.Block
                .WithParent(sideChainParent.Header)
                .WithExtraData([0x04])
                .TestObject;
            Block validSideChainBlock = Build.A.Block
                .WithParent(sideChainParent.Header)
                .WithExtraData([0x05])
                .TestObject;

            using TempPath blocksDir = TempPath.GetTempDirectory(Path.Combine(nameof(HivePluginTests), Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(blocksDir.Path);

            File.WriteAllBytes(Path.Combine(blocksDir.Path, "0001.rlp"), Rlp.Encode(mainChainBlock));
            File.WriteAllBytes(Path.Combine(blocksDir.Path, "0002.rlp"), Rlp.Encode(sideChainBlock));
            File.WriteAllBytes(Path.Combine(blocksDir.Path, "0003.rlp"), Rlp.Encode(sideChainParent));
            File.WriteAllBytes(Path.Combine(blocksDir.Path, "0004.rlp"), Rlp.Encode(invalidSideChainBlock));
            File.WriteAllBytes(Path.Combine(blocksDir.Path, "0005.rlp"), Rlp.Encode(validSideChainBlock));

            IBlockTree blockTree = Substitute.For<IBlockTree>();
            IBlockProcessingQueue blockProcessingQueue = Substitute.For<IBlockProcessingQueue>();
            IBlockValidator blockValidator = Substitute.For<IBlockValidator>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();
            Dictionary<Hash256, BlockHeader> headers = new()
            {
                [genesis.Hash!] = genesis.Header,
                [mainChainBlock.Hash!] = mainChainBlock.Header,
                [sideChainBlock.Hash!] = sideChainBlock.Header,
                [sideChainParent.Hash!] = sideChainParent.Header,
            };

            blockTree.FindHeader(Arg.Any<Hash256>(), BlockTreeLookupOptions.None, Arg.Any<ulong?>())
                .Returns(callInfo => headers.GetValueOrDefault(callInfo.ArgAt<Hash256>(0)));
            blockTree.SuggestBlockAsync(Arg.Any<Block>(), Arg.Any<BlockTreeSuggestOptions>())
                .Returns(new ValueTask<AddBlockResult>(AddBlockResult.AlreadyKnown));
            fileSystem.File.Exists(Arg.Any<string>()).Returns(false);

            blockValidator
                .ValidateSuggestedBlock(Arg.Any<Block>(), Arg.Any<BlockHeader>(), out Arg.Any<string?>())
                .Returns(callInfo =>
                {
                    Block block = callInfo.ArgAt<Block>(0);
                    bool isValid = block.Hash != invalidSideChainBlock.Hash;
                    callInfo[2] = isValid ? null : "invalid";
                    return isValid;
                });

            HiveRunner hiveRunner = new(
                blockTree,
                blockProcessingQueue,
                new HiveConfig
                {
                    BlocksDir = blocksDir.Path,
                    ChainFile = Path.Combine(blocksDir.Path, "missing.rlp"),
                },
                LimboLogs.Instance,
                fileSystem,
                blockValidator);

            await hiveRunner.Start(CancellationToken.None);

            Received.InOrder(() =>
            {
                blockValidator.ValidateSuggestedBlock(
                    Arg.Is<Block>(b => b.Hash == mainChainBlock.Hash),
                    Arg.Is<BlockHeader>(h => h.Hash == genesis.Header.Hash),
                    out Arg.Any<string?>());
                blockValidator.ValidateSuggestedBlock(
                    Arg.Is<Block>(b => b.Hash == sideChainBlock.Hash),
                    Arg.Is<BlockHeader>(h => h.Hash == genesis.Header.Hash),
                    out Arg.Any<string?>());
                blockValidator.ValidateSuggestedBlock(
                    Arg.Is<Block>(b => b.Hash == sideChainParent.Hash),
                    Arg.Is<BlockHeader>(h => h.Hash == sideChainBlock.Header.Hash),
                    out Arg.Any<string?>());
                blockValidator.ValidateSuggestedBlock(
                    Arg.Is<Block>(b => b.Hash == invalidSideChainBlock.Hash),
                    Arg.Is<BlockHeader>(h => h.Hash == sideChainParent.Header.Hash),
                    out Arg.Any<string?>());
                blockValidator.ValidateSuggestedBlock(
                    Arg.Is<Block>(b => b.Hash == validSideChainBlock.Hash),
                    Arg.Is<BlockHeader>(h => h.Hash == sideChainParent.Header.Hash),
                    out Arg.Any<string?>());
            });

            _ = blockTree.DidNotReceive()
                .SuggestBlockAsync(Arg.Is<Block>(b => b.Hash == invalidSideChainBlock.Hash), Arg.Any<BlockTreeSuggestOptions>());
            _ = blockTree.Received(1)
                .SuggestBlockAsync(Arg.Is<Block>(b => b.Hash == validSideChainBlock.Hash), Arg.Any<BlockTreeSuggestOptions>());
        }
    }
}
