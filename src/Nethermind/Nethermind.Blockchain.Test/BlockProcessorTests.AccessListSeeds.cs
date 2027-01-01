// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Test.Threading;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State.OverridableEnv;
using NSubstitute;
using NUnit.Framework;
using NUnit.Framework.Constraints;

namespace Nethermind.Blockchain.Test;

public partial class BlockProcessorTests
{
    private static readonly Address SharedContract = TestItem.AddressE;
    private static readonly Address Delegated = TestItem.PrivateKeyD.Address;
    private static readonly Address Beneficiary = TestItem.AddressF;

    // slot0 += 1; slot1 = CALLVALUE (5 -> 0 refunds); TSTORE(2, 7); slot3 = TLOAD(2).
    private static readonly byte[] SharedContractCode =
    [
        0x60, 0x00, 0x54, 0x60, 0x01, 0x01, 0x60, 0x00, 0x55,
        0x34, 0x60, 0x01, 0x55,
        0x60, 0x07, 0x60, 0x02, 0x5d,
        0x60, 0x02, 0x5c, 0x60, 0x03, 0x55,
        0x00,
    ];

    private const string ReadingJavaScriptTracer =
        "{ops: [], step: function(log, db) { var op = log.op.toString(); if (op == 'SLOAD' || op == 'SSTORE' || op == 'TLOAD') this.ops.push(op + ':' + log.getGas()); }," +
        " result: function(ctx, db) { return { ops: this.ops, balance: db.getBalance(ctx.from).toString(), nonce: db.getNonce(ctx.from) }; }, fault: function() {}}";

    public static IEnumerable<TestCaseData> AccessListSeedGethTracers()
    {
        yield return Case(new GethTraceOptions { Tracer = "callTracer" }, "callTracer");
        yield return Case(new GethTraceOptions { Tracer = "callTracer", TracerConfig = Config("{\"withLog\":true}") }, "callTracerWithLogs");
        yield return Case(new GethTraceOptions { Tracer = "prestateTracer" }, "prestateTracer");
        yield return Case(new GethTraceOptions { Tracer = "prestateTracer", TracerConfig = Config("{\"diffMode\":true}") }, "prestateTracerDiffMode");
        yield return Case(new GethTraceOptions { Tracer = "4byteTracer" }, "4byteTracer");
        yield return Case(new GethTraceOptions { Tracer = "stateGasTracer" }, "stateGasTracer");
        yield return Case(new GethTraceOptions { EnableMemory = true, EnableReturnData = true }, "structLogs");
        yield return Case(new GethTraceOptions { Tracer = ReadingJavaScriptTracer }, "javaScriptTracer");

        static TestCaseData Case(GethTraceOptions options, string name) =>
            new TestCaseData(options).SetName($"AccessListSeed_WhenTracingEachTransaction_ExecutesOnlyItAndMatchesTheReplay({name})");

        static JsonElement Config(string json) => JsonDocument.Parse(json).RootElement;
    }

