// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nevm.Test;

[Parallelizable(ParallelScope.All)]
public class RpcForkDbTests
{
    private const string RpcUrlVariable = "NEVM_RPC_URL";
    private const string TxHashesVariable = "NEVM_TX_HASHES";
    private const string FixtureDirVariable = "NEVM_FIXTURE_DIR";
    private const int LiveTxCount = 3;
    private static readonly Uri FixtureEndpoint = new("http://fixture.invalid/");

    /// <summary>Mainnet transactions recorded into <c>fixtures/</c>; each is the first in its block.</summary>
    /// <remarks>
    /// <c>usdc-transfer</c>: 0xf1ccc6868b9992d661bc1a4f54c5b916e757b889d2bcf1ab13058c6bd9bad9eb (block 26558955).
    /// <c>uniswap-v3-swap</c>: 0x5de9c425a21a4493be671663fb232bd13aa39cb623850067fb7a7f29067f8bad (block 26558327),
    /// <c>exactInputSingle</c> through the V3 SwapRouter. Re-record with the live test: set <c>NEVM_TX_HASHES</c> and
    /// <c>NEVM_FIXTURE_DIR</c>.
    /// </remarks>
    private static IEnumerable<TestCaseData> Fixtures()
    {
        yield return new TestCaseData("usdc-transfer").SetName("USDC transfer");
        yield return new TestCaseData("uniswap-v3-swap").SetName("Uniswap V3 swap");
    }

    [TestCaseSource(nameof(Fixtures))]
    public void Replays_mainnet_tx_as_on_chain(string fixture)
    {
        (HttpClient client, Hash256 txHash) = Replay(fixture);
        using (client)
            ReplayTx(client, txHash).AssertMatchesChain();
    }

    [Test]
    public void Transact_reads_its_own_writes_from_the_overlay()
    {
        (HttpClient client, Hash256 txHash) = Replay("usdc-transfer");
        using (client)
        {
            JsonNode tx = Rpc(client, "eth_getTransactionByHash", txHash.ToString())!;
            byte[] input = Bytes.FromHexString((string)tx["input"]!);
            Address token = new((string)tx["to"]!);
            Address from = new((string)tx["from"]!);
            Address recipient = new(input.AsSpan(4 + 12, Address.Size));
            UInt256 amount = new(input.AsSpan(4 + 32, 32), isBigEndian: true);

            TxReplay replay = ReplayTx(client, txHash);
            UInt256 before = BalanceOf(replay.Engine, from, token, recipient);
            replay.Run();

            Assert.That(BalanceOf(replay.Engine, from, token, recipient), Is.EqualTo(before + amount));
        }
    }

    [Test]
    public void Rejects_a_client_without_an_endpoint()
    {
        using HttpClient client = new();
        Assert.That(() => new RpcForkDb(client, 1UL), Throws.ArgumentException);
    }

    [Test]
    public void Surfaces_json_rpc_errors()
    {
        using HttpClient client = new(new ReplayHandler([])) { BaseAddress = FixtureEndpoint };
        NevmEngine engine = NevmEngine.Create(new NevmOptions(), new RpcForkDb(client, 1UL));
        Transaction tx = new TxBuilder().WithSender(Address.Zero).WithTo(Address.Zero).Build();

        Assert.That(() => engine.Call(tx), Throws.InstanceOf<HttpRequestException>().With.Message.Contains("eth_getBalance"));
    }

    /// <summary>Runs recent mainnet transactions against their receipts through <c>NEVM_RPC_URL</c>.</summary>
    /// <remarks>
    /// Without <c>NEVM_TX_HASHES</c> (comma-separated), runs the first transaction of each of the latest blocks whose
    /// first transaction is not EIP-7702. With <c>NEVM_FIXTURE_DIR</c>, writes each run's responses there as a fixture.
    /// </remarks>
    [Test]
    [Explicit("Reads mainnet state from the endpoint in NEVM_RPC_URL")]
    public void Live_recent_mainnet_txs_match_their_receipts()
    {
        string? url = Environment.GetEnvironmentVariable(RpcUrlVariable);
        if (string.IsNullOrEmpty(url))
            Assert.Ignore($"Set {RpcUrlVariable} to a mainnet JSON-RPC endpoint.");

        string? fixtureDir = Environment.GetEnvironmentVariable(FixtureDirVariable);
        string? hashes = Environment.GetEnvironmentVariable(TxHashesVariable);
        Hash256[] txHashes;
        using (HttpClient client = new() { BaseAddress = new Uri(url) })
        {
            txHashes = string.IsNullOrEmpty(hashes)
                ? RecentFirstTxs(client, LiveTxCount)
                : [.. hashes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(static h => new Hash256(h))];
        }

        foreach (Hash256 txHash in txHashes)
        {
            RecordingHandler recorder = new(new SocketsHttpHandler());
            using HttpClient client = new(recorder) { BaseAddress = new Uri(url) };
            TxReplay replay = ReplayTx(client, txHash);
            ExecutionResult result = replay.Run();
            TestContext.Out.WriteLine($"{txHash} block {replay.Number}: {result.Status}, gas {result.GasUsed} (receipt {replay.ExpectedGasUsed}), {result.Logs.Length} logs, {recorder.Count} requests");
            if (!string.IsNullOrEmpty(fixtureDir))
                recorder.Save(Path.Combine(fixtureDir, $"{txHash}.json"), txHash);

            replay.AssertMatchesChain();
        }
    }

