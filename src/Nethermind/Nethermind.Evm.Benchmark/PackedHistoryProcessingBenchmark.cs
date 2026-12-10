// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Toolchains.InProcess.NoEmit;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Init.Modules;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.TraceStore;
using Nethermind.Merge.Plugin;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.State;

namespace Nethermind.Evm.Benchmark;

/// <summary>Measures validated main execution, canonical adoption and durable packed-history catch-up.</summary>
/// <remarks>Fresh synthetic RocksDB state for every invocation; see scripts/packed-history-processing-benchmark.md.</remarks>
[Config(typeof(Config))]
[MemoryDiagnoser]
public class PackedHistoryProcessingBenchmark
{
    private const string CoreRevision = "3f59e0c12f0cab46f8102f70dfb6812a942ae050";
    private const string WriterSwitch = "Nethermind.Experimental.OtsPackedHistoryWriter";
    private const ulong GasLimit = 100_000_000;
    private const int FanoutWidth = 16;
    private const int RecipientCount = 512;
    private const int Warmups = 2;
    private static readonly Address Writer = new("0x00000000000000000000000000000000000000b1");
    private static readonly Address Router = new("0x00000000000000000000000000000000000000b2");
    private readonly PrivateKey _sender = TestItem.PrivateKeyA;
    private readonly Timing _timing = new();
    private readonly List<FixtureBlock> _fixture = [];
    private IContainer? _container;
    private MainProcessingContext _main = null!;
    private IBlockTree _tree = null!;
    private IBlockTracer _tracer = NullBlockTracer.Instance;
    private IndexBridge? _index;
    private Func<Block, Dictionary<Address, HashSet<int>>>? _takeCompleted;
    private BlockHeader _genesis = null!;
    private Block[] _blocks = [];
    private string _scratch = "";
    private string _evidence = "";
    private string _pristine = "";
    private string _working = "";
    private int _invocation;
    private int _blockCount;
    private int _finalityStep;
    private int _transactionScale;
    private bool _background;
    private bool _previousWriterSwitch;
    private bool _succeeded;
    private Sample? _sample;
    private ulong _nonce;
    private int _recipient;

    private sealed class Config : ManualConfig
    {
        public Config()
        {
            AddJob(Job.Default.WithToolchain(InProcessNoEmitToolchain.Instance)
                .WithInvocationCount(1).WithUnrollFactor(1).WithWarmupCount(Warmups).WithIterationCount(7).WithGcForce(true));
            AddColumn(StatisticColumn.Min, StatisticColumn.Median, StatisticColumn.P95);
        }
    }

    /// <summary>Synthetic transaction mix, with deterministic recipients and nonces.</summary>
    [ParamsSource(nameof(Shapes))]
    public string Shape { get; set; } = "Mixed";

    /// <summary>All workload shapes, or a single explicitly selected native qualification workload.</summary>
    public static IEnumerable<string> Shapes
    {
        get
        {
            string? selected = Environment.GetEnvironmentVariable("NETHERMIND_PK64_SHAPE");
            if (selected is null) return ["Mixed", "Fanout", "Transfers"];
            if (selected is "Mixed" or "Fanout" or "Transfers") return [selected];
            throw new InvalidOperationException("NETHERMIND_PK64_SHAPE must be Mixed, Fanout or Transfers.");
        }
    }

    /// <summary>Enables the registered main-only collector and packed-history writer, never full traces.</summary>
    [Params(false, true)]
    public bool IndexEnabled { get; set; }

    /// <summary>Runs the production collector without an index, validating membership inside the measured loop.</summary>
    public bool CollectorOnly { get; set; }

    /// <summary>Number of blocks whose collected membership was checked in the measured loop.</summary>
    public int CollectorValidatedBlocks { get; private set; }

    /// <summary>Actual tracer implementation used for measured processing.</summary>
    public string CollectorImplementation => _tracer.GetType().FullName ?? throw new InvalidOperationException("Unnamed tracer.");

    /// <summary>Whether either packed-history index service is registered in the current container.</summary>
    public bool IndexServiceRegistered
    {
        get
        {
            Assembly assembly = typeof(TraceStorePlugin).Assembly;
            return Container.IsRegistered(assembly.GetType("Nethermind.JsonRpc.TraceStore.Ots.PackedHistory", throwOnError: true)
                ?? throw new InvalidOperationException("Packed history type missing.")) ||
                Container.IsRegistered(assembly.GetType("Nethermind.JsonRpc.TraceStore.Ots.TraceAddressIndex", throwOnError: true)
                ?? throw new InvalidOperationException("Address index type missing."));
        }
    }

    /// <summary>Uses Amsterdam with a supplied valid BAL instead of Osaka without BAL.</summary>
    [Params(false, true)]
    public bool BalEnabled { get; set; }

    /// <summary>Holds finality at genesis until the final advance instead of signalling head minus 64.</summary>
    [Params(false, true)]
    public bool HoldFinality { get; set; }

