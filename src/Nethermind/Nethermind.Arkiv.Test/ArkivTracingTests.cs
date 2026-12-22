// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Arkiv.Execution;
using Nethermind.Blockchain.Blocks;
using Nethermind.Core;
using Nethermind.Core.Memory;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Arkiv.Test;

/// <summary><c>debug_trace*</c> and <c>trace_*</c> replay a block outside Arkiv's block processing, and an Arkiv transaction is no EVM execution to replay.</summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivTracingTests
{
    private const string Refused = ArkivTransactionProcessor.NotTraceable;

    private static readonly object[] TraceOptions =
    [
        new { streamMode = true },
        new { streamMode = false },
        new { tracer = "callTracer", streamMode = true },
        new { tracer = "callTracer", streamMode = false },
    ];

    /// <summary>
    /// The refusal is the whole answer, also for a block given under the head's header with a body it never had: with no
    /// transaction at all, a replay that ran would reach the block's withdrawal requests.
    /// </summary>
    [Test]
    public async Task Replays_are_refused_before_any_of_them_runs_at_the_head_and_below_it()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Transaction transfer = ArkivHost.Transfer();
        Block first = await host.ProduceAndImport(transfer);
        host.Container.Resolve<IBadBlockStore>().Insert(first);
        string number = $"0x{first.Number:x}", block = first.Hash!.ToString(), transaction = transfer.Hash!.ToString();
        Dictionary<string, string> bodies = new()
        {
            ["its own body"] = Raw(first),
            ["a body without the protocol purge"] = Raw(new Block(first.Header, first.Body.WithChangedTransactions([transfer]))),
            ["no transaction"] = Raw(new Block(first.Header, first.Body.WithChangedTransactions([]))),
        };
        object call = new { from = ArkivHost.Keys[0].Address.ToString(), to = ArkivHost.Keys[8].Address.ToString(), value = "0x1" };
        using Rpc rpc = new(host);

        List<string> notRefused = [];
        Dictionary<string, string> calls = [];
        foreach (string position in new[] { "at the head", "below the head" })
        {
            if (position == "below the head")
            {
                await host.ProduceAndImport();
                await host.ProduceAndImport();
            }

            async Task Replay(string method, params object[] parameters)
            {
                string answer = await rpc.Send(method, parameters);
                if (WhyNotRefused(answer) is { } why) notRefused.Add($"{method} {JsonSerializer.Serialize(parameters[^1])} {position}: {why}: {answer}");
            }

            foreach (object options in TraceOptions)
            {
                await Replay("debug_traceTransaction", transaction, options);
                await Replay("debug_traceBlockByNumber", number, options);
                await Replay("debug_traceBlockByHash", block, options);
                await Replay("debug_traceBadBlock", block, options);
                foreach (string raw in bodies.Values) await Replay("debug_traceBlock", raw, options);
                await Replay("debug_traceCall", call, "latest", options);
            }

            await Replay("debug_standardTraceBlockToFile", block, new { });
            await Replay("debug_standardTraceBadBlockToFile", block, new { });
            await Replay("trace_block", number);
            await Replay("trace_transaction", transaction);
            await Replay("trace_replayBlockTransactions", number, new[] { "trace" });
            await Replay("trace_replayTransaction", transaction, new[] { "trace" });
            await Replay("trace_call", call, new[] { "trace" }, "latest");

            calls[$"eth_call {position}"] = await rpc.Send("eth_call", call, "latest");
            calls[$"eth_estimateGas {position}"] = await rpc.Send("eth_estimateGas", call, "latest");
            calls[$"eth_simulateV1 {position}"] = await rpc.Send("eth_simulateV1", new { blockStateCalls = new[] { new { calls = new[] { call } } } }, "latest");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.Chain.Head.Number, Is.GreaterThan(first.Number), "below the store's head as well as the canonical one");
            Assert.That(notRefused, Is.Empty);
            foreach (string position in new[] { "at the head", "below the head" })
            {
                // A simulation is not supported.
                Assert.That(calls[$"eth_call {position}"], Is.EqualTo("""{"jsonrpc":"2.0","result":"0x","id":1}"""), position);
                Assert.That(calls[$"eth_estimateGas {position}"], Is.EqualTo("""{"jsonrpc":"2.0","result":"0x5208","id":1}"""), position);
                Assert.That(calls[$"eth_simulateV1 {position}"], Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":-32603,"message":"Internal error"},"id":1}"""), position);
            }
        }
    }

    /// <summary>
    /// Why <paramref name="answer"/> is not the refusal alone, or null. A method that has begun its answer when it streams
    /// puts the refusal into it: as a block trace's one entry, or as a transaction trace that failed with nothing traced.
    /// </summary>
    private static string? WhyNotRefused(string answer)
    {
        using JsonDocument document = JsonDocument.Parse(answer);
        JsonElement root = document.RootElement;
        if (root.TryGetProperty("error", out JsonElement error))
        {
            return IsRefusal(error, "code", "message") ? null : "another error";
        }

        JsonElement result = root.GetProperty("result");
        if (result.ValueKind == JsonValueKind.Array)
        {
            return result.GetArrayLength() == 1 && IsRefusal(result[0], "errorCode", "error") && result[0].EnumerateObject().Count() == 2
                ? null
                : "a block trace with more than the refusal";
        }

        return result.ValueKind == JsonValueKind.Object
            && IsRefusal(result, "errorCode", "error")
            && result.GetProperty("failed").ValueKind == JsonValueKind.True
            && result.GetProperty("structLogs").GetArrayLength() == 0
            && !result.TryGetProperty("txHash", out _)
                ? null
                : "a trace";
    }

    private static bool IsRefusal(JsonElement element, string code, string message) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(code, out JsonElement codeValue) && codeValue.ValueKind == JsonValueKind.Number && codeValue.GetInt32() == ErrorCodes.InvalidInput
        && element.TryGetProperty(message, out JsonElement messageValue) && messageValue.GetString()?.Contains(Refused) == true;

    private static string Raw(Block block) => "0x" + Convert.ToHexString(Rlp.Encode(block));

    /// <summary>The node's JSON-RPC service over its <c>debug</c>, <c>trace</c> and <c>eth</c> modules.</summary>
    private sealed class Rpc : IDisposable
    {
        private readonly GCKeeper _keeper = new(NoGCStrategy.Instance, LimboLogs.Instance);
        private readonly JsonRpcService _service;

        public Rpc(ArkivHost host)
        {
            JsonRpcConfig config = new() { EnabledModules = ["debug", "trace", "eth"] };
            RpcModuleProvider provider = new(new RealFileSystem(), config, new EthereumJsonSerializer(), LimboLogs.Instance);
            provider.Register(new SingletonModulePool<IDebugRpcModule>(host.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create(), true));
            provider.Register(new SingletonModulePool<ITraceRpcModule>(host.Container.Resolve<IRpcModuleFactory<ITraceRpcModule>>().Create(), true));
            provider.Register(new SingletonModulePool<IEthRpcModule>(host.Container.Resolve<IRpcModuleFactory<IEthRpcModule>>().Create(), true));
            _service = new JsonRpcService(provider, LimboLogs.Instance, config, _keeper);
        }

        /// <summary>The whole response as the server writes it: a streamed answer is produced only as it is written.</summary>
        public async Task<string> Send(string method, params object[] parameters)
        {
            using JsonDocument arguments = JsonDocument.Parse(JsonSerializer.Serialize(parameters));
            JsonRpcRequest request = new() { JsonRpc = "2.0", Id = new JsonRpcId(1L), Method = method, Params = arguments.RootElement };
            using JsonRpcResponse response = await _service.SendRequestAsync(request, new JsonRpcContext(RpcEndpoint.Http));
            using MemoryStream written = new();
            PipeWriter writer = PipeWriter.Create(written, new StreamPipeWriterOptions(leaveOpen: true));
            await JsonRpcResponseWriter.WriteAsync(writer, response, EthereumJsonSerializer.JsonOptions, default);
            await writer.FlushAsync();
            await writer.CompleteAsync();
            return Encoding.UTF8.GetString(written.ToArray());
        }

        public void Dispose() => _keeper.Dispose();
    }
}