    private static (HttpClient Client, Hash256 TxHash) Replay(string fixture)
    {
        JsonNode recording = JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", $"{fixture}.json")))!;
        Dictionary<string, JsonNode?> responses = [];
        foreach (JsonNode? exchange in recording["requests"]!.AsArray())
            responses[RequestKey((string)exchange!["method"]!, exchange["params"]!)] = exchange["result"];

        return (new HttpClient(new ReplayHandler(responses)) { BaseAddress = FixtureEndpoint }, new Hash256((string)recording["txHash"]!));
    }

    /// <summary>The first transactions of the latest blocks, skipping blocks that start with an EIP-7702 transaction.</summary>
    private static Hash256[] RecentFirstTxs(HttpClient client, int count)
    {
        // The latest block's parent state is the newest a node serves for certain, and the most likely to be kept.
        ulong number = Quantity(Rpc(client, "eth_blockNumber"));
        List<Hash256> txs = [];
        for (ulong block = number; txs.Count < count && block > number - 4 * (ulong)count; block--)
        {
            JsonArray blockTxs = Rpc(client, "eth_getBlockByNumber", Hex(block), true)!["transactions"]!.AsArray();
            if (blockTxs is [JsonNode first, ..] && Quantity(first["type"]) != (ulong)TxType.SetCode)
                txs.Add(new Hash256((string)first["hash"]!));
        }

        return [.. txs];
    }

    private static TxReplay ReplayTx(HttpClient client, Hash256 txHash)
    {
        JsonNode tx = Rpc(client, "eth_getTransactionByHash", txHash.ToString())!;
        JsonNode receipt = Rpc(client, "eth_getTransactionReceipt", txHash.ToString())!;
        ulong number = Quantity(tx["blockNumber"]);
        // Only the first transaction of a block runs on its parent's state; a later one would need the ones before it.
        Assert.That(Quantity(tx["transactionIndex"]), Is.Zero, "the transaction must be the first in its block");

        JsonNode block = Rpc(client, "eth_getBlockByNumber", Hex(number), false)!;
        ulong timestamp = Quantity(block["timestamp"]);
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(new ForkActivation(number, timestamp));
        UInt256 blobBaseFee = UInt256.One;
        if (block["excessBlobGas"] is JsonNode excess)
            Assert.That(BlobGasCalculator.TryCalculateFeePerBlobGas(Quantity(excess), spec.BlobBaseFeeUpdateFraction, out blobBaseFee), "blob base fee");

        NevmOptions options = new()
        {
            Spec = spec,
            BlockhashCallback = n => new Hash256((string)Rpc(client, "eth_getBlockByNumber", Hex(n), false)!["hash"]!),
        };
        NevmEngine engine = NevmEngine.Create(options, new RpcForkDb(client, number - 1));
        engine.Block = new NevmBlock
        {
            Number = number,
            Timestamp = timestamp,
            GasLimit = Quantity(block["gasLimit"]),
            BaseFee = UInt256Of(block["baseFeePerGas"]),
            PrevRandao = new Hash256((string)block["mixHash"]!),
            Coinbase = new Address((string)block["miner"]!),
            BlobBaseFee = blobBaseFee,
        };

        bool success = Quantity(receipt["status"]) == 1;
        // A receipt has no return data: the node's eth_call on the same pre-state and block environment provides it.
        string? output = success ? (string?)Rpc(client, "eth_call", CallObject(tx), Hex(number - 1), new JsonObject(), BlockOverrides(block)) : null;
        return new TxReplay(engine, ToTransaction(tx), number, success, Quantity(receipt["gasUsed"]), output, [.. receipt["logs"]!.AsArray().Select(FormatLog)]);
    }

    private static UInt256 BalanceOf(NevmEngine engine, Address caller, Address token, Address owner)
    {
        byte[] data = new byte[4 + 32];
        Bytes.FromHexString("70a08231").CopyTo(data, 0);
        owner.Bytes.CopyTo(data.AsSpan(4 + 12));
        ExecutionResult result = engine.Call(new TxBuilder().WithSender(caller).WithTo(token).WithData(data).WithGasLimit(1_000_000).Build());
        Assert.That(result.IsSuccess, Is.True, result.Error);
        return new UInt256(result.Output, isBigEndian: true);
    }

