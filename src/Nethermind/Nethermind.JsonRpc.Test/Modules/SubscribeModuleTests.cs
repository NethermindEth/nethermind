// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Facade.Filters;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Timers;
using Nethermind.Facade.Eth;
using Nethermind.Int256;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Admin;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.JsonRpc.WebSockets;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Serialization.Json;
using Nethermind.Sockets;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Synchronization;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.TxPool;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Network.Rlpx;

namespace Nethermind.JsonRpc.Test.Modules
{
    [Parallelizable(ParallelScope.None)]
    public class SubscribeModuleTests
    {
        private ISubscribeRpcModule _subscribeRpcModule = null!;
        private ILogManager _logManager = null!;
        private IBlockTree _blockTree = null!;
        private ITxPool _txPool = null!;
        private IReceiptStorage _receiptStorage = null!;
        private FilterStore _filterStore = null!;
        private ISubscriptionManager _subscriptionManager = null!;
        private JsonRpcConfig _jsonRpcConfig = null!;
        private IJsonRpcDuplexClient _jsonRpcDuplexClient = null!;
        private ISpecProvider _specProvider = null!;
        private IReceiptMonitor _receiptCanonicalityMonitor = null!;
        private ISyncConfig _syncConfig = null!;
        private ISyncProgressResolver _syncProgressResolver = null!;
        private EthSyncingInfo _ethSyncingInfo;

        // Sends run on the subscription's background loop, and the first one can take over a second on a cold CI runner.
        private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan NoDeliveryWait = TimeSpan.FromSeconds(1);
        // Every notification is a send of its own on that loop.
        private static readonly TimeSpan AllDeliveriesTimeout = TimeSpan.FromMinutes(1);
        private static readonly Lazy<IRpcModuleProvider> NoModuleProvider = new(NullModuleProvider.Instance);
        private IPeerPool _peerPool;
        private IRlpxHost _rlpxPeer;

        [SetUp]
        public void Setup()
        {
            _logManager = Substitute.For<ILogManager>();
            _blockTree = Substitute.For<IBlockTree>();
            _txPool = Substitute.For<ITxPool>();
            _receiptStorage = Substitute.For<IReceiptStorage>();
            _specProvider = Substitute.For<ISpecProvider>();
            _filterStore = new FilterStore(new TimerFactory(), FilterStore.DefaultTimeout, FilterStore.DefaultCleanupInterval, maxFiltersPerOwner: 0, maxFilters: 1);
            _jsonRpcDuplexClient = Substitute.For<IJsonRpcDuplexClient>();
            _receiptCanonicalityMonitor = new ReceiptCanonicalityMonitor(_receiptStorage, _blockTree, _logManager, MainnetSpecProvider.Instance);
            _syncConfig = new SyncConfig();
            _syncProgressResolver = Substitute.For<ISyncProgressResolver>();
            _ethSyncingInfo = new EthSyncingInfo(_blockTree, Substitute.For<ISyncPointers>(), _syncConfig,
                new StaticSelector(SyncMode.All), _syncProgressResolver, Synchronization.No.BeaconSync, _logManager);
            _peerPool = Substitute.For<IPeerPool>();
            _rlpxPeer = Substitute.For<IRlpxHost>();

            SubscriptionFactory subscriptionFactory = new();

            // Register the standard subscription types in the dictionary
            subscriptionFactory.RegisterStandardEthSubscriptions(_blockTree, _logManager, _specProvider, _receiptCanonicalityMonitor, _filterStore, _txPool, _ethSyncingInfo, new BlockForRpcFactory(_blockTree, NullBlockTimestampMsProvider.Instance), new BlocksConfig().SecondsPerSlot, NullBlockTimestampMsProvider.Instance);

            _jsonRpcConfig = new JsonRpcConfig();
            _subscriptionManager = new SubscriptionManager(
            subscriptionFactory,
            _jsonRpcConfig,
            _logManager);

            _subscribeRpcModule = new SubscribeRpcModule(_subscriptionManager, NoModuleProvider);
            _subscribeRpcModule.Context = new JsonRpcContext(RpcEndpoint.Ws, _jsonRpcDuplexClient);

            // block numbers matching filters in LogsSubscriptions with null arguments will be 33333-77777
            BlockHeader fromBlock = Build.A.BlockHeader.WithNumber(33333).TestObject;
            BlockHeader toBlock = Build.A.BlockHeader.WithNumber(77777).TestObject;
            _blockTree.FindHeader(Arg.Any<BlockParameter>()).Returns(fromBlock);
            _blockTree.FindHeader(Arg.Any<BlockParameter>(), true).Returns(toBlock);

            _specProvider.ChainId.Returns(BlockchainIds.Mainnet);
        }

