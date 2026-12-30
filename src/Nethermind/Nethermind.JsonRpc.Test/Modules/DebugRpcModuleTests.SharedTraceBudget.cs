// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.Tracing.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.State.Flat.History.Changesets;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using FlatHistoryColumns = Nethermind.State.Flat.FlatHistoryColumns;

namespace Nethermind.JsonRpc.Test.Modules;

public partial class DebugRpcModuleTests
{
    private static IEnumerable<TestCaseData> BufferedDeadlineRoutes()
    {
        foreach (bool indexed in new[] { false, true })
            foreach (bool filtered in new[] { false, true })
                foreach (string expiry in new[] { "reset", "before", "after" })
                    yield return new(indexed, filtered, expiry);
        yield return new(true, false, "external");
    }

    [TestCaseSource(nameof(BufferedDeadlineRoutes))]
    public Task Buffered_deadline_runs_through_seeded_parallel_and_filtered_execution(bool indexed, bool filtered, string expiry) =>
        AssertBufferedDeadlineRoute(indexed, filtered, expiry, byHash: false);

    [TestCaseSource(nameof(BufferedDeadlineRoutes))]
    public Task Buffered_deadline_runs_through_seeded_parallel_and_filtered_execution_by_hash(bool indexed, bool filtered, string expiry) =>
        AssertBufferedDeadlineRoute(indexed, filtered, expiry, byHash: true);

    [Test]
    public Task Specified_block_native_deadlines_cover_seeded_parallel_and_filtered_execution(
        [Values] bool byHash, [Values("noopTracer", "keccak256PreimageTracer", "stateGasTracer")] string tracer,
        [Values] bool filtered, [Values("reset", "before", "after")] string expiry) =>
        AssertBufferedDeadlineRoute(indexed: true, filtered: filtered, expiry: expiry, byHash: byHash, tracer: tracer);

    [Test]
    public Task Buffered_deadline_raw_block_resets_per_transaction_and_stops_on_expiry(
        [Values] bool filtered, [Values("reset", "before", "after")] string expiry) =>
        AssertBufferedDeadlineRoute(indexed: false, filtered, expiry, byHash: false, raw: true);

    [Test]
    public Task Indexed_streaming_worker_enforces_noop_deadline([Values] bool byHash) =>
        AssertBufferedDeadlineRoute(indexed: true, filtered: false, expiry: "before", byHash, streamed: true);

