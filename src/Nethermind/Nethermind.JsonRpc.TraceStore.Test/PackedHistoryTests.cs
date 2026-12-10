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
using Nethermind.Blockchain.Receipts;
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
using Nethermind.State;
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
    public async Task Flat_main_stays_in_ram_until_boundary_and_owner_survives_worker_stop()
    {
        using PackedEnvironment enabled = new();
        TraceStoreConfig config = new() { Enabled = false, AddressIndexEnabled = true };
        HistoryFactory? factory = null;
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<IFlatDbConfig>(new FlatDbConfig { Enabled = true })
            .AddSingleton<ITraceStoreConfig>(config)
            .AddDecorator<IDbFactory>((_, inner) => factory = new HistoryFactory(inner))
            .AddModule(new TraceStorePlugin(config, new JsonRpcConfig()).Module));
        PackedHistory history = chain.Container.Resolve<PackedHistory>();
        bool built = history.BuildNext(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.RamCoordinated, Is.True);
            Assert.That(built, Is.False);
        }
        HistoryFactory stores = factory ?? throw new AssertionException("Missing factory");
        long writes = stores.Pending.WritesCount;
        int syncs = stores.Pending.SyncCalls;
        await chain.BuildSomeBlocks(3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.TailStatus.Records, Is.EqualTo(3));
            Assert.That(stores.Pending.WritesCount, Is.EqualTo(writes), "fresh state stays RAM-only");
            Assert.That(stores.Pending.SyncCalls, Is.EqualTo(syncs));
        }
        await history.StopAsync();
        await history.DisposeAsync();
        IStatePersistenceBarrier barrier = chain.Container.Resolve<IStatePersistenceBarrier>();
        barrier.FlushDeferred();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stores.Pending.SyncCalls, Is.EqualTo(syncs + 1));
            Assert.That(stores.Pending.WritesCount - writes, Is.EqualTo(4));
        }
    }

    [Test]
    public async Task Actual_trie_backend_uses_visible_per_block_durable_fallback()
    {
        using PackedEnvironment enabled = new();
        TraceStoreConfig config = new() { Enabled = false, AddressIndexEnabled = true };
        HistoryFactory? factory = null;
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<IFlatDbConfig>(new FlatDbConfig { Enabled = false })
            .AddSingleton<ITraceStoreConfig>(config)
            .AddDecorator<IDbFactory>((_, inner) => factory = new HistoryFactory(inner))
            .AddModule(new TraceStorePlugin(config, new JsonRpcConfig()).Module));
        PackedHistory history = chain.Container.Resolve<PackedHistory>();
        _ = history.BuildNext(CancellationToken.None);
        HistoryFactory stores = factory ?? throw new AssertionException("Missing factory");
        int syncs = stores.Pending.SyncCalls;
        await chain.BuildSomeBlocks(2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.RamCoordinated, Is.False);
            Assert.That(history.TailStatus.Records, Is.EqualTo(2));
            Assert.That(stores.Pending.SyncCalls - syncs, Is.EqualTo(2));
            Assert.That(chain.Container.IsRegisteredWithKey<IDb>(TraceStorePlugin.DbName), Is.False);
        }
        await history.StopAsync();
    }

    [Test]
    public async Task Reused_flat_state_identity_checkpoints_distinct_validated_hashes()
    {
        using PackedEnvironment enabled = new();
        TraceStoreConfig config = new() { Enabled = false, AddressIndexEnabled = true };
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<IFlatDbConfig>(new FlatDbConfig { Enabled = true })
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Berlin.Instance))
            .AddSingleton<ITraceStoreConfig>(config)
            .AddDecorator<IDbFactory>((_, inner) => new HistoryFactory(inner))
            .AddModule(new TraceStorePlugin(config, new JsonRpcConfig()).Module));
        Block genesis = chain.BlockTree.Head ?? throw new AssertionException("Missing genesis");
        Block original = await chain.AddBlock(Transfer(TestItem.AddressB));
        PackedHistoryRecovery recovery = chain.Container.Resolve<PackedHistoryRecovery>();
        long before = recovery.ReusedStateCheckpoints;
        await chain.BlockProcessingQueue.StopAsync();
        Block suggested = Build.A.Block.WithHeader(original.Header.Clone()).WithTransactions(Transfer(TestItem.AddressC)).TestObject;
        MainProcessingContext main = (MainProcessingContext)chain.MainProcessingContext;
        CompositeBlockTracer tracer = new();
        tracer.AddRange(main.LifetimeScope.Resolve<IEnumerable<IBlockTracer>>());
        Block fork = main.BranchProcessor.Process(genesis.Header, [suggested], ProcessingOptions.None, tracer)[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fork.Hash, Is.Not.EqualTo(original.Hash));
            Assert.That(fork.StateRoot, Is.EqualTo(original.StateRoot), "same sender nonce and gas, different zero-value recipient");
            Assert.That(chain.Container.Resolve<IStateReader>().HasStateForBlock(fork.Header), Is.True);
            Assert.That(recovery.ReusedStateCheckpoints, Is.EqualTo(before + 1));
        }
        PackedHistory history = chain.Container.Resolve<PackedHistory>();
        Adopt(chain.BlockTree, fork);
        SearchResult<TraceAddressIndex.Candidates>? found = history.FindCandidates(TestItem.AddressC, 1, 1, false, 25, CancellationToken.None);
        Assert.That(found?.Object?.Hashes, Is.EqualTo(new[] { fork.Hash }));
        await history.StopAsync();

        static Transaction Transfer(Address to) => Build.A.Transaction.WithNonce(0).WithTo(to).WithValue(0)
            .WithGasPrice(1).WithGasLimit(21_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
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
        [Values(2, 140)] int depth, [Values] bool reopenBeforeSelection, [Values] bool ramCoordinated)
    {
        await using Fixture f = await Fixture.Create(buffer: ramCoordinated ? 1 : null);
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
    public async Task Canonical_extension_reads_only_the_delta_and_preserves_replay_and_reorg([Values(1, 3)] int delta)
    {
        await using Fixture f = await Fixture.Create(buffer: 10_000);
        await f.History.DisposeAsync();
        IBlockTree view = AncestryFaultTree(f.Chain.BlockTree, _ => false);
        f.History = new(f.Factory, view, new TraceStoreConfig(), LimboLogs.Instance, true, recovery: f.Recovery);
        for (int i = 0; i < 3; i++) f.Next(1);
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False);
        Block prior = f.Chain.BlockTree.Head ?? throw new AssertionException("Missing prior head");
        for (int i = 0; i < delta; i++) f.Next(1);
        view.ClearReceivedCalls();
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.Coverage?.Hash, Is.EqualTo(f.Chain.BlockTree.Head?.Hash));
            Assert.That(f.History.Coverage?.To, Is.EqualTo(3 + delta));
            Assert.That(view.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IBlockTree.FindHeader)), Is.EqualTo(delta - 1));
            view.DidNotReceive().FindBlock(prior.Hash ?? throw new AssertionException("Missing prior hash"), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>());
        }
        Block head = f.Chain.BlockTree.Head ?? throw new AssertionException("Missing head");
        f.History.StageProcessedBlock(head, Groups(1), CancellationToken.None);
        view.ClearReceivedCalls();
        bool replayPublished = f.History.BuildNext(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replayPublished, Is.False);
            Assert.That(view.ReceivedCalls().Count(call => call.GetMethodInfo().Name is nameof(IBlockTree.FindHeader) or nameof(IBlockTree.FindBlock)), Is.Zero);
        }
        Block fork = f.Next(2, prior, 1);
        TraceAddressIndex.Candidates replaced = f.Find(false, int.MaxValue);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replaced.Coverage.Hash, Is.EqualTo(fork.Hash));
            Assert.That(replaced.Blocks, Is.EqualTo(new[] { 1, 2, 3, 4 }));
            Assert.That(replaced.Positions?[^1], Is.EqualTo(new[] { 0, 1 }));
            Assert.That(replaced.Hashes, Does.Not.Contain(head.Hash));
        }
        Adopt(f.Chain.BlockTree, head);
        TraceAddressIndex.Candidates readopted = f.Find(false, int.MaxValue);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(readopted.Coverage.Hash, Is.EqualTo(head.Hash));
            Assert.That(readopted.Blocks, Is.EqualTo(Enumerable.Range(1, 3 + delta)));
            Assert.That(readopted.Hashes, Does.Not.Contain(fork.Hash));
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
    public async Task Missing_staged_block_never_certifies_or_skips_a_gap([Values] bool reopenBeforeFill)
    {
        await using Fixture f = await Fixture.Create();
        Block first = f.Next(1), missing = f.Next(1, stage: false), third = f.Next(1);
        _ = f.Find(false, 25);
        Block fourth = f.Next(1);
        f.Finalize(fourth);
        f.Drain();
        TraceAddressIndex.Candidates partial = f.Find(false, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.To, Is.EqualTo(1));
            Assert.That(partial.Coverage.To, Is.EqualTo(1));
        }
        if (reopenBeforeFill) await f.Reopen();
        f.History.StageProcessedBlock(missing, Groups(1), CancellationToken.None);
        f.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Find(false, 25).Blocks, Is.EqualTo(new[] { 1, 2, 3, 4 }));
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
    public async Task Future_finality_certifies_executed_ancestors_only_after_hash_proof([Values] bool missingProof)
    {
        await using Fixture f = await Fixture.Create();
        Block first = f.Next(1), head = f.Next(1);
        Block hidden = Child(head, 1, 0), future = Child(hidden, 1, 0);
        f.Chain.BlockTree.SuggestBlock(hidden);
        f.Chain.BlockTree.SuggestBlock(future);
        f.Finalize(future);
        await f.History.DisposeAsync();
        bool hide = missingProof;
        f.History = new(f.Factory, AncestryFaultTree(f.Chain.BlockTree, hash => hide && hash == hidden.Hash),
            new TraceStoreConfig(), LimboLogs.Instance, true);
        if (missingProof)
        {
            bool built = f.History.BuildNext(CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(built, Is.False);
                Assert.That(f.History.TailStatus.Records, Is.EqualTo(2));
                Assert.That(f.History.FinalizedCoverage?.To, Is.Zero);
            }
        }
        hide = false;
        f.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.Hash, Is.EqualTo(head.Hash));
            Assert.That(f.History.TailStatus.Records, Is.Zero);
        }
        await f.Reopen();
        f.History.StageProcessedBlock(hidden, Groups(1), CancellationToken.None);
        Adopt(f.Chain.BlockTree, hidden);
        f.Drain();
        Assert.That(f.History.FinalizedCoverage?.Hash, Is.EqualTo(hidden.Hash));
        Adopt(f.Chain.BlockTree, first);
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False, "same-chain state rewind pauses for ordinary MAIN replay");
    }

    [Test]
    public async Task Moving_execution_head_reuses_bounded_progress_of_a_distant_finalized_descendant()
    {
        await using Fixture f = await Fixture.Create();
        Block head = f.Next(1);
        List<Block> descendants = [];
        Block cursor = head;
        for (int i = 0; i < 8200; i++)
        {
            cursor = Child(cursor, 1, 0);
            descendants.Add(cursor);
            f.Chain.BlockTree.SuggestBlock(cursor);
        }
        f.Finalize(cursor);
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False, "first bounded proof step");
        for (int i = 0; i < 2; i++)
        {
            f.History.StageProcessedBlock(descendants[i], Groups(1), CancellationToken.None);
            Adopt(f.Chain.BlockTree, descendants[i]);
            if (i == 0) Assert.That(f.History.BuildNext(CancellationToken.None), Is.False, "moving head must not restart the proof");
        }
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.True, "third proof step reaches the advancing execution head");
        f.Drain();
        long reads = f.History.AncestryHeadersRead;
        f.History.StageProcessedBlock(descendants[2], Groups(1), CancellationToken.None);
        Adopt(f.Chain.BlockTree, descendants[2]);
        f.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.To, Is.EqualTo(4));
            Assert.That(f.History.AncestryHeadersRead - reads, Is.LessThanOrEqualTo(8),
                "near-head reuse may prove a few newly published checkpoint links, but must not repeat a 4096-header descent");
            Assert.That(reads, Is.LessThanOrEqualTo(8200));
        }
    }

    [Test]
    public async Task Explicit_partial_start_binds_parent_without_claiming_empty_history([Values] bool olderFinality)
    {
        await using Fixture f = await Fixture.Create(start: 3);
        if (olderFinality) f.Finalize(f.Chain.BlockTree.FindBlock(1) ?? throw new AssertionException("Missing snapshot ancestor"));
        bool built = f.History.BuildNext(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(built, Is.False);
            Assert.That(f.History.Coverage, Is.Null);
            Assert.That(f.History.FinalizedCoverage, Is.Null);
        }
        Block first = f.Next(1);
        TraceAddressIndex.Candidates found = f.Find(false, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.Coverage.From, Is.EqualTo(3));
            Assert.That(found.Blocks, Is.EqualTo(new[] { 3 }));
            Assert.That(found.FirstParent, Is.EqualTo(first.ParentHash));
        }
        OtsRpcModule rpc = new((_, _) => throw new AssertionException("Partial history cannot trigger archive replay"),
            f.Chain.BlockTree, f.Chain.Container.Resolve<IReceiptFinder>(), f.Chain.SpecProvider, new JsonRpcConfig(), null, f.History);
        using ResultWrapper<OtsSearchResult> unavailable = rpc.ots_searchTransactionsBefore(TestItem.AddressF, 0, 25);
        Assert.That(unavailable.Result.ResultType, Is.EqualTo(ResultType.Failure));
        await f.Reopen();
        Assert.That(f.Find(false, 25).Coverage.From, Is.EqualTo(3));
        await f.History.DisposeAsync();
        f.History = new(f.Factory, f.Chain.BlockTree, new TraceStoreConfig { AddressIndexFromBlock = 2 }, LimboLogs.Instance, true);
        Assert.Throws<InvalidDataException>(() => f.History.BuildNext(CancellationToken.None), "the start is part of the persistent schema binding");
    }

    [Test]
    public async Task Restart_head_below_observed_or_published_finality_regenerates_only_ordinary_replay([Values] bool publishBeforeCrash)
    {
        await using Fixture f = await Fixture.Create(buffer: 400);
        Block saved = f.Next(1);
        f.Recovery?.Checkpoint();
        Block second = f.Next(1), third = f.Next(1);
        f.Finalize(third);
        _ = f.Find(false, 25); // A durable finality observation is not a state checkpoint.
        if (publishBeforeCrash) while (f.History.FlushBuffered(CancellationToken.None)) { }
        await f.CrashTo(saved);
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False, "a valid state rewind must neither poison nor index-only replay");
        SearchResult<TraceAddressIndex.Candidates>? paused = f.History.FindCandidates(TestItem.AddressA, 1, 3, false, 25, CancellationToken.None);
        Assert.That(paused?.IsError, Is.True, "do not expose future coverage during ordinary state replay");
        foreach (Block replayed in new[] { second, third })
        {
            f.History.StageProcessedBlock(replayed, Groups(1), CancellationToken.None);
            Adopt(f.Chain.BlockTree, replayed);
        }
        while (f.History.FlushBuffered(CancellationToken.None)) { }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.To, Is.EqualTo(3));
            Assert.That(f.Find(false, 25).Blocks, Is.EqualTo(new[] { 1, 2, 3 }));
        }
    }

    [Test]
    public async Task Finalized_buffer_targets_batch_publication_without_forcing_it_at_state_checkpoint([Values(400, 800)] int target)
    {
        await using Fixture f = await Fixture.Create(buffer: target);
        Block first = f.Next(1);
        f.Finalize(first);
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False);
        f.Recovery?.Checkpoint();
        Assert.That(f.History.FinalizedCoverage?.To, Is.Zero, "state pressure writes only the recovery journal");
        Block second = f.Next(1), third = f.Next(1), fourth = f.Next(1), fifth = f.Next(1);
        f.Finalize(fifth);
        f.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.To, Is.EqualTo(5));
            Assert.That(f.History.PublishedBatches, Is.EqualTo(1));
            Assert.That(f.History.PublishedBlocks, Is.EqualTo(5));
            Assert.That(f.History.TailStatus.Records, Is.Zero);
        }
    }

    [Test]
    public async Task Ram_publication_amortizes_more_than_64_blocks_and_drains_the_final_partial_batch([Values(65, 1024, 1025)] int count)
    {
        await using Fixture f = await Fixture.Create(buffer: 1);
        Block finalized = f.Next(1);
        for (int i = 1; i < count; i++) finalized = f.Next(1);
        f.Next(1);
        f.Finalize(finalized);
        TraceAddressIndex.Candidates before = f.Find(false, int.MaxValue);
        MemDb packed = (MemDb)f.Factory.Finalized.GetColumnDb(PackedHistoryFinalizedColumns.Packed);
        long writes = packed.WritesCount;
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.PublishedBatches, Is.EqualTo(1));
            Assert.That(f.History.PublishedBlocks, Is.EqualTo(Math.Min(count, 1024)));
            Assert.That(packed.WritesCount - writes, Is.EqualTo(1), "the shared partial chunk is written once per publication, not once per 64 blocks");
        }
        f.Drain();
        TraceAddressIndex.Candidates after = f.Find(false, int.MaxValue);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.PublishedBatches, Is.EqualTo((count + 1023) / 1024));
            Assert.That(f.History.PublishedBlocks, Is.EqualTo(count));
            Assert.That(packed.WritesCount - writes, Is.EqualTo(f.History.PublishedBatches));
            Assert.That(f.History.FinalizedCoverage?.Hash, Is.EqualTo(finalized.Hash));
            Assert.That(f.History.TailStatus.Records, Is.EqualTo(1));
            Assert.That(after.Blocks, Is.EqualTo(before.Blocks));
            Assert.That(after.Hashes, Is.EqualTo(before.Hashes));
            Assert.That(after.Positions, Is.EqualTo(before.Positions));
        }
        await f.Reopen();
        Assert.That(f.Find(false, int.MaxValue).Hashes, Is.EqualTo(before.Hashes));
    }

    [Test]
    public async Task Publication_capacity_retries_only_prepared_prefixes_and_preserves_pause_and_cancellation(
        [Values("shrink", "pause", "cancel")] string outcome)
    {
        await using Fixture f = await Fixture.Create(buffer: 1);
        await f.History.DisposeAsync();
        IBlockTree view = AncestryFaultTree(f.Chain.BlockTree, _ => false);
        f.History = new(f.Factory, view, new TraceStoreConfig(), LimboLogs.Instance, true, recovery: f.Recovery);
        Block first = f.Next(1); f.Finalize(first); f.Drain();
        Block finalized = first;
        for (int i = 0; i < 130; i++) finalized = f.Next(1);
        f.Finalize(finalized);
        TraceAddressIndex.Candidates before = f.Find(false, int.MaxValue);
        long writes = f.Factory.Finalized.Packed.WritesCount;
        int attempts = 0;
        using CancellationTokenSource cancellation = new();
        // Inject the precommit capacity signal while reading the existing partial chunk, without a 128-MiB fixture.
        f.Factory.Finalized.Packed.BeforeRead = () =>
        {
            attempts++;
            if (outcome == "shrink" && attempts > 2) return;
            if (outcome == "cancel") cancellation.Cancel();
            throw new PackedHistoryFinalizedIndex.CapacityException();
        };
        view.ClearReceivedCalls();
        if (outcome == "cancel")
            Assert.Throws<OperationCanceledException>(() => f.History.BuildNext(cancellation.Token));
        else
            Assert.That(f.History.BuildNext(cancellation.Token), Is.EqualTo(outcome == "shrink"));
        f.Factory.Finalized.Packed.BeforeRead = null;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(outcome == "shrink" ? 3 : outcome == "pause" ? 8 : 1));
            Assert.That(view.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IBlockTree.FindBlock)), Is.EqualTo(130),
                "capacity retries must reuse the prepared blocks and memberships");
            Assert.That(f.History.FinalizedCoverage?.To, Is.EqualTo(outcome == "shrink" ? 33 : 1));
            Assert.That(f.Factory.Finalized.Packed.WritesCount - writes, Is.EqualTo(outcome == "shrink" ? 1 : 0));
        }
        f.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.Hash, Is.EqualTo(finalized.Hash));
            Assert.That(f.Find(false, int.MaxValue).Hashes, Is.EqualTo(before.Hashes));
            Assert.That(f.History.TailStatus.Records, Is.Zero);
        }
    }

    [Test]
    public async Task Capacity_exception_from_native_commit_is_not_retried_or_treated_as_a_pause()
    {
        await using Fixture f = await Fixture.Create(buffer: 1);
        Block finalized = f.Next(1);
        for (int i = 1; i < 130; i++) finalized = f.Next(1);
        f.Finalize(finalized);
        _ = f.Find(false, int.MaxValue);
        int attempts = 0;
        f.Factory.Finalized.BeforeSync = () =>
        {
            attempts++;
            throw new PackedHistoryFinalizedIndex.CapacityException();
        };
        Assert.Throws<PackedHistoryFinalizedIndex.CapacityException>(() => f.History.BuildNext(CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => f.History.BuildNext(CancellationToken.None));
        f.Factory.Finalized.BeforeSync = null;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(f.History.PublishedBlocks, Is.Zero);
            Assert.That(f.History.TailStatus.Records, Is.EqualTo(130));
        }
    }

    [Test]
    public async Task Repeated_below_threshold_attempts_do_not_reload_publication_groups()
    {
        await using Fixture f = await Fixture.Create(buffer: 10_000);
        await f.History.DisposeAsync();
        IBlockTree view = AncestryFaultTree(f.Chain.BlockTree, _ => false);
        f.History = new(f.Factory, view, new TraceStoreConfig(), LimboLogs.Instance, true, recovery: f.Recovery);
        Block first = f.Next(1);
        f.Finalize(first);
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False);
        f.Recovery?.Checkpoint();
        view.ClearReceivedCalls();
        long reads = f.Factory.Pending.ReadsCount;
        long writes = f.Factory.Pending.WritesCount;
        int syncs = f.Factory.Pending.SyncCalls;
        for (int attempt = 0; attempt < 16; attempt++)
            Assert.That(f.History.BuildNext(CancellationToken.None), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IBlockTree.FindBlock)), Is.Zero);
            Assert.That(f.Factory.Pending.ReadsCount, Is.EqualTo(reads));
            Assert.That(f.Factory.Pending.WritesCount, Is.EqualTo(writes));
            Assert.That(f.Factory.Pending.SyncCalls, Is.EqualTo(syncs));
            Assert.That(f.History.PublishedBlocks, Is.Zero);
            Assert.That(f.History.Coverage?.Hash, Is.EqualTo(first.Hash));
            Assert.That(f.History.BufferStatus.ThresholdTriggers, Is.Zero);
        }
        bool flushed = f.History.FlushBuffered(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(flushed, Is.True);
            Assert.That(f.History.FinalizedCoverage?.Hash, Is.EqualTo(first.Hash));
        }
    }

    [Test]
    public async Task Buffer_status_distinguishes_canonical_finality_and_checkpoint_protection()
    {
        await using Fixture f = await Fixture.Create(buffer: 10_000);
        Block first = f.Next(1);
        f.Next(1); f.Next(1);
        f.Finalize(first);
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False);
        PackedHistory.BufferSnapshot before = f.History.BufferStatus;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.FinalizedNotPackedCanonicalBlocks, Is.EqualTo(1));
            Assert.That(before.UnfinalizedCanonicalBlocks, Is.EqualTo(2));
            Assert.That(before.UnfinalizedCanonicalEncodedBytes, Is.EqualTo(before.FinalizedNotPackedCanonicalEncodedBytes * 2));
            Assert.That(before.UncheckpointedRamRecords, Is.EqualTo(3));
            Assert.That(before.UncheckpointedRamEncodedBytes, Is.EqualTo(before.RetainedEncodedBytes));
            Assert.That(before.DurableRecords, Is.Zero);
        }
        f.Recovery?.Checkpoint();
        PackedHistory.BufferSnapshot checkpointed = f.History.BufferStatus;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpointed.DurableRecords, Is.EqualTo(3));
            Assert.That(checkpointed.DurableEncodedBytes, Is.EqualTo(before.RetainedEncodedBytes));
            Assert.That(checkpointed.UncheckpointedRamEncodedBytes, Is.Zero);
            Assert.That(checkpointed.FinalizedNotPackedCanonicalEncodedBytes, Is.EqualTo(before.FinalizedNotPackedCanonicalEncodedBytes));
        }
        while (f.History.FlushBuffered(CancellationToken.None)) { }
        PackedHistory.BufferSnapshot published = f.History.BufferStatus;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(published.FinalizedNotPackedCanonicalBlocks, Is.Zero);
            Assert.That(published.UnfinalizedCanonicalBlocks, Is.EqualTo(2));
            Assert.That(published.DurableRecords, Is.EqualTo(2));
            Assert.That(published.ForcedTriggers, Is.EqualTo(1));
            Assert.That(published.PeakFinalizedCanonicalEncodedBytes, Is.EqualTo(before.FinalizedNotPackedCanonicalEncodedBytes));
        }
    }

    [Test]
    public async Task Publication_trigger_counters_distinguish_threshold_pressure_and_forced_drain(
        [Values("threshold", "capacity", "forced")] string trigger)
    {
        await using Fixture f = await Fixture.Create(buffer: trigger == "threshold" ? 400 : 10_000,
            maxTailBlocks: trigger == "capacity" ? 4 : PackedHistoryPendingBlocks.MaxBlocks);
        f.Next(1); f.Next(1);
        Block third = f.Next(1);
        f.Finalize(third);
        if (trigger == "forced") while (f.History.FlushBuffered(CancellationToken.None)) { }
        else f.Drain();
        PackedHistory.BufferSnapshot status = f.History.BufferStatus;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.PublishedBlocks, Is.EqualTo(3));
            Assert.That(status.ThresholdTriggers, Is.EqualTo(trigger == "threshold" ? 1 : 0));
            Assert.That(status.CapacityTriggers, Is.EqualTo(trigger == "capacity" ? 1 : 0));
            Assert.That(status.ForcedTriggers, Is.EqualTo(trigger == "forced" ? 1 : 0));
            Assert.That(status.PeakFinalizedCanonicalEncodedBytes, Is.GreaterThan(0));
        }
    }

    [Test]
    public async Task Dispose_drains_only_the_already_proven_finalized_suffix([Values(3, 1025)] int count)
    {
        await using Fixture f = await Fixture.Create(buffer: 10_000);
        Block finalized = f.Next(1);
        for (int i = 1; i < count; i++) finalized = f.Next(1);
        f.Next(1);
        Block unfinalized = f.Next(1);
        f.Finalize(finalized);
        _ = f.Find(false, 25);
        PackedHistory stopped = f.History;
        long proofReads = stopped.AncestryHeadersRead;
        await stopped.DisposeAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped.PublishedBlocks, Is.EqualTo(count));
            Assert.That(stopped.PublishedBatches, Is.EqualTo((count + 1023) / 1024));
            Assert.That(stopped.AncestryHeadersRead, Is.EqualTo(proofReads), "shutdown must not perform new ancestry walks");
            Assert.That(f.Factory.Pending.Get([(byte)'p', .. unfinalized.Hash!.Bytes]), Is.Not.Null);
        }
        await f.Reopen();
        _ = f.Find(false, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.FinalizedCoverage?.Hash, Is.EqualTo(finalized.Hash));
            Assert.That(f.History.BufferStatus.UnfinalizedCanonicalBlocks, Is.EqualTo(2));
            Assert.That(f.History.BufferStatus.UncheckpointedRamRecords, Is.Zero);
        }
    }

    [Test]
    public async Task Shutdown_does_not_prove_or_publish_a_future_signal_with_missing_ancestry()
    {
        await using Fixture f = await Fixture.Create(buffer: 10_000);
        f.Next(1);
        Block head = f.Next(1);
        await f.History.DisposeAsync();
        Block hidden = Child(head, 1, 0), future = Child(hidden, 1, 0);
        f.Chain.BlockTree.SuggestBlock(hidden); f.Chain.BlockTree.SuggestBlock(future);
        f.Finalize(future);
        f.History = new(f.Factory, AncestryFaultTree(f.Chain.BlockTree, hash => hash == hidden.Hash),
            new TraceStoreConfig(), LimboLogs.Instance, true, recovery: f.Recovery);
        Assert.That(f.History.BuildNext(CancellationToken.None), Is.False);
        long proofReads = f.History.AncestryHeadersRead;
        await f.History.StopAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.PublishedBlocks, Is.Zero);
            Assert.That(f.History.AncestryHeadersRead, Is.EqualTo(proofReads));
            Assert.That(f.History.TailStatus.Records, Is.EqualTo(2));
            Assert.That(f.History.BufferStatus.DurableRecords, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Shutdown_skips_a_changed_or_unavailable_canonical_selection([Values] bool unavailable)
    {
        await using Fixture f = await Fixture.Create(buffer: 10_000);
        await f.History.DisposeAsync();
        bool changed = false;
        IBlockTree actual = f.Chain.BlockTree;
        IBlockTree view = AncestryFaultTree(actual, _ => false);
        view.FindBlockHash(Arg.Any<ulong>()).Returns(call => changed
            ? unavailable ? null : TestItem.KeccakF
            : actual.FindBlockHash(call.Arg<ulong>()));
        f.History = new(f.Factory, view, new TraceStoreConfig(), LimboLogs.Instance, true, recovery: f.Recovery);
        f.Next(1);
        Block second = f.Next(1);
        f.Finalize(second);
        _ = f.Find(false, 25);
        changed = true;
        await f.History.StopAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.History.PublishedBlocks, Is.Zero);
            Assert.That(f.History.BufferStatus.FinalizedNotPackedCanonicalBlocks, Is.EqualTo(2));
            Assert.That(f.History.BufferStatus.DurableRecords, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Shutdown_fault_propagates_without_discarding_the_recovery_journal(
        [Values("checkpoint", "packed-sync", "prune")] string fault)
    {
        await using Fixture f = await Fixture.Create(buffer: 10_000);
        f.Next(1); f.Next(1);
        Block third = f.Next(1);
        f.Finalize(third);
        _ = f.Find(false, 25);
        if (fault == "checkpoint") f.Factory.Pending.FailSync = true;
        else if (fault == "packed-sync") f.Factory.Finalized.FailSync = true;
        else f.Factory.Finalized.BeforeSync = () => f.Factory.Pending.FailBatch = true;
        await Assert.ThrowsAsync<IOException>(f.History.StopAsync);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Factory.Pending.Get([(byte)'p', .. third.Hash!.Bytes]), Is.Not.Null);
            Assert.Throws<ObjectDisposedException>(() => f.History.StageProcessedBlock(third, Groups(1), CancellationToken.None));
        }
        f.Factory.Pending.FailSync = f.Factory.Pending.FailBatch = f.Factory.Finalized.FailSync = false;
        f.Factory.Finalized.BeforeSync = null;
        await Assert.ThrowsAsync<IOException>(() => f.History.DisposeAsync().AsTask());
        PackedHistoryRecovery owner = f.Recovery ?? throw new AssertionException("Missing recovery owner");
        if (fault == "packed-sync") owner.Dispose();
        else Assert.Throws<InvalidDataException>(owner.Dispose);
        f.Recovery = null;
        f.History = new(f.Factory, f.Chain.BlockTree, new TraceStoreConfig(), LimboLogs.Instance, true);
        f.Drain();
        Assert.That(f.Find(false, 25).Blocks, Is.EqualTo(new[] { 1, 2, 3 }));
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

    private sealed class PackedEnvironment : IDisposable
    {
        private readonly string? _previous = Environment.GetEnvironmentVariable("NETHERMIND_PK64_STATE_COORDINATED");
        internal PackedEnvironment() => Environment.SetEnvironmentVariable("NETHERMIND_PK64_STATE_COORDINATED", "true");
        public void Dispose() => Environment.SetEnvironmentVariable("NETHERMIND_PK64_STATE_COORDINATED", _previous);
    }

    private sealed class PackedSwitch : IDisposable
    {
        private readonly bool _previous = PackedHistory.WriterEnabled;
        private readonly object? _path = AppContext.GetData(PackedHistoryReader.PathSetting);
        internal PackedSwitch() { AppContext.SetSwitch(PackedHistory.WriterSwitch, true); AppContext.SetData(PackedHistoryReader.PathSetting, null); }
        public void Dispose() { AppContext.SetSwitch(PackedHistory.WriterSwitch, _previous); AppContext.SetData(PackedHistoryReader.PathSetting, _path); }
    }
    private sealed class Fixture(BasicTestBlockchain chain, HistoryFactory factory, PackedHistory history, PackedHistoryFixture? snapshot,
        int start, PackedHistoryRecovery? recovery) : IAsyncDisposable
    {
        internal BasicTestBlockchain Chain => chain;
        internal HistoryFactory Factory = factory;
        internal PackedHistory History = history;
        internal PackedHistoryRecovery? Recovery = recovery;
        internal static async Task<Fixture> Create(bool immutable = false, int start = 1, long? buffer = null,
            int maxTailBlocks = PackedHistoryPendingBlocks.MaxBlocks)
        {
            BasicTestBlockchain chain = await BasicTestBlockchain.Create();
            await chain.BlockProcessingQueue.StopAsync();
            HistoryFactory factory = new(new MemDbFactory());
            PackedHistoryFixture? snapshot = null;
            for (int number = 1; number < start; number++) Adopt(chain.BlockTree, Child(chain.BlockTree.Head!, 0, 0));
            if (immutable)
            {
                Block genesis = chain.BlockTree.Head!;
                Block anchor = Child(genesis, 1, 0); Adopt(chain.BlockTree, anchor);
                snapshot = new([genesis, anchor], [65536]);
            }
            PackedHistoryRecovery? recovery = buffer is null ? null : new(factory, LimboLogs.Instance, true, buffer, maxTailBlocks: maxTailBlocks);
            PackedHistory history = new(factory, chain.BlockTree, new TraceStoreConfig { AddressIndexFromBlock = start }, LimboLogs.Instance, true, snapshot?.Path, recovery);
            return new(chain, factory, history, snapshot, start, recovery);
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
            History = new(Factory, chain.BlockTree, new TraceStoreConfig { AddressIndexFromBlock = start }, LimboLogs.Instance, true, snapshot?.Path, Recovery);
        }
        internal async Task CrashTo(Block saved)
        {
            // Preserve the pre-shutdown durable image; successful graceful draining must not alter this crash witness.
            HistoryFactory durable = Factory.CopyForCrash();
            PackedHistoryRecovery crashed = Recovery ?? throw new AssertionException("RAM owner required");
            await History.DisposeAsync();
            crashed.Dispose();
            Factory = durable;
            Recovery = new(Factory, LimboLogs.Instance, true, crashed.FinalizedBufferBytes);
            Adopt(chain.BlockTree, saved);
            History = new(Factory, chain.BlockTree, new TraceStoreConfig { AddressIndexFromBlock = start },
                LimboLogs.Instance, true, recovery: Recovery);
        }
        public async ValueTask DisposeAsync()
        {
            await History.DisposeAsync(); Recovery?.Dispose(); snapshot?.Dispose(); Chain.Dispose();
        }
    }

    private sealed class HistoryFactory(IDbFactory inner) : IDbFactory
    {
        internal readonly PackedHistoryPendingBlocksTests.FaultDb Pending = new();
        internal readonly FinalizedDb Finalized = new();
        internal HistoryFactory CopyForCrash()
        {
            HistoryFactory copy = new(new MemDbFactory());
            foreach (KeyValuePair<byte[], byte[]> entry in Pending.GetAll()) copy.Pending.Set(entry.Key, entry.Value);
            foreach (PackedHistoryFinalizedColumns column in Finalized.ColumnKeys)
                foreach (KeyValuePair<byte[], byte[]> entry in Finalized.GetColumnDb(column).GetAll()) copy.Finalized.GetColumnDb(column).Set(entry.Key, entry.Value);
            return copy;
        }
        public IDb CreateDb(DbSettings settings) => settings.DbName switch
        {
            TraceStorePlugin.DbName => throw new AssertionException("Trace database forbidden in packed mode"),
            PackedHistoryPendingBlocks.DbName => Pending,
            _ => inner.CreateDb(settings)
        };
        public IColumnsDb<T> CreateColumnsDb<T>(DbSettings settings) where T : struct, Enum => settings.DbName == PackedHistory.FinalizedDbName
            ? (IColumnsDb<T>)(object)Finalized : inner.CreateColumnsDb<T>(settings);
    }
    private sealed class ReadFaultDb : MemDb
    {
        internal Action? BeforeRead;
        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            BeforeRead?.Invoke();
            return base.Get(key, flags);
        }
    }

    private sealed class FinalizedDb : IColumnsDb<PackedHistoryFinalizedColumns>
    {
        private readonly MemColumnsDb<PackedHistoryFinalizedColumns> _inner = new();
        internal readonly ReadFaultDb Packed = new();
        internal bool FailSync;
        internal Action? BeforeSync;
        public bool WasRepairedOnOpen => false;
        public IDb GetColumnDb(PackedHistoryFinalizedColumns key) => key == PackedHistoryFinalizedColumns.Packed ? Packed : _inner.GetColumnDb(key);
        public IEnumerable<PackedHistoryFinalizedColumns> ColumnKeys => _inner.ColumnKeys;
        public IColumnsWriteBatch<PackedHistoryFinalizedColumns> StartWriteBatch() => new InMemoryColumnWriteBatch<PackedHistoryFinalizedColumns>(this);
        public IColumnDbSnapshot<PackedHistoryFinalizedColumns> CreateSnapshot() => _inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => _inner.Flush(onlyWal);
        public void SyncWal() { BeforeSync?.Invoke(); if (FailSync) throw new IOException("Injected finalized WAL sync failure"); }
        public void Dispose() => _inner.Dispose();
        internal Dictionary<string, string> Snapshot() => ColumnKeys.SelectMany(column => GetColumnDb(column).GetAll()
            .Where(pair => pair.Value is not null).Select(pair => new KeyValuePair<string, string>($"{column}:{Convert.ToHexString(pair.Key)}", Convert.ToHexString(pair.Value!))))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }
}
