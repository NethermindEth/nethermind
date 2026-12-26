// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Security;
using System.Threading.Tasks;
using System.Threading;
using System.Net;
using Autofac;
using Nethermind.Config;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Eez.Compose;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Network;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Merge.Plugin;
using NSubstitute;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.KeyStore;
using Nethermind.Specs.Forks;
using Nethermind.Network;
using Nethermind.Network.Enr;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NetworkForkId = Nethermind.Network.ForkId;
using EnrForkId = Nethermind.Network.Enr.ForkId;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezModuleTests
{
    private IContainer _container = null!;
    private ILifetimeScope _scope = null!;
    private readonly List<string> _files = [];
    private IWorldState _codelessState = null!;

    [SetUp]
    public void Setup()
    {
        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddModule(EezTestProfiles.CreateModule(new EezConfig(), EezChainRules.Rollup0))
            .Build();
        _codelessState = TestWorldStateFactory.CreateForTest();
        _scope = _container.BeginLifetimeScope(processingScope => processingScope.AddSingleton(_codelessState));
    }

    [TearDown]
    public void TearDown()
    {
        _scope.Dispose();
        _container.Dispose();
        foreach (string file in _files) File.Delete(file);
        _files.Clear();
    }

    [Test]
    public void Resolve_FollowerEnabled_BuildsTheFollowerAndItsExecutionScope()
    {
        EezConfig config = new()
        {
            FollowerEnabled = true,
            L1RpcUrl = "http://127.0.0.1:8545",
            L1ChainId = 3151908,
            RegistryAddress = "0x5fbdb2315678afecb367f032d93f642f64180aa3",
            RollupId = 1,
        };
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEezConfig>(config)
            .AddSingleton(Substitute.For<IEngineRpcModule>())
            .AddModule(EezTestProfiles.CreateModule(config, EezChainRules.Rollup0, genesisGasLimit: 29_000_000))
            .Build();
        using IDerivedBlockSession session = container.Resolve<IDerivedBlockExecutor>().BeginSession();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(container.Resolve<EezFollower>(), Is.Not.Null, "the follower and everything it drives resolve");
        Assert.That(container.Resolve<EezSettlementContext>().GasLimit, Is.EqualTo(29_000_000UL));
        Assert.That(session, Is.Not.Null, "a derived block session opens its own processing scope with the strict executor");
    }

    [Test]
    public async Task Resolve_FollowerEnabled_BootsWithTheNodeSnapSyncSetting([Values] bool snapSync)
    {
        EezConfig config = new()
        {
            FollowerEnabled = true,
            L1RpcUrl = "http://127.0.0.1:8545",
            L1ChainId = 3151908,
            RegistryAddress = "0x5fbdb2315678afecb367f032d93f642f64180aa3",
            RollupId = 1,
        };
        IEezL1Api l1 = Substitute.For<IEezL1Api>();
        l1.GetChainId(Arg.Any<CancellationToken>()).Returns(config.L1ChainId);
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEezConfig>(config)
            .AddSingleton(Substitute.For<IEngineRpcModule>())
            .AddModule(EezTestProfiles.CreateModule(config, EezChainRules.Rollup0))
            .AddSingleton(l1)
            .AddSingleton<ISyncConfig>(new SyncConfig { SnapSync = snapSync })
            .Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(genesis);
        tree.TryUpdateMainChain(genesis.Header, true, true);

        bool booted = await container.Resolve<EezFollower>().TryBoot(CancellationToken.None);

        Assert.That(booted, Is.False, "precondition: L1 serves no block here");
        await l1.Received(snapSync ? 1 : 0).GetFinalizedBlock(Arg.Any<CancellationToken>());
    }

    [TestCase(true, null, 1UL)]
    [TestCase(true, "32", 32UL)]
    [TestCase(false, null, 32UL)]
    public void Resolve_Follower_UsesSnapSyncDistanceOnlyWhenUnset(bool snapSync, string? configuredDistance, ulong expectedDistance)
    {
        EezConfig config = new() { FollowerEnabled = true };
        Dictionary<string, string> args = new()
        {
            ["Sync.FastSync"] = "true",
            ["Sync.SnapSync"] = snapSync ? "true" : "false",
        };
        if (configuredDistance is not null) args["Sync.StateMinDistanceFromHead"] = configuredDistance;
        ConfigProvider configProvider = new();
        configProvider.AddSource(new ArgsConfigSource(args));

        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(configProvider))
            .AddModule(EezTestProfiles.CreateModule(config, EezChainRules.Rollup0))
            .Build();

        Assert.That(container.Resolve<ISyncConfig>().StateMinDistanceFromHead, Is.EqualTo(expectedDistance));
    }

    [Test]
    public async Task Resolve_P2P_IsOptInAndAdvancesTheDriverBetweenL1Polls([Values] bool enabled)
    {
        IEezL2Engine engine = Substitute.For<IEezL2Engine>();
        await using IContainer container = OverlayContainer(OverlayConfig(enabled), engine);
        IUnsafeHeadSource source = container.Resolve<IUnsafeHeadSource>();
        DateTimeOffset next = container.Resolve<ITimestamper>().UtcNowOffset.AddSeconds(1);
        (DateTimeOffset poll, DateTimeOffset wake) = await container.Resolve<EezDriver>().Step(next, CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(container.IsRegistered<EezPeerNetwork>(), Is.EqualTo(enabled));
        Assert.That(source.GetType(), Is.EqualTo(enabled ? typeof(SequencerPeerHeadSource) : typeof(NullUnsafeHeadSource)));
        Assert.That((poll, wake), Is.EqualTo((next, next)));
        engine.Received(enabled ? 1 : 0).EnsureSoleDriver();
    }

    [Test]
    public async Task Peer_ENR_has_a_signed_overlay_port_and_keeps_the_eth_fork([Values("match", "hash", "next")] string peerFork)
    {
        EezConfig config = OverlayConfig(true);
        await using IContainer container = OverlayContainer(config);
        IBlockTree tree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.Genesis.TestObject;
        tree.SuggestBlock(genesis);
        tree.TryUpdateMainChain(genesis.Header, true, true);
        NodeRecord record = await container.Resolve<INodeRecordProvider>().GetCurrentAsync();
        RlpReader reader = new(record.GetObj<byte[]>("eez")!);
        int decoded = reader.DecodeInt();
        reader.CheckEnd();
        NodeRecordSigner verifier = new(container.Resolve<IEthereumEcdsa>());
        EezPeerNetwork network = container.Resolve<EezPeerNetwork>();
        NetworkForkId fork = container.Resolve<IForkInfo>().GetForkId(genesis.Number, genesis.Timestamp);
        EnrForkId advertised = record.GetValue<EnrForkId>(EnrContentKey.Eth)!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded, Is.EqualTo(config.P2PPort));
            Assert.That(verifier.Verify(record), Is.True);
            Assert.That(advertised.ForkHash, Is.EqualTo(fork.HashBytes));
            Assert.That(advertised.Next, Is.EqualTo(fork.Next));
        }
        NodeRecord peerRecord = NodeRecord.FromEnrString(record.ToString());
        peerRecord.SetEntry(new IpEntry(IPAddress.Loopback));
        byte[] peerHash = [.. fork.HashBytes];
        if (peerFork == "hash") peerHash[0] ^= 1;
        peerRecord.SetEntry(new EthEntry(peerHash, peerFork == "next" ? fork.Next + 1 : fork.Next));
        new NodeRecordSigner(container.Resolve<IEthereumEcdsa>(), TestItem.PrivateKeyA).Sign(peerRecord);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(verifier.Verify(peerRecord), Is.True);
        Assert.That(network.TryAddress(peerRecord, out _), Is.EqualTo(peerFork == "match"));
    }

    private static EezConfig OverlayConfig(bool enabled) => new()
    {
        FollowerEnabled = true,
        P2PEnabled = enabled,
        L1RpcUrl = "http://127.0.0.1:8545",
        RegistryAddress = TestItem.AddressA.ToString(),
        SequencerAddress = TestItem.AddressB.ToString(),
        RollupId = 1
    };

    private static IIPResolver Resolver()
    {
        IIPResolver resolver = Substitute.For<IIPResolver>();
        resolver.Resolve(Arg.Any<CancellationToken>()).Returns(new ValueTask<IIPResolver.NethermindIp>(
            new IIPResolver.NethermindIp(IPAddress.Loopback, IPAddress.Loopback)));
        return resolver;
    }

    private static IContainer OverlayContainer(EezConfig config, IEezL2Engine? engine = null)
    {
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEezConfig>(config)
            .AddSingleton(Resolver())
            .AddSingleton(Substitute.For<IEngineRpcModule>())
            .AddModule(EezTestProfiles.CreateModule(config, EezChainRules.Rollup0));
        if (engine is not null) builder.AddSingleton(engine);
        return builder.Build();
    }

    [Test]
    public void Resolve_SequencerEnabled_BuildsEverythingThatProducesProvesAndPosts()
    {
        using IContainer container = SequencerContainer(Result.Success);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(container.Resolve<EezDriver>().Sequences, Is.True, "the driver runs the sequencer after the follower");
        Assert.That(container.Resolve<EezDriver>().Publishes, Is.False, "a sequencer off the overlay publishes no heads");
        Assert.That(container.Resolve<IEezSequencer>(), Is.InstanceOf<Rollup0Sequencer>(), "the Rollup0 spec sequences a Rollup0 chain");
        Assert.That(container.Resolve<ISyncSlotComposer>(), Is.Not.Null, "the composer, the quorum, the registration reader and the poster resolve");
        Assert.That(container.Resolve<LiveBlockProducer>(), Is.Not.Null, "the Live block producer opens its producer environment");
        Assert.That(container.Resolve<AttestationQuorum>().ProofSystems, Has.Length.EqualTo(1), "one attester per configured prover");
    }

    [Test]
    public void Resolve_PosterKeyTheKeystoreDoesNotOpen_RefusesToStart()
    {
        using IContainer container = SequencerContainer(Result.Fail("wrong password"));
        Exception e = Assert.Catch(() => container.Resolve<IPostBatchPoster>())!;
        Assert.That(e.GetBaseException(), Is.TypeOf<InvalidConfigurationException>(), "a sequencer that cannot sign its batches must not start");
    }

    [Test]
    public void Resolve_SequencerOnTheOverlay_SignsHeadsAndTakesNoneFromPeers()
    {
        string keyFile = TempFile(TestItem.PrivateKeyB.ToString());
        using IContainer container = SequencerContainer(Result.Success, keyFile);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(container.Resolve<SequencerHeadPublisher>(), Is.Not.Null, "the head key belongs to the configured signer");
        Assert.That(container.Resolve<IUnsafeHeadSource>(), Is.SameAs(NullUnsafeHeadSource.Instance), "the sequencer makes its own unsafe heads");
        Assert.That(container.Resolve<EezDriver>().Sequences, Is.True);
        Assert.That(container.Resolve<EezDriver>().Publishes, Is.True, "the driver enables the head publisher once the follower is caught up");
    }

    [Test]
    public void Resolve_SequencerServingComposers_SignsHeadsForThemAndTakesItsLiveBlocksFromThem()
    {
        using IContainer container = SequencerContainer(Result.Success, TempFile(TestItem.PrivateKeyB.ToString()), composeListen: "127.0.0.1:0");
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(container.Resolve<ILiveBlockSource>(), Is.InstanceOf<ComposedLiveBlocks>(), "the pool builds a block only when no composer's is taken");
        Assert.That(container.Resolve<ISequencerHeadSink>(), Is.SameAs(container.Resolve<ComposeHub>()), "the heads go to the composers, not to an overlay");
        Assert.That(container.IsRegistered<EezPeerNetwork>(), Is.False);
        Assert.That(container.Resolve<EezDriver>().Publishes, Is.True);
        Assert.That(container.IsRegistered<ComposeServer>(), Is.True);
    }

    [Test]
    public void Resolve_Rollup0Composer_FollowsTheLinkAndAnswersTickets()
    {
        EezConfig config = new()
        {
            FollowerEnabled = true,
            ComposerEnabled = true,
            L1RpcUrl = "http://127.0.0.1:8545",
            L1ChainId = 3151908,
            RegistryAddress = "0x5fbdb2315678afecb367f032d93f642f64180aa3",
            RegistryDeployBlock = 1,
            RollupId = 2,
            SequencerAddress = TestItem.PrivateKeyB.Address.ToString(),
            ComposeSequencerUrl = "http://127.0.0.1:50051",
        };
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEezConfig>(config)
            .AddSingleton(Substitute.For<IEngineRpcModule>())
            .AddSingleton(Resolver())
            .AddModule(EezTestProfiles.CreateModule(config, EezChainRules.Rollup0))
            .AddSingleton(new ComposeConfig(2, 1, Core.Crypto.Keccak.Zero, TestItem.AddressA, TestItem.AddressB, 12_000, 2_000, Core.Crypto.Keccak.Zero, ComposeConfig.BlockRules, null))
            .Build();
        ComposeLink link = container.Resolve<ComposeLink>();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(container.Resolve<IEezSequencer>(), Is.InstanceOf<ComposeTicketAnswerer>());
        Assert.That(container.Resolve<EezDriver>().Sequences, Is.True, "the driver answers the tickets after the follower");
        Assert.That(container.Resolve<EezDriver>().Publishes, Is.False);
        Assert.That(container.Resolve<IUnsafeHeadSource>(), Is.InstanceOf<SequencerPeerHeadSource>(), "the composer imports the sequencer's heads");
        Assert.That(container.Resolve<ISequencerAncestry>(), Is.SameAs(link), "and reads their ancestors over the link");
        Assert.That(container.Resolve<ISequencerHeadFeed>(), Is.SameAs(link));
        Assert.That(container.IsRegistered<EezPeerNetwork>(), Is.False);
    }

    /// <summary>The Rollup0 attesters, as the module builds them, against the attester endpoint executing captured window 84.</summary>
    [Test]
    [CancelAfter(60_000)]
    public async Task Prove_Rollup0Attester_ProvesTheCapturedWindowOverProveV1(CancellationToken token)
    {
        await using StreamingEndpointTests.EndpointServer server = await StreamingEndpointTests.EndpointServer.Start(StatelessFixtures.Window84, tls: false);
        JsonElement oracle = StatelessFixtures.ReadJson(StatelessFixtures.Window84, "oracle.json");
        using IContainer container = SequencerContainer(Result.Success,
            prover: $"{server.Address}={AttesterServer.AttesterKey.Address}={oracle.GetProperty("proof_system").GetString()}");
        IAttester attester = container.Resolve<AttestationQuorum>().Attesters.Single();
        ProveRequest request = new(1, 79, 84, EezCalldata.DecodePostAndVerifyBatch(server.Window.Calldata.Span), server.Anchor, server.Window.Blocks);
        byte[] proof = await attester.Prove(request, token);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(((StreamingAttester)attester).Service, Is.EqualTo(ProveService.V1 with { EarlyWindow = true }));
        Assert.That(proof.ToHexString(true), Is.EqualTo(oracle.GetProperty("expected_test_signature").GetString()), "the attester signs the window it executed");
    }

    private string TempFile(string content)
    {
        string path = Path.GetTempFileName();
        _files.Add(path);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    private IContainer SequencerContainer(Result opened, string? headKeyFile = null, string? prover = null, string? composeListen = null)
    {
        EezConfig config = new()
        {
            FollowerEnabled = true,
            SequencerEnabled = true,
            L1RpcUrl = "http://127.0.0.1:8545",
            L1ChainId = 3151908,
            RegistryAddress = "0x5fbdb2315678afecb367f032d93f642f64180aa3",
            RegistryDeployBlock = 1,
            RollupId = 2,
            Provers = [prover ?? "http://127.0.0.1:50061=0x70997970c51812dc3a010c7d01b50e0d17dc79c8=0xe7f1725e7734ce288f8367e1bb143e90bb3f0512"],
            PosterAddress = TestItem.PrivateKeyA.Address.ToString(),
            PosterPasswordFile = TempFile("poster"),
            P2PEnabled = headKeyFile is not null && composeListen is null,
            SequencerHeadKeyFile = headKeyFile,
            SequencerAddress = TestItem.PrivateKeyB.Address.ToString(),
            ComposeListen = composeListen,
        };
        IKeyStore keyStore = Substitute.For<IKeyStore>();
        keyStore.GetProtectedKey(TestItem.PrivateKeyA.Address, Arg.Any<SecureString>())
            .Returns((opened ? new ProtectedPrivateKey(TestItem.PrivateKeyA, Path.GetTempPath()) : null, opened));
        return new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEezConfig>(config)
            .AddSingleton(Substitute.For<IEngineRpcModule>())
            .AddSingleton(keyStore)
            .AddSingleton(Resolver())
            .AddModule(EezTestProfiles.CreateModule(config, EezChainRules.Rollup0))
            .Build();
    }

    [Test]
    public void Resolve_ExecutionServices_AreTheEezImplementations()
    {
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_scope.Resolve<ITransactionProcessor>(), Is.InstanceOf<EezTransactionProcessor>(),
            "block processing, RPC and prewarming resolve the scoped processor");
        Assert.That(_scope.Resolve<ITransactionProcessorFactory>(), Is.InstanceOf<EezTransactionProcessorFactory>(),
            "block-level access list execution builds its processors through the factory");
        Assert.That(_scope.Resolve<ISpecProvider>(), Is.InstanceOf<EezSpecProvider>(), "every spec consumer sees the EEZ deposit contract default");
        Assert.That(_scope.Resolve<IBlockValidator>(), Is.TypeOf<Rollup0NativeBlockValidator>(), "block import rejects blobs and withdrawals");
        Assert.That(_scope.ResolveKeyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey), Is.InstanceOf<EezSpecChangeTxValidator>(),
            "pool admission rejects system and blob transactions");
    }

    [Test]
    public void Resolve_ExecutionRequestsProcessor_CommitsToNoRequests()
    {
        IExecutionRequestsProcessor processor = _scope.Resolve<IExecutionRequestsProcessor>();
        using IDisposable stateScope = _codelessState.BeginScope(IWorldState.PreGenesis);
        Block block = Build.A.Block.WithNumber(1).TestObject;
        processor.ProcessExecutionRequests(block, _codelessState, [], Osaka.Instance);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(processor, Is.SameAs(EezEmptyExecutionRequestsProcessor.Instance));
        Assert.That(block.Header.RequestsHash, Is.EqualTo(ExecutionRequestExtensions.EmptyRequestsHash),
            "codeless predeploys contribute no requests");
    }
}
