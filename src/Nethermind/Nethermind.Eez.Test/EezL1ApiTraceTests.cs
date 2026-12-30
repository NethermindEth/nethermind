// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Modules;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.JsonRpc.Client;
using Nethermind.Merge.Plugin;
using Nethermind.Serialization.Json;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezL1ApiTraceTests
{
    private static readonly Hash256 BlockHash = Keccak.Compute("L1 block 76");

    [Test]
    public async Task TraceBlockByHash_AsksForTheCallTreeWithLogs()
    {
        object?[] sent = [];
        IJsonRpcClient rpc = Substitute.For<IJsonRpcClient>();
        rpc.Post("debug_traceBlockByHash", Arg.Any<object?[]>()).Returns(call =>
        {
            sent = call.ArgAt<object?[]>(1);
            return """{"jsonrpc":"2.0","id":67,"result":[]}""";
        });

        await new EezL1Api(rpc).TraceBlockByHash(BlockHash, CancellationToken.None);

        Assert.That((sent[0], new EthereumJsonSerializer().Serialize(sent[1])),
            Is.EqualTo(((object?)BlockHash, """{"tracer":"callTracer","tracerConfig":{"onlyTopCall":false,"withLog":true},"timeout":"1m"}""")),
            "every frame's logs and the whole call tree, pinned by block hash, with upstream's one-minute trace timeout");
    }

    [Test]
    public async Task TraceBlockByHash_ReadsTheCallTracerAnswer()
    {
        const string answer = """
            {"jsonrpc":"2.0","id":67,"result":[
              {"txHash":"0x5a9fa55a5305398ab86ac57741a4a070f50925d7f967b6cd905c7ce9987aa600","result":{"type":"CALL","from":"0x00000000000000000000000000000000000000bb",
                "to":"0x00000000000000000000000000000000000000aa","input":"0xdead","calls":[{"type":"CALL","to":"0x5fbdb2315678afecb367f032d93f642f64180aa3",
                "input":"0xe4a480e4","error":"execution reverted","revertReason":"stale","logs":[{"address":"0x5fbdb2315678afecb367f032d93f642f64180aa3",
                "topics":["0x0000000000000000000000000000000000000000000000000000000000000001"],"data":"0x","position":"0x0"}]}]}},
              {"txHash":"0x5687285fd77b207c03e1239a6c7dd182423df7a4a9fc608158cba29ea9a7068d","error":"execution timeout"}]}
            """;

        RpcAnswer<EezL1TransactionTrace[]> traced = await new EezL1Api(Rpc(answer)).TraceBlockByHash(BlockHash, CancellationToken.None);

        EezL1CallFrame inner = traced.Result![0].Result!.Value.Calls![0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(traced.IsError, Is.False);
            Assert.That(traced.Result[0].Result!.Value.Input, Is.EqualTo(new byte[] { 0xde, 0xad }));
            Assert.That((inner.Type, inner.To, inner.Error, inner.RevertReason), Is.EqualTo(("CALL", new Address("0x5fbdb2315678afecb367f032d93f642f64180aa3"), "execution reverted", "stale")));
            Assert.That(inner.Logs![0].Topics, Is.EqualTo(new[] { new Hash256("0x0000000000000000000000000000000000000000000000000000000000000001") }));
            Assert.That((traced.Result[1].Result, traced.Result[1].Error), Is.EqualTo(((EezL1CallFrame?)null, "execution timeout")), "a transaction that failed to trace");
        }
    }

    [TestCase("""{"jsonrpc":"2.0","id":67,"error":{"code":-32601,"message":"the method debug_traceBlockByHash does not exist"}}""", -32601, TestName = "TraceBlockByHash_NoDebugNamespace_KeepsMethodNotFound")]
    [TestCase("""{"jsonrpc":"2.0","id":67,"error":{"code":-32000,"message":"no state for block 75"}}""", -32000, TestName = "TraceBlockByHash_OtherError_KeepsItsCode")]
    [TestCase("""{"jsonrpc":"2.0","id":67}""", null, TestName = "TraceBlockByHash_MissingResult_IsNoError")]
    public async Task TraceBlockByHash_KeepsTheNodeError(string answer, int? code)
    {
        RpcAnswer<EezL1TransactionTrace[]> traced = await new EezL1Api(Rpc(answer)).TraceBlockByHash(BlockHash, CancellationToken.None);

        Assert.That((traced.ErrorCode, traced.Result), Is.EqualTo((code, (EezL1TransactionTrace[]?)null)), "the scanner halts only on -32601 and retries the rest");
    }

    [TestCase(null, TestName = "TraceBlockByHash_NoAnswer_IsRetried")]
    [TestCase("{", TestName = "TraceBlockByHash_AnswerThatDoesNotDecode_IsRetried")]
    [TestCase("null", TestName = "TraceBlockByHash_NullAnswer_IsRetried")]
    public async Task TraceBlockByHash_UnreadableAnswer_IsRetried(string? answer) =>
        await Assert.ThrowsAsync<DataException>(() => new EezL1Api(Rpc(answer)).TraceBlockByHash(BlockHash, CancellationToken.None),
            "the follower retries a DataException on the next poll");

    [TestCase(null, false, TestName = "Resolve_NoTraceRpcUrl_TracesWithTheL1Client")]
    [TestCase("http://127.0.0.1:8546", true, TestName = "Resolve_TraceRpcUrl_TracesWithItsOwnClient")]
    public async Task Resolve_TraceApi_UsesTheConfiguredEndpoint(string? traceUrl, bool own)
    {
        EezConfig config = new()
        {
            FollowerEnabled = true,
            L1RpcUrl = "http://127.0.0.1:8545",
            L1TraceRpcUrl = traceUrl,
            L1ChainId = 3151908,
            RegistryAddress = "0x5fbdb2315678afecb367f032d93f642f64180aa3",
            RollupId = 1,
        };
        IJsonRpcClient l1 = Substitute.For<IJsonRpcClient>();
        IJsonRpcClient trace = Substitute.For<IJsonRpcClient>();
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEezConfig>(config)
            .AddSingleton(Substitute.For<IEngineRpcModule>())
            .AddModule(EezTestProfiles.CreateModule(config, EezChainRules.Rollup0));
        builder.RegisterInstance(l1).Keyed<IJsonRpcClient>(EezModule.L1RpcClientKey);
        builder.RegisterInstance(trace).Keyed<IJsonRpcClient>(EezModule.L1TraceRpcClientKey);
        await using IContainer container = builder.Build();

        await container.Resolve<IEezL1TraceApi>().GetBlockByHash(BlockHash, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            await (own ? trace : l1).Received(1).Post<EezL1Block?>("eth_getBlockByHash", BlockHash, false);
            await (own ? l1 : trace).DidNotReceiveWithAnyArgs().Post<EezL1Block?>(default!, default!);
        }
    }

    private static IJsonRpcClient Rpc(string? answer)
    {
        IJsonRpcClient rpc = Substitute.For<IJsonRpcClient>();
        rpc.Post("debug_traceBlockByHash", Arg.Any<object?[]>()).Returns(answer);
        return rpc;
    }
}
