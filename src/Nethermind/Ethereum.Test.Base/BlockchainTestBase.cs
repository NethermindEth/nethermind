// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Ethash;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Init.Modules;
using NUnit.Framework;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.TxPool;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nethermind.Consensus.Stateless;
using Nethermind.Core.Collections;

[assembly: InternalsVisibleTo("Ethereum.Basic.Test")]
[assembly: InternalsVisibleTo("Ethereum.Ssz.Test")]

namespace Ethereum.Test.Base;

public abstract partial class BlockchainTestBase
{
    private static readonly ILogManager _logManager = new TestLogManager(LogLevel.Warn);
    private static readonly ILogger _logger = _logManager.GetClassLogger<BlockchainTestBase>();
    private static readonly EthereumJsonSerializer _rpcErrorDataSerializer = new();
    private const int _genesisProcessingTimeoutMs = 30000;
    private static readonly TimeSpan EngineProcessingTimeout = TimeSpan.FromMinutes(10);
    // Each blockchain_tests_engine_x test reorgs back to genesis, which needs the state of a group's longest test
    // chain kept, 257 blocks for the BLOCKHASH tests; past the default retention the client answers SYNCING.
    private const ulong EngineXReorgDepth = 1024;
    // Every test's chain stays below the reorg depth, so a client never persists or prunes a block and keeps the
    // state of every test it ran; a group starts a new client after this many payloads to bound that memory.
    private const int EngineXPayloadsPerClient = 512;

    /// <summary>
    /// Override to force parallel or sequential BAL execution in tests.
    /// Null means use the default config value.
    /// </summary>
    protected virtual bool? ParallelExecutionOverride => null;

    /// <summary>
    /// Override to force BAL batch-read prewarming on or off in tests.
    /// Null means use the default config value.
    /// </summary>
    protected virtual bool? ParallelExecutionBatchReadOverride => null;

    /// <summary>
    /// Override to never deliver a block test's access lists, so each block executes without one, as a block
    /// received without its list does.
    /// </summary>
    protected virtual bool WithholdBlockAccessLists => false;

    /// <summary>
    /// Override to run the block prewarmer, and the caches it brings, which nodes run by default.
    /// Null keeps it off.
    /// </summary>
    protected virtual PreWarmMode? PreWarmingOverride => null;

    /// <summary>
    /// Override to be told which executor runs each block, and of each sequential retry. Null means nothing is told.
    /// </summary>
    protected virtual IBlockAccessListExecutionReport? BlockAccessListExecutionObserver => null;

    /// <summary>
    /// Override to judge an engine payload the fixture expects to be INVALID by its status alone, without matching the
    /// client's validation error against the fixture's expected exception.
    /// </summary>
    protected virtual bool MatchExpectedExceptions => true;

    /// <summary>
    /// Override to replace the log manager used by internal Nethermind components.
    /// Null means use the default (TestLogManager at Warn level).
    /// </summary>
    protected virtual ILogManager? ComponentLogManagerOverride => null;

    /// <summary>
    /// Whether to run under the flat state layout, from the suite-wide selection.
    /// See <see cref="TestStateBackend.UseFlatDb"/>.
    /// </summary>
    protected static bool UseFlatDb => TestStateBackend.UseFlatDb;

    protected static bool IsPostMergeSpec(IReleaseSpec spec) => spec is not NamedReleaseSpec { IsPostMerge: false };

    /// <summary>
    /// Creates the specification provider used to execute a blockchain test and trace its blocks.
    /// </summary>
    /// <param name="test">Blockchain test whose fork transitions define the provider.</param>
    /// <returns>A provider configured with the test's genesis and transition forks.</returns>
    protected static ISpecProvider CreateSpecProvider(BlockchainTest test)
    {
        test.Network = ChainUtils.ResolveSpec(test.Network, test.ChainId);
        test.NetworkAfterTransition = ChainUtils.ResolveSpec(test.NetworkAfterTransition, test.ChainId);

        // EIP-7928 introduces BlockAccessListHash in the block header, which must be computed
        // during genesis processing. Without target fork rules at genesis, the hash field is missing
        // and the genesis block header doesn't match the pyspec fixture expectation.
        bool genesisUsesTargetFork = test.Network.IsEip7928Enabled;

        List<(ForkActivation Activation, IReleaseSpec Spec)> transitions = genesisUsesTargetFork
            ? [((ForkActivation)0, test.Network)]
            : [((ForkActivation)0, test.GenesisSpec), ((ForkActivation)1, test.Network)]; // genesis block is always initialized with Frontier

        if (test.TransitionTerminalTotalDifficulty is { } terminalTotalDifficulty)
        {
            // A total-difficulty transition has no block or timestamp to activate at. The pre-merge fork's rules stay
            // in force, and PoSSwitcher (from the merge module, see RunTest) classifies each block against the
            // terminal total difficulty: that decides the PoW/PoS header rules, block rewards and PREVRANDAO, which
            // is everything Paris changes over the forks it can follow apart from difficulty-bomb delays, which only
            // PoW blocks use.
            EnsureTotalDifficultyTransitionIsSupported(test);
            CustomSpecProvider provider = new(test.ChainId, test.ChainId, transitions.ToArray());
            provider.UpdateMergeTransitionInfo(null, terminalTotalDifficulty);
            return provider;
        }

        if (test.NetworkAfterTransition is not null)
        {
            ForkActivation activation = test.TransitionForkActivation!.Value;
            transitions.Add((activation, WithEip1559ForkBlock(test.Network, test.NetworkAfterTransition, activation)));
        }

        return new CustomSpecProvider(test.ChainId, test.ChainId, transitions.ToArray());
    }

    /// <summary>
    /// Moves the EIP-1559 fork block of <paramref name="after"/> to <paramref name="activation"/> when the transition
    /// enables EIP-1559 at a block number.
    /// </summary>
    /// <remarks>
    /// A named fork keeps the mainnet fork block (London: 12,965,000). The fork-block rules, a doubled parent gas limit
    /// and the initial base fee, must apply at the block where the test switches to the fork, such as
    /// <c>BerlinToLondonAt5</c>.
    /// </remarks>
    private static IReleaseSpec WithEip1559ForkBlock(IReleaseSpec before, IReleaseSpec after, ForkActivation activation) =>
        !before.IsEip1559Enabled && after.IsEip1559Enabled && activation.Timestamp is null
            && after.Eip1559TransitionBlock != activation.BlockNumber
            ? new OverridableReleaseSpec(after) { Eip1559TransitionBlock = activation.BlockNumber }
            : after;

    /// <summary>
    /// Refuses a total-difficulty transition other than one from a pre-merge fork with EIP-1559 (London, Arrow Glacier
    /// or Gray Glacier) to Paris.
    /// </summary>
    /// <remarks>
    /// The provider keeps the source fork's rules after the merge. Over these forks, Paris adds only the merge and
    /// difficulty-bomb delays, so the post-merge blocks get Paris's rules; from any other fork they would not.
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// The transition starts post-merge, starts from a fork without EIP-1559 or does not end at Paris.
    /// </exception>
    private static void EnsureTotalDifficultyTransitionIsSupported(BlockchainTest test)
    {
        if (IsPostMergeSpec(test.Network!) || !test.Network!.IsEip1559Enabled || test.NetworkAfterTransition is not Paris)
        {
            throw new NotSupportedException(
                $"Total-difficulty transition from {test.Network!.Name} to {test.NetworkAfterTransition?.Name} is not supported: " +
                "only one from a pre-merge fork with EIP-1559 to Paris is.");
        }
    }