        [Test]
        public void Peer_events_require_admin_on_the_request_endpoint([Values] bool adminEnabled)
        {
            JsonRpcConfig config = new() { EnabledModules = [ModuleType.Admin, ModuleType.Eth] };
            RpcModuleProvider provider = new(Substitute.For<IFileSystem>(), config, new EthereumJsonSerializer(), [], LimboLogs.Instance);
            provider.Register(new BoundedModulePool<IAdminRpcModule>(
                new SingletonFactory<IAdminRpcModule>(Substitute.For<IAdminRpcModule>()), exclusiveCapacity: 1, timeout: 1000));
            string[] modules = adminEnabled ? [ModuleType.Admin, ModuleType.Eth] : [ModuleType.Eth];
            JsonRpcUrl url = new("ws", "localhost", 8546, RpcEndpoint.Ws, isAuthenticated: false, modules);
            ISubscriptionManager manager = Substitute.For<ISubscriptionManager>();
            manager.AddSubscription(_jsonRpcDuplexClient, SubscriptionType.AdminSubscription.PeerEvents, null).Returns("subscription");
            SubscribeRpcModule module = new(manager, new Lazy<IRpcModuleProvider>(provider)) { Context = new JsonRpcContext(RpcEndpoint.Ws, _jsonRpcDuplexClient, url) };

            ResultWrapper<string> result = module.eth_subscribe(SubscriptionType.AdminSubscription.PeerEvents);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Result.ResultType, Is.EqualTo(adminEnabled ? ResultType.Success : ResultType.Failure));
                manager.Received(adminEnabled ? 1 : 0).AddSubscription(_jsonRpcDuplexClient, SubscriptionType.AdminSubscription.PeerEvents, null);
            }
        }

        [Test]
        public void Peer_events_are_refused_without_a_module_provider()
        {
            ISubscriptionManager manager = Substitute.For<ISubscriptionManager>();
            SubscribeRpcModule module = new(manager);

            ResultWrapper<string> result = module.eth_subscribe(SubscriptionType.AdminSubscription.PeerEvents);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
                manager.DidNotReceiveWithAnyArgs().AddSubscription(default!, default!, default);
            }
        }

        [TearDown]
        public void TearDown()
        {
            _jsonRpcDuplexClient?.Dispose();
            _receiptCanonicalityMonitor?.Dispose();
            _filterStore.Dispose();
        }

        [TestCase("logs", "ReceiptsInserted")]
        [TestCase("transactionReceipts", "ReceiptsInserted")]
        [TestCase("newHeads", "BlockAddedToMain")]
        [TestCase("newPendingTransactions", "NewPending")]
        [TestCase("droppedPendingTransactions", "EvictedPending")]
        [TestCase("syncing", "NewBestSuggestedBlock")]
        [TestCase("syncing", "NewHeadBlock")]
        public void Factory_attaches_one_handler_until_the_last_subscriber_leaves(string kind, string eventName)
        {
            IReceiptMonitor monitor = Substitute.For<IReceiptMonitor>();
            SubscriptionFactory factory = new();
            factory.RegisterStandardEthSubscriptions(_blockTree, _logManager, _specProvider, monitor, _filterStore,
                _txPool, _ethSyncingInfo, new BlockForRpcFactory(_blockTree, NullBlockTimestampMsProvider.Instance), new BlocksConfig().SecondsPerSlot, NullBlockTimestampMsProvider.Instance);
            object source = kind switch
            {
                "logs" or "transactionReceipts" => monitor,
                "newPendingTransactions" or "droppedPendingTransactions" => _txPool,
                _ => _blockTree
            };

            CheckHandlers(0, 0);
            using Subscription first = factory.CreateSubscription(_jsonRpcDuplexClient, kind, null);
            using Subscription second = factory.CreateSubscription(_jsonRpcDuplexClient, kind, null);
            CheckHandlers(1, 0);
            first.Dispose();
            first.Dispose();
            CheckHandlers(1, 0);
            second.Dispose();
            CheckHandlers(1, 1);
            using Subscription next = factory.CreateSubscription(_jsonRpcDuplexClient, kind, null);
            CheckHandlers(2, 1);

            void CheckHandlers(int added, int removed)
            {
                string[] calls = [.. source.ReceivedCalls().Select(c => c.GetMethodInfo().Name)];
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(calls.Count(n => n == "add_" + eventName), Is.EqualTo(added));
                    Assert.That(calls.Count(n => n == "remove_" + eventName), Is.EqualTo(removed));
                }
            }
        }

        private static void AssertDelivery(WaitHandle received, bool shouldReceiveResult) =>
            Assert.That(received.WaitOne(shouldReceiveResult ? DeliveryTimeout : NoDeliveryWait), Is.EqualTo(shouldReceiveResult));

        private JsonRpcResult GetBlockAddedToMainResult(BlockReplacementEventArgs blockReplacementEventArgs, out string subscriptionId, TransactionsOption? options = null, bool shouldReceiveResult = true)
        {
            NewHeadSubscription newHeadSubscription = new(_jsonRpcDuplexClient, _blockTree, _logManager, _specProvider, new BlockForRpcFactory(_blockTree, NullBlockTimestampMsProvider.Instance), options);

            JsonRpcResult jsonRpcResult = new();

            ManualResetEvent manualResetEvent = new(false);
            newHeadSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResult = j;
                manualResetEvent.Set();
            }));

            _blockTree.BlockAddedToMain += Raise.EventWith(new object(), blockReplacementEventArgs);
            _receiptStorage.NewCanonicalReceipts += Raise.EventWith(new object(), blockReplacementEventArgs);
            AssertDelivery(manualResetEvent, shouldReceiveResult);

            subscriptionId = newHeadSubscription.Id;
            return jsonRpcResult;
        }

        private List<JsonRpcResult> GetLogsSubscriptionResult(Filter filter, BlockReplacementEventArgs blockEventArgs, out string subscriptionId, int expectedResults = 1)
        {
            using LogsSubscription logsSubscription = new(_jsonRpcDuplexClient, _receiptCanonicalityMonitor, _filterStore, _blockTree, _logManager, filter);
            subscriptionId = logsSubscription.Id;

            return CollectResults(logsSubscription, expectedResults, () =>
            {
                _blockTree.BlockAddedToMain += Raise.EventWith(new object(), blockEventArgs);
                _receiptStorage.NewCanonicalReceipts += Raise.EventWith(new object(), blockEventArgs);
            });
        }

        private static List<JsonRpcResult> CollectResults(LogsSubscription logsSubscription, int expectedResults, Action raiseEvents)
        {
            List<JsonRpcResult> jsonRpcResults = [];
            SemaphoreSlim received = new(0);
            logsSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResults.Add(j);
                received.Release();
            }));

            raiseEvents();

            for (int i = 0; i < expectedResults; i++)
            {
                Assert.That(received.Wait(TimeSpan.FromSeconds(30)), Is.True, $"result {i + 1} of {expectedResults} was not published");
            }

            return jsonRpcResults;
        }

        private JsonRpcResult GetNewPendingTransactionsResult(TxEventArgs txEventArgs, out string subscriptionId, TransactionsOption? option = null, bool shouldReceiveResult = true)
        {
            NewPendingTransactionsSubscription newPendingTransactionsSubscription = new(_jsonRpcDuplexClient, _txPool, _specProvider, _blockTree, new BlocksConfig().SecondsPerSlot, _logManager, option);
            JsonRpcResult jsonRpcResult = new();

            ManualResetEvent manualResetEvent = new(false);
            newPendingTransactionsSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResult = j;
                manualResetEvent.Set();
            }));

            _txPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(new object(), txEventArgs);
            AssertDelivery(manualResetEvent, shouldReceiveResult);

            subscriptionId = newPendingTransactionsSubscription.Id;
            return jsonRpcResult;
        }

        private JsonRpcResult GetDroppedPendingTransactionsResult(TxEventArgs txEventArgs, out string subscriptionId, bool shouldReceiveResult = true)
        {
            DroppedPendingTransactionsSubscription droppedPendingTransactionsSubscription = new(_jsonRpcDuplexClient, _txPool, _logManager);
            JsonRpcResult jsonRpcResult = new();

            ManualResetEvent manualResetEvent = new(false);
            droppedPendingTransactionsSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResult = j;
                manualResetEvent.Set();
            }));

            _txPool.EvictedPending += Raise.Event<EventHandler<TxEventArgs>>(new object(), txEventArgs);
            AssertDelivery(manualResetEvent, shouldReceiveResult);

            subscriptionId = droppedPendingTransactionsSubscription.Id;
            return jsonRpcResult;
        }

        private SyncingSubscription GetSyncingSubscription(ulong bestSuggested, ulong head)
        {
            BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(bestSuggested).TestObject;
            _blockTree.FindBestSuggestedHeader().Returns(blockHeader);

            Block block = Build.A.Block.WithNumber(head).TestObject;
            _blockTree.Head.Returns(block);

            EthSyncingInfo ethSyncingInfo = new(_blockTree, Substitute.For<ISyncPointers>(), _syncConfig,
                new StaticSelector(SyncMode.All), _syncProgressResolver, Synchronization.No.BeaconSync, _logManager);

            SyncingSubscription syncingSubscription = new(_jsonRpcDuplexClient, _blockTree, ethSyncingInfo, _logManager);

            return syncingSubscription;
        }

        private JsonRpcResult GetSyncingSubscriptionResult(bool newHead, SyncingSubscription syncingSubscription, BlockEventArgs blockEventArgs, bool shouldReceiveResult = true)
        {
            JsonRpcResult jsonRpcResult = new();

            ManualResetEvent manualResetEvent = new(false);
            syncingSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResult = j;
                manualResetEvent.Set();
            }));

            if (newHead) _blockTree.NewHeadBlock += Raise.EventWith(new object(), blockEventArgs);
            else _blockTree.NewBestSuggestedBlock += Raise.EventWith(new object(), blockEventArgs);

            AssertDelivery(manualResetEvent, shouldReceiveResult);

            return jsonRpcResult;
        }

        private JsonRpcResult GetPeerEventsAddResult(PeerEventArgs peerEventArgs, out string subscriptionId, bool shouldReceiveResult = true)
        {
            PeerEventsSubscription peerEventsSubscription = new(_jsonRpcDuplexClient, _logManager, _peerPool, _rlpxPeer);
            JsonRpcResult jsonRpcResult = new();
            ManualResetEvent manualResetEvent = new(false);
            peerEventsSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResult = j;
                manualResetEvent.Set();
            }));
            _peerPool.PeerAdded += Raise.EventWith(new object(), peerEventArgs);
            AssertDelivery(manualResetEvent, shouldReceiveResult);
            subscriptionId = peerEventsSubscription.Id;
            return jsonRpcResult;
        }
        private JsonRpcResult GetPeerEventsRemovedResult(PeerEventArgs peerEventArgs, out string subscriptionId, bool shouldReceiveResult = true)
        {
            PeerEventsSubscription peerEventsSubscription = new(_jsonRpcDuplexClient, _logManager, _peerPool, _rlpxPeer);
            JsonRpcResult jsonRpcResult = new();
            ManualResetEvent manualResetEvent = new(false);
            peerEventsSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResult = j;
                manualResetEvent.Set();
            }));
            _peerPool.PeerRemoved += Raise.EventWith(new object(), peerEventArgs);
            AssertDelivery(manualResetEvent, shouldReceiveResult);
            subscriptionId = peerEventsSubscription.Id;
            return jsonRpcResult;
        }

        [Test]
        public async Task Wrong_subscription_name()
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "wrongSubscriptionType");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32601,\"message\":\"no \\\"wrongSubscriptionType\\\" subscription in eth namespace\"},\"id\":67}";
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public async Task No_subscription_name()
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe");
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"missing value for required argument 0\"},\"id\":67}";
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public async Task NewHeadSubscription_creating_result()
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newHeads");
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void Subscription_id_is_a_uint_quantity()
        {
            // A random id would start with a zero one time in 16, which a uint quantity must not.
            for (int i = 0; i < 256; i++)
            {
                using DroppedPendingTransactionsSubscription subscription = new(_jsonRpcDuplexClient, _txPool, _logManager);
                Assert.That(subscription.Id, Does.Match("^0x[1-9a-f][0-9a-f]{31}$"));
            }
        }

        [Test]
        public async Task NewHeadSubscription_with_includeTransactions_arg()
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newHeads", "{\"includeTransactions\":true}");
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public async Task NewHeadSubscription_with_bool_arg([Values("true", "false")] string boolArg)
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newHeads", boolArg);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [TestCase("1")]
        [TestCase("[true]")]
        public async Task NewHeadSubscription_with_an_option_of_another_kind_returns_invalid_params(string option)
        {
            using JsonDocument args = JsonDocument.Parse(option);

            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newHeads", args.RootElement);
            string subscribed = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newHeads", true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":-32602,"message":"invalid argument 1: expected a boolean or an object with includeTransactions"},"id":67}"""));
                Assert.That(subscribed, Does.Match("""^\{"jsonrpc":"2\.0","result":"0x[0-9a-f]{32}","id":67\}$"""), "a valid subscription still follows");
            }
        }

        /// <remarks>An empty string stands for an undefined element, the one kind no JSON text parses to.</remarks>
        [TestCase("true", true)]
        [TestCase("false", false)]
        [TestCase("\"TRUE\"", true)]
        [TestCase("\"False\"", false)]
        [TestCase("{\"includeTransactions\":true}", true)]
        [TestCase("{}", false)]
        [TestCase("{\"includeTransactions\":1}", false)]
        [TestCase("\"yes\"", null)]
        [TestCase("1", null)]
        [TestCase("[true]", null)]
        [TestCase("null", null)]
        [TestCase("", null)]
        public void TransactionsOption_reads_a_boolean_its_string_or_an_object(string json, bool? expected)
        {
            using JsonDocument? document = json.Length == 0 ? null : JsonDocument.Parse(json);
            TransactionsOption option = new();

            void Read() => option.ReadJson(document?.RootElement ?? default, EthereumJsonSerializer.JsonOptions);

            if (expected is null)
            {
                Assert.That(Read, Throws.TypeOf<SafePublicMessageFormatException>()
                    .With.Message.EqualTo("expected a boolean or an object with includeTransactions"));
                return;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Read, Throws.Nothing);
                Assert.That(option.IncludeTransactions, Is.EqualTo(expected));
            }
        }

        [Test]
        public void NewHeadSubscription_on_BlockAddedToMain_event2()
        {
            Block block = Build.A.Block.WithDifficulty(1991).WithExtraData(new byte[] { 3, 5, 8 }).TestObject;
            BlockReplacementEventArgs blockReplacementEventArgs = new(block);
            TransactionsOption option = new()
            {
                IncludeTransactions = true
            };

            JsonRpcResult jsonRpcResult = GetBlockAddedToMainResult(blockReplacementEventArgs, out string subscriptionId, option);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"difficulty\":\"0x7c7\",\"extraData\":\"0x030508\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2e3c1c2a507dc3071a16300858d4e75390e5f43561515481719a1e0dadf22585\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x2ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e2\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0xff483e972a04a9a62bb4b7d04ae403c615604e4090521ecc5bb7af67f71be09c\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x200\",\"stateRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void NewHeadSubscription_on_BlockAddedToMain_event()
        {
            Block block = Build.A.Block.WithDifficulty(1991).WithExtraData(new byte[] { 3, 5, 8 }).TestObject;
            BlockReplacementEventArgs blockReplacementEventArgs = new(block);

            JsonRpcResult jsonRpcResult = GetBlockAddedToMainResult(blockReplacementEventArgs, out string subscriptionId);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"difficulty\":\"0x7c7\",\"extraData\":\"0x030508\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2e3c1c2a507dc3071a16300858d4e75390e5f43561515481719a1e0dadf22585\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x2ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e2\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0xff483e972a04a9a62bb4b7d04ae403c615604e4090521ecc5bb7af67f71be09c\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x200\",\"stateRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void NewHeadSubscription_on_BlockAddedToMain_event_with_null_block()
        {
            BlockReplacementEventArgs blockReplacementEventArgs = new(null!);

            JsonRpcResult jsonRpcResult = GetBlockAddedToMainResult(blockReplacementEventArgs, out _, shouldReceiveResult: false);

            Assert.That(jsonRpcResult.Response, Is.Null);
        }

        [Test]
        public void NewHeadSubscription_should_send_notifications_when_adding_multiple_blocks_at_once_and_after_reorgs()
        {
            MainnetSpecProvider specProvider = MainnetSpecProvider.Instance;
            BlockTree blockTree = Build.A.BlockTree()
                .WithoutSettingHead
                .WithSpecProvider(specProvider)
                .TestObject;

            NewHeadSubscription newHeadSubscription = new(_jsonRpcDuplexClient, blockTree, _logManager, specProvider, new BlockForRpcFactory(blockTree, NullBlockTimestampMsProvider.Instance));
            ConcurrentQueue<JsonRpcResult> jsonRpcResult = new();

            Block block0 = Build.A.Block.Genesis.TestObject;
            Block block1 = Build.A.Block.WithParent(block0).WithDifficulty(1).TestObject;
            Block block2 = Build.A.Block.WithParent(block1).WithDifficulty(2).TestObject;
            Block block3 = Build.A.Block.WithParent(block2).WithDifficulty(3).TestObject;
            Block block1B = Build.A.Block.WithParent(block0).WithDifficulty(4).TestObject;
            Block block2B = Build.A.Block.WithParent(block1B).WithDifficulty(5).TestObject;

            blockTree.SuggestBlock(block0);
            blockTree.SuggestBlock(block1);
            blockTree.SuggestBlock(block2);
            blockTree.SuggestBlock(block3);
            blockTree.SuggestBlock(block1B);
            blockTree.SuggestBlock(block2B);

            ManualResetEvent manualResetEvent = new(false);
            newHeadSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResult.Enqueue(j);

                if (jsonRpcResult.Count is 3 or 5)
                    manualResetEvent.Set();
            }));

            // Explicit-extent moves (genesis is not canonical in this lightweight tree, and these are sibling
            // branches off it), so move exactly the supplied blocks rather than walking back to genesis.
            blockTree.ForceMainChainForTest(new Block[] { block1, block2, block3 });
            Assert.That(manualResetEvent.WaitOne(AllDeliveriesTimeout), Is.True);
            manualResetEvent.Reset();
            blockTree.ForceMainChainForTest(new Block[] { block1B, block2B });
#pragma warning disable NUnit2045 // Completion must be confirmed before inspecting or advancing the operation.
            Assert.That(manualResetEvent.WaitOne(AllDeliveriesTimeout), Is.True);
#pragma warning restore NUnit2045

            Assert.That(jsonRpcResult.Count, Is.EqualTo(5));
            Assert.That(blockTree.Head, Is.EqualTo(block2B));

            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Last().Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", newHeadSubscription.Id, "\",\"result\":{\"difficulty\":\"0x5\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x13f51c304a84742a660b0327c003765af51cb255f7cfa8d1d6c41c99c1c3ecd4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x2ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e2\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x2\",\"parentHash\":\"0xd07062cc54724bd878b1b826bfa59f24cac986a11a151f2239b16f2a4436f9b2\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x1fe\",\"stateRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"timestamp\":\"0xf4242\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]}}}");
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [Test]
        public void NewHeadSubscription_should_send_notifications_in_order()
        {
            MainnetSpecProvider specProvider = MainnetSpecProvider.Instance;

            BlockTree blockTree = Build.A.BlockTree()
                .WithoutSettingHead
                .WithSpecProvider(specProvider)
                .TestObject;

            NewHeadSubscription newHeadSubscription = new(_jsonRpcDuplexClient, blockTree, _logManager, specProvider, new BlockForRpcFactory(blockTree, NullBlockTimestampMsProvider.Instance));
            ConcurrentQueue<JsonRpcResult> jsonRpcResult = new();

            Block block0 = Build.A.Block.Genesis.WithDifficulty(0).TestObject;

            List<Block> blocks = [block0];

            for (int i = 1; i < 21; i++)
            {
                UInt256 difficulty = (UInt256)i;
                blocks.Add(Build.A.Block.WithParent(blocks[i - 1]).WithDifficulty(difficulty).TestObject);
            }

            foreach (Block block in blocks)
            {
                blockTree.SuggestBlock(block);
            }

            ManualResetEvent manualResetEvent = new(false);
            newHeadSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResult.Enqueue(j);

                if (jsonRpcResult.Count == 21)
                {
                    manualResetEvent.Set();
                }
            }));

            // The list includes genesis and the test expects a notification per block (21). The walk stops at
            // genesis without re-moving it, so move exactly the supplied blocks to fire all 21 events.
            blockTree.ForceMainChainForTest(blocks);

#pragma warning disable NUnit2045 // Completion must be confirmed before inspecting or advancing the operation.
            Assert.That(manualResetEvent.WaitOne(AllDeliveriesTimeout), Is.True);
#pragma warning restore NUnit2045

            Assert.That(jsonRpcResult.Count, Is.EqualTo(21));
            Assert.That(blockTree.Head, Is.EqualTo(blocks[20]));

            for (int i = 0; i < 21; i++)
            {
                jsonRpcResult.TryDequeue(out JsonRpcResult result);

                using JsonDocument notification = JsonDocument.Parse(RpcTest.SerializeResponse(result.Response!));
                Assert.That(notification.RootElement.GetProperty("params").GetProperty("result").GetProperty("difficulty").GetString(),
                    Is.EqualTo($"0x{i:x}"), $"notification {i} must carry block {i}");
            }
        }

        [TestCase(null)]
        [TestCase("""{"fromBlock":"latest","toBlock":"latest","address":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","topics":["0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760"]}""")]
        public async Task LogsSubscription_opens_at_installed_filter_capacity(string? filter)
        {
            Assert.That(_filterStore.TrySaveFilter(_filterStore.CreateBlockFilter()), Is.True);

            string serialized = filter is null
                ? await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "logs")
                : await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "logs", filter);
            using JsonDocument response = JsonDocument.Parse(serialized);
            Assert.That(response.RootElement.GetProperty("result").GetString(), Does.Match("^0x[0-9a-fA-F]{32}$"));
        }

        [Test]
        public async Task LogsSubscription_dispose_regression()
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "logs", "{\"address\":[\"0x0000000000000000000000000000000000000314\"],\"fromBlock\":\"0x0\",\"toBlock\":\"latest\",\"topics\":[]}");
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [TestCase("invalid_param")]
        [TestCase("{\"fromBlock\":\"-1\"}")]
        [TestCase("{\"fromBlock\":\"0x10000000000000000\"}")]
        [TestCase("{\"toBlock\":\"notanumber\"}")]
        [TestCase("{\"address\":\"0xzz705ae4c6f81b66cdb323c65f4e8133690fc099\"}")]
        [TestCase("{\"blockHash\":\"0xzz783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"}")]
        public async Task LogsSubscription_with_malformed_args_returns_invalid_params(string args)
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "logs", args);
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"Invalid params\"},\"id\":67}";
            Assert.That(expectedResult, Is.EqualTo(serialized), "malformed eth_subscribe/logs args should map to InvalidParams, not InternalError");
        }

        [TestCase("{\"address\":\"0xc2d77d118326c33bbe36ebeabf4f7ed6bc2dda\"}", "invalid address: hex has invalid length 19 after decoding; expected 20 for address")]
        [TestCase("{\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b7\"]}", "hex has invalid length 31 after decoding; expected 32 for topic")]
        [TestCase("{\"topics\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"}", "expected an array of topics")]
        public async Task LogsSubscription_with_malformed_args_returns_invalid_params_with_reason(string args, string reason)
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "logs", args);
            string expectedResult = $"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":-32602,\"message\":\"invalid argument 1: {reason}\"}},\"id\":67}}";
            Assert.That(serialized, Is.EqualTo(expectedResult));
        }

        [TestCase("logs", "0", "expected a filter object")]
        [TestCase("logs", "[]", "expected a filter object")]
        [TestCase("logs", "\"0\"", "expected a filter object")]
        [TestCase("transactionReceipts", "true", "expected an object with transactionHashes")]
        [TestCase("transactionReceipts", "[]", "expected an object with transactionHashes")]
        public async Task Subscription_with_a_filter_of_another_kind_returns_invalid_params(string subscriptionName, string args, string reason)
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", subscriptionName, args);
            Assert.That(serialized, Is.EqualTo($$"""{"jsonrpc":"2.0","error":{"code":-32602,"message":"invalid argument 1: {{reason}}"},"id":67}"""));
        }

        [TestCase("0x12")]
        [TestCase("0x")]
        [TestCase("0x00000000000000000000000000000000000000000000000000000000000000")]
        [TestCase("0x000000000000000000000000000000000000000000000000000000000000000000")]
        public async Task TransactionReceiptsSubscription_with_hash_of_wrong_length_returns_invalid_params(string hash)
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "transactionReceipts", $$"""{"transactionHashes":["{{hash}}"]}""");
            Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":-32602,"message":"Invalid params"},"id":67}"""));
        }

        [Test]
        public async Task TransactionReceiptsSubscription_with_too_many_hashes_returns_invalid_params_with_reason()
        {
            string hashes = string.Join(",", Enumerable.Repeat($"\"{TestItem.KeccakA}\"", 201));
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "transactionReceipts", $$"""{"transactionHashes":[{{hashes}}]}""");

            Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":-32602,"message":"Cannot subscribe to more than 200 transaction hashes at once."},"id":67}"""));
        }

        [Test]
        public async Task LogsSubscription_with_too_long_string_arguments_returns_invalid_params()
        {
            string args = new('a', 1_000_001);
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "logs", args);
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"subscription args string length 1000001 exceeds maximum allowed length of 1000000\"},\"id\":67}";
            Assert.That(expectedResult, Is.EqualTo(serialized), "oversized string args should be rejected before subscription creation");
        }

        [Test]
        public void LogsSubscription_with_null_arguments_on_NewHeadBlock_event()
        {
            ulong blockNumber = 55555;
            Filter filter = Substitute.For<Filter>();

            LogEntry logEntry = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
            TxReceipt[] txReceipts = { Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntry).TestObject };
            _receiptStorage.Get(Arg.Any<Block>()).Returns(txReceipts);

            Block block = Build.A.Block.WithNumber(blockNumber).TestObject;
            BlockReplacementEventArgs blockEventArgs = new(block);

            List<JsonRpcResult> jsonRpcResults = GetLogsSubscriptionResult(filter, blockEventArgs, out string? subscriptionId);

            Assert.That(jsonRpcResults.Count, Is.EqualTo(1));
            string serialized = RpcTest.SerializeResponse(jsonRpcResults[0].Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0x0\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void LogsSubscription_with_not_matching_block_on_NewHeadBlock_event()
        {
            Filter filter = new() { FromBlock = new BlockParameter(33333) };

            // The out-of-range block is raised first: had it been published, it would be the first result.
            List<JsonRpcResult> jsonRpcResults = PublishThroughLogsSubscription(filter, expectedResults: 1,
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(22222).TestObject),
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(33333).TestObject));

