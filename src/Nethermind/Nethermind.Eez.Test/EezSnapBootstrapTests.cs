// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using System.Threading;
using Autofac;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Api;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;

namespace Nethermind.Eez.Test;

public class EezSnapBootstrapTests
{
    private IContainer _container = null!;
    private IBlockTree _blocks = null!;
    private EezSnapBootstrap _bootstrap = null!;
    private EezConfig _config = null!;
    private SyncConfig _sync = null!;
    private EezChainRules _rules = null!;
    private IEezL1Api _l1 = null!;
    private IEezSequencerApi _source = null!;
    private Block _pivot = null!;
    private EezL1Log[] _settlements = [];
    private static readonly Address Registry = TestItem.AddressA;

    [SetUp]
    public void SetUp()
    {
        _l1 = Substitute.For<IEezL1Api>();
        _source = Substitute.For<IEezSequencerApi>();
        _config = new EezConfig
        {
            SnapBootstrapEnabled = true,
            FollowerEnabled = true,
            RegistryAddress = Registry.ToString(),
            RollupId = 1,
            RegistryDeployBlock = 2,
            L1ChainId = 10200,
            SequencerRpcUrl = "http://127.0.0.1:8545"
        };
        _sync = new SyncConfig { SynchronizationEnabled = false, FastSync = true };
        _rules = EezChainRules.NativeRollupX(new RollupXSchedule(1, 1,
            new RollupXL1Reference(10200, 1, TestItem.KeccakA, 100, TestItem.KeccakB), 100), TestItem.AddressB);
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters(),
            Genesis = Build.A.Block.WithTimestamp(100).WithBlobGasUsed(0).TestObject,
            Allocations = new() { [TestItem.AddressA] = new ChainSpecAllocation { Balance = 10, Code = [0x00], Storage = new() { [UInt256.One] = [0x01] } } },
        };
        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new ConfigProvider(_sync, new FlatDbConfig { Enabled = false }), chainSpec))
            .AddSingleton<IEezConfig>(_config)
            .AddSingleton(_rules)
            .AddSingleton(_l1)
            .AddSingleton(_source)
            .AddSingleton<ResumePointFinder, IEezL1Api, IBlockTree>((l1, blocks) =>
                new ResumePointFinder(l1, blocks, Registry, 1, 2, 100,
                    new RollupXFollowerRules(l1, blocks, Registry, 1, 2, _rules.Schedule!, true)))
            .AddSingleton<EezSnapBootstrap>()
            .Build();
        _blocks = _container.Resolve<IBlockTree>();
        IMainProcessingContext processing = _container.Resolve<IMainProcessingContext>();
        processing.BlockProcessingQueue.Start();
        processing.GenesisLoader.Load();
        _pivot = Next(_blocks.Genesis!, 101, _blocks.Genesis!.StateRoot!);
        _sync.PivotNumber = _pivot.Number;
        _sync.PivotHash = _pivot.Hash!.ToString();
        _blocks.SyncPivot = (_pivot.Number, _pivot.Hash!);
        Store(_pivot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_sync.PivotNumber, Is.EqualTo(_pivot.Number), "the configured pivot must remain readable with synchronization disabled");
            Assert.That(_sync.PivotHash, Is.EqualTo(_pivot.Hash!.ToString()));
        }
        _source.GetRawBlock(_pivot.Hash!, Arg.Any<CancellationToken>()).Returns(Rlp.Encode(_pivot));
        _l1.GetChainId(Arg.Any<CancellationToken>()).Returns(10200UL);
        _l1.GetBlockByNumber(1, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 1, Hash = TestItem.KeccakA, Timestamp = 100, MixHash = TestItem.KeccakB });
        _l1.GetBlockByNumber(2, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 2, Hash = TestItem.KeccakC, Timestamp = 101, MixHash = TestItem.KeccakB });
        _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 2, Hash = TestItem.KeccakC });
        _settlements = [Settlement(_pivot.Hash!, 0)];
        _l1.GetLogs(Registry, L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(1),
            Arg.Any<ulong>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(_ => _settlements);
        _bootstrap = _container.Resolve<EezSnapBootstrap>();
    }

    [TearDown]
    public void TearDown() => _container.Dispose();

    [Test]
    public async Task Prepare_CompleteSnapshot_InstallsAndRepairsCheckpoint([Values] bool interrupted)
    {
        if (interrupted)
            Assert.That(_blocks.TryUpdateMainChain(_pivot.Header, true, true, _pivot), Is.True);
        await Prepare();
        await Prepare();
        using IDisposable scope = Assert.EnterMultipleScope();
        AssertHeads(_blocks, _pivot.Hash, _pivot.Hash, _pivot.Hash);
        Assert.That(_blocks.GetInfo(_pivot.Number, _pivot.Hash!).Info!.WasProcessed, Is.True);
    }

    [Test]
    public async Task Prepare_ProcessedDescendant_PreservesHeads()
    {
        await Prepare();
        Block next = AddMain(Next(_pivot.Header, 102));
        _blocks.ForkChoiceUpdated(next.Hash, next.Hash);
        _blocks.SyncPivot = (next.Number, next.Hash!);
        await Prepare();
        AssertHeads(_blocks, next.Hash, next.Hash, next.Hash);
    }

    [Test]
    public async Task Prepare_DurableHeadBehindForkchoice_PreservesStoredHeads([Values] bool atPivot)
    {
        await Prepare();
        Block durable = atPivot ? _pivot : AddMain(Next(_pivot.Header, 102));
        Block finalized = AddMain(Next(durable.Header, durable.Timestamp + 1, TestItem.KeccakD));
        Block safe = AddMain(Next(finalized.Header, finalized.Timestamp + 1, TestItem.KeccakE));
        _blocks.ForkChoiceUpdated(finalized.Hash, safe.Hash);
        using ILifetimeScope restarted = RestartAt(durable);
        IBlockTree blocks = restarted.Resolve<IBlockTree>();
        using (Assert.EnterMultipleScope())
        {
            AssertHeads(blocks, durable.Hash, safe.Hash, finalized.Hash);
            Assert.That(restarted.Resolve<IStateReader>().HasStateForBlock(safe.Header), Is.False);
        }
        await restarted.Resolve<EezSnapBootstrap>().Prepare(CancellationToken.None);
        AssertHeads(blocks, durable.Hash, safe.Hash, finalized.Hash);
    }

    [Test]
    public async Task Prepare_InvalidForkchoiceAheadOfDurableHead_RefusesWithoutRewriting([Values] ForkchoiceCorruption corruption)
    {
        await Prepare();
        Block durable = AddMain(Next(_pivot.Header, 102));
        BlockHeader parent = durable.Header;
        if (corruption == ForkchoiceCorruption.Intermediate)
            parent = AddMain(Next(parent, 103), false).Header;
        Block ahead = AddMain(Next(parent, parent.Timestamp + 1), corruption != ForkchoiceCorruption.Unprocessed);
        if (corruption == ForkchoiceCorruption.Noncanonical)
            Assert.That(_blocks.TryUpdateMainChain(durable.Header, true, true, durable), Is.True);
        Hash256 safe = corruption == ForkchoiceCorruption.Order ? durable.Hash! : ahead.Hash!;
        _blocks.ForkChoiceUpdated(ahead.Hash, safe);
        using ILifetimeScope restarted = RestartAt(durable);
        await Assert.ThrowsAsync<EezFollowerException>(() => restarted.Resolve<EezSnapBootstrap>().Prepare(CancellationToken.None));
        AssertHeads(restarted.Resolve<IBlockTree>(), durable.Hash, safe, ahead.Hash);
    }

    [Test]
    public async Task Prepare_PartialForkchoiceAtPivot_RefusesWithoutRepair([Values] bool onlySafe)
    {
        await Prepare();
        Hash256? finalized = onlySafe ? null : _pivot.Hash;
        Hash256? safe = onlySafe ? _pivot.Hash : null;
        _blocks.ForkChoiceUpdated(finalized, safe);
        await Refuses();
        AssertHeads(_blocks, _pivot.Hash, safe, finalized);
    }

    [Test]
    public async Task Prepare_InvalidDescendant_RefusesWithoutRewinding([Values] DescendantCorruption corruption)
    {
        await Prepare();
        BlockHeader parent = _pivot.Header;
        if (corruption == DescendantCorruption.Ancestry)
        {
            Block fork = Build.A.Block.WithParent(_blocks.Genesis!).WithTimestamp(101)
                .WithExtraData([0x77]).WithStateRoot(Keccak.EmptyTreeHash).WithWithdrawals([]).TestObject;
            Store(fork);
            parent = fork.Header;
        }
        Block next = AddMain(Next(parent, 102, corruption == DescendantCorruption.State ? TestItem.KeccakD : Keccak.EmptyTreeHash));
        Hash256 forkchoice = corruption == DescendantCorruption.Finality ? _blocks.Genesis!.Hash! : next.Hash!;
        _blocks.ForkChoiceUpdated(forkchoice, forkchoice);
        await Refuses();
        Assert.That(_blocks.Head!.Hash, Is.EqualTo(next.Hash), "refusing invalid restart data must not rewrite the chain");
    }

    [Test]
    public async Task Prepare_UntrustedSnapshot_LeavesHeadAtGenesis([Values] UntrustedSnapshot snapshot)
    {
        string message = "";
        switch (snapshot)
        {
            case UntrustedSnapshot.Superseded:
                _settlements = [_settlements[0], Settlement(TestItem.KeccakD, 1)];
                message = "a snapshot needs the last rollup commitment of a finalized L1 block";
                break;
            case UntrustedSnapshot.Unfinalized:
                _l1.GetFinalizedBlock(Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 1, Hash = TestItem.KeccakA });
                message = "a snapshot needs the last rollup commitment of a finalized L1 block";
                break;
            case UntrustedSnapshot.WrongReference:
                _l1.GetBlockByNumber(1, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 1, Hash = TestItem.KeccakD });
                break;
            case UntrustedSnapshot.WrongChainId:
                _l1.GetChainId(Arg.Any<CancellationToken>()).Returns(1UL);
                break;
            case UntrustedSnapshot.ReorganizedFinalizedAnchor:
                _l1.GetBlockByNumber(2, Arg.Any<CancellationToken>()).Returns(new EezL1Block { Number = 2, Hash = TestItem.KeccakD, Timestamp = 101, MixHash = TestItem.KeccakB });
                break;
            case UntrustedSnapshot.DifferentSourceBody:
                _sync.SynchronizationEnabled = true;
                Block authorized = Next(_blocks.Genesis!, 101);
                _sync.PivotHash = authorized.Hash!.ToString();
                _blocks.SyncPivot = (authorized.Number, authorized.Hash!);
                _settlements = [Settlement(authorized.Hash!, 0)];
                Block wrong = new(authorized.Header, new BlockBody([Build.A.Transaction.SignedAndResolved().TestObject], [], []));
                _source.GetRawBlock(authorized.Hash!, Arg.Any<CancellationToken>()).Returns(Rlp.Encode(wrong));
                break;
            case UntrustedSnapshot.MissingBytecode:
                _container.Resolve<IDbProvider>().CodeDb[Keccak.Compute(new byte[] { 0x00 }).Bytes] = null;
                message = "a root with missing code cannot become a usable checkpoint";
                break;
            case UntrustedSnapshot.MissingPivotState:
                Block missing = Next(_blocks.Genesis!, 101, TestItem.KeccakD);
                Store(missing);
                _sync.PivotNumber = missing.Number;
                _sync.PivotHash = missing.Hash!.ToString();
                _blocks.SyncPivot = (missing.Number, missing.Hash!);
                _source.GetRawBlock(missing.Hash!, Arg.Any<CancellationToken>()).Returns(Rlp.Encode(missing));
                _settlements = [Settlement(missing.Hash!, 0)];
                break;
        }
        await Refuses();
        Assert.That(_blocks.Head!.Number, Is.Zero, message);
    }

    [Test]
    public void EnsureSnapBootstrapConfig_UnsafeDownload_RefusesStartup([Values] bool processing)
    {
        _sync.SynchronizationEnabled = true;
        _sync.FastSync = true;
        _sync.SnapSync = true;
        _sync.StaticSnapPivot = true;
        InitConfig init = new() { ProcessingEnabled = processing, PeerManagerEnabled = true };
        JsonRpcConfig rpc = new() { Enabled = !processing };
        Assert.That(() => EezPlugin.EnsureSnapBootstrapConfig(_config, _rules, _sync, init, rpc),
            Throws.TypeOf<InvalidConfigurationException>(), "neither processing nor RPC can run during the download");
    }

    [Test]
    public void EnsureSnapBootstrapConfig_NativeBootstrapDisabledByDefault_LeavesOtherChainsUnchanged() =>
        Assert.That(new EezConfig().SnapBootstrapEnabled, Is.False);

    public enum ForkchoiceCorruption { Unprocessed, Intermediate, Noncanonical, Order }

    public enum DescendantCorruption { State, Finality, Ancestry }

    public enum UntrustedSnapshot
    {
        Superseded, Unfinalized, WrongReference, WrongChainId, ReorganizedFinalizedAnchor, DifferentSourceBody, MissingBytecode, MissingPivotState
    }

    private Task Prepare() => _bootstrap.Prepare(CancellationToken.None);

    private async Task Refuses() => await Assert.ThrowsAsync<EezFollowerException>(Prepare);

    private static void AssertHeads(IBlockTree blocks, Hash256? head, Hash256? safe, Hash256? finalized)
    {
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(blocks.Head!.Hash, Is.EqualTo(head));
        Assert.That(blocks.SafeHash, Is.EqualTo(safe));
        Assert.That(blocks.FinalizedHash, Is.EqualTo(finalized));
    }

    private ILifetimeScope RestartAt(Block durable) => _container.BeginLifetimeScope(builder => builder
        .AddSingleton<IStateBoundary>(new TestStateBoundary { BestPersistedState = durable.Number })
        .AddSingleton<IBlockTree, BlockTree>()
        .AddSingleton<EezSnapBootstrap>());

    private void Store(Block block)
    {
        block.Header.TotalDifficulty = UInt256.Zero;
        Assert.That(_blocks.Insert(block, BlockTreeInsertBlockOptions.SaveHeader,
            BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded), Is.EqualTo(AddBlockResult.Added));
    }

    private Block AddMain(Block block, bool processed = true)
    {
        Store(block);
        Assert.That(_blocks.TryUpdateMainChain(block.Header, processed, processed, block), Is.True);
        return block;
    }

    private static Block Next(BlockHeader parent, ulong timestamp, Hash256? stateRoot = null) => Build.A.Block.WithParent(parent)
        .WithTimestamp(timestamp).WithStateRoot(stateRoot ?? Keccak.EmptyTreeHash).WithWithdrawals([]).TestObject;

    private static EezL1Log Settlement(Hash256 commitment, ulong index) => new()
    {
        Address = Registry,
        Topics = [L1BatchScanner.L2ExecutionPerformedTopic, L1BatchScanner.RollupTopic(1)],
        BlockNumber = 2,
        BlockHash = TestItem.KeccakC,
        TransactionIndex = index,
        Data = [.. commitment.Bytes, .. new byte[32]],
    };
}