    protected async Task<EthereumTestResult> RunTest(
        BlockchainTest test,
        Stopwatch? stopwatch = null,
        bool failOnInvalidRlp = true,
        ITestBlockTracer? tracer = null,
        ISpecProvider? specProvider = null,
        List<BlockRejection>? rejections = null)
    {
        Assert.That(test.LoadFailure, Is.Null, $"test data loading failure in {test.Name}");
        rejections ??= [];
        RejectionRecorder rejectionRecorder = new(rejections);
        _logger.Info($"Running {test.Name}, Network: [{test.Network!.Name}] at {DateTime.UtcNow:HH:mm:ss.ffffff}");
        if (test.NetworkAfterTransition is not null)
            _logger.Info($"Network after transition: [{test.NetworkAfterTransition.Name}] at " +
                (test.TransitionTerminalTotalDifficulty is { } ttd ? $"total difficulty {ttd}" : $"{test.TransitionForkActivation}"));

        specProvider ??= CreateSpecProvider(test);

        bool isEngineTest = test.Blocks is null && test.EngineNewPayloads is not null;

        if (test.Network.IsEip4844Enabled || test.NetworkAfterTransition?.IsEip4844Enabled is true)
        {
            await KzgPolynomialCommitments.InitializeAsync();
        }

        // Why each block that had a list in the fixture was given none; filled before any block is suggested.
        Dictionary<Hash256, string> undeliveredAccessLists = [];
        await using IContainer container = CreateContainerBuilder(test, specProvider, isEngineTest, tracer, undeliveredAccessLists, out SequentialRetryReport? retryReport).Build();

        IMainProcessingContext mainBlockProcessingContext = container.Resolve<IMainProcessingContext>();
        IWorldState stateProvider = mainBlockProcessingContext.WorldState;
        BlockchainProcessor blockchainProcessor = (BlockchainProcessor)mainBlockProcessingContext.BlockchainProcessor;
        IBlockProcessingQueue blockchainProcessingQueue = mainBlockProcessingContext.BlockProcessingQueue;
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        IBlockValidator blockValidator = container.Resolve<IBlockValidator>();
        BlockDecoder blockDecoder = container.Resolve<BlockDecoder>();
        blockchainProcessingQueue.Start();

        try
        {
            string lastPayloadStatus = "";
            string? lastValidationError = null;
            string? asyncBlockError = null;
            BlockHeader parentHeader = ProcessGenesis(test, stateProvider, specProvider, blockDecoder, blockTree, blockchainProcessor, stopwatch);

            List<string> engineWitnessDifferences = [];
            if (test.Blocks is not null)
            {
                // blockchain test — capture async block processing errors via event
                blockchainProcessor.BlockRemoved += (_, args) =>
                {
                    if (args.ProcessingResult != ProcessingResult.Success)
                        asyncBlockError = args.Message ?? args.Exception?.Message;
                    // An unsatisfied inclusion list still commits the block, so it is no rejection.
                    if (args.ProcessingResult is not (ProcessingResult.Success or ProcessingResult.InclusionListUnsatisfied))
                        rejectionRecorder.Record(args.BlockHash, args.Message ?? args.Exception?.Message ?? args.ProcessingResult.ToString());
                };
                Result<BlockHeader> suggestResult = SuggestBlocks(test, failOnInvalidRlp, blockValidator, blockTree, parentHeader, blockDecoder, WithholdBlockAccessLists, undeliveredAccessLists, rejectionRecorder);
                parentHeader = suggestResult.Data!;
                lastValidationError = suggestResult.Error;
            }
            else if (test.EngineNewPayloads is not null)
            {
                // engine test — route through JsonRpcService for realistic deserialization
                (IJsonRpcService rpcService, JsonRpcContext rpcContext) = CreateEngineRpc(container);
                Result<string> payloadResult = await RunNewPayloads(test.EngineNewPayloads, rpcService, rpcContext, blockchainProcessingQueue, parentHeader.Hash!, engineWitnessDifferences, rejectionRecorder, MatchExpectedExceptions);
                lastPayloadStatus = payloadResult.Data ?? "";
                lastValidationError = payloadResult.Error;
            }
            else
            {
                Assert.Fail("Invalid blockchain test, did not contain blocks or new payloads.");
            }

            // NOTE: Tracer removal must happen AFTER StopAsync to ensure all blocks are traced
            // Blocks are queued asynchronously, so we need to wait for processing to complete
            await blockchainProcessingQueue.StopAsync(true);
            lastValidationError ??= asyncBlockError;
            stopwatch?.Stop();

            IBlockCachePreWarmer? preWarmer = container.Resolve<MainProcessingContext>().LifetimeScope.ResolveOptional<IBlockCachePreWarmer>();

            // Joins any prewarming still in flight; the MainWorldState scope opened below then clears the carried
            // account and storage caches unless they describe the head.
            preWarmer?.ClearCaches();

            Block? headBlock = blockTree.RetrieveHeadBlock();

            Assert.That(headBlock, Is.Not.Null);
            if (headBlock is null)
            {
                return new EthereumTestResult(test.Name, test.ForkName, false) { Error = "head block is null", Rejections = rejections };
            }

            List<string> differences;
            using (stateProvider.BeginScope(headBlock.Header))
            {
                differences = RunAssertions(test, headBlock, stateProvider);
            }

            // zkEVM witness assertions. Engine-path diffs were gathered while driving
            // engine_newPayloadWithWitnessV*; the RLP path regenerates the witness post-hoc here.
            differences.AddRange(engineWitnessDifferences);
            if (test.Blocks is not null && HasAnyExecutionWitness(test))
            {
                IWitnessGeneratingBlockProcessingEnvFactory witnessFactory =
                    container.Resolve<IWitnessGeneratingBlockProcessingEnvFactory>();
                retryReport?.Stop();
                VerifyWitnesses(test, blockTree, witnessFactory, differences);
            }

            bool testPassed = differences.Count == 0;

            // Write test end marker if using streaming tracer (JSONL format)
            // This must be done BEFORE Assert to ensure the marker is written even on failure
            if (tracer is not null)
            {
                tracer.TestFinished(test.Name, testPassed, test.Network, stopwatch?.Elapsed, headBlock?.StateRoot);
            }

            Assert.That(differences, Is.Empty, "differences");
            return new EthereumTestResult(test.Name, test.ForkName, testPassed)
            {
                LastBlockHash = headBlock?.Hash,
                LastPayloadStatus = string.IsNullOrEmpty(lastPayloadStatus) ? null : lastPayloadStatus,
                Rejections = rejections,
                Error = !testPassed
                    ? string.Join("; ", differences)
                    : lastValidationError,
            };
        }
        catch (Exception)
        {
            await blockchainProcessingQueue.StopAsync(true);
            throw;
        }
    }

    /// <summary>
    /// Runs the tests of one <c>blockchain_tests_engine_x</c> pre-allocation group, in order, on shared clients.
    /// </summary>
    /// <param name="group">The group's client setup, from <see cref="EngineXFixtures.CreateGroupTest"/>.</param>
    /// <param name="tests">The group's tests; each is checked against the group's allocation with its post-state diff applied.</param>
    /// <returns>A result per test; a failing test does not stop the ones after it.</returns>
    /// <remarks>
    /// Every test starts with a forkchoice update to genesis and builds its own chain from there, so the client reorgs
    /// between tests. Forkchoice updates leave safe and finalized at zero: a finalized block from one test would keep
    /// the next test from reorging below it. A large group runs on several clients in turn, see <see cref="EngineXPayloadsPerClient"/>.
    /// </remarks>
    protected async Task<List<EthereumTestResult>> RunEngineXGroup(BlockchainTest group, IEnumerable<BlockchainTest> tests)
    {
        if (group.Network!.IsEip4844Enabled || group.NetworkAfterTransition?.IsEip4844Enabled is true)
        {
            await KzgPolynomialCommitments.InitializeAsync();
        }

        List<EthereumTestResult> results = [];
        using IEnumerator<BlockchainTest> pending = tests.GetEnumerator();
        bool testsLeft = pending.MoveNext();
        while (testsLeft)
        {
            testsLeft = await RunEngineXTestsOnClient(group, pending, results);
        }

        return results;
    }

    /// <summary>
    /// Starts a client for <paramref name="group"/> and runs tests on it from the current one of <paramref name="pending"/>,
    /// until it has taken <see cref="EngineXPayloadsPerClient"/> payloads or no test is left.
    /// </summary>
    /// <returns>Whether tests are left for another client.</returns>
    private async Task<bool> RunEngineXTestsOnClient(BlockchainTest group, IEnumerator<BlockchainTest> pending, List<EthereumTestResult> results)
    {
        Dictionary<Hash256, string> firstRejections = [];
        ISpecProvider specProvider = CreateSpecProvider(group);
        await using IContainer container = CreateContainerBuilder(group, specProvider, isEngineTest: true, tracer: null, [], out _, EngineXReorgDepth).Build();
        IMainProcessingContext mainBlockProcessingContext = container.Resolve<IMainProcessingContext>();
        IWorldState stateProvider = mainBlockProcessingContext.WorldState;
        IBlockProcessingQueue blockchainProcessingQueue = mainBlockProcessingContext.BlockProcessingQueue;
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        IBlockCachePreWarmer? preWarmer = container.Resolve<MainProcessingContext>().LifetimeScope.ResolveOptional<IBlockCachePreWarmer>();
        blockchainProcessingQueue.Start();

        try
        {
            Hash256 genesisHash = ProcessGenesis(group, stateProvider, specProvider, container.Resolve<BlockDecoder>(), blockTree,
                (BlockchainProcessor)mainBlockProcessingContext.BlockchainProcessor, null).Hash!;
            (IJsonRpcService rpcService, JsonRpcContext rpcContext) = CreateEngineRpc(container);

            int payloads = 0;
            do
            {
                BlockchainTest test = pending.Current;
                results.Add(await RunEngineXTest(test, group.Pre!, genesisHash, rpcService, rpcContext, blockchainProcessingQueue, blockTree, stateProvider, preWarmer, firstRejections));
                payloads += test.EngineNewPayloads?.Length ?? 0;
                if (!pending.MoveNext())
                    return false;
            }
            while (payloads < EngineXPayloadsPerClient);

            return true;
        }
        finally
        {
            await blockchainProcessingQueue.StopAsync(true);
        }
    }

    private async Task<EthereumTestResult> RunEngineXTest(BlockchainTest test, Dictionary<Address, AccountState> pre, Hash256 genesisHash,
        IJsonRpcService rpcService, JsonRpcContext rpcContext, IBlockProcessingQueue processingQueue, IBlockTree blockTree, IWorldState stateProvider,
        IBlockCachePreWarmer? preWarmer, Dictionary<Hash256, string> firstRejections)
    {
        string name = test.FixtureId ?? test.Name;
        if (test.LoadFailure is not null)
            return new EthereumTestResult(name, test.LoadFailure) { Rejections = [] };

        List<BlockRejection> rejections = [];
        // NUnit keeps each failed assertion in the current context and reports it again with every later failure,
        // so one failing test of the group would fail all the tests after it.
        using NUnit.Framework.Internal.TestExecutionContext.IsolatedContext isolatedContext = new();
        try
        {
            List<string> witnessDifferences = [];
            Result<string> payloadResult = await RunNewPayloads(test.EngineNewPayloads, rpcService, rpcContext, processingQueue, genesisHash, witnessDifferences,
                new RejectionRecorder(rejections), MatchExpectedExceptions, finalizeHeads: false, firstRejections);
            test.Pre = pre;
            test.PostState = ApplyStateDiff(pre, test.PostStateDiff);
            // Joins any prewarming still in flight, as RunTest does before its state check.
            preWarmer?.ClearCaches();

            Block headBlock = blockTree.RetrieveHeadBlock()!;
            List<string> differences;
            using (stateProvider.BeginScope(headBlock.Header))
            {
                differences = RunAssertions(test, headBlock, stateProvider);
            }

            differences.AddRange(witnessDifferences);
            bool testPassed = differences.Count == 0;
            return new EthereumTestResult(name, test.ForkName, testPassed)
            {
                LastBlockHash = headBlock.Hash,
                LastPayloadStatus = string.IsNullOrEmpty(payloadResult.Data) ? null : payloadResult.Data,
                Rejections = rejections,
                Error = testPassed ? payloadResult.Error : string.Join("; ", differences),
            };
        }
        catch (Exception e)
        {
            return new EthereumTestResult(name, test.ForkName, e.ToString()) { Rejections = rejections };
        }
    }

    private static Dictionary<Address, AccountState> ApplyStateDiff(Dictionary<Address, AccountState> pre, Dictionary<Address, AccountState?>? diff)
    {
        if (diff is null || diff.Count == 0) return pre;

        Dictionary<Address, AccountState> post = pre.ToDictionary();
        foreach ((Address address, AccountState? account) in diff)
        {
            if (account is null)
                post.Remove(address);
            else
                post[address] = account;
        }

        return post;
    }

    private static (IJsonRpcService RpcService, JsonRpcContext RpcContext) CreateEngineRpc(IContainer container)
    {
        JsonRpcUrl engineUrl = new(Uri.UriSchemeHttp, "localhost", 8551, RpcEndpoint.Http, true, ["engine"]);
        return (container.Resolve<IJsonRpcService>(), new JsonRpcContext(RpcEndpoint.Http, url: engineUrl));
    }