    private IContainer Container => _container ?? throw new InvalidOperationException("No fixture container is open.");
    private IReleaseSpec Spec => BalEnabled ? Amsterdam.Instance : Osaka.Instance;
    private string Case => $"{Shape}-bal{BalEnabled}-index{IndexEnabled}-hold{HoldFinality}" + (CollectorOnly ? "-collectorOnly" : "");
    private int WriterCallsPerBlock => Shape == "Mixed" ? 16 * _transactionScale : 0;
    private int RouterCallsPerBlock => (Shape == "Fanout" ? 48 : Shape == "Mixed" ? 8 : 0) * _transactionScale;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _blockCount = int.TryParse(Environment.GetEnvironmentVariable("NETHERMIND_PK64_BLOCKS"), out int count) ? count : 128;
        if (_blockCount is < 1 or > 256) throw new InvalidOperationException("NETHERMIND_PK64_BLOCKS must be in [1,256].");
        string? finalityStep = Environment.GetEnvironmentVariable("NETHERMIND_PK64_FINALITY_STEP");
        _finalityStep = string.IsNullOrEmpty(finalityStep) ? 1 : int.Parse(finalityStep);
        Require(_finalityStep is 1 or 32, "NETHERMIND_PK64_FINALITY_STEP must be 1 or 32.");
        string? transactionScale = Environment.GetEnvironmentVariable("NETHERMIND_PK64_TRANSACTION_SCALE");
        _transactionScale = string.IsNullOrEmpty(transactionScale) ? 1 : int.Parse(transactionScale);
        Require(_transactionScale is 1 or 4, "NETHERMIND_PK64_TRANSACTION_SCALE must be 1 or 4.");
        string mode = Environment.GetEnvironmentVariable("NETHERMIND_PK64_SCHEDULING") ?? "serial";
        if (mode is not ("serial" or "background")) throw new InvalidOperationException("Scheduling must be serial or background.");
        _background = mode == "background";
        Require(!CollectorOnly || !IndexEnabled, "Collector-only mode cannot enable the index.");
        Require(!CollectorOnly || !_background, "Collector-only mode requires serial scheduling.");
        if (AppContext.GetData("Nethermind.Ots.PackedHistoryPath") is not null)
            throw new InvalidOperationException("An external packed-history path is forbidden.");
        if (AppContext.TryGetSwitch("Nethermind.Experimental.OtsPositionSidecarP1", out bool positions) && positions)
            throw new InvalidOperationException("The P1 sidecar must be disabled.");
        AppContext.TryGetSwitch(WriterSwitch, out _previousWriterSwitch);
        AppContext.SetSwitch(WriterSwitch, false);
        _scratch = Path.Combine(Path.GetTempPath(), "nethermind-pk64-" + Guid.NewGuid().ToString("N"));
        _pristine = Path.Combine(_scratch, "pristine");
        _working = Path.Combine(_scratch, "working");
        _evidence = Path.Combine(Environment.GetEnvironmentVariable("NETHERMIND_PK64_EVIDENCE") ?? Directory.GetCurrentDirectory(),
            "packed-history-evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratch);
        Directory.CreateDirectory(_evidence);
        try
        {
            WriteProof();
            BuildContainer(null, indexed: false);
            _genesis = CreateGenesis();
            ProduceSegment();
            CloseContainer();
            BuildContainer(_pristine, indexed: false);
            BlockHeader diskGenesis = CreateGenesis();
            Require(diskGenesis.Hash == _genesis.Hash, "Pristine RocksDB genesis differs from production fixture.");
            Container.Resolve<IWorldStateManager>().FlushCache(CancellationToken.None);
            CloseContainer();
            WriteManifest();
        }
        catch (Exception error)
        {
            RecordFailure(error);
            try
            {
                CloseContainer();
                if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
            }
            finally
            {
                AppContext.SetSwitch(WriterSwitch, _previousWriterSwitch);
            }
            throw;
        }
    }

