// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.CrossChain;
using Nethermind.Int256;
using Nethermind.JsonRpc.Client;
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX.CrossChain;

/// <summary>The cross-chain gate's L1 reads, through the JSON encoding a real L1 node answers with.</summary>
public class CrossChainWireTests
{
    private static readonly Address Manager = Address.FromNumber(0xee);
    private static readonly Address Target = Address.FromNumber(0x7a);

    [Test]
    public async Task RpcSourceState_ReadsTheL1Answers()
    {
        FakeRpc rpc = new(static (method, _) => method switch
        {
            "eth_getBalance" => "\"0xde0b6b3a7640000\"",
            "eth_getTransactionCount" => "\"0x5\"",
            "eth_getCode" => "\"0x6000\"",
            "eth_getBlockByNumber" => "{\"number\":\"0x10\",\"gasLimit\":\"0x2255100\",\"hash\":\"" + Keccak.Zero + "\"}",
            _ => null,
        });
        RpcSourceState state = new(rpc);

        UInt256 balance = await state.Balance(TestItem.AddressA, CancellationToken.None);
        ulong nonce = await state.PendingNonce(TestItem.AddressA, CancellationToken.None);
        bool code = await state.HasCode(Target, CancellationToken.None);
        ulong gasLimit = (await state.Latest(CancellationToken.None)).GasLimit;

        using (Assert.EnterMultipleScope())
        {
            Assert.That((balance, nonce, code, gasLimit), Is.EqualTo(((UInt256)1_000_000_000_000_000_000UL, 5UL, true, 36_000_000UL)));
            Assert.That(rpc.Requests, Is.EqualTo(new[]
            {
                ("eth_getBalance", $"[\"{TestItem.AddressA}\",\"latest\"]"),
                ("eth_getTransactionCount", $"[\"{TestItem.AddressA}\",\"pending\"]"),
                ("eth_getCode", $"[\"{Target}\",\"latest\"]"),
                ("eth_getBlockByNumber", "[\"latest\",false]"),
            }), "the pending nonce keeps held transactions apart from the L1 mempool (rX:crates/eez-node/src/ingress.rs:139)");
        }
    }

    [Test]
    public async Task RpcSourceState_EmptyCode_IsNoCode()
    {
        RpcSourceState state = new(new FakeRpc(static (_, _) => "\"0x\""));

        Assert.That(await state.HasCode(Target, CancellationToken.None), Is.False);
    }

    [TestCase(null, "source-chain balance lookup failed: connection refused")]
    [TestCase("null", "source-chain balance lookup returned nothing")]
    public void RpcSourceState_FailedRead_NamesTheLookup(string? answer, string error)
    {
        RpcSourceState state = new(new FakeRpc((_, _) => answer));

        Assert.That(async () => await state.Balance(TestItem.AddressA, CancellationToken.None),
            Throws.TypeOf<SourceChainException>().With.Message.EqualTo(error));
    }

    [Test]
    public async Task TraceClassifier_TracesThePendingBlockAndFindsANestedDispatch()
    {
        string trace = Frame(Target, "0x12345678", Frame(TestItem.AddressC, "0x", Frame(Manager, "0x9af53259" + new string('0', 128))));
        FakeRpc rpc = new((_, _) => trace);
        Transaction transaction = Transaction(value: 7, data: [1, 2]);

        bool? crossChain = await new TraceCrossChainClassifier(rpc, Manager).IsCrossChain(transaction, TestItem.AddressA, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(crossChain, Is.True, "rX:crates/eez-node/src/ingress.rs call_trace_classifier_finds_nested_cross_chain_entrypoint");
            Assert.That(rpc.Requests, Is.EqualTo(new[]
            {
                ("debug_traceCall", $"[{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{Target}\",\"gas\":\"0x186a0\",\"value\":\"0x7\",\"data\":\"0x0102\"}}," +
                    "\"pending\",{\"tracer\":\"callTracer\"}]"),
            }), "rX:crates/eez-node/src/ingress.rs:807");
        }
    }

    [TestCase("ordinary", false)]
    [TestCase("read", false)]
    [TestCase("static", true)]
    public async Task TraceClassifier_OnlyDispatchEntrypointsCount(string call, bool expected)
    {
        string input = call switch
        {
            "read" => Keccak.Compute("rollups(uint256)").Bytes[..4].ToHexString(true),
            "static" => Keccak.Compute("staticCrossChainCall(address,bytes)").Bytes[..4].ToHexString(true),
            _ => "0x",
        };
        string trace = Frame(Target, "0x", Frame(call == "ordinary" ? TestItem.AddressC : Manager, input));

        bool? crossChain = await new TraceCrossChainClassifier(new FakeRpc((_, _) => trace), Manager)
            .IsCrossChain(Transaction(), TestItem.AddressA, CancellationToken.None);

        Assert.That(crossChain, Is.EqualTo(expected), "rX:crates/eez-node/src/ingress.rs call_trace_classifier_ignores_ordinary_dispatch_reads");
    }

    [TestCase(null)]
    [TestCase("null")]
    public async Task TraceClassifier_TraceFails_IsUnknown(string? answer)
    {
        bool? crossChain = await new TraceCrossChainClassifier(new FakeRpc((_, _) => answer), Manager)
            .IsCrossChain(Transaction(), TestItem.AddressA, CancellationToken.None);

        Assert.That(crossChain, Is.Null, "a failed trace holds the transaction: rX:crates/eez-node/src/ingress.rs:917");
    }

    private static string Frame(Address to, string input, params string[] calls) =>
        $"{{\"type\":\"CALL\",\"from\":\"{TestItem.AddressA}\",\"to\":\"{to}\",\"input\":\"{input}\",\"gas\":\"0x0\",\"gasUsed\":\"0x0\"" +
        (calls.Length == 0 ? "}" : $",\"calls\":[{string.Join(',', calls)}]}}");

    private static Transaction Transaction(ulong value = 0, byte[]? data = null) =>
        Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(1).WithTo(Target).WithValue(value).WithData(data ?? [])
            .WithGasLimit(100_000).WithMaxFeePerGas(10).WithMaxPriorityFeePerGas(1).SignedAndResolved(new EthereumEcdsa(1), TestItem.PrivateKeyA).TestObject;

    /// <summary>Answers each request with a JSON result, or fails it as a transport error when the answer is <see langword="null"/>.</summary>
    private sealed class FakeRpc(Func<string, object?[], string?> answer) : IJsonRpcClient
    {
        public List<(string Method, string Parameters)> Requests { get; } = [];

        public Task<string?> Post(string method, params object?[] parameters) => throw new NotSupportedException();

        public Task<T?> Post<T>(string method, params object?[] parameters)
        {
            Requests.Add((method, JsonSerializer.Serialize(parameters, EthereumJsonSerializer.JsonOptions)));
            return answer(method, parameters) is { } json
                ? Task.FromResult(JsonSerializer.Deserialize<T>(json, EthereumJsonSerializer.JsonOptions))
                : Task.FromException<T?>(new HttpRequestException("connection refused"));
        }
    }
}
