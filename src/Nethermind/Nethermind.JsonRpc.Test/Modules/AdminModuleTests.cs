// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Test.IO;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Admin;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery;
using Nethermind.Network.Enr;
using Nethermind.Network.StaticNodes;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Stats.Model;
using Nethermind.TxPool;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.EventArg;
using Nethermind.State;

using Nethermind.Core.Timers;
using Nethermind.Stats;

namespace Nethermind.JsonRpc.Test.Modules;

[Parallelizable(ParallelScope.Self)]
[TestFixture]
public class AdminModuleTests
{
    private static PeerAddressPolicy CreateDevnetPolicy()
        => new(new FixedIpResolver(new NetworkConfig { ExternalIp = "127.0.0.1" }),
            new LocalAddressSource(LimboLogs.Instance));

    private const string _enodeString = "enode://e1b7e0dc09aae610c9dec8a0bee62bab9946cc27ebdd2f9e3571ed6d444628f99e91e43f4a14d42d498217608bb3e1d1bc8ec2aa27d7f7e423413b851bae02bc@127.0.0.1:30303";
    private const string _exampleDataDir = "/example/dbdir";

    private IAdminRpcModule _adminRpcModule = null!;
    private EthereumJsonSerializer _serializer = null!;
    private NetworkConfig _networkConfig = null!;
    private ILogManager _logManager = null!;
    private ITxPool _txPool = null!;
    private IReceiptStorage _receiptStorage = null!;
    private IReceiptMonitor _receiptCanonicalityMonitor = null!;
    private IJsonRpcDuplexClient _jsonRpcDuplexClient = null!;
    private IBlockTree _blockTree = null!;
    private IStateReader _stateReader = null!;
    private ISubscriptionManager _subscriptionManager = null!;
    private IPeerPool _peerPool = null!;
    private IRlpxHost _rlpxPeer = null!;
    private ISession _existingSession1 = null!;
    private ISession _existingSession2 = null!;

    [SetUp]
    public void Setup()
    {
        _logManager = Substitute.For<ILogManager>();
        _txPool = Substitute.For<ITxPool>();
        _receiptStorage = Substitute.For<IReceiptStorage>();
        _jsonRpcDuplexClient = Substitute.For<IJsonRpcDuplexClient>();
        _blockTree = Build.A.BlockTree().OfChainLength(5).TestObject;
        _receiptCanonicalityMonitor = new ReceiptCanonicalityMonitor(_receiptStorage, _blockTree, _logManager, MainnetSpecProvider.Instance);
        _stateReader = Substitute.For<IStateReader>();
        // Distinct ports, so a result that swaps them shows.
        _networkConfig = new NetworkConfig { DiscoveryPort = 30301 };

        IPeerPool peerPool = Substitute.For<IPeerPool>();
        peerPool.TryReserveStats(Arg.Any<Node>(), out Arg.Any<IDisposable?>()).Returns(true);
        ConcurrentDictionary<PublicKeyAsKey, Peer> dict = new();
        Peer testPeer = new(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303, true));
        ISession validatedSession = Substitute.For<ISession>();
        validatedSession.IsNetworkIdMatched.Returns(true);
        testPeer.OutSession = validatedSession;
        dict.TryAdd(TestItem.PublicKeyA, testPeer);
        peerPool.ActivePeers.Returns(dict);
        _peerPool = peerPool;

        _existingSession1 = Substitute.For<ISession>();
        _existingSession2 = Substitute.For<ISession>();
        List<ISession> existingSessionsList = [_existingSession1, _existingSession2];
        _rlpxPeer = Substitute.For<IRlpxHost>();
        _rlpxPeer.SessionMonitor.Sessions.Returns(existingSessionsList);

        SubscriptionFactory subscriptionFactory = new();
        subscriptionFactory.RegisterPeerEventsSubscription(_logManager, _peerPool, _rlpxPeer);
        _subscriptionManager = new SubscriptionManager(subscriptionFactory, new JsonRpcConfig(), _logManager);

        _adminRpcModule = new AdminRpcModule(
            _blockTree,
            _networkConfig,
            peerPool,
            Substitute.For<IStaticNodesManager>(),
            _stateReader,
            new Enode(_enodeString),
            _exampleDataDir,
            new ChainSpec { Parameters = new ChainParameters() }.Parameters,
            Substitute.For<ITrustedNodesManager>(),
            _subscriptionManager,
            new JsonRpcConfig(),
            Substitute.For<IBlockProcessingPauseControl>(),
            NullNodeRecordProvider.Instance);
        _adminRpcModule.Context = new JsonRpcContext(RpcEndpoint.Ws, _jsonRpcDuplexClient);