    [IterationSetup]
    public void IterationSetup()
    {
        CloseContainer();
        if (Directory.Exists(_working)) Directory.Delete(_working, recursive: true);
        CopyDirectory(_pristine, _working);
        AppContext.SetSwitch(WriterSwitch, IndexEnabled);
        BuildContainer(_working, IndexEnabled);
        Require(_tree.Head?.Hash == _genesis.Hash, "Working copy must start at the pristine genesis.");
        _tree.ForkChoiceUpdated(_genesis.Hash, _genesis.Hash);
        _blocks = new Block[_fixture.Count];
        IBlockAccessListStore lists = Container.Resolve<IBlockAccessListStore>();
        IBlockPreprocessorStep[] steps = [.. Container.Resolve<IEnumerable<IBlockPreprocessorStep>>()];
        BlockHeader parent = _genesis;
        for (int i = 0; i < _fixture.Count; i++)
        {
            FixtureBlock entry = _fixture[i];
            Block block = Rlp.Decode<Block>(entry.EncodedBlock) ?? throw new InvalidDataException("Fixture block did not decode.");
            block.Header.Hash = block.Header.CalculateHash();
            block.Header.IsPostMerge = true;
            Require(block.Hash == entry.Hash, "Decoded fixture block hash changed.");
            _tree.SuggestBlock(block, BlockTreeSuggestOptions.None);
            if (entry.Bal is { } bal) lists.Insert(block.Number, entry.Hash, bal);
            foreach (IBlockPreprocessorStep step in steps) step.RecoverDataForQueuedProcessing(block);
            Require((block.BlockAccessList is not null) == BalEnabled, "Queued BAL recovery does not match the fork.");
            ValidateSuggested(block, parent, "decoded");
            _blocks[i] = block;
            parent = block.Header;
        }
        CollectorValidatedBlocks = 0;
        if (CollectorOnly)
        {
            Require(!IndexEnabled && !_background && !IndexServiceRegistered, "Collector-only mode must have no index service or background worker.");
            Type type = typeof(TraceStorePlugin).Assembly.GetType("Nethermind.JsonRpc.TraceStore.Ots.PackedHistoryBlockTracer", throwOnError: true)
                ?? throw new InvalidOperationException("Packed collector type missing.");
            ConstructorInfo constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            object?[] defaults = constructor.GetParameters().Select(static parameter => parameter.HasDefaultValue
                ? parameter.DefaultValue : throw new InvalidOperationException("Packed collector constructor requires optional defaults.")).ToArray();
            _tracer = (IBlockTracer)constructor.Invoke(defaults);
            MethodInfo take = type.GetMethod("TakeCompleted", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Packed collector completion method missing.");
            _takeCompleted = take.CreateDelegate<Func<Block, Dictionary<Address, HashSet<int>>>>(_tracer);
        }
        _timing.Reset();
        _timing.RequireValidation = true;
        IDbFactory factory = Container.Resolve<IDbFactory>();
        foreach (string name in new[] { DbNames.State, DbNames.Blocks, DbNames.Receipts })
        {
            string path = factory.GetFullDbPath(new(name, name));
            Require(Path.IsPathFullyQualified(path) && Directory.Exists(path)
                && Directory.EnumerateFiles(path, "CURRENT", SearchOption.AllDirectories).Any(),
                $"Measured {name} store must be an opened RocksDB database, not {factory.GetType().FullName} at {path}.");
        }
        if (_invocation == 0 && OperatingSystem.IsLinux())
        {
            using Process process = Process.GetCurrentProcess();
            string[] native = process.Modules.Cast<ProcessModule>().Select(static m => m.FileName)
                .Where(static p => p.Contains("rocksdb", StringComparison.OrdinalIgnoreCase)).ToArray();
            Require(native.Length > 0, "No loaded native RocksDB library found.");
            string proof = JsonSerializer.Serialize(new { loadedNativeRocksDb = native });
            File.WriteAllText(Path.Combine(_evidence, "native.json"), proof);
            Console.WriteLine("// PK64_NATIVE " + proof);
        }
        _index = IndexEnabled ? IndexBridge.Resolve(Container) : null;
        if (_background) _index?.Start();
        _invocation++;
        _succeeded = false;
        _sample = null;
    }

    [Benchmark]
    public void ProcessSegment()
    {
        try
        {
            ProcessSegmentCore();
        }
        catch (Exception error)
        {
            RecordFailure(error);
            throw;
        }
    }

    private void ProcessSegmentCore()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
        CancellationToken token = timeout.Token;
        using Process process = Process.GetCurrentProcess();
        TimeSpan cpuBefore = process.TotalProcessorTime;
        long allocatedBefore = GC.GetTotalAllocatedBytes();
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        long? writeBefore = PhysicalWrites();
        long start = Stopwatch.GetTimestamp();
        long drainTicks = 0;
        int peakObservedLag = 0;
        int peakUnfinalized = 0;
        int? peakTailRecords = null;
        long? peakTailBytes = null;
        int? peakCanonicalTailBlocks = null;
        BlockHeader parent = _genesis;
        int finalizedHeight = 0;
        for (int i = 0; i < _blocks.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Block[] processed = _main.BranchProcessor.Process(parent, [_blocks[i]], ProcessingOptions.StoreReceipts, _tracer, token);
            Require(processed.Length == 1 && processed[0].Hash == _fixture[i].Hash, "Validated processing returned a different block.");
            Block block = processed[0];
            Require(_tree.TryUpdateMainChain(block.Header, wereProcessed: true, forceUpdateHeadBlock: true, block), "Canonical adoption failed.");
            Require(_tree.Head?.Hash == block.Hash, "Processed block was not adopted as head.");
            if (CollectorOnly) VerifyCollectedMembership(block, i);
            if (!_background && _index is { } sampledIndex)
            {
                peakObservedLag = Math.Max(peakObservedLag, i + 1 - sampledIndex.CoverageTo());
                if (sampledIndex.TailStatus() is { } tail)
                {
                    peakTailRecords = Math.Max(peakTailRecords ?? 0, tail.Records);
                    peakTailBytes = Math.Max(peakTailBytes ?? 0, tail.Bytes);
                    peakCanonicalTailBlocks = Math.Max(peakCanonicalTailBlocks ?? 0, tail.CanonicalBlocks);
                }
            }
            peakUnfinalized = Math.Max(peakUnfinalized, i + 1 - finalizedHeight);
            long drainStart = Stopwatch.GetTimestamp();
            if (!HoldFinality && i >= 64)
            {
                finalizedHeight = (i + 1 - 64) / _finalityStep * _finalityStep;
                Hash256 finalized = finalizedHeight == 0 ? _genesis.Hash! : _fixture[finalizedHeight - 1].Hash;
                _tree.ForkChoiceUpdated(finalized, finalized);
                Require(_tree.FinalizedHash == finalized && _tree.SafeHash == finalized, "In-segment finality signal was not applied.");
            }
            if (!_background) _index?.Drain(token);
            drainTicks += Stopwatch.GetTimestamp() - drainStart;
            parent = block.Header;
        }
        Require(!CollectorOnly || CollectorValidatedBlocks == _fixture.Count, "Collector did not validate every fixture block.");
        long finalStart = Stopwatch.GetTimestamp();
        _tree.ForkChoiceUpdated(parent.Hash, parent.Hash);
        if (_index is { } index)
        {
            if (_background) index.AwaitCompletedWork((ulong)_blocks.Length, token);
            else index.Drain(token);
        }
        long finalAdvanceTicks = Stopwatch.GetTimestamp() - finalStart;
        drainTicks += finalAdvanceTicks;
        long flushStart = Stopwatch.GetTimestamp();
        Container.Resolve<IWorldStateManager>().FlushCache(token);
        long end = Stopwatch.GetTimestamp();
        _sample = new Sample(_invocation, Stopwatch.GetElapsedTime(start, end).TotalMilliseconds,
            TicksMs(_timing.ProcessTicks), TicksMs(drainTicks), TicksMs(finalAdvanceTicks), Stopwatch.GetElapsedTime(flushStart, end).TotalMilliseconds,
            (process.TotalProcessorTime - cpuBefore).TotalMilliseconds, GC.GetTotalAllocatedBytes() - allocatedBefore,
            GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2,
            writeBefore is { } before && PhysicalWrites() is { } after ? after - before : null,
            process.WorkingSet64, process.PeakWorkingSet64, 0, IndexEnabled && !_background ? peakObservedLag : null,
            peakUnfinalized, peakTailRecords, peakTailBytes, peakCanonicalTailBlocks,
            _background ? "background-including-poll-wait-and-housekeeping" : "serial-inclusive-work");
        _succeeded = true;
    }