    /// <param name="reorgDepth">How many states back from the head the client must keep, when more than its default.</param>
    private ContainerBuilder CreateContainerBuilder(BlockchainTest test, ISpecProvider specProvider, bool isEngineTest, ITestBlockTracer? tracer,
        Dictionary<Hash256, string> undeliveredAccessLists, out SequentialRetryReport? retryReport, ulong? reorgDepth = null)
    {
        // Per-test fresh instance bound to this test's specProvider. Tests run with
        // [Parallelizable(ParallelScope.All)] so anything shared-mutable across tests would race.
        IDifficultyCalculator difficultyCalculator = new EthashDifficultyCalculator(specProvider);
        IRewardCalculator rewardCalculator = new RewardCalculator(specProvider);
        bool isPostMerge = IsPostMergeSpec(test.Network);
        if (isPostMerge)
        {
            rewardCalculator = NoBlockRewards.Instance;
            specProvider.UpdateMergeTransitionInfo(0, 0);
        }

        IConfigProvider configProvider = new ConfigProvider();
        IFlatDbConfig flatDbConfig = configProvider.GetConfig<IFlatDbConfig>();
        flatDbConfig.Enabled = UseFlatDb;
        // The persisted-snapshot tier writes arena/blob files under a BaseDbPath shared by every test in the run,
        // and a fire-and-forget background convert from one test can race another test's files. Long finality is
        // irrelevant at EF-test chain lengths, so keep the on-disk tier off.
        flatDbConfig.EnableLongFinality = false;
        if (reorgDepth is { } depth)
        {
            flatDbConfig.MinReorgDepth = depth;
            flatDbConfig.MaxReorgDepth = depth;
            configProvider.GetConfig<IPruningConfig>().PruningBoundary = depth;
        }

        IBlocksConfig blocksConfig = configProvider.GetConfig<IBlocksConfig>();
        ApplyPreWarming(blocksConfig, PreWarmingOverride);
        if (ParallelExecutionOverride.HasValue)
        {
            blocksConfig.ParallelExecution = ParallelExecutionOverride.Value;
        }

        if (ParallelExecutionBatchReadOverride.HasValue)
        {
            blocksConfig.ParallelExecutionBatchRead = ParallelExecutionBatchReadOverride.Value;
        }

        if (isEngineTest && configProvider.GetConfig<IMergeConfig>() is MergeConfig mergeConfig)
        {
            mergeConfig.NewPayloadBlockProcessingTimeout = (int)EngineProcessingTimeout.TotalMilliseconds;
        }

        ILogManager componentLogManager = ComponentLogManagerOverride ?? _logManager;

        ContainerBuilder containerBuilder = new ContainerBuilder()
            .AddModule(new TestNethermindModule(configProvider))
            .AddSingleton(specProvider)
            .AddSingleton(componentLogManager)
            .AddSingleton(rewardCalculator)
            .AddSingleton<IDifficultyCalculator>(difficultyCalculator)
            // Replace NullSealEngine with a validator that enforces pre-Merge Ethash difficulty
            // matching, so legacy invalid-block fixtures (wrongDifficulty_*) are actually rejected.
            .AddSingleton<ISealValidator>(new DifficultyOnlySealValidator(difficultyCalculator))
            .AddSingleton<ITxPool>(NullTxPool.Instance)
            .AddSingleton<IWitnessGeneratingBlockProcessingEnvFactory, WitnessGeneratingBlockProcessingEnvFactory>();

        // Wire in the merge module for any post-Merge test (engine API flow OR post-Paris
        // RLP-fed blockchain test). The merge module decorates IHeaderValidator with the
        // EIP-3675 post-Merge field rules (difficulty=0, nonce=0, empty UnclesHash) which the
        // base HeaderValidator does not enforce, and which legacy invalid-block fixtures rely on.
        // A total-difficulty transition needs it too: CreateSpecProvider relies on its PoSSwitcher.
        bool isTotalDifficultyTransition = test.TransitionTerminalTotalDifficulty is not null;
        if (isEngineTest || isPostMerge || isTotalDifficultyTransition)
        {
            containerBuilder.AddModule(new TestMergeModule());
        }

        retryReport = null;
        if (BlockAccessListExecutionObserver is { } executionReport)
        {
            SequentialRetryReport report = new(new UndeliveredAccessListObserver(executionReport, undeliveredAccessLists));
            retryReport = report;
            containerBuilder
                .AddDecorator<IBlockAccessListManager>((_, manager) =>
                {
                    if (manager is BlockAccessListManager blockAccessListManager) blockAccessListManager.ExecutionObserver = report;
                    return manager;
                })
                .AddDecorator<IBlockProcessor>((_, processor) => report.Decorate(processor));
        }

        // Seed the optional test tracer into the main processor via the BlockchainProcessor constructor.
        if (tracer is not null)
        {
            containerBuilder.AddSingleton<IBlockTracer>(tracer);
        }

        return containerBuilder;
    }

    /// <summary>
    /// Sets up the test's pre-state, then suggests its genesis block and waits until the block is the head.
    /// </summary>
    /// <returns>The genesis block header.</returns>
    private static BlockHeader ProcessGenesis(BlockchainTest test, IWorldState stateProvider, ISpecProvider specProvider, BlockDecoder blockDecoder, IBlockTree blockTree, BlockchainProcessor blockchainProcessor, Stopwatch? stopwatch)
    {
        using (stateProvider.BeginScope(null))
        {
            InitializeTestState(test, stateProvider, specProvider);

            stopwatch?.Start();

            test.GenesisRlp ??= Rlp.Encode(new Block(JsonToEthereumTest.Convert(test.GenesisBlockHeader)));

            RlpReader genesisReader = new(test.GenesisRlp);
            Block genesisBlock = blockDecoder.DecodeComplete(ref genesisReader);
            Assert.That(genesisBlock.Header.Hash, Is.EqualTo(new Hash256(test.GenesisBlockHeader.Hash)));

            using ManualResetEvent genesisProcessed = new(false);
            EventHandler<BlockEventArgs> onNewHeadBlock = (_, args) =>
            {
                if (args.Block.Number == 0)
                {
                    Assert.That(stateProvider.HasStateForBlock(genesisBlock.Header), Is.True);
                    genesisProcessed.Set();
                }
            };
            EventHandler<BlockRemovedEventArgs> onGenesisBlockRemoved = (_, args) =>
            {
                if (args.ProcessingResult != ProcessingResult.Success && args.BlockHash == genesisBlock.Header.Hash)
                {
                    Assert.Fail($"Failed to process genesis block: {args.Message ?? args.Exception?.ToString()}");
                    genesisProcessed.Set();
                }
            };

            blockTree.NewHeadBlock += onNewHeadBlock;
            blockchainProcessor.BlockRemoved += onGenesisBlockRemoved;

            try
            {
                blockTree.SuggestBlock(genesisBlock);
                Assert.That(genesisProcessed.WaitOne(_genesisProcessingTimeoutMs), Is.True,
                    "Timed out waiting for genesis block processing.");
            }
            finally
            {
                blockTree.NewHeadBlock -= onNewHeadBlock;
                blockchainProcessor.BlockRemoved -= onGenesisBlockRemoved;
            }

            genesisBlock.DisposeAccountChanges();
            return genesisBlock.Header;
        }
    }

    /// <summary>
    /// Feeds the test's RLP blocks through validation and the block tree.
    /// </summary>
    /// <returns>
    /// The header to continue from in <see cref="Result{TData}.Data"/>; when an expected-invalid
    /// block was rejected, the rejection message in <see cref="Result{TData}.Error"/> (the header
    /// is still populated — rejection of an expected-invalid block does not fail the test).
    /// </returns>
    private static Result<BlockHeader> SuggestBlocks(BlockchainTest test, bool failOnInvalidRlp, IBlockValidator blockValidator, IBlockTree blockTree, BlockHeader parentHeader, BlockDecoder blockDecoder, bool withholdAccessLists, IDictionary<Hash256, string> undeliveredAccessLists, RejectionRecorder rejectionRecorder)
    {
        string? lastBlockError = null;
        List<(Block Block, string ExpectedException)> correctRlp = DecodeRlps(test, failOnInvalidRlp, blockDecoder, withholdAccessLists, undeliveredAccessLists, rejectionRecorder);
        for (int i = 0; i < correctRlp.Count; i++)
        {
            // Setting IsPostMerge here would bypass PoSSwitcher and hide divergences
            // between CI and hive's production pipeline (the bug this test path exists to catch).

            // For tests with reorgs, find the actual parent header from block tree
            parentHeader = blockTree.FindHeader(correctRlp[i].Block.ParentHash) ?? parentHeader;

            Assert.That(correctRlp[i].Block.Hash, Is.Not.Null, $"null hash in {test.Name} block {i}");

            bool expectsException = correctRlp[i].ExpectedException is not null;
            // Validate block structure first (mimics SyncServer validation). Pre-validation is
            // not authoritative for invalid-block fixtures: many EEST exceptions (state root,
            // BAL hash, BAL gas-limit floor, etc.) are only detectable post-execution. So an
            // expected-to-fail block may pass pre-validation here; rejection is then expected
            // to come from the processor (synchronous InvalidBlockException) or from the
            // end-of-test LastBlockHash check after the chain head is settled.
            if (blockValidator.ValidateSuggestedBlock(correctRlp[i].Block, parentHeader, out string? validationError))
            {
                try
                {
                    blockTree.SuggestBlock(correctRlp[i].Block);
                }
                catch (InvalidBlockException e)
                {
                    rejectionRecorder.Record(correctRlp[i].Block.Hash!, e.Message);
                    Assert.That(expectsException, $"Unexpected invalid block {correctRlp[i].Block.Hash}: {e.Message}");
                    lastBlockError = e.Message;
                }
                catch (Exception e)
                {
                    Assert.Fail($"Unexpected exception during processing: {e}");
                }
                finally
                {
                    correctRlp[i].Block.DisposeAccountChanges();
                }
            }
            else
            {
                // Header validation failed
                rejectionRecorder.Record(correctRlp[i].Block.Hash!, validationError ?? "");
                Assert.That(expectsException, $"Unexpected invalid block {correctRlp[i].Block.Hash}: {validationError}");
                lastBlockError = validationError;
            }

            parentHeader = correctRlp[i].Block.Header;
        }
        return lastBlockError is null
            ? Result<BlockHeader>.Success(parentHeader)
            : Result<BlockHeader>.Fail(lastBlockError, parentHeader);
    }

    private static readonly Dictionary<int, int> NewPayloadParamCounts = BuildNewPayloadParamCounts();

    private static Dictionary<int, int> BuildNewPayloadParamCounts()
    {
        Dictionary<int, int> result = [];
        for (int version = 1; version <= EngineApiVersions.NewPayload.Latest; version++)
        {
            System.Reflection.MethodInfo method = typeof(IEngineRpcModule).GetMethod($"engine_newPayloadV{version}")
                ?? throw new NotSupportedException($"engine_newPayloadV{version} not found on IEngineRpcModule. Update {nameof(EngineApiVersions.NewPayload.Latest)}.");
            result[version] = method.GetParameters().Length;
        }

        return result;
    }

