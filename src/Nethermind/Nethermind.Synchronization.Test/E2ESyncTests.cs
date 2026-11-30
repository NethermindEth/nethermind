// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Autofac.Features.AttributeFilters;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus.Ethash;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Events;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Core.Container;
using Nethermind.Network;
using Nethermind.Network.Config;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;
using Nethermind.State.Flat.History;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.TxPool;
using NUnit.Framework;
using NUnit.Framework.Internal;

namespace Nethermind.Synchronization.Test;

/// <summary>
/// End to end sync test.
/// For each configuration, create a server with some spam transactions.
/// </summary>
/// <param name="dbMode"></param>
/// <param name="isPostMerge"></param>
[NonParallelizable]
[TestFixtureSource(nameof(CreateTestCases))]
public class E2ESyncTests(E2ESyncTests.DbMode dbMode, bool isPostMerge)
{
    public enum DbMode
    {
        Default,
        Hash,
        NoPruning,
        Flat
    }

    public static IEnumerable<TestFixtureParameters> CreateTestCases()
    {
        yield return new TestFixtureParameters(DbMode.Default, false);
        yield return new TestFixtureParameters(DbMode.Default, true);
        yield return new TestFixtureParameters(DbMode.Hash, false);
        yield return new TestFixtureParameters(DbMode.Hash, true);
        yield return new TestFixtureParameters(DbMode.NoPruning, false);
        yield return new TestFixtureParameters(DbMode.NoPruning, true);
        yield return new TestFixtureParameters(DbMode.Flat, false);
        yield return new TestFixtureParameters(DbMode.Flat, true);
    }

    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SnapSyncTestTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PivotHistoryTestTimeout = TimeSpan.FromMinutes(4);

    /// <summary>Runs a test body under a timeout.</summary>
    /// <remarks>NUnit re-runs assertion failures but not errors, so the timeout has to fail rather than
    /// throw for the <c>Retry</c> on these tests to absorb it.</remarks>
    private static async Task RunWithTimeout(TimeSpan timeout, Func<CancellationToken, Task> body)
    {
        using CancellationTokenSource cancellationTokenSource = new CancellationTokenSource().ThatCancelAfter(timeout);
        try
        {
            await body(cancellationTokenSource.Token);
        }
        catch (OperationCanceledException e) when (cancellationTokenSource.IsCancellationRequested)
        {
            Assert.Fail($"Test did not finish within {timeout.TotalSeconds:N0}s.{Environment.NewLine}{e}");
        }
    }

    private const int ChainLength = 1000;
    private const ulong HeadPivotDistance = 500;
    private static readonly TimeSpan BalSyncTestTimeout = TimeSpan.FromMinutes(6);
    private const int BalSyncChainLength = 2_000;
    private const int PartialBalSyncChainLength = 1_000;
    private const int BalCatchUpChainLength = 600;
    private const int PartialBalActivationBlock = 400;
    private const int UnprocessedParentChainLength = 20;
    private const ulong PartialBalSyncHeadPivotDistance = 500;
    private const int BalSyncBuildProgressInterval = 1_000;
    private const int BalSyncVerificationProgressInterval = 3_000;
    private static readonly DateTime PostMergeStartTime = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly ulong PostMergeStartTimestamp = (ulong)PostMergeStartTime.Subtract(DateTime.UnixEpoch).TotalSeconds;

    private static int _nextPortNumber = 30_000;
    private IContainer _server = null!;

    private int AllocatePort() =>
        Interlocked.Increment(ref _nextPortNumber);

    /// <summary>
    /// Replace all entries in a block-keyed dictionary with a single entry at block 0
    /// whose value is the sum of all original values. This preserves the cumulative effect
    /// while ensuring the dictionary keys don't inflate biggestBlockTransition.
    /// </summary>
    private static void RekeyDictionaryToGenesis(IDictionary<ulong, ulong>? dict)
    {
        if (dict is null or { Count: 0 }) return;
        ulong total = 0;
        foreach (ulong val in dict.Values)
        {
            total += val;
        }
        dict.Clear();
        dict[0UL] = total;
    }

    /// <summary>
    /// Replace all entries in a block reward dictionary with a single entry at block 0
    /// using the last (highest-block) reward value. This preserves the final block reward
    /// while ensuring the dictionary keys don't inflate biggestBlockTransition.
    /// </summary>
    private static void RekeyBlockRewardToGenesis(SortedDictionary<ulong, UInt256>? dict)
    {
        if (dict is null or { Count: 0 }) return;
        UInt256 lastReward = dict.Values.Last();
        dict.Clear();
        dict[0UL] = lastReward;
    }

    /// <summary>
    /// Activates all block-number-based forks from genesis, so a short test chain resolves the specs it should.
    /// </summary>
    /// <remarks>
    /// A chainspec leaves block-number forks at their mainnet heights (London at 12,965,000). These tests build
    /// ~1000 blocks with post-merge timestamps, so <c>GetSpec</c> resolves against the timestamp transitions and
    /// nothing block-based would ever activate. Pulling them to genesis also keeps
    /// <c>biggestBlockTransition</c> at 0, which is what every timestamp activation's block number is derived
    /// from.
    /// </remarks>
    private static void ActivateAllBlockTransitionsFromGenesis(ChainSpec spec)
    {
        // ChainSpec block-number properties (collected by BuildTransitions via EndsWith("BlockNumber"))
        spec.HomesteadBlockNumber = 0;
        spec.DaoForkBlockNumber = null; // Disable DAO fork — it requires specific extra data in headers
        spec.TangerineWhistleBlockNumber = 0;
        spec.SpuriousDragonBlockNumber = 0;
        spec.ByzantiumBlockNumber = 0;
        // ConstantinopleBlockNumber is null on mainnet (eip1283DisableTransition not set) - keep null
        spec.ConstantinopleFixBlockNumber = 0;
        spec.IstanbulBlockNumber = 0;
        spec.BerlinBlockNumber = 0;
        spec.LondonBlockNumber = 0;
        spec.ArrowGlacierBlockNumber = 0;
        spec.GrayGlacierBlockNumber = 0;

        // ChainParameters block transitions (collected by BuildTransitions via EndsWith("Transition"))
        ActivateAllParameterTransitionsFromGenesis(spec.Parameters);

        // Ethash engine transitions and block-keyed dictionaries
        ActivateAllEthashTransitionsFromGenesis(spec);
    }

    private static void ActivateAllParameterTransitionsFromGenesis(ChainParameters parameters)
    {
        parameters.MaxCodeSizeTransition = 0;
        parameters.Eip150Transition = 0;
        parameters.Eip152Transition = 0;
        parameters.Eip160Transition = 0;
        parameters.Eip161abcTransition = 0;
        parameters.Eip161dTransition = 0;
        parameters.Eip155Transition = 0;
        parameters.Eip140Transition = 0;
        parameters.Eip211Transition = 0;
        parameters.Eip214Transition = 0;
        // Always on, as the timestamp based fork activation always override block number based
        // activation. However, the receipt message serializer does not check the block header of
        // the receipt for timestamp, only block number therefore it will always not encode with
        // Eip658, but the block builder always build with Eip658 as the latest fork activation
        // uses timestamp which is < than now.
        // TODO: Need to double check which code part does not pass in timestamp from header.
        parameters.Eip658Transition = 0;
        parameters.Eip145Transition = 0;
        parameters.Eip1014Transition = 0;
        parameters.Eip1052Transition = 0;
        parameters.Eip1108Transition = 0;
        parameters.Eip1344Transition = 0;
        parameters.Eip1884Transition = 0;
        parameters.Eip2028Transition = 0;
        parameters.Eip2200Transition = 0;
        parameters.Eip2565Transition = 0;
        parameters.Eip2929Transition = 0;
        parameters.Eip2930Transition = 0;
        parameters.Eip1559Transition = 0;
        parameters.Eip3198Transition = 0;
        parameters.Eip3529Transition = 0;
        parameters.Eip3541Transition = 0;
    }

    private static void ActivateAllEthashTransitionsFromGenesis(ChainSpec spec)
    {
        EthashChainSpecEngineParameters ethashParams = spec.EngineChainSpecParametersProvider.GetChainSpecParameters<EthashChainSpecEngineParameters>();
        ethashParams.HomesteadTransition = 0;
        ethashParams.DaoHardforkTransition = null; // Disable DAO fork — it requires specific extra data in headers
        ethashParams.Eip100bTransition = 0;
        // Re-key block-number-keyed dictionaries to block 0 so they don't inflate
        // biggestBlockTransition. Keep the values — clearing them breaks block rewards.
        RekeyDictionaryToGenesis(ethashParams.DifficultyBombDelays);
        RekeyBlockRewardToGenesis(ethashParams.BlockReward);
    }

    /// <summary>
    /// Common code for all node
    /// </summary>
    private Task<IContainer> CreateNode(PrivateKey nodeKey, Func<IConfigProvider, ChainSpec, Task> configurer, PrivateKey? fundedAccountKey = null) =>
        CreateNode(nodeKey, configurer, dbMode, fundedAccountKey);