    private static async Task AssertBufferedDeadlineRoute(bool indexed, bool filtered, string expiry, bool byHash, bool raw = false, string tracer = "callTracer", bool streamed = false)
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ChangesetPrefixStateSeedSource seeds = new(index);
        DeadlineExecution clock = new();
        ParallelDeadlineProbe probe = new();
        using ParallelTraceBudget budget = new(2);
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = false })
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds)
                .AddSingleton(budget)
                .AddSingleton<ParallelTraceBudgets, ISpecProvider>(specProvider => new ParallelTraceBudgets(specProvider, budget, changesetSeeds: true))
                .AddDecorator<IParallelBlockTracer>((_, inner) => new DeadlineParallelTracer(inner, probe))
                .AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        if (indexed) IndexThroughTheCapture(chain, index, block, parent);
        clock.Enabled = true;
        clock.Target = nonce + (streamed ? 0UL : filtered ? 2UL : 1UL);
        clock.Prefix = filtered;
        clock.Expiry = expiry;
        clock.Cancel = () => probe.Cancel!();
        GethTraceOptions options = new()
        {
            Tracer = tracer,
            Timeout = TimeSpan.FromSeconds(1),
            DeadlineClock = clock,
            TxHash = filtered ? block.Transactions[2].Hash : null
        };
        ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> Trace() => raw
            ? chain.DebugRpcModule.debug_traceBlock(Nethermind.Serialization.Rlp.Rlp.Encode(block), options)
            : byHash ? chain.DebugRpcModule.debug_traceBlockByHash(block.Hash!, options)
            : chain.DebugRpcModule.debug_traceBlockByNumber(new BlockParameter(block.Number), options);
        // Keep parallel routing enabled but serialize execution so fake-clock advancement is deterministic.
        budget.Wait(CancellationToken.None);
        ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> result;
        try
        {
            if (streamed)
            {
                string method = byHash ? "debug_traceBlockByHash" : "debug_traceBlockByNumber";
                object selector = byHash ? block.Hash! : block.Number;
                string responseJson = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), method, selector,
                    new { tracer = "noopTracer", timeout = "1s", streamMode = true });
                JToken json = JToken.Parse(responseJson);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(probe.StreamAttempts, Is.EqualTo(1));
                    Assert.That(probe.StreamWorkerCalls, Is.GreaterThan(0), "sequential fallback cannot witness a worker deadline");
                    Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), responseJson);
                    Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), responseJson);
                    Assert.That(json["result"], Is.Null, responseJson);
                    Assert.That(clock.Timers, Is.Not.Empty);
                    Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
                }
                return;
            }
            if (expiry == "external")
            {
                Assert.Catch<OperationCanceledException>(() => Trace());
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(probe.Attempts, Is.EqualTo(1));
                    Assert.That(clock.Calls, Is.InRange(2, 3), "indexed workers may acquire the execution permit out of transaction order");
                    Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
                }
                return;
            }
            result = Trace();
        }
        finally { budget.Release(); }
        using ResultWrapper<IReadOnlyCollection<GethLikeTxTrace>> response = result;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.Attempts, Is.EqualTo(raw || filtered ? 0 : 1), "only retained full-block RPCs take the production parallel route");
            Assert.That(probe.Completed, Is.EqualTo(indexed && !filtered && expiry == "reset" ? 1 : 0), "a successful seeded trace must not silently fall back");
            if (expiry == "reset")
            {
                Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
                Assert.That(response.Data.Count, Is.EqualTo(filtered ? 1 : 3));
                Assert.That(clock.Calls, Is.EqualTo(indexed && filtered ? 1 : 3), "indexed filtering executes only its target; fallback replays the prefix outside the budget");
            }
            else
            {
                Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.InvalidInput));
                Assert.That(response.Result.Error, Is.EqualTo("execution timeout"));
                Assert.That(response.Data, Is.Null, "an expired buffered trace must not expose partial results");
                Assert.That(clock.Calls, indexed && !filtered ? Is.InRange(2, 3) : Is.EqualTo(filtered ? indexed ? 1 : 3 : 2),
                    "indexed workers may acquire the execution permit out of transaction order");
            }
            if (raw)
                Assert.That(clock.Timers, Has.Count.EqualTo(filtered ? 1 : expiry == "reset" ? 3 : 2),
                    "each traced transaction owns a fresh budget; expiry prevents later transactions from starting");
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    [Test]
    [NonParallelizable]
    public Task Named_block_registered_native_errors_include_null_results(
        [Values("debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values] bool streamMode, [Values] bool indexed) => AssertNativeErrorResult(method, streamMode, indexed);

    [Test]
    [NonParallelizable]
    public Task Raw_block_registered_native_errors_omit_results(
        [Values("debug_traceBlock", "debug_traceBadBlock")] string method, [Values] bool streamMode) =>
        AssertNativeErrorResult(method, streamMode, indexed: false);

    private static async Task AssertNativeErrorResult(string method, bool streamMode, bool indexed)
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ChangesetPrefixStateSeedSource seeds = new(index);
        ParallelDeadlineProbe probe = new();
        using ParallelTraceBudget budget = new(2);
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds)
                .AddSingleton(budget)
                .AddSingleton<ParallelTraceBudgets, ISpecProvider>(specProvider => new ParallelTraceBudgets(specProvider, budget, changesetSeeds: true))
                .AddDecorator<IParallelBlockTracer>((_, inner) => new DeadlineParallelTracer(inner, probe)));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        Assert.That(block.Transactions, Has.Length.EqualTo(3));
        if (indexed) IndexThroughTheCapture(chain, index, block, parent);
        if (method == "debug_traceBadBlock") chain.Container.Resolve<IBadBlockStore>().Insert(block);
        object selector = method switch
        {
            "debug_traceBlockByNumber" => block.Number,
            "debug_traceBlock" => Rlp.Encode(block).ToHexString(true),
            _ => block.Hash!
        };
        bool named = method is "debug_traceBlockByNumber" or "debug_traceBlockByHash";
        string name = $"native-error-result-{Guid.NewGuid():N}";
        System.Reflection.FieldInfo? registrationsField = typeof(GethLikeNativeTracerFactory)
            .GetField("_tracers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.That(registrationsField, Is.Not.Null, "the native tracer registry is required to remove the test registration");
        System.Collections.IDictionary registrations = (System.Collections.IDictionary)registrationsField!.GetValue(null)!;
        GethLikeNativeTracerFactory.RegisterTracer(name, static (options, _, transaction, _) => new ErrorResultNativeTracer(options, transaction.Hash!));
        try
        {
            string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, selector, new { tracer = name, streamMode });
            JObject json = JObject.Parse(response);
            Assert.That(json["result"], Is.TypeOf<JArray>(), response);
            JArray entries = (JArray)json["result"]!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That(entries, Has.Count.EqualTo(block.Transactions.Length), response);
                Assert.That(probe.Attempts, Is.EqualTo(named && !streamMode ? 1 : 0));
                Assert.That(probe.Completed, Is.EqualTo(named && !streamMode && indexed ? 1 : 0));
                Assert.That(probe.StreamAttempts, Is.EqualTo(named && streamMode ? 1 : 0));
                Assert.That(probe.StreamCompleted, Is.EqualTo(named && streamMode && indexed ? 1 : 0), "indexed streaming must not silently replay");
            }
            for (int i = 0; i < entries.Count; i++)
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((string?)entries[i]["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()), response);
                    Assert.That((string?)entries[i]["error"], Is.EqualTo("native plugin trace failure"), response);
                    if (named) Assert.That(entries[i]["result"]?.Type, Is.EqualTo(JTokenType.Null), response);
                    else Assert.That(((JObject)entries[i]).Property("result"), Is.Null, response);
                }
        }
        finally
        {
            registrations.Remove(name);
        }
        Assert.That(GethLikeNativeTracerFactory.IsNativeTracer(name), Is.False);
    }

    private sealed class ErrorResultNativeTracer(GethTraceOptions options, Hash256 hash) : GethLikeNativeTxTracer(options)
    {
        public override GethLikeTxTrace BuildResult() => new() { TxHash = hash, TraceError = "native plugin trace failure" };
    }

    private sealed class ParallelDeadlineProbe
    {
        internal int Attempts;
        internal int Completed;
        internal int StreamAttempts;
        internal int StreamCompleted;
        internal int StreamWorkerCalls;
        internal Action? Cancel;
    }

    private sealed class DeadlineParallelTracer(IParallelBlockTracer inner, ParallelDeadlineProbe probe) : IParallelBlockTracer
    {
        public bool TryTrace<TTrace>(Block block, BlockHeader parent, Func<IWorldState, Hash256, IBlockTracer<TTrace>> forTransaction,
            Func<IWorldState, IBlockTracer<TTrace>>? afterTransactions, CancellationToken token, [NotNullWhen(true)] out IReadOnlyList<TTrace>? traces)
        {
            probe.Attempts++;
            using CancellationTokenSource external = CancellationTokenSource.CreateLinkedTokenSource(token);
            probe.Cancel = external.Cancel;
            bool completed = inner.TryTrace(block, parent, forTransaction, afterTransactions, external.Token, out traces);
            if (completed) probe.Completed++;
            return completed;
        }
        public bool TryStream<TTrace>(Block block, BlockHeader parent, Func<IWorldState, Hash256, IBlockTracer<TTrace>> forTransaction,
            Func<IWorldState, IBlockTracer<TTrace>>? afterTransactions, IParallelTraceStream<TTrace> stream, CancellationToken token)
        {
            probe.StreamAttempts++;
            bool completed = inner.TryStream(block, parent, (state, hash) =>
            {
                Interlocked.Increment(ref probe.StreamWorkerCalls);
                return forTransaction(state, hash);
            }, afterTransactions, stream, token);
            if (completed) probe.StreamCompleted++;
            return completed;
        }
    }

    private sealed class DeadlineAdapter(ITransactionProcessorAdapter inner, DeadlineExecution clock) : ITransactionProcessorAdapter
    {
        public TransactionResult Execute(Transaction transaction, ITxTracer tracer)
        {
            if (!clock.Enabled) return inner.Execute(transaction, tracer);
            clock.Calls++;
            ulong position = clock.UseExecutionIndex ? (ulong)(clock.Calls - 1) : transaction.Nonce;
            if (clock.Expiry != "after") clock.Advance(position);
            if (clock.UseExecutionIndex && clock.Calls == 1) clock.PrefixCancelled = tracer.IsCancelled;
            if (position == clock.Target) clock.TargetCancelled = tracer.IsCancelled;
            TransactionResult result = inner.Execute(transaction, tracer);
            if (clock.Expiry == "after") clock.Advance(position);
            return result;
        }
        public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(context);
        public void PrepareForInclusionCheck(Transaction transaction, ulong stateGasAvailable) => inner.PrepareForInclusionCheck(transaction, stateGasAvailable);
    }

    private static Transaction[] CreateDeadlineTransactions(ulong nonce)
    {
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i)
                .WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        return transactions;
    }

    private sealed class DeadlineExecution : TimeProvider
    {
        private long _timestamp;
        internal bool Enabled;
        internal bool FailTimerChange;
        internal bool DeliverOnlyAtTarget;
        internal bool Prefix;
        internal ulong Target;
        internal string Expiry = "reset";
        internal Action? Cancel;
        internal int Calls;
        internal bool? TargetCancelled;
        internal bool? PrefixCancelled;
        internal bool UseExecutionIndex;
        internal List<ExecutionTimer> Timers { get; } = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ExecutionTimer timer = new(callback, state, FailTimerChange);
            Timers.Add(timer);
            return timer;
        }
        internal void Advance(ulong nonce)
        {
            if (Expiry == "external" && nonce == Target) Cancel!();
            _timestamp += TimeSpan.FromMilliseconds(Prefix && nonce < Target ? 10_000 : Expiry is "before" or "after" && nonce == Target ? 1_200 : 600).Ticks;
            if (!DeliverOnlyAtTarget || nonce == Target)
                foreach (ExecutionTimer timer in Timers) timer.Fire();
        }
    }

    private sealed class ExecutionTimer(TimerCallback callback, object? state, bool failChange = false) : ITimer
    {
        internal bool Disposed { get; private set; }
        internal TimeSpan? InitialDueTime { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (failChange) throw new InvalidOperationException("timer change failure");
            InitialDueTime ??= dueTime;
            return !Disposed;
        }
        internal void Fire() { if (!Disposed) callback(state); }
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    [Test]
    public async Task Debug_traceCall_log_indices_include_prefix_transactions([Values] bool revertFirst, [Values] bool limitTraceData)
    {
        string[] responses = await TraceLogsBeforeAndAfterIndexing(revertFirst, (chain, block) =>
            RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
                new { from = TestItem.AddressB.ToString(), input = block.Transactions[2].Data.ToArray().ToHexString(true), gas = "0x186a0" },
                block.Hash!, new { tracer = "callTracer", tracerConfig = new { withLog = true }, txIndex = "0x2" }),
            limitTraceData ? new JsonRpcConfig { EnableTracingStreamMode = false, MaxBufferedTraceLogSize = 800 } : null);

        AssertLastTransactionLogIndex(responses, revertFirst);
    }


    [Test]
    public async Task Debug_traceTransaction_log_indices_include_preceding_transactions([Values] bool revertFirst, [Values(true, "true")] object withLog)
    {
        string[] responses = await TraceLogsBeforeAndAfterIndexing(revertFirst, (chain, block) =>
            RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceTransaction", block.Transactions[2].Hash!,
                new { tracer = "callTracer", tracerConfig = new { withLog } }));

        AssertLastTransactionLogIndex(responses, revertFirst);
    }

    [Test]
    public async Task Debug_traceBlock_log_indices_span_transactions(
        [Values("debug_traceBlockByHash", "debug_traceBlockByNumber", "debug_traceBlock")] string method,
        [Values] bool revertFirst, [Values(true, "true")] object withLog)
    {
        string[] responses = await TraceLogsBeforeAndAfterIndexing(revertFirst, (chain, block) =>
        {
            object blockParameter = method switch
            {
                "debug_traceBlockByHash" => block.Hash!,
                "debug_traceBlockByNumber" => "latest",
                "debug_traceBlock" => Nethermind.Serialization.Rlp.Rlp.Encode(block).ToHexString(true),
                _ => throw new AssertionException($"Unexpected block tracing method: {method}")
            };
            return RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, blockParameter,
                new { tracer = "callTracer", tracerConfig = new { withLog } });
        });

        foreach (string response in responses)
        {
            JToken json = JToken.Parse(response);
            Assert.That(json["error"], Is.Null, response);
            JArray traces = (JArray)json["result"]!;
            Assert.That(traces, Has.Count.EqualTo(3));
            using (Assert.EnterMultipleScope())
            {
                if (revertFirst)
                    Assert.That(traces[0]["result"]?["logs"], Is.Null, response);
                for (int i = revertFirst ? 1 : 0; i < traces.Count; i++)
                    Assert.That((string?)traces[i]["result"]?["logs"]?[0]?["index"], Is.EqualTo($"0x{i - (revertFirst ? 1 : 0):x}"), response);
            }
        }
    }

    [Test]
    public async Task ByNumber_filtered_javascript_skip_preserves_mux_prefix_log_indices_and_alignment(
        [Values] bool revertFirst, [Values("blockOverrides", "stateOverrides")] string replay)
    {
        DeadlineExecution clock = new();
        Hash256? selectedHash = null;
        const string script = "{fault:function(){},result:function(ctx){return {txIndex:ctx.txIndex};}}";
        string[] responses = await TraceLogsBeforeAndAfterIndexing(revertFirst, (chain, block) =>
        {
            selectedHash = block.Transactions[2].Hash!;
            Dictionary<string, object> options = new()
            {
                ["tracer"] = "muxTracer",
                ["tracerConfig"] = new Dictionary<string, object> { [script] = new { }, ["callTracer"] = new { withLog = true } },
                ["txHash"] = selectedHash,
                ["timeout"] = "0s",
                ["streamMode"] = false,
                [replay] = new { }
            };
            return RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock),
                "debug_traceBlockByNumber", block.Number, options);
        });
        foreach (string response in responses)
        {
            JToken json = JToken.Parse(response);
            Assert.That(json["result"], Is.TypeOf<JArray>(), response);
            JArray entries = (JArray)json["result"]!;
            Assert.That(entries, Has.Count.EqualTo(1), response);
            Assert.That(entries[0]["result"], Is.TypeOf<JObject>(), response);
            JObject children = (JObject)entries[0]["result"]!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((string?)entries[0]["txHash"], Is.EqualTo(selectedHash!.ToString()), response);
                Assert.That(children, Has.Count.EqualTo(2), response);
                Assert.That((int?)children[script]?["txIndex"], Is.EqualTo(2), response);
                Assert.That((string?)children["callTracer"]?["logs"]?[0]?["index"], Is.EqualTo(revertFirst ? "0x1" : "0x2"), response);
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Timers, Has.Count.EqualTo(2), "each replay has exactly one selected transaction owner");
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
        }
    }

    private static void AssertLastTransactionLogIndex(string[] responses, bool revertFirst)
    {
        foreach (string response in responses)
        {
            JToken json = JToken.Parse(response);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((string?)json["result"]?["logs"]?[0]?["index"], Is.EqualTo(revertFirst ? "0x1" : "0x2"), response);
            }
        }
    }

    private static async Task<string[]> TraceLogsBeforeAndAfterIndexing(
        bool revertFirst, Func<TestRpcBlockchain, Block, Task<string>> trace, JsonRpcConfig? config = null)
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ChangesetPrefixStateSeedSource seeds = new(index);
        TestRpcBlockchain.Builder<TestRpcBlockchain> builder = TestRpcBlockchain.ForTest(SealEngineType.NethDev);
        if (config is not null) builder.WithConfig(config);
        using TestRpcBlockchain chain = await builder
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
        {
            byte[] code = revertFirst && i == 0
                ? Prepare.EvmCode.Log(0, 0).Revert(0, 0).Done
                : Prepare.EvmCode.Log(0, 0).STOP().Done;
            transactions[i] = Build.A.Transaction.WithCode(code).WithNonce(nonce + (ulong)i)
                .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        }
        Block block = await chain.AddBlock(transactions);
        Assert.That(block.Transactions.Length, Is.EqualTo(3));
        string replayed = await trace(chain, block);
        IndexThroughTheCapture(chain, index, block, parent);
        string indexed = await trace(chain, block);
        return [replayed, indexed];
    }

    [Test]
    public async Task Debug_traceCall_and_traceCallMany_reject_malformed_timeout_before_execution(
        [Values("debug_traceCall", "debug_traceCallMany")] string method)
    {
        ExecutionCount counter = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new BudgetCountingAdapter(inner, counter)));
        counter.Enabled = true;
        object transaction = new { from = TestItem.AddressB, to = TestItem.AddressC, gas = "0x186a0" };
        object input = method == "debug_traceCall" ? transaction : new[] { new { transactions = new[] { transaction } } };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, input, "latest",
            new { timeout = "bad", streamMode = true });
        using (Assert.EnterMultipleScope())
        {
            string expected = method == "debug_traceCall"
                ? """{"jsonrpc":"2.0","error":{"code":-32000,"message":"time: invalid duration \"bad\""},"id":67}"""
                : """{"jsonrpc":"2.0","error":{"code":-32602,"message":"invalid argument 2"},"id":67}""";
            Assert.That(response, Is.EqualTo(expected));
            Assert.That(counter.Calls, Is.Zero);
        }
    }

    [Test]
    public async Task Debug_traceTransaction_deadline_applies_only_to_the_target(
        [Values("buffered-opcode", "streamed-opcode", NativeCallTracer.CallTracer, "noopTracer")] string mode, [Values] bool explicitTimeout)
    {
        bool streamMode = mode == "streamed-opcode";
        string tracer = mode is "buffered-opcode" or "streamed-opcode" ? "" : mode;
        DeadlineExecution clock = new() { Expiry = "before", Prefix = true };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new DeadlineAdapter(inner, clock)));
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Block block = await chain.AddBlock(CreateDeadlineTransactions(nonce));
        clock.Target = nonce + 2;
        clock.Enabled = true;
        string response = await RpcTest.TestSerializedRequest(WithDeadlineClock(chain.DebugRpcModule, clock), "debug_traceTransaction",
            block.Transactions[2].Hash!, new { tracer, streamMode, timeout = explicitTimeout ? "1s" : null });
        JToken json = JToken.Parse(response);
        bool noop = tracer == "noopTracer";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clock.Calls, Is.EqualTo(3), "a slow replay prefix must not time out the target");
            Assert.That(clock.Timers.Select(timer => timer.InitialDueTime), Is.EqualTo(noop
                ? Array.Empty<TimeSpan?>() : new TimeSpan?[] { TimeSpan.FromSeconds(explicitTimeout ? 1 : 5) }));
            Assert.That(clock.Timers.TrueForAll(timer => timer.Disposed), Is.True);
            if (explicitTimeout && !noop)
            {
                Assert.That(json["result"], Is.Null, response);
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo("execution timeout"), response);
            }
            else
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That(json["result"], Is.Not.Null, response);
            }
        }
    }

    [Test]
    public async Task Debug_traceTransaction_applies_seed_before_timeout_validation_and_disarms([Values] bool invalidTimeout)
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ObservedPrefixSeeds seeds = new(new ChangesetPrefixStateSeedSource(index));
        ExecutionCount counter = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds)
                .AddDecorator<ITransactionProcessorAdapter>((_, inner) => new BudgetCountingAdapter(inner, counter)));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i)
                .WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transactions);
        IndexThroughTheCapture(chain, index, block, parent);
        counter.Enabled = true;
        counter.OnExecute = transaction => Assert.That(transaction.Hash, Is.EqualTo(transactions[1].Hash), "only the seeded target may execute");
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceTransaction", transactions[1].Hash!,
            new { timeout = invalidTimeout ? "bad" : "5s", streamMode = true });
        JToken parsed = JToken.Parse(response);
        Assert.That(seeds.Slot, Is.Not.Null, "the real indexed source must have been called");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(seeds.Accepted, Is.EqualTo(1), "real changeset lease armed before timeout resolution");
            Assert.That(seeds.Index, Is.EqualTo(1));
            Assert.That(seeds.BlockHash, Is.EqualTo(block.Hash));
            Assert.That(seeds.Slot!.Current, Is.Null, "failure and success must both disarm and release the overlay lease");
            Assert.That(counter.Calls, Is.EqualTo(invalidTimeout ? 0 : 1), "refused application would replay the prefix instead");
            if (invalidTimeout)
            {
                Assert.That(parsed["result"], Is.Null);
                Assert.That(parsed["error"]?["code"]?.Value<int>(), Is.EqualTo(-32000));
                Assert.That(parsed["error"]?["message"]?.Value<string>(), Does.Contain("time: invalid duration \"bad\""));
            }
            else
            {
                Assert.That(parsed["error"], Is.Null);
                Assert.That(parsed["result"]?["failed"]?.Value<bool>(), Is.False);
                Assert.That(parsed["result"]?["gas"]?.Value<int>(), Is.EqualTo(21_000));
            }
        }
    }

    [Test]
    public async Task Indexed_call_and_storage_range_use_canonical_prefix([Values] bool useBal, [Values] bool replaceStorage)
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ExecutionCount counter = new();
        using TestRpcBlockchain chain = await BuildSeededStorageRangeChain(useBal, index, builder =>
        {
            builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new BudgetCountingAdapter(inner, counter));
            if (useBal) builder.AddDecorator<TransactionProcessorAdapterFactory>((_, inner) => processor => new BudgetCountingAdapter(inner(processor), counter));
        });
        (Address contract, Block block) = await AddStorageRangeBlocks(chain, callCount: 6);
        if (!useBal) IndexThroughTheCapture(chain, index, block, chain.BlockTree.FindParentHeader(block.Header, BlockTreeLookupOptions.None)!);

        counter.Enabled = true;
        string slot = new string('0', 63) + "6";
        string value = "0x" + new string('0', 63) + "7";
        byte[] probe = Prepare.EvmCode.Log(0, 0).PushData(6).Op(Instruction.SLOAD).PushData(0).Op(Instruction.MSTORE).Return(32, 0).Done;
        Dictionary<string, object> account = new() { ["code"] = probe.ToHexString(true) };
        account[replaceStorage ? "state" : "stateDiff"] = new Dictionary<string, string> { ["0x" + (replaceStorage ? new string('0', 64) : slot)] = value };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = contract, gas = "0xf4240" }, block.Hash!, new { txIndex = "0x1", tracer = "callTracer", tracerConfig = new { withLog = true }, stateOverrides = new Dictionary<Address, object> { [contract] = account } });
        JToken? result = JToken.Parse(response)["result"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)result?["output"], Is.EqualTo(replaceStorage ? "0x" + new string('0', 64) : value), response);
            Assert.That((string?)result?["logs"]?[0]?["index"], Is.EqualTo($"0x{chain.ReceiptStorage.Get(block)[0].Logs!.Length:x}"), response);
            Assert.That(counter.Calls, Is.EqualTo(1));
        }

        counter.Calls = 0;
        const string script = "{fault:function(){},result:function(ctx){return ctx.txIndex;}}";
        LegacyTransactionForRpc duplicate = new(block.Transactions[0], default);
        string duplicateResponse = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            duplicate, block.Hash!, new { txIndex = "0x5", tracer = "muxTracer", tracerConfig = new Dictionary<string, object> { [script] = new { }, ["callTracer"] = new { withLog = true } } });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(duplicateResponse)["result"]?[script]?.Value<int>(), Is.EqualTo(5), duplicateResponse);
            Assert.That(counter.Calls, Is.EqualTo(1));
        }

        // A lookup under the same hash must retain the length of the complete block.
        counter.Calls = 0;
        string later = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceTransaction", block.Transactions[5].Hash!, new { tracer = "callTracer" });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(later)["result"]?["type"]?.Value<string>(), Is.EqualTo("CALL"), later);
            Assert.That(counter.Calls, Is.EqualTo(1));
        }

        counter.Calls = 0;
        List<(string Key, string Value)> expected = ExpectedSlots(StorageRangeInitialSlots, 1);
        await AssertFullSeededStorageRange(chain, block, contract, expected);
        JToken page = await StorageRangeAt(chain, block.Hash!, 1, contract, expected[1].Key, 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((JObject)page["storage"]!).Properties().Select(p => (p.Name, (string)p.Value["value"]!)), Is.EqualTo(expected.Skip(1).Take(2)));
            Assert.That((string?)page["nextKey"], Is.EqualTo(expected[3].Key));
            Assert.That(counter.Calls, Is.Zero);
        }
    }

    [Test]
    public async Task Debug_storageRangeAt_commits_only_the_contract_created_in_the_prefix([Values] bool useBal)
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        int commits = 0;
        using TestRpcBlockchain chain = await BuildSeededStorageRangeChain(useBal, index, builder =>
            builder.AddDecorator<GethStyleTracer.BlockProcessingComponents>((_, components) => components with
            {
                WorldState = new CountingRangeWorldState(components.WorldState, () => commits++)
            }));
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Address untouched = ContractAddress.From(TestItem.AddressB, nonce);
        Address created = ContractAddress.From(TestItem.AddressB, nonce + 1);
        Block parent = await chain.AddBlock(BuildStorageRangeDeployment(nonce));
        Block block = await chain.AddBlock(BuildStorageRangeDeployment(nonce + 1), Build.A.Transaction.WithTo(TestItem.AddressC)
            .WithNonce(nonce + 2).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject);
        Assert.That(block.Transactions, Has.Length.EqualTo(2));
        if (!useBal) IndexThroughTheCapture(chain, index, block, parent.Header);

        List<(string Key, string Value)> expected = ExpectedSlots(StorageRangeInitialSlots, 0);
        await AssertFullSeededStorageRange(chain, block, untouched, expected);
        Assert.That(commits, Is.Zero, "the untouched contract can be read from the parent trie");
        await AssertFullSeededStorageRange(chain, block, created, expected);
        Assert.That(commits, Is.EqualTo(1), "the new contract's storage must be materialized");
    }

    private static Task<TestRpcBlockchain> BuildSeededStorageRangeChain(bool useBal, TransactionChangesetIndex index, Action<ContainerBuilder> configure) =>
        TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(builder =>
        {
            builder.AddSingleton<ISpecProvider>(new TestSpecProvider(useBal ? Amsterdam.Instance : Prague.Instance) { AllowTestChainOverride = false });
            if (!useBal) builder.AddSingleton<IPrefixStateSeedSource>(new ChangesetPrefixStateSeedSource(index));
            configure(builder);
        });

    private static async Task AssertFullSeededStorageRange(TestRpcBlockchain chain, Block block, Address contract, List<(string Key, string Value)> expected)
    {
        JToken range = await StorageRangeAt(chain, block.Hash!, 1, contract, "0x", expected.Count + 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((JObject)range["storage"]!).Properties().Select(p => (p.Name, (string)p.Value["value"]!)), Is.EqualTo(expected));
            Assert.That((string?)range["nextKey"], Is.Null);
        }
    }

    private sealed class CountingRangeWorldState(IWorldState state, Action onCommit) : WorldStateDecorator(state)
    {
        public override void Commit(IReleaseSpec releaseSpec, IWorldStateTracer tracer, bool isGenesis = false, bool commitRoots = true)
        {
            onCommit();
            base.Commit(releaseSpec, tracer, isGenesis, commitRoots);
        }
    }

    private sealed class ObservedPrefixSeeds(IPrefixStateSeedSource inner) : IPrefixStateSeedSource
    {
        public bool Enabled => inner.Enabled;
        public StateReadOverlaySlot? Slot;
        public int Accepted;
        public int Index;
        public Hash256? BlockHash;

        public bool TrySeed(Block block, int transactionIndex, StateReadOverlaySlot slot)
        {
            Slot = slot;
            Index = transactionIndex;
            BlockHash = block.Hash;
            bool accepted = inner.TrySeed(block, transactionIndex, slot);
            if (accepted)
            {
                Assert.That(slot.Current, Is.Not.Null);
                Accepted++;
            }
            return accepted;
        }

        public bool TryOpenBlock(Block block, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ICoveredBlock? covered) =>
            inner.TryOpenBlock(block, out covered);
    }

    [Test]
    public async Task DebugAndTraceFactories_UseTheSameExecutionBudget()
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ChangesetPrefixStateSeedSource seeds = new(index);
        ExecutionCount counter = new();
        using ParallelTraceBudget budget = new(2);
        JsonRpcConfig rpc = new() { EnableTracingStreamMode = false, Timeout = 100 };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithConfig(rpc)
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds)
                .AddSingleton(budget)
                .AddSingleton<ParallelTraceBudgets, ISpecProvider>(specProvider => new ParallelTraceBudgets(specProvider, budget, changesetSeeds: true))
                .AddDecorator<ITransactionProcessorAdapter>((_, inner) => new BudgetCountingAdapter(inner, counter)));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i)
                .WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transactions);
        IndexThroughTheCapture(chain, index, block, parent);

        Assert.That(chain.Container.Resolve<ParallelTraceBudget>(), Is.SameAs(budget));
        counter.Enabled = true;
        budget.Wait(CancellationToken.None);
        budget.Wait(CancellationToken.None);
        Task<string[]> blocked = RunBoth();
        try
        {
            string[] refused = await blocked.WaitAsync(TimeSpan.FromSeconds(10));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(counter.Calls, Is.Zero, "both production factories must wait on the same saturated node budget");
                foreach (string response in refused) Assert.That(JToken.Parse(response)["error"], Is.Not.Null);
            }
        }
        finally
        {
            budget.Release();
            budget.Release();
            await blocked;
        }

        rpc.Timeout = 20_000;
        string[] completed = await RunBoth();
        using (Assert.EnterMultipleScope())
        {
            foreach (string response in completed) Assert.That(JToken.Parse(response)["error"], Is.Null);
            Assert.That(counter.Calls, Is.EqualTo(6), "three transactions per request, each executed once: a worker whose seed was refused would replay its prefix and show up here");
            Assert.That(counter.Peak, Is.InRange(1, 2), "debug and trace share an aggregate execution limit");
        }

        Task<string[]> RunBoth() => Task.WhenAll(
            Task.Run(() => RpcTest.TestSerializedRequest(chain.DebugRpcModule, rpc.Timeout, "debug_traceBlockByHash", block.Hash, new { tracer = "callTracer" })),
            Task.Run(() => RpcTest.TestSerializedRequest(chain.TraceRpcModule, "trace_block", block.Hash)));
    }

    [TestCase("trace_block", null)]
    [TestCase("trace_filter", null)]
    [TestCase("trace_replayBlockTransactions", "trace")]
    [TestCase("trace_replayBlockTransactions", "trace,stateDiff")]
    [TestCase("trace_replayBlockTransactions", "trace,vmTrace,stateDiff")]
    [TestCase("trace_replayBlockTransactions", "stateDiff")]
    public async Task ParityTraces_OnAnIndexedBlock_StreamLikeTheReplay(string method, string? traceTypes)
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        OpenedBlockCount seeds = new(new ChangesetPrefixStateSeedSource(index));
        using ParallelTraceBudget budget = new(2);
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = true })
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds)
                .AddSingleton(budget)
                .AddSingleton<ParallelTraceBudgets, ISpecProvider>(specProvider => new ParallelTraceBudgets(specProvider, budget, changesetSeeds: true)));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        byte[][] codes =
        [
            Prepare.EvmCode.CallWithValue(TestItem.AddressC, 5_000, 1).Call(TestItem.AddressD, 5_000).Log(0, 0).STOP().Done,
            Prepare.EvmCode.Call(TestItem.AddressC, 5_000).Revert(0, 0).Done,
            Prepare.EvmCode.Create(Prepare.EvmCode.ForInitOf(Prepare.EvmCode.Op(Instruction.STOP).Done).Done, 0).STOP().Done,
            Prepare.EvmCode.Call(TestItem.AddressC, 5_000).Op(Instruction.INVALID).Done,
            Prepare.EvmCode.PersistData("0x01", "0x02").PushData(TestItem.AddressC).Op(Instruction.SELFDESTRUCT).Done,
            Prepare.EvmCode.CallWithValue(TestItem.AddressE, 5_000, 1_000).STOP().Done,
        ];
        // More transactions than workers, in two rounds, so each recycled tracer meets every kind of frame.
        Transaction[] transactions = new Transaction[2 * (codes.Length + 1)];
        for (int i = 0; i < transactions.Length; i++)
        {
            int kind = i % (codes.Length + 1);
            TransactionBuilder<Transaction> tx = kind == codes.Length
                ? Build.A.Transaction.WithTo(TestItem.AddressC)
                : Build.A.Transaction.WithCode(codes[kind]);
            transactions[i] = tx.WithValue(kind == codes.Length - 1 ? 0 : 10).WithNonce(nonce + (ulong)i)
                .WithGasLimit(300_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        }
        Block block = await chain.AddBlock(transactions);
        Assert.That(block.Transactions, Has.Length.EqualTo(transactions.Length), "precondition: every transaction is in the block");

        object[] parameters = method switch
        {
            "trace_block" => [block.Hash!],
            "trace_filter" => [new { fromBlock = $"0x{block.Number:x}", toBlock = $"0x{block.Number:x}" }],
            _ => [block.Hash!, traceTypes!.Split(',')],
        };
        string replayed = await RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, parameters);
        Assert.That(seeds.Opened, Is.Zero, "precondition: before the block is indexed it is replayed");
        IndexThroughTheCapture(chain, index, block, parent);
        string first = await RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, parameters);
        string second = await RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, parameters);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seeds.Opened, Is.EqualTo(2), "precondition: the indexed block is traced in parallel");
            Assert.That(JToken.Parse(replayed)["error"], Is.Null, replayed);
            Assert.That(second, Is.EqualTo(first));
            // The streamed replay writes a vmTrace operation's sub-trace ahead of its other fields.
            if (traceTypes?.Contains("vmTrace") == true)
                Assert.That(JToken.DeepEquals(JToken.Parse(first), JToken.Parse(replayed)), Is.True, first);
            else
                Assert.That(first, Is.EqualTo(replayed));
        }
    }

    // Each call keeps its action and its input, about two thirds of the limit: alone it fits, two at once do not.
    private const int CallInputBytes = 4096;
    private const long CallsTraceLimit = 6_000;

    [TestCase("trace_replayBlockTransactions")]
    [TestCase("trace_block")]
    public async Task ParityTraces_OnAnIndexedBlock_StreamTransactionsThatFitTheLimitAloneButNotTogether(string method)
    {
        using ParallelTraceBudget budget = new(2);
        OverlappingTraces overlap = new();
        using BlockOfCalls calls = await BlockOfCalls.Create(budget, overlap, count: 3);
        Block block = calls.Block;
        object[] parameters = method == "trace_block" ? [block.Hash!] : [block.Hash!, new[] { "trace" }];
        string replayed = await RpcTest.TestSerializedRequest(calls.Chain.TraceRpcModule, method, parameters);
        calls.Index();
        // The first transaction is traced alone; the second then holds its trace until the third has traced too, or long
        // enough after the third started that its charge must have been met.
        overlap.Held = block.Transactions[1].Hash;
        overlap.Other = block.Transactions[2].Hash;
        string parallel = await RpcTest.TestSerializedRequest(calls.Chain.TraceRpcModule, method, parameters);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.Seeds.Opened, Is.EqualTo(1), "precondition: the indexed block is traced in parallel");
            Assert.That(overlap.OtherStarted.IsSet, Is.True, "precondition: the third transaction is traced while the second holds its trace");
            Assert.That(JToken.Parse(replayed)["error"], Is.Null, replayed);
            Assert.That(parallel, Is.EqualTo(replayed), "transactions that each fit the limit must be traced in parallel as they are one by one");
        }
    }

    /// <summary>A worker takes a transaction only while it holds a processing permit, so the earliest transaction not
    /// traced yet always runs: a later one never holds the one free permit while it waits for room an earlier one,
    /// waiting for that permit, would give back.</summary>
    [Test, CancelAfter(120_000)]
    public async Task ParityTraces_OnAnIndexedBlock_WithOnePermitFree_StreamTransactionsThatDoNotFitTogether()
    {
        using ParallelTraceBudget budget = new(2);
        using BlockOfCalls calls = await BlockOfCalls.Create(budget, new OverlappingTraces(), count: 3);
        object[] parameters = [calls.Block.Hash!, new[] { "trace" }];
        string replayed = await RpcTest.TestSerializedRequest(calls.Chain.TraceRpcModule, "trace_replayBlockTransactions", parameters);
        calls.Index();

        Task<string> parallel;
        bool finished;
        budget.Wait(CancellationToken.None);
        try
        {
            parallel = Task.Run(() => RpcTest.TestSerializedRequest(calls.Chain.TraceRpcModule, "trace_replayBlockTransactions", parameters));
            finished = await Task.WhenAny(parallel, Task.Delay(TimeSpan.FromSeconds(30))) == parallel;
        }
        finally
        {
            budget.Release();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(finished, Is.True, "the block is traced with the one permit left free");
            Assert.That(calls.Seeds.Opened, Is.EqualTo(1), "precondition: the indexed block is traced in parallel");
            Assert.That(await parallel, Is.EqualTo(replayed));
        }
    }

    /// <summary><c>trace_filter</c> writes its traces in turn, so they are released only as its client reads the
    /// response. A trace that does not fit beside them fails rather than waits for that client while holding one of the
    /// node's processing permits, which every parallel trace shares.</summary>
    [Test, CancelAfter(120_000)]
    public async Task Trace_filter_OnAnIndexedBlock_WhoseClientStopsReading_HoldsNoProcessingPermit()
    {
        using ParallelTraceBudget budget = new(3);
        OverlappingTraces overlap = new();
        using BlockOfCalls calls = await BlockOfCalls.Create(budget, overlap, count: 4);
        calls.Index();
        Block block = calls.Block;
        // The first two traces fill the response's flush window, so writing the second waits for a client that never
        // reads. The third holds its trace until the fourth has traced too, so the fourth does not fit beside it.
        overlap.Held = block.Transactions[2].Hash;
        overlap.Other = block.Transactions[3].Hash;
        overlap.HeldMayStart.Reset();
        using ResultWrapper<IEnumerable<ParityTxTraceFromStore>> result = calls.Chain.TraceRpcModule.trace_filter(new TraceFilterForRpc
        {
            FromBlock = new BlockParameter(block.Number),
            ToBlock = new BlockParameter(block.Number)
        });
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        using CancellationTokenSource client = new();
        Task writing = Task.Run(async () => await ((JsonStreamingResultBase)result.Data).WriteToAsync(pipe.Writer, client.Token));

        bool fourthTraced;
        bool permitsFree;
        bool stalled;
        try
        {
            // The third is traced only once the second is written and has given back its charge, which the first flush
            // shows: charged beside the second, the third fails, and the block stops before the fourth is traced.
            using (CancellationTokenSource flushExpiry = new(TimeSpan.FromSeconds(10)))
            {
                ReadResult flushed;
                try
                {
                    flushed = await pipe.Reader.ReadAsync(flushExpiry.Token);
                }
                catch (OperationCanceledException) when (flushExpiry.IsCancellationRequested)
                {
                    throw new AssertionException("precondition: the response flushes the first two traces");
                }

                string flushedText = Encoding.UTF8.GetString(flushed.Buffer);
                pipe.Reader.AdvanceTo(flushed.Buffer.Start);
                Assert.That(flushedText, Does.Contain(block.Transactions[1].Hash!.ToString()), "precondition: the first flush holds the second trace");
            }

            overlap.HeldMayStart.Set();
            fourthTraced = overlap.OtherStarted.Wait(TimeSpan.FromSeconds(10));
            permitsFree = TakeEveryPermit(budget, TimeSpan.FromSeconds(5));
            stalled = !writing.IsCompleted;
        }
        finally
        {
            client.Cancel();
        }

        bool ended = Task.WaitAny([writing], TimeSpan.FromSeconds(10)) == 0;
        await pipe.Reader.CompleteAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fourthTraced, Is.True, "precondition: the fourth transaction is traced while the third holds its trace");
            Assert.That(calls.Seeds.Opened, Is.EqualTo(1), "precondition: the indexed block is traced in parallel");
            Assert.That(stalled, Is.True, "precondition: the response waits for its client while the permits are taken");
            Assert.That(permitsFree, Is.True, "no worker waits for a client that stopped reading while holding a processing permit");
            Assert.That(ended, Is.True, "the stalled response ends once its client goes away");
        }
    }

    private static bool TakeEveryPermit(ParallelTraceBudget budget, TimeSpan timeout)
    {
        using CancellationTokenSource expiry = new(timeout);
        int taken = 0;
        try
        {
            for (; taken < budget.Degree; taken++) budget.Wait(expiry.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            for (int i = 0; i < taken; i++) budget.Release();
        }
    }

    /// <summary>A chain whose head block holds calls with <see cref="CallInputBytes"/> of input each, streaming parity traces
    /// that keep at most <see cref="CallsTraceLimit"/> bytes per transaction; traced in parallel once indexed.</summary>
    private sealed class BlockOfCalls : IDisposable
    {
        private readonly SnapshotableMemColumnsDb<FlatHistoryColumns> _columns = new();
        private readonly TransactionChangesetIndex _index;
        private BlockHeader _parent = null!;

        private BlockOfCalls() => _index = new(_columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });

        public OpenedBlockCount Seeds { get; private set; } = null!;
        public TestRpcBlockchain Chain { get; private set; } = null!;
        public Block Block { get; private set; } = null!;

        public static async Task<BlockOfCalls> Create(ParallelTraceBudget budget, OverlappingTraces overlap, int count)
        {
            BlockOfCalls calls = new();
            try
            {
                calls.Seeds = new OpenedBlockCount(new ChangesetPrefixStateSeedSource(calls._index));
                calls.Chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
                    .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = true, MaxBufferedTraceLogSize = CallsTraceLimit })
                    .Build(builder => builder
                        .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                        .AddSingleton<IPrefixStateSeedSource>(calls.Seeds)
                        .AddSingleton(budget)
                        .AddSingleton<ParallelTraceBudgets, ISpecProvider>(specProvider => new ParallelTraceBudgets(specProvider, budget, changesetSeeds: true))
                        .AddDecorator<ITransactionProcessorAdapter>((_, inner) => new OverlappingAdapter(inner, overlap)));
                calls._parent = calls.Chain.BlockTree.Head!.Header;
                ulong nonce = calls.Chain.WorldStateManager.GlobalStateReader.GetNonce(calls._parent, TestItem.AddressB);
                Transaction[] transactions = new Transaction[count];
                for (int i = 0; i < transactions.Length; i++)
                {
                    transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithData(new byte[CallInputBytes]).WithNonce(nonce + (ulong)i)
                        .WithGasLimit(300_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
                }

                calls.Block = await calls.Chain.AddBlock(transactions);
                Assert.That(calls.Block.Transactions, Has.Length.EqualTo(count), "precondition: every transaction is in the block");
                return calls;
            }
            catch
            {
                calls.Dispose();
                throw;
            }
        }

        /// <summary>Indexes the block, so that it is traced in parallel from then on.</summary>
        public void Index() => IndexThroughTheCapture(Chain, _index, Block, _parent);

        public void Dispose()
        {
            Chain?.Dispose();
            _columns.Dispose();
        }
    }

    private sealed class OverlappingTraces
    {
        public Hash256? Held { get; set; }
        public Hash256? Other { get; set; }
        public ManualResetEventSlim HeldMayStart { get; } = new(initialState: true);
        public ManualResetEventSlim HeldExecuted { get; } = new();
        public ManualResetEventSlim OtherStarted { get; } = new();
        public ManualResetEventSlim OtherFinished { get; } = new();
    }

    /// <summary>Starts <see cref="OverlappingTraces.Held"/> once <see cref="OverlappingTraces.HeldMayStart"/> is set and holds it, executed with its trace kept, until <see cref="OverlappingTraces.Other"/> is executed too.</summary>
    private sealed class OverlappingAdapter(ITransactionProcessorAdapter inner, OverlappingTraces overlap) : ITransactionProcessorAdapter
    {
        public TransactionResult Execute(Transaction transaction, ITxTracer tracer)
        {
            if (overlap.Held is null) return inner.Execute(transaction, tracer);
            if (transaction.Hash == overlap.Other)
            {
                if (!overlap.HeldExecuted.Wait(TimeSpan.FromSeconds(10))) throw new AssertionException("precondition: the held transaction is traced before the other one starts");
                overlap.OtherStarted.Set();
                try
                {
                    return inner.Execute(transaction, tracer);
                }
                finally
                {
                    overlap.OtherFinished.Set();
                }
            }

            if (transaction.Hash == overlap.Held) overlap.HeldMayStart.Wait(TimeSpan.FromSeconds(10));
            TransactionResult result = inner.Execute(transaction, tracer);
            if (transaction.Hash == overlap.Held) overlap.HeldExecuted.Set();
            if (transaction.Hash == overlap.Held && overlap.OtherStarted.Wait(TimeSpan.FromSeconds(10)))
                overlap.OtherFinished.Wait(TimeSpan.FromMilliseconds(500));
            return result;
        }
        public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(context);
        public void PrepareForInclusionCheck(Transaction transaction, ulong stateGasAvailable) => inner.PrepareForInclusionCheck(transaction, stateGasAvailable);
    }

    [Test]
    public async Task Debug_traceBlockByHash_WithATransactionFilter_ReturnsThatTransactionAlone_OnAnIndexedBlock()
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ChangesetPrefixStateSeedSource seeds = new(index);
        ExecutionCount counter = new() { Enabled = true };
        using ParallelTraceBudget budget = new(2);
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = false })
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds)
                .AddSingleton(budget)
                .AddSingleton<ParallelTraceBudgets, ISpecProvider>(specProvider => new ParallelTraceBudgets(specProvider, budget, changesetSeeds: true))
                .AddDecorator<ITransactionProcessorAdapter>((_, inner) => new BudgetCountingAdapter(inner, counter)));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i)
                .WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transactions);
        Hash256 target = block.Transactions[1].Hash!;
        GethTraceOptions options = new() { Tracer = "callTracer", TxHash = target };

        counter.Calls = 0;
        string sequential = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", block.Hash, options);
        int replayed = counter.Calls;
        IndexThroughTheCapture(chain, index, block, parent);
        counter.Calls = 0;
        string indexed = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", block.Hash, options);
        string unfiltered = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", block.Hash, new GethTraceOptions { Tracer = "callTracer" });

        JArray result = (JArray)JToken.Parse(indexed)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replayed, Is.EqualTo(2), "precondition: before the block is indexed the filter is answered by replaying the block up to its target");
            Assert.That(indexed, Is.EqualTo(sequential), "the filter must survive the indexed path: the response is the sequential one");
            Assert.That(result, Has.Count.EqualTo(1), "one transaction was asked for");
            Assert.That(result[0]!["txHash"]!.Value<string>(), Is.EqualTo(target.ToString()));
            Assert.That((JArray)JToken.Parse(unfiltered)["result"]!, Has.Count.EqualTo(3), "precondition: without the filter the indexed block traces whole");
            Assert.That(counter.Calls, Is.EqualTo(1 + 3), "the filtered request took the seeded single-transaction path and executed its target alone; the whole-block request executed each transaction once");
        }
    }

    [TestCase("debug_traceTransaction", 0)]
    [TestCase("debug_traceTransaction", 1)]
    [TestCase("debug_traceTransaction", 2)]
    [TestCase("debug_traceBlockByHash", 1)]
    public async Task JavaScript_transaction_context_preserves_the_block_index(string method, int txIndex)
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ChangesetPrefixStateSeedSource seeds = new(index);
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i)
                .WithValue(1).WithGasLimit(21_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transactions);
        Assert.That(block.Transactions.Length, Is.EqualTo(transactions.Length));
        Transaction target = block.Transactions[txIndex];
        bool traceTransaction = method == "debug_traceTransaction";
        GethTraceOptions options = new()
        {
            Tracer = "{fault:function(){},result:function(ctx){return {txIndex:ctx.txIndex,block:ctx.block}}}",
            TxHash = traceTransaction ? null : target.Hash
        };
        object parameter = traceTransaction ? target.Hash! : block.Hash!;
        string replayed = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, parameter, options);
        IndexThroughTheCapture(chain, index, block, parent);
        string indexed = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, parameter, options);

        foreach (string response in new[] { replayed, indexed })
        {
            JToken json = JToken.Parse(response);
            Assert.That(json["error"], Is.Null, response);
            JToken result = traceTransaction ? json["result"]! : json["result"]![0]!["result"]!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result["txIndex"]!.Value<int>(), Is.EqualTo(txIndex), response);
                Assert.That(result["block"]!.Value<long>(), Is.EqualTo(block.Number));
            }
        }
    }

    public enum ReceiptAvailability { Stored, Missing, Truncated, Unreproducible }

    // Without usable receipts both paths number the logs from the body they replay, as the receipts would.
    [Test]
    public async Task Debug_traceBlockByHash_callTracer_withLog_OnAnIndexedBlock_ResolvesTheReceiptsOnce([Values] ReceiptAvailability availability, [Values] bool streamMode)
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ChangesetPrefixStateSeedSource seeds = new(index);
        using ParallelTraceBudget budget = new(2);
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = false })
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds)
                .AddSingleton(budget)
                .AddSingleton<ParallelTraceBudgets, ISpecProvider>(specProvider => new ParallelTraceBudgets(specProvider, budget, changesetSeeds: true))
                .AddKeyedSingleton<IReceiptFinder>(IReceiptFinder.RegenerableKey, ctx => new CountingReceiptFinder(ctx.Resolve<IReceiptFinder>(), availability)));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
            transactions[i] = Build.A.Transaction.WithCode(Prepare.EvmCode.Log(0, 0).STOP().Done).WithNonce(nonce + (ulong)i)
                .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transactions);
        IndexThroughTheCapture(chain, index, block, parent);
        CountingReceiptFinder receipts = (CountingReceiptFinder)chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        int before = receipts.BlockGets;
        int iteratorsBefore = receipts.IteratorReads;
        GethTraceOptions options = new() { Tracer = "callTracer", TracerConfig = JsonSerializer.Deserialize<JsonElement>("""{"withLog":true}"""), StreamMode = streamMode };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", block.Hash, options);
        int blockTraceGets = receipts.BlockGets - before;
        int blockTraceIterators = receipts.IteratorReads - iteratorsBefore;
        string single = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceTransaction", transactions[^1].Hash, options);

        JArray result = (JArray)JToken.Parse(response)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Has.Count.EqualTo(transactions.Length), response);
            for (int i = 0; i < result.Count; i++)
                Assert.That((string)result[i]!["result"]!["logs"]![0]!["index"]!, Is.EqualTo($"0x{i:x}"), response);
            Assert.That((string)JToken.Parse(single)["result"]!["logs"]![0]!["index"]!, Is.EqualTo($"0x{transactions.Length - 1:x}"), single);
            // Read once on the calling thread: the parallel workers share it, and the replay it falls back to reads none.
            // Stored receipts are counted without decoding them; only an iterator that cannot answer leads to the full read.
            Assert.That(blockTraceIterators, Is.EqualTo(1));
            Assert.That(blockTraceGets, Is.EqualTo(availability is ReceiptAvailability.Missing or ReceiptAvailability.Truncated ? 1 : 0));
        }
    }

    [Test]
    public async Task Debug_traceBlockByHash_NativeTracerFailingOnAnIndexedBlock_StreamsTheTracedPrefixAndASentinel()
    {
        using SnapshotableMemColumnsDb<FlatHistoryColumns> columns = new();
        TransactionChangesetIndex index = new(columns, new FlatDbConfig { HistoryTransactionIndexEnabled = true });
        ChangesetPrefixStateSeedSource seeds = new(index);
        using ParallelTraceBudget budget = new(2);
        Hash256? failingTx = null;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = true })
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IPrefixStateSeedSource>(seeds)
                .AddSingleton(budget)
                .AddSingleton<ParallelTraceBudgets, ISpecProvider>(specProvider => new ParallelTraceBudgets(specProvider, budget, changesetSeeds: true))
                .AddDecorator<ITransactionProcessorAdapter>((_, inner) => new FailingAdapter(inner, () => failingTx)));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i)
                .WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transactions);
        IndexThroughTheCapture(chain, index, block, parent);
        failingTx = transactions[1].Hash;

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByHash", block.Hash, new GethTraceOptions { Tracer = "callTracer" });

        JToken parsed = JToken.Parse(response);
        JArray result = (JArray)parsed["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed["error"], Is.Null, "the failure comes after the stream opened, so it cannot be a top-level error");
            Assert.That(result, Has.Count.InRange(1, transactions.Length), response);
            for (int i = 0; i < result.Count - 1; i++)
                Assert.That((string)result[i]!["txHash"]!, Is.EqualTo(transactions[i].Hash!.ToString()), "entries before the failure are the block's prefix, in order");
            Assert.That((string)result[result.Count - 1]!["error"]!, Does.Contain("simulated mid-block failure"), response);
        }
    }

    private sealed class FailingAdapter(ITransactionProcessorAdapter inner, Func<Hash256?> failingTx) : ITransactionProcessorAdapter
    {
        public TransactionResult Execute(Transaction transaction, ITxTracer txTracer) =>
            transaction.Hash is not null && transaction.Hash == failingTx()
                ? throw new InvalidOperationException("simulated mid-block failure")
                : inner.Execute(transaction, txTracer);

        public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(context);
        public void PrepareForInclusionCheck(Transaction transaction, ulong stateGasAvailable) => inner.PrepareForInclusionCheck(transaction, stateGasAvailable);
    }

    private sealed class CountingReceiptFinder(IReceiptFinder inner, ReceiptAvailability availability) : IReceiptFinder
    {
        private int _blockGets;
        private int _iteratorReads;

        public int BlockGets => Volatile.Read(ref _blockGets);

        public int IteratorReads => Volatile.Read(ref _iteratorReads);

        public Hash256? FindBlockHash(Hash256 txHash) => inner.FindBlockHash(txHash);

        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true)
        {
            Interlocked.Increment(ref _blockGets);
            return availability switch
            {
                ReceiptAvailability.Missing => [],
                ReceiptAvailability.Unreproducible => throw new ResourceNotFoundException($"No receipts for block {block.Number}"),
                _ => inner.Get(block, recover, recoverSender)
            };
        }

        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => inner.Get(blockHash, recover);

        public bool CanGetReceiptsByHash(ulong blockNumber) => inner.CanGetReceiptsByHash(blockNumber);

        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            Interlocked.Increment(ref _iteratorReads);
            switch (availability)
            {
                case ReceiptAvailability.Missing:
                    iterator = default;
                    return false;
                case ReceiptAvailability.Unreproducible:
                    throw new ResourceNotFoundException($"No receipts for block {blockNumber}");
                case ReceiptAvailability.Truncated:
                    // Fewer stored receipts than transactions: the count cannot be trusted, so the full read decides.
                    iterator = new ReceiptsIterator(inner.Get(blockHash)[..^1]);
                    return true;
                default:
                    return inner.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);
            }
        }
    }

    internal static void IndexThroughTheCapture(TestRpcBlockchain chain, TransactionChangesetIndex index, Block block, BlockHeader parent)
    {
        using TransactionChangesetIndex.BlockCapture capture = index.StartBlock((ulong)block.Number);
        using IDisposable scope = chain.MainWorldState.BeginScope(parent);
        chain.BlockProcessor.ProcessOne(block, TraceProcessingOptions.ReadOnlyReplay | ProcessingOptions.ForceSequentialBlockAccessList,
            capture.Tracer, Prague.Instance, CancellationToken.None);
        Assert.That(capture.Commit() && index.TryClaim((ulong)block.Number, (ulong)block.Number), Is.True, "precondition: the block must be indexed");
    }

    private sealed class ExecutionCount
    {
        public bool Enabled;
        public int Calls;
        public Action<Transaction>? OnExecute;
        public int Active;
        public int Peak;
        public readonly Lock Gate = new();
    }

    private sealed class BudgetCountingAdapter(ITransactionProcessorAdapter inner, ExecutionCount count) : ITransactionProcessorAdapter
    {
        public TransactionResult Execute(Transaction transaction, ITxTracer txTracer)
        {
            if (!count.Enabled) return inner.Execute(transaction, txTracer);
            lock (count.Gate)
            {
                count.Calls++;
                count.Peak = Math.Max(count.Peak, ++count.Active);
            }
            try
            {
                count.OnExecute?.Invoke(transaction);
                return inner.Execute(transaction, txTracer);
            }
            finally { lock (count.Gate) count.Active--; }
        }

        public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(context);
        public void PrepareForInclusionCheck(Transaction transaction, ulong stateGasAvailable) => inner.PrepareForInclusionCheck(transaction, stateGasAvailable);
    }

    private sealed class OpenedBlockCount(IPrefixStateSeedSource inner) : IPrefixStateSeedSource
    {
        public int Opened;

        public bool Enabled => inner.Enabled;

        public bool TrySeed(Block block, int transactionIndex, StateReadOverlaySlot slot) => inner.TrySeed(block, transactionIndex, slot);

        public bool TryOpenBlock(Block block, [NotNullWhen(true)] out ICoveredBlock? covered)
        {
            if (!inner.TryOpenBlock(block, out covered)) return false;
            Interlocked.Increment(ref Opened);
            return true;
        }
    }
}