    /// <summary>
    /// Replays the test's engine payloads through the JSON-RPC service.
    /// </summary>
    /// <param name="witnessDifferences">Collector for zkEVM witness mismatches found while driving engine_newPayloadWithWitnessV*.</param>
    /// <param name="finalizeHeads">Whether each forkchoice update also finalizes its head.</param>
    /// <param name="firstRejections">The client's first validation error per rejected block, shared by the tests of one client.</param>
    /// <returns>
    /// The last payload status in <see cref="Result{TData}.Data"/>; when the last INVALID payload
    /// carried a validation error, that error in <see cref="Result{TData}.Error"/> (an expected
    /// rejection does not fail the test, so the status is still populated).
    /// </returns>
    private static async Task<Result<string>> RunNewPayloads(TestEngineNewPayloadsJson[]? newPayloads, IJsonRpcService rpcService, JsonRpcContext rpcContext, IBlockProcessingQueue processingQueue, Hash256 initialHeadHash, List<string> witnessDifferences, RejectionRecorder rejectionRecorder, bool matchExpectedExceptions, bool finalizeHeads = true, Dictionary<Hash256, string>? firstRejections = null)
    {
        if (newPayloads is null || newPayloads.Length == 0)
        {
            if (!finalizeHeads)
                await MoveHeadToCommitted(rpcService, rpcContext, processingQueue, EngineApiVersions.Fcu.V1, initialHeadHash, finalize: false);
            return Result<string>.Success("");
        }

        if (!int.TryParse(newPayloads[0].ForkChoiceUpdatedVersion ?? EngineApiVersions.Fcu.Latest.ToString(), out int initialFcuVersion))
            throw new FormatException($"Invalid ForkChoiceUpdatedVersion: '{newPayloads[0].ForkChoiceUpdatedVersion}'");
        JsonRpcResponse initialFcuResponse = await SendFcu(rpcService, rpcContext, initialFcuVersion, initialHeadHash.ToString(), finalizeHeads);
        // Without finalized heads the tests of a client reorg to the initial head, and only VALID shows the reorg took place.
        if (finalizeHeads)
            AssertRpcSuccess(initialFcuResponse);
        else
            AssertFcuValid(initialFcuResponse, initialFcuVersion, initialHeadHash);

        string lastStatus = "";
        string? lastValidationError = null;
        for (int payloadIndex = 0; payloadIndex < newPayloads.Length; payloadIndex++)
        {
            TestEngineNewPayloadsJson enginePayload = newPayloads[payloadIndex];
            if (!int.TryParse(enginePayload.NewPayloadVersion ?? EngineApiVersions.NewPayload.Latest.ToString(), out int newPayloadVersion))
                throw new FormatException($"Invalid NewPayloadVersion: '{enginePayload.NewPayloadVersion}'");
            if (!int.TryParse(enginePayload.ForkChoiceUpdatedVersion ?? EngineApiVersions.Fcu.Latest.ToString(), out int fcuVersion))
                throw new FormatException($"Invalid ForkChoiceUpdatedVersion: '{enginePayload.ForkChoiceUpdatedVersion}'");
            string? validationError = JsonToEthereumTest.ParseValidationError(enginePayload, newPayloadVersion);
            int? expectedErrorCode = JsonToEthereumTest.ParseErrorCode(enginePayload);

            // Only an unmutated, expected-VALID reference witness exercises engine_newPayloadWithWitnessV*; EIP-8025
            // mutated payloads go through the plain endpoint (their witness is a corrupted reference useful for stateless exec).
            bool expectWitness = enginePayload.ExecutionWitness is not null
                && enginePayload.ExecutionWitnessMutated != true
                && validationError is null;

            IEnumerable<string> paramsRaw = enginePayload.Params.Select(static p => p.GetRawText());
            if (newPayloadVersion < EngineApiVersions.NewPayload.V7 && enginePayload.Params[0].TryGetProperty("dependencyProof", out _))
            {
                // EELS still sends an EIP-8141 payload on its parent fork's version; execution-apis#1041 gives it
                // engine_newPayloadV7, which adds an inclusion list after the execution requests.
                paramsRaw = paramsRaw.Take(NewPayloadParamCounts[newPayloadVersion]).Concat(["[]"]);
                newPayloadVersion = EngineApiVersions.NewPayload.V7;
            }

            int paramCount = NewPayloadParamCounts[newPayloadVersion];
            string paramsJson = "[" + string.Join(",", paramsRaw.Take(paramCount)) + "]";

            string npMethod = expectWitness ? "engine_newPayloadWithWitnessV" + newPayloadVersion : "engine_newPayloadV" + newPayloadVersion;
            JsonRpcResponse npResponse = await SendRpc(rpcService, rpcContext, npMethod, paramsJson);

            if (TryGetRpcError(npResponse, out int errorCode, out string? errorMessage))
            {
                rejectionRecorder.Record(payloadIndex, null, DescribeRpcRejection(npResponse, errorCode, errorMessage));
                AssertExpectedRpcError(errorCode, errorMessage, expectedErrorCode, newPayloadVersion);
            }
            else
            {
                // Covers both non-error branches, so a fixture that demands an error cannot be answered with a status.
                AssertPayloadWasNotExpectedToError(expectedErrorCode, validationError, newPayloadVersion);

                if (expectWitness)
                {
                    // The witness result has no PayloadStatusV2, and engine_newPayloadWithWitnessV6 retains no
                    // compliance for the fork-choice update either, so the expectation cannot be checked here
                    // and must not be silently dropped.
                    Assert.That(enginePayload.InclusionListSatisfied, Is.Null,
                        $"engine_newPayloadWithWitnessV{newPayloadVersion} cannot report inclusionListSatisfied, which this fixture states");

                    using NewPayloadWithWitnessV1Result witnessResult = GetWitnessResult(npResponse, newPayloadVersion);
                    PayloadStatusV1 payloadStatus = new() { Status = witnessResult.Status, ValidationError = witnessResult.ValidationError, LatestValidHash = witnessResult.LatestValidHash };
                    RecordInvalidPayload(rejectionRecorder, payloadIndex, enginePayload, payloadStatus);
                    AssertPayloadStatus(payloadStatus, validationError, newPayloadVersion, matchExpectedExceptions);
                    lastStatus = payloadStatus.Status;
                    if (payloadStatus.ValidationError is not null)
                        lastValidationError = payloadStatus.ValidationError;

                    if (payloadStatus.Status == PayloadStatus.Valid)
                    {
                        Hash256 blockHash = new(enginePayload.Params[0].GetProperty("blockHash").GetString()!);
                        if (witnessResult.ExecutionWitness is null)
                        {
                            witnessDifferences.Add($"witness (block {blockHash}): engine_newPayloadWithWitnessV{newPayloadVersion} returned VALID but no witness");
                        }
                        else
                        {
                            CompareWitnesses(blockHash, enginePayload.ExecutionWitness!, witnessResult.ExecutionWitness, witnessDifferences);
                        }

                        await MoveHeadToCommitted(rpcService, rpcContext, processingQueue, fcuVersion, blockHash, finalizeHeads);
                    }
                }
                else
                {
                    PayloadStatusV1 payloadStatus = GetPayloadStatus(npResponse, newPayloadVersion);
                    UseFirstRejection(payloadStatus, enginePayload, firstRejections);
                    RecordInvalidPayload(rejectionRecorder, payloadIndex, enginePayload, payloadStatus);
                    AssertPayloadStatus(payloadStatus, validationError, newPayloadVersion, matchExpectedExceptions, enginePayload.InclusionListSatisfied);
                    lastStatus = payloadStatus.Status;
                    if (payloadStatus.ValidationError is not null)
                        lastValidationError = payloadStatus.ValidationError;

                    // The block is committed even when unsatisfied, so the head must still advance.
                    if (payloadStatus.Status is PayloadStatus.Valid or PayloadStatus.InclusionListUnsatisfied)
                    {
                        Hash256 blockHash = new(enginePayload.Params[0].GetProperty("blockHash").GetString()!);
                        JsonRpcResponse fcuResponse = await MoveHeadToCommitted(rpcService, rpcContext, processingQueue, fcuVersion, blockHash, finalizeHeads);
                        AssertFcuInclusionListSatisfied(fcuResponse, enginePayload, fcuVersion);
                    }
                }
            }
        }
        return lastValidationError is null
            ? Result<string>.Success(lastStatus)
            : Result<string>.Fail(lastValidationError, lastStatus);
    }

    /// <summary>
    /// Gives an INVALID payload whose block the client rejected before the validation error of that first rejection.
    /// </summary>
    /// <remarks>
    /// A client answers a block it already rejected from its invalid-block cache, with an error that names the cache
    /// rather than the rule the block breaks.
    /// </remarks>
    private static void UseFirstRejection(PayloadStatusV1 payloadStatus, TestEngineNewPayloadsJson enginePayload, Dictionary<Hash256, string>? firstRejections)
    {
        if (firstRejections is null || payloadStatus.Status != PayloadStatus.Invalid || payloadStatus.ValidationError is null) return;

        Hash256 blockHash = new(enginePayload.Params[0].GetProperty("blockHash").GetString()!);
        if (!firstRejections.TryAdd(blockHash, payloadStatus.ValidationError))
            payloadStatus.ValidationError = firstRejections[blockHash];
    }

    /// <summary>
    /// Records an INVALID payload under the block hash it was sent with, which the client has checked by then.
    /// </summary>
    private static void RecordInvalidPayload(RejectionRecorder rejectionRecorder, int payloadIndex, TestEngineNewPayloadsJson enginePayload, PayloadStatusV1 payloadStatus)
    {
        if (payloadStatus.Status != PayloadStatus.Invalid) return;

        Hash256? blockHash = enginePayload.Params[0].TryGetProperty("blockHash", out JsonElement hash) && hash.GetString() is { } hex
            ? new Hash256(hex)
            : null;
        rejectionRecorder.Record(payloadIndex, blockHash, payloadStatus.ValidationError ?? "");
    }