    private async Task<IContainer> CreateNode(
        PrivateKey nodeKey,
        Func<IConfigProvider, ChainSpec, Task> configurer,
        DbMode dbModeOverride,
        PrivateKey? fundedAccountKey = null)
    {
        IConfigProvider configProvider = new ConfigProvider();
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        ChainSpec spec = loader.LoadEmbeddedOrFromFile("chainspec/foundation.json");
        Block genesis = spec.Genesis!;
        Dictionary<Address, ChainSpecAllocation> allocations = spec.Allocations!;

        // Set basefeepergas in genesis or it will fail 1559 validation.
        genesis.Header.BaseFeePerGas = 10.Wei;

        // Needed for generating spam state.
        genesis.Header.GasLimit = 1_000_000_000;
        allocations[(fundedAccountKey ?? TestItem.PrivateKeyA).Address] = new ChainSpecAllocation(300.Ether);

        allocations[Eip7002Constants.WithdrawalRequestPredeployAddress] = new ChainSpecAllocation
        {
            Code = Eip7002TestConstants.Code,
            Nonce = Eip7002TestConstants.Nonce
        };

        allocations[Eip7251Constants.ConsolidationRequestPredeployAddress] = new ChainSpecAllocation
        {
            Code = Eip7251TestConstants.Code,
            Nonce = Eip7251TestConstants.Nonce
        };

        // Without this the chainspec's block transitions sit at mainnet heights while this chain is ~1000 blocks
        // long with post-merge timestamps, so none of them would activate. See the helper's remarks.
        ActivateAllBlockTransitionsFromGenesis(spec);

        if (isPostMerge)
        {
            genesis.Header.Difficulty = 10000;

            IMergeConfig mergeConfig = configProvider.GetConfig<IMergeConfig>();
            mergeConfig.Enabled = true;
            mergeConfig.TerminalTotalDifficulty = "10000";
            mergeConfig.FinalTotalDifficulty = "10000";
        }

        await configurer(configProvider, spec);

        // Flat storage is on by default, so only the Flat mode keeps it; the other modes cover the Patricia trie.
        configProvider.GetConfig<IFlatDbConfig>().Enabled = dbModeOverride == DbMode.Flat;

        switch (dbModeOverride)
        {
            case DbMode.Default:
                // Um... nothing?
                break;
            case DbMode.Hash:
                {
                    IInitConfig initConfig = configProvider.GetConfig<IInitConfig>();
                    initConfig.StateDbKeyScheme = INodeStorage.KeyScheme.Hash;
                    break;
                }
            case DbMode.NoPruning:
                {
                    IPruningConfig pruningConfig = configProvider.GetConfig<IPruningConfig>();
                    pruningConfig.Mode = PruningMode.None;
                    break;
                }
            case DbMode.Flat:
                {
                    IFlatDbConfig flatDbConfig = configProvider.GetConfig<IFlatDbConfig>();
                    flatDbConfig.VerifyWithTrie = true;
                    break;
                }
        }

        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new PseudoNethermindModule(spec, configProvider, LimboLogs.Instance))
            .AddModule(new TestEnvironmentModule(nodeKey, $"{nameof(E2ESyncTests)} {dbMode} {isPostMerge}"))
            .AddSingleton<IDisconnectsAnalyzer, ImmediateDisconnectFailure>()
            .AddSingleton<SyncTestContext>()
            .AddSingleton<ITestEnv, PreMergeTestEnv>()
            .AddSingleton<BlockProcessorExceptionDetector>()
            .AddSingleton<ILogManager>(new TestLogManager(LogLevel.Info)) // Put last or it wont work.
            .AddDecorator<IBlockProcessor, BlockProcessorExceptionDetector.BlockProcessorInterceptor>();

        if (isPostMerge)
        {
            // Activate configured mainnet future EIP
            ManualTimestamper timestamper = new(PostMergeStartTime);
            builder
                .AddModule(new TestMergeModule())
                .AddSingleton<ManualTimestamper>(timestamper) // Used by test code
                .AddDecorator<ITestEnv, PostMergeTestEnv>()
                .AddLast<IP2PCapabilityResolver, PostMergeCapabilitiesResolver>()
                ;
        }
        else
        {
            // So that any EIP after the merge is not activated.
            ManualTimestamper timestamper = ManualTimestamper.PreMerge;
            builder
                .AddSingleton<ManualTimestamper>(timestamper) // Used by test code
                .AddSingleton<ITimestamper>(timestamper)
                ;
        }

        IContainer container = builder.Build();

