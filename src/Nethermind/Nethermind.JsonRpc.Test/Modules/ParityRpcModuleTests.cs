// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Validators;
using Nethermind.Core.Test.Modules;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Blockchain.Find;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Parity;
using Nethermind.Logging;
using Nethermind.KeyStore;
using Nethermind.Network;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Stats.Model;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Text.Json;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Test.Modules
{
    [Parallelizable(ParallelScope.Self)]
    [TestFixture]
    public class ParityRpcModuleTests
    {
        private IParityRpcModule _parityRpcModule = null!;
        private Signer _signerStore = null!;
        private EthereumEcdsa _ethereumEcdsa = null!;
#pragma warning disable NUnit1032
        private ITxPool _txPool = null!;
#pragma warning restore NUnit1032
        private IBlockTree _blockTree = null!;
        private IReceiptStorage _receiptStorage = null!;

        [SetUp]
        public void Initialize()
        {
            LimboLogs logger = LimboLogs.Instance;
            MainnetSpecProvider specProvider = MainnetSpecProvider.Instance;
            _ethereumEcdsa = new(specProvider.ChainId);

            Peer peerA = SetUpPeerA();      //standard case
            Peer peerB = SetUpPeerB();      //Session is null
            Peer peerC = SetUpPeerC();      //Node is null, Caps are empty
            IPeerManager peerManager = Substitute.For<IPeerManager>();
            peerManager.ActivePeers.Returns(new List<Peer> { peerA, peerB, peerC });
            peerManager.ActivePeersCount.Returns(3);
            peerManager.ConnectedPeers.Returns(new List<Peer> { peerA, peerB, peerA, peerC, peerB });
            peerManager.ConnectedPeersCount.Returns(5);
            peerManager.MaxActivePeers.Returns(15);

            TestReadOnlyStateProvider stateProvider = new();

            _blockTree = Build.A.BlockTree()
                .WithoutSettingHead
                .WithSpecProvider(specProvider)
                .TestObject;

            TxPoolConfig txPoolConfig = new();
            _txPool = new TxPool.TxPool(_ethereumEcdsa,
                new BlobTxStorage(),
                new ChainHeadInfoProvider(new FixedForkActivationChainHeadSpecProvider(specProvider), _blockTree, stateProvider, new()) { HasSynced = true },
                txPoolConfig,
                new TxValidator(specProvider.ChainId),
                new SpecChangeTxValidator(specProvider.ChainId),
                LimboLogs.Instance,
                new TransactionComparerProvider(specProvider, _blockTree).GetDefaultComparer(),
                TestFrameTxWidthLedger.For(txPoolConfig));

            _receiptStorage = TestPersistentReceiptStorage.Create();

            _signerStore = new Signer(specProvider.ChainId, TestItem.PrivateKeyB, logger);
            _parityRpcModule = CreateParityRpcModule(peerManager);

            ulong blockNumber = 2;
            Transaction pendingTransaction = Build.A.Transaction.Signed(_ethereumEcdsa, TestItem.PrivateKeyD, false)
                .WithSenderAddress(Address.FromNumber((UInt256)blockNumber)).TestObject;
            pendingTransaction.Signature!.V = 37;
            stateProvider.CreateAccount(pendingTransaction.SenderAddress!, ulong.MaxValue);
            _txPool.SubmitTx(pendingTransaction, TxHandlingOptions.None);

            blockNumber = 1;
            Transaction transaction1 = Build.A.Transaction.Signed(_ethereumEcdsa, TestItem.PrivateKeyD, false)
                .WithSenderAddress(Address.FromNumber((UInt256)blockNumber))
                .WithNonce(100).TestObject;
            transaction1.Signature!.V = 37;
            stateProvider.CreateAccount(transaction1.SenderAddress!, ulong.MaxValue);

            Transaction transaction2 = Build.A.Transaction.Signed(_ethereumEcdsa, TestItem.PrivateKeyD, false)
                .WithSenderAddress(Address.FromNumber((UInt256)blockNumber))
                .WithNonce(120).TestObject;
            transaction2.Signature!.V = 37;

            Transaction transaction3 = Build.A.Transaction.Signed(_ethereumEcdsa, TestItem.PrivateKeyD, false)
                .WithSenderAddress(Address.FromNumber((UInt256)blockNumber))
                .WithNonce(110).TestObject;
            transaction2.Signature.V = 37;

            Block genesis = Build.A.Block.Genesis
                .WithStateRoot(new Hash256("0xe4a589578a2838164c89c02e38528d7865b132981a9793a8f0b443fcfe70728f"))
                .TestObject;

            _blockTree.SuggestBlock(genesis);
            _blockTree.TryUpdateMainChain(genesis.Header, true, preloadedBlocks: new[] { genesis });

            Block previousBlock = genesis;
            Block block = Build.A.Block.WithNumber(blockNumber).WithParent(previousBlock)
                    .WithStateRoot(new Hash256("0xe4a589578a2838164c89c02e38528d7865b132981a9793a8f0b443fcfe70728f"))
                    .WithTransactions(transaction1, transaction2, transaction3)
                    .WithReceiptsRoot(TestItem.KeccakA)
                    .TestObject;

            _blockTree.SuggestBlock(block);
            _blockTree.TryUpdateMainChain(block.Header, true, preloadedBlocks: new[] { block });

            LogEntry[] logEntries = new[] { Build.A.LogEntry.TestObject };

            TxReceipt receipt1 = new()
            {
                Bloom = new Bloom(logEntries),
                Index = 0,
                Recipient = TestItem.AddressA,
                Sender = TestItem.AddressB,
                BlockHash = TestItem.KeccakA,
                BlockNumber = 1,
                ContractAddress = TestItem.AddressC,
                GasUsed = 1000,
                TxHash = transaction1.Hash,
                StatusCode = 0,
                GasUsedTotal = 2000,
                Logs = logEntries
            };

            TxReceipt receipt2 = new()
            {
                Bloom = new Bloom(logEntries),
                Index = 1,
                Recipient = TestItem.AddressA,
                Sender = TestItem.AddressB,
                BlockHash = TestItem.KeccakA,
                BlockNumber = 1,
                ContractAddress = TestItem.AddressC,
                GasUsed = 1000,
                TxHash = transaction2.Hash,
                StatusCode = 0,
                GasUsedTotal = 2000,
                Logs = logEntries
            };

            TxReceipt receipt3 = new()
            {
                Bloom = new Bloom(logEntries),
                Index = 2,
                Recipient = TestItem.AddressA,
                Sender = TestItem.AddressB,
                BlockHash = TestItem.KeccakA,
                BlockNumber = 1,
                ContractAddress = TestItem.AddressC,
                GasUsed = 1000,
                TxHash = transaction3.Hash,
                StatusCode = 0,
                GasUsedTotal = 2000,
                Logs = logEntries
            };

            _receiptStorage.Insert(block, receipt1, receipt2, receipt3);
        }

        [TearDown]
        public void TearDown() => (_txPool as IDisposable)?.Dispose();

        private static Peer SetUpPeerA(bool statusReceived = true)
        {
            Node node = new(TestItem.PublicKeyA, "127.0.0.1", 30303, true);
            node.ClientId = "Geth/v1.9.21-stable/linux-amd64/go1.15.2";

            Peer peer = new(node);
            peer.InSession = null;
            peer.OutSession = Substitute.For<ISession>();
            peer.OutSession.RemoteNodeId.Returns(TestItem.PublicKeyA);

            IProtocolHandler protocolHandler = Substitute.For<IProtocolHandler, ISyncPeer>();
            peer.OutSession.TryGetProtocolHandler(Protocol.Eth, out Arg.Any<IProtocolHandler?>()).Returns(x =>
            {
                x[1] = protocolHandler;
                return true;
            });

            byte version = 65;
            protocolHandler.ProtocolVersion.Returns(version);
            if (protocolHandler is ISyncPeer syncPeer)
            {
                UInt256 difficulty = 0x5ea4ed;
                syncPeer.TotalDifficulty.Returns(difficulty);
                syncPeer.HeadHash.Returns(statusReceived ? TestItem.KeccakA : null);
            }

            IProtocolHandler p2PProtocolHandler = Substitute.For<IProtocolHandler, IP2PProtocolHandler>();
            peer.OutSession.TryGetProtocolHandler(Protocol.P2P, out Arg.Any<IProtocolHandler?>()).Returns(x =>
            {
                x[1] = p2PProtocolHandler;
                return true;
            });

            if (p2PProtocolHandler is IP2PProtocolHandler p2PHandler)
            {
                p2PHandler.AgreedCapabilities.Returns(new List<Capability> { new("eth", 65), new("eth", 64) });
            }

            return peer;
        }

        private static Peer SetUpPeerB()
        {
            Node node = new(TestItem.PublicKeyB, "95.217.106.25", 22222, true);
            node.ClientId = "Geth/v1.9.26-unstable/linux-amd64/go1.15.6";

            Peer peer = new(node);
            peer.InSession = null;
            peer.OutSession = null;

            return peer;
        }

        private static Peer SetUpPeerC()
        {
            Peer peer = new(null!);
            peer.InSession = Substitute.For<ISession>();
            peer.InSession.RemoteNodeId.Returns(TestItem.PublicKeyB);

            IProtocolHandler p2PProtocolHandler = Substitute.For<IProtocolHandler, IP2PProtocolHandler>();
            peer.InSession.TryGetProtocolHandler(Protocol.P2P, out Arg.Any<IProtocolHandler?>()).Returns(x =>
            {
                x[1] = p2PProtocolHandler;
                return true;
            });

            if (p2PProtocolHandler is IP2PProtocolHandler p2PHandler)
            {
                p2PHandler.AgreedCapabilities.Returns(new List<Capability> { });
            }

            return peer;
        }

        private IParityRpcModule CreateParityRpcModule(IPeerManager? peerManager = null, ITxPool? txPool = null, ISpecProvider? specProvider = null, IBlockFinder? blockFinder = null) => new ParityRpcModule(_ethereumEcdsa,
                txPool ?? _txPool,
                blockFinder ?? _blockTree,
                _receiptStorage,
                new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 8545),
                _signerStore,
                new MemKeyStore(new[] { TestItem.PrivateKeyA }, Path.Combine("testKeyStoreDir", Path.GetRandomFileName())),
                specProvider ?? MainnetSpecProvider.Instance,
                peerManager ?? Substitute.For<IPeerManager>(),
                new BlocksConfig());

        [Test]
        public async Task parity_pendingTransactions()
        {
            await Task.Delay(100);
            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, "parity_pendingTransactions");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":[{\"hash\":\"0xd4720d1b81c70ed4478553a213a83bd2bf6988291677f5d05c6aae0b287f947e\",\"nonce\":\"0x0\",\"blockHash\":null,\"blockNumber\":null,\"transactionIndex\":null,\"from\":\"0x0000000000000000000000000000000000000002\",\"to\":\"0x0000000000000000000000000000000000000000\",\"value\":\"0x1\",\"gasPrice\":\"0x1\",\"gas\":\"0x5208\",\"input\":\"0x\",\"raw\":\"0xf85f8001825208940000000000000000000000000000000000000000018025a0ef2effb79771cbe42fc7f9cc79440b2a334eedad6e528ea45c2040789def4803a0515bdfe298808be2e07879faaeacd0ad17f3b13305b9f971647bbd5d5b584642\",\"creates\":null,\"publicKey\":\"0x977fb4387a5fd033cab0799f81fcfb74c4991d5fc47f3c3a23ab43a5bd1ad7fcba4056bb2491a077678a47b3164d7dfba57aad1200bfcf4ed5eff29f5585e808\",\"chainId\":\"0x1\",\"condition\":null,\"r\":\"0xef2effb79771cbe42fc7f9cc79440b2a334eedad6e528ea45c2040789def4803\",\"s\":\"0x515bdfe298808be2e07879faaeacd0ad17f3b13305b9f971647bbd5d5b584642\",\"v\":\"0x25\",\"standardV\":\"0x0\"}],\"id\":67}";
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public async Task parity_pendingTransactions_With_Address()
        {
            await Task.Delay(100);
            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, "parity_pendingTransactions", "0x0000000000000000000000000000000000000002");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":[{\"hash\":\"0xd4720d1b81c70ed4478553a213a83bd2bf6988291677f5d05c6aae0b287f947e\",\"nonce\":\"0x0\",\"blockHash\":null,\"blockNumber\":null,\"transactionIndex\":null,\"from\":\"0x0000000000000000000000000000000000000002\",\"to\":\"0x0000000000000000000000000000000000000000\",\"value\":\"0x1\",\"gasPrice\":\"0x1\",\"gas\":\"0x5208\",\"input\":\"0x\",\"raw\":\"0xf85f8001825208940000000000000000000000000000000000000000018025a0ef2effb79771cbe42fc7f9cc79440b2a334eedad6e528ea45c2040789def4803a0515bdfe298808be2e07879faaeacd0ad17f3b13305b9f971647bbd5d5b584642\",\"creates\":null,\"publicKey\":\"0x977fb4387a5fd033cab0799f81fcfb74c4991d5fc47f3c3a23ab43a5bd1ad7fcba4056bb2491a077678a47b3164d7dfba57aad1200bfcf4ed5eff29f5585e808\",\"chainId\":\"0x1\",\"condition\":null,\"r\":\"0xef2effb79771cbe42fc7f9cc79440b2a334eedad6e528ea45c2040789def4803\",\"s\":\"0x515bdfe298808be2e07879faaeacd0ad17f3b13305b9f971647bbd5d5b584642\",\"v\":\"0x25\",\"standardV\":\"0x0\"}],\"id\":67}";
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public async Task parity_pendingTransactions_With_Address_Empty_Result()
        {
            await Task.Delay(100);
            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, "parity_pendingTransactions", "0x0000000000000000000000000000000000000005");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":[],\"id\":67}";
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public async Task parity_pendingTransactions_reports_a_frame_transaction_gas_at_the_next_block_spec()
        {
            Transaction frameTx = FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.SelfVerify(100_000), FrameTxTestFrames.Pay(100_000));
            frameTx.GasLimit = 200_000;
            frameTx.Hash = TestItem.KeccakA;
            frameTx.ChainId = MainnetSpecProvider.Instance.ChainId;
            frameTx.To = null;
            ISpecProvider specProvider = new CustomSpecProvider(((ForkActivation)0, Prague.Instance), (new ForkActivation(0, 12), Eip8141Prototype.Instance));
            IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
            blockFinder.Head.Returns(Build.A.Block.WithNumber(0).WithTimestamp(0).TestObject);
            ITxPool txPool = Substitute.For<ITxPool>();
            txPool.GetPendingTransactions().Returns([frameTx]);
            FrameTxValidation.TryCalculateGasBudget(frameTx, Eip8141Prototype.Instance, out _, out _, out ulong includedGas);

            string serialized = await RpcTest.TestSerializedRequest(CreateParityRpcModule(txPool: txPool, specProvider: specProvider, blockFinder: blockFinder), "parity_pendingTransactions");

            using JsonDocument document = JsonDocument.Parse(serialized);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(includedGas, Is.Not.EqualTo(frameTx.GasLimit), "the included gas must differ from the summed limits for the check to tell them apart");
                Assert.That(document.RootElement.GetProperty("result")[0].GetProperty("gas").GetString(), Is.EqualTo($"0x{includedGas:x}"));
            }
        }

        [Test]
        public async Task parity_pendingTransactions_keeps_the_intrinsic_gas_memo_of_a_non_frame_transaction()
        {
            Transaction legacyTx = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            IIntrinsicGasMemo memo = Substitute.For<IIntrinsicGasMemo>();
            legacyTx.IntrinsicGasMemo = memo;
            ISpecProvider specProvider = new CustomSpecProvider(((ForkActivation)0, Prague.Instance), (new ForkActivation(0, 12), Eip8141Prototype.Instance));
            IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
            blockFinder.Head.Returns(Build.A.Block.WithNumber(0).WithTimestamp(0).TestObject);
            ITxPool txPool = Substitute.For<ITxPool>();
            txPool.GetPendingTransactions().Returns([legacyTx]);

            await RpcTest.TestSerializedRequest(CreateParityRpcModule(txPool: txPool, specProvider: specProvider, blockFinder: blockFinder), "parity_pendingTransactions");

            Assert.That(legacyTx.IntrinsicGasMemo, Is.SameAs(memo));
        }

        /// <remarks>
        /// A typed transaction signs its chain id in the payload and its signature's v is 27 + yParity, so the
        /// EIP-155 decoding of v yields no chain id. Its chain id is the explicit field, the same one
        /// eth_getTransactionByHash reports. Signing on a chain other than mainnet tells that field apart from a constant.
        /// </remarks>
        [TestCase(TxType.Legacy)]
        [TestCase(TxType.AccessList)]
        [TestCase(TxType.EIP1559)]
        [TestCase(TxType.SetCode)]
        public async Task parity_pendingTransactions_reports_the_chain_id_and_the_public_key_of_the_signer(TxType type)
        {
            Transaction signed = Build.A.Transaction.WithType(type)
                .WithMaxFeePerGas(2).WithMaxPriorityFeePerGas(1).WithAuthorizationCodeIfAuthorizationListTx()
                .Signed(new EthereumEcdsa(31337), TestItem.PrivateKeyD).WithSenderAddress(TestItem.AddressD).TestObject;

            ITxPool txPool = Substitute.For<ITxPool>();
            txPool.GetPendingTransactions().Returns([signed]);

            string serialized = await RpcTest.TestSerializedRequest(CreateParityRpcModule(txPool: txPool), "parity_pendingTransactions");

            using JsonDocument document = JsonDocument.Parse(serialized);
            JsonElement result = document.RootElement.GetProperty("result")[0];
            string? chainId = result.TryGetProperty("chainId", out JsonElement value) ? value.GetString() : null;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chainId, Is.EqualTo("0x7a69"), serialized);
                Assert.That(result.GetProperty("publicKey").GetString(), Is.EqualTo(TestItem.PublicKeyD.ToString()));
            }
        }

        /// <remarks>
        /// An EIP-8141 frame transaction is accepted with no envelope signature, and every pending transaction
        /// is mapped through the same constructor, so one of them in the pool used to throw the whole request.
        /// </remarks>
        [Test]
        public async Task parity_pendingTransactions_maps_a_pool_holding_a_frame_transaction()
        {
            Transaction ordinary = Build.A.Transaction.Signed(_ethereumEcdsa, TestItem.PrivateKeyD, false)
                .WithSenderAddress(TestItem.AddressD).TestObject;
            ordinary.Signature!.V = 37;

            Transaction frameTx = FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.SelfVerify());
            frameTx.ChainId = MainnetSpecProvider.Instance.ChainId;
            frameTx.To = null;

            ITxPool txPool = Substitute.For<ITxPool>();
            txPool.GetPendingTransactions().Returns([ordinary, frameTx]);

            string serialized = await RpcTest.TestSerializedRequest(CreateParityRpcModule(txPool: txPool), "parity_pendingTransactions");

            using JsonDocument document = JsonDocument.Parse(serialized);
            JsonElement frame = document.RootElement.GetProperty("result")[1];
            using (Assert.EnterMultipleScope())
            {
                // The explicit chain id of the signed payload, which is the only place it survives.
                Assert.That(frame.GetProperty("chainId").GetString(), Is.EqualTo("0x1"));
                // Absent rather than a fabricated zero-value signature.
                Assert.That(frame.GetProperty("r").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(frame.GetProperty("s").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(frame.GetProperty("v").GetString(), Is.EqualTo("0x0"));
                Assert.That(frame.GetProperty("standardV").GetString(), Is.EqualTo("0x0"));
                Assert.That(frame.TryGetProperty("publicKey", out _), Is.False, "no envelope key to recover");
                Assert.That(frame.GetProperty("creates").ValueKind, Is.EqualTo(JsonValueKind.Null));
            }
        }

        [Test]
        public async Task parity_getBlockReceipts()
        {
            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, "parity_getBlockReceipts", "latest");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":[{\"transactionHash\":\"0x026217c3c4eb1f0e9e899553759b6e909b965a789c6136d256674718617c8142\",\"transactionIndex\":\"0x0\",\"blockHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockNumber\":\"0x1\",\"cumulativeGasUsed\":\"0x7d0\",\"gasUsed\":\"0x3e8\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"to\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"contractAddress\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"logs\":[{\"removed\":false,\"logIndex\":\"0x0\",\"transactionIndex\":\"0x0\",\"transactionHash\":\"0x026217c3c4eb1f0e9e899553759b6e909b965a789c6136d256674718617c8142\",\"blockHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockNumber\":\"0x1\",\"blockTimestamp\":\"0xf4241\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]}],\"logsBloom\":\"0x00000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x0\",\"type\":\"0x0\"},{\"transactionHash\":\"0xd0183bfd42ccd8fccb7722b108e052d12d2cf5a32a144b6a6f3a975c4d7d14a1\",\"transactionIndex\":\"0x1\",\"blockHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockNumber\":\"0x1\",\"cumulativeGasUsed\":\"0x7d0\",\"gasUsed\":\"0x3e8\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"to\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"contractAddress\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"logs\":[{\"removed\":false,\"logIndex\":\"0x1\",\"transactionIndex\":\"0x1\",\"transactionHash\":\"0xd0183bfd42ccd8fccb7722b108e052d12d2cf5a32a144b6a6f3a975c4d7d14a1\",\"blockHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockNumber\":\"0x1\",\"blockTimestamp\":\"0xf4241\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]}],\"logsBloom\":\"0x00000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x0\",\"type\":\"0x0\"},{\"transactionHash\":\"0xf8ab484b10dc0398f03957d1062bbe3526048b74d429f8a8c9c57fa7ac5fa436\",\"transactionIndex\":\"0x2\",\"blockHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockNumber\":\"0x1\",\"cumulativeGasUsed\":\"0x7d0\",\"gasUsed\":\"0x3e8\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"to\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"contractAddress\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"logs\":[{\"removed\":false,\"logIndex\":\"0x2\",\"transactionIndex\":\"0x2\",\"transactionHash\":\"0xf8ab484b10dc0398f03957d1062bbe3526048b74d429f8a8c9c57fa7ac5fa436\",\"blockHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockNumber\":\"0x1\",\"blockTimestamp\":\"0xf4241\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]}],\"logsBloom\":\"0x00000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x0\",\"type\":\"0x0\"}],\"id\":67}";
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public async Task parity_getBlockReceipts_fails_when_the_receipts_of_a_block_with_transactions_are_missing()
        {
            _receiptStorage.RemoveReceipts(_blockTree.Head!);

            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, "parity_getBlockReceipts", "latest");

            Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable"},"id":67}"""));
        }

        [Test]
        public async Task parity_enode()
        {
            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, "parity_enode");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":\"enode://a49ac7010c2e0a444dfeeabadbafa4856ba4a2d732acb86d20c577b3b365fdaeb0a70ce47f890cf2f9fca562a7ed784f76eb870a2c75c0f2ab476a70ccb67e92@127.0.0.1:8545\",\"id\":67}";
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public async Task parity_setEngineSigner()
        {
            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, new JsonRpcContext(RpcEndpoint.IPC), "parity_setEngineSigner", TestItem.AddressA, "password");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":true,\"id\":67}";
            using (Assert.EnterMultipleScope())
            {
                Assert.That(serialized, Is.EqualTo(expectedResult));
                Assert.That(_signerStore.Address, Is.EqualTo(TestItem.AddressA));
                Assert.That(_signerStore.CanSign, Is.True);
            }
        }

        [Test]
        public async Task parity_setEngineSignerSecret()
        {
            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, new JsonRpcContext(RpcEndpoint.IPC), "parity_setEngineSignerSecret", TestItem.PrivateKeyA.ToString());
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":true,\"id\":67}";
            using (Assert.EnterMultipleScope())
            {
                Assert.That(serialized, Is.EqualTo(expectedResult));
                Assert.That(_signerStore.Address, Is.EqualTo(TestItem.AddressA));
                Assert.That(_signerStore.CanSign, Is.True);
            }
        }

        [Test]
        public async Task parity_clearEngineSigner()
        {
            await RpcTest.TestSerializedRequest(_parityRpcModule, new JsonRpcContext(RpcEndpoint.IPC), "parity_setEngineSigner", TestItem.AddressA, "password");
            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, new JsonRpcContext(RpcEndpoint.IPC), "parity_clearEngineSigner");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":true,\"id\":67}";
            using (Assert.EnterMultipleScope())
            {
                Assert.That(serialized, Is.EqualTo(expectedResult));
                Assert.That(_signerStore.Address, Is.EqualTo(Address.Zero));
                Assert.That(_signerStore.CanSign, Is.False);
            }
        }

        [Test]
        public async Task parity_netPeers_standard_case()
        {
            string serialized = await RpcTest.TestSerializedRequest(_parityRpcModule, "parity_netPeers");
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":{\"active\":3,\"connected\":5,\"max\":15,\"peers\":[{\"id\":\"", TestItem.PublicKeyA, "\",\"name\":\"Geth/v1.9.21-stable/linux-amd64/go1.15.2\",\"caps\":[\"eth/65\",\"eth/64\"],\"network\":{\"localAddress\":\"127.0.0.1\",\"remoteAddress\":\"Handshake\"},\"protocols\":{\"eth\":{\"version\":65,\"difficulty\":\"0x5ea4ed\",\"head\":\"", TestItem.KeccakA, "\"}}},{\"name\":\"Geth/v1.9.26-unstable/linux-amd64/go1.15.6\",\"caps\":[],\"network\":{\"localAddress\":\"95.217.106.25\"},\"protocols\":{}},{\"id\":\"", TestItem.PublicKeyB, "\",\"caps\":[],\"network\":{\"remoteAddress\":\"Handshake\"},\"protocols\":{}}]},\"id\":67}");
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public async Task parity_netPeers_eth_status_not_received()
        {
            Peer peer = SetUpPeerA(statusReceived: false);
            IPeerManager peerManager = Substitute.For<IPeerManager>();
            peerManager.ActivePeers.Returns(new List<Peer> { peer });
            peerManager.ActivePeersCount.Returns(1);

            IParityRpcModule parityRpcModule = CreateParityRpcModule(peerManager);

            string serialized = await RpcTest.TestSerializedRequest(parityRpcModule, "parity_netPeers");
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":{\"active\":1,\"connected\":0,\"max\":0,\"peers\":[{\"id\":\"", TestItem.PublicKeyA, "\",\"name\":\"Geth/v1.9.21-stable/linux-amd64/go1.15.2\",\"caps\":[\"eth/65\",\"eth/64\"],\"network\":{\"localAddress\":\"127.0.0.1\",\"remoteAddress\":\"Handshake\"},\"protocols\":{}}]},\"id\":67}");
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public async Task parity_netPeers_empty_ActivePeers()
        {
            IPeerManager peerManager = Substitute.For<IPeerManager>();
            peerManager.ActivePeers.Returns(new List<Peer> { });
            peerManager.ConnectedPeers.Returns(new List<Peer> { new(new Node(TestItem.PublicKeyA, "111.1.1.1", 11111, true)) });
            peerManager.ConnectedPeersCount.Returns(1);

            IParityRpcModule parityRpcModule = CreateParityRpcModule(peerManager);

            string serialized = await RpcTest.TestSerializedRequest(parityRpcModule, "parity_netPeers");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":{\"active\":0,\"connected\":1,\"max\":0,\"peers\":[]},\"id\":67}";
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public async Task parity_netPeers_null_ActivePeers()
        {
            IParityRpcModule parityRpcModule = CreateParityRpcModule();

            string serialized = await RpcTest.TestSerializedRequest(parityRpcModule, "parity_netPeers");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":{\"active\":0,\"connected\":0,\"max\":0,\"peers\":[]},\"id\":67}";
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public void ParityTransaction_WithFullPublicKeyJson_DeserializesSuccessfully()
        {
            const string fullKeyHex = "a49ac7010c2e0a444dfeeabadbafa4856ba4a2d732acb86d20c577b3b365f52e5a8728693008d97ae83d51194f273455acf1a30e6f3926aefaede484c07d8ec3";
            byte[] fullPublicKeyBytes = Bytes.FromHexString(fullKeyHex);

            string json = $$"""
                {
                    "publicKey": "0x{{fullKeyHex}}",
                    "hash": "0xd4720d1b81c70ed4478553a213a83bd2bf6988291677f5d05c6aae0b287f947e"
                }
                """;

            EthereumJsonSerializer serializer = new();
            ParityTransaction tx = serializer.Deserialize<ParityTransaction>(json)!;

            Assert.That(tx.PublicKey, Is.Not.Null);
            Assert.That(tx.PublicKey.Bytes.Length, Is.EqualTo(64));
            Assert.That(tx.PublicKey.Bytes, Is.EqualTo(fullPublicKeyBytes));
        }

        [Test]
        public void ParityTransaction_WithLeadingZeroPublicKey_SerializesFullWidth()
        {
            // The first hex digit is zero. A public key is DATA per EIP-1474. All 128 digits must survive.
            const string leadingZeroKeyHex = "0a9ac7010c2e0a444dfeeabadbafa4856ba4a2d732acb86d20c577b3b365f52e5a8728693008d97ae83d51194f273455acf1a30e6f3926aefaede484c07d8ec3";
            ParityTransaction tx = new() { PublicKey = new PublicKey(leadingZeroKeyHex) };

            string json = new EthereumJsonSerializer().Serialize(tx);

            Assert.That(json, Does.Contain($"\"publicKey\":\"0x{leadingZeroKeyHex}\""));
        }
    }
}
