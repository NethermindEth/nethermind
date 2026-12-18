// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Visitors;
using Nethermind.Init.Steps;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Consensus.Processing;
using Nethermind.Blockchain.Tracing;
using Nethermind.Evm;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Evm.State;
using Nethermind.Facade.Eth;
using Nethermind.Int256;
using Nethermind.Merge.Plugin;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.State.Proofs;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public partial class RollupXGenesisTests
{
    [Test]
    public void FromGenesis_CurrentNativeProfile_SelectsCompleteV7Rules()
    {
        EezChainRules rules = EezChainRules.FromGenesisFile(StatelessFixtures.PathOf(UpstreamVectors.RollupXSigner + "native-offline-bidirectional", "l2-genesis.json"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rules.IsRollupX, Is.True);
            Assert.That(rules.FeeCollector, Is.Not.Null);
        }
    }

    [Test]
    public void FromGenesis_PreviousNativeProfile_Rejects()
    {
        string path = StatelessFixtures.PathOf("rollupx/native-offline-v4", "l2-genesis.json");
        Assert.That(() => EezChainRules.FromGenesisFile(path), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => ChainConfigLoader.LoadProfile(path), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    [NonParallelizable]
    public async Task NativeFollower_RecordedHistoryChoice_DerivesAndExecutesThroughProductionScopes([Values] bool import)
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent();
        using IDisposable decoder = HistoryDecoder();
        ReadOnlyMemory<byte>[] ordinary = import ? [follower.HistoryImport()] : [];
        DerivedBlock[] derived = await follower.Derive(parent, OperationsPayload.Encode([Run(1, ordinary), Run(5)]), 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(derived.Length, Is.EqualTo(6));
            foreach (DerivedBlock block in derived)
                Assert.That(block.NativeOriginFromParent, Is.True, "upgradeable history is read from each actual parent during execution");
            Assert.That(follower.Resolve<IDerivedBlockExecutor>(), Is.TypeOf<NativeDerivedBlockExecutor>());
        }
        using IDerivedBlockSession session = follower.Resolve<IDerivedBlockExecutor>().BeginSession();
        Block executed = await session.ExecuteAsync(parent, derived[0]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed.MixHash, Is.EqualTo(follower.Source.Headers[import ? 1UL : 0UL].MixHash));
            Assert.That(executed.Transactions.Length, Is.EqualTo(import ? 1 : 0));
            Assert.That(executed.Header.TxRoot, Is.EqualTo(TxTrie.CalculateRoot(executed.Transactions)));
            if (import)
                Assert.That(Wire(executed.Transactions[0]), Is.EqualTo(ordinary[0].ToArray()), "execution must preserve the original dedicated history wire envelope");
        }
    }

    [Test]
    [NonParallelizable]
    public async Task NativeFollower_UpgradedHistoryDoesNotStoreImport_NextBlockReadsActualParent()
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent(implementation: "no-op", number: 6);
        using IDisposable decoder = HistoryDecoder();
        Transaction app = Build.A.Transaction.WithChainId(1).WithTo(TestItem.AddressB).WithGasLimit(100_000).WithValue(0)
            .WithGasPrice(2).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        DerivedBlock[] derived = await follower.Derive(parent, OperationsPayload.Encode([Run(1, follower.HistoryImport()), Run(1, Wire(app)), Run(4)]), 3);
        using IDerivedBlockSession session = follower.Resolve<IDerivedBlockExecutor>().BeginSession();
        Block first = await session.ExecuteAsync(parent, derived[0]);
        Assert.That(first.MixHash, Is.EqualTo(follower.Source.Headers[1].MixHash), "the recorded import selects this block's origin even when storage stays empty");
        PersistFollowerBlock(follower.Container, parent, first);
        follower.Resolve<IStateReader>().GetStorage(first.Header, EezConstants.L1HistoryAddress, (UInt256)1, out UInt256 endpoint);
        Assert.That(endpoint, Is.EqualTo(UInt256.Zero), "precondition: the upgraded implementation did not publish the requested endpoint");
        Block second = await session.ExecuteAsync(first.Header, derived[1]);
        UInt256 observed = PersistFollowerBlock(follower.Container, first.Header, second);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.MixHash, Is.EqualTo(follower.Source.Headers[0].MixHash), "the next block inherits the real empty store's bootstrap origin");
            Assert.That(observed.ToValueHash(), Is.EqualTo(follower.Source.Headers[0].MixHash!.ValueHash256), "application execution uses the actual inherited origin");
        }
    }

    [Test]
    [NonParallelizable]
    public async Task NativeFollower_UpgradeResetsHistoryBeforeRetainedRange_ExpandsEvidenceBeforeNextExecution()
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent(implementation: "reset", importedEndpoint: 1, number: 6);
        using IDisposable decoder = HistoryDecoder();
        Transaction reset = Build.A.Transaction.WithChainId(1).WithTo(EezConstants.L1HistoryAddress).WithNonce(0).WithValue(0)
            .WithGasLimit(100_000).WithGasPrice(2).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction app = Build.A.Transaction.WithChainId(1).WithTo(TestItem.AddressB).WithNonce(1).WithValue(0)
            .WithGasLimit(100_000).WithGasPrice(2).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        DerivedBlock[] derived = await follower.Derive(parent, OperationsPayload.Encode([Run(1, Wire(reset)), Run(1, Wire(app)), Run(4)]), 3);
        L1Anchor anchor = follower.Settling(3);
        NativeCanonicalHistory history = follower.Resolve<NativeCanonicalHistory>();
        await history.Prepare(1, follower.Source.Anchor(5), CancellationToken.None);
        NativeL1HeaderChain borrowed = history.Read();
        List<ulong> reads = [];
        follower.Source.OnRead = reads.Add;
        Assert.That(borrowed.FirstNumber, Is.EqualTo(1UL), "precondition: genesis history is outside the retained range");
        using IDerivedBlockSession session = follower.Resolve<IDerivedBlockExecutor>().BeginSession();
        Block first = await session.ExecuteAsync(parent, derived[0]);
        Assert.That(first.MixHash, Is.EqualTo(follower.Source.Headers[1].MixHash));
        PersistFollowerBlock(follower.Container, parent, first);
        Block second = await session.ExecuteAsync(first.Header, derived[1]);
        UInt256 observed = PersistFollowerBlock(follower.Container, first.Header, second);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.MixHash, Is.EqualTo(follower.Source.Headers[0].MixHash));
            Assert.That(observed.ToValueHash(), Is.EqualTo(follower.Source.Headers[0].MixHash!.ValueHash256));
            Assert.That(history.Read().FirstNumber, Is.Zero);
            Assert.That(history.Read().Endpoint.Hash, Is.EqualTo(anchor.Hash.ValueHash256), "upstream replaces ready history that does not hold the new range");
            Assert.That(reads, Does.Contain(anchor.Number).And.Not.Contain(5UL), "expansion binds the batch anchor instead of the newer ready endpoint");
            Assert.That(borrowed.FirstNumber, Is.EqualTo(1UL), "the borrowed execution snapshot stays immutable");
        }
    }

    [Test]
    [NonParallelizable]
    public async Task NativeNode_BlockWithoutPreparedHistory_PreparesCanonicalHistoryAndProcesses([Values] bool import)
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent();
        using IDisposable decoder = HistoryDecoder();
        ReadOnlyMemory<byte>[] ordinary = import ? [follower.HistoryImport()] : [];
        DerivedBlock[] derived = await follower.Derive(parent, OperationsPayload.Encode([Run(1, ordinary), Run(5)]), 2);
        using IDerivedBlockSession session = follower.Resolve<IDerivedBlockExecutor>().BeginSession();
        Block block = await session.ExecuteAsync(parent, derived[0]);
        NativeCanonicalHistory history = follower.Resolve<NativeCanonicalHistory>();
        history.Invalidate();

        PersistFollowerBlock(follower.Container, parent, block);

        NativeL1HeaderChain prepared = history.Read();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(prepared.FirstNumber, Is.Zero, "a block synced from peers reads history from its parent's endpoint");
        Assert.That(prepared.Endpoint.Number, Is.EqualTo(import ? 1UL : 0UL), "and through its last import");
    }

    [Test]
    [NonParallelizable]
    public async Task NativeNode_ReadyHistory_IsReusedOnlyWhenItHoldsWhatTheBlockReads([Values] ReadyHistory ready)
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent(importedEndpoint: 1, number: 6);
        using IDisposable decoder = HistoryDecoder();
        DerivedBlock[] derived = await follower.Derive(parent, OperationsPayload.Encode([Run(1, follower.HistoryImport(2)), Run(5)]), 3);
        Block block;
        using (IDerivedBlockSession session = follower.Resolve<IDerivedBlockExecutor>().BeginSession())
            block = await session.ExecuteAsync(parent, derived[0]);
        NativeCanonicalHistory history = follower.Resolve<NativeCanonicalHistory>();
        history.Invalidate();
        NativeL1HeaderChain prepared = await follower.PrepareReady(ready);

        PersistFollowerBlock(follower.Container, parent, block);

        NativeL1HeaderChain read = history.Read();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(read, ready == ReadyHistory.HoldsTheBlock ? Is.SameAs(prepared) : Is.Not.SameAs(prepared),
            "only ready history that holds the parent's endpoint and every import is reused");
        Assert.That(read.At(1).Hash, Is.EqualTo(follower.Source.Headers[1].Hash!.ValueHash256), "the history holds the parent's canonical endpoint");
        Assert.That(read.At(2).Hash, Is.EqualTo(follower.Source.Headers[2].Hash!.ValueHash256), "and the canonical block the import names");
    }

    [Test]
    [NonParallelizable]
    public async Task NativeNode_BlockOutsideMainProcessing_ReadsOnlyPreparedHistory()
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent();
        using IDisposable decoder = HistoryDecoder();
        DerivedBlock[] derived = await follower.Derive(parent, OperationsPayload.Encode([Run(1, follower.HistoryImport()), Run(5)]), 2);
        Block block;
        using (IDerivedBlockSession session = follower.Resolve<IDerivedBlockExecutor>().BeginSession())
            block = await session.ExecuteAsync(parent, derived[0]);
        NativeCanonicalHistory history = follower.Resolve<NativeCanonicalHistory>();
        history.Invalidate();
        follower.Source.Methods.Clear();
        IWorldStateScopeProvider provider = follower.Resolve<IWorldStateManager>().CreateResettableWorldState();
        using ILifetimeScope rpc = follower.Container.BeginLifetimeScope(b => b.AddScoped(provider));
        using IDisposable state = rpc.Resolve<IWorldState>().BeginScope(parent);

        Assert.That(() => rpc.Resolve<IBlockProcessor>().ProcessOne(block, ProcessingOptions.ReadOnlyChain, NullBlockTracer.Instance, Osaka.Instance),
            Throws.TypeOf<L1SourceIncompleteException>(), "a scope other than main block processing keeps failing closed without prepared history");

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(follower.Source.Methods, Is.Empty, "it reads nothing from L1");
        Assert.That(history.TryRead(), Is.Null, "and publishes no history the follower would read");
    }

    [Test]
    [NonParallelizable]
    public void NativeNode_ImportPastTheCutoffSlot_IsInvalidAfterAtMostOneL1Read([Values(RollupXSchedule.EthereumChainId, 1337UL)] ulong l1ChainId)
    {
        using NativeFollowerFixture follower = new(l1ChainId: l1ChainId);
        BlockHeader parent = follower.Parent();
        using IDisposable decoder = HistoryDecoder();
        NativeHistoryEnvelope envelope = NativeHistoryEnvelope.CreateBlocks(1, [new(5, follower.Source.Headers[5].Hash!.ValueHash256)]);
        Block block = Build.A.Block.WithParent(parent).WithTimestamp(follower.Rules.Schedule!.Timestamp(parent.Number + 1)!.Value)
            .WithMixHash(follower.Source.Headers[5].MixHash!).WithTransactions([new NativeHistoryTransaction(envelope)]).TestObject;
        follower.Source.Methods.Clear();
        IMainProcessingContext main = follower.Resolve<IMainProcessingContext>();
        using IDisposable state = main.WorldState.BeginScope(parent);

        Assert.That(() => main.BlockProcessor.ProcessOne(block, ProcessingOptions.None, NullBlockTracer.Instance, Osaka.Instance),
            Throws.TypeOf<InvalidBlockException>().With.Message.Contains("newer than delayed cutoff"),
            "block 5 is newer than the cutoff of L2 block 1, so the processor marks the block bad");
        Assert.That(follower.Source.Methods, Has.Count.EqualTo(follower.Rules.Schedule!.HasPinnedL1Slot ? 0 : 1),
            "a genesis that pins the L1 slot bounds the import before any L1 read; otherwise the cutoff header is the only read");
    }

    private static UInt256 PersistFollowerBlock(IContainer container, BlockHeader parent, Block block)
    {
        IMainProcessingContext main = container.Resolve<IMainProcessingContext>();
        using IDisposable scope = main.WorldState.BeginScope(parent);
        Block processed = main.BlockProcessor.ProcessOne(block, ProcessingOptions.None, NullBlockTracer.Instance, Osaka.Instance).Block;
        Assert.That(processed.Hash, Is.EqualTo(block.Hash), "the real node replay must agree with derivation");
        main.WorldState.CommitTree(block.Number);
        main.WorldState.Get(new StorageCell(TestItem.AddressB, UInt256.Zero), out UInt256 observed);
        return observed;
    }

    [Test]
    [NonParallelizable]
    public async Task NativeFollower_StaticReadConstruction_UsesAuthenticatedOperationsVersion([Values] OperationsVersion version)
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent();
        StreamMessage.Call incoming = new(1, TestItem.AddressA, TestItem.AddressB, 0, 0, new byte[] { 0x11 });
        StreamMessage.StaticCall read = new(0, TestItem.AddressB, TestItem.AddressC, 0, new byte[] { 0x44 });
        StreamMessage.Return success = new(true, new byte[] { 0xab });
        StreamMessage[] messages = [new StreamMessage.Initiate(0, ReadOnlyMemory<byte>.Empty), incoming,
            read, success, read, success, success, new StreamMessage.Finish()];
        ValueHash256 incomingHash = CrossChainCallHash.Compute(false, incoming.From, 0, incoming.To, 1, 0, 0, incoming.Data.Span);
        ValueHash256 open = RollingHash.CallBegin(RollingHash.SeedL2(incomingHash), incomingHash);
        ValueHash256 readHash = CrossChainCallHash.Compute(true, read.From, 1, read.To, 0, 0, 0, read.Data.Span);
        ExpectedCall row = new(ValueKeccak.Compute(Bytes.Concat(readHash.Bytes.ToArray(), open.Bytes.ToArray())), [], default, true, success.ReturnData.ToArray());
        CrossChainCall call = new(0, false, 0, incoming.From, 0, incoming.To, 0, incoming.Data.ToArray());
        L2ExecutionEntry entry = new(incomingHash, [call], version == OperationsVersion.V1 ? [row] : [row, row],
            RollingHash.CallEnd(open, true, success.ReturnData.Span), true, success.ReturnData.ToArray());
        Transaction expected = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = 1,
            ExtensionData = new Hash256(new NativeLiveSource(1, follower.Settling(2).ParentHash!.ValueHash256).Entry(0).Bytes),
            SenderAddress = follower.Rules.SystemAddress,
            To = follower.Rules.Eezl2Address,
            GasLimit = EezChainRules.SystemTxGasCap,
            Data = EezCalldata.EncodeExecuteIncomingCrossChainCall(new IncomingCrossChainCall([entry], [])),
        };
        EezNativeSystemTxDecoder decoder = new(follower.Rules.Eezl2Address);
        byte[] encoded = new byte[decoder.GetLength(expected, RlpBehaviors.SkipTypedWrapping)];
        RlpWriter writer = RlpWriter.ContentWriter(encoded);
        decoder.Encode(expected, ref writer, RlpBehaviors.SkipTypedWrapping);

        DerivedBlock[] derived = await follower.Derive(parent, OperationsPayload.Encode([Run(6)], version), 2, messages, produce: 1);

        Assert.That(derived[^1].Transactions, Is.EqualTo(new[] { encoded }),
            "the native node's registered derivation must use the same authenticated V0/V1 tables as the prover");
    }

    [Test]
    public void EnsureRolesSupported_NativeFollowerWithoutSourceConfig_RefusesToStart([Values] bool follower)
    {
        using NativeHistoryTestSource source = CreateHistorySource();
        Assert.That(() => EezTestProfiles.ValidateRoles(new EezConfig { FollowerEnabled = follower }, FollowerRules(source)),
            Throws.TypeOf<InvalidConfigurationException>());
    }

    [Test]
    public void NativeFollower_UnsafeSource_UsesCanonicalPreparation()
    {
        using NativeFollowerFixture follower = new();
        EezConfig config = new()
        {
            FollowerEnabled = true,
            L1ChainConfigPath = "l1.json",
            L1ChainId = 1337,
            L1BeaconUrl = "http://beacon.test/",
            SequencerRpcUrl = "http://sequencer.test/"
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => EezTestProfiles.ValidateRoles(config, follower.Rules), Throws.Nothing);
            Assert.That(follower.Resolve<IUnsafeBlockPreparation>(), Is.TypeOf<NativeUnsafeBlockPreparation>());
        }
    }

    [Test]
    [NonParallelizable]
    public async Task NativeFollower_UnsafeBlock_PreparesHistoryBeforeRealNodeExecution([Values] bool import)
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent();
        using IDisposable decoder = HistoryDecoder();
        ReadOnlyMemory<byte>[] ordinary = import ? [follower.HistoryImport()] : [];
        DerivedBlock[] derived = await follower.Derive(parent, OperationsPayload.Encode([Run(1, ordinary), Run(5)]), 2);
        Block block;
        using (IDerivedBlockSession session = follower.Resolve<IDerivedBlockExecutor>().BeginSession())
            block = await session.ExecuteAsync(parent, derived[0]);
        NativeCanonicalHistory history = follower.Resolve<NativeCanonicalHistory>();
        history.Invalidate();
        Assert.That(() => history.Read(), Throws.TypeOf<L1SourceIncompleteException>());

        UnsafeBlockPreparationResult canonical = await follower.Resolve<IUnsafeBlockPreparation>().Prepare(parent, block, CancellationToken.None);

        Assert.That(canonical, Is.EqualTo(UnsafeBlockPreparationResult.Ready));
        PersistFollowerBlock(follower.Container, parent, block);
    }

    [Test]
    [NonParallelizable]
    public async Task NativeFollower_UnsafeOrphanedHistory_IsRejectedBeforeEngineReuse([Values] bool parentImported, [Values] bool previouslyChecked)
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent(importedEndpoint: parentImported ? 1UL : null);
        using IDisposable decoder = HistoryDecoder();
        NativeHistoryEnvelope envelope = NativeHistoryEnvelope.CreateBlocks(1, [new(1, follower.Source.Headers[1].Hash!.ValueHash256)]);
        Block block = Build.A.Block.WithParent(parent).WithTimestamp(follower.Rules.Schedule!.Timestamp(parent.Number + 1)!.Value)
            .WithMixHash(follower.Source.Headers[1].MixHash!).WithTransactions(parentImported ? [] : [new NativeHistoryTransaction(envelope)]).TestObject;
        if (previouslyChecked)
            Assert.That(await follower.Resolve<IUnsafeBlockPreparation>().Prepare(parent, block, CancellationToken.None),
                Is.EqualTo(UnsafeBlockPreparationResult.Ready), "the remembered import must remain canonical even when parent storage stays at bootstrap");
        follower.Source.Fork(1);

        UnsafeBlockPreparationResult result = await follower.Resolve<IUnsafeBlockPreparation>().Prepare(parent, block, CancellationToken.None);

        Assert.That(result, Is.EqualTo(parentImported || previouslyChecked ? UnsafeBlockPreparationResult.ParentReorganized : UnsafeBlockPreparationResult.SourceNotCanonical));
    }

    [Test]
    public async Task NativeFollower_StartupReview_PreservesHealingWithoutReplayingBeforeCanonicalEvidence([Values] bool heal)
    {
        IBlockTree tree = Substitute.For<IBlockTree, IBlockTreeHealer>();
        Block head = Build.A.Block.TestObject;
        head.Header.Hash = TestItem.KeccakA;
        tree.Head.Returns(head);
        InitConfig init = new() { ProcessingEnabled = true, HealCanonicalChain = heal, HealCanonicalChainDepth = 17 };
        using NativeFollowerFixture follower = new(builder => builder.AddSingleton<IInitConfig>(init).AddSingleton(tree)
            .AddSingleton(Substitute.For<IWorldStateManager>()).AddSingleton(Substitute.For<IBlockProcessingQueue>()));

        await follower.Resolve<ReviewBlockTree>().Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(follower.Resolve<IInitConfig>().ProcessingEnabled, Is.True, "normal Engine processing must remain enabled");
            await tree.DidNotReceive().Accept(Arg.Any<IBlockTreeVisitor>(), Arg.Any<CancellationToken>());
            ((IBlockTreeHealer)tree).Received(heal ? 1 : 0).HealCanonicalChain(TestItem.KeccakA, 17);
            Assert.That(follower.Source.Methods, Is.Empty, "native evidence preparation belongs to the single follower driver");
        }
    }

    [Test]
    public void NativeFollower_BatchOverResourceBudget_RejectsBeforeL1Reads()
    {
        using NativeFollowerFixture follower = new();
        byte[] operations = OperationsPayload.Encode([Run(16386)]);
        Assert.That(() => follower.Resolve<IBatchDerivation>().Decode(NativeStream.Encode(1, operations, [])),
            Throws.TypeOf<L1SourceIncompleteException>().With.Message.Contains(nameof(IEezConfig.MaxFollowerBatchBlocks)));
        Assert.That(follower.Source.Methods, Is.Empty);
    }

    [Test]
    [NonParallelizable]
    public async Task NativeFollower_ExplicitTemplate_ResolvesGasAndCommitmentsWhileRawInputRejects()
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent();
        L1Anchor settling = follower.Settling(2);
        await follower.Resolve<NativeCanonicalHistory>().Prepare(0, settling, CancellationToken.None);
        byte[] calldata = new byte[350000];
        calldata.AsSpan().Fill(1);
        Transaction ordinary = Build.A.Transaction.WithChainId(1).WithTo(Address.FromNumber(987)).WithValue(0)
            .WithData(calldata).WithGasLimit(14100000).WithGasPrice(2).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction native = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = 1,
            SenderAddress = Address.SystemUser,
            ExtensionData = new Hash256(new NativeLiveSource(1, follower.Source.Headers[1].Hash!.ValueHash256).Entry(0).Bytes),
            To = follower.Rules.Eezl2Address,
            GasLimit = EezChainRules.SystemTxGasCap,
            Data = EezCalldata.EncodeExecuteIncomingCrossChainCall(new IncomingCrossChainCall([], []))
        };
        TxDecoder.Instance.RegisterDecoder(EezTxType.CreateDecoder(follower.Rules));
        using IDisposable restore = new Reactive.AnonymousDisposable(static () =>
            TxDecoder.Instance.RegisterDecoder(new EezNativeSystemTxDecoder(EezConstants.RollupXEezl2Address)));
        byte[] template = Wire(native);
        DerivedBlock derived = new(Address.Zero, [], [Wire(ordinary), template])
        { PrevRandao = parent.MixHash!, NativeEffectsStart = 1, NativeHistoryAnchor = settling, NativeOriginFromParent = true };
        IWorldStateScopeProvider provider = follower.Resolve<IWorldStateManager>().CreateResettableWorldState();
        using (ILifetimeScope raw = follower.Container.BeginLifetimeScope(b => b.AddScoped(provider)))
            Assert.That(() => follower.Resolve<DerivedBlockBuilder>().Build(parent, derived,
                raw.Resolve<IBlockProcessor>(), raw.Resolve<IWorldState>()), Throws.TypeOf<EezSettlementException>(),
                "raw validation must reject a wire budget larger than the actual remaining block gas");
        using IDerivedBlockSession session = follower.Resolve<IDerivedBlockExecutor>().BeginSession();
        Block block = await session.ExecuteAsync(parent, derived);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions[0].BlockGasUsed, Is.EqualTo(14021000UL), "Osaka calldata floor: 21000 + 350000 * 40");
            Assert.That(block.Transactions[1].GasLimit, Is.EqualTo(15979000UL), "native budget: 30000000 - 14021000");
            Assert.That(block.Transactions[1].Hash, Is.EqualTo(Keccak.Compute(Wire(block.Transactions[1]))), "receipt hashing uses the final envelope");
            Assert.That(block.Header.TxRoot, Is.EqualTo(TxTrie.CalculateRoot(block.Transactions)));
            Assert.That(TxDecoder.Instance.Decode(template, RlpBehaviors.SkipTypedWrapping)!.GasLimit,
                Is.EqualTo(EezChainRules.SystemTxGasCap), "the producer's template buffer remains unchanged");
        }
    }

    [Test]
    public void NativeFollower_GenesisBootstrap_RequiresNoReadyL1History([Values] bool hasTransactions)
    {
        using NativeFollowerFixture follower = new();
        IWorldStateScopeProvider provider = follower.Resolve<IWorldStateManager>().CreateResettableWorldState();
        using ILifetimeScope scope = follower.Container.BeginLifetimeScope(b => b.AddScoped(provider));
        IWorldState state = scope.Resolve<IWorldState>();
        using IDisposable stateScope = state.BeginScope(IWorldState.PreGenesis);
        BlockHeader header = Build.A.BlockHeader.WithNumber(0).WithTimestamp(follower.Rules.Schedule!.GenesisTimestamp)
            .WithGasLimit(EezChainRules.RollupXBlockGasLimit).TestObject;
        Transaction[] transactions = hasTransactions
            ? [new NativeHistoryTransaction(NativeHistoryEnvelope.CreateBlocks(1, [new(1, follower.Source.Headers[1].Hash!.ValueHash256)]))]
            : [];
        Block genesis = new(header, transactions, []);
        using BlockReceiptsTracer tracer = new();
        tracer.StartNewBlockTrace(genesis);
        IBlockProcessor.IBlockTransactionsExecutor executor = scope.Resolve<IBlockProcessor.IBlockTransactionsExecutor>();
        executor.SetBlockExecutionContext(new BlockExecutionContext(header, Osaka.Instance));
        Assert.That(() => follower.Resolve<NativeCanonicalHistory>().Read(), Throws.TypeOf<L1SourceIncompleteException>(),
            "precondition: the follower cannot prepare L1 history before genesis loading");
        if (hasTransactions)
            Assert.That(() => executor.ProcessTransactions(genesis, ProcessingOptions.None, tracer), Throws.TypeOf<InvalidBlockException>());
        else
            Assert.That(executor.ProcessTransactions(genesis, ProcessingOptions.None, tracer), Is.Empty);
        Assert.That(follower.Source.Methods, Is.Empty, "genesis must load without network I/O or circular follower startup");
    }

    private static IDisposable HistoryDecoder()
    {
        TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
        return new Reactive.AnonymousDisposable(static () => TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder()));
    }

    private static byte[] Wire(Transaction transaction) => TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);

    private static OperationsRun Run(uint blocks, params ReadOnlyMemory<byte>[] transactions) => new(blocks, Address.Zero, ReadOnlyMemory<byte>.Empty, transactions);

    private sealed class NativeFollowerFixture : IDisposable
    {
        public NativeFollowerFixture(Action<ContainerBuilder>? configure = null, ulong l1ChainId = 1337, bool sequencer = false, bool crossChain = false)
        {
            Rules = FollowerRules(Source, l1ChainId);
            Container = NativeFollowerContainer(Source, Rules, configure: configure, sequencer: sequencer, crossChain: crossChain);
        }

        public NativeHistoryTestSource Source { get; } = CreateHistorySource();
        public EezChainRules Rules { get; }
        public IContainer Container { get; }

        public T Resolve<T>() where T : notnull => Container.Resolve<T>();

        public BlockHeader Parent(string? implementation = null, ulong? importedEndpoint = null, ulong number = 0) =>
            NativeFollowerParent(Container, Source, Rules, implementation, importedEndpoint, number);

        public L1Anchor Settling(ulong number) => Source.Anchor(number) with { ParentHash = Source.Headers[number].ParentHash };

        public byte[] HistoryImport(ulong number = 1) => NativeHistoryEnvelope.CreateBlocks(1, [new(number, Source.Headers[number].Hash!.ValueHash256)]).Encode();

        public async Task<NativeL1HeaderChain> PrepareReady(ReadyHistory ready)
        {
            NativeCanonicalHistory history = Resolve<NativeCanonicalHistory>();
            switch (ready)
            {
                case ReadyHistory.StartsAfterTheParentEndpoint:
                    return await history.Prepare(2, Source.Anchor(3), CancellationToken.None);
                case ReadyHistory.EndsBeforeTheImport:
                    return await history.Prepare(1, Source.Anchor(1), CancellationToken.None);
                case ReadyHistory.ForkedAtTheParentEndpoint:
                    BlockHeaderForRpc[] canonical = [Source.Headers[1], Source.Headers[2], Source.Headers[3]];
                    for (ulong number = 1; number <= 3; number++) Source.Fork(number);
                    NativeL1HeaderChain forked = await history.Prepare(1, Source.Anchor(3), CancellationToken.None);
                    for (ulong number = 1; number <= 3; number++) Source.Headers[number] = canonical[number - 1];
                    return forked;
                default:
                    return await history.Prepare(1, Source.Anchor(3), CancellationToken.None);
            }
        }

        public ValueTask<DerivedBlock[]> Derive(BlockHeader parent, byte[] operations, ulong settling, StreamMessage[]? messages = null, int produce = 0) =>
            Resolve<IBatchDerivation>().Decode(NativeStream.Encode(1, operations, messages ?? [])).DeriveAsync(new ProducingSlice(0, produce),
                new DerivationInputs(parent.MixHash!, parent, Settling(settling), false) { ExecutionParent = parent }, CancellationToken.None);

        public void Dispose()
        {
            Container.Dispose();
            Source.Dispose();
        }
    }

    public enum ReadyHistory
    {
        HoldsTheBlock,
        StartsAfterTheParentEndpoint,
        EndsBeforeTheImport,
        ForkedAtTheParentEndpoint,
    }

    private static EezChainRules FollowerRules(NativeHistoryTestSource source, ulong l1ChainId = 1337)
    {
        BlockHeaderForRpc genesis = source.Headers[0];
        RollupXSchedule schedule = new(2, 6, new RollupXL1Reference(l1ChainId, 0, genesis.Hash!, (ulong)genesis.Timestamp, genesis.MixHash!),
            (ulong)genesis.Timestamp + 12);
        return EezChainRules.NativeRollupX(schedule, Address.FromNumber(123));
    }

    private static IContainer NativeFollowerContainer(NativeHistoryTestSource source, EezChainRules rules, string? l1Config = null, Action<ContainerBuilder>? configure = null,
        bool sequencer = false, bool crossChain = false)
    {
        EezConfig config = new()
        {
            Enabled = true,
            FollowerEnabled = true,
            SequencerEnabled = sequencer,
            CrossChainEnabled = crossChain,
            L1RpcUrl = "http://l1.test/",
            L1BeaconUrl = "http://beacon.test/",
            L1ChainId = rules.Schedule!.L1Reference.ChainId,
            L1ChainConfigPath = l1Config ?? StatelessFixtures.PathOf(L1Capture, "l1-genesis.json"),
            RegistryAddress = Address.FromNumber(456).ToString(),
            RegistryDeployBlock = 1,
            RollupId = 1
        };
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule(Osaka.Instance))
            .AddSingleton<IEezConfig>(config)
            .AddSingleton(Substitute.For<IEngineRpcModule>())
            .AddModule(EezTestProfiles.CreateModule(config, rules));
        builder.RegisterInstance(source.Http).Keyed<HttpClient>(RollupXModule.NativeL1ClientKey).ExternallyOwned();
        configure?.Invoke(builder);
        return builder.Build();
    }

    private static BlockHeader NativeFollowerParent(IContainer container, NativeHistoryTestSource source, EezChainRules rules, string? implementation = null, ulong? importedEndpoint = null, ulong number = 0)
    {
        IWorldState state = container.Resolve<IMainProcessingContext>().WorldState;
        Hash256 root;
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            state.CreateAccount(TestItem.PrivateKeyA.Address, 100.Ether);
            NativeHistoryFixtures.InstallProxy(state);
            if (implementation is not null)
            {
                byte[] code = implementation == "reset" ? [0x5f, 0x60, 0x01, 0x55, 0x00] : [0x00];
                state.InsertCode(NativeProxyHistory.ImplementationAddress, code, Osaka.Instance);
                state.CreateAccount(TestItem.AddressB, 0, 1);
                state.InsertCode(TestItem.AddressB, new byte[] { (byte)Instruction.PREVRANDAO, (byte)Instruction.PUSH0, (byte)Instruction.SSTORE, (byte)Instruction.STOP }, Osaka.Instance);
            }
            if (importedEndpoint is { } endpoint)
            {
                state.Set(new StorageCell(EezConstants.L1HistoryAddress, UInt256.One), endpoint);
                state.Set(new StorageCell(EezConstants.L1HistoryAddress, NativeHistoryBlockExecutor.HashSlot(endpoint)), source.Headers[endpoint].Hash!.ValueHash256.ToUInt256());
            }
            state.Commit(Osaka.Instance, isGenesis: number == 0);
            state.CommitTree(number);
            root = state.StateRoot;
        }
        BlockHeader parent = Build.A.BlockHeader.WithNumber(number).WithTimestamp(rules.Schedule!.Timestamp(number)!.Value)
            .WithGasLimit(EezChainRules.RollupXBlockGasLimit).WithMixHash(source.Headers[importedEndpoint ?? 0].MixHash!).WithStateRoot(root).TestObject;
        parent.BaseFeePerGas = 1;
        parent.Hash = Keccak.Compute(Rlp.Encode(parent));
        return parent;
    }
}