        return container;
    }

    private sealed class PostMergeCapabilitiesResolver(ISpecProvider specProvider) : IP2PCapabilityResolver
    {
        public event Action? Changed { add { } remove { } }

        public void Resolve(ISet<Capability> capabilities)
        {
            capabilities.Add(new Capability(Protocol.Eth, EthVersions.Eth69));
            capabilities.Add(new Capability(Protocol.Eth, EthVersions.Eth70));
            capabilities.Add(new Capability(Protocol.Eth, EthVersions.Eth71));
            if (specProvider.GetFinalSpec().IsEip8141Enabled)
            {
                capabilities.Add(new Capability(Protocol.Eth, EthVersions.Eth72));
                capabilities.Add(new Capability(Protocol.Eth, EthVersions.Eth74));
            }
        }
    }

    private static void EnableFrameTransactionsFromGenesis(ChainSpec spec)
    {
        EnableBlockAccessListsFromGenesis(spec);
        // A header committing to a dependency proof encodes the EIP-7843 slot number ahead of it.
        spec.Parameters.Eip7843TransitionTimestamp = spec.Genesis!.Header.Timestamp;
        spec.Genesis.Header.SlotNumber = 0;
        spec.Parameters.Eip8141TransitionTimestamp = spec.Genesis.Header.Timestamp;
        spec.Genesis.Header.DependencyProofHash = Eip8141Constants.EmptyDependencyProofHash;
    }

    private static void EnableBlockAccessListsFromGenesis(ChainSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        MoveBlockTransitionsToGenesis(spec);
        spec.Parameters.Eip7928TransitionTimestamp = spec.Genesis!.Header.Timestamp;
        spec.Genesis.Header.BlockAccessListHash = Keccak.OfAnEmptySequenceRlp;
    }

    private static void EnableBlockAccessListsAtBlock(ChainSpec spec, ulong activationBlockNumber)
    {
        ArgumentNullException.ThrowIfNull(spec);
        MoveBlockTransitionsToGenesis(spec);
        spec.Parameters.Eip7928TransitionTimestamp = PostMergeStartTimestamp + activationBlockNumber;
        spec.Genesis!.Header.BlockAccessListHash = null;
    }

    private static void MoveBlockTransitionsToGenesis(ChainSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        SetNumericTransitionsToGenesis(spec);
        SetNumericTransitionsToGenesis(spec.Parameters);
        NormalizeEngineBlockTransitions(spec.EngineChainSpecParametersProvider);
    }

    private static void NormalizeEngineBlockTransitions(IChainSpecParametersProvider engineChainSpecParametersProvider)
    {
        ArgumentNullException.ThrowIfNull(engineChainSpecParametersProvider);

        foreach (IChainSpecEngineParameters engineParameters in engineChainSpecParametersProvider.AllChainSpecParameters)
        {
            SetNumericTransitionsToGenesis(engineParameters);

            if (engineParameters is EthashChainSpecEngineParameters ethashParameters)
            {
                ethashParameters.BlockReward = [];
                ethashParameters.DifficultyBombDelays = new Dictionary<ulong, ulong>();
            }
        }
    }

    private static void SetNumericTransitionsToGenesis(object target)
    {
        ArgumentNullException.ThrowIfNull(target);

        PropertyInfo[] properties = target.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public);
        foreach (PropertyInfo property in properties)
        {
            bool isTimestampTransition =
                property.Name.EndsWith("Timestamp", StringComparison.Ordinal) ||
                property.Name.EndsWith("TransitionTimestamp", StringComparison.Ordinal);

            if (isTimestampTransition)
            {
                continue;
            }

            bool isNumericTransition =
                property.Name.EndsWith("Transition", StringComparison.Ordinal) ||
                property.Name.EndsWith("BlockNumber", StringComparison.Ordinal);

            if (!isNumericTransition)
            {
                continue;
            }

            if (property.PropertyType == typeof(long))
            {
                property.SetValue(target, 0L);
            }
            else if (property.PropertyType == typeof(long?) && property.GetValue(target) is not null)
            {
                property.SetValue(target, 0L);
            }
        }
    }

    private static void ConfigureLocalNetwork(IConfigProvider configProvider, int port)
    {
        INetworkConfig networkConfig = configProvider.GetConfig<INetworkConfig>();
        networkConfig.P2PPort = port;
        // Disable IP filtering for E2E tests as all nodes run on localhost
        networkConfig.FilterPeersByRecentIp = false;
        networkConfig.FilterDiscoveryNodesByRecentIp = false;
    }

    private async Task StartServerAndBuildStorageChain(
        IContainer server,
        int chainLength,
        CancellationToken cancellationToken,
        string progressLabel,
        bool accessListEdgeCases = false)
    {
        SyncTestContext serverCtx = server.Resolve<SyncTestContext>();
        string stage = $"{progressLabel}: starting block processing";
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await serverCtx.StartBlockProcessing(cancellationToken);

            stage = $"{progressLabel}: building {chainLength} storage blocks";
            TestContext.Progress.WriteLine($"{progressLabel}: building {chainLength} storage blocks.");
            for (int i = 0; i < chainLength; i++)
            {
                await (accessListEdgeCases
                    ? serverCtx.BuildBlockWithAccessListEdgeCases(i, cancellationToken)
                    : serverCtx.BuildBlockWithStorage(i, cancellationToken));

                if ((i + 1) % BalSyncBuildProgressInterval == 0 || i == chainLength - 1)
                {
                    TestContext.Progress.WriteLine($"{progressLabel}: built {i + 1}/{chainLength} blocks.");
                }
            }

            stage = $"{progressLabel}: starting network";
            await serverCtx.StartNetwork(cancellationToken);
        }
        catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
        {
            throw serverCtx.ReportTimeout(stage, e, cancellationToken);
        }
    }

    [OneTimeSetUp]
    public async Task SetupServer()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        cancellationTokenSource.CancelAfter(SetupTimeout);
        CancellationToken cancellationToken = cancellationTokenSource.Token;

        PrivateKey serverKey = TestItem.PrivateKeyA;
        _server = await CreateNode(serverKey, (cfg, spec) =>
        {
            ConfigureLocalNetwork(cfg, AllocatePort());
            return Task.CompletedTask;
        });

        await StartServerAndBuildStorageChain(_server, ChainLength, cancellationToken, "Setup server");
    }

    [OneTimeTearDown]
    public Task TearDownServer() =>
        _server.DisposeAsync().AsTask();

    [Test]
    [Category("Flaky"), Retry(2)]
    public Task FullSync() =>
        RunWithTimeout(TestTimeout, async cancellationToken =>
        {
            PrivateKey clientKey = TestItem.PrivateKeyB;
            await using IContainer client = await CreateNode(clientKey, (cfg, spec) =>
            {
                ConfigureLocalNetwork(cfg, AllocatePort());
                return Task.CompletedTask;
            });

            await client.Resolve<SyncTestContext>().SyncFromServer(_server, cancellationToken);
        });

    /// <summary>
    /// A newPayload child of a block whose processing failed without a verdict is inserted for beacon sync, which
    /// processes the failed block and the child once a forkchoice update names the child as head.
    /// </summary>
    [Test]
    [Category("Flaky"), Retry(2)]
    public async Task ForkchoiceUpdated_head_on_top_of_a_block_left_unprocessed_is_processed_by_sync()
    {
        if (!isPostMerge || dbMode != DbMode.Default)
        {
            Assert.Ignore("Engine API recovery is covered on the default post-merge fixture.");
        }

        await RunWithTimeout(TestTimeout, async cancellationToken =>
        {
            PrivateKey serverKey = TestItem.PrivateKeyE;
            await using IContainer server = await CreateNode(serverKey, (cfg, spec) =>
            {
                ConfigureLocalNetwork(cfg, AllocatePort());
                return Task.CompletedTask;
            }, serverKey);
            await StartServerAndBuildStorageChain(server, UnprocessedParentChainLength, cancellationToken, "Unprocessed parent server");

            await using IContainer client = await CreateNode(TestItem.PrivateKeyF, (cfg, spec) =>
            {
                ConfigureLocalNetwork(cfg, AllocatePort());
                return Task.CompletedTask;
            }, serverKey);
            await client.Resolve<SyncTestContext>().SyncFromServer(server, cancellationToken);

            IBlockTree serverBlockTree = server.Resolve<IBlockTree>();
            Hash256 processedHash = serverBlockTree.HeadHash;
            SyncTestContext serverContext = server.Resolve<SyncTestContext>();
            await serverContext.BuildBlockWithStorage(UnprocessedParentChainLength, cancellationToken);
            await serverContext.BuildBlockWithStorage(UnprocessedParentChainLength + 1, cancellationToken);
            Block head = serverBlockTree.Head!;
            Block dropped = serverBlockTree.FindBlock(head.ParentHash!, BlockTreeLookupOptions.None)!;

            IBlockTree blockTree = client.Resolve<IBlockTree>();
            IAsyncHandler<ExecutionPayload, PayloadStatusV1> newPayload = client.Resolve<IAsyncHandler<ExecutionPayload, PayloadStatusV1>>();
            IForkchoiceUpdatedHandler forkchoiceUpdated = client.Resolve<IForkchoiceUpdatedHandler>();
            bool failed = false;
            client.Resolve<IMainProcessingContext>().BranchProcessor.BlockProcessing += (_, e) =>
            {
                if (failed || e.Block.Hash != dropped.Hash) return;
                failed = true;
                throw new InvalidOperationException("Injected processing failure");
            };

            await Assert.ThrowsAsync<BlockchainException>(() => newPayload.HandleAsync(CreatePayload(dropped)));
            Assert.That((await newPayload.HandleAsync(CreatePayload(head))).Data.Status, Is.EqualTo(PayloadStatus.Syncing));

            ForkchoiceStateV1 forkchoiceState = new(head.Hash!, processedHash, processedHash);
            Assert.That((await forkchoiceUpdated.Handle(forkchoiceState, null, 3)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));

            while (!blockTree.WasProcessed(head.Number, head.Hash!))
            {
                await Task.Delay(50, cancellationToken);
            }

#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
            Assert.That(blockTree.WasProcessed(dropped.Number, dropped.Hash!), Is.True);
#pragma warning restore NUnit2045
            Assert.That((await forkchoiceUpdated.Handle(forkchoiceState, null, 3)).Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(blockTree.HeadHash, Is.EqualTo(head.Hash));
        });
    }

    private static ExecutionPayload CreatePayload(Block block)
    {
        ExecutionPayloadV4 payload = ExecutionPayloadV4.Create(block);
        payload.ExecutionRequests = block.RequestsHash is null ? null : block.ExecutionRequests ?? [];
        return payload;
    }

    [Test]
    [Category("Flaky"), Retry(2)]
    public async Task FastSync()
    {
        // After the nodedata satellite protocol was removed, fast sync without snap can no longer
        // retrieve state on eth >= 67 (no GetNodeData in those versions). The SnapSync test below
        // covers fast sync with state retrieval via snap.
        Assert.Ignore("Fast sync without snap is not supported for eth >= 67 after nodedata satellite removal");

        await RunWithTimeout(TestTimeout, async cancellationToken =>
        {
            PrivateKey clientKey = TestItem.PrivateKeyC;
            await using IContainer client = await CreateNode(clientKey, async (cfg, spec) =>
            {
                SyncConfig syncConfig = (SyncConfig)cfg.GetConfig<ISyncConfig>();
                syncConfig.FastSync = true;

                await SetPivot(syncConfig, cancellationToken);

                ConfigureLocalNetwork(cfg, AllocatePort());
            });

            await client.Resolve<SyncTestContext>().SyncFromServer(_server, cancellationToken);
        });
    }

    private async Task SetPivot(SyncConfig syncConfig, CancellationToken cancellationToken) =>
        await SetPivot(_server, syncConfig, cancellationToken, HeadPivotDistance);

    private static async Task SetPivot(IContainer server, SyncConfig syncConfig, CancellationToken cancellationToken, ulong headPivotDistance)
    {
        IBlockProcessingQueue blockProcessingQueue = server.Resolve<IBlockProcessingQueue>();
        await blockProcessingQueue.WaitForBlockProcessing(cancellationToken);
        IBlockTree serverBlockTree = server.Resolve<IBlockTree>();
        ulong serverHeadNumber = serverBlockTree.Head!.Number;
        BlockHeader pivot = serverBlockTree.FindHeader(serverHeadNumber - headPivotDistance)!;
        syncConfig.PivotHash = pivot.Hash!.ToString();
        syncConfig.PivotNumber = pivot.Number;
        syncConfig.PivotTotalDifficulty = pivot.TotalDifficulty!.Value.ToString();
    }

    [Test]
    [Category("Flaky"), Retry(2)]
    public async Task SnapSync()
    {
        if (dbMode == DbMode.Hash) Assert.Ignore("Hash db does not support snap sync");

        await RunWithTimeout(SnapSyncTestTimeout, RunSnapSyncOnce);
    }

    // Unwindowed history after a snap sync has no fallback to the live state, so the pivot's whole state is written as
    // rows in the background. The every-block walk then rebuilds the state root of every block from those rows and
    // compares it with the header, which only passes when the image holds exactly the pivot's state.
    [Test]
    [Category("Flaky"), Retry(2)]
    public async Task SnapSync_with_unwindowed_history_writes_the_pivot_state_as_rows_that_rebuild_the_headers()
    {
        if (!isPostMerge || dbMode != DbMode.Flat) Assert.Ignore("Unwindowed history at a snap pivot is a flat post-merge feature.");

        await RunWithTimeout(PivotHistoryTestTimeout, async cancellationToken =>
        {
            await using IContainer client = await CreateNode(TestItem.PrivateKeyD, async (cfg, spec) =>
            {
                SyncConfig syncConfig = (SyncConfig)cfg.GetConfig<ISyncConfig>();
                syncConfig.FastSync = true;
                syncConfig.SnapSync = true;
                await SetPivot(syncConfig, cancellationToken);

                IFlatDbConfig flatDbConfig = cfg.GetConfig<IFlatDbConfig>();
                flatDbConfig.HistoryEnabled = true;
                flatDbConfig.HistoryVerifyEveryBlock = true;
                flatDbConfig.ArchiveProofBuildEnabled = true;

                ConfigureLocalNetwork(cfg, AllocatePort());
            });

            // What the startup steps do; this harness runs none.
            PivotHistoryImageWriter image = client.Resolve<PivotHistoryImageWriter>();
            image.Start();

            await client.Resolve<SyncTestContext>().SyncFromServer(_server, cancellationToken);
            await image.Released.WaitAsync(cancellationToken);

            // The sync moves its pivot up from the configured one to a recent block, and history starts there.
            HistoryAvailability availability = client.Resolve<HistoryAvailability>();
            ulong configuredPivot = client.Resolve<ISyncConfig>().PivotNumber;
            bool hasFloor = availability.TryGetGlobalFloor(out ulong floor);
            bool hasWatermark = availability.TryGetWatermark(out ulong watermark);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hasFloor, Is.True, "history starts at the pivot");
                Assert.That(floor, Is.GreaterThanOrEqualTo(configuredPivot));
                Assert.That(hasWatermark, Is.True);
                Assert.That(watermark, Is.GreaterThanOrEqualTo(floor));
                Assert.That(availability.TryGetPivotImageBlock(out ulong imageBlock) && imageBlock <= floor, Is.True);
                Assert.That(availability.TryGetPendingPivotImage(out _), Is.False, "a complete image leaves no pending record");
            }

            HistoryWalkVerificationCoordinator walk = client.Resolve<HistoryWalkVerificationCoordinator>();
            walk.Start();
            while (walk.LastVerdict is null) await Task.Delay(100, cancellationToken);

            HistoryWalkVerdict verdict = walk.LastVerdict;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(verdict.Mismatches, Is.Empty);
                Assert.That(verdict.Verified, Is.True);
                Assert.That(verdict.BlocksCompared, Is.GreaterThan(0UL));
            }
        });
    }

    // Stress reproducer for SnapSync Windows flake — run manually; see PR #11443 for context.
    [Test, Explicit("Stress reproducer for SnapSync Windows flake — run manually")]
    [TestCaseSource(nameof(StressIterations))]
    public async Task SnapSync_StressRepro(int iteration)
    {
        if (dbMode != DbMode.Flat) Assert.Ignore("Stress repro only targets the Flat dbMode where the flake was observed");
        _ = iteration; // index is purely to give NUnit a unique case per attempt

        await RunWithTimeout(SnapSyncTestTimeout, RunSnapSyncOnce);
    }

    private async Task RunSnapSyncOnce(CancellationToken cancellationToken)
    {
        PrivateKey clientKey = TestItem.PrivateKeyD;
        await using IContainer client = await CreateNode(clientKey, async (cfg, spec) =>
        {
            SyncConfig syncConfig = (SyncConfig)cfg.GetConfig<ISyncConfig>();
            syncConfig.FastSync = true;
            syncConfig.SnapSync = true;

            await SetPivot(syncConfig, cancellationToken);

            ConfigureLocalNetwork(cfg, AllocatePort());
        });

        SyncTestContext clientContext = client.Resolve<SyncTestContext>();
        await clientContext.SyncFromServer(_server, cancellationToken);
        clientContext.VerifyDeployedCodeWith(_server, cancellationToken);
    }

    private const int StressIterationCount = 30;
    private static IEnumerable<int> StressIterations() => Enumerable.Range(0, StressIterationCount);

    [Test]
    public async Task Cancellation_diagnostic_survives_cleanup([Values] bool serverSetup, [Values] bool failDisposal)
    {
        if (!isPostMerge || dbMode != DbMode.Default)
            Assert.Ignore("Timeout diagnostics are exercised on the default post-merge fixture.");

        using StringWriter output = new();
        TextWriter previousError = Console.Error;
        try
        {
            Console.SetError(output);
            await Assert.ThrowsAsync(failDisposal ? typeof(InvalidOperationException) : typeof(OperationCanceledException), async () =>
            {
                await using (new TimeoutTestCleanup(failDisposal))
                {
                    CancellationToken token = new(canceled: true);
                    if (serverSetup)
                        await StartServerAndBuildStorageChain(_server, 1, token, "Diagnostic server");
                    else
                        await _server.Resolve<SyncTestContext>().SyncFromServer(_server, token);
                }
            });
        }
        finally
        {
            Console.SetError(previousError);
        }

        string diagnostic = output.ToString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostic, Does.Contain(serverSetup ? "Diagnostic server: starting block processing" : "starting client network"));
            Assert.That(diagnostic, Does.Contain("Mode "));
            Assert.That(diagnostic, Does.Contain($"head {ChainLength}"));
            Assert.That(diagnostic, Does.Contain("pivot "));
            Assert.That(diagnostic, Does.Contain("lowest inserted header "));
            Assert.That(diagnostic, Does.Contain("body "));
            Assert.That(diagnostic, Does.Contain("receipt "));
            Assert.That(diagnostic, Does.Contain("block access list "));
        }
    }

    private sealed class TimeoutTestCleanup(bool failDisposal) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => failDisposal
            ? throw new InvalidOperationException("Simulated container disposal failure.")
            : ValueTask.CompletedTask;
    }

    [Test]
    [Category("Flaky"), Retry(2)]
    public async Task FastSync_downloads_block_access_lists_over_eth71()
    {
        if (!isPostMerge || dbMode != DbMode.Default)
        {
            Assert.Ignore("BAL sync regression is only executed for the default post-merge fixture.");
        }

        await RunWithTimeout(BalSyncTestTimeout, async cancellationToken =>
        {
            PrivateKey serverKey = TestItem.PrivateKeyE;
            await using IContainer server = await CreateNode(serverKey, (cfg, spec) =>
            {
                EnableBlockAccessListsFromGenesis(spec);
                ConfigureLocalNetwork(cfg, AllocatePort());
                return Task.CompletedTask;
            }, serverKey);

            await StartServerAndBuildStorageChain(server, BalSyncChainLength, cancellationToken, "BAL sync server");

            IBlockTree serverBlockTree = server.Resolve<IBlockTree>();
            Assert.That(serverBlockTree.Head!.Number, Is.EqualTo(BalSyncChainLength));

            IBlockAccessListStore serverBalStore = server.Resolve<IBlockAccessListStore>();
            using (MemoryManager<byte>? serverBal = serverBalStore.GetRlp(1, serverBlockTree.FindBlock(1)!.Hash!))
            {
                Assert.That(serverBal, Is.Not.Null);
            }

            ulong syncPivotNumber = 0;
            PrivateKey clientKey = TestItem.PrivateKeyF;
            await using IContainer client = await CreateNode(clientKey, async (cfg, spec) =>
            {
                EnableBlockAccessListsFromGenesis(spec);

                SyncConfig syncConfig = (SyncConfig)cfg.GetConfig<ISyncConfig>();
                syncConfig.FastSync = true;
                syncConfig.SnapSync = true;

                await SetPivot(server, syncConfig, cancellationToken, HeadPivotDistance);
                syncPivotNumber = syncConfig.PivotNumber;

                ConfigureLocalNetwork(cfg, AllocatePort());
            }, serverKey);

            Assert.That(syncPivotNumber, Is.GreaterThan(1));
            TestContext.Progress.WriteLine($"BAL sync test: head {BalSyncChainLength}, pivot {syncPivotNumber}.");

            await client.Resolve<SyncTestContext>().SyncFromServerAndVerifyAccessLists(server, syncPivotNumber, cancellationToken);
            Assert.That(client.Resolve<ISyncPointers>().LowestInsertedBlockAccessListBlockNumber, Is.LessThanOrEqualTo(1));
        });
    }

    /// <summary>A node that has a block but not its EIP-8141 dependency proof, as one wiped and syncing has, fetches the
    /// proof over eth/74 and processes the block.</summary>
    [Test]
    [Category("Flaky"), Retry(2)]
    public async Task FullSync_fetches_dependency_proofs_over_eth74()
    {
        if (!isPostMerge || dbMode is not DbMode.Default)
        {
            Assert.Ignore("Dependency proof sync is covered on the post-merge default fixture.");
        }

        await RunWithTimeout(TestTimeout, async cancellationToken =>
        {
            PrivateKey serverKey = TestItem.PrivateKeyE;
            Task Configure(IConfigProvider cfg, ChainSpec spec)
            {
                EnableFrameTransactionsFromGenesis(spec);
                ConfigureLocalNetwork(cfg, AllocatePort());
                return Task.CompletedTask;
            }

            await using IContainer server = await CreateNode(serverKey, Configure, serverKey);
            SyncTestContext serverCtx = server.Resolve<SyncTestContext>();
            await serverCtx.StartBlockProcessing(cancellationToken);
            ISpecProvider specProvider = server.Resolve<ISpecProvider>();
            IBlockTree serverTree = server.Resolve<IBlockTree>();
            List<BlockHeader> headers = [];
            for (ulong nonce = 0; nonce < 3; nonce++)
            {
                Transaction tx = new()
                {
                    Type = TxType.FrameTx,
                    ChainId = specProvider.ChainId,
                    Nonce = nonce,
                    SenderAddress = serverKey.Address,
                    Frames = [FrameTxTestFrames.Secp256k1Proof(serverKey.Address), FrameTxTestFrames.DefaultSelfVerify(proofIndex: 0, gasLimit: 60_000)],
                    GasPrice = 10.GWei,
                    DecodedMaxFeePerGas = 10.GWei,
                    MaxFee = 1.Ether,
                };
                // Only the decoder derives this, and block building prices the candidate through it.
                tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);
                FrameTxTestFrames.SignSecp256k1(tx, serverKey);
                tx.Hash = tx.CalculateHash();
                await server.Resolve<ITestEnv>().BuildBlockWithTxs([tx], cancellationToken);
                Assert.That(serverTree.Head!.Transactions, Has.Length.EqualTo(1), "precondition: the proof frame is built into a block");
                headers.Add(serverTree.Head.Header);
            }

            await serverCtx.StartNetwork(cancellationToken);
            IDependencyProofStore serverProofs = server.Resolve<IDependencyProofStore>();
            Assume.That(headers.Select(h => serverProofs.Get(h.Number, h.Hash!)), Has.All.Not.Empty, "precondition: the server holds every block's proof");

            await using IContainer client = await CreateNode(TestItem.PrivateKeyF, Configure, serverKey);
            await client.Resolve<SyncTestContext>().SyncFromServer(server, cancellationToken);

            IDependencyProofStore clientProofs = client.Resolve<IDependencyProofStore>();
            Assert.That(headers.Select(h => clientProofs.Get(h.Number, h.Hash!)), Is.EqualTo(headers.Select(h => serverProofs.Get(h.Number, h.Hash!))));
        });
    }

    [Test]
    [Category("Flaky"), Retry(2)]
    public async Task FullSync_catches_up_finalized_blocks_from_block_access_lists()
    {
        if (!isPostMerge || dbMode is not (DbMode.Default or DbMode.Flat))
        {
            Assert.Ignore("Finalized BAL catch-up is covered on the post-merge trie and flat fixtures.");
        }

        await RunWithTimeout(BalSyncTestTimeout, async cancellationToken =>
        {
            PrivateKey serverKey = TestItem.PrivateKeyE;
            await using IContainer server = await CreateNode(serverKey, (cfg, spec) =>
            {
                EnableBlockAccessListsFromGenesis(spec);
                ConfigureLocalNetwork(cfg, AllocatePort());
                return Task.CompletedTask;
            }, serverKey);
            await StartServerAndBuildStorageChain(server, BalCatchUpChainLength, cancellationToken, "BAL catch-up server", accessListEdgeCases: true);

            long reconstructedBefore = Merge.Plugin.Metrics.BalCatchUpBlocks;
            await using IContainer client = await CreateNode(TestItem.PrivateKeyF, (cfg, spec) =>
            {
                EnableBlockAccessListsFromGenesis(spec);
                cfg.GetConfig<ISyncConfig>().ReconstructFinalizedStateFromBlockAccessLists = true;
                ConfigureLocalNetwork(cfg, AllocatePort());
                return Task.CompletedTask;
            }, serverKey);
            List<ulong> incompleteReceipts = [];
            client.Resolve<IMainProcessingContext>().BranchProcessor.BlockProcessed += (_, args) =>
            {
                if (args.TxReceipts.Length != args.Block.Transactions.Length) lock (incompleteReceipts) incompleteReceipts.Add(args.Block.Number);
            };
            Dictionary<ulong, int> canonicalNotifications = [];
            client.Resolve<IReceiptMonitor>().ReceiptsInserted += (_, args) =>
            {
                if (args.WasRemoved || args.TxReceipts.Length == 0) return;
                lock (canonicalNotifications) canonicalNotifications[args.BlockHeader.Number] = canonicalNotifications.GetValueOrDefault(args.BlockHeader.Number) + 1;
            };

            // Blocks up to the finalized one are applied from their access lists and the rest execute, so matching
            // the executing server on blocks, receipts, transaction lookups, access lists and state shows nothing is lost.
            // A wrong application only falls back to execution, so every finalized block must also be reconstructed.
            ulong finalized = await client.Resolve<SyncTestContext>().SyncFromServerAndVerifyEverything(server, cancellationToken);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Merge.Plugin.Metrics.BalCatchUpBlocks - reconstructedBefore, Is.EqualTo((long)finalized),
                    "Finalized blocks that fell back to execution.");
                Assert.That(incompleteReceipts, Is.Empty, "Blocks published to processing subscribers without their receipts.");
                Assert.That(Enumerable.Range(1, (int)finalized).Where(n => canonicalNotifications.GetValueOrDefault((ulong)n) != 1), Is.Empty,
                    "Finalized blocks whose receipts were not announced as canonical exactly once.");
            }
        });
    }

    [Test]
    [Category("Flaky"), Retry(2)]
    public async Task SnapSync_HalfPathServer_HashClient()
    {
        if (dbMode != DbMode.Default) Assert.Ignore("This test only runs on the Default (HalfPath) server fixture");

        await RunWithTimeout(TestTimeout, async cancellationToken =>
        {
            PrivateKey clientKey = TestItem.PrivateKeyD;
            await using IContainer client = await CreateNode(clientKey, async (cfg, spec) =>
            {
                SyncConfig syncConfig = (SyncConfig)cfg.GetConfig<ISyncConfig>();
                syncConfig.FastSync = true;
                syncConfig.SnapSync = true;

                await SetPivot(syncConfig, cancellationToken);

                INetworkConfig networkConfig = cfg.GetConfig<INetworkConfig>();
                networkConfig.P2PPort = AllocatePort();
                networkConfig.FilterPeersByRecentIp = false;
                networkConfig.FilterDiscoveryNodesByRecentIp = false;
            }, DbMode.Hash);

            SyncTestContext clientContext = client.Resolve<SyncTestContext>();
            await clientContext.SyncFromServer(_server, cancellationToken);
            clientContext.VerifyDeployedCodeWith(_server, cancellationToken);
        });
    }

    [Test]
    [Category("Flaky"), Retry(2)]
    public async Task FastSync_skips_pre_eip7928_block_access_lists_over_eth71()
    {
        if (!isPostMerge || dbMode != DbMode.Default)
        {
            Assert.Ignore("BAL sync regression is only executed for the default post-merge fixture.");
        }

        await RunWithTimeout(BalSyncTestTimeout, async cancellationToken =>
        {
            PrivateKey serverKey = TestItem.PrivateKeyE;
            await using IContainer server = await CreateNode(serverKey, (cfg, spec) =>
            {
                EnableBlockAccessListsAtBlock(spec, PartialBalActivationBlock);
                ConfigureLocalNetwork(cfg, AllocatePort());
                return Task.CompletedTask;
            }, serverKey);

            await StartServerAndBuildStorageChain(server, PartialBalSyncChainLength, cancellationToken, "Partial BAL sync server");

            IBlockTree serverBlockTree = server.Resolve<IBlockTree>();
            Assert.That(serverBlockTree.Head!.Number, Is.EqualTo(PartialBalSyncChainLength));

            IBlockAccessListStore serverBalStore = server.Resolve<IBlockAccessListStore>();
            Block lastPreActivationBlock = serverBlockTree.FindBlock(PartialBalActivationBlock - 1)!;
            Block firstActivatedBlock = serverBlockTree.FindBlock(PartialBalActivationBlock)!;
            Assert.That(lastPreActivationBlock.Header.BlockAccessListHash, Is.Null);
            using (MemoryManager<byte>? preActivationBal = serverBalStore.GetRlp(lastPreActivationBlock.Number, lastPreActivationBlock.Hash!))
            {
                Assert.That(preActivationBal, Is.Null);
            }
            Assert.That(firstActivatedBlock.Header.BlockAccessListHash, Is.Not.Null);
            using (MemoryManager<byte>? firstActivatedBal = serverBalStore.GetRlp(firstActivatedBlock.Number, firstActivatedBlock.Hash!))
            {
                Assert.That(firstActivatedBal, Is.Not.Null);
            }

            ulong syncPivotNumber = 0;
            PrivateKey clientKey = TestItem.PrivateKeyF;
            await using IContainer client = await CreateNode(clientKey, async (cfg, spec) =>
            {
                EnableBlockAccessListsAtBlock(spec, PartialBalActivationBlock);

                SyncConfig syncConfig = (SyncConfig)cfg.GetConfig<ISyncConfig>();
                syncConfig.FastSync = true;
                syncConfig.SnapSync = true;

                await SetPivot(server, syncConfig, cancellationToken, PartialBalSyncHeadPivotDistance);
                syncPivotNumber = syncConfig.PivotNumber;

                ConfigureLocalNetwork(cfg, AllocatePort());
            }, serverKey);

            Assert.That(syncPivotNumber, Is.GreaterThan(PartialBalActivationBlock));
            TestContext.Progress.WriteLine($"Partial BAL sync test: head {PartialBalSyncChainLength}, pivot {syncPivotNumber}, activation {PartialBalActivationBlock}.");

            await client.Resolve<SyncTestContext>().SyncFromServerAndVerifyAccessLists(server, syncPivotNumber, cancellationToken);
            Assert.That(client.Resolve<ISyncPointers>().LowestInsertedBlockAccessListBlockNumber, Is.InRange(PartialBalActivationBlock - 2, PartialBalActivationBlock - 1));
        });
    }

    // Post and pre merge have slightly different operation for these.
    private interface ITestEnv
    {
        Task BuildBlockWithTxs(Transaction[] transactions, CancellationToken cancellation);
        Task SyncUntilFinished(IContainer server, CancellationToken cancellationToken, ulong finalizedDistanceFromHead);
        Task WaitForSyncMode(Func<SyncMode, bool> modeCheck, CancellationToken cancellationToken);
    }

    private class PreMergeTestEnv(
        IBlockTree blockTree,
        ITxPool txPool,
        ManualTimestamper timestamper,
        IManualBlockProductionTrigger manualBlockProductionTrigger,
        ISyncModeSelector syncModeSelector
    ) : ITestEnv
    {
        public virtual async Task BuildBlockWithTxs(Transaction[] transactions, CancellationToken cancellation)
        {
            Task newBlockTask = blockTree.WaitForNewBlock(cancellation);

            AcceptTxResult[] txResults = transactions.Select(t => txPool.SubmitTx(t, TxHandlingOptions.None)).ToArray();
            foreach (AcceptTxResult acceptTxResult in txResults)
            {
                Assert.That(acceptTxResult, Is.EqualTo(AcceptTxResult.Accepted));
            }

            timestamper.Add(TimeSpan.FromSeconds(1));
            try
            {
                Assert.That(await manualBlockProductionTrigger.BuildBlock(), Is.Not.Null);
                await newBlockTask;
            }
            catch (Exception e)
            {
                Assert.Fail($"Error building block. Head: {blockTree.Head?.Header?.ToString(BlockHeader.Format.Short)}, {e}");
            }
        }


        public virtual async Task SyncUntilFinished(IContainer server, CancellationToken cancellationToken, ulong finalizedDistanceFromHead)
        {
            await WaitForSyncFinished(cancellationToken);

            // Wait until head match
            BlockHeader serverHead = server.Resolve<IBlockTree>().Head?.Header!;
            if (blockTree.Head?.Number != serverHead?.Number)
            {
                await Wait.ForEventCondition<BlockReplacementEventArgs>(
                    cancellationToken,
                    (h) => blockTree.BlockAddedToMain += h,
                    (h) => blockTree.BlockAddedToMain -= h,
                    (e) => e.Block.Number == serverHead?.Number);
            }

            // The head can arrive before state range healing completes; final trie verification
            // needs the state/snap runner to leave StateNodes after the head has been imported.
            await WaitForSyncFinished(cancellationToken);
        }

        public Task WaitForSyncMode(Func<SyncMode, bool> modeCheck, CancellationToken cancellationToken) =>
            syncModeSelector.WaitUntilMode(modeCheck, cancellationToken);

        private Task WaitForSyncFinished(CancellationToken cancellationToken) =>
            WaitForSyncMode(static mode => mode is SyncMode.WaitingForBlock or SyncMode.None or SyncMode.Full, cancellationToken);
    }

    private class PostMergeTestEnv(
        IBlockTree blockTree,
        ITxPool txPool,
        ManualTimestamper timestamper,
        IPayloadPreparationService payloadPreparationService,
        IBlockCacheService blockCacheService,
        IMergeSyncController mergeSyncController,
        ISyncConfig syncConfig,
        ITestEnv preMergeTestEnv
    ) : ITestEnv
    {
        public async Task BuildBlockWithTxs(Transaction[] transactions, CancellationToken cancellation)
        {
            Task newBlockTask = blockTree.WaitForNewBlock(cancellation);

            AcceptTxResult[] txResults = transactions.Select(t => txPool.SubmitTx(t, TxHandlingOptions.None)).ToArray();
            foreach (AcceptTxResult acceptTxResult in txResults)
            {
                Assert.That(acceptTxResult, Is.EqualTo(AcceptTxResult.Accepted));
            }
            timestamper.Add(TimeSpan.FromSeconds(1));

            string? payloadId = payloadPreparationService.StartPreparingPayload(blockTree.Head?.Header!, new PayloadAttributes()
            {
                PrevRandao = Hash256.Zero,
                SuggestedFeeRecipient = TestItem.AddressA,
                Withdrawals = [],
                ParentBeaconBlockRoot = Hash256.Zero,
                Timestamp = (ulong)timestamper.UtcNow.Subtract(new DateTime(1970, 1, 1)).TotalSeconds
            });
            Assert.That(payloadId, Is.Not.Null.And.Not.Empty);

            IBlockProductionContext? blockProductionContext = await payloadPreparationService.GetPayload(payloadId!, skipCancel: true);
            Assert.That(blockProductionContext, Is.Not.Null);
#pragma warning disable NUnit2045 // The assertions sequence an asynchronous state transition or wait prerequisite with dependent state checks; preserve fail-fast ordering.
            Assert.That(blockProductionContext!.CurrentBestBlock, Is.Not.Null);
#pragma warning restore NUnit2045

            Assert.That(await blockTree.SuggestBlockAsync(blockProductionContext.CurrentBestBlock!), Is.EqualTo(AddBlockResult.Added));

            await newBlockTask;
        }

        public async Task SyncUntilFinished(IContainer server, CancellationToken cancellationToken, ulong finalizedDistanceFromHead)
        {
            IBlockTree otherBlockTree = server.Resolve<IBlockTree>();
            ulong finalizedBlockNumber = otherBlockTree.Head!.Number.SaturatingSub(finalizedDistanceFromHead);
            Block finalizedBlock = otherBlockTree.FindBlock(finalizedBlockNumber)!;
            Block headBlock = otherBlockTree.Head!;
            blockCacheService.TryAddBlock(finalizedBlock);
            blockCacheService.TryAddBlock(headBlock);
            blockCacheService.FinalizedHash = finalizedBlock.Hash!;

            // In fast sync the starting pivot is resolved from the finalized block (before the sync mode
            // selector starts); wait for that before kicking off beacon header sync. Full sync keeps the
            // config pivot and never resolves a fresh one, so there is nothing to wait for.
            if (syncConfig.FastSync)
            {
                while (blockTree.SyncPivot.BlockHash != finalizedBlock.Hash)
                {
                    await Task.Delay(50, cancellationToken);
                }
            }
            mergeSyncController.InitBeaconHeaderSync(headBlock.Header);

            await preMergeTestEnv.SyncUntilFinished(server, cancellationToken, finalizedDistanceFromHead);
        }

        public Task WaitForSyncMode(Func<SyncMode, bool> modeCheck, CancellationToken cancellationToken) =>
            preMergeTestEnv.WaitForSyncMode(modeCheck, cancellationToken);
    }

    private class SyncTestContext(
        [KeyFilter(TestEnvironmentModule.NodeKey)] PrivateKey nodeKey,
        ISpecProvider specProvider,
        IEthereumEcdsa ecdsa,
        IBlockTree blockTree,
        IBlockAccessListStore blockAccessListStore,
        IReceiptStorage receiptStorage,
        IBlockProcessingQueue blockProcessingQueue,
        ITestEnv testEnv,
        ISyncPointers syncPointers,
        ISyncModeSelector syncModeSelector,
        IRlpxHost rlpxHost,
        IWorldStateManager worldStateManager,
        [KeyFilter(DbNames.Code)] IDb codeDb,
        PseudoNethermindRunner runner,
        ImmediateDisconnectFailure immediateDisconnectFailure,
        BlockProcessorExceptionDetector blockProcessorExceptionDetector)
    {
        // These check is really slow (it doubles the test time) so its disabled by default.
        private const bool CheckBlocksAndReceiptsContent = false;
        private const bool VerifyTrieOnFinished = false;
        private const int DeployEveryNBlocks = 10;
        private const ulong DefaultFinalizedDistanceFromHead = 250;

        private readonly BlockDecoder _blockDecoder = new();
        private readonly ReceiptsMessageSerializer _receiptsMessageSerializer = new(specProvider);

        // Track deployed contracts for storage testing
        private readonly List<Address> _deployedContracts = [];
        private readonly Random _random = new(42); // Fixed seed for reproducibility

        // Runtime code: SLOAD slot 0, ADD 1, SSTORE to slot 0
        private readonly byte[] _runtimeCode = Prepare.EvmCode
            .PushData(0)              // slot 0
            .Op(Instruction.SLOAD)    // load current value
            .PushData(1)              // value to add
            .Op(Instruction.ADD)      // add 1
            .PushData(0)              // slot 0
            .Op(Instruction.SSTORE)   // store incremented value
            .Op(Instruction.STOP)
            .Done;

        // Initcode: set initial value in slot 0, then return runtime code
        private byte[]? _initCode;
        private byte[] InitCode => _initCode ??= Prepare.EvmCode
            .PushData(1)              // initial value
            .PushData(0)              // slot 0
            .Op(Instruction.SSTORE)   // set initial storage
            .ForInitOf(_runtimeCode)  // return runtime code
            .Done;

        public Task StartBlockProcessing(CancellationToken cancellationToken) =>
            runner.StartBlockProcessing(cancellationToken);

        public Task StartNetwork(CancellationToken cancellationToken) =>
            runner.StartNetwork(cancellationToken);

        private async Task ConnectTo(IContainer server, CancellationToken cancellationToken)
        {
            IEnode serverEnode = server.Resolve<IEnode>();
            Node serverNode = new(serverEnode.PublicKey, new IPEndPoint(serverEnode.HostIp, serverEnode.Port));
            if (!await rlpxHost.ConnectAsync(serverNode, cancellationToken))
            {
                throw new NetworkingException($"Failed to connect to {serverNode:s}", NetworkExceptionType.TargetUnreachable);
            }
        }

        private readonly Dictionary<Address, ulong> _nonces = [];

        public async Task BuildBlockWithCode(byte[][] codes, CancellationToken cancellation)
        {
            // 1 000 000 000
            ulong gasLimit = 1_000_000;

            _nonces.TryGetValue(nodeKey.Address, out ulong currentNonce);
            IReleaseSpec spec = specProvider.GetSpec((blockTree.Head?.Number ?? 0UL) + 1UL, null);
            Transaction[] txs = codes.Select((byteCode) => Build.A.Transaction
                    .WithCode(byteCode)
                    .WithNonce(currentNonce++)
                    .WithGasLimit(gasLimit)
                    .WithGasPrice(10.GWei)
                    .SignedAndResolved(ecdsa, nodeKey, spec.IsEip155Enabled).TestObject)
                .ToArray();
            _nonces[nodeKey.Address] = currentNonce;
            await testEnv.BuildBlockWithTxs(txs, cancellation);
        }

        public async Task BuildBlockWithStorage(int blockNumber, CancellationToken cancellation)
        {
            ulong gasLimit = 200_000;

            _nonces.TryGetValue(nodeKey.Address, out ulong currentNonce);
            IReleaseSpec spec = specProvider.GetSpec((blockTree.Head?.Number ?? 0UL) + 1UL, null);

            Transaction tx;

            if (blockNumber % DeployEveryNBlocks == 0 || _deployedContracts.Count == 0)
            {
                // Deploy new contract
                tx = Build.A.Transaction
                    .WithCode(InitCode)
                    .WithNonce(currentNonce++)
                    .WithGasLimit(gasLimit)
                    .WithGasPrice(10.GWei)
                    .SignedAndResolved(ecdsa, nodeKey, spec.IsEip155Enabled).TestObject;

                // Calculate deployed address and track it
                Address deployedAddress = ContractAddress.From(nodeKey.Address, currentNonce - 1);
                _deployedContracts.Add(deployedAddress);
            }
            else
            {
                // Call random existing contract
                Address target = _deployedContracts[_random.Next(_deployedContracts.Count)];
                tx = Build.A.Transaction
                    .WithTo(target)
                    .WithData([])
                    .WithNonce(currentNonce++)
                    .WithGasLimit(gasLimit)
                    .WithGasPrice(10.GWei)
                    .SignedAndResolved(ecdsa, nodeKey, spec.IsEip155Enabled).TestObject;
            }

            _nonces[nodeKey.Address] = currentNonce;
            await testEnv.BuildBlockWithTxs([tx], cancellation);
        }

        private readonly List<Address> _clearers = [];
        private PrivateKey? _delegatedAuthority;

        // Init: slot 0 = 1. Runtime: slot 0 = 0.
        private byte[]? _clearerInitCode;
        private byte[] ClearerInitCode => _clearerInitCode ??= Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.SSTORE)
            .ForInitOf(Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done)
            .Done;

        private static readonly byte[] SelfDestructInitCode = Prepare.EvmCode.Op(Instruction.CALLER).Op(Instruction.SELFDESTRUCT).Done;

        /// <summary>Builds a block whose access list covers state transitions a naive post-state writer gets wrong.</summary>
        /// <remarks>
        /// Account creation by transfer, a touch of a missing account, a contract created and destroyed in one
        /// transaction, a slot cleared to zero, an EIP-7702 delegation set and later cleared, and a reverted call.
        /// </remarks>
        public async Task BuildBlockWithAccessListEdgeCases(int blockNumber, CancellationToken cancellation)
        {
            IReleaseSpec spec = specProvider.GetSpec((blockTree.Head?.Number ?? 0UL) + 1UL, null);
            _nonces.TryGetValue(nodeKey.Address, out ulong nonce);
            Address freshAddress(string salt) => new(Keccak.Compute($"{salt}-{blockNumber}").Bytes[..Address.Size]);
            Transaction Sign(TransactionBuilder<Transaction> builder) =>
                builder.WithNonce(nonce++).WithChainId(specProvider.ChainId).SignedAndResolved(ecdsa, nodeKey, spec.IsEip155Enabled).TestObject;
            TransactionBuilder<Transaction> Legacy(ulong gasLimit) => Build.A.Transaction.WithGasLimit(gasLimit).WithGasPrice(10.GWei);

            List<Transaction> txs =
            [
                Sign(Legacy(21_000).WithTo(freshAddress("funded")).WithValue(1)),
                Sign(Legacy(21_000).WithTo(freshAddress("touched")).WithValue(0)),
                Sign(Legacy(100_000).WithCode(SelfDestructInitCode).WithValue(1)),
                Sign(Legacy(200_000).WithCode(ClearerInitCode)),
            ];
            _clearers.Add(ContractAddress.From(nodeKey.Address, nonce - 1));

            if (_clearers.Count > 1)
            {
                Address previousClearer = _clearers[^2];
                txs.Add(Sign(Legacy(100_000).WithTo(previousClearer)));
                txs.Add(Sign(Legacy(21_100).WithTo(previousClearer)));

                PrivateKey authority = new(Keccak.Compute($"authority-{blockNumber}").Bytes.ToArray());
                List<AuthorizationTuple> authorizations = [ecdsa.Sign(authority, specProvider.ChainId, previousClearer, 0)];
                if (_delegatedAuthority is not null) authorizations.Add(ecdsa.Sign(_delegatedAuthority, specProvider.ChainId, Address.Zero, 1));
                _delegatedAuthority = authority;
                txs.Add(Sign(Build.A.Transaction.WithType(TxType.SetCode).WithTo(freshAddress("setcode"))
                    .WithGasLimit(200_000).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(1.GWei)
                    .WithAuthorizationCode([.. authorizations])));
            }

            _nonces[nodeKey.Address] = nonce;
            await testEnv.BuildBlockWithTxs([.. txs], cancellation);
        }

        private async Task VerifyHeadWith(IContainer server, CancellationToken cancellationToken)
        {
            await blockProcessingQueue.WaitForBlockProcessing(cancellationToken);

            IBlockTree otherBlockTree = server.Resolve<IBlockTree>();

            AssertBlockEqual(blockTree.Head!, otherBlockTree.Head!);

            if (VerifyTrieOnFinished)
#pragma warning disable CS0162 // Unreachable code detected
            {
                IWorldStateManager worldStateManager = server.Resolve<IWorldStateManager>();
                Assert.That(worldStateManager.VerifyTrie(blockTree.Head!.Header, cancellationToken), Is.True);
            }
#pragma warning restore CS0162 // Unreachable code detected
        }

        private ValueTask VerifyAllBlocksAndReceipts(IContainer server, CancellationToken cancellationToken, bool checkContent = CheckBlocksAndReceiptsContent)
        {
            IBlockTree otherBlockTree = server.Resolve<IBlockTree>();
            IReceiptStorage otherReceiptStorage = server.Resolve<IReceiptStorage>();

            ulong headNumber = otherBlockTree.Head?.Number ?? 0UL;
            for (ulong i = 0; i < headNumber; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Block clientBlock = blockTree.FindBlock(i)!;
                TxReceipt[] clientReceipts = receiptStorage.Get(clientBlock);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(clientBlock, Is.Not.Null);
                    Assert.That(clientReceipts, Is.Not.Null);
                }

                if (checkContent)
                {
                    Block serverBlock = otherBlockTree.FindBlock(i)!;
                    AssertBlockEqual(clientBlock, serverBlock);
                    TxReceipt[] serverReceipts = otherReceiptStorage.Get(serverBlock);
                    AssertReceiptsEqual(clientReceipts, serverReceipts);
                    foreach (Transaction tx in clientBlock.Transactions)
                    {
                        Assert.That(receiptStorage.FindBlockHash(tx.Hash!), Is.EqualTo(clientBlock.Hash), $"Transaction lookup at block {i}.");
                    }
                }
            }

            return ValueTask.CompletedTask;
        }

        private void AssertBlockEqual(Block block1, Block block2)
        {
            using ArrayPoolSpan<byte> stream1 = _blockDecoder.EncodeToArrayPoolSpan(block1);
            using ArrayPoolSpan<byte> stream2 = _blockDecoder.EncodeToArrayPoolSpan(block2);

            Assert.That((ReadOnlySpan<byte>)stream1, Is.SequenceEqualTo((ReadOnlySpan<byte>)stream2));
        }

        private void AssertReceiptsEqual(TxReceipt[] receipts1, TxReceipt[] receipts2) =>
            // The network encoding is not the same as storage encoding.
            Assert.That(EncodeReceipts(receipts1), Is.EqualTo(EncodeReceipts(receipts2)));

        private byte[] EncodeReceipts(TxReceipt[] receipts)
        {
            TxReceipt[][] wrappedReceipts = [receipts];
            using ReceiptsMessage asReceiptsMessage = new(wrappedReceipts.ToPooledList());

            byte[] encoded = new byte[_receiptsMessageSerializer.GetLength(asReceiptsMessage)];
            _receiptsMessageSerializer.Serialize(encoded, asReceiptsMessage);
            return encoded;
        }

        public async Task SyncFromServer(IContainer server, CancellationToken cancellationToken) =>
            await ExecuteSyncFromServer(server, async (sourceServer, token) =>
            {
                await VerifyHeadWith(sourceServer, token);
                await VerifyAllBlocksAndReceipts(sourceServer, token);
            }, cancellationToken);

        /// <summary>
        /// Checks every contract the server deployed: both heads hold the account with the same code hash, and the bytes
        /// in this node's code DB hash to it. Healing can also write that code, so this does not show which phase did.
        /// </summary>
        public void VerifyDeployedCodeWith(IContainer server, CancellationToken cancellationToken)
        {
            List<Address> deployed = server.Resolve<SyncTestContext>()._deployedContracts;
            IStateReader serverState = server.Resolve<IWorldStateManager>().GlobalStateReader;
            BlockHeader serverHead = server.Resolve<IBlockTree>().Head!.Header;
            BlockHeader clientHead = blockTree.Head!.Header;

            Assert.That(deployed, Is.Not.Empty, "The server deployed no contracts to check.");
            foreach (Address address in deployed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool onServer = serverState.TryGetAccount(serverHead, address, out AccountStruct expected);
                bool onClient = worldStateManager.GlobalStateReader.TryGetAccount(clientHead, address, out AccountStruct actual);
                ValueHash256 codeHash = expected.CodeHash;
                byte[]? code = codeDb.Get(codeHash.Bytes);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(onServer && expected.HasCode, Is.True, $"Server account {address} with code.");
                    Assert.That(onClient, Is.True, $"Client account {address}.");
                    Assert.That(actual.CodeHash, Is.EqualTo(codeHash), $"Code hash of {address}.");
                    Assert.That(code, Is.Not.Null, $"Client code {codeHash} of {address}.");
                    Assert.That(ValueKeccak.Compute(code ?? []), Is.EqualTo(codeHash), $"Hash of the client code bytes of {address}.");
                }
            }
        }

        /// <summary>Syncs from the server and compares every block, receipt, transaction lookup and access list.</summary>
        /// <returns>The finalized block number the sync ran against.</returns>
        public async Task<ulong> SyncFromServerAndVerifyEverything(IContainer server, CancellationToken cancellationToken)
        {
            await ExecuteSyncFromServer(server, async (sourceServer, token) =>
            {
                await VerifyHeadWith(sourceServer, token);
                await VerifyAllBlocksAndReceipts(sourceServer, token, checkContent: true);
                await VerifyBlockAccessListsWith(sourceServer, 0, token);
            }, cancellationToken, DefaultFinalizedDistanceFromHead);
            return server.Resolve<IBlockTree>().Head!.Number - DefaultFinalizedDistanceFromHead;
        }

        public async Task SyncFromServerAndVerifyAccessLists(IContainer server, ulong syncPivotNumber, CancellationToken cancellationToken) =>
            await ExecuteSyncFromServer(server, async (sourceServer, token) =>
            {
                await VerifyHeadWith(sourceServer, token);
                await VerifyBlockAccessListsWith(sourceServer, syncPivotNumber, token);
            }, cancellationToken);

        private async Task ExecuteSyncFromServer(
            IContainer server,
            Func<IContainer, CancellationToken, Task> verification,
            CancellationToken cancellationToken,
            ulong finalizedDistanceFromHead = DefaultFinalizedDistanceFromHead)
        {
            string stage = "starting client network";
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await immediateDisconnectFailure.WatchForDisconnection(async (token) =>
                {
                    await blockProcessorExceptionDetector.WatchForFailure(async (token) =>
                    {
                        await runner.StartNetwork(token);
                        stage = "connecting to server";
                        await ConnectTo(server, token);
                        stage = "waiting for sync to finish";
                        await testEnv.SyncUntilFinished(server, token, finalizedDistanceFromHead);
                        stage = "verifying synchronized blocks, receipts or block access lists";
                        await verification(server, token);
                    }, token);
                }, cancellationToken);
                stage = "flushing state cache";
                cancellationToken.ThrowIfCancellationRequested();

                // On flat, verify trie only work with persistence
                worldStateManager.FlushCache(cancellationToken);

                stage = "verifying state trie";
                BlockHeader? head = blockTree.Head?.Header;
                Console.Error.WriteLine($"On {head?.ToString(BlockHeader.Format.Short)}");
                bool stateVerified = worldStateManager.VerifyTrie(head!, cancellationToken);
                Assert.That(stateVerified, Is.True);
            }
            catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
            {
                throw ReportTimeout(stage, e, cancellationToken);
            }
        }

        public OperationCanceledException ReportTimeout(string stage, OperationCanceledException exception, CancellationToken cancellationToken)
        {
            string message = $"Test cancelled during {stage}. Mode {syncModeSelector.Current.ToFlagsString()}, " +
                $"head {Describe(blockTree.Head?.Number)}, pivot {blockTree.SyncPivot.BlockNumber}, " +
                $"lowest inserted header {Describe(blockTree.LowestInsertedHeader?.Number)}, " +
                $"body {Describe(syncPointers.LowestInsertedBodyNumber)}, " +
                $"receipt {Describe(syncPointers.LowestInsertedReceiptBlockNumber)}, " +
                $"block access list {Describe(syncPointers.LowestInsertedBlockAccessListBlockNumber)}.";
            // Emit before disposal can replace the exception or NUnit Retry can discard the attempt's result.
            Console.Error.WriteLine(message);
            return new OperationCanceledException(message, exception, cancellationToken);

            static string Describe(ulong? pointer) => pointer?.ToString() ?? "none";
        }

        private Task VerifyBlockAccessListsWith(IContainer server, ulong syncPivotNumber, CancellationToken cancellationToken)
        {
            IBlockTree sourceBlockTree = server.Resolve<IBlockTree>();
            IBlockAccessListStore sourceBlockAccessListStore = server.Resolve<IBlockAccessListStore>();
            ulong sourceHeadNumber = sourceBlockTree.Head!.Number;

            TestContext.Progress.WriteLine($"BAL sync verification: comparing BAL presence and exact BAL blobs for blocks 1-{sourceHeadNumber}. Pivot {syncPivotNumber}.");
            for (ulong blockNumber = 1; blockNumber <= sourceHeadNumber; blockNumber++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CompareBlockAccessList(blockNumber);

                if (blockNumber % BalSyncVerificationProgressInterval == 0 || blockNumber == sourceHeadNumber)
                {
                    TestContext.Progress.WriteLine($"BAL sync verification: compared {blockNumber}/{sourceHeadNumber} BALs.");
                }
            }

            TestContext.Progress.WriteLine($"BAL sync verification: BALs matched through head {sourceHeadNumber}.");
            return Task.CompletedTask;

            void CompareBlockAccessList(ulong blockNumber)
            {
                Block sourceBlock = sourceBlockTree.FindBlock(blockNumber)!;
                Block syncedBlock = blockTree.FindBlock(blockNumber)!;

                byte[]? sourceBal = GetBlockAccessListRlp(sourceBlockAccessListStore, sourceBlock.Number, sourceBlock.Hash!);
                byte[]? syncedBal = GetBlockAccessListRlp(blockAccessListStore, syncedBlock.Number, syncedBlock.Hash!);
                bool balEnabled = sourceBlock.Header.BlockAccessListHash is not null;

                if (!balEnabled)
                {
                    if (sourceBal is not null || syncedBal is not null)
                    {
                        TestContext.Progress.WriteLine(
                            $"BAL debug block {blockNumber}: sourceBal={(sourceBal is null ? "null" : sourceBal.Length)}, " +
                            $"syncedBal={(syncedBal is null ? "null" : syncedBal.Length)}, " +
                            $"sourceBalHash={sourceBlock.Header.BlockAccessListHash}, " +
                            $"syncedBalHash={syncedBlock.Header.BlockAccessListHash}");
                    }

                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(sourceBal, Is.Null, $"Source BAL should be absent before EIP-7928 at block {blockNumber}.");
                        Assert.That(syncedBal, Is.Null, $"Synced BAL should be absent before EIP-7928 at block {blockNumber}.");
                        Assert.That(syncedBlock.Header.BlockAccessListHash, Is.Null, $"BAL hash should be absent before EIP-7928 at block {blockNumber}.");
                    }
                    return;
                }

                if (sourceBal is null || syncedBal is null)
                {
                    TestContext.Progress.WriteLine(
                        $"BAL debug block {blockNumber}: sourceBal={(sourceBal is null ? "null" : sourceBal.Length)}, " +
                        $"syncedBal={(syncedBal is null ? "null" : syncedBal.Length)}, " +
                        $"syncedEncoded={(syncedBlock.EncodedBlockAccessList is null ? "null" : syncedBlock.EncodedBlockAccessList.Length)}, " +
                        $"syncedHasStore={blockAccessListStore.Exists(syncedBlock.Number, syncedBlock.Hash!)}, " +
                        $"headerBalHash={syncedBlock.Header.BlockAccessListHash}");
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(sourceBal, Is.Not.Null, $"Source BAL missing at block {blockNumber}.");
                    Assert.That(syncedBal, Is.Not.Null, $"Synced BAL missing at block {blockNumber}.");
                }
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(syncedBal, Is.EqualTo(sourceBal), $"BAL mismatch at block {blockNumber}.");
                    Assert.That(new Hash256(ValueKeccak.Compute(syncedBal!).Bytes), Is.EqualTo(syncedBlock.Header.BlockAccessListHash),
                        $"BAL hash mismatch at block {blockNumber}.");
                }
            }
        }

        private static byte[]? GetBlockAccessListRlp(IBlockAccessListStore blockAccessListStore, ulong blockNumber, Hash256 blockHash)
        {
            using MemoryManager<byte>? rlp = blockAccessListStore.GetRlp(blockNumber, blockHash);
            return rlp?.Memory.ToArray();
        }
    }

    // For failing test when disconnect is disconnected. Make test fail faster instead of waiting for timeout.
    private class ImmediateDisconnectFailure : IDisconnectsAnalyzer
    {
        private string? DisconnectFailure = null;
        private readonly CancellationTokenSource _cts = new();

        public void ReportDisconnect(DisconnectReason reason, DisconnectType type, string? details)
        {
            DisconnectFailure = $"{reason} {details}";
            _cts.Cancel();
        }

        public async Task WatchForDisconnection(Func<CancellationToken, Task> act, CancellationToken cancellationToken)
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
            try
            {
                await act(cts.Token);
                if (DisconnectFailure is not null) Assert.Fail($"Disconnect detected. {DisconnectFailure}");
            }
            catch (OperationCanceledException)
            {
                if (DisconnectFailure is null) throw; // Timeout without disconnect
                Assert.Fail($"Disconnect detected. {DisconnectFailure}");
            }
        }
    }

    internal class BlockProcessorExceptionDetector
    {
        internal static void Configure(ContainerBuilder builder) =>
            builder.AddSingleton<BlockProcessorExceptionDetector>()
                .AddDecorator<IBlockProcessor, BlockProcessorInterceptor>();

        private Exception? BlockProcessingFailure;
        private CancellationTokenSource _cts = new();

        private void ReportException(Exception exception)
        {
            BlockProcessingFailure = exception;
            _cts.Cancel();
        }


        public async Task WatchForFailure(Func<CancellationToken, Task> act, CancellationToken cancellationToken)
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
            try
            {
                await act(cts.Token);
                if (BlockProcessingFailure is not null) Assert.Fail($"Block processing failure detected. {BlockProcessingFailure}");
            }
            catch (OperationCanceledException)
            {
                if (BlockProcessingFailure is null) throw; // Timeout without disconnect
                Assert.Fail($"Block processing failure detected. {BlockProcessingFailure}");
            }
        }

        internal class BlockProcessorInterceptor(
            IBlockProcessor blockProcessor,
            BlockProcessorExceptionDetector blockProcessorExceptionDetector) : IBlockProcessor
        {
            public event Action<Block>? TransactionsExecuted
            {
                add => blockProcessor.TransactionsExecuted += value;
                remove => blockProcessor.TransactionsExecuted -= value;
            }

            public (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options,
                IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token = default)
            {
                try
                {
                    return blockProcessor.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
                }
                catch (Exception ex)
                {
                    blockProcessorExceptionDetector.ReportException(ex);
                    throw;
                }
            }
        }
    }
}
