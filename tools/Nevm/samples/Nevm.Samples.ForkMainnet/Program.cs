// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Specs;
using Nevm;

// Forks Ethereum mainnet at block 26,558,954 with RpcForkDb and replays the first transaction of the next block, a
// USDC transfer, then checks it against the on-chain receipt.
//
// By default the JSON-RPC responses come from a recording (usdc-transfer.json), so the sample runs offline. To read
// from a node instead, pass its URL; the node must serve state at that block, which usually means an archive node:
//   dotnet run -- https://your-archive-node
Hash256 txHash = new("0xf1ccc6868b9992d661bc1a4f54c5b916e757b889d2bcf1ab13058c6bd9bad9eb");
using HttpClient client = args.Length > 0
    ? new HttpClient { BaseAddress = new Uri(args[0]) }
    : new HttpClient(new ReplayHandler(Path.Combine(AppContext.BaseDirectory, "usdc-transfer.json"))) { BaseAddress = new Uri("http://recording.invalid/") };

JsonNode tx = Rpc(client, "eth_getTransactionByHash", txHash.ToString())!;
JsonNode receipt = Rpc(client, "eth_getTransactionReceipt", txHash.ToString())!;
ulong number = Quantity(tx["blockNumber"]);
JsonNode block = Rpc(client, "eth_getBlockByNumber", $"0x{number:x}", false)!;
ulong timestamp = Quantity(block["timestamp"]);

// The fork state is the post-state of the parent block; the transaction runs in its own block's environment.
IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(new ForkActivation(number, timestamp));
NevmEngine engine = NevmEngine.Create(new NevmOptions { Spec = spec }, new RpcForkDb(client, number - 1));
engine.Block = new NevmBlock
{
    Number = number,
    Timestamp = timestamp,
    GasLimit = Quantity(block["gasLimit"]),
    BaseFee = UInt256Of(block["baseFeePerGas"]),
    PrevRandao = new Hash256((string)block["mixHash"]!),
    Coinbase = new Address((string)block["miner"]!),
};

Address usdc = new((string)tx["to"]!);
Address sender = new((string)tx["from"]!);
byte[] input = Bytes.FromHexString((string)tx["input"]!);
// transfer(address to, uint256 amount): the recipient is the last 20 bytes of the first argument.
Address recipient = new(input.AsSpan(4 + 12, Address.Size));

Transaction transfer = new TxBuilder()
    .WithSender(sender)
    .WithTo(usdc)
    .WithNonce(Quantity(tx["nonce"]))
    .WithGasLimit(Quantity(tx["gas"]))
    .WithFees(UInt256Of(tx["maxFeePerGas"]), UInt256Of(tx["maxPriorityFeePerGas"]))
    .WithData(input)
    .Build();

UInt256 before = BalanceOf(recipient);
ExecutionResult result = engine.Transact(transfer);
UInt256 after = BalanceOf(recipient);

ulong receiptGas = Quantity(receipt["gasUsed"]);
Console.WriteLine($"block {number} (fork {spec.Name}), tx {txHash}");
Console.WriteLine($"status {result.Status}, gas {result.GasUsed} (receipt {receiptGas}), {result.Logs.Length} log(s)");
Console.WriteLine($"recipient {recipient}: {before} -> {after} USDC units");
bool matches = result.IsSuccess && result.GasUsed == receiptGas;
Console.WriteLine(matches ? "matches the on-chain receipt" : "DOES NOT match the on-chain receipt");
return matches ? 0 : 1;

// balanceOf(owner), run with Call so that nothing is written.
UInt256 BalanceOf(Address owner)
{
    byte[] data = new byte[4 + 32];
    Convert.FromHexString("70a08231").CopyTo(data, 0);
    owner.Bytes.CopyTo(data.AsSpan(4 + 12));
    ExecutionResult balance = engine.Call(new TxBuilder().WithSender(sender).WithTo(usdc).WithData(data).WithGasLimit(1_000_000).Build());
    return new UInt256(balance.Output, isBigEndian: true);
}

static JsonNode? Rpc(HttpClient client, string method, params JsonNode?[] parameters)
{
    JsonObject request = new() { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = new JsonArray(parameters) };
    using HttpResponseMessage response = client.Send(new HttpRequestMessage(HttpMethod.Post, (Uri?)null)
    {
        Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json"),
    });
    response.EnsureSuccessStatusCode();
    JsonNode body = JsonNode.Parse(response.Content.ReadAsStream())!;
    return body["error"] is JsonNode error ? throw new HttpRequestException($"{method}: {error.ToJsonString()}") : body["result"];
}

static ulong Quantity(JsonNode? hex) => ulong.Parse(((string)hex!).AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

static UInt256 UInt256Of(JsonNode? hex) => new(Bytes.FromHexString((string)hex!), isBigEndian: true);

/// <summary>Answers JSON-RPC requests, single or batched, from a recording of method, params and result.</summary>
sealed class ReplayHandler : HttpMessageHandler
{
    private readonly Dictionary<string, JsonNode?> _results = [];

    public ReplayHandler(string recordingPath)
    {
        foreach (JsonNode? exchange in JsonNode.Parse(File.ReadAllText(recordingPath))!["requests"]!.AsArray())
            _results[Key(exchange!["method"]!, exchange["params"]!)] = exchange["result"];
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        JsonNode body = JsonNode.Parse(request.Content!.ReadAsStream(cancellationToken))!;
        JsonNode reply = body is JsonArray calls ? new JsonArray([.. calls.Select(call => (JsonNode?)Answer(call!))]) : Answer(body);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Send(request, cancellationToken));

    private JsonObject Answer(JsonNode call)
    {
        JsonObject reply = new() { ["jsonrpc"] = "2.0", ["id"] = call["id"]!.DeepClone() };
        string key = Key(call["method"]!, call["params"]!);
        if (_results.TryGetValue(key, out JsonNode? result))
            reply["result"] = result?.DeepClone();
        else
            reply["error"] = new JsonObject { ["code"] = -32000, ["message"] = $"not in the recording: {key}" };
        return reply;
    }

    private static string Key(JsonNode method, JsonNode parameters) => $"{(string)method!} {parameters.ToJsonString()}";
}