        _serializer = new EthereumJsonSerializer();
    }

    [TearDown]
    public void TearDown()
    {
        _jsonRpcDuplexClient?.Dispose();
        _receiptCanonicalityMonitor?.Dispose();
        _existingSession1?.Dispose();
        _existingSession2?.Dispose();
    }

    [Test]
    public async Task AdminPeers_WithSingleStaticPeer_ReturnsOnePeerInfo()
    {
        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_peers");

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!;
        List<PeerInfo> peerInfoList = ((JsonElement)response.Result!).Deserialize<List<PeerInfo>>(EthereumJsonSerializer.JsonOptions)!;
        Assert.That(peerInfoList.Count, Is.EqualTo(1), "the setup wires exactly one validated active peer");

        PeerInfo peerInfo = peerInfoList[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peerInfo.Network.RemoteAddress, Is.Not.Null.And.Not.Empty, "the validated session must report a remote address");
            Assert.That(peerInfo.Network.Inbound, Is.False, "the test peer is configured with an outbound session");
            Assert.That(peerInfo.Network.Static, Is.True, "the test peer is constructed with isStatic=true");
            Assert.That(peerInfo.Id, Is.Not.Null, "every peer carries a public-key identifier");
        }
    }

    [Test]
    public async Task AdminNodeInfo_OnDefaultModule_ReturnsExpectedNodeAndProtocolFields()
    {
        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_nodeInfo");

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!;
        NodeInfo nodeInfo = ((JsonElement)response.Result!).Deserialize<NodeInfo>(EthereumJsonSerializer.JsonOptions)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodeInfo.Enode, Is.EqualTo(_enodeString), "admin_nodeInfo echoes the configured local enode URL");
            Assert.That(nodeInfo.Id, Is.EqualTo("ae3623ef35c06ab49e9ae4b9f5a2b0f1983c28f85de1ccc98e2174333fdbdf1f"), "node id is the keccak hash of the configured public key");
            Assert.That(nodeInfo.Ip, Is.EqualTo("127.0.0.1"), "the configured enode advertises 127.0.0.1");
            Assert.That(nodeInfo.Name, Is.EqualTo(ProductInfo.ClientId), "the node identifies itself with the runtime client id");
            Assert.That(nodeInfo.ListenAddress, Is.EqualTo("127.0.0.1:30303"), "listenAddress is host:port from the configured enode");
            Assert.That(nodeInfo.Ports.Discovery, Is.EqualTo(_networkConfig.DiscoveryPort), "discovery port comes from network config");
            Assert.That(nodeInfo.Ports.Listener, Is.EqualTo(_networkConfig.P2PPort), "listener port comes from network config");

            Assert.That(nodeInfo.Protocols, Has.Count.EqualTo(1), "only the eth protocol is registered in this test setup");
            Assert.That(nodeInfo.Protocols["eth"].Difficulty, Is.EqualTo(_blockTree.GetTotalDifficulty(_blockTree.Head!.Header)), "difficulty mirrors the head total difficulty");
            Assert.That(nodeInfo.Protocols["eth"].HeadHash, Is.EqualTo(_blockTree.HeadHash), "head hash mirrors the block tree head");
            Assert.That(nodeInfo.Protocols["eth"].GenesisHash, Is.EqualTo(_blockTree.GenesisHash), "genesis hash mirrors the block tree genesis");
            Assert.That(nodeInfo.Protocols["eth"].NetworkId, Is.EqualTo(_blockTree.NetworkId), "network id mirrors the block tree network id");
            Assert.That(nodeInfo.Protocols["eth"].ChainId, Is.EqualTo(_blockTree.ChainId), "chain id mirrors the block tree chain id");
        }
    }

    [TestCase("127.0.0.1", "127.0.0.1:30303")]
    [TestCase("[::1]", "[::1]:30303")]
    public async Task AdminNodeInfo_SerializesGethKeyNames(string enodeHost, string expectedListenAddr)
    {
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith(enode: _enodeString.Replace("127.0.0.1", enodeHost));

        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_nodeInfo");

        using JsonDocument document = JsonDocument.Parse(serialized);
        JsonElement result = document.RootElement.GetProperty("result");
        JsonElement eth = result.GetProperty("protocols").GetProperty("eth");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TryGetProperty("listenAddr", out JsonElement listenAddr) ? listenAddr.GetString() : null, Is.EqualTo(expectedListenAddr));
            Assert.That(eth.TryGetProperty("genesis", out JsonElement genesis) ? genesis.GetString() : null, Is.EqualTo(_blockTree.GenesisHash!.ToString()));
            Assert.That(eth.TryGetProperty("head", out JsonElement head) ? head.GetString() : null, Is.EqualTo(_blockTree.HeadHash!.ToString()));
            Assert.That(eth.TryGetProperty("network", out JsonElement network) ? network.GetString() : null, Is.EqualTo("0x" + _blockTree.NetworkId.ToString("x")));
        }
    }

    [Test]
    public async Task AdminDataDir_OnDefaultModule_ReturnsConfiguredPath()
    {
        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_dataDir");

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!;
        Assert.That(response.Result!.ToString(), Is.EqualTo(_exampleDataDir), "admin_dataDir reflects the path passed at module construction");
    }

    [TestCase("admin-datadir-test/node", TestName = "AdminDataDir_ResolvedThroughDiWiring_WhenDataDirRelative_ReturnsDataDirUnderExecutingDirectory")]
    [TestCase("/admin-datadir-test/node", TestName = "AdminDataDir_ResolvedThroughDiWiring_WhenDataDirRooted_ReturnsDataDir")]
    [TestCase(null, TestName = "AdminDataDir_ResolvedThroughDiWiring_WhenDataDirNull_ReturnsExecutingDirectory")]
    [TestCase("", TestName = "AdminDataDir_ResolvedThroughDiWiring_WhenDataDirEmpty_ReturnsExecutingDirectory")]
    [NonParallelizable]
    public async Task AdminDataDir_ResolvedThroughDiWiring_ReturnsAbsoluteDataDir(string? dataDir)
    {
        const string baseDbPath = "nethermind_db/mainnet";
        string originalDirectory = Directory.GetCurrentDirectory();

        string expected;
        string? result;
        // The working directory is process-wide, so concurrently running fixtures can hold a handle to it on Windows;
        // use one that is never deleted, unlike a per-test temporary directory.
        Directory.SetCurrentDirectory(Path.GetTempPath());
        try
        {
            expected = Path.GetFullPath(Path.Combine(PathUtils.ExecutingDirectory, dataDir ?? string.Empty));
            result = await ResolveAdminDataDir(new InitConfig { BaseDbPath = baseDbPath, DataDir = dataDir });
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Not.EqualTo(baseDbPath), "the DB subdirectory is not the data directory");
            Assert.That(result, Is.EqualTo(expected), "the node stores its data relative to the executable directory, not the working directory");
        }
    }

    private async Task<string?> ResolveAdminDataDir(InitConfig initConfig)
    {
        await using IContainer container = new ContainerBuilder()
            .AddModule(new PseudoNethermindModule(new ChainSpec(), new ConfigProvider(initConfig), LimboLogs.Instance))
            .AddModule(new TestEnvironmentModule(TestItem.PrivateKeyA, nameof(AdminModuleTests)))
            .Build();

        IAdminRpcModule adminModule = container.Resolve<IAdminRpcModule>();
        string serialized = await RpcTest.TestSerializedRequest(adminModule, "admin_dataDir");
        return _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!.Result?.ToString();
    }

    [TestCase(false, TestName = "AdminIsStateRootAvailable_WhenStateMissing_ReturnsFalse")]
    [TestCase(true, TestName = "AdminIsStateRootAvailable_WhenStatePresent_ReturnsTrue")]
    public async Task AdminIsStateRootAvailable_ReflectsStateReaderResult(bool stateAvailable)
    {
        _stateReader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(stateAvailable);

        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_isStateRootAvailable", "latest");

        Assert.That(serialized, Does.Contain(stateAvailable ? "true" : "false"), "admin_isStateRootAvailable mirrors the state reader's HasStateForBlock answer");
    }

    [TestCase(false, false, false, TestName = "AdminAddTrustedPeer_WhenPersistentFalse_KeepsAsInMemoryTrustedPeer")]
    [TestCase(true, true, false, TestName = "AdminAddTrustedPeer_WhenPersistentTrue_AlsoWritesToTrustedNodesFile")]
    [TestCase(true, true, true, TestName = "AdminAddTrustedPeer_WhenAlreadyTrustedAndPersistent_StillRequestsFileUpdate")]
    public async Task AdminAddTrustedPeer_WithValidEnode_AddsAsTrustedPeerAndReturnsTrue(bool persistent, bool expectedUpdateFile, bool alreadyTrusted)
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        trustedNodesManager.AddAsync(Arg.Any<Enode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(!alreadyTrusted));
        IPeerPool peerPool = Substitute.For<IPeerPool>();
        peerPool.TryReserveStats(Arg.Any<Node>(), out Arg.Any<IDisposable?>()).Returns(true);
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith(peerPool: peerPool, trustedNodesManager: trustedNodesManager);

        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_addTrustedPeer", _enodeString, persistent);

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!;
        bool result = ((JsonElement)response.Result!).Deserialize<bool>(EthereumJsonSerializer.JsonOptions);
        Assert.That(result, Is.True, "addTrustedPeer is idempotent: adding a new or already-trusted peer must report success as a boolean, matching geth's Server.AddTrustedPeer semantics");
        await trustedNodesManager.Received(1).AddAsync(Arg.Any<Enode>(), expectedUpdateFile, Arg.Any<CancellationToken>());
        peerPool.Received(1).GetOrAdd(Arg.Any<NetworkNode>());
    }

    [TestCase("admin_addPeer", "not-an-enode", TestName = "AdminAddPeer_WhenEnodeSchemeInvalid_ReturnsInvalidParamsError")]
    [TestCase("admin_addPeer", "enode://badhex@127.0.0.1:30303", TestName = "AdminAddPeer_WhenEnodePublicKeyInvalid_ReturnsInvalidParamsError")]
    [TestCase("admin_removePeer", "not-an-enode", TestName = "AdminRemovePeer_WhenEnodeSchemeInvalid_ReturnsInvalidParamsError")]
    [TestCase("admin_removePeer", "enode://badhex@127.0.0.1:30303", TestName = "AdminRemovePeer_WhenEnodePublicKeyInvalid_ReturnsInvalidParamsError")]
    [TestCase("admin_addPeer", "enr:-A", TestName = "AdminAddPeer_WhenEnrIsTruncatedListPrefix_ReturnsInvalidParamsError")]
    [TestCase("admin_addPeer", "enr:wA", TestName = "AdminAddPeer_WhenEnrIsEmptyList_ReturnsInvalidParamsError")]
    [TestCase("admin_removePeer", "enr:-A", TestName = "AdminRemovePeer_WhenEnrIsTruncatedListPrefix_ReturnsInvalidParamsError")]
    [TestCase("admin_removePeer", "enr:wA", TestName = "AdminRemovePeer_WhenEnrIsEmptyList_ReturnsInvalidParamsError")]
    [TestCase("admin_addTrustedPeer", "not-an-enode", TestName = "AdminAddTrustedPeer_WhenEnodeSchemeInvalid_ReturnsInvalidParamsError")]
    [TestCase("admin_addTrustedPeer", "enode://badhex@127.0.0.1:30303", TestName = "AdminAddTrustedPeer_WhenEnodePublicKeyInvalid_ReturnsInvalidParamsError")]
    [TestCase("admin_removeTrustedPeer", "not-an-enode", TestName = "AdminRemoveTrustedPeer_WhenEnodeSchemeInvalid_ReturnsInvalidParamsError")]
    [TestCase("admin_removeTrustedPeer", "enode://badhex@127.0.0.1:30303", TestName = "AdminRemoveTrustedPeer_WhenEnodePublicKeyInvalid_ReturnsInvalidParamsError")]
    public async Task AdminPeerMethods_WithInvalidEnode_ReturnsInvalidParamsError(string method, string badEnode)
    {
        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, method, badEnode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(serialized, Does.Contain("\"code\":-32602"), "all four peer-management methods must return InvalidParams whether parsing fails at scheme or content level");
            Assert.That(serialized, Does.Contain("invalid enode"), "the error message must identify the failing parameter");
        }
    }

    [Test]
    public async Task AdminPeerMethods_WithInvalidEnr_ReturnsInvalidParamsError(
        [Values("admin_addPeer", "admin_removePeer")] string method,
        [Values("enr:!", "enr:wA", "endpointless")] string record)
    {
        if (record == "endpointless")
        {
            NodeRecord nodeRecord = new();
            nodeRecord.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
            new NodeRecordSigner(new Nethermind.Crypto.Ecdsa(), TestItem.PrivateKeyA).Sign(nodeRecord);
            record = nodeRecord.ToString();
        }

        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, method, record);

        Assert.That(serialized, Does.Contain("\"code\":-32602"));
    }

    [Test]
    public async Task AdminPeer_enr_requires_tcp_for_add_but_preserves_removal(
        [Values] bool ipv6, [Values] bool hasTcp, [Values] bool remove)
    {
        using TempPath file = TempPath.GetTempFile();
        StaticNodesManager manager = new(file.Path, LimboLogs.Instance);
        NodeRecord record = new();
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        if (ipv6)
        {
            record.SetEntry(new Ip6Entry(IPAddress.Parse("2001:4860::1")));
            record.SetEntry(new Udp6Entry(30304));
            if (hasTcp) record.SetEntry(new Tcp6Entry(30303));
        }
        else
        {
            record.SetEntry(new IpEntry(IPAddress.Parse("8.8.8.1")));
            record.SetEntry(new UdpEntry(30304));
            if (hasTcp) record.SetEntry(new TcpEntry(30303));
        }
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyA).Sign(record);
        IAdminRpcModule module = BuildAdminRpcModuleWith(staticNodesManager: manager);

        string response = await RpcTest.TestSerializedRequest(module, remove ? "admin_removePeer" : "admin_addPeer", record.ToString());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, remove || hasTcp ? Does.Contain("\"result\":true") : Does.Contain("\"code\":-32602"));
            Assert.That(manager.Nodes.Select(node => node.NodeId), !remove && hasTcp
                ? Is.EqualTo(new[] { TestItem.PublicKeyA })
                : Is.Empty);
        }
    }

    [TestCase(false, false, TestName = "AdminRemoveTrustedPeer_WhenPersistentFalse_DropsInMemoryTrustedEntry")]
    [TestCase(true, true, TestName = "AdminRemoveTrustedPeer_WhenPersistentTrue_AlsoRemovesFromTrustedNodesFile")]
    public async Task AdminRemoveTrustedPeer_WithValidEnode_RemovesFromTrustedAndReturnsTrue(bool persistent, bool expectedUpdateFile)
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        trustedNodesManager.RemoveAsync(Arg.Any<Enode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith(trustedNodesManager: trustedNodesManager);

        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_removeTrustedPeer", _enodeString, persistent);

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!;
        bool result = ((JsonElement)response.Result!).Deserialize<bool>(EthereumJsonSerializer.JsonOptions);
        Assert.That(result, Is.True, "a valid enode is removed from the trusted set, reported as a boolean");
        await trustedNodesManager.Received(1).RemoveAsync(Arg.Any<Enode>(), expectedUpdateFile, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AdminRemoveTrustedPeer_WhenPeerNotTrusted_StillReturnsTrue()
    {
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        trustedNodesManager.RemoveAsync(Arg.Any<Enode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(false));
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith(trustedNodesManager: trustedNodesManager);

        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_removeTrustedPeer", _enodeString);

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!;
        bool result = ((JsonElement)response.Result!).Deserialize<bool>(EthereumJsonSerializer.JsonOptions);
        Assert.That(result, Is.True, "removeTrustedPeer is idempotent: untrusting an unknown peer is success, matching geth's Server.RemoveTrustedPeer semantics");
    }

    [Test]
    public async Task AdminSetSolc_WhenInvoked_DoesNotThrow() =>
        _ = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_setSolc");

    [TestCase(false, false, TestName = "AdminAddPeer_WhenPersistentFalse_KeepsAsInMemoryStaticPeer")]
    [TestCase(true, true, TestName = "AdminAddPeer_WhenPersistentTrue_AlsoWritesToStaticNodesFile")]
    public async Task AdminAddPeer_WithValidEnode_AddsAsStaticPeerAndReturnsTrue(bool persistent, bool expectedUpdateFile)
    {
        IStaticNodesManager staticNodesManager = Substitute.For<IStaticNodesManager>();
        staticNodesManager.AddAsync(Arg.Any<NetworkNode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith(staticNodesManager: staticNodesManager);

        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_addPeer", _enodeString, persistent);

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!;
        bool result = ((JsonElement)response.Result!).Deserialize<bool>(EthereumJsonSerializer.JsonOptions);
        Assert.That(result, Is.True, "a valid enode is added to the static peer set and the call must report success as a boolean");
        await staticNodesManager.Received(1).AddAsync(Arg.Is<NetworkNode>(n => n.Enode!.Info == _enodeString), expectedUpdateFile, Arg.Any<CancellationToken>());
    }

    [TestCase(false, false, TestName = "AdminRemovePeer_WhenPersistentFalse_DropsInMemoryStaticEntry")]
    [TestCase(true, true, TestName = "AdminRemovePeer_WhenPersistentTrue_AlsoRemovesFromStaticNodesFile")]
    public async Task AdminRemovePeer_WithValidEnode_RemovesFromStaticAndPoolAndReturnsTrue(bool persistent, bool expectedUpdateFile)
    {
        IStaticNodesManager staticNodesManager = Substitute.For<IStaticNodesManager>();
        staticNodesManager.RemoveAsync(Arg.Any<NetworkNode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        IPeerPool peerPool = Substitute.For<IPeerPool>();
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith(staticNodesManager: staticNodesManager, peerPool: peerPool);

        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_removePeer", _enodeString, persistent);

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!;
        bool result = ((JsonElement)response.Result!).Deserialize<bool>(EthereumJsonSerializer.JsonOptions);
        Assert.That(result, Is.True, "a valid enode is removed from the static peer set and active session, reported as a boolean");
        await staticNodesManager.Received(1).RemoveAsync(Arg.Is<NetworkNode>(n => n.Enode!.Info == _enodeString), expectedUpdateFile, Arg.Any<CancellationToken>());
        peerPool.Received(1).TryRemove(Arg.Any<PublicKey>(), out Arg.Any<Peer?>());
    }

    [Test]
    public async Task AdminRemovePeer_WhenPeerNotFound_StillReturnsTrue()
    {
        IStaticNodesManager staticNodesManager = Substitute.For<IStaticNodesManager>();
        staticNodesManager.RemoveAsync(Arg.Any<NetworkNode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(false));
        IPeerPool peerPool = Substitute.For<IPeerPool>();
        peerPool.TryRemove(Arg.Any<PublicKey>(), out Arg.Any<Peer?>()).Returns(false);
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith(staticNodesManager: staticNodesManager, peerPool: peerPool);

        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_removePeer", _enodeString);

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)!;
        bool result = ((JsonElement)response.Result!).Deserialize<bool>(EthereumJsonSerializer.JsonOptions);
        Assert.That(result, Is.True, "removePeer is idempotent: removing an unknown peer is success, matching geth's Server.RemovePeer semantics");
    }

    [Test]
    public async Task AdminPeerMethods_ReturnTimeoutSourceToPool(
        [Values("admin_addPeer", "admin_removePeer", "admin_addTrustedPeer", "admin_removeTrustedPeer")] string method)
    {
        TaskCompletionSource<bool> write = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IStaticNodesManager staticNodesManager = Substitute.For<IStaticNodesManager>();
        staticNodesManager.AddAsync(Arg.Any<NetworkNode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(write.Task);
        staticNodesManager.RemoveAsync(Arg.Any<NetworkNode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(write.Task);
        ITrustedNodesManager trustedNodesManager = Substitute.For<ITrustedNodesManager>();
        trustedNodesManager.AddAsync(Arg.Any<Enode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(write.Task);
        trustedNodesManager.RemoveAsync(Arg.Any<Enode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(write.Task);
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith(staticNodesManager, trustedNodesManager);

        TimeoutTestHelper.TrackingCancellationTokenSource timeout = TimeoutTestHelper.RentTrackingTimeoutSourceForNextRequest();
        try
        {
            Task<ResultWrapper<bool>> call = method switch
            {
                "admin_addPeer" => adminRpcModule.admin_addPeer(_enodeString),
                "admin_removePeer" => adminRpcModule.admin_removePeer(_enodeString),
                "admin_addTrustedPeer" => adminRpcModule.admin_addTrustedPeer(_enodeString),
                _ => adminRpcModule.admin_removeTrustedPeer(_enodeString),
            };

            Assert.That(TimeoutTestHelper.WasReturned(timeout), Is.False, "the pending write still holds the token");
            write.SetResult(true);
            await call;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(timeout.DisposeCount, Is.Zero);
                Assert.That(TimeoutTestHelper.WasReturned(timeout), Is.True);
            }
        }
        finally
        {
            TimeoutTestHelper.DisposeIfNotAlreadyObserved(timeout);
        }
    }

    [Test]
    public async Task AdminUnsubscribe_AfterSubscribe_ReturnsTrue()
    {
        string serializedSub = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_subscribe", "peerEvents");
        string subscriptionId = serializedSub.Substring(serializedSub.Length - 44, 34);
        string expectedSub = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", subscriptionId, "\",\"id\":67}");
        Assert.That(expectedSub, Is.EqualTo(serializedSub), "admin_subscribe returns the subscription id in the result envelope");

        string serializedUnsub = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_unsubscribe", subscriptionId);
        string expectedUnsub = "{\"jsonrpc\":\"2.0\",\"result\":true,\"id\":67}";
        Assert.That(expectedUnsub, Is.EqualTo(serializedUnsub), "admin_unsubscribe reports success as boolean true");
    }

    [Test]
    public async Task AdminSubscribe_WithoutName_ReturnsInvalidParams()
    {
        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_subscribe");

        string expectedResult = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"missing value for required argument 0\"},\"id\":67}";
        Assert.That(expectedResult, Is.EqualTo(serialized), "missing required argument is a JSON-RPC InvalidParams error");
    }

    [Test]
    public async Task AdminSubscribe_WithUnknownName_ReturnsMethodNotFound()
    {
        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_subscribe", "bogusType");

        string expectedResult = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32601,\"message\":\"no \\\"bogusType\\\" subscription in admin namespace\"},\"id\":67}";
        Assert.That(serialized, Is.EqualTo(expectedResult));
    }

    [Test]
    public async Task AdminSubscribe_WithArgumentException_ReturnsInvalidParamsWithReason()
    {
        _subscriptionManager = Substitute.For<ISubscriptionManager>();
        _subscriptionManager.AddSubscription(Arg.Any<IJsonRpcDuplexClient>(), Arg.Any<string>(), Arg.Any<string?>())
            .Throws(new ArgumentException("bad subscription argument"));
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith();
        adminRpcModule.Context = new JsonRpcContext(RpcEndpoint.Ws, _jsonRpcDuplexClient);

        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_subscribe", "peerEvents");

        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":-32602,"message":"bad subscription argument"},"id":67}"""));
    }

    [Test]
    public void AdminSubscribe_AboveTheConnectionLimit_ReturnsLimitExceeded()
    {
        SubscriptionFactory subscriptionFactory = new();
        subscriptionFactory.RegisterPeerEventsSubscription(_logManager, _peerPool, _rlpxPeer);
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new JsonRpcConfig { MaxSubscriptionsPerConnection = 1 }))
            .AddSingleton<ISubscriptionFactory>(subscriptionFactory)
            .Build();
        using ILifetimeScope scope = container.BeginLifetimeScope();
        _subscriptionManager = scope.Resolve<ISubscriptionManager>();
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith();
        adminRpcModule.Context = new JsonRpcContext(RpcEndpoint.Ws, _jsonRpcDuplexClient);

        ResultWrapper<string> first = adminRpcModule.admin_subscribe("peerEvents");
        ResultWrapper<string> refused = adminRpcModule.admin_subscribe("peerEvents");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(refused.ErrorCode, Is.EqualTo(ErrorCodes.LimitExceeded));
            Assert.That(refused.Result.Error, Is.EqualTo("Too many subscriptions. The connection limit is 1."));
            Assert.That(refused.IsTemporary, Is.True);
        }
    }

    [Test]
    public async Task AdminSubscribe_WithTooLongStringArgs_ReturnsInvalidParams()
    {
        string args = new('a', 1_000_001);
        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_subscribe", "peerEvents", args);

        string expectedResult = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"subscription args string length 1000001 exceeds maximum allowed length of 1000000\"},\"id\":67}";
        Assert.That(expectedResult, Is.EqualTo(serialized), "oversized string args should be rejected before subscription creation");
    }

    [Test]
    public async Task AdminUnsubscribe_AfterClientCloses_ReturnsNotFoundError()
    {
        string serializedPeerEvents = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_subscribe", "peerEvents");
        string peerEventsId = serializedPeerEvents.Substring(serializedPeerEvents.Length - 44, 34);
        string expectedPeerEvents = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", peerEventsId, "\",\"id\":67}");
        Assert.That(expectedPeerEvents, Is.EqualTo(serializedPeerEvents), "precondition: subscribe returns the new subscription id");

        _jsonRpcDuplexClient.Closed += Raise.Event();

        string serializedPeerEventsUnsub = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_unsubscribe", peerEventsId);
        string expectedPeerEventsUnsub = "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"subscription not found\"},\"id\":67}";
        Assert.That(serializedPeerEventsUnsub, Is.EqualTo(expectedPeerEventsUnsub), "after the client closes, the subscription is removed and unsubscribe reports subscription not found");
    }

    [Test]
    public async Task AdminSubscribePeerEvents_OnSubscribe_ReturnsSubscriptionId()
    {
        string serialized = await RpcTest.TestSerializedRequest(_adminRpcModule, "admin_subscribe", "peerEvents");

        string expectedResult = string.Concat("{\"jsonrpc\":\"2.0\",\"result\":\"", serialized.Substring(serialized.Length - 44, 34), "\",\"id\":67}");
        Assert.That(expectedResult, Is.EqualTo(serialized), "the result envelope wraps the subscription id under the \"result\" key");
    }

    [TestCase(true, "add", TestName = "PeerEvents_OnPeerAdded_NotifiesAddType")]
    [TestCase(false, "drop", TestName = "PeerEvents_OnPeerRemoved_NotifiesDropType")]
    public void PeerEventsSubscription_OnPeerLifecycleEvent_NotifiesExpectedType(bool isAdd, string expectedType)
    {
        Node node = new(TestItem.PublicKeyA, "192.168.1.18", 8000, false);
        PeerEventArgs peerEventArgs = new(new Peer(node));

        JsonRpcResult jsonRpcResult = RaisePeerEventAndCapture(
            isAdd
                ? () => _peerPool.PeerAdded += Raise.EventWith(new object(), peerEventArgs)
                : () => _peerPool.PeerRemoved += Raise.EventWith(new object(), peerEventArgs),
            out string subscriptionId);

        Assert.That(jsonRpcResult.Response, Is.Not.Null, "the subscription must produce a JSON-RPC response when the event fires");
        string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
        string expectedResult = BuildExpectedPeerLifecycleNotification(subscriptionId, expectedType, TestItem.PublicKeyA.Hash.ToString(false));
        Assert.That(expectedResult, Is.EqualTo(serialized), $"a peer-{expectedType} event must serialize with type '{expectedType}'");
    }

    [TestCase(true, "msgrecv", TestName = "PeerEvents_OnMsgReceived_NotifiesMsgrecvType")]
    [TestCase(false, "msgsend", TestName = "PeerEvents_OnMsgDelivered_NotifiesMsgsendType")]
    public void PeerEventsSubscription_OnMessageEvent_NotifiesExpectedType(bool isReceived, string expectedType)
    {
        Node node = new(TestItem.PublicKeyA, "192.168.1.18", 8000, false);
        PeerEventArgs peerEventArgs = new(node, "BitTorrent", 1, 2);
        ISession session = _existingSession1;

        JsonRpcResult jsonRpcResult = RaisePeerEventAndCapture(
            isReceived
                ? () => session.MsgReceived += Raise.EventWith(new object(), peerEventArgs)
                : () => session.MsgDelivered += Raise.EventWith(new object(), peerEventArgs),
            out string subscriptionId,
            disposeSubscription: true);

        Assert.That(jsonRpcResult.Response, Is.Not.Null, "the subscription must produce a JSON-RPC response when the event fires");
        string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
        string expectedResult = BuildExpectedMessageNotification(subscriptionId, expectedType, TestItem.PublicKeyA.Hash.ToString(false));
        Assert.That(expectedResult, Is.EqualTo(serialized), $"a {expectedType} event must serialize with type '{expectedType}'");
    }

    // An inbound session raises its message events with its node only once something has read it.
    [TestCase(true, TestName = "PeerEvents_OnMsgReceivedWithoutNode_SendsNothing")]
    [TestCase(false, TestName = "PeerEvents_OnMsgDeliveredWithoutNode_SendsNothing")]
    public void PeerEventsSubscription_OnMessageEventWithoutNode_DoesNotThrowAndSendsNothing(bool isReceived)
    {
        PeerEventArgs peerEventArgs = new(null!, "BitTorrent", 1, 2);
        ISession session = _existingSession1;
        Action raise = isReceived
            ? () => session.MsgReceived += Raise.EventWith(new object(), peerEventArgs)
            : () => session.MsgDelivered += Raise.EventWith(new object(), peerEventArgs);

        RaisePeerEventAndCapture(() => Assert.That(() => raise(), Throws.Nothing, "the handler runs on the p2p path"), out _,
            disposeSubscription: true, shouldReceive: false);
    }

    [TestCase(true, "msgrecv", TestName = "PeerEvents_OnMsgReceivedAcrossExistingSessions_NotifiesEach")]
    [TestCase(false, "msgsend", TestName = "PeerEvents_OnMsgDeliveredAcrossExistingSessions_NotifiesEach")]
    public void PeerEventsSubscription_OnMessageEventAcrossMultipleSessions_NotifiesEach(bool isReceived, string expectedType)
    {
        Node node = new(TestItem.PublicKeyA, "192.168.1.18", 8000, false);
        PeerEventArgs peerEventArgs = new(node, "BitTorrent", 1, 2);
        string peerHash = TestItem.PublicKeyA.Hash.ToString(false);

        JsonRpcResult firstResult = RaisePeerEventAndCapture(
            isReceived
                ? () => _existingSession1.MsgReceived += Raise.EventWith(new object(), peerEventArgs)
                : () => _existingSession1.MsgDelivered += Raise.EventWith(new object(), peerEventArgs),
            out string firstSubscriptionId,
            disposeSubscription: true);
#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
        Assert.That(firstResult.Response, Is.Not.Null, "the subscription must notify on the first existing session");
#pragma warning restore NUnit2045
        Assert.That(
            BuildExpectedMessageNotification(firstSubscriptionId, expectedType, peerHash),
            Is.EqualTo(RpcTest.SerializeResponse(firstResult.Response)),
            $"first session emits {expectedType}");

        JsonRpcResult secondResult = RaisePeerEventAndCapture(
            isReceived
                ? () => _existingSession2.MsgReceived += Raise.EventWith(new object(), peerEventArgs)
                : () => _existingSession2.MsgDelivered += Raise.EventWith(new object(), peerEventArgs),
            out string secondSubscriptionId,
            disposeSubscription: true);
#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
        Assert.That(secondResult.Response, Is.Not.Null, "the subscription must also notify on the second existing session");
#pragma warning restore NUnit2045
        Assert.That(
            BuildExpectedMessageNotification(secondSubscriptionId, expectedType, peerHash),
            Is.EqualTo(RpcTest.SerializeResponse(secondResult.Response)),
            $"second session emits {expectedType}");
    }

    [TestCase(true, "msgrecv", TestName = "PeerEvents_OnMsgReceivedFromNewSession_NotifiesNewSessionMsg")]
    [TestCase(false, "msgsend", TestName = "PeerEvents_OnMsgDeliveredFromNewSession_NotifiesNewSessionMsg")]
    public void PeerEventsSubscription_OnMessageEventFromNewSession_NotifiesNewSessionMessage(bool isReceived, string expectedType)
    {
        ISession newSession = Substitute.For<ISession>();
        Node node = new(TestItem.PublicKeyA, "192.168.1.18", 8000, false);
        PeerEventArgs peerEventArgs = new(node, "BitTorrent", 1, 2);

        JsonRpcResult jsonRpcResult = RaisePeerEventAndCapture(
            () =>
            {
                _rlpxPeer.SessionCreated += Raise.EventWith(_rlpxPeer, new SessionEventArgs(newSession));
                if (isReceived)
                {
                    newSession.MsgReceived += Raise.EventWith(new object(), peerEventArgs);
                }
                else
                {
                    newSession.MsgDelivered += Raise.EventWith(new object(), peerEventArgs);
                }
            },
            out string subscriptionId);

        Assert.That(jsonRpcResult.Response, Is.Not.Null, "the subscription must notify on a session created after subscribe");
        string serialized = RpcTest.SerializeResponse(jsonRpcResult.Response);
        string expectedResult = BuildExpectedMessageNotification(subscriptionId, expectedType, TestItem.PublicKeyA.Hash.ToString(false));
        Assert.That(expectedResult, Is.EqualTo(serialized), $"a {expectedType} event from the new session must serialize with type '{expectedType}'");
    }

    [Test]
    public void PeerEventsSubscription_OnMsgDeliveredAfterDisconnect_DoesNotNotify()
    {
        Node node = new(TestItem.PublicKeyA, "192.168.1.18", 8000, false);
        DisconnectEventArgs disconnectEventArgs = new(new DisconnectReason(), new DisconnectType(), string.Empty);
        PeerEventArgs peerEventArgs = new(node, "BitTorrent", 1, 2);
        PeerEventsSubscription peerEventsSubscription = new(_jsonRpcDuplexClient, _logManager, _peerPool, _rlpxPeer);
        JsonRpcResult jsonRpcResult = new();
        ManualResetEvent manualResetEvent = new(false);
        peerEventsSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
        {
            jsonRpcResult = j;
            manualResetEvent.Set();
        }));

        _rlpxPeer.SessionDisconnected += Raise.Event<SessionDisconnectedEventHandler>(_rlpxPeer, _existingSession1, disconnectEventArgs);
        _existingSession1.MsgDelivered += Raise.EventWith(new object(), peerEventArgs);

        Assert.That(manualResetEvent.WaitOne(TimeSpan.FromMilliseconds(1000)), Is.False, "after disconnect the session is unhooked and must not raise further notifications");
    }

    [Test]
    public async Task PeerEventsSubscription_OnEveryEventTypeBehindAPendingSend_SendsAndTracesThemInOrder()
    {
        Node node = new(TestItem.PublicKeyA, "192.168.1.18", 8000, false);
        PeerEventArgs peerEventArgs = new(new Peer(node));
        PeerEventArgs messageEventArgs = new(node, "BitTorrent", 1, 2);
        TimeSpan timeout = TimeSpan.FromSeconds(30);
        ConcurrentQueue<string> sent = new();
        ConcurrentQueue<string> traces = new();
        int tracedWhilePending = 0;
        TaskCompletionSource firstSendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<int> firstSendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource allTraced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _jsonRpcDuplexClient.SendJsonRpcResult(Arg.Any<JsonRpcResult>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            sent.Enqueue(RpcTest.SerializeResponse(call.Arg<JsonRpcResult>().Response));
            if (sent.Count > 1) return Task.FromResult(0);
            firstSendStarted.TrySetResult();
            return firstSendGate.Task;
        });
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsTrace.Returns(true);
        PeerEventsSubscription subscription = new(_jsonRpcDuplexClient, new OneLoggerLogManager(new ILogger(logger)), _peerPool, _rlpxPeer);
        // Recorded from here on, past the constructor's own trace line.
        logger.When(l => l.Trace(Arg.Any<string>())).Do(call =>
        {
            if (!firstSendGate.Task.IsCompleted) Interlocked.Increment(ref tracedWhilePending);
            traces.Enqueue(call.Arg<string>());
            if (traces.Count == 4) allTraced.TrySetResult();
        });

        try
        {
            _peerPool.PeerAdded += Raise.EventWith(new object(), peerEventArgs);
            await firstSendStarted.Task.WaitAsync(timeout);
            _existingSession1.MsgReceived += Raise.EventWith(new object(), messageEventArgs);
            _existingSession1.MsgDelivered += Raise.EventWith(new object(), messageEventArgs);
            _peerPool.PeerRemoved += Raise.EventWith(new object(), peerEventArgs);
            int sentWhileHeld = sent.Count;
            firstSendGate.TrySetResult(0);
            await allTraced.Task.WaitAsync(timeout);

            string id = subscription.Id;
            string peerHash = TestItem.PublicKeyA.Hash.ToString(false);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sentWhileHeld, Is.EqualTo(1), "the events raised during a pending send wait in the queue behind it");
                Assert.That(tracedWhilePending, Is.Zero, "a send is traced only after it completes");
                Assert.That(sent, Is.EqualTo(new[]
                {
                    BuildExpectedPeerLifecycleNotification(id, "add", peerHash),
                    BuildExpectedMessageNotification(id, "msgrecv", peerHash),
                    BuildExpectedMessageNotification(id, "msgsend", peerHash),
                    BuildExpectedPeerLifecycleNotification(id, "drop", peerHash),
                }), "each event is sent once, in the order raised");
                Assert.That(traces, Is.EqualTo(new[]
                {
                    $"admin_subscription {id} printed new peer.",
                    $"admin_subscription {id} printed message received.",
                    $"admin_subscription {id} printed message sent.",
                    $"admin_subscription {id} printed dropped peer.",
                }), "each event type keeps its own trace text");
            }
        }
        finally
        {
            firstSendGate.TrySetResult(0);
            subscription.Dispose();
        }
    }

    [Test]
    public void AdminPeers_WithGethStaticPeerExposingSnap_ReturnsBothCapabilities()
    {
        Capability[] capabilities = [new Capability("eth", 68), new Capability("snap", 1)];
        Peer peer = CreateTestPeer("Geth/v1.15.10-stable-2bf8a789/linux-amd64/go1.24.2", capabilities, isStatic: true);
        AdminRpcModule module = CreateMinimalAdminModule(CreatePeerPool(peer));

        ResultWrapper<PeerInfo[]> result = module.admin_peers();

        Assert.That(result.Data, Has.Length.EqualTo(1), "the peer pool was seeded with exactly one peer");
        PeerInfo peerInfo = result.Data[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peerInfo.Id, Is.EqualTo(TestItem.PublicKeyA), "the peer id is the public key passed to CreateTestPeer");
            Assert.That(peerInfo.Name, Is.EqualTo("Geth/v1.15.10-stable-2bf8a789/linux-amd64/go1.24.2"), "the peer's client id is reported under name");
            Assert.That(peerInfo.Network.Static, Is.True, "isStatic was set to true on the test peer");
            Assert.That(peerInfo.Network.Inbound, Is.False, "the test peer was set up with an outbound session");
            Assert.That(peerInfo.Caps, Is.EqualTo(capabilities), "all advertised capabilities must surface in admin_peers");
        }
    }

    [Test]
    public void AdminPeers_WhenPeerHasNoCapabilities_ReturnsEmptyCaps()
    {
        Peer peer = CreateTestPeer("TestClient", []);
        AdminRpcModule module = CreateMinimalAdminModule(CreatePeerPool(peer));

        ResultWrapper<PeerInfo[]> result = module.admin_peers();

        Assert.That(result.Data[0].Caps, Is.Empty, "a peer with no capabilities must report an empty caps array");
    }

    [Test]
    public void AdminPeers_WithMultipleEthVersionsAndSnap_ReturnsAllProtocols()
    {
        Capability[] capabilities = [new Capability("eth", 67), new Capability("eth", 68), new Capability("snap", 1)];
        Peer peer = CreateTestPeer("erigon/v3.0.12-39c6a6ff/linux-amd64/go1.23.10", capabilities);
        AdminRpcModule module = CreateMinimalAdminModule(CreatePeerPool(peer));

        ResultWrapper<PeerInfo[]> result = module.admin_peers();

        PeerInfo peerInfo = result.Data[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peerInfo.Caps, Is.EqualTo(capabilities), "all advertised eth versions plus snap must be reported");
            Assert.That(peerInfo.Protocols.Keys, Is.SupersetOf(new[] { "eth", "snap" }), "both eth and snap protocols are present in the capabilities");
        }
    }

    [Test]
    public void AdminPeers_OnInboundPeer_MarksNetworkInboundTrue()
    {
        Peer peer = CreateTestPeer("TestClient", [], isInbound: true);
        AdminRpcModule module = CreateMinimalAdminModule(CreatePeerPool(peer));

        ResultWrapper<PeerInfo[]> result = module.admin_peers();

        PeerInfo peerInfo = result.Data[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peerInfo.Network.Inbound, Is.True, "the peer was created with isInbound=true");
            Assert.That(peerInfo.Network.RemoteAddress, Is.EqualTo("192.168.1.100:45678"), "inbound sessions report the originating remote address");
        }
    }

    [Test]
    public void AdminPeers_ReportsThisNodeEndpointAsLocalAddress([Values] bool isInbound)
    {
        int remotePort = isInbound ? 45678 : 30303;
        Peer peer = new(new Node(TestItem.PublicKeyA, "94.237.54.114", 30303));
        ISession session = Substitute.For<ISession>();
        session.RemoteHost.Returns("94.237.54.114");
        session.RemotePort.Returns(remotePort);
        session.LocalPort.Returns(30304);
        session.IsNetworkIdMatched.Returns(true);
        if (isInbound)
        {
            peer.InSession = session;
        }
        else
        {
            peer.OutSession = session;
        }
        AdminRpcModule module = CreateMinimalAdminModule(CreatePeerPool(peer));

        NetworkInfo network = module.admin_peers().Data[0].Network;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(network.LocalAddress, Is.EqualTo("127.0.0.1:30304"), "local address is this node's enode IP with the session's local port");
            Assert.That(network.RemoteAddress, Is.EqualTo($"94.237.54.114:{remotePort}"));
        }
    }

    [TestCase(68, "Nethermind/v1.25.4+2bf8a789/linux-x64/dotnet8.0.8", TestName = "AdminPeers_WithEthOnlyV68Peer_DoesNotIncludeSnap")]
    [TestCase(66, "Geth/v1.10.0-stable/linux-amd64/go1.16.15", TestName = "AdminPeers_WithLegacyEthV66Peer_DoesNotIncludeSnap")]
    public void AdminPeers_WithEthOnlyPeer_DoesNotIncludeSnapProtocol(int ethVersion, string clientId)
    {
        Capability[] capabilities = [new Capability("eth", ethVersion)];
        Peer peer = CreateTestPeer(clientId, capabilities);
        AdminRpcModule module = CreateMinimalAdminModule(CreatePeerPool(peer));

        ResultWrapper<PeerInfo[]> result = module.admin_peers();

        PeerInfo peerInfo = result.Data[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peerInfo.Caps, Is.EqualTo(capabilities), "only the advertised eth capability must surface");
            Assert.That(peerInfo.Protocols, Does.ContainKey("eth"), "the eth protocol entry must be present");
            Assert.That(peerInfo.Protocols, Does.Not.ContainKey("snap"), "snap was not advertised by this peer");
        }
    }

    [Test]
    public void AdminPeers_WithoutEthHandler_UsesHighestAdvertisedEthCapabilityForProtocolInfo()
    {
        Capability[] capabilities = [new Capability("eth", 67), new Capability("eth", 68), new Capability("snap", 1)];
        Peer peer = CreateTestPeer("erigon/v3.0.12", capabilities);
        AdminRpcModule module = CreateMinimalAdminModule(CreatePeerPool(peer));

        ResultWrapper<PeerInfo[]> result = module.admin_peers();

        PeerInfo peerInfo = result.Data[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peerInfo.Protocols, Does.ContainKey("eth").And.ContainKey("snap"), "both protocols are advertised");
            Assert.That(GetProtocolVersion(peerInfo.Protocols["eth"]), Is.EqualTo(68), "fallback protocol info should use the highest advertised eth capability");
        }
    }

    [Test]
    public void AdminPeers_WithNegotiatedEthHandler_UsesNegotiatedEthVersionForProtocolInfo()
    {
        Capability[] capabilities = [new Capability("eth", 68), new Capability("eth", 72), new Capability("snap", 1)];
        Peer peer = CreateTestPeer("Nethermind/v1.38.0", capabilities, ethProtocolVersion: 72);
        AdminRpcModule module = CreateMinimalAdminModule(CreatePeerPool(peer));

        ResultWrapper<PeerInfo[]> result = module.admin_peers();

        PeerInfo peerInfo = result.Data[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peerInfo.Protocols, Does.ContainKey("eth").And.ContainKey("snap"), "both protocols are advertised");
            Assert.That(GetProtocolVersion(peerInfo.Protocols["eth"]), Is.EqualTo(72), "an active eth handler exposes the negotiated protocol version");
        }
    }

    [Test]
    public void PeerInfo_WithHashedPublicKeyJson_DeserializesSuccessfully()
    {
        const string fullKeyHex = "a49ac7010c2e0a444dfeeabadbafa4856ba4a2d732acb86d20c577b3b365f52e5a8728693008d97ae83d51194f273455acf1a30e6f3926aefaede484c07d8ec3";
        byte[] fullPublicKeyBytes = Bytes.FromHexString(fullKeyHex);
        byte[] expectedHashBytes = Keccak.Compute(fullPublicKeyBytes).Bytes.ToArray();
        string expectedHashHex = Convert.ToHexString(expectedHashBytes).ToLower();
        string json = $$"""
            {
                "id": "0x{{expectedHashHex}}",
                "name": "test-peer",
                "enode": "enode://{{fullKeyHex}}@127.0.0.1:30303",
                "caps": [],
                "network": { "localAddress": "127.0.0.1", "remoteAddress": "127.0.0.1:30303" },
                "protocols": { "eth": { "version": 0 } }
            }
            """;
        EthereumJsonSerializer serializer = new();

        PeerInfo peerInfo = serializer.Deserialize<PeerInfo>(json)!;

        Assert.That(peerInfo.Id, Is.Not.Null, "a hashed-id PeerInfo JSON must still produce a non-null id");
        Assert.That(peerInfo.Id.Bytes.Length, Is.EqualTo(64), "the public key payload retains its 64-byte length even when the JSON only carried the 32-byte hash");
        Assert.That(peerInfo.Id.Bytes.AsSpan(32, 32), Is.SequenceEqualTo(expectedHashBytes), "the hash bytes from the JSON must occupy the last 32 bytes of the public key payload");
    }

    [TestCase(true, TestName = "pause delegates to Pause")]
    [TestCase(false, TestName = "resume delegates to Resume")]
    public void Admin_blockProcessingVerb_delegatesToControlAndReportsAccepted(bool pause)
    {
        IBlockProcessingPauseControl control = Substitute.For<IBlockProcessingPauseControl>();
        IAdminRpcModule module = BuildAdminRpcModuleWith(blockProcessingPauseControl: control);
        control.IsPaused.Returns(pause);

        ResultWrapper<bool> result = pause
            ? module.admin_pauseBlockProcessing()
            : module.admin_resumeBlockProcessing();

        using (Assert.EnterMultipleScope())
        {
            if (pause)
            {
                control.Received(1).Pause();
                control.DidNotReceive().Resume();
            }
            else
            {
                control.Received(1).Resume();
                control.DidNotReceive().Pause();
            }

            Assert.That(result.Data, Is.True, "the verb returns true once the processor reached the requested state");
        }
    }

    [Test]
    public void Admin_isBlockProcessingPaused_returnsStateWithoutMutating()
    {
        IBlockProcessingPauseControl control = Substitute.For<IBlockProcessingPauseControl>();
        IAdminRpcModule module = BuildAdminRpcModuleWith(blockProcessingPauseControl: control);
        control.IsPaused.Returns(true);

        ResultWrapper<bool> result = module.admin_isBlockProcessingPaused();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data, Is.True, "the query reflects the paused state");
            control.DidNotReceive().Pause();
            control.DidNotReceive().Resume();
        }
    }

    [Test]
    public async Task AdminNodeInfo_WithNodeRecordProvider_ReturnsEnr()
    {
        const string enrString = "enr:-Iu4QExs-VuocNcT-C-bs0EP4h7MGinmnKQHu7OSoHu_wG95TjjU61ifQ_q51GGjsy-1dcvqffYeLuRtV0jfBYJZGoSAgmlkgnY0gmlwhJ_fdDyJc2VjcDI1NmsxoQIsggF1NrG3S2KqKoF2n0oSE6ye3Tod9Dr1_QCPMwXpK4N0Y3CCdl-DdWRwgnZf";
        INodeRecordProvider nodeRecordProvider = Substitute.For<INodeRecordProvider>();
        nodeRecordProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new ValueTask<NodeRecord>(NodeRecord.FromEnrString(enrString)));

        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith(nodeRecordProvider: nodeRecordProvider);
        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_nodeInfo");

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)
            ?? throw new InvalidOperationException("JSON-RPC response deserialization returned null.");
        NodeInfo nodeInfo = ((JsonElement)response.Result!).Deserialize<NodeInfo>(EthereumJsonSerializer.JsonOptions)!;

        Assert.That(nodeInfo.Enr, Is.EqualTo(enrString), "admin_nodeInfo surfaces the signed local ENR");
    }

    [Test]
    public async Task AdminNodeInfo_WithNullNodeRecordProvider_OmitsEnr()
    {
        IAdminRpcModule adminRpcModule = BuildAdminRpcModuleWith();
        string serialized = await RpcTest.TestSerializedRequest(adminRpcModule, "admin_nodeInfo");

        JsonRpcSuccessResponse response = _serializer.Deserialize<JsonRpcSuccessResponse>(serialized)
            ?? throw new InvalidOperationException("JSON-RPC response deserialization returned null.");
        NodeInfo nodeInfo = ((JsonElement)response.Result!).Deserialize<NodeInfo>(EthereumJsonSerializer.JsonOptions)!;

        Assert.That(nodeInfo.Enr, Is.Null, "the ENR is unavailable when discovery is disabled");
    }

    // Calls run concurrently and each response is serialized after its call returns, so no call may change another's result.
    [Test]
    public async Task AdminNodeInfo_EachCall_ReturnsAResultOfItsOwn()
    {
        Block firstHead = _blockTree.Head!;
        NodeInfo first = (await _adminRpcModule.admin_nodeInfo()).Data;
        string firstSerialized = _serializer.Serialize(first);
        Block next = Build.A.Block.WithParent(firstHead).TestObject;
        _blockTree.SuggestBlock(next);
        _blockTree.TryUpdateMainChain(next.Header, wereProcessed: true, forceUpdateHeadBlock: true, next);

        NodeInfo second = (await _adminRpcModule.admin_nodeInfo()).Data;

        Assert.That(second.Protocols["eth"].HeadHash, Is.EqualTo(next.Hash), "precondition: the second call sees the new head");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Protocols["eth"].HeadHash, Is.EqualTo(firstHead.Hash), "the first result keeps its head");
            Assert.That(_serializer.Serialize(first), Is.EqualTo(firstSerialized), "the first result serializes as it did");
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(second.Ports, Is.Not.SameAs(first.Ports));
            Assert.That(second.Protocols, Is.Not.SameAs(first.Protocols));
            Assert.That(second.Protocols["eth"], Is.Not.SameAs(first.Protocols["eth"]));
        }
    }

    // One read of the head gives both its hash and its total difficulty: a second read could see another head.
    [Test]
    public async Task AdminNodeInfo_PairsTheHeadHashWithItsTotalDifficulty()
    {
        Block head = Build.A.Block.WithNumber(7).WithDifficulty(5).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns(head);
        blockTree.HeadHash.Returns(TestItem.KeccakA);
        blockTree.GetTotalDifficulty(Arg.Is<BlockHeader>(h => h.Hash == head.Hash)).Returns((UInt256?)42);

        NodeInfo nodeInfo = (await BuildAdminRpcModuleWith(blockTree: blockTree).admin_nodeInfo()).Data;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodeInfo.Protocols["eth"].HeadHash, Is.EqualTo(head.Hash), "the hash of the head read");
            Assert.That(nodeInfo.Protocols["eth"].Difficulty, Is.EqualTo((UInt256)42), "that head's total difficulty");
        }
    }

    private IAdminRpcModule BuildAdminRpcModuleWith(
        IStaticNodesManager? staticNodesManager = null,
        ITrustedNodesManager? trustedNodesManager = null,
        IPeerPool? peerPool = null,
        IBlockProcessingPauseControl? blockProcessingPauseControl = null,
        INodeRecordProvider? nodeRecordProvider = null,
        string enode = _enodeString,
        IBlockTree? blockTree = null)
    {
        ChainSpec chainSpec = new() { Parameters = new ChainParameters() };
        if (peerPool is null)
        {
            peerPool = Substitute.For<IPeerPool>();
            peerPool.TryReserveStats(Arg.Any<Node>(), out Arg.Any<IDisposable?>()).Returns(true);
        }
        return new AdminRpcModule(
            blockTree ?? _blockTree,
            _networkConfig,
            peerPool,
            staticNodesManager ?? Substitute.For<IStaticNodesManager>(),
            Substitute.For<IStateReader>(),
            new Enode(enode),
            _exampleDataDir,
            chainSpec.Parameters,
            trustedNodesManager ?? Substitute.For<ITrustedNodesManager>(),
            _subscriptionManager,
            new JsonRpcConfig(),
            blockProcessingPauseControl ?? Substitute.For<IBlockProcessingPauseControl>(),
            nodeRecordProvider ?? NullNodeRecordProvider.Instance);
    }

    private JsonRpcResult RaisePeerEventAndCapture(Action raiseEvent, out string subscriptionId, bool disposeSubscription = false, bool shouldReceive = true)
    {
        PeerEventsSubscription peerEventsSubscription = new(_jsonRpcDuplexClient, _logManager, _peerPool, _rlpxPeer);
        JsonRpcResult jsonRpcResult = new();
        ManualResetEvent manualResetEvent = new(false);
        peerEventsSubscription.JsonRpcDuplexClient.SendJsonRpcResult(Arg.Do<JsonRpcResult>(j =>
        {
            jsonRpcResult = j;
            manualResetEvent.Set();
        }));

        raiseEvent();

        // Dispatch is async (background channel reader), so a tight deadline yields false timeouts under load.
        TimeSpan timeout = shouldReceive ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(1);
        Assert.That(manualResetEvent.WaitOne(timeout), Is.EqualTo(shouldReceive), "the subscription should fire within the timeout");
        subscriptionId = peerEventsSubscription.Id;
        if (disposeSubscription)
        {
            peerEventsSubscription.Dispose();
        }
        return jsonRpcResult;
    }

    private static string BuildExpectedPeerLifecycleNotification(string subscriptionId, string type, string peerHash) =>
        string.Concat(
            "{\"jsonrpc\":\"2.0\",\"method\":\"admin_subscription\",\"params\":{\"subscription\":\"",
            subscriptionId,
            "\",\"result\":{\"type\":\"",
            type,
            "\",\"peer\":\"",
            peerHash,
            "\",\"local\":\"192.168.1.18\",\"remote\":\"192.168.1.18:8000\"}}}");

    private static string BuildExpectedMessageNotification(string subscriptionId, string type, string peerHash) =>
        string.Concat(
            "{\"jsonrpc\":\"2.0\",\"method\":\"admin_subscription\",\"params\":{\"subscription\":\"",
            subscriptionId,
            "\",\"result\":{\"type\":\"",
            type,
            "\",\"peer\":\"",
            peerHash,
            "\",\"protocol\":\"BitTorrent\",\"msgPacketType\":1,\"msgSize\":2,\"local\":\"192.168.1.18\",\"remote\":\"192.168.1.18:8000\"}}}");

    private static AdminRpcModule CreateMinimalAdminModule(IPeerPool peerPool)
    {
        BlockTree blockTree = Build.A.BlockTree().OfChainLength(1).TestObject;
        NetworkConfig networkConfig = new();
        IStateReader stateReader = Substitute.For<IStateReader>();
        ISubscriptionManager subscriptionManager = Substitute.For<ISubscriptionManager>();
        return new AdminRpcModule(
            blockTree,
            networkConfig,
            peerPool,
            Substitute.For<IStaticNodesManager>(),
            stateReader,
            new Enode(_enodeString),
            "/test/data",
            new ChainParameters(),
            Substitute.For<ITrustedNodesManager>(),
            subscriptionManager,
            new JsonRpcConfig(),
            Substitute.For<IBlockProcessingPauseControl>(),
            NullNodeRecordProvider.Instance);
    }

    private static IPeerPool CreatePeerPool(Peer peer)
    {
        ConcurrentDictionary<PublicKeyAsKey, Peer> peers = new();
        peers.TryAdd(TestItem.PublicKeyA, peer);
        IPeerPool peerPool = Substitute.For<IPeerPool>();
        peerPool.ActivePeers.Returns(peers);
        return peerPool;
    }

    private static int GetProtocolVersion(object protocolInfo)
        => (int)protocolInfo.GetType().GetProperty("Version")!.GetValue(protocolInfo)!;

    private static Peer CreateTestPeer(
        string clientId,
        Capability[] capabilities,
        bool isStatic = false,
        bool isInbound = false,
        byte? ethProtocolVersion = null)
    {
        Node node = new(TestItem.PublicKeyA, "127.0.0.1", 30303, isStatic) { ClientId = clientId };
        Peer peer = new(node);
        ISession session = Substitute.For<ISession>();
        session.RemoteHost.Returns("192.168.1.100");
        session.RemotePort.Returns(isInbound ? 45678 : 30303);
        session.LocalPort.Returns(30303);
        session.IsNetworkIdMatched.Returns(true);

        if (capabilities.Length > 0)
        {
            IP2PProtocolHandler protocolHandler = Substitute.For<IP2PProtocolHandler>();
            protocolHandler.GetCapabilities().Returns(capabilities);
            session.TryGetProtocolHandler("p2p", out Arg.Any<IProtocolHandler?>())
                .Returns(x => { x[1] = protocolHandler; return true; });
        }
        else
        {
            session.TryGetProtocolHandler("p2p", out Arg.Any<IProtocolHandler?>()).Returns(false);
        }

        if (ethProtocolVersion.HasValue)
        {
            IProtocolHandler ethHandler = Substitute.For<IProtocolHandler>();
            ethHandler.ProtocolVersion.Returns(ethProtocolVersion.Value);
            session.TryGetProtocolHandler("eth", out Arg.Any<IProtocolHandler?>())
                .Returns(x => { x[1] = ethHandler; return true; });
        }

        if (isInbound)
        {
            peer.InSession = session;
        }
        else
        {
            peer.OutSession = session;
        }
        return peer;
    }

    [Test]
    public async Task Trusted_peer_admission_returns_explicit_capacity_error_without_mutating_trust([Values] bool saturated)
    {
        using NodeStatsManager stats = new(TimerFactory.Default, LimboLogs.Instance, 1);
        using TempPath path = TempPath.GetTempFile();
        TrustedNodesManager trusted = new(path.Path, LimboLogs.Instance);
        using PeerAddressPolicy policy = CreateDevnetPolicy();
        PeerPool pool = new(Substitute.For<INodeSource>(), stats, Substitute.For<INetworkStorage>(),
            new NetworkConfig(), LimboLogs.Instance, trusted, TimeProvider.System, policy);
        if (saturated) pool.GetOrAdd(new Node(TestItem.PublicKeyA, "8.8.8.8", 30303, true));
        Enode enode = new(TestItem.PublicKeyB, IPAddress.Parse("9.9.9.9"), 30303);
        AdminRpcModule module = CreateModule(pool, trusted, enode);
        try
        {
            string response = await RpcTest.TestSerializedRequest<IAdminRpcModule>(module, "admin_addTrustedPeer", enode.ToString(), false);
            using JsonDocument document = JsonDocument.Parse(response);
            if (saturated)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(document.RootElement.GetProperty("error").GetProperty("message").GetString(), Does.Contain("capacity"));
                    Assert.That(document.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.ResourceUnavailable));
                    Assert.That(pool.Peers.ContainsKey(TestItem.PublicKeyB), Is.False);
                }
                Assert.That(trusted.IsTrusted(enode), Is.False);
            }
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(document.RootElement.GetProperty("result").GetBoolean(), Is.True);
                    Assert.That(pool.Peers.ContainsKey(TestItem.PublicKeyB), Is.True);
                }
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(trusted.IsTrusted(enode), Is.True);
                    Assert.That(pool.Peers[TestItem.PublicKeyB].Node.IsTrusted, Is.True);
                }
            }
        }
        finally { await pool.StopAsync(); }
    }

    [Test]
    public async Task Prepublication_trusted_add_failure_keeps_pool_empty_and_releases_reservation([Values] AddFailure failure)
    {
        using NodeStatsManager stats = new(TimerFactory.Default, LimboLogs.Instance, 1);
        ITrustedNodesManager trusted = Substitute.For<ITrustedNodesManager>();
        Exception error = failure switch
        {
            AddFailure.InvalidEndpoint => new ArgumentException("invalid endpoint"),
            AddFailure.Cancelled => new OperationCanceledException(),
            _ => new IOException("trusted store unavailable")
        };
        trusted.AddAsync(Arg.Any<Enode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<bool>(error));
        using PeerAddressPolicy policy = CreateDevnetPolicy();
        PeerPool pool = new(Substitute.For<INodeSource>(), stats, Substitute.For<INetworkStorage>(),
            new NetworkConfig(), LimboLogs.Instance, trusted, TimeProvider.System, policy);
        Enode enode = new(TestItem.PublicKeyB, IPAddress.Parse("9.9.9.9"), 30303);
        AdminRpcModule module = CreateModule(pool, trusted, enode);
        try
        {
            await Assert.ThrowsAsync(error.GetType(), async () => await module.admin_addTrustedPeer(enode.ToString()));

            Assert.That(pool.Peers, Is.Empty);
            Node unrelated = new(TestItem.PublicKeyA, "8.8.8.8", 30303, isStatic: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pool.GetOrAdd(unrelated).Node.Id, Is.EqualTo(unrelated.Id));
                Assert.That(pool.Peers.ContainsKey(unrelated.Id), Is.True);
                Assert.That(pool.TryRemove(unrelated.Id, out _), Is.True);
            }
        }
        finally { await pool.StopAsync(); }
    }

    public enum AddFailure { InvalidEndpoint, Cancelled, StoreUnavailable }

    [Test]
    public async Task Legacy_plugin_pool_uses_the_default_reservation_contract()
    {
        using NodeStatsManager stats = new(TimerFactory.Default, LimboLogs.Instance);
        using PeerAddressPolicy policy = CreateDevnetPolicy();
        PeerPool concrete = new(Substitute.For<INodeSource>(), stats, Substitute.For<INetworkStorage>(),
            new NetworkConfig(), LimboLogs.Instance, Substitute.For<ITrustedNodesManager>(), TimeProvider.System, policy);
        IPeerPool plugin = new LegacyPool(concrete);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(plugin.TryReserveStats(new Node(TestItem.PublicKeyB, "9.9.9.9", 30303), out IDisposable? lease), Is.True);
                Assert.That(lease, Is.Null);
            }
        }
        finally { await concrete.StopAsync(); }
    }

    private sealed class LegacyPool(IPeerPool inner) : IPeerPool
    {
        public ConcurrentDictionary<PublicKeyAsKey, Peer> Peers => inner.Peers;
        public ConcurrentDictionary<PublicKeyAsKey, Peer> ActivePeers => inner.ActivePeers;
        public IEnumerable<Peer> StaticPeers => inner.StaticPeers;
        public IEnumerable<Peer> NonStaticPeers => inner.NonStaticPeers;
        public int PeerCount => inner.PeerCount;
        public int ActivePeerCount => inner.ActivePeerCount;
        public Peer GetOrAdd(Node node) => inner.GetOrAdd(node);
        public bool TryGet(PublicKey id, [NotNullWhen(true)] out Peer? peer) => inner.TryGet(id, out peer);
        public bool TryRemove(PublicKey id, [NotNullWhen(true)] out Peer? removed) => inner.TryRemove(id, out removed);
        public Peer Replace(ISession session) => inner.Replace(session);
        public event EventHandler<PeerEventArgs> PeerAdded { add => inner.PeerAdded += value; remove => inner.PeerAdded -= value; }
        public event EventHandler<PeerEventArgs> PeerRemoved { add => inner.PeerRemoved += value; remove => inner.PeerRemoved -= value; }
        public void Start() => inner.Start();
        public Task StopAsync() => inner.StopAsync();
    }

    [Test]
    public async Task Static_add_reserves_stats_before_publication_and_inserts_before_releasing([Values] bool saturated)
    {
        using NodeStatsManager stats = new(TimerFactory.Default, LimboLogs.Instance, 1);
        ITrustedNodesManager trusted = Substitute.For<ITrustedNodesManager>();
        IStaticNodesManager source = Substitute.For<IStaticNodesManager>();
        source.AddAsync(Arg.Any<NetworkNode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        using PeerAddressPolicy policy = CreateDevnetPolicy();
        PeerPool pool = new(Substitute.For<INodeSource>(), stats, Substitute.For<INetworkStorage>(),
            new NetworkConfig(), LimboLogs.Instance, trusted, TimeProvider.System, policy);
        if (saturated) pool.GetOrAdd(new Node(TestItem.PublicKeyA, "8.8.8.8", 30303, isStatic: true));
        Enode enode = new(TestItem.PublicKeyB, IPAddress.Parse("9.9.9.9"), 30303);
        bool released = false;
        bool publishedAtRelease = false;
        IPeerPool observed = Substitute.For<IPeerPool>();
        observed.GetOrAdd(Arg.Any<Node>()).Returns(call => pool.GetOrAdd(call.Arg<Node>()));
        observed.TryReserveStats(Arg.Any<Node>(), out Arg.Any<IDisposable?>()).Returns(call =>
        {
            bool accepted = ((IPeerPool)pool).TryReserveStats(call.Arg<Node>(), out IDisposable? reservation);
            if (accepted && reservation is not null)
            {
                IDisposable tracked = Substitute.For<IDisposable>();
                tracked.When(lease => lease.Dispose()).Do(_ =>
                {
                    released = true;
                    publishedAtRelease = pool.Peers.TryGetValue(enode.PublicKey, out Peer? peer) && peer.Node.IsStatic;
                    reservation.Dispose();
                });
                call[1] = tracked;
            }
            return accepted;
        });
        AdminRpcModule module = CreateModule(observed, trusted, enode, source);
        try
        {
            string response = await RpcTest.TestSerializedRequest<IAdminRpcModule>(module, "admin_addPeer", enode.ToString(), false);
            using JsonDocument document = JsonDocument.Parse(response);
            if (saturated)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(document.RootElement.GetProperty("error").GetProperty("message").GetString(), Does.Contain("capacity"));
                    Assert.That(document.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.ResourceUnavailable));
                }
                await source.DidNotReceive().AddAsync(Arg.Any<NetworkNode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(pool.Peers.ContainsKey(TestItem.PublicKeyB), Is.False);
                    Assert.That(released, Is.False);
                }
            }
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(document.RootElement.GetProperty("result").GetBoolean(), Is.True);
                    Assert.That(pool.Peers[TestItem.PublicKeyB].Node.IsStatic, Is.True);
                }
                await source.Received(1).AddAsync(Arg.Any<NetworkNode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(released, Is.True);
                    Assert.That(publishedAtRelease, Is.True);
                }
            }
        }
        finally { await pool.StopAsync(); }
    }

    [Test]
    public async Task Plugin_pool_capacity_refusal_is_observed_through_the_interface()
    {
        IPeerPool pool = Substitute.For<IPeerPool>();
        pool.TryReserveStats(Arg.Any<Node>(), out Arg.Any<IDisposable?>()).Returns(false);
        ITrustedNodesManager trusted = Substitute.For<ITrustedNodesManager>();
        Enode enode = new(TestItem.PublicKeyB, IPAddress.Parse("9.9.9.9"), 30303);
        AdminRpcModule module = CreateModule(pool, trusted, enode);
        string response = await RpcTest.TestSerializedRequest<IAdminRpcModule>(module, "admin_addTrustedPeer", enode.ToString(), false);
        using JsonDocument document = JsonDocument.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.GetProperty("error").GetProperty("message").GetString(), Does.Contain("capacity"));
            Assert.That(document.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.ResourceUnavailable));
        }
        await trusted.DidNotReceive().AddAsync(Arg.Any<Enode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        pool.DidNotReceive().GetOrAdd(Arg.Any<NetworkNode>());
    }

    private static AdminRpcModule CreateModule(IPeerPool pool, ITrustedNodesManager trusted, Enode enode, IStaticNodesManager? source = null)
    {
        IBlockTree tree = Build.A.BlockTree().OfChainLength(1).TestObject;
        return new AdminRpcModule(tree, new NetworkConfig(), pool, source ?? Substitute.For<IStaticNodesManager>(),
            Substitute.For<IStateReader>(), enode, ".", new ChainParameters(), trusted,
            Substitute.For<ISubscriptionManager>(), new JsonRpcConfig(), Substitute.For<IBlockProcessingPauseControl>(),
            NullNodeRecordProvider.Instance);
    }

    [Test]
    public async Task Peers_are_added_through_a_stats_decorator_that_forwards_leases([Values] bool trustedPeer)
    {
        using NodeStatsManager inner = new(TimerFactory.Default, LimboLogs.Instance);
        INodeStatsManager stats = new LeaseForwardingStats(inner);
        using TempPath path = TempPath.GetTempFile();
        TrustedNodesManager trusted = new(path.Path, LimboLogs.Instance);
        IStaticNodesManager source = Substitute.For<IStaticNodesManager>();
        source.AddAsync(Arg.Any<NetworkNode>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        using PeerAddressPolicy policy = CreateDevnetPolicy();
        PeerPool pool = new(Substitute.For<INodeSource>(), stats, Substitute.For<INetworkStorage>(),
            new NetworkConfig(), LimboLogs.Instance, trusted, TimeProvider.System, policy);
        Enode enode = new(TestItem.PublicKeyB, IPAddress.Parse("9.9.9.9"), 30303);
        AdminRpcModule module = CreateModule(pool, trusted, enode, source);
        try
        {
            string response = await RpcTest.TestSerializedRequest<IAdminRpcModule>(module,
                trustedPeer ? "admin_addTrustedPeer" : "admin_addPeer", enode.ToString(), false);
            using JsonDocument document = JsonDocument.Parse(response);
            pool.Peers.TryGetValue(TestItem.PublicKeyB, out Peer? peer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(document.RootElement.GetProperty("result").GetBoolean(), Is.True, response);
                Assert.That(trustedPeer ? peer?.Node.IsTrusted : peer?.Node.IsStatic, Is.True);
            }
        }
        finally { await pool.StopAsync(); }
    }

    [Test]
    public void Stats_decorator_without_lease_support_stops_startup_with_a_migration_error()
    {
        using NodeStatsManager inner = new(TimerFactory.Default, LimboLogs.Instance);
        using PeerAddressPolicy policy = CreateDevnetPolicy();

        InvalidConfigurationException? error = Assert.Throws<InvalidConfigurationException>(() => new PeerPool(
            Substitute.For<INodeSource>(), new LegacyDecoratedStats(inner), Substitute.For<INetworkStorage>(), new NetworkConfig(),
            LimboLogs.Instance, Substitute.For<ITrustedNodesManager>(), TimeProvider.System, policy));

        Assert.That(error!.Message, Does.Contain(nameof(INodeStatsManager.SupportsLeases)));
    }

    /// <summary>A decorator written against the statistics contract from before leases existed.</summary>
    private class LegacyDecoratedStats(INodeStatsManager inner) : INodeStatsManager
    {
        protected INodeStatsManager Inner => inner;
        public INodeStats GetOrAdd(Node node) => inner.GetOrAdd(node);
        public void ReportHandshakeEvent(Node node, ConnectionDirection direction) => inner.ReportHandshakeEvent(node, direction);
        public void ReportEvent(Node node, NodeStatsEventType eventType) => inner.ReportEvent(node, eventType);
        public (bool Result, NodeStatsEventType? DelayReason) IsConnectionDelayed(Node node) => inner.IsConnectionDelayed(node);
        public CompatibilityValidationType? FindCompatibilityValidationResult(Node node) => inner.FindCompatibilityValidationResult(node);
        public long GetCurrentReputation(Node node) => inner.GetCurrentReputation(node);
        public void ReportP2PInitializationEvent(Node node, P2PNodeDetails details) => inner.ReportP2PInitializationEvent(node, details);
        public void ReportSyncPeerInitializeEvent(string protocol, Node node, SyncPeerNodeDetails details) => inner.ReportSyncPeerInitializeEvent(protocol, node, details);
        public void ReportFailedValidation(Node node, CompatibilityValidationType type) => inner.ReportFailedValidation(node, type);
        public void ReportDisconnect(Node node, DisconnectType type, DisconnectReason reason) => inner.ReportDisconnect(node, type, reason);
        public long GetNewPersistedReputation(Node node) => inner.GetNewPersistedReputation(node);
        public void ReportSyncEvent(Node node, NodeStatsEventType eventType) => inner.ReportSyncEvent(node, eventType);
        public bool HasFailedValidation(Node node) => inner.HasFailedValidation(node);
        public void ReportTransferSpeedEvent(Node node, TransferSpeedType type, long value) => inner.ReportTransferSpeedEvent(node, type, value);
    }

    /// <summary>The same decorator after migrating to statistics leases.</summary>
    private sealed class LeaseForwardingStats(INodeStatsManager inner) : LegacyDecoratedStats(inner), INodeStatsManager
    {
        public INodeStats? GetStatsOrNull(Node node) => Inner.GetStatsOrNull(node);
        public bool SupportsLeases => Inner.SupportsLeases;
        public bool TryAcquire(Node node, bool priority, [NotNullWhen(true)] out INodeStats? stats, out IDisposable? lease)
            => Inner.TryAcquire(node, priority, out stats, out lease);
        public void PromoteLease(IDisposable? lease) => Inner.PromoteLease(lease);
        public bool IsInboundBanned(Node node, DateTime nowUtc) => Inner.IsInboundBanned(node, nowUtc);
    }
}