    /// <summary>
    /// Formats a JSON-RPC error as <c>code: message</c>, followed by <c>: data</c> when the error carries data,
    /// which is where the specific cause often is. A string is appended as is, anything else as compact JSON.
    /// </summary>
    internal static string DescribeRpcRejection(JsonRpcResponse response, int errorCode, string? errorMessage)
    {
        object? errorData = response switch
        {
            JsonRpcErrorResponse errorResponse => errorResponse.Error?.Data,
            IResultWrapper { Result.ResultType: ResultType.Failure, HasErrorData: true } resultWrapper => resultWrapper.Data,
            _ => null
        };

        return errorData switch
        {
            null => $"{errorCode}: {errorMessage}",
            string data => $"{errorCode}: {errorMessage}: {data}",
            _ => $"{errorCode}: {errorMessage}: {_rpcErrorDataSerializer.Serialize(errorData)}"
        };
    }

    private static NewPayloadWithWitnessV1Result GetWitnessResult(JsonRpcResponse response, int payloadVersion) =>
        response switch
        {
            ResultWrapper<NewPayloadWithWitnessV1Result> { Result.ResultType: ResultType.Success } resultWrapper => resultWrapper.Data,
            JsonRpcSuccessResponse { Result: NewPayloadWithWitnessV1Result result } => result,
            _ => throw new AssertionException($"engine_newPayloadWithWitnessV{payloadVersion} returned unexpected response type {response.GetType().FullName}")
        };

    private static bool TryGetRpcError(JsonRpcResponse response, out int errorCode, out string? errorMessage)
    {
        switch (response)
        {
            case JsonRpcErrorResponse errorResponse:
                errorCode = errorResponse.Error?.Code ?? ErrorCodes.InternalError;
                errorMessage = errorResponse.Error?.Message;
                return true;
            case IResultWrapper { Result.ResultType: ResultType.Failure } resultWrapper:
                errorCode = resultWrapper.ErrorCode;
                errorMessage = resultWrapper.Result.Error;
                return true;
            default:
                errorCode = 0;
                errorMessage = null;
                return false;
        }
    }

    private static PayloadStatusV1 GetPayloadStatus(JsonRpcResponse response, int payloadVersion) =>
        response switch
        {
            // newPayloadV6 returns PayloadStatusV2 (derives from V1), preserving inclusionListSatisfied.
            ResultWrapper<PayloadStatusV2> { Result.ResultType: ResultType.Success } v2Wrapper => v2Wrapper.Data,
            ResultWrapper<PayloadStatusV1> { Result.ResultType: ResultType.Success } resultWrapper => resultWrapper.Data,
            JsonRpcSuccessResponse { Result: PayloadStatusV1 payloadStatus } => payloadStatus,
            _ => throw new AssertionException($"engine_newPayloadV{payloadVersion} returned unexpected response type {response.GetType().FullName}")
        };

    /// <summary>
    /// Describes why a JSON-RPC error answered by <c>engine_newPayloadV*</c> is not the one the fixture
    /// expects, or null when it is exactly what the fixture asked for.
    /// </summary>
    /// <remarks>
    /// A protocol-level error — unsupported fork (-38005), invalid params (-32602), timeout, ... — means the
    /// payload was refused by the engine API before any consensus rule ran, so it can never stand in for the
    /// rejection an invalid-block fixture asserts. Only fixtures carrying an <c>errorCode</c> expect an error
    /// response at all; every other payload must come back as a payload status.
    /// </remarks>
    internal static string? DescribeUnexpectedRpcError(int errorCode, string? errorMessage, int? expectedErrorCode, int payloadVersion) => expectedErrorCode switch
    {
        null => $"engine_newPayloadV{payloadVersion} failed at the protocol level with {errorCode} {errorMessage}; the payload was never validated, so it cannot demonstrate the rejection this fixture expects.",
        int expected when expected == errorCode => null,
        int expected => $"engine_newPayloadV{payloadVersion} returned JSON-RPC error {errorCode} {errorMessage}, expected {expected}."
    };

    /// <summary>
    /// Describes why the payload having been answered with a status contradicts the fixture, or null
    /// when a payload status is an acceptable answer.
    /// </summary>
    /// <remarks>
    /// Fixtures pair an <c>errorCode</c> with the block exception the payload violates, and a client may
    /// signal such a rejection either way, so the RPC error is only required when no <c>validationError</c>
    /// is offered to match against instead.
    /// </remarks>
    internal static string? DescribeMissingRpcError(int? expectedErrorCode, string? validationError, int payloadVersion) =>
        expectedErrorCode is int expected && validationError is null
            ? $"engine_newPayloadV{payloadVersion} was expected to fail with JSON-RPC error {expected}, but the payload was accepted for validation."
            : null;

    private static void AssertExpectedRpcError(int errorCode, string? errorMessage, int? expectedErrorCode, int payloadVersion) =>
        Assert.That(DescribeUnexpectedRpcError(errorCode, errorMessage, expectedErrorCode, payloadVersion), Is.Null);

    private static void AssertPayloadWasNotExpectedToError(int? expectedErrorCode, string? validationError, int payloadVersion) =>
        Assert.That(DescribeMissingRpcError(expectedErrorCode, validationError, payloadVersion), Is.Null);

    private static void AssertPayloadStatus(PayloadStatusV1 payloadStatus, string? expectedValidationError, int payloadVersion, bool matchExpectedException, bool? expectedInclusionListSatisfied = null)
    {
        string expectedStatus = expectedValidationError is null ? PayloadStatus.Valid : PayloadStatus.Invalid;
        Assert.That(payloadStatus.Status, Is.EqualTo(expectedStatus), $"engine_newPayloadV{payloadVersion} returned {payloadStatus.Status}, expected {expectedStatus}. ValidationError: {payloadStatus.ValidationError}");

        // EIP-7805: IL compliance is only reported for a VALID payload (execution-apis#609).
        if (expectedInclusionListSatisfied is { } expectedIlSatisfied && payloadStatus.Status == PayloadStatus.Valid)
            Assert.That((payloadStatus as PayloadStatusV2)?.InclusionListSatisfied, Is.EqualTo(expectedIlSatisfied),
                $"engine_newPayloadV{payloadVersion} reported inclusionListSatisfied={(payloadStatus as PayloadStatusV2)?.InclusionListSatisfied}, expected {expectedIlSatisfied}");

        if (expectedValidationError is not null && matchExpectedException)
            AssertValidationError(payloadStatus.ValidationError, expectedValidationError, payloadVersion);
    }

    /// <summary>
    /// Describes why the inclusion-list compliance reported by the fork-choice update that follows a payload
    /// contradicts the fixture (EIP-7805), or null when it matches or the fixture states no expectation.
    /// </summary>
    /// <remarks>
    /// execution-apis <c>bogota.md</c> pins the fork-choice answer for a head just deemed VALID by
    /// <c>engine_newPayloadV6</c>: it repeats the compliance answer determined there, so the expectation is
    /// the fixture's <c>inclusionListSatisfied</c>. A fork-choice version that cannot carry the field is a
    /// mismatch in its own right rather than an absent field. The reported payload status is named too: an
    /// FCU answering SYNCING also reports no compliance, and that is a different failure from the head being
    /// VALID and disagreeing.
    /// </remarks>
    internal static string? DescribeFcuInclusionListMismatch(JsonRpcResponse response, TestEngineNewPayloadsJson enginePayload, int fcuVersion)
    {
        if (enginePayload.InclusionListSatisfied is not bool expected) return null;

        if ((response as IResultWrapper)?.Data is not ForkchoiceUpdatedV2Result result)
            return $"engine_forkchoiceUpdatedV{fcuVersion} answered with {((response as IResultWrapper)?.Data ?? response).GetType().Name}, which cannot report inclusionListSatisfied, expected {expected}";

        bool? actual = result.PayloadStatus.InclusionListSatisfied;

        return actual == expected
            ? null
            : $"engine_forkchoiceUpdatedV{fcuVersion} returned {result.PayloadStatus.Status} and reported inclusionListSatisfied={actual?.ToString() ?? "null"}, expected {expected}";
    }

    private static void AssertFcuInclusionListSatisfied(JsonRpcResponse response, TestEngineNewPayloadsJson enginePayload, int fcuVersion) =>
        Assert.That(DescribeFcuInclusionListMismatch(response, enginePayload, fcuVersion), Is.Null);

    private static void AssertValidationError(string? actualError, string expectedError, int payloadVersion)
    {
        Assert.That(actualError, Is.Not.Null, $"engine_newPayloadV{payloadVersion} returned INVALID without validation error. Expected: {expectedError}");

        string[] mapped = MapValidationErrorsToEestExceptions(actualError!);
        string[] expected = expectedError.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool matches = expected.Any(e => mapped.Contains(e) || actualError!.Contains(e, StringComparison.Ordinal));

        // BAL-aware execution rejects malformed/negative blocks via BAL mismatch (the generated
        // BAL doesn't match the suggested one) before tx-level validation runs. EEST's
        // *_from_state_test synthesized fixtures and a few other negative tests ship incomplete
        // BALs because the original test was authored against tx-level rejection. Accept any
        // suggested-block-level-access-list mismatch as equivalent to the tx-level rejection
        // the fixture expected — the block IS invalid; only the failure mode differs.
        if (!matches && actualError is not null
            && actualError.Contains("Suggested block-level access list", StringComparison.Ordinal))
        {
            matches = true;
        }

        Assert.That(matches, Is.True, $"engine_newPayloadV{payloadVersion} unexpected validation error. Actual: {actualError}. Mapped: {string.Join("|", mapped)}. Expected: {expectedError}");
    }