    [IterationCleanup]
    public void IterationCleanup()
    {
        try
        {
            if (_succeeded)
            {
                VerifyAcceptedSegment();
                VerifyStorageCounters(_timing.Results[^1].Item1.Header, "measured");
                if (_index is { } index) VerifyMembership(index);
                _sample = _sample is { } captured ? captured with { LogicalDbFileBytes = DirectoryBytes(_working) } : null;
                bool parallelBal = _main.LifetimeScope.Resolve<BlockAccessListManager>().ParallelExecutionEnabled;
                Require(parallelBal == (BalEnabled && !IndexEnabled), "Actual BAL execution policy differs from the requested arm.");
                (int Records, long Bytes, int CanonicalBlocks)? finalTail = _index?.TailStatus();
                string sample = JsonSerializer.Serialize(new
                {
                    Case,
                    sample = _sample,
                    verified = true,
                    indexImplementation = _index?.Implementation ?? "none",
                    balParallelExecution = parallelBal,
                    postTimedTailRecords = finalTail?.Records,
                    postTimedTailBytes = finalTail?.Bytes,
                    postTimedCanonicalTailBlocks = finalTail?.CanonicalBlocks
                });
                File.AppendAllText(Path.Combine(_evidence, "samples.jsonl"), sample + Environment.NewLine);
                Console.WriteLine("// PK64_SAMPLE " + sample);
            }
        }
        catch (Exception error)
        {
            RecordFailure(error);
            throw;
        }
        finally
        {
            foreach (Block block in _blocks) block.DisposeAccountChanges();
            CloseContainer();
        }
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        try
        {
            CloseContainer();
            if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
        }
        finally
        {
            AppContext.SetSwitch(WriterSwitch, _previousWriterSwitch);
        }
        Console.WriteLine($"// PK64 evidence retained at {_evidence}; raw samples include jitting/warmup invocations. BDN identifies measured iterations.");
    }