    private static Transaction ToTransaction(JsonNode tx)
    {
        TxType type = (TxType)Quantity(tx["type"]);
        Transaction transaction = new()
        {
            Type = type,
            ChainId = BlockchainIds.Mainnet,
            SenderAddress = new Address((string)tx["from"]!),
            To = tx["to"] is JsonNode to ? new Address((string)to!) : null,
            Nonce = Quantity(tx["nonce"]),
            GasLimit = Quantity(tx["gas"]),
            Value = UInt256Of(tx["value"]),
            Data = Bytes.FromHexString((string)tx["input"]!),
            GasPrice = type >= TxType.EIP1559 ? UInt256Of(tx["maxPriorityFeePerGas"]) : UInt256Of(tx["gasPrice"]),
            DecodedMaxFeePerGas = type >= TxType.EIP1559 ? UInt256Of(tx["maxFeePerGas"]) : UInt256.Zero,
            MaxFeePerBlobGas = tx["maxFeePerBlobGas"] is JsonNode blobFee ? UInt256Of(blobFee) : null,
            BlobVersionedHashes = tx["blobVersionedHashes"]?.AsArray().Select(static h => (byte[]?)Bytes.FromHexString((string)h!)).ToArray(),
        };

        if (tx["accessList"] is JsonArray accessList)
        {
            AccessList.Builder builder = new();
            foreach (JsonNode? entry in accessList)
            {
                builder.AddAddress(new Address((string)entry!["address"]!));
                foreach (JsonNode? key in entry["storageKeys"]!.AsArray())
                    builder.AddStorage(UInt256Of(key));
            }

            transaction.AccessList = builder.Build();
        }

        return transaction;
    }

    private static JsonObject CallObject(JsonNode tx)
    {
        JsonObject call = [];
        foreach (string field in (string[])["from", "to", "gas", "value", "input", "nonce", "gasPrice", "maxFeePerGas", "maxPriorityFeePerGas", "accessList", "maxFeePerBlobGas", "blobVersionedHashes"])
        {
            if (tx[field] is JsonNode value && !(field == "gasPrice" && tx["maxFeePerGas"] is not null))
                call[field] = value.DeepClone();
        }

        return call;
    }

    private static JsonObject BlockOverrides(JsonNode block) => new()
    {
        ["number"] = block["number"]!.DeepClone(),
        ["time"] = block["timestamp"]!.DeepClone(),
        ["gasLimit"] = block["gasLimit"]!.DeepClone(),
        ["feeRecipient"] = block["miner"]!.DeepClone(),
        ["prevRandao"] = block["mixHash"]!.DeepClone(),
        ["baseFeePerGas"] = block["baseFeePerGas"]!.DeepClone(),
    };

    private static string FormatLog(JsonNode? log) =>
        $"{((string)log!["address"]!).ToLowerInvariant()} [{string.Join(", ", log["topics"]!.AsArray().Select(static t => (string)t!))}] {(string)log["data"]!}";

    private static string FormatLog(LogEntry log) =>
        $"{log.Address} [{string.Join(", ", log.Topics.Select(static t => t.ToString()))}] {log.Data.ToHexString(withZeroX: true)}";

    private static JsonNode? Rpc(HttpClient client, string method, params JsonNode?[] parameters)
    {
        JsonObject request = new() { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = new JsonArray(parameters) };
        using HttpRequestMessage message = new(HttpMethod.Post, (Uri?)null) { Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json") };
        using HttpResponseMessage response = client.Send(message);
        using StreamReader reader = new(response.Content.ReadAsStream());
        string text = reader.ReadToEnd();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{method}: HTTP {(int)response.StatusCode} {text}");

        JsonNode body = JsonNode.Parse(text)!;
        return body["error"] is JsonNode error ? throw new HttpRequestException($"{method}: {error.ToJsonString()}") : body["result"];
    }

    private static string Hex(ulong value) => $"0x{value:x}";

    private static ulong Quantity(JsonNode? hex) => ulong.Parse(((string)hex!).AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

    private static UInt256 UInt256Of(JsonNode? hex) => new(Bytes.FromHexString((string)hex!), isBigEndian: true);

    /// <summary>Identifies a request by its method and parameters, ignoring its id and formatting.</summary>
    private static string RequestKey(string method, JsonNode parameters) => $"{method} {parameters.ToJsonString()}";

    private sealed class TxReplay(NevmEngine engine, Transaction tx, ulong number, bool expectedSuccess, ulong expectedGasUsed, string? expectedOutput, string[] expectedLogs)
    {
        private ExecutionResult? _result;

        public NevmEngine Engine => engine;
        public ulong Number => number;
        public ulong ExpectedGasUsed => expectedGasUsed;

        public ExecutionResult Run() => _result = engine.Transact(tx);

        public void AssertMatchesChain()
        {
            ExecutionResult result = _result ?? Run();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.IsSuccess, Is.EqualTo(expectedSuccess), $"status ({result.Status}: {result.Error})");
                Assert.That(result.GasUsed, Is.EqualTo(expectedGasUsed), "gas used");
                Assert.That(result.Logs.Select(FormatLog), Is.EqualTo(expectedLogs), "logs");
                if (expectedOutput is not null)
                    Assert.That(result.Output.ToHexString(withZeroX: true), Is.EqualTo(expectedOutput), "output");
            }
        }
    }