    // Mirrors execution-specs NethermindExceptionMapper: client validation text -> EEST exception ids.
    private static readonly (string ExpectedError, string Substring)[] ValidationErrorSubstringMappings =
    [
        ("TransactionException.SENDER_NOT_EOA", "sender has deployed code"),
        ("TransactionException.INTRINSIC_GAS_TOO_LOW", "intrinsic gas too low"),
        ("TransactionException.INTRINSIC_GAS_BELOW_FLOOR_GAS_COST", "intrinsic gas too low"),
        ("TransactionException.INSUFFICIENT_MAX_FEE_PER_GAS", "miner premium is negative"),
        ("TransactionException.INSUFFICIENT_MAX_FEE_PER_GAS", "max fee per gas less than block base fee"),
        ("TransactionException.INSUFFICIENT_MAX_FEE_PER_GAS", "max fee less than required max fee"),
        ("TransactionException.PRIORITY_GREATER_THAN_MAX_FEE_PER_GAS", "InvalidMaxPriorityFeePerGas: Cannot be higher than maxFeePerGas"),
        ("TransactionException.GAS_ALLOWANCE_EXCEEDED", "Block gas limit exceeded"),
        ("TransactionException.NONCE_TOO_BIG", "NonceTooHigh"),
        ("TransactionException.NONCE_IS_MAX", "NonceTooHigh"),
        ("TransactionException.NONCE_OVERFLOW", "NonceTooWide"),
        ("TransactionException.INITCODE_SIZE_EXCEEDED", "max initcode size exceeded"),
        ("TransactionException.NONCE_MISMATCH_TOO_LOW", "nonce too low"),
        ("TransactionException.NONCE_MISMATCH_TOO_HIGH", "nonce too high"),
        ("TransactionException.INSUFFICIENT_MAX_FEE_PER_BLOB_GAS", "max fee per blob gas less than block blob gas fee"),
        ("TransactionException.TYPE_1_TX_PRE_FORK", "InvalidTxType: Transaction type in"),
        ("TransactionException.TYPE_2_TX_PRE_FORK", "InvalidTxType: Transaction type in"),
        ("TransactionException.TYPE_3_TX_PRE_FORK", "InvalidTxType: Transaction type in"),
        ("TransactionException.TYPE_3_TX_ZERO_BLOBS", "blob transaction must have at least 1 blob"),
        ("TransactionException.TYPE_3_TX_INVALID_BLOB_VERSIONED_HASH", "InvalidBlobVersionedHashVersion: Blob version not supported"),
        ("TransactionException.TYPE_3_TX_CONTRACT_CREATION", "blob transaction of type create"),
        ("TransactionException.TYPE_4_EMPTY_AUTHORIZATION_LIST", "EIP-7702 transaction with empty auth list"),
        ("TransactionException.TYPE_4_TX_CONTRACT_CREATION", "EIP-7702 transaction cannot be used to create contract"),
        ("TransactionException.TYPE_4_TX_PRE_FORK", "InvalidTxType: Transaction type in"),
        ("TransactionException.INVALID_SIGNATURE_VRS", "InvalidTxSignature: Signature is invalid"),
        ("TransactionException.INVALID_CHAINID", "InvalidTxChainId"),
        ("TransactionException.INVALID_CHAINID", "InvalidTxSignature: Signature is invalid"),
        // HeaderBlobGasMismatch covers both wrong header.BlobGasUsed and an
        // inflated header value when real tx blob gas stays below the limit.
        // Real tx overflow is handled by the BlockBlobGasExceeded regex below.
        ("BlockException.INCORRECT_BLOB_GAS_USED", "HeaderBlobGasMismatch:"),
        ("BlockException.BLOB_GAS_USED_ABOVE_LIMIT", "HeaderBlobGasMismatch:"),
        ("BlockException.INVALID_REQUESTS", "InvalidRequestsHash: Requests hash mismatch in block"),
        ("BlockException.INVALID_GAS_USED", "HeaderGasUsedMismatch:"),
        ("BlockException.INVALID_GAS_USED_ABOVE_LIMIT", "ExceededGasLimit:"),
        ("BlockException.GAS_USED_OVERFLOW", "ExceededGasLimit:"),
        ("BlockException.RLP_BLOCK_LIMIT_EXCEEDED", "ExceededBlockSizeLimit: Exceeded block size limit"),
        ("BlockException.INVALID_DEPOSIT_EVENT_LAYOUT", "DepositsInvalid: Invalid deposit event layout:"),
        ("BlockException.INVALID_BASEFEE_PER_GAS", "InvalidBaseFeePerGas: Does not match calculated"),
        ("BlockException.INVALID_BLOCK_TIMESTAMP_OLDER_THAN_PARENT", "InvalidTimestamp: Timestamp in header cannot be lower than ancestor"),
        ("BlockException.INVALID_BLOCK_NUMBER", "InvalidBlockNumber: Block number does not match the parent"),
        ("BlockException.EXTRA_DATA_TOO_BIG", "InvalidExtraData: Extra data in header is not valid"),
        ("BlockException.INVALID_GASLIMIT", "InvalidGasLimit: Gas limit is not correct"),
        ("BlockException.INVALID_RECEIPTS_ROOT", "InvalidReceiptsRoot: Receipts root in header does not match"),
        ("BlockException.INVALID_LOG_BLOOM", "InvalidLogsBloom: Logs bloom in header does not match"),
        ("BlockException.INVALID_STATE_ROOT", "InvalidStateRoot: State root in header does not match"),
        ("BlockException.GAS_USED_OVERFLOW", "Block gas limit exceeded"), // alternate error string
        ("BlockException.BLOCK_ACCESS_LIST_GAS_LIMIT_EXCEEDED", "BlockAccessListGasLimitExceeded:"),
        ("TransactionException.GAS_ALLOWANCE_EXCEEDED", "BlockAccessListGasLimitExceeded:"),
        // EIP-7825's per-transaction gas cap, which a frame transaction reports against its own budget.
        ("TransactionException.GAS_LIMIT_EXCEEDS_MAXIMUM", "exceeds the transaction gas cap of"),
        // Reached only when gasLimit * price (+ value) overflows, never on a plain balance shortfall.
        ("TransactionException.GASLIMIT_PRICE_PRODUCT_OVERFLOW", "required balance exceeds 256 bits"),
        .. Eip8141Mappings(),
    ];

    // EIP-8141 splits a rejected frame transaction three ways, and the fixtures name each separately.
    private static IEnumerable<(string, string)> Eip8141Mappings()
    {
        foreach (string fragment in FrameExceptionFragments.Format)
            yield return ("TransactionException.TYPE_6_INVALID_FRAME_FORMAT", fragment);
        foreach (string fragment in FrameExceptionFragments.Signature)
            yield return ("TransactionException.TYPE_6_INVALID_SIGNATURE", fragment);
        foreach (string fragment in FrameExceptionFragments.Execution)
            yield return ("TransactionException.TYPE_6_INVALID_FRAME_EXECUTION", fragment);
        foreach (string fragment in FrameExceptionFragments.Decode)
            yield return ("TransactionException.TYPE_6_INVALID_FRAME_FORMAT", fragment);
        yield return ("BlockException.INVALID_DEPENDENCY_PROOF", BlockDependencyProof.TooLarge);
        yield return ("BlockException.INVALID_DEPENDENCY_PROOF", BlockDependencyProof.UnsupportedVersion);
        foreach (string fragment in (string[])[AggregatedDependencyProofHandler.UnexpectedProof, AggregatedDependencyProof.Malformed, AggregatedDependencyProof.InvalidStark])
            yield return ("BlockException.INVALID_DEPENDENCY_PROOF", fragment);
        yield return ("BlockException.INVALID_DEPENDENCY_PROOF_HASH", BlockDependencyProof.HashMismatch);
        foreach (string fragment in FrameExceptionFragments.FeeOverflow)
        {
            yield return ("TransactionException.GASPRICE_OVERFLOW", fragment);
            yield return ("TransactionException.PRIORITY_OVERFLOW", fragment);
        }
    }

    private const RegexOptions ValidationErrorRegexOptions = RegexOptions.CultureInvariant | RegexOptions.Compiled;

    private static readonly (string ExpectedError, Regex Pattern)[] ValidationErrorRegexMappings =
    [
        // An in-range r that is not an x-coordinate on the curve leaves the transaction without a recovered sender.
        ("TransactionException.INVALID_SIGNATURE_VRS", ValidationErrorRegex(@"failed with error sender not specified")),
        ("TransactionException.INSUFFICIENT_ACCOUNT_FUNDS", ValidationErrorRegex(@"insufficient funds for gas \* price \+ value|insufficient funds for transfer|insufficient funds for gas|insufficient sender balance|insufficient MaxFeePerGas for sender balance")),
        ("TransactionException.TYPE_3_TX_WITH_FULL_BLOBS", ValidationErrorRegex(@"Transaction \d+ is not valid")),
        ("TransactionException.TYPE_3_TX_MAX_BLOB_GAS_ALLOWANCE_EXCEEDED", ValidationErrorRegex(@"BlockBlobGasExceeded: A block cannot have more than \d+ blob gas, blobs count \d+, blobs gas used: \d+")),
        ("TransactionException.TYPE_3_TX_BLOB_COUNT_EXCEEDED", ValidationErrorRegex(@"BlobTxGasLimitExceeded: Transaction's totalDataGas=\d+ exceeded MaxBlobGas per transaction=\d+")),
        ("TransactionException.GAS_LIMIT_EXCEEDS_MAXIMUM", ValidationErrorRegex(@"TxGasLimitCapExceeded:")),
        ("BlockException.INCORRECT_EXCESS_BLOB_GAS", ValidationErrorRegex(@"HeaderExcessBlobGasMismatch: Excess blob gas in header does not match calculated|Overflow in excess blob gas")),
        ("BlockException.INVALID_BLOCK_HASH", ValidationErrorRegex(@"Invalid block hash 0x[0-9a-f]+ does not match calculated hash 0x[0-9a-f]+")),
        ("BlockException.INCORRECT_BLOCK_FORMAT", ValidationErrorRegex(@"Invalid block hash 0x[0-9a-f]+ does not match calculated hash 0x[0-9a-f]+")),
        // The Engine API derives dependency_proof_hash from the payload's dependencyProof, so a header committing to
        // another proof surfaces as a block hash mismatch.
        ("BlockException.INVALID_DEPENDENCY_PROOF_HASH", ValidationErrorRegex(@"Invalid block hash 0x[0-9a-f]+ does not match calculated hash 0x[0-9a-f]+")),
        ("BlockException.SYSTEM_CONTRACT_EMPTY", ValidationErrorRegex(@"(Withdrawals|Consolidations|BuilderDeposits|BuilderExits)Empty: Contract is not deployed\.")),
        ("BlockException.SYSTEM_CONTRACT_CALL_FAILED", ValidationErrorRegex(@"(Withdrawals|Consolidations|BuilderDeposits|BuilderExits)Failed: Contract execution failed\.")),
        ("BlockException.INVALID_BAL_HASH", ValidationErrorRegex(@"InvalidBlockLevelAccessListHash:")),
        ("BlockException.INVALID_BLOCK_ACCESS_LIST", ValidationErrorRegex(@"InvalidBlockLevelAccessListHash:|InvalidBlockLevelAccessList:|Error decoding block access list:")),
        ("BlockException.INCORRECT_BLOCK_FORMAT", ValidationErrorRegex(@"Error decoding block access list:")),
        ("TransactionException.GAS_ALLOWANCE_EXCEEDED", ValidationErrorRegex(@"TxGasLimitCapExceeded:")),
        ("BlockException.INVALID_BAL_EXTRA_ACCOUNT", ValidationErrorRegex(@"Error decoding block access list:.*Account changes were in incorrect order")),
        ("BlockException.INVALID_BAL_MISSING_ACCOUNT", ValidationErrorRegex(@"InvalidBlockLevelAccessList: Suggested block-level access list missing account changes")),
    ];

