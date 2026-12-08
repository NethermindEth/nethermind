// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Crypto;
using Nethermind.Core.Container;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Init.Modules;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.TraceStore.Test;

[NonParallelizable]
public class PackedHistoryTests
{
    [Test]
    public async Task Main_processing_collects_without_trace_db_serializer_or_index_reexecution()
    {
        using PackedSwitch enabled = new();
        TraceStoreConfig config = new() { Enabled = false, AddressIndexEnabled = true, TraceTypes = ParityTraceTypes.None };
        ITraceRpcModule forbidden = Substitute.For<ITraceRpcModule>();
        forbidden.trace_replayBlockTransactions(Arg.Any<BlockParameter>(), Arg.Any<string[]>())
            .Returns(_ => throw new AssertionException("Covered search must not execute the EVM again"));
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ITraceStoreConfig>(config)
            .AddScoped<ITraceRpcModule>(_ => forbidden)
            .AddDecorator<IDbFactory>((_, inner) => new HistoryFactory(inner))
            .AddModule(new TraceStorePlugin(config, new JsonRpcConfig()).Module));
        int executions = 0;
        chain.MainProcessingContext.BlockProcessor.TransactionsExecuted += _ => executions++;
        await chain.BuildSomeBlocks(3);
        PackedHistory history = chain.Container.Resolve<PackedHistory>();
        Assert.That(history.BuildNext(CancellationToken.None), Is.False, "No finality must not publish packed history");
        IOtsRpcModule rpc = chain.Container.Resolve<IRpcModuleFactory<IOtsRpcModule>>().Create();
        using ResultWrapper<OtsSearchResult> recent = rpc.ots_searchTransactionsBefore(TestItem.AddressD, 0, 25);
        Assert.That(recent.Result.ResultType, Is.EqualTo(ResultType.Success), recent.Result.Error);
        chain.BlockTree.ForkChoiceUpdated(chain.BlockTree.FindBlockHash(2), chain.BlockTree.FindBlockHash(2));
        while (history.BuildNext(CancellationToken.None)) { }
        using ResultWrapper<OtsSearchResult> merged = rpc.ots_searchTransactionsBefore(TestItem.AddressD, 0, 25);
        Assert.That(merged.Result.ResultType, Is.EqualTo(ResultType.Success), merged.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Container.IsRegisteredWithKey<IDb>(TraceStorePlugin.DbName), Is.False);
            Assert.That(chain.Container.IsRegistered<ITraceSerializer<ParityLikeTxTrace>>(), Is.False);
            Assert.That(chain.Container.IsRegistered<TraceAddressIndex>(), Is.False);
            Assert.That(executions, Is.EqualTo(3));
            Assert.That(history.FinalizedCoverage?.To, Is.EqualTo(2));
            Assert.That(history.TailStatus.Records, Is.EqualTo(1));
            Assert.That(recent.Data.Txs.Select(tx => tx.Hash), Is.EqualTo(merged.Data.Txs.Select(tx => tx.Hash)));
        }
        await history.StopAsync();
    }

    [Test]
    public async Task Invalid_processed_block_never_stages_but_valid_prefix_can_be_adopted([Values(1, 2)] int rejectAt)
    {
        using PackedSwitch enabled = new();
        TraceStoreConfig config = new() { Enabled = false, AddressIndexEnabled = true };
        int completed = 0;
        List<Block> validated = [];
        IBlockTracer observer = Substitute.For<IBlockTracer>();
        observer.When(tracer => tracer.EndBlockTrace()).Do(_ => completed++);
        IBlockValidator validator = Substitute.For<IBlockValidator>();
        validator.ValidateProcessedBlock(Arg.Any<Block>(), Arg.Any<TxReceipt[]>(), Arg.Any<Block>(), out Arg.Any<string?>())
            .Returns(call =>
            {
                Block block = call.ArgAt<Block>(0);
                call[3] = block.Number == (ulong)rejectAt ? "Injected processed-block rejection" : null;
                if (block.IsGenesis) return true;
                Assert.That(completed, Is.EqualTo(validated.Count + 1));
                validated.Add(block);
                return block.Number != (ulong)rejectAt;
            });
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Berlin.Instance))
            .AddSingleton<ITraceStoreConfig>(config).AddSingleton<IBlockValidator>(validator)
            .AddDecorator<IDbFactory>((_, inner) => new HistoryFactory(inner))
            .AddModule(new TraceStorePlugin(config, new JsonRpcConfig()).Module));
        await chain.BlockProcessingQueue.StopAsync();
        Block genesis = chain.BlockTree.Head ?? throw new AssertionException("Missing genesis");
        MainProcessingContext main = (MainProcessingContext)chain.MainProcessingContext;
        CompositeBlockTracer composite = new();
        composite.AddRange(main.LifetimeScope.Resolve<IEnumerable<IBlockTracer>>()); composite.Add(observer);
        Block first = Child(genesis, 0, 0), second = Child(first, 0, 0);
        List<Block> accepted = [];
        main.BranchProcessor.BlockProcessed += (_, args) => accepted.Add(args.Block);
        Assert.Throws<InvalidBlockException>(() => main.BranchProcessor.Process(genesis.Header, [first, second], ProcessingOptions.None, composite));
        PackedHistory history = chain.Container.Resolve<PackedHistory>();
        Assert.That(history.BuildNext(CancellationToken.None), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completed, Is.EqualTo(rejectAt));
            Assert.That(history.TailStatus.Records, Is.EqualTo(rejectAt - 1));
            Assert.That(history.Coverage, Is.Null);
            Assert.That(chain.BlockTree.Head?.Hash, Is.EqualTo(genesis.Hash));
        }
        if (accepted.Count > 0)
        {
            Adopt(chain.BlockTree, accepted[0]);
            bool built = history.BuildNext(CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(built, Is.False);
                Assert.That(history.Coverage?.To, Is.EqualTo(1));
                Assert.That(history.FinalizedCoverage?.To, Is.Zero);
            }
            chain.BlockTree.ForkChoiceUpdated(accepted[0].Hash, accepted[0].Hash);
            Assert.That(history.BuildNext(CancellationToken.None), Is.True);
        }
        await history.StopAsync();
    }

    [Test]
    public async Task Archive_replay_is_lazy_and_never_populates_packed_history([Values] bool streaming)
    {
        using PackedSwitch enabled = new();
        TraceStoreConfig config = new() { Enabled = false, AddressIndexEnabled = true };
        JsonRpcConfig rpcConfig = new() { EnableTracingStreamMode = streaming };
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ITraceStoreConfig>(config).AddSingleton<IJsonRpcConfig>(rpcConfig)
            .AddDecorator<IDbFactory>((_, inner) => new HistoryFactory(inner))
            .AddModule(new TraceStorePlugin(config, rpcConfig).Module));
        await chain.BuildSomeBlocks(2);
        PackedHistory history = chain.Container.Resolve<PackedHistory>();
        (int Records, long Bytes, int CanonicalBlocks) before = history.TailStatus;
        IOtsRpcModule rpc = chain.Container.Resolve<IRpcModuleFactory<IOtsRpcModule>>().Create();
        Transaction tx = chain.BlockTree.Head!.Transactions[0];
        using ResultWrapper<List<OtsTraceEntry>> trace = rpc.ots_traceTransaction(tx.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Result.ResultType, Is.EqualTo(ResultType.Success), trace.Result.Error);
            Assert.That(trace.Data, Has.Count.EqualTo(1));
            Assert.That(history.TailStatus, Is.EqualTo(before));
            Assert.That(history.FinalizedCoverage?.To, Is.Zero);
        }
        await history.StopAsync();
    }

    [Test]
    public async Task Finalized_and_tail_queries_preserve_exact_whole_block_paging(
        [Values] bool backwards, [Values(1, 25)] int pageSize, [Values] bool immutableBase)
    {
        await using Fixture f = await Fixture.Create(immutableBase);
        Block one = f.Next(30), empty = f.Next(0), three = f.Next(2);
        if (immutableBase) Assert.That(one.Number, Is.EqualTo(2));
        TraceAddressIndex.Candidates before = f.Find(backwards, pageSize);
        f.Finalize(empty);
        f.Drain();
        TraceAddressIndex.Candidates after = f.Find(backwards, pageSize);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.Blocks, Is.EqualTo(before.Blocks));
            Assert.That(after.Positions, Is.EqualTo(before.Positions));
            Assert.That(after.Hashes, Is.EqualTo(before.Hashes));
            Assert.That(after.Blocks, Does.Not.Contain((int)empty.Number));
            Assert.That(f.History.FinalizedCoverage?.To, Is.EqualTo((int)empty.Number));
            Assert.That(f.History.TailStatus.Records, Is.EqualTo(1));
        }
        await f.Reopen();
        TraceAddressIndex.Candidates reopened = f.Find(backwards, pageSize);
        TraceAddressIndex.Candidates absent = f.Find(backwards, 25, TestItem.AddressF);
        TraceAddressIndex.Candidates bounded = f.Find(backwards, 25, from: three.Number, to: three.Number);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Positions, Is.EqualTo(before.Positions));
            Assert.That(absent.Blocks, Is.Empty);
            Assert.That(bounded.Blocks, Is.EqualTo(new[] { (int)three.Number }));
        }
    }

    [Test]
    public async Task Unfinalized_reorg_and_retained_fork_readoption_never_rewrite_packed_history(
        [Values(2, 140)] int depth, [Values] bool reopenBeforeSelection)
    {
        await using Fixture f = await Fixture.Create();
        Block finalized = f.Next(1); f.Finalize(finalized); f.Drain();
        Dictionary<string, string> packed = f.Factory.Finalized.Snapshot();
        Block common = finalized;
        List<Block> old = [];
        for (int i = 0; i < depth; i++) old.Add(f.Next(1));
        f.History.BuildNext(CancellationToken.None);
        Block fork = common;
        for (int i = 0; i < depth + 1; i++) fork = f.Next(2, fork, 1);
        if (reopenBeforeSelection) await f.Reopen();
        TraceAddressIndex.Candidates replaced = f.Find(false, int.MaxValue);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replaced.Hashes, Does.Not.Contain(old[0].Hash));
            Assert.That(f.Factory.Finalized.Snapshot(), Is.EquivalentTo(packed));
        }
        if (!reopenBeforeSelection) await f.Reopen();
        Assert.That(f.Find(true, 1).Hashes[0], Is.EqualTo(fork.Hash));
        Adopt(f.Chain.BlockTree, old[^1]);
        TraceAddressIndex.Candidates readopted = f.Find(true, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(readopted.Hashes[0], Is.EqualTo(old[^1].Hash));
            Assert.That(readopted.Positions?[0], Is.EqualTo(new[] { 0 }));
            Assert.That(f.Factory.Finalized.Snapshot(), Is.EquivalentTo(packed));
            Assert.That(f.History.FinalizedCoverage?.To, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Durable_stage_survives_restart_before_or_after_adoption_without_certifying_a_speculative_block([Values] bool adoptBeforeReopen)
    {
        await using Fixture f = await Fixture.Create();
        Block block = Child(f.Chain.BlockTree.Head!, 1, 0);
        f.History.StageProcessedBlock(block, Groups(1), CancellationToken.None);
        bool staged = f.History.BuildNext(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(staged, Is.False);
            Assert.That(f.History.Coverage, Is.Null);
        }
        if (adoptBeforeReopen) Adopt(f.Chain.BlockTree, block);
        await f.Reopen();
        if (!adoptBeforeReopen)
        {
            bool built = f.History.BuildNext(CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(built, Is.False);
                Assert.That(f.History.Coverage, Is.Null);
            }
            Adopt(f.Chain.BlockTree, block);
        }
        TraceAddressIndex.Candidates adopted = f.Find(false, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(adopted.Blocks, Is.EqualTo(new[] { 1 }));
            Assert.That(f.History.FinalizedCoverage?.To, Is.Zero);
        }
    }

    [Test]
    public async Task Missing_staged_block_never_certifies_or_skips_a_gap()
    {
        await using Fixture f = await Fixture.Create();
        Block first = f.Next(1), missing = f.Next(1, stage: false), third = f.Next(1);
        f.Finalize(third);
        f.Drain();
        TraceAddressIndex.Candidates partial = f.Find(false, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.To, Is.EqualTo(1));
            Assert.That(partial.Coverage.To, Is.EqualTo(1));
        }
        await f.Reopen();
        f.History.StageProcessedBlock(missing, Groups(1), CancellationToken.None);
        f.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Find(false, 25).Blocks, Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(f.History.TailStatus.Records, Is.Zero);
        }
    }

    [Test]
    public async Task Finality_regressions_and_hash_contradictions_fail_closed_across_restart(
        [Values("regression", "hash", "cross-checkpoint", "watermark")] string fault)
    {
        await using Fixture f = await Fixture.Create();
        Block first = f.Next(1), second = f.Next(1);
        f.Finalize(second);
        if (fault == "watermark")
        {
            _ = f.Find(false, 25); // Persist observed finality without publishing it.
        }
        else f.Drain();
        await f.Reopen();
        if (fault is "regression" or "watermark") f.Finalize(first);
        else
        {
            Block fork = Child(fault == "hash" ? first : f.Chain.BlockTree.FindBlock(0)!, 1, 1);
            f.Chain.BlockTree.SuggestBlock(fork);
            if (fault == "cross-checkpoint") Adopt(f.Chain.BlockTree, fork);
            f.Finalize(fork);
        }
        Assert.Throws<InvalidDataException>(() => f.History.BuildNext(CancellationToken.None));
        Assert.That(f.History.FindCandidates(TestItem.AddressA, 1, 3, true, 25, CancellationToken.None)?.IsError, Is.True);
    }

    [Test]
    public async Task Canonical_ancestry_must_preserve_observed_finality_even_ahead_of_publication(
        [Values("higher-finality", "null", "unknown", "head-regression")] string fault,
        [Values] bool reopen, [Values] bool queryFirst)
    {
        await using Fixture f = await Fixture.Create();
        (Block published, Block observed) = f.ObserveBeyondGap();
        Dictionary<string, string> durable = f.Factory.Finalized.Snapshot();
        Block fork = f.Next(1, published, 1);
        if (fault != "head-regression")
            for (int i = 0; i < 2; i++) fork = f.Next(1, fork, 1);
        if (fault == "higher-finality") f.Finalize(fork);
        if (fault == "null") f.Chain.BlockTree.ForkChoiceUpdated(null, null);
        if (fault == "unknown") f.Chain.BlockTree.ForkChoiceUpdated(TestItem.KeccakF, null);
        if (reopen) await f.Reopen();
        byte[] retained = f.Factory.Pending.Get("pk64-tail/v2/manifest"u8)?.ToArray()
            ?? throw new AssertionException("Missing durable tail inventory");
        if (queryFirst)
            Assert.That(f.History.FindCandidates(TestItem.AddressA, 1, fork.Number, false, 25, CancellationToken.None)?.IsError, Is.True);
        else
            Assert.Throws<InvalidDataException>(() => f.History.BuildNext(CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Factory.Finalized.Snapshot(), Is.EquivalentTo(durable), "Neither postings nor the observed watermark may change");
            Assert.That(f.History.FinalizedCoverage?.Hash, Is.EqualTo(published.Hash));
            Assert.That(f.History.FindCandidates(TestItem.AddressA, 1, observed.Number, false, 25, CancellationToken.None)?.IsError, Is.True);
            Assert.That(f.Factory.Pending.Get("pk64-tail/v2/manifest"u8), Is.EqualTo(retained), "A contradictory chain must not trigger pruning");
        }
    }

    [Test]
    public async Task Unfinalized_reorg_above_observed_finality_remains_available_with_a_publication_gap(
        [Values(2, 140)] int depth, [Values("known", "null", "unknown")] string signal)
    {
        await using Fixture f = await Fixture.Create();
        Block observed = f.ObserveBeyondGap().Observed;
        Dictionary<string, string> durable = f.Factory.Finalized.Snapshot();
        f.Next(1);
        Block fork = observed;
        for (int i = 0; i < depth; i++) fork = f.Next(1, fork, 1);
        if (signal == "null") f.Chain.BlockTree.ForkChoiceUpdated(null, null);
        if (signal == "unknown") f.Chain.BlockTree.ForkChoiceUpdated(TestItem.KeccakF, null);
        await f.Reopen();
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Find(false, 25).Coverage.To, Is.EqualTo(1), "Missing handoff still bounds certified coverage");
            Assert.That(f.Factory.Finalized.Snapshot(), Is.EquivalentTo(durable));
        }
    }

    [Test]
    public async Task Unknown_ancestry_pauses_without_pruning_and_recovers_when_the_header_arrives()
    {
        await using Fixture f = await Fixture.Create();
        Block first = f.Next(1), second = f.Next(1);
        f.Finalize(second);
        await f.History.DisposeAsync();
        IBlockTree actual = f.Chain.BlockTree;
        bool missing = true;
        IBlockTree fault = AncestryFaultTree(actual, hash => missing && hash == first.Hash);
        f.History = new(f.Factory, fault, new TraceStoreConfig(), LimboLogs.Instance, true);
        bool built = f.History.BuildNext(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(built, Is.False);
            Assert.That(f.History.TailStatus.Records, Is.EqualTo(2));
        }
        missing = false;
        f.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.To, Is.EqualTo(2));
            Assert.That(f.History.TailStatus.Records, Is.Zero);
        }
    }

    [Test]
    public async Task Unknown_ancestry_cannot_replace_observed_finality_and_a_proven_contradiction_fails_closed()
    {
        await using Fixture f = await Fixture.Create();
        (Block published, Block observed) = f.ObserveBeyondGap();
        Block fork = f.Next(1, published, 1);
        Block hidden = f.Next(1, fork, 1);
        Block tip = f.Next(1, hidden, 1); f.Finalize(tip);
        Dictionary<string, string> durable = f.Factory.Finalized.Snapshot();
        await f.History.DisposeAsync();
        bool missing = true;
        IBlockTree fault = AncestryFaultTree(f.Chain.BlockTree, hash => missing && hash == hidden.Hash);
        f.History = new(f.Factory, fault, new TraceStoreConfig(), LimboLogs.Instance, true);
        bool built = f.History.BuildNext(CancellationToken.None);
        SearchResult<TraceAddressIndex.Candidates>? unavailable = f.History.FindCandidates(TestItem.AddressA, 1, observed.Number, false, 25, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(built, Is.False);
            Assert.That(unavailable?.IsError, Is.True);
            Assert.That(f.Factory.Finalized.Snapshot(), Is.EquivalentTo(durable));
        }
        f.History.StageProcessedBlock(tip, Groups(1), CancellationToken.None);
        missing = false;
        Assert.Throws<InvalidDataException>(() => f.History.BuildNext(CancellationToken.None));
        Assert.That(f.Factory.Finalized.Snapshot(), Is.EquivalentTo(durable));
    }

    [Test]
    public async Task Unknown_finality_pauses_publication_but_preserves_recent_tail()
    {
        await using Fixture f = await Fixture.Create();
        f.Next(1); f.Next(1);
        f.Chain.BlockTree.ForkChoiceUpdated(TestItem.KeccakF, null);
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.To, Is.Zero);
            Assert.That(f.Find(false, 25).Blocks, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(f.History.TailStatus.Records, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Packed_commit_before_prune_is_restart_safe([Values] bool failPackedSync)
    {
        await using Fixture f = await Fixture.Create();
        Block block = f.Next(1); f.Finalize(block);
        _ = f.Find(false, 25); // Observe finality before injecting the append fault.
        if (failPackedSync) f.Factory.Finalized.FailSync = true;
        else f.Factory.Finalized.BeforeSync = () => f.Factory.Pending.FailBatch = true;
        Assert.Throws<IOException>(() => f.History.BuildNext(CancellationToken.None));
        Assert.That(f.Factory.Pending.Get([(byte)'p', .. block.Hash!.Bytes]), Is.Not.Null, "Prune cannot precede durable packed append");
        f.Factory.Finalized.FailSync = false; f.Factory.Finalized.BeforeSync = null; f.Factory.Pending.FailBatch = false;
        await f.Reopen();
        f.Drain();
        TraceAddressIndex.Candidates found = f.Find(false, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.Blocks, Is.EqualTo(new[] { 1 }));
            Assert.That(found.Positions?[0], Is.EqualTo(new[] { 0 }));
            Assert.That(f.History.TailStatus.Records, Is.Zero);
        }
    }

    [Test]
    public async Task Cancellation_before_commit_is_retryable_and_stop_is_idempotent()
    {
        await using Fixture f = await Fixture.Create();
        Block block = f.Next(1, stage: false);
        using CancellationTokenSource cancellation = new(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => f.History.StageProcessedBlock(block, Groups(1), cancellation.Token));
        f.History.StageProcessedBlock(block, Groups(1), CancellationToken.None);
        f.Finalize(block);
        Assert.Throws<OperationCanceledException>(() => f.History.BuildNext(cancellation.Token));
        f.Drain();
        f.History.Start();
        await Task.WhenAll(f.History.StopAsync(), f.History.StopAsync());
        Assert.That(f.History.FindCandidates(TestItem.AddressA, 1, 1, false, 25, CancellationToken.None)?.IsError, Is.True);
    }

    private static IBlockTree AncestryFaultTree(IBlockTree actual, Func<Hash256, bool> missing)
    {
        IBlockTree fault = Substitute.For<IBlockTree>();
        fault.Head.Returns(_ => actual.Head);
        fault.GenesisHash.Returns(actual.GenesisHash);
        fault.FinalizedHash.Returns(_ => actual.FinalizedHash);
        fault.FindHeader(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())
            .Returns(call => missing(call.ArgAt<Hash256>(0)) ? null
                : actual.FindHeader(call.ArgAt<Hash256>(0), call.ArgAt<BlockTreeLookupOptions>(1), call.ArgAt<ulong?>(2)));
        fault.FindBlock(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())
            .Returns(call => actual.FindBlock(call.ArgAt<Hash256>(0), call.ArgAt<BlockTreeLookupOptions>(1), call.ArgAt<ulong?>(2)));
        fault.FindBlockHash(Arg.Any<ulong>()).Returns(call => actual.FindBlockHash(call.Arg<ulong>()));
        return fault;
    }

    private static Dictionary<Address, HashSet<int>> Groups(int transactions) => transactions == 0 ? []
        : new() { [TestItem.AddressA] = Enumerable.Range(0, transactions).ToHashSet() };
    private static Block Child(Block parent, int transactions, byte fork)
    {
        Transaction[] txs = PackedHistoryFixture.Transactions(transactions,
            parent.Hash ?? throw new AssertionException("Synthetic parent must have a hash"), fork);
        return Build.A.Block.WithParent(parent).WithTransactions(txs).WithExtraData([fork]).WithGasLimit(parent.GasLimit)
            .WithDifficulty(UInt256.One).WithTotalDifficulty((parent.TotalDifficulty ?? UInt256.Zero) + UInt256.One).TestObject;
    }
    private static void Adopt(IBlockTree tree, Block block)
    {
        tree.SuggestBlock(block);
        Assert.That(tree.TryUpdateMainChain(block.Header, true, true, block), Is.True);
    }

    private sealed class PackedSwitch : IDisposable
    {
        private readonly bool _previous = PackedHistory.WriterEnabled;
        private readonly object? _path = AppContext.GetData(PackedHistoryReader.PathSetting);
        internal PackedSwitch() { AppContext.SetSwitch(PackedHistory.WriterSwitch, true); AppContext.SetData(PackedHistoryReader.PathSetting, null); }
        public void Dispose() { AppContext.SetSwitch(PackedHistory.WriterSwitch, _previous); AppContext.SetData(PackedHistoryReader.PathSetting, _path); }
    }
    private sealed class Fixture(BasicTestBlockchain chain, HistoryFactory factory, PackedHistory history, PackedHistoryFixture? snapshot) : IAsyncDisposable
    {
        internal BasicTestBlockchain Chain => chain;
        internal HistoryFactory Factory => factory;
        internal PackedHistory History = history;
        internal static async Task<Fixture> Create(bool immutable = false)
        {
            BasicTestBlockchain chain = await BasicTestBlockchain.Create();
            await chain.BlockProcessingQueue.StopAsync();
            HistoryFactory factory = new(new MemDbFactory());
            PackedHistoryFixture? snapshot = null;
            if (immutable)
            {
                Block genesis = chain.BlockTree.Head!;
                Block anchor = Child(genesis, 1, 0); Adopt(chain.BlockTree, anchor);
                snapshot = new([genesis, anchor], [65536]);
            }
            PackedHistory history = new(factory, chain.BlockTree, new TraceStoreConfig(), LimboLogs.Instance, true, snapshot?.Path);
            return new(chain, factory, history, snapshot);
        }
        internal Block Next(int transactions, Block? parent = null, byte fork = 0, bool stage = true)
        {
            Block block = Child(parent ?? Chain.BlockTree.Head!, transactions, fork);
            if (stage) History.StageProcessedBlock(block, Groups(transactions), CancellationToken.None);
            Adopt(Chain.BlockTree, block); return block;
        }
        internal void Finalize(Block block) => Chain.BlockTree.ForkChoiceUpdated(block.Hash, block.Hash);
        internal (Block Published, Block Observed) ObserveBeyondGap()
        {
            Block published = Next(1); Finalize(published); Drain();
            Next(1, stage: false);
            Block observed = Next(1); Finalize(observed); Drain();
            Assert.That(History.FinalizedCoverage?.To, Is.EqualTo((int)published.Number));
            return (published, observed);
        }
        internal void Drain() { while (History.BuildNext(CancellationToken.None)) { } }
        internal TraceAddressIndex.Candidates Find(bool backwards, int size, Address? address = null, ulong from = 1, ulong to = ulong.MaxValue)
        {
            SearchResult<TraceAddressIndex.Candidates>? result = History.FindCandidates(address ?? TestItem.AddressA, from, to, backwards, size, CancellationToken.None);
            Assert.That(result.HasValue, Is.True);
            SearchResult<TraceAddressIndex.Candidates> value = result.GetValueOrDefault();
            Assert.That(value.IsError, Is.False, value.Error);
            return value.Object ?? throw new AssertionException("Missing candidates");
        }
        internal async Task Reopen()
        {
            await History.DisposeAsync();
            History = new(factory, chain.BlockTree, new TraceStoreConfig(), LimboLogs.Instance, true, snapshot?.Path);
        }
        public async ValueTask DisposeAsync()
        {
            await History.DisposeAsync(); snapshot?.Dispose(); Chain.Dispose();
        }
    }

    private sealed class HistoryFactory(IDbFactory inner) : IDbFactory
    {
        internal readonly PackedHistoryPendingBlocksTests.FaultDb Pending = new();
        internal readonly FinalizedDb Finalized = new();
        public IDb CreateDb(DbSettings settings) => settings.DbName switch
        {
            TraceStorePlugin.DbName => throw new AssertionException("Trace database forbidden in packed mode"),
            PackedHistoryPendingBlocks.DbName => Pending,
            _ => inner.CreateDb(settings)
        };
        public IColumnsDb<T> CreateColumnsDb<T>(DbSettings settings) where T : struct, Enum => settings.DbName == PackedHistory.FinalizedDbName
            ? (IColumnsDb<T>)(object)Finalized : inner.CreateColumnsDb<T>(settings);
    }
    private sealed class FinalizedDb : IColumnsDb<PackedHistoryFinalizedColumns>
    {
        private readonly MemColumnsDb<PackedHistoryFinalizedColumns> _inner = new();
        internal bool FailSync;
        internal Action? BeforeSync;
        public bool WasRepairedOnOpen => false;
        public IDb GetColumnDb(PackedHistoryFinalizedColumns key) => _inner.GetColumnDb(key);
        public IEnumerable<PackedHistoryFinalizedColumns> ColumnKeys => _inner.ColumnKeys;
        public IColumnsWriteBatch<PackedHistoryFinalizedColumns> StartWriteBatch() => _inner.StartWriteBatch();
        public IColumnDbSnapshot<PackedHistoryFinalizedColumns> CreateSnapshot() => _inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => _inner.Flush(onlyWal);
        public void SyncWal() { BeforeSync?.Invoke(); if (FailSync) throw new IOException("Injected finalized WAL sync failure"); }
        public void Dispose() => _inner.Dispose();
        internal Dictionary<string, string> Snapshot() => ColumnKeys.SelectMany(column => GetColumnDb(column).GetAll()
            .Where(pair => pair.Value is not null).Select(pair => new KeyValuePair<string, string>($"{column}:{Convert.ToHexString(pair.Key)}", Convert.ToHexString(pair.Value!))))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }
}