    /// <summary>Answers JSON-RPC requests from a recording, and fails any request the recording lacks.</summary>
    private sealed class ReplayHandler(Dictionary<string, JsonNode?> responses) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using StreamReader reader = new(request.Content!.ReadAsStream(cancellationToken));
            JsonNode body = JsonNode.Parse(reader.ReadToEnd())!;
            JsonNode reply = body is JsonArray calls ? new JsonArray([.. calls.Select(call => (JsonNode?)Answer(call!))]) : Answer(body);

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
        }

        private JsonObject Answer(JsonNode call)
        {
            string key = RequestKey((string)call["method"]!, call["params"]!);
            JsonObject reply = new() { ["jsonrpc"] = "2.0", ["id"] = call["id"]!.DeepClone() };
            if (responses.TryGetValue(key, out JsonNode? result))
                reply["result"] = result?.DeepClone();
            else
                reply["error"] = new JsonObject { ["code"] = -32000, ["message"] = $"not in the recording: {key}" };

            return reply;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }

    /// <summary>Forwards requests to an endpoint and keeps each successful exchange, trimmed to what a replay reads.</summary>
    private sealed class RecordingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private static readonly string[] BlockFields = ["number", "hash", "timestamp", "gasLimit", "baseFeePerGas", "miner", "mixHash", "excessBlobGas"];
        private readonly Dictionary<string, JsonObject> _exchanges = [];

        public int Count => _exchanges.Count;

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string requestBody;
            using (StreamReader requestReader = new(request.Content!.ReadAsStream(cancellationToken)))
                requestBody = requestReader.ReadToEnd();

            HttpResponseMessage response = base.Send(request, cancellationToken);
            using StreamReader reader = new(response.Content.ReadAsStream(cancellationToken));
            string responseBody = reader.ReadToEnd();
            if (response.IsSuccessStatusCode)
                Record(JsonNode.Parse(requestBody)!, JsonNode.Parse(responseBody)!);

            HttpResponseMessage copy = new(response.StatusCode) { Content = new StringContent(responseBody, Encoding.UTF8) };
            copy.Content.Headers.ContentType = response.Content.Headers.ContentType;
            response.Dispose();
            return copy;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));

        private void Record(JsonNode request, JsonNode response)
        {
            if (request is JsonArray calls)
            {
                foreach (JsonNode? call in calls)
                    Record(call!, response.AsArray().First(r => r!["id"]!.ToJsonString() == call!["id"]!.ToJsonString())!);
                return;
            }

            if (response["result"] is not JsonNode result)
                return;

            string method = (string)request["method"]!;
            JsonNode parameters = request["params"]!;
            _exchanges.TryAdd(RequestKey(method, parameters), new JsonObject
            {
                ["method"] = method,
                ["params"] = parameters.DeepClone(),
                ["result"] = Trim(method, result.DeepClone()),
            });
        }

        /// <summary>Drops what no replay reads: blooms, log positions, and block fields other than the environment.</summary>
        private static JsonNode Trim(string method, JsonNode result)
        {
            switch (method)
            {
                case "eth_getBlockByNumber":
                    JsonObject block = [];
                    foreach (string field in BlockFields)
                    {
                        if (result[field] is JsonNode value)
                            block[field] = value.DeepClone();
                    }

                    return block;
                case "eth_getTransactionReceipt":
                    result.AsObject().Remove("logsBloom");
                    foreach (JsonNode? log in result["logs"]!.AsArray())
                    {
                        foreach (string field in (string[])["blockHash", "blockNumber", "blockTimestamp", "transactionHash", "transactionIndex", "logIndex", "removed"])
                            log!.AsObject().Remove(field);
                    }

                    break;
            }

            return result;
        }

        public void Save(string path, Hash256 txHash)
        {
            JsonObject fixture = new()
            {
                ["txHash"] = txHash.ToString(),
                ["requests"] = new JsonArray([.. _exchanges.Values.Select(static e => (JsonNode)e.DeepClone())]),
            };
            File.WriteAllText(path, fixture.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
    }
}