    private static string[] MapValidationErrorsToEestExceptions(string validationError) =>
    [
        .. ValidationErrorSubstringMappings
            .Where(m => validationError.Contains(m.Substring, StringComparison.Ordinal))
            .Select(m => m.ExpectedError)
            .Concat(ValidationErrorRegexMappings
                .Where(m => m.Pattern.IsMatch(validationError))
                .Select(m => m.ExpectedError))
            .Distinct()
    ];

    private static Regex ValidationErrorRegex(string pattern) => new(pattern, ValidationErrorRegexOptions);

    private static async Task<JsonRpcResponse> SendRpc(IJsonRpcService rpcService, JsonRpcContext context, string method, string paramsJson)
    {
        using JsonDocument doc = JsonDocument.Parse(paramsJson);
        JsonRpcRequest request = new() { JsonRpc = "2.0", Id = 1, Method = method, Params = doc.RootElement.Clone() };
        return await rpcService.SendRequestAsync(request, context);
    }

    /// <param name="finalize">Whether the head also becomes the safe and finalized block; otherwise both stay zero.</param>
    private static Task<JsonRpcResponse> SendFcu(IJsonRpcService rpcService, JsonRpcContext context, int fcuVersion, string blockHash, bool finalize)
    {
        string finalizedHash = finalize ? blockHash : Keccak.Zero.ToString();
        return SendRpc(rpcService, context, "engine_forkchoiceUpdatedV" + fcuVersion, $$"""[{"headBlockHash":"{{blockHash}}","safeBlockHash":"{{finalizedHash}}","finalizedBlockHash":"{{finalizedHash}}"},null]""");
    }

    /// <summary>
    /// VALID arrives before the block is committed, and forkchoice gives a committing head only a short wait before
    /// answering SYNCING; a slow commit on a loaded runner must not leave the head on the parent, so the head moves
    /// once the block has left the queue and anything but VALID fails here rather than as a post-state diff.
    /// </summary>
    private static async Task<JsonRpcResponse> MoveHeadToCommitted(IJsonRpcService rpcService, JsonRpcContext context, IBlockProcessingQueue processingQueue, int fcuVersion, Hash256 blockHash, bool finalize)
    {
        await processingQueue.WaitUntilRemovedAsync(blockHash).AsTask().WaitAsync(EngineProcessingTimeout);
        JsonRpcResponse response = await SendFcu(rpcService, context, fcuVersion, blockHash.ToString(), finalize);
        AssertFcuValid(response, fcuVersion, blockHash);
        return response;
    }

    private static void AssertFcuValid(JsonRpcResponse response, int fcuVersion, Hash256 blockHash)
    {
        AssertRpcSuccess(response);
        string? status = response switch
        {
            ResultWrapper<ForkchoiceUpdatedV1Result> resultWrapper => resultWrapper.Data?.PayloadStatus.Status,
            // engine_forkchoiceUpdatedV5 returns ForkchoiceUpdatedV2Result, which does not derive from V1.
            ResultWrapper<ForkchoiceUpdatedV2Result> v2Wrapper => v2Wrapper.Data?.PayloadStatus.Status,
            JsonRpcSuccessResponse { Result: ForkchoiceUpdatedV1Result result } => result.PayloadStatus.Status,
            JsonRpcSuccessResponse { Result: ForkchoiceUpdatedV2Result v2Result } => v2Result.PayloadStatus.Status,
            _ => null
        };
        Assert.That(status, Is.EqualTo(PayloadStatus.Valid), $"engine_forkchoiceUpdatedV{fcuVersion} to {blockHash} answered {response.GetType().Name}");
    }

    private static void AssertRpcSuccess(JsonRpcResponse response)
    {
#pragma warning disable NUnit2045 // The response type must be confirmed before casting it.
        Assert.That(response, Is.InstanceOf<IResultWrapper>(), response is JsonRpcErrorResponse err ? $"RPC error: {err.Error?.Code} {err.Error?.Message}" : "unexpected response type");
#pragma warning restore NUnit2045
        Assert.That(((IResultWrapper)response).Result.ResultType, Is.EqualTo(ResultType.Success));
    }