#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
            Assert.That(jsonRpcResults, Has.Count.EqualTo(1));
#pragma warning restore NUnit2045
            Assert.That(RpcTest.SerializeResponse(jsonRpcResults[0].Response), Does.Contain("\"blockNumber\":\"0x8235\""));
        }

        [Test]
        public void LogsSubscription_with_null_arguments_publishes_logs_of_a_block_below_the_head()
        {
            // The head is already past this block when its event is handled (multi-block branch, or a head advancing
            // before the asynchronous dispatch); "latest" must not be resolved against it.
            SetHead(100);

            List<JsonRpcResult> jsonRpcResults = PublishThroughLogsSubscription(null, expectedResults: 1,
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(99).TestObject));

#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
            Assert.That(jsonRpcResults, Has.Count.EqualTo(1));
#pragma warning restore NUnit2045
            Assert.That(RpcTest.SerializeResponse(jsonRpcResults[0].Response), Does.Contain("\"blockNumber\":\"0x63\"").And.Contain("\"removed\":false"));
        }

        [Test]
        public void LogsSubscription_with_null_arguments_publishes_removed_logs_of_a_reorged_block_below_the_head()
        {
            SetHead(100);

            List<JsonRpcResult> jsonRpcResults = PublishThroughLogsSubscription(null, expectedResults: 2,
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(99).WithExtraData([1]).TestObject, removed: true),
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(99).TestObject));

#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
            Assert.That(jsonRpcResults, Has.Count.EqualTo(2));
#pragma warning restore NUnit2045
            Assert.That(RpcTest.SerializeResponse(jsonRpcResults[0].Response), Does.Contain("\"removed\":true"));
            Assert.That(RpcTest.SerializeResponse(jsonRpcResults[1].Response), Does.Contain("\"removed\":false"));
        }

        [Test]
        public void LogsSubscription_with_earliest_fromBlock_does_not_resolve_it()
        {
            // "earliest" is the default lower bound of a supplied filter; a missing genesis header must not drop the logs.
            _blockTree.FindHeader(Arg.Any<BlockParameter>()).Returns((BlockHeader?)null);
            Filter filter = new() { FromBlock = BlockParameter.Earliest };

            List<JsonRpcResult> jsonRpcResults = PublishThroughLogsSubscription(filter, expectedResults: 1,
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(99).TestObject));

            Assert.That(jsonRpcResults, Has.Count.EqualTo(1));
        }

        [Test]
        public void LogsSubscription_with_blockHash_filter_publishes_only_that_block()
        {
            BlockHeader wanted = Build.A.BlockHeader.WithNumber(99).TestObject;
            BlockHeader sibling = Build.A.BlockHeader.WithNumber(99).WithExtraData([1]).TestObject;
            BlockParameter blockHash = new(wanted.Hash!);
            _blockTree.FindHeader(Arg.Is<BlockParameter>(p => p.BlockHash == wanted.Hash)).Returns(wanted);
            _blockTree.FindHeader(Arg.Is<BlockParameter>(p => p.BlockHash == wanted.Hash), true).Returns(wanted);
            Filter filter = new() { FromBlock = blockHash, ToBlock = blockHash };

            List<JsonRpcResult> jsonRpcResults = PublishThroughLogsSubscription(filter, expectedResults: 1,
                MatchingLogEvent(sibling),
                MatchingLogEvent(wanted));

#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
            Assert.That(jsonRpcResults, Has.Count.EqualTo(1));
#pragma warning restore NUnit2045
            Assert.That(RpcTest.SerializeResponse(jsonRpcResults[0].Response), Does.Contain($"\"blockHash\":\"{wanted.Hash}\""));
        }

        [Test]
        public void LogsSubscription_with_numeric_bounds_publishes_only_blocks_within_them()
        {
            Filter filter = new() { FromBlock = new BlockParameter(99), ToBlock = new BlockParameter(100) };

            List<JsonRpcResult> jsonRpcResults = PublishThroughLogsSubscription(filter, expectedResults: 2,
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(98).TestObject),
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(101).TestObject),
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(99).TestObject),
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(100).TestObject));

#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
            Assert.That(jsonRpcResults, Has.Count.EqualTo(2));
#pragma warning restore NUnit2045
            Assert.That(RpcTest.SerializeResponse(jsonRpcResults[0].Response), Does.Contain("\"blockNumber\":\"0x63\""));
            Assert.That(RpcTest.SerializeResponse(jsonRpcResults[1].Response), Does.Contain("\"blockNumber\":\"0x64\""));
        }

        [Test]
        public void LogsSubscription_with_one_sided_hash_bound_publishes_from_that_block_onward()
        {
            BlockHeader from = Build.A.BlockHeader.WithNumber(100).TestObject;
            _blockTree.FindHeader(Arg.Is<BlockParameter>(p => p.BlockHash == from.Hash)).Returns(from);
            Filter filter = new() { FromBlock = new BlockParameter(from.Hash!) };

            List<JsonRpcResult> jsonRpcResults = PublishThroughLogsSubscription(filter, expectedResults: 2,
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(99).TestObject),
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(100).WithExtraData([1]).TestObject),
                MatchingLogEvent(Build.A.BlockHeader.WithNumber(101).TestObject));

#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
            Assert.That(jsonRpcResults, Has.Count.EqualTo(2));