    [TestCaseSource(nameof(AccessListSeedGethTracers))]
    public async Task AccessListSeed_WhenTracingEachTransaction_ExecutesOnlyItAndMatchesTheReplay(GethTraceOptions options)
    {
        // Every transaction is traced alone, once replaying its prefix and once seeded from the block's access list,
        // read back from the store as for any historical block; the seeded trace executes only its target.
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();

        for (int i = 0; i < block.Transactions.Length; i++)
        {
            Hash256 target = block.Transactions[i].Hash!;
            GethTraceOptions traceOptions = options with { TxHash = target };
            ExecutionCounter replayed = new();
            ExecutionCounter seeded = new();

            string expected = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, traceOptions), seeds: null, replayed));
            string actual = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, traceOptions), seeds, seeded));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(replayed.Calls, Is.EqualTo(i + 1), $"precondition: the replay of transaction {i} executes its prefix");
                Assert.That(seeded.Calls, Is.EqualTo(1), $"transaction {i} is seeded from the access list, so only it executes");
                Assert.That(actual, Is.EqualTo(expected), $"the seeded trace of transaction {i} must be byte-identical to the replay");
            }
        }
    }

    [Test]
    public async Task AccessListSeed_WhenTracingEachTransactionParityStyle_ExecutesOnlyItAndMatchesTheReplay()
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        ParityTraceTypes types = ParityTraceTypes.Trace | ParityTraceTypes.StateDiff | ParityTraceTypes.VmTrace;

        for (int i = 0; i < block.Transactions.Length; i++)
        {
            Hash256 target = block.Transactions[i].Hash!;
            ExecutionCounter replayed = new();
            ExecutionCounter seeded = new();

            string expected = chain.JsonSerializer.Serialize(new ParityTxTraceFromReplay(
                TraceOneThroughTraceEnvironment(chain, parent, block, target, _ => new ParityLikeBlockTracer(target, types), seeds: null, replayed), true));
            string actual = chain.JsonSerializer.Serialize(new ParityTxTraceFromReplay(
                TraceOneThroughTraceEnvironment(chain, parent, block, target, _ => new ParityLikeBlockTracer(target, types), seeds, seeded), true));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(replayed.Calls, Is.EqualTo(i + 1), $"precondition: the replay of transaction {i} executes its prefix");
                Assert.That(seeded.Calls, Is.EqualTo(1), $"transaction {i} is seeded from the access list, so only it executes");
                Assert.That(actual, Is.EqualTo(expected), $"trace, state diff and VM trace of transaction {i} must be byte-identical to the replay");
            }
        }
    }

    [TestCase(false, TestName = "AccessListSeed_WhenTheListIsCarriedByTheBlock_SeedsWithoutTheStore")]
    [TestCase(true, TestName = "AccessListSeed_WhenTheListIsReadFromTheStore_Seeds")]
    public async Task AccessListSeed_WhereverTheValidListComesFrom_Seeds(bool fromStore)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block produced = await AddSharedStateBlock(chain);
        IBlockAccessListStore store = chain.Container.Resolve<IBlockAccessListStore>();
        ReadOnlyBlockAccessList stored = store.Get((ulong)produced.Number, produced.Hash!)!;
        Assert.That(stored.WireHash, Is.EqualTo(produced.Header.BlockAccessListHash), "precondition: the store holds the list the header commits to");
        if (!fromStore) store.Delete((ulong)produced.Number, produced.Hash!);
        Block block = fromStore ? Historical(produced) : new Block(produced.Header, produced.Body, stored);
        Hash256 target = block.Transactions[^1].Hash!;
        GethTraceOptions options = new() { TxHash = target, Tracer = "prestateTracer", TracerConfig = JsonDocument.Parse("{\"diffMode\":true}").RootElement };
        ExecutionCounter replayed = new();
        ExecutionCounter seeded = new();

        string expected = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, options), seeds: null, replayed));
        string actual = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, options), chain.Container.Resolve<IPrefixStateSeedSource>(), seeded));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seeded.Calls, Is.EqualTo(1), "a valid list seeds the last transaction whether it is carried or stored");
            Assert.That(actual, Is.EqualTo(expected), "the seeded prestate diff equals the replay");
        }
    }

    [TestCase(false, TestName = "AccessListSeed_WhenTheListIsPruned_ReplaysThePrefixWithTheSameTraces")]
    [TestCase(true, TestName = "AccessListSeed_WhenTheStoredListDoesNotMatchTheHeader_ReplaysThePrefixWithTheSameTraces")]
    public async Task AccessListSeed_WhenTheListCannotBeTrusted_ReplaysThePrefixWithTheSameTraces(bool corrupt)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IBlockAccessListStore store = chain.Container.Resolve<IBlockAccessListStore>();
        store.Delete((ulong)block.Number, block.Hash!);
        if (corrupt) store.Insert((ulong)block.Number, block.Hash!, new ReadOnlyBlockAccessList());
        Assert.That(store.Get((ulong)block.Number, block.Hash!)?.WireHash, Is.Not.EqualTo(block.Header.BlockAccessListHash), "precondition: nothing the header commits to is left");
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        Hash256 target = block.Transactions[^1].Hash!;
        GethTraceOptions options = new() { TxHash = target, Tracer = "prestateTracer", TracerConfig = JsonDocument.Parse("{\"diffMode\":true}").RootElement };
        ExecutionCounter replayed = new();
        ExecutionCounter seeded = new();
        ExecutionCounter parallelExecutions = new();
        using ParallelTraceBudget budget = new(2);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain, executions: parallelExecutions), seeds, Budgets(chain, budget), LimboLogs.Instance);

        string expected = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, options), seeds: null, replayed));
        string actual = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, options), seeds, seeded));
        bool tracedInParallel = parallel.TryTrace(block, parent,
            (state, txHash) => GethStyleTracer.CreateOptionsTracer(block.Header, options with { TxHash = txHash }, state, chain.SpecProvider),
            afterTransactions: null, CancellationToken.None, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seeded.Calls, Is.EqualTo(block.Transactions.Length), "without a list the header commits to, the prefix is replayed");
            Assert.That(actual, Is.EqualTo(expected), "the fallback trace equals the replay");
            Assert.That(tracedInParallel, Is.False, "a block whose list cannot be trusted is left to the sequential replay");
            Assert.That(parallelExecutions.Calls, Is.Zero, "the parallel tracer declines before executing anything");
        }
    }

    [TestCase("callTracer")]
    [TestCase("prestateTracer")]
    [TestCase(null, TestName = "AccessListSeed_ParallelBlockTrace_TracesEachTransactionOnceLikeTheReplay(structLogs)")]
    public async Task AccessListSeed_ParallelBlockTrace_TracesEachTransactionOnceLikeTheReplay(string? tracerName)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        GethTraceOptions traceOptions = new() { Tracer = tracerName! };
        ExecutionCounter executions = new();
        using ParallelTraceBudget budget = new(3);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain, executions: executions), seeds, Budgets(chain, budget), LimboLogs.Instance);

        string expected = chain.JsonSerializer.Serialize(new GethLikeTxTraceCollection(TraceWholeBlockThroughTraceEnvironment(chain, parent, block,
            state => GethStyleTracer.CreateOptionsTracer(block.Header, traceOptions, state, chain.SpecProvider))));
        bool traced = parallel.TryTrace(block, parent,
            (state, txHash) => GethStyleTracer.CreateOptionsTracer(block.Header, traceOptions with { TxHash = txHash }, state, chain.SpecProvider),
            afterTransactions: null, CancellationToken.None, out IReadOnlyList<GethLikeTxTrace>? traces);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traced, Is.True, "a block with a valid access list is traced in parallel");
            Assert.That(traces!, Has.Count.EqualTo(block.Transactions.Length));
            Assert.That(chain.JsonSerializer.Serialize(new GethLikeTxTraceCollection(traces!)), Is.EqualTo(expected), "each transaction traced alone on its seeded state equals the replay");
            Assert.That(executions.Calls, Is.EqualTo(block.Transactions.Length), "every transaction executes once: a refused seed would replay its prefix and show up here");
        }
    }

    [Test]
    public async Task AccessListSeed_ParallelBlockTrace_TracesTheRewardsOnTheStateAfterTheLastTransaction([Values] bool stream)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain(builder => builder.AddSingleton<IRewardCalculator>(new ZeroRewardToTheBeneficiary()));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        ParityTraceTypes types = ParityTraceTypes.Trace | ParityTraceTypes.StateDiff | ParityTraceTypes.Rewards;
        ExecutionCounter executions = new();
        using ParallelTraceBudget budget = new(3);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain, executions: executions), seeds, Budgets(chain, budget), LimboLogs.Instance);

        IReadOnlyCollection<ParityLikeTxTrace> sequential = TraceWholeBlockThroughTraceEnvironment(chain, parent, block, _ => new ParityLikeBlockTracer(types));
        List<ParityLikeTxTrace> emitted = [];
        IReadOnlyList<ParityLikeTxTrace>? traces = null;
        bool traced = stream
            ? parallel.TryStream(block, parent,
                (_, txHash) => new ParityLikeBlockTracer(txHash, types & ~ParityTraceTypes.Rewards),
                _ => new ParityLikeBlockTracer(types), new CollectingTraceStream<ParityLikeTxTrace>(emitted), CancellationToken.None)
            : parallel.TryTrace(block, parent,
                (_, txHash) => new ParityLikeBlockTracer(txHash, types & ~ParityTraceTypes.Rewards),
                _ => new ParityLikeBlockTracer(types), CancellationToken.None, out traces);
        if (stream) traces = emitted;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traced, Is.True, "a block with a valid access list is traced in parallel, rewards included");
            Assert.That(sequential.Count, Is.EqualTo(block.Transactions.Length + 1), "precondition: the transactions and the reward");
            Assert.That(chain.JsonSerializer.Serialize(ParityTxTraceFromStore.FromTxTrace(traces!)),
                Is.EqualTo(chain.JsonSerializer.Serialize(ParityTxTraceFromStore.FromTxTrace(sequential))),
                "each transaction and the reward, traced on the seeded state, equal the replay");
            Assert.That(executions.Calls, Is.EqualTo(block.Transactions.Length), "the reward pass is seeded with the end of the block, so no transaction runs twice");
        }
    }

    [Test]
    public async Task AccessListSeed_ParallelBlockTrace_WhenTheBlockIsNeverRewarded_SkipsTheRewardPass([Values] bool stream)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain(builder => builder.AddSingleton<IRewardCalculator>(NoBlockRewards.Instance));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        ParityTraceTypes types = ParityTraceTypes.Trace | ParityTraceTypes.StateDiff | ParityTraceTypes.Rewards;
        ExecutionCounter executions = new();
        using ParallelTraceBudget budget = new(3);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain, executions: executions), seeds, Budgets(chain, budget), LimboLogs.Instance);

        IReadOnlyCollection<ParityLikeTxTrace> sequential = TraceWholeBlockThroughTraceEnvironment(chain, parent, block, _ => new ParityLikeBlockTracer(types));
        int rewardTracers = 0;
        List<ParityLikeTxTrace> emitted = [];
        IReadOnlyList<ParityLikeTxTrace>? traces = null;
        bool traced = stream
            ? parallel.TryStream(block, parent,
                (_, txHash) => new ParityLikeBlockTracer(txHash, types & ~ParityTraceTypes.Rewards),
                _ => { rewardTracers++; return new ParityLikeBlockTracer(types); }, new CollectingTraceStream<ParityLikeTxTrace>(emitted), CancellationToken.None)
            : parallel.TryTrace(block, parent,
                (_, txHash) => new ParityLikeBlockTracer(txHash, types & ~ParityTraceTypes.Rewards),
                _ => { rewardTracers++; return new ParityLikeBlockTracer(types); }, CancellationToken.None, out traces);
        if (stream) traces = emitted;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traced, Is.True, "a block with a valid access list is traced in parallel");
            Assert.That(sequential.Count, Is.EqualTo(block.Transactions.Length), "precondition: the replay traces no reward");
            Assert.That(chain.JsonSerializer.Serialize(ParityTxTraceFromStore.FromTxTrace(traces!)),
                Is.EqualTo(chain.JsonSerializer.Serialize(ParityTxTraceFromStore.FromTxTrace(sequential))),
                "skipping the reward pass leaves the traces equal to the replay");
            Assert.That(rewardTracers, Is.Zero, "a block that is never rewarded is not replayed for its rewards");
            Assert.That(executions.Calls, Is.EqualTo(block.Transactions.Length), "each transaction runs once");
        }
    }

    /// <summary>The transaction after the first one waits until the last one is traced, so the workers finish the block
    /// out of order, and the response must still read as it did when every transaction was serialized in its turn.</summary>
    [Test]
    public async Task AccessListSeed_ParallelStream_WhenTransactionsFinishOutOfOrder_SerializesOnTheWorkersAndWritesTheBytesOfTheInTurnStream(
        [Values("trace_replayBlockTransactions", "trace_block", "trace_filter", "callTracer", "structLogs")] string rpc)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain(builder => builder.AddSingleton<IRewardCalculator>(new ZeroRewardToTheBeneficiary()));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        using ParallelTraceBudget budget = new(3);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain), seeds, Budgets(chain, budget), LimboLogs.Instance);

        StreamedBlock inTurn = StreamInParallel(chain, parallel, parent, block, rpc, inTurn: true);
        StreamedBlock ahead = StreamInParallel(chain, parallel, parent, block, rpc, inTurn: false);
        bool serializedAhead = rpc != "trace_filter";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inTurn.Overtaken && ahead.Overtaken, Is.True, "precondition: the last transaction finishes before the second one starts");
            Assert.That(JsonDocument.Parse(ahead.Json).RootElement.GetArrayLength(), rpc == "trace_filter" ? Is.EqualTo(FilteredCount) : Is.GreaterThanOrEqualTo(block.Transactions.Length),
                "precondition: every transaction is in the response, or as many as the filter lets through");
            Assert.That(ahead.SerializedWrites, serializedAhead ? Is.Positive : Is.Zero,
                "every shape but trace_filter, whose filter depends on the traces before it, is serialized on the workers");
            Assert.That(ahead.InTurnWrites, serializedAhead ? Is.Zero : Is.Positive, "and only trace_filter is serialized in block order");
            Assert.That(ahead.Json, Is.EqualTo(inTurn.Json), "traces serialized on the workers read byte for byte as traces serialized in block order");
        }
    }

    [Test]
    public async Task AccessListSeed_ParallelStream_WhenTheResponseFailsMidBlock_SurfacesTheFailureAndReleasesTheBudget([Values] bool cancel)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        using ParallelTraceBudget budget = new(3);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain), seeds, Budgets(chain, budget), LimboLogs.Instance);
        using CancellationTokenSource cancellation = new();
        GethTraceOptions options = new() { Tracer = "callTracer" };
        const int failingWrite = 3;

        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0));
        using Utf8JsonWriter writer = new(pipe.Writer, ResponseWriterOptions);
        writer.WriteStartArray();
        FailingStream<GethLikeTxTrace> stream = new(GethLikeTraceStream.Rent(writer, pipe.Writer, cancellation.Token), failingWrite, () =>
        {
            if (!cancel) throw new IOException("client went away");
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        });

        Exception? escaped = Assert.Catch(() => parallel.TryStream(block, parent,
            (state, txHash) => GethStyleTracer.CreateOptionsTracer(block.Header, options with { TxHash = txHash }, state, chain.SpecProvider),
            afterTransactions: null, stream, cancellation.Token));
        writer.Flush();
        string written = ReadAll(pipe);

        IResolveConstraint failure = cancel ? Is.InstanceOf<OperationCanceledException>() : Is.InstanceOf<IOException>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(escaped, failure, "the failure of the response is the failure of the trace");
            Assert.That(JsonDocument.Parse(written + "]").RootElement.GetArrayLength(), Is.EqualTo(failingWrite - 1), "the response holds the transactions written before the failure, in order, and nothing after it");
            Assert.That(stream.WritesAfterFailure, Is.Zero, "nothing is written once a write failed");
            Assert.That(StreamInParallel(chain, parallel, parent, block, "callTracer", inTurn: false).Json, Is.Not.Empty,
                "the failed run gave back every permit and environment: the next block is traced in parallel");
        }
    }

    [Test]
    public async Task AccessListSeed_ParallelStream_WorkerDeadlineCancelsBlockedFlushAndPreservesTimeout()
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        using ParallelTraceBudget budget = new(2);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain), seeds, Budgets(chain, budget), LimboLogs.Instance) { StreamedPerWorker = 1 };
        using CancellationTokenSource request = new();
        using CancellationTokenSource readTimeout = new(TimeSpan.FromSeconds(10));
        using ManualResetEventSlim flushStarted = new(false);
        ManualTimeProvider clock = new();
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        using Utf8JsonWriter writer = new(pipe.Writer, ResponseWriterOptions);
        writer.WriteStartArray();
        Task<bool> run = Task.Run(() =>
        {
            GethLikeTraceStream stream = GethLikeTraceStream.Rent(writer, pipe.Writer, request.Token);
            try
            {
                return parallel.TryStream(block, parent, (_, txHash) =>
                {
                    IBlockTracer<GethLikeTxTrace> inner = Substitute.For<IBlockTracer<GethLikeTxTrace>>();
                    inner.StartNewTxTrace(Arg.Any<Transaction>()).Returns(NullTxTracer.Instance);
                    if (txHash == block.Transactions[2].Hash)
                    {
                        inner.BuildResult().Returns(Array.Empty<GethLikeTxTrace>());
                        inner.When(t => t.EndTxTrace()).Do(_ =>
                        {
                            if (!flushStarted.Wait(TimeSpan.FromSeconds(10), request.Token)) throw new TimeoutException("No output flush started.");
                            clock.AdvanceAndFireTimer(TimeSpan.FromSeconds(1));
                        });
                        return new GethLikeBlockDeadlineTracer(inner, new GethTraceOptions { DeadlineClock = clock, Timeout = TimeSpan.FromSeconds(1) }, request.Token);
                    }
                    inner.BuildResult().Returns(new[] { new GethLikeTxTrace { TxHash = txHash, ReturnValue = txHash == block.Transactions[1].Hash ? new byte[32 * 1024] : [] } });
                    return inner;
                }, afterTransactions: null, stream, request.Token);
            }
            finally { stream.Return(); }
        });

        try
        {
            ReadResult read = await pipe.Reader.ReadAsync(readTimeout.Token);
            try
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(read.Buffer.Length, Is.GreaterThan(16 * 1024), "only the second result can fill the pipe");
                    Assert.That(run.IsCompleted, Is.False);
                }
                flushStarted.Set();
                GethTraceDeadlineException? failure = await Assert.ThrowsAsync<GethTraceDeadlineException>(async () => await run.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.That(failure!.Message, Is.EqualTo("execution timeout"), "worker expiry must wake the writer without draining the pipe");
            }
            finally { pipe.Reader.AdvanceTo(read.Buffer.Start); }
        }
        finally
        {
            request.Cancel();
            flushStarted.Set();
            pipe.Writer.CancelPendingFlush();
            try
            {
                // Observe a failed run after the assertions, or join it before disposing the writer.
                await ((Task)run).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                writer.Dispose();
                await pipe.Writer.CompleteAsync();
                await pipe.Reader.CompleteAsync();
            }
        }
    }

    /// <summary>A trace_filter that skips the first trace and keeps the next ones: a filter serialized out of order
    /// would skip and keep other traces.</summary>
    private const int FilteredCount = 3;

    /// <summary>With one place per worker, the window is full while the second transaction is held: the workers stop
    /// taking transactions until it is written, and a failed write wakes them rather than leaving them waiting.</summary>
    [Test]
    public async Task AccessListSeed_ParallelStream_WhenTheWindowIsFull_WaitsForTheOldestTransaction([Values] bool failTheWrite)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        using ParallelTraceBudget budget = new(2);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain), seeds, Budgets(chain, budget), LimboLogs.Instance) { StreamedPerWorker = 1 };
        GethTraceOptions options = new() { Tracer = "callTracer" };
        using ManualResetEventSlim release = new(false);
        using ManualResetEventSlim thirdTraced = new(false);
        int highestStarted = 0;

        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0));
        using Utf8JsonWriter writer = new(pipe.Writer, ResponseWriterOptions);
        writer.WriteStartArray();
        IParallelTraceStream<GethLikeTxTrace> stream = GethLikeTraceStream.Rent(writer, pipe.Writer, CancellationToken.None);
        if (failTheWrite) stream = new FailingStream<GethLikeTxTrace>(stream, failingWrite: 2, () => throw new IOException("client went away"));

        Task<bool> run = Task.Run(() => parallel.TryStream(block, parent, (state, txHash) =>
        {
            int index = Array.FindIndex(block.Transactions, tx => tx.Hash == txHash);
            InterlockedMax(ref highestStarted, index);
            if (index == 1) release.Wait(TimeSpan.FromSeconds(10));
            IBlockTracer<GethLikeTxTrace> tracer = GethStyleTracer.CreateOptionsTracer(block.Header, options with { TxHash = txHash }, state, chain.SpecProvider);
            return index == 2 ? new CompletionTracer<GethLikeTxTrace>(tracer, thirdTraced.Set) : tracer;
        }, afterTransactions: null, stream, CancellationToken.None));

        int startedWhileHeld;
        try
        {
            Assert.That(thirdTraced.Wait(TimeSpan.FromSeconds(10)), Is.True, "precondition: the transaction after the held one is traced");
            Thread.Sleep(200);
            startedWhileHeld = Volatile.Read(ref highestStarted);
        }
        finally
        {
            release.Set();
        }

        bool finished = Task.WaitAny([run], TimeSpan.FromSeconds(10)) == 0;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(startedWhileHeld, Is.EqualTo(2), "two workers with one place each: the held transaction and the one after it");
            Assert.That(finished, Is.True, "the workers waiting for a place are woken by the write, or by its failure");
            if (failTheWrite) Assert.That(run.Exception?.InnerException, Is.InstanceOf<IOException>());
            else Assert.That(run.Result, Is.True);
        }

        static void InterlockedMax(ref int target, int value)
        {
            int current = Volatile.Read(ref target);
            while (value > current)
            {
                int seen = Interlocked.CompareExchange(ref target, value, current);
                if (seen == current) return;
                current = seen;
            }
        }
    }

    /// <summary>Before any transaction is traced, the stream learns whether the workers release their own traces, and
    /// gets the token that stops them, which a failed worker cancels: a trace waiting for room inside a permit stops.</summary>
    [Test]
    public async Task AccessListSeed_ParallelStream_StartsTheStreamWithTheTokenAFailedWorkerCancels([Values] bool inTurn)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        using ParallelTraceBudget budget = new(2);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain), seeds, Budgets(chain, budget), LimboLogs.Instance);
        GethTraceOptions options = new() { Tracer = "callTracer" };
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0));
        using Utf8JsonWriter writer = new(pipe.Writer, ResponseWriterOptions);
        writer.WriteStartArray();
        IParallelTraceStream<GethLikeTxTrace> geth = GethLikeTraceStream.Rent(writer, pipe.Writer, CancellationToken.None);
        BlockStartRecordingStream<GethLikeTxTrace> stream = new(inTurn ? new InTurnStream<GethLikeTxTrace>(geth) : geth);
        int startsBeforeTracing = -1;

        Assert.That(() => parallel.TryStream(block, parent, (state, txHash) =>
        {
            int index = Array.FindIndex(block.Transactions, tx => tx.Hash == txHash);
            if (index == 0) startsBeforeTracing = stream.Starts;
            if (index == block.Transactions.Length - 1) throw new InvalidOperationException("worker failed");
            return GethStyleTracer.CreateOptionsTracer(block.Header, options with { TxHash = txHash }, state, chain.SpecProvider);
        }, afterTransactions: null, stream, CancellationToken.None), Throws.InvalidOperationException.With.Message.EqualTo("worker failed"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions, Has.Length.GreaterThan(2), "precondition: the failing transaction is traced by a worker");
            Assert.That(startsBeforeTracing, Is.EqualTo(1), "the stream is started once, before the first transaction is traced");
            Assert.That(stream.Starts, Is.EqualTo(1));
            Assert.That(stream.SerializedAhead, Is.EqualTo(!inTurn));
            Assert.That(stream.Stop.IsCancellationRequested, Is.True, "the failed worker stops the others through the token");
        }
    }

    /// <summary>One place per worker, with the oldest transaction not yet written held: once the last transaction is
    /// taken, the workers with nothing left to take give their threads back rather than wait for a place they would
    /// give straight back.</summary>
    /// <param name="waiting">False: one worker per transaction after the first, so every worker loops back after the
    /// last one is taken. True: one worker fewer, the third and the last transactions held too, so the workers that
    /// finished wait for a place when the write of the second frees one and the last transaction takes it.</param>
    [Test]
    public async Task AccessListSeed_ParallelStream_WhenTheLastTransactionIsTakenWithTheWindowFull_GivesTheWorkerThreadsBack([Values] bool waiting)
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        int last = block.Transactions.Length - 1;
        int workers = waiting ? last - 1 : last;
        int helperThreads = workers - 1;
        int otherThreads = 2 * workers - helperThreads;
        using ParallelTraceBudget budget = new(workers);
        using ParallelBlockTracer parallel = new(() => BuildParallelEnvironment(chain), seeds, Budgets(chain, budget), LimboLogs.Instance) { StreamedPerWorker = 1 };
        GethTraceOptions options = new() { Tracer = "callTracer" };
        using CountdownEvent occupied = new(otherThreads);
        using CountdownEvent taken = new(workers);
        using CountdownEvent finished = new(workers - 2);
        using ManualResetEventSlim releaseWorkers = new(false);
        using ManualResetEventSlim releaseOldest = new(false);
        using ManualResetEventSlim release = new(false);
        using ManualResetEventSlim lastTaken = new(false);
        // Two helpers at most still hold a transaction; a race can free one more thread without the fix, never two.
        using CountdownEvent probes = new(helperThreads - 2);
        Task[] blockers = new Task[otherThreads];
        Task[] probing = new Task[probes.InitialCount];

        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0));
        using Utf8JsonWriter writer = new(pipe.Writer, ResponseWriterOptions);
        writer.WriteStartArray();
        IParallelTraceStream<GethLikeTxTrace> stream = GethLikeTraceStream.Rent(writer, pipe.Writer, CancellationToken.None);

        Task<bool> run = Task.FromResult(false);
        bool threadsGivenBack;
        bool traced;
        try
        {
            for (int i = 0; i < blockers.Length; i++)
                blockers[i] = parallel.QueueWorker(() => { occupied.Signal(); releaseWorkers.Wait(); });
            Assert.That(occupied.Wait(TimeSpan.FromSeconds(10)), Is.True, "precondition: every worker thread but one per helper is held");

            run = Task.Run(() => parallel.TryStream(block, parent, (state, txHash) =>
            {
                int index = Array.FindIndex(block.Transactions, tx => tx.Hash == txHash);
                IBlockTracer<GethLikeTxTrace> tracer = GethStyleTracer.CreateOptionsTracer(block.Header, options with { TxHash = txHash }, state, chain.SpecProvider);
                if (index == 0) return tracer;

                if (index > workers)
                {
                    lastTaken.Set();
                    release.Wait();
                    return tracer;
                }

                // No worker loops back before every worker holds a transaction, so each one takes exactly one.
                taken.Signal();
                if (index == 1) releaseOldest.Wait();
                else if (waiting && index == 2) release.Wait();
                else taken.Wait(TimeSpan.FromSeconds(10));
                return waiting && index > 2 ? new CompletionTracer<GethLikeTxTrace>(tracer, () => finished.Signal()) : tracer;
            }, afterTransactions: null, stream, CancellationToken.None));

            Assert.That(taken.Wait(TimeSpan.FromSeconds(10)), Is.True, "precondition: one transaction is taken by each worker");
            if (waiting)
            {
                Assert.That(finished.Wait(TimeSpan.FromSeconds(10)), Is.True, "precondition: the transactions behind the held ones are traced");
                // Their workers find the window full and wait in Reserve; the write of the first one frees one place.
                Thread.Sleep(200);
                releaseOldest.Set();
                Assert.That(lastTaken.Wait(TimeSpan.FromSeconds(10)), Is.True, "precondition: the place the write freed takes the last transaction");
            }

            for (int i = 0; i < probing.Length; i++)
                probing[i] = parallel.QueueWorker(() => { probes.Signal(); probes.Wait(TimeSpan.FromSeconds(10)); });
            threadsGivenBack = probes.Wait(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseOldest.Set();
            release.Set();
            releaseWorkers.Set();
            foreach (Task? blocker in blockers)
            {
                if (blocker is not null) await blocker;
            }

            foreach (Task? probe in probing)
            {
                if (probe is not null) await probe;
            }

            // Awaited before the events the run waits on are disposed, whatever failed above.
            traced = await run.WaitAsync(TimeSpan.FromSeconds(10));
        }

        writer.WriteEndArray();
        writer.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(threadsGivenBack, Is.True, "every helper with nothing left to take gives its thread back while the oldest transaction is held");
            Assert.That(traced, Is.True, "the block is traced in parallel once the held transactions are released");
            Assert.That(JsonDocument.Parse(ReadAll(pipe)).RootElement.GetArrayLength(), Is.EqualTo(block.Transactions.Length), "every transaction is written once the held ones are");
        }
    }

    private static readonly JsonWriterOptions ResponseWriterOptions = new()
    {
        SkipValidation = true,
        Encoder = EthereumJsonSerializer.JsonOptions.Encoder,
        MaxDepth = EthereumJsonSerializer.JsonOptions.MaxDepth,
    };

    /// <summary>The JSON array a block was streamed into, and how its traces reached it.</summary>
    /// <param name="Json">The JSON array the block was streamed into.</param>
    /// <param name="Overtaken">The last transaction finished before the second one started.</param>
    /// <param name="SerializedWrites">Writes of traces serialized on the workers.</param>
    /// <param name="InTurnWrites">Writes of traces serialized in block order.</param>
    private readonly record struct StreamedBlock(string Json, bool Overtaken, int SerializedWrites, int InTurnWrites);

    /// <summary>Streams the block in parallel the way the RPC module does, into a pipe.</summary>
    private static StreamedBlock StreamInParallel(BasicTestBlockchain chain, ParallelBlockTracer parallel, BlockHeader parent, Block block, string rpc, bool inTurn)
    {
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0));
        using Utf8JsonWriter writer = new(pipe.Writer, ResponseWriterOptions);
        using ManualResetEventSlim lastFinished = new(false);
        bool secondWaited = false;
        WriteCounts writes = new();
        writer.WriteStartArray();

        bool traced = rpc switch
        {
            "trace_replayBlockTransactions" => StreamParity(ParityTraceTypes.Trace | ParityTraceTypes.StateDiff, ParityTraceStreamMode.Replay, includeTxHash: true),
            "trace_block" => StreamParity(ParityTraceTypes.Trace | ParityTraceTypes.Rewards, ParityTraceStreamMode.Store, includeTxHash: false),
            "trace_filter" => StreamParity(ParityTraceTypes.Trace | ParityTraceTypes.Rewards, ParityTraceStreamMode.Store, includeTxHash: false,
                new TxTraceFilter(null, null, after: 1, count: FilteredCount, TraceFilterMode.Intersection)),
            _ => StreamGeth(new GethTraceOptions { Tracer = rpc == "structLogs" ? null! : rpc }),
        };

        writer.WriteEndArray();
        writer.Flush();
        Assert.That(traced, Is.True, "a block with a valid access list is streamed in parallel");
        return new StreamedBlock(ReadAll(pipe), secondWaited, writes.Serialized, writes.InTurn);

        bool StreamParity(ParityTraceTypes types, ParityTraceStreamMode mode, bool includeTxHash, TxTraceFilter? filter = null)
        {
            using StreamingParityLikeBlockTracer stream = new(types, mode, includeTxHash, writer, pipe.Writer, CancellationToken.None, filter, chain.SpecProvider);
            Func<IWorldState, IBlockTracer<ParityLikeTxTrace>>? rewards = (types & ParityTraceTypes.Rewards) == ParityTraceTypes.Rewards
                ? _ => new ParityLikeBlockTracer(types, chain.SpecProvider)
                : null;
            return parallel.TryStream(block, parent,
                LastFirst<ParityLikeTxTrace>((_, txHash) => new ParityLikeBlockTracer(txHash, types & ~ParityTraceTypes.Rewards, chain.SpecProvider)),
                rewards, Counted<ParityLikeTxTrace>(stream), CancellationToken.None);
        }

        bool StreamGeth(GethTraceOptions options)
        {
            GethLikeTraceStream stream = GethLikeTraceStream.Rent(writer, pipe.Writer, CancellationToken.None);
            return parallel.TryStream(block, parent,
                LastFirst<GethLikeTxTrace>((state, txHash) => GethStyleTracer.CreateOptionsTracer(block.Header, options with { TxHash = txHash }, state, chain.SpecProvider)),
                afterTransactions: null, Counted<GethLikeTxTrace>(stream), CancellationToken.None);
        }

        IParallelTraceStream<TTrace> Counted<TTrace>(IParallelTraceStream<TTrace> stream) =>
            new CountingStream<TTrace>(inTurn ? new InTurnStream<TTrace>(stream) : stream, writes);

        Func<IWorldState, Hash256, IBlockTracer<TTrace>> LastFirst<TTrace>(Func<IWorldState, Hash256, IBlockTracer<TTrace>> inner) => (state, txHash) =>
        {
            int index = Array.FindIndex(block.Transactions, tx => tx.Hash == txHash);
            if (index == 1) secondWaited = lastFinished.Wait(TimeSpan.FromSeconds(10));
            IBlockTracer<TTrace> tracer = inner(state, txHash);
            return index == block.Transactions.Length - 1 ? new CompletionTracer<TTrace>(tracer, lastFinished.Set) : tracer;
        };
    }

    private static string ReadAll(Pipe pipe)
    {
        pipe.Writer.Complete();
        Assert.That(pipe.Reader.TryRead(out ReadResult read), Is.True);
        string json = Encoding.UTF8.GetString(read.Buffer.ToArray());
        pipe.Reader.AdvanceTo(read.Buffer.End);
        pipe.Reader.Complete();
        return json;
    }

    /// <summary>Serializes every trace in block order, as the parallel tracer did before it serialized on the workers.</summary>
    private sealed class InTurnStream<TTrace>(IParallelTraceStream<TTrace> inner) : IParallelTraceStream<TTrace>
    {
        public JsonWriterOptions? SerializeAheadOptions => null;

        public void Serialize(IReadOnlyCollection<TTrace> traces, Utf8JsonWriter writer) => throw new NotSupportedException();

        public void WriteSerialized(in ReadOnlySequence<byte> elements) => throw new NotSupportedException();

        public void Write(IReadOnlyCollection<TTrace> traces) => inner.Write(traces);

        public void OnBlockStart(CancellationToken stop, bool serializedAhead) => inner.OnBlockStart(stop, serializedAhead);
    }

    /// <summary>Records how the block was started.</summary>
    private sealed class BlockStartRecordingStream<TTrace>(IParallelTraceStream<TTrace> inner) : IParallelTraceStream<TTrace>
    {
        public int Starts { get; private set; }

        public bool SerializedAhead { get; private set; }

        public CancellationToken Stop { get; private set; }

        public JsonWriterOptions? SerializeAheadOptions => inner.SerializeAheadOptions;

        public void Serialize(IReadOnlyCollection<TTrace> traces, Utf8JsonWriter writer) => inner.Serialize(traces, writer);

        public void WriteSerialized(in ReadOnlySequence<byte> elements) => inner.WriteSerialized(elements);

        public void Write(IReadOnlyCollection<TTrace> traces) => inner.Write(traces);

        public void OnBlockStart(CancellationToken stop, bool serializedAhead)
        {
            Starts++;
            SerializedAhead = serializedAhead;
            Stop = stop;
            inner.OnBlockStart(stop, serializedAhead);
        }
    }

    private sealed class WriteCounts
    {
        public int Serialized { get; set; }

        public int InTurn { get; set; }
    }

    /// <summary>Counts how the traces of a block reach the response: serialized on the workers, or in block order.</summary>
    private sealed class CountingStream<TTrace>(IParallelTraceStream<TTrace> inner, WriteCounts counts) : IParallelTraceStream<TTrace>
    {
        public JsonWriterOptions? SerializeAheadOptions => inner.SerializeAheadOptions;

        public void Serialize(IReadOnlyCollection<TTrace> traces, Utf8JsonWriter writer) => inner.Serialize(traces, writer);

        public void WriteSerialized(in ReadOnlySequence<byte> elements)
        {
            counts.Serialized++;
            inner.WriteSerialized(elements);
        }

        public void Write(IReadOnlyCollection<TTrace> traces)
        {
            counts.InTurn++;
            inner.Write(traces);
        }

        public void OnBlockStart(CancellationToken stop, bool serializedAhead) => inner.OnBlockStart(stop, serializedAhead);
    }

    /// <summary>Fails the given write of serialized traces, and counts any write after it.</summary>
    private sealed class FailingStream<TTrace>(IParallelTraceStream<TTrace> inner, int failingWrite, Action fail) : IParallelTraceStream<TTrace>
    {
        private int _writes;

        public int WritesAfterFailure { get; private set; }

        public JsonWriterOptions? SerializeAheadOptions => inner.SerializeAheadOptions;

        public void Serialize(IReadOnlyCollection<TTrace> traces, Utf8JsonWriter writer) => inner.Serialize(traces, writer);

        public void WriteSerialized(in ReadOnlySequence<byte> elements)
        {
            int write = ++_writes;
            if (write > failingWrite) WritesAfterFailure++;
            if (write == failingWrite) fail();
            inner.WriteSerialized(elements);
        }

        public void Write(IReadOnlyCollection<TTrace> traces) => throw new NotSupportedException();
    }

    [TestCase(1, TestName = "AccessListSeed_WhenTheDelegationTheTargetRunsWasReplacedLaterInTheBlock_ServesItsCodeFromTheList")]
    [TestCase(3, TestName = "AccessListSeed_WhenTheTargetRunsTheLastDelegation_MatchesTheReplay")]
    public async Task AccessListSeed_WhenAnAccountChangesCodeTwiceInOneBlock_TracesEachDelegationLikeTheReplay(int targetIndex)
    {
        // A block validated from its access list persists only the code each account ends the block with, so the
        // delegation to the first contract is dropped from the code database here, as that validation leaves it.
        using BasicTestBlockchain chain = await CreateAccessListSeedChain(builder => builder.WithGenesisPostProcessor((_, state) =>
        {
            state.CreateAccount(SecondContract, 0);
            state.InsertCode(SecondContract, SecondContractCode, Amsterdam.Instance);
        }));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddRedelegationBlock(chain));
        ValueHash256 firstDelegation = ValueKeccak.Compute([.. Eip7702Constants.DelegationHeader, .. SharedContract.Bytes]);
        chain.DbProvider.CodeDb.Remove(firstDelegation.Bytes);
        Assert.That(chain.DbProvider.CodeDb.KeyExists(firstDelegation.Bytes), Is.False, "precondition: only the last delegation of the block is in the code database");
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        Hash256 target = block.Transactions[targetIndex].Hash!;
        GethTraceOptions prestate = new() { TxHash = target, Tracer = "prestateTracer", TracerConfig = JsonDocument.Parse("{\"diffMode\":true}").RootElement };
        GethTraceOptions calls = new() { TxHash = target, Tracer = "callTracer" };
        ExecutionCounter replayed = new();
        ExecutionCounter seeded = new();

        string expected = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, prestate), seeds: null, replayed))
            + SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, calls), seeds: null, replayed));
        string actual = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, prestate), seeds, seeded))
            + SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, calls), seeds, seeded));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seeded.Calls, Is.EqualTo(2), "both traces are seeded, so only the target executes in each");
            Assert.That(actual, Is.EqualTo(expected), "the seeded account runs the delegation the list records, with its code read from the list");
        }
    }

    [Test]
    public async Task AccessListSeed_WhenTheListIsPruned_NeverAsksTheSourceUnderneathAndReplays()
    {
        RefusingSeedSource underneath = new();
        using BasicTestBlockchain chain = await CreatePrefixReplayChain(Amsterdam.Instance, underneath, builder => builder
            .AddDecorator<IPrefixStateSeedSource, BlockAccessListPrefixStateSeedSource>());
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddThreeTransferBlock(chain));
        chain.Container.Resolve<IBlockAccessListStore>().Delete((ulong)block.Number, block.Hash!);
        Hash256 target = block.Transactions[^1].Hash!;
        GethTraceOptions options = new() { TxHash = target, Tracer = "callTracer" };
        ExecutionCounter executions = new();

        TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, options), chain.Container.Resolve<IPrefixStateSeedSource>(), executions).DisposeItems();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(underneath.AskedFor, Is.EqualTo(-1), "a block carrying an access list is seeded from it or not at all");
            Assert.That(executions.Calls, Is.EqualTo(block.Transactions.Length), "without its list the prefix is replayed");
        }
    }

    [Test]
    public async Task AccessListSeed_WhenATransactionWritesASlotTheSystemCallWrote_ReplaysThePrefixWithTheSameTrace()
    {
        // The history contract here stores GAS at slot 0: the block's opening system call writes it at index 0, and the
        // first transaction calling it writes the same slot again. The system call runs again under every trace, so
        // its write sits in the world state above the overlay; the overlay is refused rather than shadowed by it.
        byte[] storeGasLeft = [(byte)Instruction.GAS, (byte)Instruction.PUSH0, (byte)Instruction.SSTORE];
        using BasicTestBlockchain chain = await CreateAccessListSeedChain(builder => builder.WithGenesisPostProcessor((_, state) =>
        {
            state.CreateAccount(Eip2935Constants.BlockHashHistoryAddress, 0, 1);
            state.InsertCode(Eip2935Constants.BlockHashHistoryAddress, storeGasLeft, Amsterdam.Instance);
        }));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await chain.AddBlock(
            Build.A.Transaction.WithTo(Eip2935Constants.BlockHashHistoryAddress).WithNonce(0).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Build.A.Transaction.WithTo(Eip2935Constants.BlockHashHistoryAddress).WithNonce(0).WithGasLimit(200_000).SignedAndResolved(TestItem.PrivateKeyC).TestObject));
        Assert.That(block.Transactions.Length, Is.EqualTo(2), "precondition: both calls are in the block");
        Hash256 target = block.Transactions[1].Hash!;
        GethTraceOptions options = new() { TxHash = target, Tracer = "prestateTracer", TracerConfig = JsonDocument.Parse("{\"diffMode\":true}").RootElement };
        ExecutionCounter replayed = new();
        ExecutionCounter seeded = new();

        string expected = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, options), seeds: null, replayed));
        string actual = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, options), chain.Container.Resolve<IPrefixStateSeedSource>(), seeded));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seeded.Calls, Is.EqualTo(2), "the overlay is refused and the prefix replayed");
            Assert.That(actual, Is.EqualTo(expected), "the target reads the slot the first transaction wrote, as in the replay");
        }
    }

    [Test]
    public async Task AccessListSeed_WhenTheStoredListIsCorrupt_ReplaysThePrefixWithTheSameTrace()
    {
        using BasicTestBlockchain chain = await CreateAccessListSeedChain();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await AddSharedStateBlock(chain));
        // The block's own list is written in the background and served while pending, so drain it before corrupting the stored one.
        chain.Container.Resolve<IDeferredBlockDataWriter>().Drain();
        chain.Container.Resolve<IBlockAccessListStore>().Insert((ulong)block.Number, block.Hash!, new byte[] { 0xf8, 0xff, 0x01 });
        Hash256 target = block.Transactions[^1].Hash!;
        GethTraceOptions options = new() { TxHash = target, Tracer = "prestateTracer", TracerConfig = JsonDocument.Parse("{\"diffMode\":true}").RootElement };
        ExecutionCounter replayed = new();
        ExecutionCounter seeded = new();

        string expected = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, options), seeds: null, replayed));
        string actual = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, target, GethTracer(chain, block, options), chain.Container.Resolve<IPrefixStateSeedSource>(), seeded));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seeded.Calls, Is.EqualTo(block.Transactions.Length), "a list that does not decode is treated as missing and the prefix replayed");
            Assert.That(actual, Is.EqualTo(expected), "the trace succeeds and equals the replay rather than failing on the corrupt list");
        }
    }

    [Test]
    public void ParallelBlockTracer_WhenTheSharedBudgetIsFullyHeld_StillRentsAnEnvironmentPerPermit()
    {
        using ParallelTraceBudget budget = new(3);
        ISpecProvider specProvider = new CustomSpecProvider(((ForkActivation)0, Prague.Instance), ((ForkActivation)10, Amsterdam.Instance));
        ParallelTraceBudgets budgets = new(specProvider, budget, changesetSeeds: true);
        using ParallelBlockTracer parallel = new(() => new StubEnvironment(), NullPrefixStateSeedSource.Instance, budgets, LimboLogs.Instance);
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        for (int i = 0; i < budget.Degree; i++) budget.Wait(CancellationToken.None);
        List<IDisposable> rented = [];

        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() =>
                {
                    for (int i = 0; i < budget.Degree; i++) rented.Add(parallel.RentEnvironment(parent));
                }, Throws.Nothing, "the pool holds one environment for every permit of the budget");
                Assert.That(budgets.Degree, Is.EqualTo(budget.Degree), "the pool is sized by the one budget both kinds of block draw on");
            }
        }
        finally
        {
            foreach (IDisposable scope in rented) scope.Dispose();
            for (int i = 0; i < budget.Degree; i++) budget.Release();
        }
    }

    [TestCase(true, 1UL, true, TestName = "ParallelTraceBudgets_WithChangesetSeeds_TraceABlockBeforeAccessListsOnTheSharedBudget")]
    [TestCase(true, 10UL, true, TestName = "ParallelTraceBudgets_WithChangesetSeeds_TraceAnAccessListBlockOnTheSharedBudget")]
    [TestCase(false, 1UL, false, TestName = "ParallelTraceBudgets_WithoutChangesetSeeds_TraceABlockBeforeAccessListsSequentially")]
    [TestCase(false, 10UL, true, TestName = "ParallelTraceBudgets_WithoutChangesetSeeds_TraceAnAccessListBlockOnTheSharedBudget")]
    public void ParallelTraceBudgets_ForEachKindOfBlock_DrawOnTheOneBudget(bool changesetSeeds, ulong number, bool expected)
    {
        using ParallelTraceBudget budget = new(2);
        ISpecProvider specProvider = new CustomSpecProvider(((ForkActivation)0, Prague.Instance), ((ForkActivation)10, Amsterdam.Instance));
        ParallelTraceBudgets budgets = new(specProvider, budget, changesetSeeds);

        bool parallel = budgets.TryGetParallel(Build.A.BlockHeader.WithNumber(number).TestObject, out ParallelTraceBudget? slots);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parallel, Is.EqualTo(expected));
            Assert.That(slots, expected ? Is.SameAs(budget) : Is.Null);
            Assert.That(budgets.AllowsParallelTracing, Is.True, "the chain carries access list blocks, so a parallel tracer is always useful");
        }
    }

    [Test]
    public void ParallelTraceBudgets_WithASingleWorker_TraceEveryBlockSequentially()
    {
        using ParallelTraceBudget budget = new(1);
        ISpecProvider specProvider = new CustomSpecProvider(((ForkActivation)0, Prague.Instance), ((ForkActivation)10, Amsterdam.Instance));
        ParallelTraceBudgets budgets = new(specProvider, budget, changesetSeeds: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(budgets.TryGetParallel(Build.A.BlockHeader.WithNumber(1).TestObject, out _), Is.False);
            Assert.That(budgets.TryGetParallel(Build.A.BlockHeader.WithNumber(10).TestObject, out _), Is.False);
            Assert.That(budgets.AllowsParallelTracing, Is.False);
        }
    }

    private static readonly Address SecondContract = new("0x00000000000000000000000000000000000c0de2");

    // slot0 = 1
    private static readonly byte[] SecondContractCode = [0x60, 0x01, 0x60, 0x00, 0x55, 0x00];

    /// <summary>An authority delegates to one contract, is called, re-delegates to another and is called again.</summary>
    private static async Task<Block> AddRedelegationBlock(BasicTestBlockchain chain)
    {
        ulong chainId = chain.SpecProvider.ChainId;
        EthereumEcdsa ecdsa = new(chainId);
        Transaction[] transactions =
        [
            Delegate(ecdsa, chainId, 0, SharedContract, 0),
            Build.A.Transaction.WithTo(Delegated).WithNonce(0).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Delegate(ecdsa, chainId, 1, SecondContract, 1),
            Build.A.Transaction.WithTo(Delegated).WithNonce(1).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
        ];

        Block block = await chain.AddBlock(transactions);
        Assert.That(block.Transactions.Length, Is.EqualTo(transactions.Length), "precondition: the block must hold every transaction of the scenario");
        return block;

        static Transaction Delegate(EthereumEcdsa ecdsa, ulong chainId, ulong senderNonce, Address codeSource, ulong authorityNonce) =>
            Build.A.Transaction.WithType(TxType.SetCode).WithChainId(chainId).WithTo(TestItem.AddressA).WithNonce(senderNonce).WithGasLimit(1_000_000)
                .WithMaxFeePerGas(1.GWei).WithMaxPriorityFeePerGas(1)
                .WithAuthorizationCode(ecdsa.Sign(TestItem.PrivateKeyD, chainId, codeSource, authorityNonce))
                .SignedAndResolved(ecdsa, TestItem.PrivateKeyC).TestObject;
    }

    /// <remarks>EIP-8253 bumps the listed nonces at block access index 0, so every trace of the fork block, replayed or
    /// seeded from its access list, starts from the bumped state.</remarks>
    [Test]
    public async Task AccessListSeed_OnTheEip8253ForkBlock_TracesStartFromTheBumpedNonce()
    {
        Address target = Eip8253TestData.MainnetAccounts[0];
        IReleaseSpec eip8253 = new OverridableReleaseSpec(Bogota.Instance) { IsEip8253Enabled = true, Eip8253Accounts = [target] };
        TestSpecProvider specProvider = new(Bogota.Instance) { NextForkSpec = eip8253, ForkOnBlockNumber = 2, AllowTestChainOverride = false };
        using BasicTestBlockchain chain = await CreateAccessListSeedChain(builder => builder
            .AddSingleton<ISpecProvider>(specProvider)
            .WithGenesisPostProcessor((_, state) => state.CreateAccount(target, 1.Ether)));
        await chain.AddBlock();
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Block block = Historical(await chain.AddBlock(
            Build.A.Transaction.WithTo(target).WithNonce(0).WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Build.A.Transaction.WithTo(target).WithNonce(0).WithValue(2).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyC).TestObject));
        Assert.That(block.Number, Is.EqualTo(specProvider.ForkOnBlockNumber), "precondition: the transactions landed in the fork block");
        IPrefixStateSeedSource seeds = chain.Container.Resolve<IPrefixStateSeedSource>();
        ParityTraceTypes types = ParityTraceTypes.Trace | ParityTraceTypes.StateDiff;

        for (int i = 0; i < block.Transactions.Length; i++)
        {
            Hash256 hash = block.Transactions[i].Hash!;
            GethTraceOptions prestate = new() { Tracer = "prestateTracer", TxHash = hash };
            GethTraceOptions diff = prestate with { TracerConfig = JsonDocument.Parse("{\"diffMode\":true}").RootElement };
            string replayedPrestate = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, hash, GethTracer(chain, block, prestate), seeds: null, new ExecutionCounter()));
            string seededPrestate = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, hash, GethTracer(chain, block, prestate), seeds, new ExecutionCounter()));
            string replayedDiff = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, hash, GethTracer(chain, block, diff), seeds: null, new ExecutionCounter()));
            string seededDiff = SerializeGeth(chain, TraceOneThroughTraceEnvironment(chain, parent, block, hash, GethTracer(chain, block, diff), seeds, new ExecutionCounter()));
            string replayedParity = chain.JsonSerializer.Serialize(new ParityTxTraceFromReplay(
                TraceOneThroughTraceEnvironment(chain, parent, block, hash, _ => new ParityLikeBlockTracer(hash, types), seeds: null, new ExecutionCounter()), true));
            string seededParity = chain.JsonSerializer.Serialize(new ParityTxTraceFromReplay(
                TraceOneThroughTraceEnvironment(chain, parent, block, hash, _ => new ParityLikeBlockTracer(hash, types), seeds, new ExecutionCounter()), true));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(PrestateNonce(replayedPrestate, target), Is.EqualTo(1), $"transaction {i} starts after the bump");
                Assert.That(seededPrestate, Is.EqualTo(replayedPrestate), $"seeded prestate of transaction {i}");
                Assert.That(seededDiff, Is.EqualTo(replayedDiff), $"seeded prestate diff of transaction {i}");
                Assert.That(seededParity, Is.EqualTo(replayedParity), $"seeded trace and state diff of transaction {i}");
            }
        }

        static ulong? PrestateNonce(string json, Address address)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            foreach (JsonProperty account in document.RootElement[0].GetProperty("result").EnumerateObject())
            {
                if (new Address(account.Name) == address)
                    return account.Value.TryGetProperty("nonce", out JsonElement nonce) ? nonce.GetUInt64() : 0;
            }

            return null;
        }
    }

    private static Task<BasicTestBlockchain> CreateAccessListSeedChain(Action<ContainerBuilder>? configure = null) =>
        CreatePrefixReplayChain(Amsterdam.Instance, configure: builder =>
        {
            builder
                .AddSingleton<IPrefixStateSeedSource>(NullPrefixStateSeedSource.Instance)
                .AddDecorator<IPrefixStateSeedSource, BlockAccessListPrefixStateSeedSource>()
                .WithGenesisPostProcessor((_, state) =>
                {
                    state.CreateAccount(SharedContract, 0);
                    state.InsertCode(SharedContract, SharedContractCode, Amsterdam.Instance);
                    state.Set(new StorageCell(SharedContract, UInt256.One), 5);
                });
            configure?.Invoke(builder);
        });

    /// <summary>One block whose transactions write shared state: a contract counts, clears a slot for a refund and
    /// uses transient storage; a creation self-destructs into a fresh account; an EIP-7702 delegation to the contract
    /// is followed by a call into the delegated account; an EIP-7002 withdrawal request is queued for the system call
    /// after the transactions to dequeue; a transfer reaches the account the self-destruct created.</summary>
    private static async Task<Block> AddSharedStateBlock(BasicTestBlockchain chain)
    {
        ulong chainId = chain.SpecProvider.ChainId;
        EthereumEcdsa ecdsa = new(chainId);
        byte[] selfDestructingInit = [0x73, .. Beneficiary.Bytes, 0xff];
        Transaction[] transactions =
        [
            Call(TestItem.PrivateKeyB, 0, SharedContract, 0),
            Call(TestItem.PrivateKeyC, 0, SharedContract, 3),
            Build.A.Transaction.WithCode(selfDestructingInit).WithValue(1).WithNonce(1).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Build.A.Transaction.WithType(TxType.SetCode).WithChainId(chainId).WithTo(Delegated).WithNonce(1).WithGasLimit(1_000_000)
                .WithMaxFeePerGas(1.GWei).WithMaxPriorityFeePerGas(1)
                .WithAuthorizationCode(ecdsa.Sign(TestItem.PrivateKeyD, chainId, SharedContract, 0))
                .SignedAndResolved(ecdsa, TestItem.PrivateKeyC).TestObject,
            Call(TestItem.PrivateKeyB, 2, Delegated, 2),
            Call(TestItem.PrivateKeyC, 2, SharedContract, 0),
            Build.A.Transaction.WithTo(Eip7002Constants.WithdrawalRequestPredeployAddress).WithData(new byte[56]).WithValue(1_000_000)
                .WithNonce(3).WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyC).TestObject,
            Call(TestItem.PrivateKeyB, 3, Beneficiary, 1),
        ];

        Block block = await chain.AddBlock(transactions);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions.Length, Is.EqualTo(transactions.Length), "precondition: the block must hold every transaction of the scenario");
            Assert.That(block.Header.BlockAccessListHash, Is.Not.Null, "precondition: an Amsterdam block commits to its access list");
        }
        return block;

        static Transaction Call(PrivateKey sender, ulong nonce, Address to, int value) =>
            Build.A.Transaction.WithTo(to).WithNonce(nonce).WithValue((UInt256)value).WithGasLimit(1_000_000).SignedAndResolved(sender).TestObject;
    }

    /// <summary>The block as a trace of history finds it: header and body, with the access list left in its store.</summary>
    private static Block Historical(Block block) => new(block.Header, block.Body);

    private static Func<IWorldState, IBlockTracer<GethLikeTxTrace>> GethTracer(BasicTestBlockchain chain, Block block, GethTraceOptions options) =>
        state => GethStyleTracer.CreateOptionsTracer(block.Header, options, state, chain.SpecProvider);

    private static string SerializeGeth(BasicTestBlockchain chain, IReadOnlyCollection<GethLikeTxTrace> traces)
    {
        using GethLikeTxTraceCollection collection = new(traces);
        return chain.JsonSerializer.Serialize(collection);
    }

    /// <summary>Traces one transaction the way the RPC does, in its own read-only environment, counting every
    /// transaction the processor executes, whether block processing reached it through the access list manager or not.</summary>
    private static IReadOnlyCollection<TTrace> TraceOneThroughTraceEnvironment<TTrace>(BasicTestBlockchain chain, BlockHeader parent, Block block, Hash256 target,
        Func<IWorldState, IBlockTracer<TTrace>> tracerFor, IPrefixStateSeedSource? seeds, ExecutionCounter executions)
    {
        IBlockValidationModule[] validation = chain.Container.Resolve<IBlockValidationModule[]>();
        IOverridableEnv env = chain.Container.Resolve<ITraceEnvFactory>().CreateForTracing();
        using ILifetimeScope scope = chain.Container.BeginLifetimeScope(builder => builder
            .AddModule(validation)
            .AddModule(new TransactionTraceModule(validation))
            .AddModule(env)
            .AddDecorator<TransactionProcessorAdapterFactory>((_, inner) => processor => new CountingTransactionAdapter(inner(processor), executions)));
        BlockchainProcessorFacade processor = scope.Resolve<BlockchainProcessorFacade>();
        using IDisposable pinned = env.BuildAndOverride(parent);
        IBlockTracer<TTrace> tracer = tracerFor(scope.Resolve<IWorldState>());
        processor.Process(block, TraceProcessingOptions.ReadOnlyReplay, TransactionTraceBoundary.Wrap(tracer, target, seeds), CancellationToken.None);
        return tracer.BuildResult();
    }

    private sealed class StubEnvironment : IOverridableEnv<ParallelBlockTracer.Components>
    {
        public bool TryBuildAndOverride(BlockHeader? header, Dictionary<Address, AccountOverride>? stateOverride, IReleaseSpec? specOverride, BlockOverride? blockOverride,
            [NotNullWhen(true)] out Scope<ParallelBlockTracer.Components>? scope)
        {
            scope = new Scope<ParallelBlockTracer.Components>(new ParallelBlockTracer.Components(null!, null!, null!), new NoLease());
            return true;
        }

        public bool TryBuildAndOverrideAtTarget(BlockHeader targetBlock, Dictionary<Address, AccountOverride>? stateOverride, IReleaseSpec? specOverride,
            [NotNullWhen(true)] out Scope<ParallelBlockTracer.Components>? scope) =>
            TryBuildAndOverride(targetBlock, stateOverride, specOverride, null, out scope);
    }

    private sealed class NoLease : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