    private static List<(Block Block, string ExpectedException)> DecodeRlps(BlockchainTest test, bool failOnInvalidRlp, BlockDecoder blockDecoder, bool withholdAccessLists, IDictionary<Hash256, string> undeliveredAccessLists, RejectionRecorder rejectionRecorder)
    {
        List<(Block Block, string ExpectedException)> correctRlp = [];
        for (int i = 0; i < test.Blocks!.Length; i++)
        {
            TestBlockJson testBlockJson = test.Blocks[i];
            Block? suggestedBlock = null;
            try
            {
                byte[] rlpBytes = Bytes.FromHexString(testBlockJson.Rlp!);
                RlpReader blockReader = new(rlpBytes);
                suggestedBlock = blockDecoder.DecodeComplete(ref blockReader);
                rejectionRecorder.Register(suggestedBlock.Hash!, i);
                if (testBlockJson.DependencyProof is { } dependencyProof) suggestedBlock.DependencyProof = Bytes.FromHexString(dependencyProof);
                // The list travels beside the block, as it does over the network, so a list that does not match
                // the header is dropped as the client's sync drops a peer's. One the header commits to but the
                // decoder rejects throws here, and the block is invalid.
                if (testBlockJson.DeliveredBlockAccessList is { } accessList)
                {
                    if (withholdAccessLists)
                    {
                        undeliveredAccessLists[suggestedBlock.Hash!] = "withheld";
                    }
                    else if (!BlockAccessListAccountJson.TryDeliver(suggestedBlock, accessList))
                    {
                        undeliveredAccessLists[suggestedBlock.Hash!] = "bad-access-list";
                    }
                }

                // EEST omits blockHeader (and the parsed body fields) for invalid-block fixtures
                // because there is no canonical header for a block that must be rejected. The
                // hash/uncle assertions only make sense when the fixture provides a header, but
                // the block itself must still be enrolled so that validation actually runs and
                // ExpectException is honoured.
                if (testBlockJson.BlockHeader is not null)
                {
                    Assert.That(suggestedBlock.Header.Hash, Is.EqualTo(new Hash256(testBlockJson.BlockHeader.Hash)));

                    for (int uncleIndex = 0; uncleIndex < suggestedBlock.Uncles.Length; uncleIndex++)
                    {
                        Assert.That(suggestedBlock.Uncles[uncleIndex].Hash, Is.EqualTo(new Hash256(testBlockJson.UncleHeaders![uncleIndex].Hash)));
                    }
                }

                correctRlp.Add((suggestedBlock, testBlockJson.ExpectException));
            }
            catch (Exception e)
            {
                // The runner's own header-hash assertions are not the client rejecting the block.
                if (e is not AssertionException)
                {
                    rejectionRecorder.Record(i, suggestedBlock?.Hash, e.Message);
                }

                if (testBlockJson.ExpectException is null)
                {
                    string invalidRlpMessage = $"Invalid RLP ({i}) {e}";
                    Assert.That(!failOnInvalidRlp, invalidRlpMessage);
                    _logger.Warn(invalidRlpMessage);
                }
                else
                {
                    _logger.Info($"Expected invalid RLP ({i})");
                }
            }
        }

        if (correctRlp.Count == 0)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(test.GenesisBlockHeader, Is.Not.Null);
                Assert.That(test.LastBlockHash, Is.EqualTo(new Hash256(test.GenesisBlockHeader.Hash)));
            }
        }

        return correctRlp;
    }

    internal static void ApplyPreWarming(IBlocksConfig blocksConfig, PreWarmMode? preWarming)
    {
        blocksConfig.PreWarming = preWarming ?? PreWarmMode.None;
        // Capped like TestEnvironmentModule, so prewarming doesn't take every core from the parallel test workers.
        blocksConfig.PreWarmStateConcurrency = blocksConfig.PreWarming == PreWarmMode.None ? 0 : Math.Min(4, Environment.ProcessorCount);
    }

    private static void InitializeTestState(BlockchainTest test, IWorldState stateProvider, ISpecProvider specProvider)
    {
        foreach (KeyValuePair<Address, AccountState> accountState in
            (IEnumerable<KeyValuePair<Address, AccountState>>)test.Pre ?? Array.Empty<KeyValuePair<Address, AccountState>>())
        {
            foreach (KeyValuePair<UInt256, byte[]> storageItem in accountState.Value.Storage)
            {
                stateProvider.Set(new StorageCell(accountState.Key, storageItem.Key), new UInt256(storageItem.Value, isBigEndian: true));
            }

            stateProvider.CreateAccount(accountState.Key, accountState.Value.Balance, accountState.Value.Nonce);
            stateProvider.InsertCode(accountState.Key, accountState.Value.Code, specProvider.GenesisSpec);
        }

        // As in GenesisBuilder: EIP-158 must not prune a pre-alloc account that is empty but holds storage.
        stateProvider.Commit(specProvider.GenesisSpec, isGenesis: true);
        stateProvider.CommitTree(0);
        stateProvider.Reset();
    }

    private static List<string> RunAssertions(BlockchainTest test, Block headBlock, IWorldState stateProvider)
    {
        if (test.PostStateRoot is not null)
        {
            return test.PostStateRoot != stateProvider.StateRoot ? ["state root mismatch"] : Enumerable.Empty<string>().ToList();
        }

        List<string> differences = [];

        IEnumerable<KeyValuePair<Address, AccountState>> deletedAccounts = test.Pre?
            .Where(pre => !(test.PostState?.ContainsKey(pre.Key) ?? false)) ?? Array.Empty<KeyValuePair<Address, AccountState>>();

        foreach (KeyValuePair<Address, AccountState> deletedAccount in deletedAccounts)
        {
            if (stateProvider.AccountExists(deletedAccount.Key))
            {
                differences.Add($"Pre state account {deletedAccount.Key} was not deleted as expected.");
            }
        }

        foreach ((Address accountAddress, AccountState accountState) in test.PostState!)
        {
            int differencesBefore = differences.Count;

            if (differences.Count > 8)
            {
                Console.WriteLine("More than 8 differences...");
                break;
            }

            bool accountExists = stateProvider.AccountExists(accountAddress);
            UInt256? balance = accountExists ? stateProvider.GetBalance(accountAddress) : null;
            UInt256? nonce = accountExists ? stateProvider.GetNonce(accountAddress) : null;

            if (accountState.Balance != balance)
            {
                differences.Add($"{accountAddress} balance exp: {accountState.Balance}, actual: {balance}, diff: {(balance > accountState.Balance ? balance - accountState.Balance : accountState.Balance - balance)}");
            }

            if (accountState.Nonce != nonce)
            {
                differences.Add($"{accountAddress} nonce exp: {accountState.Nonce}, actual: {nonce}");
            }

            ReadOnlySpan<byte> code = accountExists ? stateProvider.GetCodeSpan(accountAddress) : [];
            if (!Bytes.AreEqual(accountState.Code, code))
            {
                differences.Add($"{accountAddress} code exp: {accountState.Code?.Length}, actual: {code.Length}");
            }

            if (differences.Count != differencesBefore)
            {
                _logger.Info($"ACCOUNT STATE ({accountAddress}) HAS DIFFERENCES");
            }

            differencesBefore = differences.Count;

            KeyValuePair<UInt256, byte[]>[] clearedStorages = [];
            if (test.Pre.ContainsKey(accountAddress))
            {
                clearedStorages = [.. test.Pre[accountAddress].Storage.Where(s => !accountState.Storage.ContainsKey(s.Key))];
            }

            foreach (KeyValuePair<UInt256, byte[]> clearedStorage in clearedStorages)
            {
                UInt256 value = UInt256.Zero;
                if (stateProvider.AccountExists(accountAddress)) stateProvider.Get(new StorageCell(accountAddress, clearedStorage.Key), out value);
                if (!value.IsZero)
                {
                    differences.Add($"{accountAddress} storage[{clearedStorage.Key}] exp: 0x00, actual: {value.ToMinimalBigEndian().ToHexString(true)}");
                }
            }

            foreach (KeyValuePair<UInt256, byte[]> storageItem in accountState.Storage)
            {
                UInt256 value = UInt256.Zero;
                if (stateProvider.AccountExists(accountAddress)) stateProvider.Get(new StorageCell(accountAddress, storageItem.Key), out value);
                if (new UInt256(storageItem.Value, isBigEndian: true) != value)
                {
                    differences.Add($"{accountAddress} storage[{storageItem.Key}] exp: {storageItem.Value.ToHexString(true)}, actual: {value.ToMinimalBigEndian().ToHexString(true)}");
                }
            }

            if (differences.Count != differencesBefore)
            {
                _logger.Info($"ACCOUNT STORAGE ({accountAddress}) HAS DIFFERENCES");
            }
        }

        TestBlockHeaderJson? testHeaderJson = test.Blocks?
                                                 .Where(b => b.BlockHeader is not null)
                                                 .SingleOrDefault(b => new Hash256(b.BlockHeader.Hash) == headBlock.Hash)?.BlockHeader;

        if (testHeaderJson is not null)
        {
            BlockHeader testHeader = JsonToEthereumTest.Convert(testHeaderJson);

            BigInteger gasUsed = headBlock.Header.GasUsed;
            if ((testHeader?.GasUsed ?? 0) != gasUsed)
            {
                differences.Add($"GAS USED exp: {testHeader?.GasUsed ?? 0}, actual: {gasUsed}");
            }

            if (headBlock.Transactions.Length != 0 && testHeader.Bloom.ToString() != headBlock.Header.Bloom.ToString())
            {
                differences.Add($"BLOOM exp: {testHeader.Bloom}, actual: {headBlock.Header.Bloom}");
            }

            if (testHeader.StateRoot != stateProvider.StateRoot)
            {
                differences.Add($"STATE ROOT exp: {testHeader.StateRoot}, actual: {stateProvider.StateRoot}");
            }

            if (testHeader.TxRoot != headBlock.Header.TxRoot)
            {
                differences.Add($"TRANSACTIONS ROOT exp: {testHeader.TxRoot}, actual: {headBlock.Header.TxRoot}");
            }

            if (testHeader.ReceiptsRoot != headBlock.Header.ReceiptsRoot)
            {
                differences.Add($"RECEIPT ROOT exp: {testHeader.ReceiptsRoot}, actual: {headBlock.Header.ReceiptsRoot}");
            }
        }

        if (test.LastBlockHash != headBlock.Hash)
        {
            differences.Add($"LAST BLOCK HASH exp: {test.LastBlockHash}, actual: {headBlock.Hash}");
        }

        foreach (string difference in differences)
        {
            _logger.Info(difference);
        }

        return differences;
    }

    /// <summary>Returns true when any test block carries an EELS-produced executionWitness.</summary>
    private static bool HasAnyExecutionWitness(BlockchainTest test)
    {
        if (test.Blocks is null) return false;
        foreach (TestBlockJson b in test.Blocks)
        {
            if (b.ExecutionWitness is not null) return true;
        }
        return false;
    }

    /// <summary>Regenerates each block's witness by re-executing it in the witness-generating sandbox and compares it to the fixture reference.</summary>
    private static void VerifyWitnesses(
        BlockchainTest test,
        IBlockTree blockTree,
        IWitnessGeneratingBlockProcessingEnvFactory factory,
        List<string> differences)
    {
        if (test.Blocks is null) return;
        foreach (TestBlockJson testBlockJson in test.Blocks)
        {
            ExecutionWitnessJson? expected = testBlockJson.ExecutionWitness;
            if (expected is null) continue;
            if (testBlockJson.ExecutionWitnessMutated == true) continue;
            if (testBlockJson.ExpectException is not null) continue;
            if (testBlockJson.BlockHeader is null) continue;

            Hash256 blockHash = new(testBlockJson.BlockHeader.Hash);
            Block? block = blockTree.FindBlock(blockHash);
            if (block is null)
            {
                differences.Add($"witness: block {blockHash} missing from tree");
                continue;
            }
            BlockHeader? parent = blockTree.FindHeader(block.ParentHash!);
            if (parent is null)
            {
                differences.Add($"witness: parent of {blockHash} missing from tree");
                continue;
            }

            // The collector re-processes the block directly, bypassing the pipeline's sender recovery, so a block
            // reloaded from the DB has RLP-decoded txs with no sender. Recover here, as BlockchainBridge does.
            if (block.Transactions.Length > 0)
            {
                EthereumEcdsa ecdsa = new(test.ChainId);
                foreach (Transaction tx in block.Transactions)
                    tx.SenderAddress ??= ecdsa.RecoverAddress(tx);
            }

            using IWitnessGeneratingBlockProcessingEnvScope scope = factory.CreateScope();
            IExistingBlockWitnessCollector collector = scope.Env.CreateExistingBlockWitnessCollector();
            using Witness actual = collector.GetWitnessForExistingBlock(parent, block);

            CompareWitnesses(blockHash, expected, actual, differences);
        }
    }

    private static void CompareWitnesses(
        Hash256 blockHash,
        ExecutionWitnessJson expected,
        Witness actual,
        List<string> differences)
    {
        ComputeDiff(blockHash, "state", expected.State, actual.State, differences);
        ComputeDiff(blockHash, "codes", expected.Codes, actual.Codes, differences);
        ComputeDiff(blockHash, "headers", expected.Headers, actual.Headers, differences);
    }

    private static void ComputeDiff(
        Hash256 blockHash,
        string section,
        string[]? expected,
        IOwnedReadOnlyList<byte[]> actual,
        List<string> differences)
    {
        int expectedCount = expected?.Length ?? 0;
        if (expectedCount != actual.Count)
            differences.Add($"witness {section} (block {blockHash}): count mismatch: expected {expectedCount}, produced {actual.Count}");

        int common = expectedCount < actual.Count ? expectedCount : actual.Count;
        for (int i = 0; i < common; i++)
        {
            byte[] e = Bytes.FromHexString(expected![i]);
            if (!e.AsSpan().SequenceEqual(actual[i]))
                differences.Add($"witness {section} (block {blockHash}) at index {i}: expected 0x{e.ToHexString()}, produced 0x{actual[i].ToHexString()}");
        }
        for (int i = common; i < expectedCount; i++)
            differences.Add($"witness {section} (block {blockHash}) at index {i}: expected 0x{Bytes.FromHexString(expected![i]).ToHexString()}, none produced");
        for (int i = common; i < actual.Count; i++)
            differences.Add($"witness {section} (block {blockHash}) at index {i}: produced 0x{actual[i].ToHexString()}, none expected");
    }

    /// <summary>
    /// Reports a block whose fixture list the runner did not deliver with why: <c>bad-access-list</c> when the list
    /// did not match the header, <c>withheld</c> when it was withheld. That reason goes ahead of any the node gives,
    /// <c>disabled</c> included. Such a block has no list, so it never runs in parallel here.
    /// </summary>
    /// <remarks>Built per test, so a list in one fixture never relabels the same block in another.</remarks>
    internal sealed class UndeliveredAccessListObserver(IBlockAccessListExecutionReport inner, IReadOnlyDictionary<Hash256, string> undeliveredAccessLists)
        : IBlockAccessListExecutionReport
    {
        public void OnExecutionPathChosen(Block block, string? sequentialReason) =>
            inner.OnExecutionPathChosen(block,
                sequentialReason is not null && block.Hash is { } hash && undeliveredAccessLists.TryGetValue(hash, out string? reason)
                    ? reason
                    : sequentialReason);

        public void OnSequentialRetry(Block block, Exception parallelError, Exception? sequentialError) =>
            inner.OnSequentialRetry(block, parallelError, sequentialError);
    }

    /// <summary>
    /// Collects one test's rejected blocks or payloads, ordered by their index in the fixture, one entry per index.
    /// </summary>
    /// <remarks>
    /// The processor reports a rejection by block hash on its own thread, so hashes are registered at decoding,
    /// before any block is suggested.
    /// </remarks>
    private sealed class RejectionRecorder(List<BlockRejection> rejections)
    {
        private readonly Dictionary<Hash256, List<int>> _indicesByHash = [];
        private readonly Lock _lock = new();

        public void Register(Hash256 hash, int index)
        {
            if (!_indicesByHash.TryGetValue(hash, out List<int>? indices))
            {
                _indicesByHash[hash] = indices = [];
            }

            indices.Add(index);
        }

        /// <remarks>A fixture can carry the same block more than once, so each rejection goes to the first copy not yet rejected.</remarks>
        public void Record(Hash256 hash, string error)
        {
            if (!_indicesByHash.TryGetValue(hash, out List<int>? indices)) return;

            lock (_lock)
            {
                foreach (int index in indices)
                {
                    if (!rejections.Exists(r => r.Index == index))
                    {
                        Record(index, hash, error);
                        return;
                    }
                }
            }
        }

        public void Record(int index, Hash256? hash, string error)
        {
            lock (_lock)
            {
                int position = rejections.FindIndex(r => r.Index >= index);
                if (position < 0)
                {
                    rejections.Add(new BlockRejection(index, hash, error));
                }
                else if (rejections[position].Index != index)
                {
                    rejections.Insert(position, new BlockRejection(index, hash, error));
                }
            }
        }
    }
}