#pragma warning restore NUnit2045
            Assert.That(RpcTest.SerializeResponse(jsonRpcResults[0].Response), Does.Contain("\"blockNumber\":\"0x64\""));
            Assert.That(RpcTest.SerializeResponse(jsonRpcResults[1].Response), Does.Contain("\"blockNumber\":\"0x65\""));
        }

        [Test]
        public void Subscription_disconnects_a_client_that_falls_too_far_behind()
        {
            _jsonRpcDuplexClient.SendJsonRpcResult(Arg.Any<JsonRpcResult>())
                .Returns(new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
            IReceiptMonitor receiptMonitor = Substitute.For<IReceiptMonitor>();
            ReceiptsEventArgs receiptsEvent = MatchingLogEvent(Build.A.BlockHeader.WithNumber(1).TestObject);

            using (new LogsSubscription(_jsonRpcDuplexClient, receiptMonitor, _filterStore, _blockTree, _logManager, null))
            {
                // The first message blocks the sender and the queue fills behind it.
                for (int i = 0; i < Subscription.MaxQueuedBlocks + 2; i++)
                {
                    receiptMonitor.ReceiptsInserted += Raise.EventWith(new object(), receiptsEvent);
                }

                Assert.That(() => _jsonRpcDuplexClient.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IDisposable.Dispose)),
                    Is.True.After(10_000, 50));
            }
        }

        [Test]
        public void Subscription_does_not_disconnect_a_client_on_one_log_heavy_block()
        {
            _jsonRpcDuplexClient.SendJsonRpcResult(Arg.Any<JsonRpcResult>())
                .Returns(new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
            IReceiptMonitor receiptMonitor = Substitute.For<IReceiptMonitor>();
            ReceiptsEventArgs receiptsEvent = MatchingLogEvent(Build.A.BlockHeader.WithNumber(1).TestObject, logCount: Subscription.MaxQueuedBlocks + 2);
            using ManualResetEventSlim disposed = new();
            _jsonRpcDuplexClient.When(c => c.Dispose()).Do(_ => disposed.Set());

            using (new LogsSubscription(_jsonRpcDuplexClient, receiptMonitor, _filterStore, _blockTree, _logManager, null))
            {
                receiptMonitor.ReceiptsInserted += Raise.EventWith(new object(), receiptsEvent);

                Assert.That(disposed.Wait(TimeSpan.FromMilliseconds(500)), Is.False);
            }
        }

        [Test]
        public void Subscription_does_not_queue_a_block_whose_receipt_blooms_match_no_accepted_log()
        {
            _jsonRpcDuplexClient.SendJsonRpcResult(Arg.Any<JsonRpcResult>())
                .Returns(new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
            IReceiptMonitor receiptMonitor = Substitute.For<IReceiptMonitor>();
            LogEntry fromA = Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject;
            Bloom falsePositive = new(new[] { fromA, Build.A.LogEntry.WithAddress(TestItem.AddressC).TestObject });
            BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithBloom(falsePositive).TestObject;
            ReceiptsEventArgs receiptsEvent = new(header, [Build.A.Receipt.WithBlockNumber(header.Number).WithLogs(fromA).WithBloom(falsePositive).TestObject]);
            Filter filter = new() { FromBlock = BlockParameter.Latest, ToBlock = BlockParameter.Latest, Address = [TestItem.AddressC] };
            using ManualResetEventSlim disposed = new();
            _jsonRpcDuplexClient.When(c => c.Dispose()).Do(_ => disposed.Set());

            using (new LogsSubscription(_jsonRpcDuplexClient, receiptMonitor, _filterStore, _blockTree, _logManager, filter))
            {
                for (int i = 0; i < Subscription.MaxQueuedBlocks + 2; i++)
                {
                    receiptMonitor.ReceiptsInserted += Raise.EventWith(new object(), receiptsEvent);
                }

                Assert.That(disposed.Wait(TimeSpan.FromMilliseconds(500)), Is.False);
                _jsonRpcDuplexClient.DidNotReceive().SendJsonRpcResult(Arg.Any<JsonRpcResult>());
            }
        }

        private void SetHead(ulong number)
        {
            BlockHeader head = Build.A.BlockHeader.WithNumber(number).TestObject;
            _blockTree.FindHeader(Arg.Any<BlockParameter>()).Returns(head);
            _blockTree.FindHeader(Arg.Any<BlockParameter>(), true).Returns(head);
        }

        private static ReceiptsEventArgs MatchingLogEvent(BlockHeader header, bool removed = false, int logCount = 1)
        {
            LogEntry logEntry = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
            TxReceipt[] receipts = { Build.A.Receipt.WithBlockNumber(header.Number).WithBlockHash(header.Hash).WithLogs(Enumerable.Repeat(logEntry, logCount).ToArray()).TestObject };
            return new ReceiptsEventArgs(header, receipts, removed);
        }

        /// <summary>
        /// Raises the receipts events synchronously and in order, so the subscription's send channel (single reader,
        /// FIFO) delivers the published ones in the same order: a block that must be skipped is raised before one that
        /// must be published, and the assertion on the first result is what proves it was skipped.
        /// </summary>
        private List<JsonRpcResult> PublishThroughLogsSubscription(Filter? filter, int expectedResults, params ReceiptsEventArgs[] events)
        {
            IReceiptMonitor receiptMonitor = Substitute.For<IReceiptMonitor>();
            using LogsSubscription logsSubscription = new(_jsonRpcDuplexClient, receiptMonitor, _filterStore, _blockTree, _logManager, filter);

            return CollectResults(logsSubscription, expectedResults, () =>
            {
                foreach (ReceiptsEventArgs receiptsEvent in events)
                {
                    receiptMonitor.ReceiptsInserted += Raise.EventWith(new object(), receiptsEvent);
                }
            });
        }

        [Test]
        public void LogsSubscription_with_null_arguments_on_NewHeadBlock_event_with_one_TxReceipt_with_few_logs()
        {
            ulong blockNumber = 77777;
            Filter filter = Substitute.For<Filter>();

            LogEntry logEntryA = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
            LogEntry logEntryB = Build.A.LogEntry.WithAddress(TestItem.AddressB).WithTopics(TestItem.KeccakB).TestObject;
            LogEntry logEntryC = Build.A.LogEntry.WithData(TestItem.RandomDataC).TestObject;

            TxReceipt[] txReceipts = { Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryA, logEntryB, logEntryC).TestObject };
            _receiptStorage.Get(Arg.Any<Block>()).Returns(txReceipts);

            Block block = Build.A.Block.WithNumber(blockNumber).TestObject;
            BlockReplacementEventArgs blockEventArgs = new(block);

            List<JsonRpcResult> jsonRpcResults = GetLogsSubscriptionResult(filter, blockEventArgs, out string subscriptionId, expectedResults: 3);

            Assert.That(jsonRpcResults.Count, Is.EqualTo(3));
            string serialized = RpcTest.SerializeResponse(jsonRpcResults[0].Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0x12fd1\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0x0\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[1].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"blockNumber\":\"0x12fd1\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x\",\"logIndex\":\"0x1\",\"removed\":false,\"topics\":[\"0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[2].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0x0000000000000000000000000000000000000000\",\"blockNumber\":\"0x12fd1\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010208090a\",\"logIndex\":\"0x2\",\"removed\":false,\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void LogsSubscription_with_null_arguments_on_NewHeadBlock_event_with_few_TxReceipts_with_few_logs()
        {
            ulong blockNumber = 55555;
            Filter filter = Substitute.For<Filter>();

            LogEntry logEntryA = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
            LogEntry logEntryB = Build.A.LogEntry.WithAddress(TestItem.AddressB).WithTopics(TestItem.KeccakB).TestObject;
            LogEntry logEntryC = Build.A.LogEntry.WithData(TestItem.RandomDataC).TestObject;

            TxReceipt[] txReceipts =
            {
            Build.A.Receipt.WithBlockNumber(blockNumber).WithIndex(11).WithLogs(logEntryA).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithIndex(22).WithLogs(logEntryA, logEntryB).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithIndex(33).WithLogs(logEntryB, logEntryC).TestObject
        };

            _receiptStorage.Get(Arg.Any<Block>()).Returns(txReceipts);

            Block block = Build.A.Block.WithNumber(blockNumber).TestObject;
            BlockReplacementEventArgs blockEventArgs = new(block);

            List<JsonRpcResult> jsonRpcResults = GetLogsSubscriptionResult(filter, blockEventArgs, out string subscriptionId, expectedResults: 5);

            Assert.That(jsonRpcResults.Count, Is.EqualTo(5));
            string serialized = RpcTest.SerializeResponse(jsonRpcResults[0].Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0x0\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0xb\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[1].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0x1\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x16\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[2].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x\",\"logIndex\":\"0x2\",\"removed\":false,\"topics\":[\"0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111\"],\"transactionIndex\":\"0x16\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[3].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x\",\"logIndex\":\"0x3\",\"removed\":false,\"topics\":[\"0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111\"],\"transactionIndex\":\"0x21\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[4].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0x0000000000000000000000000000000000000000\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010208090a\",\"logIndex\":\"0x4\",\"removed\":false,\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"],\"transactionIndex\":\"0x21\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void LogsSubscription_logIndex_follows_the_published_block_spec([Values] bool eip8116Enabled)
        {
            LogEntry logEntry = Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject;
            Block block = Build.A.Block.WithNumber(55555).TestObject;
            _receiptStorage.Get(block).Returns(
            [
                Build.A.Receipt.WithBlockNumber(block.Number).WithIndex(0).WithLogs(logEntry).TestObject,
                Build.A.Receipt.WithBlockNumber(block.Number).WithIndex(1).WithLogs(logEntry, logEntry).TestObject
            ]);
            TestSpecProvider specProvider = new(new OverridableReleaseSpec(Bogota.Instance) { IsEip8116Enabled = eip8116Enabled });
            using ReceiptCanonicalityMonitor monitor = new(_receiptStorage, _blockTree, _logManager, specProvider);
            using LogsSubscription logsSubscription = new(_jsonRpcDuplexClient, monitor, _filterStore, _blockTree, _logManager);

            List<JsonRpcResult> results = CollectResults(logsSubscription, 3,
                () => _receiptStorage.NewCanonicalReceipts += Raise.EventWith(new object(), new BlockReplacementEventArgs(block)));

            string[] logIndexes = [.. results.Select(static r => JToken.Parse(RpcTest.SerializeResponse(r.Response))["params"]!["result"]!["logIndex"]!.Value<string>()!)];
            Assert.That(logIndexes, Is.EqualTo(eip8116Enabled ? new[] { "0x0", "0x0", "0x1" } : new[] { "0x0", "0x1", "0x2" }));
        }

        [Test]
        public void Subscriptions_report_millisecond_timestamps_only_when_the_provider_supplies_them([Values] bool withProvider)
        {
            const ulong timestampMs = 1_700_000_000_600;
            Block block = Build.A.Block.WithNumber(55555).WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).TestObject;
            _receiptStorage.Get(block).Returns([Build.A.Receipt.WithBlockNumber(block.Number).WithTransactionHash(block.Transactions[0].Hash)
                .WithLogs(Build.A.LogEntry.TestObject, Build.A.LogEntry.TestObject).TestObject]);
            IBlockTimestampMsProvider provider = NullBlockTimestampMsProvider.Instance;
            if (withProvider)
            {
                provider = Substitute.For<IBlockTimestampMsProvider>();
                provider.GetTimestampMs(Arg.Is<BlockHeader>(h => h.Hash == block.Hash)).Returns(timestampMs);
            }

            SubscriptionFactory factory = new();
            factory.RegisterStandardEthSubscriptions(_blockTree, _logManager, _specProvider, _receiptCanonicalityMonitor, _filterStore,
                _txPool, _ethSyncingInfo, new BlockForRpcFactory(_blockTree, provider), new BlocksConfig().SecondsPerSlot, provider);
            ConcurrentDictionary<string, ConcurrentQueue<JToken>> results = new();
            // newHeads, one logs notification per log, and transactionReceipts.
            using CountdownEvent received = new(4);
            _jsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(r =>
            {
                JToken notification = JToken.Parse(RpcTest.SerializeResponse(r.Response))["params"]!;
                results.GetOrAdd(notification["subscription"]!.Value<string>()!, static _ => new()).Enqueue(notification["result"]!);
                received.Signal();
            }));

            using Subscription newHeads = factory.CreateSubscription(_jsonRpcDuplexClient, SubscriptionType.EthSubscription.NewHeads, "true");
            using Subscription logs = factory.CreateSubscription(_jsonRpcDuplexClient, SubscriptionType.EthSubscription.Logs);
            using Subscription receipts = factory.CreateSubscription(_jsonRpcDuplexClient, SubscriptionType.EthSubscription.TransactionReceipts);
            _blockTree.BlockAddedToMain += Raise.EventWith(new object(), new BlockReplacementEventArgs(block));
            _receiptStorage.NewCanonicalReceipts += Raise.EventWith(new object(), new BlockReplacementEventArgs(block));
            Assert.That(received.Wait(AllDeliveriesTimeout), Is.True);

            JToken head = results[newHeads.Id].Single();
            JToken receipt = results[receipts.Id].Single().Single();
            List<(string Surface, JToken? Field)> fields =
            [
                ("newHeads", head["timestampMs"]),
                ("newHeads transaction", head["transactions"]![0]!["blockTimestampMs"]),
                .. results[logs.Id].Select(static log => ("logs", log["blockTimestampMs"])),
                .. receipt["logs"]!.Select(static log => ("transactionReceipts log", log["blockTimestampMs"])),
            ];
            string? expected = withProvider ? $"\"{timestampMs.ToHexString(true)}\"" : null;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(receipt["logs"]!.Count(), Is.EqualTo(2), "transactionReceipts log count");
                foreach ((string surface, JToken? field) in fields)
                {
                    Assert.That(field?.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo(expected), surface);
                }

                Assert.That(receipt["blockTimestampMs"], Is.Null, "transactionReceipts receipt");
            }

            // Once per block event for each of newHeads, logs and transactionReceipts, however many logs the block has.
            if (withProvider) provider.Received(3).GetTimestampMs(Arg.Is<BlockHeader>(h => h.Hash == block.Hash));
        }

        [Test]
        public void Hash_filtered_transactionReceipts_subscription_reports_the_providers_millisecond_timestamp()
        {
            const ulong timestampMs = 1_700_000_000_600;
            Block block = Build.A.Block.WithNumber(55555).WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).TestObject;
            _receiptStorage.Get(block).Returns([Build.A.Receipt.WithBlockNumber(block.Number).WithTransactionHash(block.Transactions[0].Hash)
                .WithLogs(Build.A.LogEntry.TestObject).TestObject]);
            IBlockTimestampMsProvider provider = Substitute.For<IBlockTimestampMsProvider>();
            provider.GetTimestampMs(Arg.Is<BlockHeader>(h => h.Hash == block.Hash)).Returns(timestampMs);
            SubscriptionFactory factory = new();
            factory.RegisterTransactionReceiptsSubscription(_receiptCanonicalityMonitor, _blockTree, _specProvider, _logManager, provider);
            JToken? receipts = null;
            using ManualResetEventSlim received = new();
            _jsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(r =>
            {
                receipts = JToken.Parse(RpcTest.SerializeResponse(r.Response))["params"]!["result"];
                received.Set();
            }));

            // Alone on the event: an unfiltered subscriber would build the receipt payload this one shares.
            using Subscription subscription = factory.CreateSubscription(_jsonRpcDuplexClient, SubscriptionType.EthSubscription.TransactionReceipts,
                $$"""{"transactionHashes":["{{block.Transactions[0].Hash}}"]}""");
            _receiptStorage.NewCanonicalReceipts += Raise.EventWith(new object(), new BlockReplacementEventArgs(block));

            Assert.That(received.Wait(AllDeliveriesTimeout), Is.True);
            JToken log = receipts!.Single()["logs"]!.Single();
            Assert.That((string?)log["blockTimestampMs"], Is.EqualTo(timestampMs.ToHexString(true)));
        }

        [Test]
        public void Logs_subscription_reports_each_blocks_millisecond_timestamp_on_a_replacement()
        {
            Block removed = Build.A.Block.WithNumber(55555).TestObject;
            Block replacement = Build.A.Block.WithNumber(55555).WithExtraData([1]).TestObject;
            _receiptStorage.Get(removed).Returns([Build.A.Receipt.WithBlockNumber(removed.Number).WithLogs(Build.A.LogEntry.TestObject).TestObject]);
            _receiptStorage.Get(replacement).Returns([Build.A.Receipt.WithBlockNumber(replacement.Number).WithLogs(Build.A.LogEntry.TestObject).TestObject]);
            IBlockTimestampMsProvider provider = Substitute.For<IBlockTimestampMsProvider>();
            provider.GetTimestampMs(Arg.Is<BlockHeader>(h => h.Hash == removed.Hash)).Returns(1_000UL);
            provider.GetTimestampMs(Arg.Is<BlockHeader>(h => h.Hash == replacement.Hash)).Returns(2_000UL);
            SubscriptionFactory factory = new();
            factory.RegisterLogsSubscription(_receiptCanonicalityMonitor, _filterStore, _blockTree, _logManager, provider);
            ConcurrentQueue<JToken> logs = new();
            using CountdownEvent received = new(2);
            _jsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(r =>
            {
                logs.Enqueue(JToken.Parse(RpcTest.SerializeResponse(r.Response))["params"]!["result"]!);
                received.Signal();
            }));

            using Subscription subscription = factory.CreateSubscription(_jsonRpcDuplexClient, SubscriptionType.EthSubscription.Logs);
            _receiptStorage.NewCanonicalReceipts += Raise.EventWith(new object(), new BlockReplacementEventArgs(replacement, removed));

            Assert.That(received.Wait(AllDeliveriesTimeout), Is.True);
            (bool Removed, string? BlockTimestampMs)[] fields = [.. logs.Select(static log => ((bool)log["removed"]!, (string?)log["blockTimestampMs"]))];
            Assert.That(fields, Is.EqualTo(new (bool, string?)[] { (true, 1_000UL.ToHexString(true)), (false, 2_000UL.ToHexString(true)) }));
        }

        [Test]
        public void LogsSubscription_on_NewHeadBlock_event_with_few_TxReceipts_with_few_logs_with_some_address_mismatches()
        {
            ulong blockNumber = 55555;
            Filter filter = new()
            {
                FromBlock = BlockParameter.Latest,
                ToBlock = BlockParameter.Latest,
                Address = [new Address("0xb7705ae4c6f81b66cdb323c65f4e8133690fc099")],
                Topics = [[TestItem.KeccakA]]
            };

            LogEntry logEntryA = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
            LogEntry logEntryB = Build.A.LogEntry.WithAddress(TestItem.AddressB).WithTopics(TestItem.KeccakB).WithData(TestItem.RandomDataB).TestObject;
            LogEntry logEntryC = Build.A.LogEntry.WithData(TestItem.RandomDataC).TestObject;

            TxReceipt[] txReceipts =
            {
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryA, logEntryB, logEntryC).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs().TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryB).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryC, logEntryC, logEntryB, logEntryC, logEntryC, logEntryB).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryA, logEntryC, logEntryB, logEntryA, logEntryC).TestObject,
        };

            _receiptStorage.Get(Arg.Any<Block>()).Returns(txReceipts);

            Block block = Build.A.Block.WithNumber(blockNumber).WithBloom(new Bloom(txReceipts.Select(r => r.Bloom).ToArray())).TestObject;
            BlockReplacementEventArgs blockEventArgs = new(block);

            List<JsonRpcResult> jsonRpcResults = GetLogsSubscriptionResult(filter, blockEventArgs, out string? subscriptionId, expectedResults: 3);

            Assert.That(jsonRpcResults.Count, Is.EqualTo(3));

            string serialized = RpcTest.SerializeResponse(jsonRpcResults[0].Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0x0\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[1].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0xa\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[2].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0xd\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void LogsSubscription_on_NewHeadBlock_event_with_few_TxReceipts_with_few_logs_with_some_topic_mismatches()
        {
            ulong blockNumber = 55555;

            Filter filter = new()
            {
                FromBlock = BlockParameter.Latest,
                ToBlock = BlockParameter.Latest,
                Address = [new Address("0xb7705ae4c6f81b66cdb323c65f4e8133690fc099")],
                Topics = [[TestItem.KeccakA]]
            };

            LogEntry logEntryA = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
            LogEntry logEntryB = Build.A.LogEntry.WithAddress(TestItem.AddressB).WithTopics(TestItem.KeccakB).WithData(TestItem.RandomDataB).TestObject;
            LogEntry logEntryC = Build.A.LogEntry.WithAddress(TestItem.AddressC).WithData(TestItem.RandomDataC).TestObject;

            TxReceipt[] txReceipts =
            {
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryA, logEntryB, logEntryC).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs().TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryB).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryC, logEntryC, logEntryB, logEntryC, logEntryC, logEntryB).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryA, logEntryC, logEntryB, logEntryA, logEntryC).TestObject,
        };

            _receiptStorage.Get(Arg.Any<Block>()).Returns(txReceipts);

            Block block = Build.A.Block.WithNumber(blockNumber).WithBloom(new Bloom(txReceipts.Select(static r => r.Bloom).ToArray())).TestObject;
            BlockReplacementEventArgs blockEventArgs = new(block);

            List<JsonRpcResult> jsonRpcResults = GetLogsSubscriptionResult(filter, blockEventArgs, out string? subscriptionId, expectedResults: 3);

            Assert.That(jsonRpcResults.Count, Is.EqualTo(3));
            string serialized = RpcTest.SerializeResponse(jsonRpcResults[0].Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0x0\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[1].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0xa\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[2].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0xd\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void LogsSubscription_on_NewHeadBlock_event_with_few_TxReceipts_with_few_logs_with_few_topics_and_some_address_and_topic_mismatches()
        {
            ulong blockNumber = 55555;

            Filter filter = new()
            {
                FromBlock = BlockParameter.Latest,
                ToBlock = BlockParameter.Latest,
                Address =
                [
                    new Address("0xb7705ae4c6f81b66cdb323c65f4e8133690fc099"),
                    new Address("0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358")
                ],
                Topics = [[TestItem.KeccakA, TestItem.KeccakD]]
            };

            LogEntry logEntryA = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA, TestItem.KeccakD).WithData(TestItem.RandomDataA).TestObject;
            LogEntry logEntryB = Build.A.LogEntry.WithAddress(TestItem.AddressC).WithTopics(TestItem.KeccakA, TestItem.KeccakD).WithData(TestItem.RandomDataB).TestObject;
            LogEntry logEntryC = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithData(TestItem.RandomDataC).TestObject;
            LogEntry logEntryD = Build.A.LogEntry.WithAddress(TestItem.AddressB).WithTopics(TestItem.KeccakA, TestItem.KeccakD, TestItem.KeccakE).WithData(TestItem.RandomDataB).TestObject;
            LogEntry logEntryE = Build.A.LogEntry.WithTopics(TestItem.KeccakA, TestItem.KeccakD).WithData(TestItem.RandomDataB).TestObject;

            TxReceipt[] txReceipts =
            {
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryA, logEntryB, logEntryC).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs().TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryB).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryE, logEntryE, logEntryB, logEntryD, logEntryE, logEntryB).TestObject,
            Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntryC, logEntryB, logEntryE, logEntryA, logEntryB).TestObject,
        };

            _receiptStorage.Get(Arg.Any<Block>()).Returns(txReceipts);

            Block block = Build.A.Block.WithNumber(blockNumber).WithBloom(new Bloom(txReceipts.Select(static r => r.Bloom).ToArray())).TestObject;
            BlockReplacementEventArgs blockEventArgs = new(block);

            List<JsonRpcResult> jsonRpcResults = GetLogsSubscriptionResult(filter, blockEventArgs, out string? subscriptionId, expectedResults: 3);

            Assert.That(jsonRpcResults.Count, Is.EqualTo(3));
            string serialized = RpcTest.SerializeResponse(jsonRpcResults[0].Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0x0\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"0x6c3fd336b49dcb1c57dd4fbeaf5f898320b0da06a5ef64e798c6497600bb79f2\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[1].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x04050607\",\"logIndex\":\"0x7\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"0x6c3fd336b49dcb1c57dd4fbeaf5f898320b0da06a5ef64e798c6497600bb79f2\",\"0x434b529473163ef4ed9c9341d9b7250ab9183c27e7add004c3bba38c56274e24\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));

            serialized = RpcTest.SerializeResponse(jsonRpcResults[2].Response);
            expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0xd\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"0x6c3fd336b49dcb1c57dd4fbeaf5f898320b0da06a5ef64e798c6497600bb79f2\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void LogsSubscription_should_not_send_logs_of_new_txs_on_ReceiptsInserted_event_but_on_NewHeadBlock_event()
        {
            ulong blockNumber = 55555;
            Filter filter = Substitute.For<Filter>();

            LogsSubscription logsSubscription = new(_jsonRpcDuplexClient, _receiptCanonicalityMonitor, _filterStore, _blockTree, _logManager, filter);

            LogEntry logEntry = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
            TxReceipt[] txReceipts = { Build.A.Receipt.WithBlockNumber(blockNumber).WithLogs(logEntry).TestObject };
            BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(blockNumber).TestObject;
            Block block = Build.A.Block.WithHeader(blockHeader).TestObject;
            _receiptStorage.Get(Arg.Any<Block>()).Returns(txReceipts);

            List<JsonRpcResult> jsonRpcResults = [];

            ManualResetEvent manualResetEvent = new(false);
            ReceiptsEventArgs receiptsEventArgs = new(blockHeader, txReceipts, false);
            logsSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResults.Add(j);
                manualResetEvent.Set();
            }));
            _receiptCanonicalityMonitor.ReceiptsInserted += Raise.EventWith(new object(), receiptsEventArgs);
            AssertDelivery(manualResetEvent, shouldReceiveResult: false);

            Assert.That(jsonRpcResults.Count, Is.EqualTo(0));

            BlockReplacementEventArgs blockEventArgs = new(block);
            _blockTree.BlockAddedToMain += Raise.EventWith(new object(), blockEventArgs);
            _receiptStorage.NewCanonicalReceipts += Raise.EventWith(new object(), blockEventArgs);
            AssertDelivery(manualResetEvent, shouldReceiveResult: true);

            Assert.That(jsonRpcResults.Count, Is.EqualTo(1));
            string serialized = RpcTest.SerializeResponse(jsonRpcResults[0].Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", logsSubscription.Id, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0x0\",\"removed\":false,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public async Task NewPendingTransactionsSubscription_creating_result()
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newPendingTransactions");
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public async Task NewPendingTransactionsSubscription_creating_result_with_includeTransactions_arg()
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newPendingTransactions", "{\"includeTransactions\":true}");
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public async Task NewPendingTransactionsSubscription_creating_result_with_bool_arg([Values("true", "false")] string boolArg)
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newPendingTransactions", boolArg);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void NewPendingTransactionsSubscription_on_NewPending_event()
        {
            Transaction transaction = Build.A.Transaction.TestObject;
            transaction.Hash = TestItem.KeccakA;
            TxEventArgs txEventArgs = new(transaction);

            JsonRpcResult jsonRpcResult = GetNewPendingTransactionsResult(txEventArgs, out string? subscriptionId);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":\"", TestItem.KeccakA, "\"}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void NewPendingTransactionsSubscription_on_NewPending_event_with_null_transaction()
        {
            TxEventArgs txEventArgs = new(null!);

            JsonRpcResult jsonRpcResult = GetNewPendingTransactionsResult(txEventArgs, out _, shouldReceiveResult: false);

            Assert.That(jsonRpcResult.Response, Is.Null);
        }

        [Test]
        public void NewPendingTransactionsSubscription_on_NewPending_event_with_null_transactions_hash()
        {
            Transaction transaction = Build.A.Transaction.TestObject;
            transaction.Hash = null;
            TxEventArgs txEventArgs = new(transaction);

            JsonRpcResult jsonRpcResult = GetNewPendingTransactionsResult(txEventArgs, out string? subscriptionId);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\"}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void NewPendingTransactionsSubscription_on_NewPending_with_includeTransactions_param()
        {
            Transaction transaction = Build.A.Transaction.TestObject;
            transaction.Hash = null;
            TxEventArgs txEventArgs = new(transaction);

            TransactionsOption option = new()
            {
                IncludeTransactions = true
            };

            JsonRpcResult jsonRpcResult = GetNewPendingTransactionsResult(txEventArgs, out string subscriptionId, option);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);

            Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse($$$$"""{"jsonrpc":"2.0","method":"eth_subscription","params":{"subscription":"{{{{subscriptionId}}}}","result":{"nonce":"0x0","blockHash":null,"blockNumber":null,"blockTimestamp":null,"transactionIndex":null,"to":"0x0000000000000000000000000000000000000000","value":"0x1","gasPrice":"0x1","gas":"0x5208","input":"0x","type":"0x0","hash":null,"v":"0x0","r":"0x0","s":"0x0","from":null}}}""")).Using(JToken.EqualityComparer));
        }

        [Test]
        [Explicit("Requires a WS server running")]
        public async Task NewPendingTransactionSubscription_multiple_fast_messages([Values(2, 5, 10)] int messages)
        {
            ITxPool txPool = Substitute.For<ITxPool>();

            using ClientWebSocket socket = new();
            await socket.ConnectAsync(new Uri("ws://localhost:1337/"), CancellationToken.None);

            using WebSocketMessageStream stream = new(socket, NullLogManager.Instance);
            using JsonRpcSocketsClient<WebSocketMessageStream> client = new(
                clientName: "TestClient",
                stream: stream,
                endpointType: RpcEndpoint.Ws,
                jsonRpcProcessor: null!,
                jsonRpcLocalStats: new NullJsonRpcLocalStats(),
                jsonSerializer: new EthereumJsonSerializer()
            );

            using NewPendingTransactionsSubscription subscription = new(
                jsonRpcDuplexClient: client,
                txPool: txPool,
                specProvider: _specProvider,
                blockFinder: _blockTree,
                secondsPerSlot: new BlocksConfig().SecondsPerSlot,
                logManager: LimboLogs.Instance);

            for (int i = 0; i < messages; i++)
            {
                Transaction tx = new();
                txPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(txPool, new TxEventArgs(tx));
            }

            // Wait until all messages are sent
            await Task.Delay(1_000);
        }

        [Test]
        [Explicit("Requires a WS server running")]
        public async Task MultipleSubscriptions_concurrent_fast_messages([Values(2, 5, 10)] int messages)
        {
            using ClientWebSocket socket = new();
            await socket.ConnectAsync(new Uri("ws://localhost:1337/"), CancellationToken.None);

            using WebSocketMessageStream stream = new(socket, NullLogManager.Instance);
            using JsonRpcSocketsClient<WebSocketMessageStream> client = new(
                clientName: "TestClient",
                stream: stream,
                endpointType: RpcEndpoint.Ws,
                jsonRpcProcessor: null!,
                jsonRpcLocalStats: new NullJsonRpcLocalStats(),
                jsonSerializer: new EthereumJsonSerializer()
            );

            Task subA = Task.Run(() =>
            {
                ITxPool txPool = Substitute.For<ITxPool>();
                using NewPendingTransactionsSubscription subscription =
                    new(
                        // ReSharper disable once AccessToDisposedClosure
                        jsonRpcDuplexClient: client,
                        txPool: txPool,
                        specProvider: _specProvider,
                        blockFinder: _blockTree,
                        secondsPerSlot: new BlocksConfig().SecondsPerSlot,
                        logManager: LimboLogs.Instance
                    );

                for (int i = 0; i < messages; i++)
                {
                    Transaction tx = new();
                    txPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(txPool, new TxEventArgs(tx));
                }
            });
            Task subB = Task.Run(() =>
            {
                IBlockTree blockTree = Substitute.For<IBlockTree>();
                using NewHeadSubscription subscription =
                    new(
                        // ReSharper disable once AccessToDisposedClosure
                        jsonRpcDuplexClient: client,
                        blockTree: blockTree,
                        specProvider: new TestSpecProvider(new ReleaseSpec()),
                        logManager: LimboLogs.Instance,
                        blockForRpcFactory: new BlockForRpcFactory(blockTree, NullBlockTimestampMsProvider.Instance)
                    );

                for (int i = 0; i < messages; i++)
                {
                    BlockReplacementEventArgs eventArgs = new(Build.A.Block.TestObject);
                    blockTree.BlockAddedToMain += Raise.EventWith(eventArgs);
                    _receiptStorage.NewCanonicalReceipts += Raise.EventWith(new object(), eventArgs);
                }
            });

            await Task.WhenAll(subA, subB);

            // Wait until all messages are sent
            await Task.Delay(1_000);
        }

        [Test]
        public void NewHeadSubscription_with_baseFeePerGas_test()
        {
            _specProvider.GetSpec(Arg.Any<ForkActivation>()).IsEip1559Enabled.Returns(true);
            Block block = Build.A.Block.Genesis.WithBaseFeePerGas(10000).TestObject;
            BlockReplacementEventArgs blockReplacementEventArgs = new(block);
            JsonRpcResult jsonRpcResult = GetBlockAddedToMainResult(blockReplacementEventArgs, out string subscriptionId);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = "{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"" + subscriptionId + "\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x6f38eb4d3ad3beb1f9c6f870b32b55532f2f490bc33dc72696d6bb22dcef5d09\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x204\",\"stateRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"timestamp\":\"0xf4240\",\"baseFeePerGas\":\"0x2710\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]}}}";
            Assert.That(serialized, Is.EqualTo(expectedResult));

        }

        [Test]
        public async Task DroppedPendingTransactionsSubscription_creating_result()
        {
            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "droppedPendingTransactions");
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void DroppedPendingTransactionsSubscription_on_EvictedPending_event()
        {
            Transaction transaction = Build.A.Transaction.TestObject;
            transaction.Hash = TestItem.KeccakA;
            TxEventArgs txEventArgs = new(transaction);

            JsonRpcResult jsonRpcResult = GetDroppedPendingTransactionsResult(txEventArgs, out string? subscriptionId);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\",\"result\":\"", TestItem.KeccakA, "\"}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void DroppedPendingTransactionsSubscription_on_EvictedPending_event_with_null_transaction()
        {
            TxEventArgs txEventArgs = new(null!);

            JsonRpcResult jsonRpcResult = GetDroppedPendingTransactionsResult(txEventArgs, out _, shouldReceiveResult: false);

            Assert.That(jsonRpcResult.Response, Is.Null);
        }

        [Test]
        public void DroppedPendingTransactionsSubscription_on_EvictedPending_event_with_null_transactions_hash()
        {
            Transaction transaction = Build.A.Transaction.TestObject;
            transaction.Hash = null;
            TxEventArgs txEventArgs = new(transaction);

            JsonRpcResult jsonRpcResult = GetDroppedPendingTransactionsResult(txEventArgs, out string? subscriptionId);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", subscriptionId, "\"}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void Hash_only_transaction_subscriptions_do_not_retain_queued_transactions([Values] bool dropped)
        {
            IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
            client.SendJsonRpcResult(Arg.Any<JsonRpcResult>()).Returns(new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
            using Subscription subscription = dropped
                ? new DroppedPendingTransactionsSubscription(client, _txPool, _logManager)
                : new NewPendingTransactionsSubscription(client, _txPool, _specProvider, _blockTree, new BlocksConfig().SecondsPerSlot, _logManager);

            WeakReference transaction = RaiseTransactionEvent(dropped);
            GC.Collect();
            GC.WaitForPendingFinalizers();

            Assert.That(transaction.IsAlive, Is.False);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private WeakReference RaiseTransactionEvent(bool dropped)
        {
            Transaction transaction = Build.A.Transaction.WithHash(TestItem.KeccakA).TestObject;
            if (dropped) _txPool.EvictedPending += Raise.Event<EventHandler<TxEventArgs>>(_txPool, new TxEventArgs(transaction));
            else _txPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(_txPool, new TxEventArgs(transaction));
            // The substitute records the raise, event arguments included.
            _txPool.ClearReceivedCalls();
            return new WeakReference(transaction);
        }

        [Test]
        public void New_head_subscriptions_do_not_retain_queued_previous_blocks()
        {
            IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
            client.SendJsonRpcResult(Arg.Any<JsonRpcResult>()).Returns(new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
            using NewHeadSubscription subscription = new(client, _blockTree, _logManager, _specProvider, new BlockForRpcFactory(_blockTree, NullBlockTimestampMsProvider.Instance));

            (WeakReference queuedBlock, WeakReference previousBlock) = RaiseBlockAddedToMainEvents();
            GC.Collect();
            GC.WaitForPendingFinalizers();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(queuedBlock.IsAlive, Is.True);
                Assert.That(previousBlock.IsAlive, Is.False);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private (WeakReference QueuedBlock, WeakReference PreviousBlock) RaiseBlockAddedToMainEvents()
        {
            Block queuedBlock = Build.A.Block.WithNumber(2).TestObject;
            Block previousBlock = Build.A.Block.WithNumber(1).TestObject;
            // The first send never completes, so the second event stays queued.
            _blockTree.BlockAddedToMain += Raise.EventWith(new object(), new BlockReplacementEventArgs(Build.A.Block.WithNumber(0).TestObject));
            _blockTree.BlockAddedToMain += Raise.EventWith(new object(), new BlockReplacementEventArgs(queuedBlock, previousBlock));
            // The substitute records the raise, event arguments included.
            _blockTree.ClearReceivedCalls();
            return (new WeakReference(queuedBlock), new WeakReference(previousBlock));
        }

        [Test]
        public async Task SyncingSubscription_coalesces_block_events_during_a_sample_into_one_followup()
        {
            IEthSyncingInfo info = Substitute.For<IEthSyncingInfo>();
            BlockEventArgs block = new(Build.A.Block.TestObject);
            using SemaphoreSlim followups = new(0);
            info.GetFullInfo().Returns(
                _ =>
                {
                    _blockTree.NewHeadBlock += Raise.EventWith(_blockTree, block);
                    _blockTree.NewBestSuggestedBlock += Raise.EventWith(_blockTree, block);
                    return SyncingResult.NotSyncing;
                },
                _ =>
                {
                    followups.Release();
                    return SyncingResult.NotSyncing;
                });
            using SyncingSubscription subscription = new(_jsonRpcDuplexClient, _blockTree, info, _logManager);

            _blockTree.NewHeadBlock += Raise.EventWith(_blockTree, block);

            bool resampled = await followups.WaitAsync(DeliveryTimeout);
            bool sampledAgain = await followups.WaitAsync(NoDeliveryWait);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(resampled, Is.True, "events during the first sample request a follow-up");
                Assert.That(sampledAgain, Is.False, "both events share that follow-up");
            }
        }

        [Test]
        public async Task SyncingSubscription_creating_result()
        {
            BlockHeader blockHeader = Build.A.BlockHeader.TestObject;
            _blockTree.FindBestSuggestedHeader().Returns(blockHeader);

            Block block = Build.A.Block.TestObject;
            _blockTree.Head.Returns(block);

            string serialized = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "syncing");
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void SyncingSubscription_on_NewHeadBlock_event_when_sync_no_change()
        {
            SyncingSubscription syncingSubscription = GetSyncingSubscription(10042, 10024);

            Block blockChanged = Build.A.Block.WithNumber(10030).TestObject;
            BlockEventArgs blockEventArgs = new(blockChanged);
            _blockTree.Head.Returns(blockChanged);

            JsonRpcResult jsonRpcResult = GetSyncingSubscriptionResult(true, syncingSubscription, blockEventArgs, shouldReceiveResult: false);

            Assert.That(jsonRpcResult.Response, Is.Null);
        }

        [Test]
        public void SyncingSubscription_on_NewBestSuggestedBlock_event_when_sync_no_change()
        {
            SyncingSubscription syncingSubscription = GetSyncingSubscription(10042, 10024);

            BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(10045).TestObject;
            Block block = new(blockHeader);
            BlockEventArgs blockEventArgs = new(block);
            _blockTree.FindBestSuggestedHeader().Returns(blockHeader);

            JsonRpcResult jsonRpcResult = GetSyncingSubscriptionResult(false, syncingSubscription, blockEventArgs, shouldReceiveResult: false);

            Assert.That(jsonRpcResult.Response, Is.Null);
        }

        [Test]
        public void SyncingSubscription_on_NewHeadBlock_event_when_sync_changed_to_false()
        {
            SyncingSubscription syncingSubscription = GetSyncingSubscription(10042, 10024);

            Block blockChanged = Build.A.Block.WithNumber(10040).TestObject;
            BlockEventArgs blockEventArgs = new(blockChanged);
            _blockTree.Head.Returns(blockChanged);

            JsonRpcResult jsonRpcResult = GetSyncingSubscriptionResult(true, syncingSubscription, blockEventArgs);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", syncingSubscription.Id, "\",\"result\":false}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void SyncingSubscription_on_NewBestSuggestedBlock_event_when_sync_changed_to_false()
        {
            SyncingSubscription syncingSubscription = GetSyncingSubscription(10042, 10024);

            BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(10030).TestObject;
            Block block = new(blockHeader);
            BlockEventArgs blockEventArgs = new(block);
            _blockTree.FindBestSuggestedHeader().Returns(blockHeader);

            JsonRpcResult jsonRpcResult = GetSyncingSubscriptionResult(false, syncingSubscription, blockEventArgs);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", syncingSubscription.Id, "\",\"result\":false}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void SyncingSubscription_on_NewHeadBlock_event_when_sync_changed_to_true()
        {
            SyncingSubscription syncingSubscription = GetSyncingSubscription(10042, 10040);

            Block blockChanged = Build.A.Block.WithNumber(10024).TestObject;
            BlockEventArgs blockEventArgs = new(blockChanged);
            _blockTree.Head.Returns(blockChanged);

            JsonRpcResult jsonRpcResult = GetSyncingSubscriptionResult(true, syncingSubscription, blockEventArgs);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", syncingSubscription.Id, "\",\"result\":{\"startingBlock\":\"0x2728\",\"currentBlock\":\"0x2728\",\"highestBlock\":\"0x273a\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void SyncingSubscription_on_NewBestSuggestedBlock_event_when_sync_changed_to_true()
        {
            SyncingSubscription syncingSubscription = GetSyncingSubscription(10042, 10040);

            BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(10099).TestObject;
            Block block = new(blockHeader);
            BlockEventArgs blockEventArgs = new(block);
            _blockTree.FindBestSuggestedHeader().Returns(blockHeader);

            JsonRpcResult jsonRpcResult = GetSyncingSubscriptionResult(true, syncingSubscription, blockEventArgs);

            Assert.That(jsonRpcResult.Response, Is.Not.Null);
            string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", syncingSubscription.Id, "\",\"result\":{\"startingBlock\":\"0x2738\",\"currentBlock\":\"0x2738\",\"highestBlock\":\"0x2773\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public async Task Eth_unsubscribe_success()
        {
            string serializedSub = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newHeads");
            string subscriptionId = serializedSub.Substring(serializedSub.Length - 44, 34);
            string expectedSub = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", subscriptionId, "\",\"id\":67}");
            Assert.That(expectedSub, Is.EqualTo(serializedSub));

            string serializedUnsub = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_unsubscribe", subscriptionId);
            string expectedUnsub = "{\"jsonrpc\":\"2.0\",\"result\":true,\"id\":67}";

            Assert.That(expectedUnsub, Is.EqualTo(serializedUnsub));
        }

        [Test]
        public async Task Eth_unsubscribe_unknown_subscription_returns_not_found_error()
        {
            string serializedUnsub = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_unsubscribe", "0xdeadbeef");
            string expectedUnsub = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"subscription not found\"},\"id\":67}";

            Assert.That(serializedUnsub, Is.EqualTo(expectedUnsub));
        }

        [Test]
        public async Task Eth_unsubscribe_already_removed_subscription_returns_not_found_error()
        {
            string serializedSub = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newHeads");
            string subscriptionId = serializedSub.Substring(serializedSub.Length - 44, 34);

            string serializedFirstUnsub = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_unsubscribe", subscriptionId);
            Assert.That(serializedFirstUnsub, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":true,\"id\":67}"));

            string serializedSecondUnsub = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_unsubscribe", subscriptionId);
            Assert.That(serializedSecondUnsub, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"subscription not found\"},\"id\":67}"));
        }

        [Test]
        public async Task Subscriptions_remove_after_closing_websockets_client()
        {
            string serializedLogs = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "logs");
            string logsId = serializedLogs.Substring(serializedLogs.Length - 44, 34);
            string expectedLogs = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", logsId, "\",\"id\":67}");
            Assert.That(expectedLogs, Is.EqualTo(serializedLogs));


            string serializedNewPendingTx = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_subscribe", "newPendingTransactions");
            string newPendingTxId = serializedNewPendingTx.Substring(serializedNewPendingTx.Length - 44, 34);
            string expectedNewPendingTx =
                string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", newPendingTxId, "\",\"id\":67}");
            Assert.That(expectedNewPendingTx, Is.EqualTo(serializedNewPendingTx));

            _jsonRpcDuplexClient.Closed += Raise.Event();

            string serializedLogsUnsub = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_unsubscribe", logsId);
            string expectedLogsUnsub = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"subscription not found\"},\"id\":67}";
            Assert.That(serializedLogsUnsub, Is.EqualTo(expectedLogsUnsub));

            string serializedNewPendingTxUnsub = await RpcTest.TestSerializedRequest(_subscribeRpcModule, "eth_unsubscribe", newPendingTxId);
            string expectedNewPendingTxUnsub = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"subscription not found\"},\"id\":67}";
            Assert.That(serializedNewPendingTxUnsub, Is.EqualTo(expectedNewPendingTxUnsub));
        }

        [Test]
        public void LogsSubscription_can_send_logs_with_removed_txs_when_inserted()
        {
            ulong blockNumber = 55555;
            Filter filter = Substitute.For<Filter>();

            LogsSubscription logsSubscription = new(_jsonRpcDuplexClient, _receiptCanonicalityMonitor, _filterStore, _blockTree, _logManager, filter);

            LogEntry logEntry = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
            TxReceipt[] txReceipts = { Build.A.Receipt.WithLogs(logEntry).WithBlockNumber(blockNumber).TestObject };
            BlockHeader blockHeader = Build.A.BlockHeader.WithNumber(blockNumber).TestObject;
            Block block = Build.A.Block.TestObject;
            Block previousBlock = Build.A.Block.WithHeader(blockHeader).WithBloom(new Bloom(txReceipts.Select(r => r.Bloom).ToArray())).TestObject;
            _receiptStorage.Get(previousBlock).Returns(txReceipts);
            _receiptStorage.Get(block).Returns([]);
            List<JsonRpcResult> jsonRpcResults = [];

            ManualResetEvent manualResetEvent = new(false);
            BlockReplacementEventArgs blockEventArgs = new(block, previousBlock);
            logsSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
            {
                jsonRpcResults.Add(j);
                manualResetEvent.Set();
            }));

            _blockTree.BlockAddedToMain += Raise.EventWith(new object(), blockEventArgs);
            _receiptStorage.NewCanonicalReceipts += Raise.EventWith(new object(), blockEventArgs);
            AssertDelivery(manualResetEvent, shouldReceiveResult: true);

            Assert.That(jsonRpcResults.Count, Is.EqualTo(1));
            string serialized = RpcTest.SerializeResponse(jsonRpcResults[0].Response);
            string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"method\":\"eth_subscription\",\"params\":{\"subscription\":\"", logsSubscription.Id, "\",\"result\":{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"blockNumber\":\"0xd903\",\"blockTimestamp\":\"0xf4240\",\"data\":\"0x010203\",\"logIndex\":\"0x0\",\"removed\":true,\"topics\":[\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\"],\"transactionIndex\":\"0x0\"}}}");
            Assert.That(expectedResult, Is.EqualTo(serialized));
        }

        [Test]
        public void Eth_subscribe_above_the_connection_limit_returns_limit_exceeded()
        {
            _jsonRpcConfig.MaxSubscriptionsPerConnection = 2;

            ResultWrapper<string> first = _subscribeRpcModule.eth_subscribe("newHeads");
            ResultWrapper<string> second = _subscribeRpcModule.eth_subscribe("newHeads");
            ResultWrapper<string> refused = _subscribeRpcModule.eth_subscribe("newHeads");
            _subscribeRpcModule.eth_unsubscribe(first.Data);
            ResultWrapper<string> afterRelease = _subscribeRpcModule.eth_subscribe("newHeads");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(second.Result.ResultType, Is.EqualTo(ResultType.Success));
                Assert.That(refused.Result.ResultType, Is.EqualTo(ResultType.Failure));
                Assert.That(refused.ErrorCode, Is.EqualTo(ErrorCodes.LimitExceeded));
                Assert.That(refused.Result.Error, Is.EqualTo("Too many subscriptions. The connection limit is 2."));
                Assert.That(refused.IsTemporary, Is.True);
                Assert.That(afterRelease.Result.ResultType, Is.EqualTo(ResultType.Success));
            }
        }

        [Test]
        public void AddSubscription_above_the_node_limit_is_refused_for_every_connection()
        {
            using IContainer container = BuildSubscriptionContainer(new JsonRpcConfig { MaxSubscriptionsPerConnection = 0, MaxSubscriptions = 2 });
            using ILifetimeScope scope = container.BeginLifetimeScope();
            ISubscriptionManager manager = scope.Resolve<ISubscriptionManager>();
            IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
            client.Id.Returns("first-client");
            IJsonRpcDuplexClient otherClient = Substitute.For<IJsonRpcDuplexClient>();
            otherClient.Id.Returns("second-client");

            manager.AddSubscription(client, "newHeads");
            manager.AddSubscription(client, "newHeads");

            using (Assert.EnterMultipleScope())
            {
                Assert.Throws<LimitExceededException>(() => manager.AddSubscription(otherClient, "newHeads"));
                Assert.Throws<LimitExceededException>(() => manager.AddSubscription(client, "newHeads"));
            }

            manager.RemoveClientSubscriptions(client);

            Assert.DoesNotThrow(() => manager.AddSubscription(otherClient, "newHeads"));
        }

        [Test]
        public void Closing_a_client_releases_its_subscriptions_from_the_node_limit()
        {
            using IContainer container = BuildSubscriptionContainer(new JsonRpcConfig { MaxSubscriptionsPerConnection = 0, MaxSubscriptions = 1 });
            using ILifetimeScope scope = container.BeginLifetimeScope();
            ISubscriptionManager manager = scope.Resolve<ISubscriptionManager>();
            IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
            client.Id.Returns("closing-client");
            IJsonRpcDuplexClient otherClient = Substitute.For<IJsonRpcDuplexClient>();
            otherClient.Id.Returns("other-client");

            manager.AddSubscription(client, "newHeads");
            Assert.Throws<LimitExceededException>(() => manager.AddSubscription(otherClient, "newHeads"));

            client.Closed += Raise.Event();

            Assert.DoesNotThrow(() => manager.AddSubscription(otherClient, "newHeads"));
        }

        [Test]
        public void Authenticated_client_is_not_refused_by_the_node_limit_but_keeps_the_connection_limit()
        {
            using IContainer container = BuildSubscriptionContainer(new JsonRpcConfig { MaxSubscriptionsPerConnection = 2, MaxSubscriptions = 1 });
            using ILifetimeScope scope = container.BeginLifetimeScope();
            ISubscriptionManager manager = scope.Resolve<ISubscriptionManager>();
            IJsonRpcDuplexClient anonymousClient = Substitute.For<IJsonRpcDuplexClient>();
            anonymousClient.Id.Returns("anonymous-client");
            IJsonRpcDuplexClient otherAnonymousClient = Substitute.For<IJsonRpcDuplexClient>();
            otherAnonymousClient.Id.Returns("other-anonymous-client");
            IJsonRpcDuplexClient authenticatedClient = Substitute.For<IJsonRpcDuplexClient>();
            authenticatedClient.Id.Returns("authenticated-client");
            authenticatedClient.IsAuthenticated.Returns(true);

            manager.AddSubscription(anonymousClient, "newHeads");

            using (Assert.EnterMultipleScope())
            {
                Assert.DoesNotThrow(() => manager.AddSubscription(authenticatedClient, "newHeads"));
                Assert.DoesNotThrow(() => manager.AddSubscription(authenticatedClient, "newHeads"));
                Assert.That(() => manager.AddSubscription(authenticatedClient, "newHeads"),
                    Throws.TypeOf<LimitExceededException>().With.Message.EqualTo("Too many subscriptions. The connection limit is 2."));
                Assert.That(() => manager.AddSubscription(otherAnonymousClient, "newHeads"),
                    Throws.TypeOf<LimitExceededException>().With.Message.EqualTo("Too many subscriptions. The node limit is 1."));
            }
        }

        [Test]
        public async Task Subscription_forwards_state_and_argument_to_queued_send()
        {
            using QueueingSubscription subscription = new(Substitute.For<IJsonRpcDuplexClient>());
            TaskCompletionSource<long> sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
            subscription.Queue(sent, long.MaxValue);

            Assert.That(await sent.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(long.MaxValue));
        }

        [Test]
        public void Subscriptions_of_one_connection_share_a_queue_limit()
        {
            IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
            client.SendJsonRpcResult(Arg.Any<JsonRpcResult>())
                .Returns(new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
            using ManualResetEventSlim disposed = new();
            client.When(c => c.Dispose()).Do(_ => disposed.Set());
            QueueingSubscription[] subscriptions = [new(client), new(client), new(client)];
            int sendsPerSubscription = Subscription.MaxQueuedPerConnection / subscriptions.Length + 2;

            try
            {
                foreach (QueueingSubscription subscription in subscriptions)
                {
                    for (int i = 0; i < sendsPerSubscription; i++) subscription.Queue();
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(sendsPerSubscription, Is.LessThan(Subscription.MaxQueuedEvents));
                    Assert.That(disposed.Wait(TimeSpan.FromSeconds(10)), Is.True);
                }
            }
            finally
            {
                foreach (QueueingSubscription subscription in subscriptions) subscription.Dispose();
            }
        }

        [TestCase(true, TestName = "Concurrent_AddSubscription_on_one_connection_admits_one_at_a_connection_limit_of_1")]
        [TestCase(false, TestName = "Concurrent_AddSubscription_on_separate_connections_admits_one_at_a_node_limit_of_1")]
        [Repeat(20)]
        public async Task Concurrent_AddSubscription_admits_only_up_to_the_limit(bool sameConnection)
        {
            const int attempts = 8;
            using IContainer container = BuildSubscriptionContainer(sameConnection
                ? new JsonRpcConfig { MaxSubscriptionsPerConnection = 1, MaxSubscriptions = 0 }
                : new JsonRpcConfig { MaxSubscriptionsPerConnection = 0, MaxSubscriptions = 1 });
            using ILifetimeScope scope = container.BeginLifetimeScope();
            ISubscriptionManager manager = scope.Resolve<ISubscriptionManager>();
            IJsonRpcDuplexClient sharedClient = Substitute.For<IJsonRpcDuplexClient>();
            sharedClient.Id.Returns("shared-client");
            IJsonRpcDuplexClient[] clients = new IJsonRpcDuplexClient[attempts];
            for (int i = 0; i < attempts; i++)
            {
                if (sameConnection)
                {
                    clients[i] = sharedClient;
                    continue;
                }

                clients[i] = Substitute.For<IJsonRpcDuplexClient>();
                clients[i].Id.Returns($"client-{i}");
            }

            using Barrier barrier = new(attempts);
            Task<bool>[] tasks = new Task<bool>[attempts];
            for (int i = 0; i < attempts; i++)
            {
                IJsonRpcDuplexClient client = clients[i];
                tasks[i] = Task.Factory.StartNew(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        manager.AddSubscription(client, "newHeads");
                        return true;
                    }
                    catch (LimitExceededException)
                    {
                        return false;
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            bool[] admitted = await Task.WhenAll(tasks);

            Assert.That(admitted.Count(static a => a), Is.EqualTo(1));
        }

        [Test]
        [Repeat(20)]
        public async Task Concurrent_AddSubscription_keeps_both_limits_and_releases_every_slot()
        {
            const int clientCount = 8;
            const int attemptsPerClient = 8;
            const int nodeLimit = 10;
            const int connectionLimit = 3;
            SubscriptionManager manager = new(NoopSubscriptionFactory(),
                new JsonRpcConfig { MaxSubscriptions = nodeLimit, MaxSubscriptionsPerConnection = connectionLimit }, LimboLogs.Instance);
            IJsonRpcDuplexClient[] clients = new IJsonRpcDuplexClient[clientCount];
            ConcurrentQueue<string>[] admitted = new ConcurrentQueue<string>[clientCount];
            for (int i = 0; i < clientCount; i++)
            {
                clients[i] = Substitute.For<IJsonRpcDuplexClient>();
                clients[i].Id.Returns($"client-{i}");
                admitted[i] = new ConcurrentQueue<string>();
            }

            using Barrier barrier = new(clientCount * attemptsPerClient);
            List<Task> tasks = [];
            for (int i = 0; i < clientCount; i++)
            {
                for (int j = 0; j < attemptsPerClient; j++)
                {
                    int clientIndex = i;
                    tasks.Add(Task.Factory.StartNew(() =>
                    {
                        barrier.SignalAndWait();
                        try
                        {
                            admitted[clientIndex].Enqueue(manager.AddSubscription(clients[clientIndex], "newHeads"));
                        }
                        catch (LimitExceededException)
                        {
                        }
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
                }
            }

            await Task.WhenAll(tasks);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(admitted.Sum(static q => q.Count), Is.EqualTo(nodeLimit));
                Assert.That(admitted.Select(static q => q.Count), Has.All.LessThanOrEqualTo(connectionLimit));
            }

            for (int i = 0; i < clientCount; i++)
            {
                if (i % 2 == 0)
                {
                    foreach (string subscriptionId in admitted[i]) Assert.That(manager.RemoveSubscription(clients[i], subscriptionId), Is.True);
                }
                else
                {
                    clients[i].Closed += Raise.Event();
                }
            }

            foreach (IJsonRpcDuplexClient client in clients)
            {
                string[] subscriptionIds = new string[connectionLimit];
                for (int j = 0; j < connectionLimit; j++) subscriptionIds[j] = manager.AddSubscription(client, "newHeads");
                Assert.That(() => manager.AddSubscription(client, "newHeads"),
                    Throws.TypeOf<LimitExceededException>().With.Message.EqualTo($"Too many subscriptions. The connection limit is {connectionLimit}."));
                foreach (string subscriptionId in subscriptionIds) manager.RemoveSubscription(client, subscriptionId);
            }

            int refilled = 0;
            foreach (IJsonRpcDuplexClient client in clients)
            {
                for (int j = 0; j < connectionLimit; j++)
                {
                    try
                    {
                        manager.AddSubscription(client, "newHeads");
                        refilled++;
                    }
                    catch (LimitExceededException)
                    {
                    }
                }
            }

            Assert.That(refilled, Is.EqualTo(nodeLimit));
        }

        [Test]
        [Repeat(20)]
        public async Task Client_at_its_connection_limit_does_not_take_node_slots_from_other_clients()
        {
            const int nodeLimit = 6;
            const int connectionLimit = 3;
            SubscriptionManager manager = new(NoopSubscriptionFactory(),
                new JsonRpcConfig { MaxSubscriptions = nodeLimit, MaxSubscriptionsPerConnection = connectionLimit }, LimboLogs.Instance);
            IJsonRpcDuplexClient busyClient = Substitute.For<IJsonRpcDuplexClient>();
            busyClient.Id.Returns("busy-client");
            IJsonRpcDuplexClient otherClient = Substitute.For<IJsonRpcDuplexClient>();
            otherClient.Id.Returns("other-client");
            IJsonRpcDuplexClient lateClient = Substitute.For<IJsonRpcDuplexClient>();
            lateClient.Id.Returns("late-client");
            SubscribeRpcModule busyModule = new(manager, NoModuleProvider) { Context = new JsonRpcContext(RpcEndpoint.Ws, busyClient) };
            SubscribeRpcModule otherModule = new(manager, NoModuleProvider) { Context = new JsonRpcContext(RpcEndpoint.Ws, otherClient) };
            SubscribeRpcModule lateModule = new(manager, NoModuleProvider) { Context = new JsonRpcContext(RpcEndpoint.Ws, lateClient) };

            for (int i = 0; i < connectionLimit; i++)
            {
                Assert.That(busyModule.eth_subscribe("newHeads").Result.ResultType, Is.EqualTo(ResultType.Success));
            }

            using CancellationTokenSource stop = new();
            const int hammers = 4;
            using Barrier barrier = new(hammers + 1);
            Task[] hammerTasks = new Task[hammers];
            for (int i = 0; i < hammers; i++)
            {
                hammerTasks[i] = Task.Factory.StartNew(() =>
                {
                    barrier.SignalAndWait();
                    while (!stop.IsCancellationRequested) busyModule.eth_subscribe("newHeads");
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            barrier.SignalAndWait();
            ResultWrapper<string>[] results = new ResultWrapper<string>[nodeLimit - connectionLimit];
            for (int i = 0; i < results.Length; i++) results[i] = otherModule.eth_subscribe("newHeads");
            ResultWrapper<string> overNodeLimit = lateModule.eth_subscribe("newHeads");
            await stop.CancelAsync();
            await Task.WhenAll(hammerTasks);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(results.Select(static r => r.Result.ResultType), Has.All.EqualTo(ResultType.Success));
                Assert.That(overNodeLimit.Result.Error, Is.EqualTo($"Too many subscriptions. The node limit is {nodeLimit}."));
            }
        }

        [Test]
        [Repeat(20)]
        public async Task Refused_adds_racing_a_removal_at_the_node_limit_leave_exactly_the_freed_slot()
        {
            const int refusers = 8;
            SubscriptionManager manager = new(NoopSubscriptionFactory(),
                new JsonRpcConfig { MaxSubscriptions = 1, MaxSubscriptionsPerConnection = 0 }, LimboLogs.Instance);
            IJsonRpcDuplexClient holder = Substitute.For<IJsonRpcDuplexClient>();
            holder.Id.Returns("holder");
            IJsonRpcDuplexClient lateClient = Substitute.For<IJsonRpcDuplexClient>();
            lateClient.Id.Returns("late-client");
            string heldId = manager.AddSubscription(holder, "newHeads");

            int refuserAdmissions = 0;
            using CancellationTokenSource stop = new();
            using Barrier barrier = new(refusers + 1);
            Task[] tasks = new Task[refusers];
            for (int i = 0; i < refusers; i++)
            {
                IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
                client.Id.Returns($"refused-{i}");
                tasks[i] = Task.Factory.StartNew(() =>
                {
                    barrier.SignalAndWait();
                    while (!stop.IsCancellationRequested)
                    {
                        try
                        {
                            manager.AddSubscription(client, "newHeads");
                            Interlocked.Increment(ref refuserAdmissions);
                            return;
                        }
                        catch (LimitExceededException)
                        {
                        }
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            barrier.SignalAndWait();
            Assert.That(manager.RemoveSubscription(holder, heldId), Is.True);
            bool lateAdmitted;
            try
            {
                manager.AddSubscription(lateClient, "newHeads");
                lateAdmitted = true;
            }
            catch (LimitExceededException)
            {
                lateAdmitted = false;
            }

            await stop.CancelAsync();
            await Task.WhenAll(tasks);

            Assert.That(Volatile.Read(ref refuserAdmissions) + (lateAdmitted ? 1 : 0), Is.EqualTo(1));
        }

        [TestCase(0, TestName = "Removing_an_open_client_during_its_first_add_disposes_the_subscription")]
        [TestCase(1, TestName = "Removing_an_open_client_during_a_later_add_disposes_the_subscription")]
        public void Removing_an_open_client_during_an_add_disposes_the_subscription_and_frees_its_slot(int earlierSubscriptions)
        {
            const int nodeLimit = 2;
            SubscriptionManager? manager = null;
            bool removeClientOnCreate = false;
            TrackingSubscription? created = null;
            ISubscriptionFactory factory = Substitute.For<ISubscriptionFactory>();
            factory
                .CreateSubscription(Arg.Any<IJsonRpcDuplexClient>(), Arg.Any<string>(), Arg.Any<string?>())
                .Returns(ci =>
                {
                    IJsonRpcDuplexClient client = (IJsonRpcDuplexClient)ci[0];
                    if (removeClientOnCreate) manager!.RemoveClientSubscriptions(client);
                    return created = new TrackingSubscription(client);
                });
            manager = new SubscriptionManager(factory, new JsonRpcConfig { MaxSubscriptions = nodeLimit, MaxSubscriptionsPerConnection = 0 }, LimboLogs.Instance);
            IJsonRpcDuplexClient removedClient = Substitute.For<IJsonRpcDuplexClient>();
            removedClient.Id.Returns("removed-client");
            IJsonRpcDuplexClient otherClient = Substitute.For<IJsonRpcDuplexClient>();
            otherClient.Id.Returns("other-client");

            for (int i = 0; i < earlierSubscriptions; i++) manager.AddSubscription(removedClient, "test");

            removeClientOnCreate = true;
            string subscriptionId = manager.AddSubscription(removedClient, "test");
            removeClientOnCreate = false;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(created!.Disposed, Is.True);
                Assert.That(manager.RemoveSubscription(removedClient, subscriptionId), Is.False);
                for (int i = 0; i < nodeLimit; i++) Assert.DoesNotThrow(() => manager.AddSubscription(otherClient, "test"));
                Assert.That(() => manager.AddSubscription(otherClient, "test"),
                    Throws.TypeOf<LimitExceededException>().With.Message.EqualTo($"Too many subscriptions. The node limit is {nodeLimit}."));
            }
        }

        [Test]
        public void RemoveClientSubscriptions_unhooks_the_closed_handler()
        {
            SubscriptionManager manager = new(NoopSubscriptionFactory(), new JsonRpcConfig(), LimboLogs.Instance);
            ClosedHandlerCountingClient client = new();

            manager.AddSubscription(client, "test");
            manager.RemoveClientSubscriptions(client);
            Assert.That(client.ClosedHandlers, Is.Zero);

            manager.AddSubscription(client, "test");
            Assert.That(client.ClosedHandlers, Is.EqualTo(1));
        }

        [Test]
        public void RemoveClientSubscriptions_during_the_first_closed_hook_leaves_no_stale_handler([Values] bool resubscribeDuringHook)
        {
            SubscriptionManager manager = new(NoopSubscriptionFactory(), new JsonRpcConfig(), LimboLogs.Instance);
            using ManualResetEventSlim releaseFirstHook = new();
            using ClosedHandlerCountingClient client = new() { FirstHookGate = releaseFirstHook };

            // The time limits only turn a hang into a failure.
            TimeSpan deadline = TimeSpan.FromMinutes(1);
            Task subscribe = Task.Run(() => manager.AddSubscription(client, "test"));
            Thread remover = new(() => manager.RemoveClientSubscriptions(client)) { IsBackground = true };
            try
            {
                if (!client.FirstHookReached.Wait(deadline)) Assert.Fail("The subscriber did not reach the Closed hook.");

                int idReads = client.IdReads;
                remover.Start();
                if (!SpinWait.SpinUntil(() => client.IdReads > idReads, deadline)) Assert.Fail("The removal did not read the client id.");
                // After its only Id read the removal takes the entry without waiting, so its first wait is on the entry's
                // lock; without that lock it runs to the end.
                if (!SpinWait.SpinUntil(() => (remover.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0, deadline))
                    Assert.Fail("The removal did not wait or stop.");

                if (resubscribeDuringHook) manager.AddSubscription(client, "test");
            }
            finally
            {
                releaseFirstHook.Set();
                Task.WaitAny([subscribe], deadline);
                if (remover.IsAlive) remover.Join(deadline);
            }

            if (!subscribe.Wait(TimeSpan.Zero) || remover.IsAlive) Assert.Fail("The subscriber or the removal did not finish.");
            if (!resubscribeDuringHook) manager.AddSubscription(client, "test");

            Assert.That(client.ClosedHandlers, Is.EqualTo(1));
        }

        [Test]
        public void AddSubscription_releases_both_slots_when_the_factory_throws()
        {
            ISubscriptionFactory factory = Substitute.For<ISubscriptionFactory>();
            factory
                .CreateSubscription(Arg.Any<IJsonRpcDuplexClient>(), Arg.Any<string>(), Arg.Any<string?>())
                .Returns(static _ => throw new InvalidOperationException("factory failed"), ci => new NoopSubscription((IJsonRpcDuplexClient)ci[0]));
            SubscriptionManager manager = new(factory, new JsonRpcConfig { MaxSubscriptions = 1, MaxSubscriptionsPerConnection = 1 }, LimboLogs.Instance);
            IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
            client.Id.Returns("failing-client");
            IJsonRpcDuplexClient otherClient = Substitute.For<IJsonRpcDuplexClient>();
            otherClient.Id.Returns("other-client");

            Assert.Throws<InvalidOperationException>(() => manager.AddSubscription(client, "test"));
            Assert.DoesNotThrow(() => manager.AddSubscription(client, "test"));
            Assert.That(() => manager.AddSubscription(otherClient, "test"),
                Throws.TypeOf<LimitExceededException>().With.Message.EqualTo("Too many subscriptions. The node limit is 1."));
        }

        private static IContainer BuildSubscriptionContainer(JsonRpcConfig jsonRpcConfig) => new ContainerBuilder()
            .AddModule(new TestNethermindModule(jsonRpcConfig))
            .AddSingleton(NoopSubscriptionFactory())
            .Build();

        private static ISubscriptionFactory NoopSubscriptionFactory()
        {
            ISubscriptionFactory factory = Substitute.For<ISubscriptionFactory>();
            factory
                .CreateSubscription(Arg.Any<IJsonRpcDuplexClient>(), Arg.Any<string>(), Arg.Any<string?>())
                .Returns(ci => new NoopSubscription((IJsonRpcDuplexClient)ci[0]));
            return factory;
        }

        [Test]
        [Repeat(20)]
        public async Task Concurrent_add_unsubscribe_and_client_close_do_not_corrupt_the_bag()
        {
            // NSubstitute substitutes are not used here: invoking them from many threads at once intermittently
            // throws inside their interceptors, which would fail the test without any bug in the manager.
            SubscriptionFactory factory = new();
            factory.RegisterSubscriptionType("test", static client => new NoopSubscription(client));
            SubscriptionManager manager = new(factory, new JsonRpcConfig(), LimboLogs.Instance);

            using ClosedHandlerCountingClient client = new();

            const int adders = 8;
            const int perAdder = 100;
            ConcurrentQueue<Exception> failures = new();
            using ManualResetEventSlim start = new();

            Task Run(Action body) => Task.Run(() =>
            {
                start.Wait();
                try { body(); }
                catch (Exception e) { failures.Enqueue(e); }
            });

            ConcurrentQueue<string> subscriptionIds = new();
            List<Task> tasks = [];
            for (int i = 0; i < adders; i++)
            {
                tasks.Add(Run(() =>
                {
                    for (int j = 0; j < perAdder; j++) subscriptionIds.Enqueue(manager.AddSubscription(client, "test"));
                }));
            }
            // Racing the unsubscribe path against the concurrent adds.
            for (int i = 0; i < 4; i++)
            {
                tasks.Add(Run(() =>
                {
                    for (int j = 0; j < perAdder; j++)
                    {
                        if (subscriptionIds.TryDequeue(out string? subscriptionId)) manager.RemoveSubscription(client, subscriptionId);
                    }
                }));
            }
            // Racing the enumerate-and-dispose path against the concurrent adds.
            for (int i = 0; i < 4; i++)
            {
                tasks.Add(Run(() =>
                {
                    for (int j = 0; j < perAdder; j++) manager.RemoveClientSubscriptions(client);
                }));
            }

            start.Set();
            await Task.WhenAll(tasks);

            Assert.That(failures, Is.Empty, () => string.Join(Environment.NewLine, failures));
        }

        [TestCase(false, TestName = "AddSubscription_OnAnOpenClient_KeepsTheSubscription")]
        [TestCase(true, TestName = "AddSubscription_AfterTheClientClosed_DisposesTheSubscription")]
        public void AddSubscription_ClientClosedBeforehand_DecidesWhetherTheSubscriptionIsKept(bool clientClosed)
        {
            // 1. The client is already closed (its Closed event fired before this subscription existed), or still open.
            // 2. An eth_subscribe that was still running registers its subscription; nothing raises Closed again.
            // 3. On a closed client the subscription must be disposed and unregistered at once, or it leaks.
            TrackingSubscription? subscription = null;
            ISubscriptionFactory factory = Substitute.For<ISubscriptionFactory>();
            factory
                .CreateSubscription(Arg.Any<IJsonRpcDuplexClient>(), Arg.Any<string>(), Arg.Any<string?>())
                .Returns(ci => subscription = new TrackingSubscription((IJsonRpcDuplexClient)ci[0]));
            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule())
                .AddSingleton<ISubscriptionFactory>(factory)
                .Build();
            ISubscriptionManager manager = container.Resolve<ISubscriptionManager>();

            IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
            client.Id.Returns("late-subscriber");
            client.IsClosed.Returns(clientClosed);

            string subscriptionId = manager.AddSubscription(client, "test");

            Assert.That(subscription!.Disposed, Is.EqualTo(clientClosed),
                "a subscription registered after its client closed is disposed at once; an open client's is kept");

            bool removed = manager.RemoveSubscription(client, subscriptionId);
            Assert.That(removed, Is.EqualTo(!clientClosed),
                "only an open client's subscription is still registered");
        }

        private sealed class NoopSubscription(IJsonRpcDuplexClient jsonRpcDuplexClient) : Subscription(jsonRpcDuplexClient, MaxQueuedBlocks)
        {
            public override string Type => "test";
        }

        private sealed class QueueingSubscription(IJsonRpcDuplexClient jsonRpcDuplexClient) : Subscription(jsonRpcDuplexClient, MaxQueuedEvents)
        {
            public override string Type => "test";

            public void Queue() => ScheduleAction(() => JsonRpcDuplexClient.SendJsonRpcResult(new JsonRpcResult()));

            public void Queue(TaskCompletionSource<long> sent, long argument) => ScheduleAction(static (completion, value) =>
            {
                completion.SetResult(value);
                return Task.CompletedTask;
            }, sent, argument);
        }

        private sealed class TrackingSubscription(IJsonRpcDuplexClient jsonRpcDuplexClient) : Subscription(jsonRpcDuplexClient, MaxQueuedBlocks)
        {
            public bool Disposed { get; private set; }

            public override string Type => "test";

            public override void Dispose()
            {
                Disposed = true;
                base.Dispose();
            }
        }

        private sealed class ClosedHandlerCountingClient : IJsonRpcDuplexClient
        {
            private readonly Lock _lock = new();
            private EventHandler? _closed;
            private int _hooks;

            /// <summary>When set, the first <see cref="Closed"/> add waits for it before it adds the handler.</summary>
            public ManualResetEventSlim? FirstHookGate { get; init; }

            public ManualResetEventSlim FirstHookReached { get; } = new();

            public int ClosedHandlers
            {
                get { lock (_lock) return _closed?.GetInvocationList().Length ?? 0; }
            }

            private int _idReads;

            public int IdReads => Volatile.Read(ref _idReads);

            public string Id
            {
                get
                {
                    Interlocked.Increment(ref _idReads);
                    return "counting-client";
                }
            }

            public event EventHandler Closed
            {
                add
                {
                    if (Interlocked.Increment(ref _hooks) == 1 && FirstHookGate is not null)
                    {
                        FirstHookReached.Set();
                        FirstHookGate.Wait();
                    }

                    lock (_lock) _closed += value;
                }
                remove { lock (_lock) _closed -= value; }
            }

            public Task<int> SendJsonRpcResult(JsonRpcResult result, CancellationToken cancellationToken = default) => Task.FromResult(0);

            public void Dispose() => FirstHookReached.Dispose();
        }
    }
}