    private void BuildContainer(string? path, bool indexed)
    {
        TraceStoreConfig traceConfig = new() { Enabled = false, AddressIndexEnabled = indexed, AddressIndexLag = 0, BlocksToKeep = 0 };
        JsonRpcConfig rpcConfig = new();
        TraceStorePlugin plugin = new(traceConfig, rpcConfig);
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { TerminalTotalDifficulty = UInt256.Zero },
            Allocations = [],
            Genesis = WithForkFields(Build.A.Block.Genesis.WithDifficulty(0).WithGasLimit(GasLimit).WithBaseFeePerGas(1.GWei), parent: null).TestObject
        };
        ConfigProvider config = new(new FlatDbConfig { Enabled = false }, new InitConfig { BaseDbPath = path ?? "unused-pk64-memdb" },
            new PruningConfig { Mode = PruningMode.None }, traceConfig, rpcConfig);
        ContainerBuilder builder = new();
        builder.AddModule(new TestNethermindModule(config, chainSpec))
            .AddModule(new TestMergeModule())
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Spec) { TerminalTotalDifficulty = UInt256.Zero })
            .AddSingleton<IMergeConfig>(new MergeConfig { TerminalTotalDifficulty = "0" })
            .AddSingleton<ISyncConfig>(new SyncConfig { ReconstructFinalizedStateFromBlockAccessLists = false })
            .AddSingleton<ITraceStoreConfig>(traceConfig)
            .AddSingleton<IJsonRpcConfig>(rpcConfig)
            .AddSingleton<IReceiptConfig>(new ReceiptConfig { StoreReceipts = true, DeferredPersistence = false });
        if (plugin.Enabled) builder.AddModule(plugin.Module);
        // Last main module: includes the plugin's validation/staging decorator in ProcessOne timing.
        builder.AddSingleton<IMainProcessingModule>(new TimingModule(_timing));
        if (path is not null) builder.AddSingleton<IDbFactory, RocksDbFactory>();
        _container = builder.Build();
        _main = _container.Resolve<MainProcessingContext>();
        _tree = _container.Resolve<IBlockTree>();
        IBlockTracer[] registered = [.. _main.LifetimeScope.Resolve<IEnumerable<IBlockTracer>>()];
        Require(!indexed || registered.Length > 0, "Indexed arm has no registered MAIN collector.");
        Require(indexed || registered.Length == 0, "Baseline unexpectedly has registered tracers.");
        CompositeBlockTracer composite = new();
        composite.AddRange(registered);
        _tracer = registered.Length == 0 ? NullBlockTracer.Instance : composite;
        Require(!traceConfig.Enabled, "Full TraceStore is forbidden.");
        Require(!_container.IsRegisteredWithKey<IDb>(TraceStorePlugin.DbName), "TraceStore DB is registered.");
        Require(!_container.IsRegistered<ITraceSerializer<ParityLikeTxTrace>>(), "Full-trace serializer is registered.");
        Require(_container.Resolve<IPruningConfig>().Mode == PruningMode.None, "Archive trie state must not prune.");
        Require(!_container.Resolve<ISyncConfig>().ReconstructFinalizedStateFromBlockAccessLists, "BAL reconstruction is forbidden.");
    }

    private BlockHeader CreateGenesis()
    {
        IWorldState state = _main.WorldState;
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            state.CreateAccount(_sender.Address, 1_000_000_000.Ether);
            state.CreateAccount(Writer, UInt256.Zero);
            // Existing slots avoid EIP-8037 slot-creation state gas in this update workload.
            state.Set(new StorageCell(Writer, UInt256.Zero), UInt256.One);
            state.InsertCode(Writer, Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD).PushData(1).Op(Instruction.ADD)
                .PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done, Spec);
            Prepare router = Prepare.EvmCode;
            for (int i = 0; i < FanoutWidth; i++)
            {
                Address leaf = Leaf(i);
                state.CreateAccount(leaf, UInt256.Zero);
                state.Set(new StorageCell(leaf, UInt256.Zero), UInt256.One);
                state.InsertCode(leaf, Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD).PushData(1).Op(Instruction.ADD)
                    .PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done, Spec);
                router.Call(leaf, 100_000).Op(Instruction.POP);
            }
            state.CreateAccount(Router, UInt256.Zero);
            state.InsertCode(Router, router.Op(Instruction.STOP).Done, Spec);
            for (int i = 0; i < RecipientCount; i++) state.CreateAccount(Recipient(i), UInt256.One);
            foreach (Address address in (Address[])[Eip7002Constants.WithdrawalRequestPredeployAddress,
                Eip7251Constants.ConsolidationRequestPredeployAddress, Eip8282Constants.BuilderDepositRequestPredeployAddress,
                Eip8282Constants.BuilderExitRequestPredeployAddress])
            {
                state.CreateAccount(address, UInt256.Zero);
                state.InsertCode(address, new byte[] { 0x00 }, Spec);
            }
            state.Commit(Spec);
            state.RecalculateStateRoot();
            Block genesis = WithForkFields(Build.A.Block.Genesis.WithDifficulty(0).WithStateRoot(state.StateRoot)
                .WithGasLimit(GasLimit).WithBaseFeePerGas(1.GWei), parent: null).TestObject;
            genesis.Header.IsPostMerge = true;
            state.CommitTree(0);
            _tree.SuggestBlock(genesis, BlockTreeSuggestOptions.None);
            Require(_tree.TryUpdateMainChain(genesis.Header, true, true, genesis), "Genesis adoption failed.");
            return genesis.Header;
        }
    }

    private BlockBuilder WithForkFields(BlockBuilder builder, BlockHeader? parent)
    {
        builder.WithNonce(0);
        if (Spec.WithdrawalsEnabled) builder.WithWithdrawals(Array.Empty<Withdrawal>());
        if (Spec.IsEip4844Enabled) builder.WithBlobGasUsed(0).WithExcessBlobGas(BlobGasCalculator.CalculateExcessBlobGas(parent, Spec));
        if (Spec.IsBeaconBlockRootAvailable) builder.WithParentBeaconBlockRoot(Keccak.Zero);
        if (Spec.RequestsEnabled) builder.WithEmptyRequestsHash();
        if (Spec.BlockLevelAccessListsEnabled) builder.WithBlockAccessListHash(Keccak.OfAnEmptySequenceRlp);
        if (Spec.IsEip7843Enabled) builder.WithSlotNumber(parent is null ? 0UL : (parent.SlotNumber ?? 0) + 1);
        if (Spec.IsEip7668Enabled) builder.WithBloom(Bloom.ZeroLength);
        return builder;
    }

    private void ValidateSuggested(Block block, BlockHeader parent, string phase)
    {
        IBlockValidator validator = _main.LifetimeScope.Resolve<IBlockValidator>();
        Require(validator.ValidateSuggestedBlock(block, parent, out string? reason, validateHashes: true),
            $"{phase} suggested block {block.Number} is invalid: {reason}");
    }

    private void ProduceSegment()
    {
        _nonce = 0;
        _recipient = 0;
        BlockHeader parent = _genesis;
        for (int i = 0; i < _blockCount; i++)
        {
            Transaction[] txs = BuildTransactions();
            Block suggested = WithForkFields(Build.A.Block.WithParent(parent).WithDifficulty(0).WithGasLimit(GasLimit)
                .WithBaseFeePerGas(BaseFeeCalculator.Calculate(parent, Spec)).WithTimestamp(parent.Timestamp + 12).WithTransactions(txs), parent).TestObject;
            suggested.Header.IsPostMerge = true;
            BlockReceiptsTracer receipts = new();
            Block produced = _main.BranchProcessor.Process(parent, [suggested], ProcessingOptions.NoValidation, receipts)[0];
            Require(receipts.TxReceipts.Length == txs.Length, "Production receipt count differs.");
            foreach (TxReceipt receipt in receipts.TxReceipts)
                Require(receipt.StatusCode == StatusCode.Success, $"Production transaction failed: {receipt.Error}");
            produced.Header.Hash = produced.Header.CalculateHash();
            ValidateSuggested(produced, parent, "produced");
            _tree.Insert(produced.Header);
            byte[]? bal = produced.EncodedBlockAccessList;
            Require((bal is not null) == BalEnabled, "Production BAL does not match fork.");
            if (bal is not null) Require(Keccak.Compute(bal) == produced.Header.BlockAccessListHash, "Production BAL hash differs.");
            _fixture.Add(new FixtureBlock(Rlp.Encode(produced), produced.Hash ?? throw new InvalidOperationException("No block hash."),
                produced.StateRoot ?? throw new InvalidOperationException("No state root."),
                produced.ReceiptsRoot ?? throw new InvalidOperationException("No receipts root."),
                bal, receipts.TxReceipts.ToArray().Select(EncodeReceipt).ToArray(), ExpectedMembership(txs), produced.GasUsed));
            parent = produced.Header;
            produced.DisposeAccountChanges();
        }
        VerifyStorageCounters(parent, "producer");
    }

    private void VerifyStorageCounters(BlockHeader lastHeader, string phase)
    {
        IWorldState state = _main.WorldState;
        using (state.BeginScope(lastHeader))
        {
            Check(Writer, WriterCallsPerBlock);
            for (int i = 0; i < FanoutWidth; i++) Check(Leaf(i), RouterCallsPerBlock);
        }

        void Check(Address address, int incrementsPerBlock)
        {
            UInt256 expected = (UInt256)(ulong)(1 + _blockCount * incrementsPerBlock);
            state.Get(new StorageCell(address, UInt256.Zero), out UInt256 actual);
            Require(actual == expected, $"{phase} counter {address}: expected {expected}, got {actual}; a storage update or internal CALL did not complete.");
        }
    }

    private Transaction[] BuildTransactions()
    {
        List<Transaction> txs = [];
        int transfers = (Shape == "Transfers" ? 96 : Shape == "Mixed" ? 48 : 8) * _transactionScale;
        for (int i = 0; i < transfers; i++)
            txs.Add(Sign(Build.A.Transaction.WithTo(Recipient(_recipient++ % RecipientCount)).WithValue(1.Wei).WithGasLimit(21_000)));
        for (int i = 0; i < WriterCallsPerBlock; i++) txs.Add(Sign(Build.A.Transaction.WithTo(Writer).WithGasLimit(100_000)));
        for (int i = 0; i < RouterCallsPerBlock; i++) txs.Add(Sign(Build.A.Transaction.WithTo(Router).WithGasLimit(2_000_000)));
        return [.. txs];
    }

    private Transaction Sign(TransactionBuilder<Transaction> builder) => builder.WithType(TxType.EIP1559).WithNonce(_nonce++)
        .WithMaxFeePerGas((_transactionScale == 4 ? 16 : 2).GWei).WithMaxPriorityFeePerGas(1.GWei).SignedAndResolved(_sender).TestObject;

    private Dictionary<Address, int[]> ExpectedMembership(Transaction[] txs)
    {
        Dictionary<Address, List<int>> groups = [];
        for (int i = 0; i < txs.Length; i++)
        {
            Add(_sender.Address, i);
            Address target = txs[i].To ?? throw new InvalidOperationException("Only calls/transfers belong in this fixture.");
            Add(target, i);
            if (target == Router) for (int leaf = 0; leaf < FanoutWidth; leaf++) Add(Leaf(leaf), i);
        }
        return groups.ToDictionary(static p => p.Key, static p => p.Value.ToArray());
        void Add(Address address, int position)
        {
            if (!groups.TryGetValue(address, out List<int>? positions)) groups[address] = positions = [];
            positions.Add(position);
        }
    }

    private void VerifyAcceptedSegment()
    {
        Require(_timing.Results.Count == _fixture.Count, "MAIN ProcessOne did not execute once per block.");
        Require(_tree.Head?.Hash == _fixture[^1].Hash && _tree.FinalizedHash == _fixture[^1].Hash &&
            _tree.SafeHash == _fixture[^1].Hash, "Head/finality/safe proof differs.");
        for (int i = 0; i < _fixture.Count; i++)
        {
            FixtureBlock expected = _fixture[i];
            (Block block, TxReceipt[] receipts) = _timing.Results[i];
            Require(block.Hash == expected.Hash && block.StateRoot == expected.StateRoot && block.ReceiptsRoot == expected.ReceiptsRoot,
                $"Processed identities differ at block {i + 1}.");
            Require(_tree.IsMainChain(block.Header), $"Block {i + 1} is not canonical.");
            Require(receipts.Length == expected.Receipts.Length, "Measured receipt count differs.");
            for (int p = 0; p < receipts.Length; p++)
                Require(receipts[p].StatusCode == StatusCode.Success && EncodeReceipt(receipts[p]).AsSpan().SequenceEqual(expected.Receipts[p]),
                    $"Measured receipt differs at block {i + 1} transaction {p}.");
        }
    }

    private void VerifyCollectedMembership(Block block, int fixtureIndex)
    {
        Require(CollectorValidatedBlocks == fixtureIndex, "Collector block validation order differs.");
        Func<Block, Dictionary<Address, HashSet<int>>> take = _takeCompleted
            ?? throw new InvalidOperationException("Collector completion delegate missing.");
        Dictionary<Address, HashSet<int>> actual = take(block);
        Dictionary<Address, int[]> expected = _fixture[fixtureIndex].Membership;
        Require(actual.Count == expected.Count, "Collector address count differs.");
        foreach (KeyValuePair<Address, int[]> group in expected)
        {
            if (!actual.TryGetValue(group.Key, out HashSet<int>? positions) || positions.Count != group.Value.Length)
                throw new InvalidOperationException("Collector address or position count differs.");
            foreach (int position in group.Value)
                Require(positions.Contains(position), "Collector transaction position differs.");
        }
        CollectorValidatedBlocks++;
    }

    private void VerifyMembership(IndexBridge index)
    {
        HashSet<Address> addresses = [_sender.Address, Writer, Router, Address.Zero,
            Eip7002Constants.WithdrawalRequestPredeployAddress, Eip7251Constants.ConsolidationRequestPredeployAddress,
            Eip8282Constants.BuilderDepositRequestPredeployAddress, Eip8282Constants.BuilderExitRequestPredeployAddress];
        for (int i = 0; i < RecipientCount; i++) addresses.Add(Recipient(i));
        for (int i = 0; i < FanoutWidth; i++) addresses.Add(Leaf(i));
        foreach (Address address in addresses)
        {
            List<int> blocks = [];
            List<int[]> positions = [];
            for (int i = 0; i < _fixture.Count; i++)
                if (_fixture[i].Membership.TryGetValue(address, out int[]? matches)) { blocks.Add(i + 1); positions.Add(matches); }
            foreach (bool backwards in new[] { false, true })
            {
                object found = index.Find(address, 1, (ulong)_fixture.Count, backwards);
                int[] actualBlocks = IndexBridge.Property<int[]>(found, "Blocks");
                int[][] actualPositions = IndexBridge.Property<int[][]>(found, "Positions");
                Hash256[] hashes = IndexBridge.Property<Hash256[]>(found, "Hashes");
                Require(actualBlocks.Length == blocks.Count && actualPositions.Length == blocks.Count && hashes.Length == blocks.Count,
                    $"Membership block count differs for {address}.");
                for (int i = 0; i < blocks.Count; i++)
                {
                    int expectedIndex = backwards ? blocks.Count - 1 - i : i;
                    int number = blocks[expectedIndex];
                    Require(actualBlocks[i] == number && hashes[i] == _fixture[number - 1].Hash &&
                        actualPositions[i].Order().SequenceEqual(positions[expectedIndex]), $"Membership differs for {address} block {number}.");
                }
            }
        }
        index.RequireCoverage(_sender.Address, (ulong)_fixture.Count);
    }

    private void WriteManifest()
    {
        for (int i = 0; i < _fixture.Count; i++)
        {
            FixtureBlock entry = _fixture[i];
            string line = JsonSerializer.Serialize(new
            {
                Shape,
                BalEnabled,
                number = i + 1,
                hash = entry.Hash.ToString(),
                state = entry.StateRoot.ToString(),
                receipts = entry.ReceiptsRoot.ToString(),
                gasUsed = entry.GasUsed,
                gasLimit = GasLimit,
                transactions = entry.Receipts.Length,
                blockSha256 = Convert.ToHexString(SHA256.HashData(entry.EncodedBlock)),
                balSha256 = entry.Bal is null ? null : Convert.ToHexString(SHA256.HashData(entry.Bal)),
                receiptSha256 = entry.Receipts.Select(static r => Convert.ToHexString(SHA256.HashData(r))),
                membership = entry.Membership.OrderBy(static p => p.Key.ToString()).Select(static p => new { address = p.Key.ToString(), positions = p.Value })
            });
            File.AppendAllText(Path.Combine(_evidence, "manifest.jsonl"), line + Environment.NewLine);
            Console.WriteLine("// PK64_MANIFEST " + line);
        }
    }

    private void WriteProof()
    {
        string source = Path.Combine(Git("rev-parse", "--show-toplevel"),
            "src/Nethermind/Nethermind.Evm.Benchmark/PackedHistoryProcessingBenchmark.cs");
        string revision = Git("rev-parse", "HEAD");
        string ancestor = Git("merge-base", CoreRevision, "HEAD");
        Require(ancestor == CoreRevision, "Candidate is not based on the agreed core revision.");
        string changed = Git("diff", "--name-only", CoreRevision, "--", "src/Nethermind");
        foreach (string path in changed.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Require(path.StartsWith("src/Nethermind/Nethermind.JsonRpc.TraceStore", StringComparison.Ordinal) ||
                path == "src/Nethermind/Nethermind.Evm.Benchmark/PackedHistoryProcessingBenchmark.cs" ||
                path == "src/Nethermind/Nethermind.Evm.Benchmark/Nethermind.Evm.Benchmark.csproj", "Unagreed core change: " + path);
        string proof = JsonSerializer.Serialize(new
        {
            Case,
            core = CoreRevision,
            candidate = revision,
            fixtureSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))),
            fixtureSha256Scope = "Benchmark source file, not workload bytes; workload identity is the complete manifest.jsonl digest.",
            assemblyPath = typeof(PackedHistoryProcessingBenchmark).Assembly.Location,
            assemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(PackedHistoryProcessingBenchmark).Assembly.Location))),
            pluginAssemblyPath = typeof(TraceStorePlugin).Assembly.Location,
            pluginAssemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(TraceStorePlugin).Assembly.Location))),
            availablePackedCoordinator = typeof(TraceStorePlugin).Assembly.GetType("Nethermind.JsonRpc.TraceStore.Ots.PackedHistory")?.FullName
                ?? "Nethermind.JsonRpc.TraceStore.Ots.TraceAddressIndex",
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            blocks = _blockCount,
            transactionScale = _transactionScale,
            scheduling = _background ? "background" : "serial-inclusive-work",
            indexSampling = _background ? "outside-timer" : "per-block-no-background-worker",
            evidence = _evidence,
            scratch = _scratch,
            finalityStep = _finalityStep,
            finality = HoldFinality ? "genesis-held-then-head" : _finalityStep == 1
                ? "head-minus-64-then-head" : "epoch32-head-minus-64-then-head",
            traceStoreEnabled = false,
            pageCache = "not-dropped",
            disposalTimed = false,
            suggestedBlockValidation = "production-validateHashes-true-before-timing"
        });
        File.WriteAllText(Path.Combine(_evidence, "proof.json"), proof);
        Console.WriteLine("// PK64_PROOF " + proof);
    }

    private static string Git(params string[] arguments)
    {
        ProcessStartInfo info = new("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("Could not start git for revision proof.");
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Require(process.ExitCode == 0, "Git revision proof failed: " + error);
        return output.Trim();
    }

    private void RecordFailure(Exception error)
    {
        string failure = JsonSerializer.Serialize(new { Case, invocation = _invocation, error = error.ToString() });
        File.AppendAllText(Path.Combine(_evidence, "failures.jsonl"), failure + Environment.NewLine);
        Console.WriteLine("// PK64_FAILURE " + failure);
    }

    private void CloseContainer()
    {
        IContainer? container = _container;
        _container = null;
        _takeCompleted = null;
        if (CollectorOnly) _tracer = NullBlockTracer.Instance;
        // MainProcessingContext and the index are async-disposable; this also joins the background worker.
        if (container is not null) container.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _index = null;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
    }

    private static long DirectoryBytes(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(static f => new FileInfo(f).Length);
    private static long? PhysicalWrites()
    {
        if (!OperatingSystem.IsLinux()) return null;
        foreach (string line in File.ReadLines("/proc/self/io"))
            if (line.StartsWith("write_bytes:", StringComparison.Ordinal)) return long.Parse(line.AsSpan("write_bytes:".Length).Trim());
        return null;
    }
    private static double TicksMs(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds;
    private static byte[] EncodeReceipt(TxReceipt receipt) => Rlp.Encode(receipt, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.Eip658Receipts);
    private static Address Recipient(int i) => new(Keccak.Compute(i.ToBigEndianByteArray()).Bytes[..20]);
    private static Address Leaf(int i) => new(Keccak.Compute((i + 100_000).ToBigEndianByteArray()).Bytes[..20]);
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record FixtureBlock(byte[] EncodedBlock, Hash256 Hash, Hash256 StateRoot, Hash256 ReceiptsRoot,
        byte[]? Bal, byte[][] Receipts, Dictionary<Address, int[]> Membership, ulong GasUsed);
    private sealed record Sample(int Invocation, double TotalMs, double ProcessAndStageMs, double DrainAndFinalityMs,
        double FinalAdvanceAndDrainMs, double StateFlushMs, double CpuMs, long AllocatedBytes, int Gen0, int Gen1, int Gen2,
        long? LinuxPhysicalWriteBytes, long WorkingSetBytes, long ProcessLifetimePeakWorkingSetBytes, long LogicalDbFileBytes,
        int? PeakObservedCanonicalIndexLagBlocks, int PeakUnfinalizedBlocksBeforeSignal, int? PeakObservedTailRecords,
        long? PeakObservedTailRecordBytes, int? PeakObservedCanonicalTailBlocks, string Scheduling)
    {
        public double BeforeStateFlushMs => TotalMs - StateFlushMs;
        public double BranchAdoptionAndSamplingMs => TotalMs - ProcessAndStageMs - DrainAndFinalityMs - StateFlushMs;
    }

    private sealed class Timing
    {
        public long ProcessTicks;
        public bool RequireValidation;
        public readonly List<(Block, TxReceipt[])> Results = [];
        public void Reset() { ProcessTicks = 0; Results.Clear(); }
    }

    private sealed class TimingModule(Timing timing) : Autofac.Module, IMainProcessingModule
    {
        protected override void Load(ContainerBuilder builder) =>
            builder.AddDecorator<IBlockProcessor>((_, inner) => new TimingProcessor(inner, timing));
    }

    private sealed class TimingProcessor(IBlockProcessor inner, Timing timing) : IBlockProcessor
    {
        public event Action<Block>? TransactionsExecuted
        {
            add => inner.TransactionsExecuted += value;
            remove => inner.TransactionsExecuted -= value;
        }
        public (Block Block, TxReceipt[] Receipts) ProcessOne(Block block, ProcessingOptions options, IBlockTracer tracer,
            IReleaseSpec spec, CancellationToken token = default)
        {
            Require(!timing.RequireValidation || (options & ProcessingOptions.NoValidation) == 0, "Measured validation cannot be disabled.");
            long start = Stopwatch.GetTimestamp();
            (Block Block, TxReceipt[] Receipts) result = inner.ProcessOne(block, options, tracer, spec, token);
            timing.ProcessTicks += Stopwatch.GetTimestamp() - start;
            timing.Results.Add(result);
            return result;
        }
    }

    // Keep candidate-specific binding here, not in production APIs or measured EVM wiring.
    private sealed class IndexBridge
    {
        private readonly object _service;
        private readonly Func<CancellationToken, bool> _build;
        private readonly Action _start;
        private readonly MethodInfo _find;
        private readonly Func<int> _coverageTo;
        private readonly PropertyInfo? _finalizedCoverage;
        private readonly PropertyInfo? _tailStatus;
        private IndexBridge(object service)
        {
            _service = service;
            Type type = service.GetType();
            if (type.Name == "PackedHistory")
            {
                _build = Method(type, "BuildNext").CreateDelegate<Func<CancellationToken, bool>>(service);
                _find = Method(type, "FindCandidates");
                PropertyInfo coverage = Observation(type, "Coverage");
                _coverageTo = () => CheckpointTo(coverage.GetValue(service));
                _finalizedCoverage = type.GetProperty("FinalizedCoverage", BindingFlags.Instance | BindingFlags.NonPublic);
                _tailStatus = type.GetProperty("TailStatus", BindingFlags.Instance | BindingFlags.NonPublic);
                Require(_finalizedCoverage is not null && _tailStatus is not null, "Finalized-tail observation APIs are missing.");
            }
            else
            {
                Func<CancellationToken, Task<bool>> build = Method(type, "BuildNextAsync").CreateDelegate<Func<CancellationToken, Task<bool>>>(service);
                _build = token => build(token).GetAwaiter().GetResult();
                _find = Method(type, "FindPackedCandidates");
                FieldInfo live = type.GetField("_live", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Mutable index live observation is missing.");
                PropertyInfo coverage = Observation(live.FieldType, "Coverage");
                _coverageTo = () => live.GetValue(service) is { } value ? CheckpointTo(coverage.GetValue(value)) : 0;
            }
            _start = Method(type, "Start").CreateDelegate<Action>(service);
        }
        public static IndexBridge Resolve(IContainer container)
        {
            Assembly assembly = typeof(TraceStorePlugin).Assembly;
            Type? finalizedTail = assembly.GetType("Nethermind.JsonRpc.TraceStore.Ots.PackedHistory");
            Type type = finalizedTail is not null && container.IsRegistered(finalizedTail) ? finalizedTail :
                assembly.GetType("Nethermind.JsonRpc.TraceStore.Ots.TraceAddressIndex", throwOnError: true)
                    ?? throw new InvalidOperationException("Index service type missing.");
            return new IndexBridge(container.Resolve(type));
        }
        private static MethodInfo Method(Type type, string name) => type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException("Index method missing: " + name);
        public string Implementation => _service.GetType().FullName ?? throw new InvalidOperationException("Unnamed index implementation.");
        public void Start() => _start();
        public void Drain(CancellationToken token)
        {
            while (_build(token)) token.ThrowIfCancellationRequested();
        }
        public object Find(Address address, ulong from, ulong to, bool backwards)
        {
            object result = _find.Invoke(_service, [address, from, to, backwards, int.MaxValue, CancellationToken.None])
                ?? throw new InvalidOperationException("Packed query returned no certified coverage.");
            Require(!Property<bool>(result, "IsError"), "Packed query returned an error.");
            return Property<object>(result, "Object");
        }
        private static PropertyInfo Observation(Type type, string name) => type.GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException("Index observation missing: " + name);
        private static int CheckpointTo(object? checkpoint) => checkpoint is null ? 0 : Property<int>(checkpoint, "To");
        public int CoverageTo() => _coverageTo();
        public (int Records, long Bytes, int CanonicalBlocks)? TailStatus() =>
            _tailStatus?.GetValue(_service) is ValueTuple<int, long, int> status ? status : null;
        private bool FinalizedAt(ulong head) => _finalizedCoverage is null ||
            _finalizedCoverage.GetValue(_service) is { } checkpoint && Property<int>(checkpoint, "To") == (int)head;
        public void RequireCoverage(Address address, ulong head)
        {
            object coverage = Property<object>(Find(address, 1, head, false), "Coverage");
            Require(Property<int>(coverage, "From") == 1 && Property<int>(coverage, "To") == (int)head, "Incomplete packed coverage.");
            Require(FinalizedAt(head), "Finalized-tail index has not durably packed the final head.");
        }
        public void AwaitCompletedWork(ulong head, CancellationToken token)
        {
            AwaitCoverage(head, token);
            // Static head, no further staging: this serialized no-advance pass acknowledges final pruning after publication.
            Require(!_build(token), "Background coverage was observed before all publication completed.");
            Require(CoverageTo() == (int)head && FinalizedAt(head), "Completed background coverage changed.");
        }
        private void AwaitCoverage(ulong head, CancellationToken token)
        {
            // Observe committed checkpoints only: a query may refresh a tail and must not substitute for worker work.
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (CoverageTo() == (int)head && FinalizedAt(head)) return;
                if (token.WaitHandle.WaitOne(10)) token.ThrowIfCancellationRequested();
            }
        }
        public static T Property<T>(object value, string name) => value.GetType().GetProperty(name)?.GetValue(value) is T result
            ? result : throw new InvalidOperationException($"Missing/non-{typeof(T).Name} index property {name}.");
    }
}
