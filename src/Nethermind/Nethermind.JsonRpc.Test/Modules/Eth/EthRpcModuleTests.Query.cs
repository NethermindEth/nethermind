// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Receipts;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Find;
using Nethermind.Int256;
using Nethermind.Db.LogIndex;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Eth.Query;
using Nethermind.Core.Test.Blockchain;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

public partial class EthRpcModuleTests
{
    private static readonly Hash256 QueryTopic = Keccak.Compute("Query(uint256)");
    private static readonly byte[] QuerySelector = Bytes.FromHexString("0xa9059cbb");

    private static readonly byte[] QueryLogsInitCode = Prepare.EvmCode
        .PushData(QueryTopic.Bytes.ToArray()).PushData(0).PushData(0).Op(Instruction.LOG1)
        .PushData(0).PushData(0).Op(Instruction.LOG0)
        .Done;

    private static IEnumerable<object> QueryLogFilters() =>
    [
        new { },
        new { address = new[] { ContractAddress.From(TestItem.AddressA, 0), ContractAddress.From(TestItem.AddressA, 3) } },
        new { topics = new object?[] { QueryTopic } },
        new { topics = new object?[] { null } },
    ];

    private static IEnumerable<object> QueryTransactionFilters() =>
    [
        new { },
        new { from = TestItem.AddressB },
        new { to = TestItem.AddressC },
        new { selector = QuerySelector },
        new { from = new[] { TestItem.AddressA, TestItem.AddressB }, selector = QuerySelector },
    ];

    [Test]
    public async Task Query_logs_pages_match_eth_getLogs([Values] bool descending, [Values(1, 2, 1000)] int target, [ValueSource(nameof(QueryLogFilters))] object filter, [Values] bool indexed)
    {
        using TestRpcBlockchain chain = await QueryChain();
        (ulong from, ulong to) = QueryRange(chain, descending);
        JsonElement filterJson = JsonSerializer.SerializeToElement(filter, Serialization.Json.EthereumJsonSerializer.JsonOptions);
        Dictionary<string, object?> getLogs = new() { ["fromBlock"] = Hex(System.Math.Min(from, to)), ["toBlock"] = Hex(System.Math.Max(from, to)) };
        foreach (JsonProperty property in filterJson.EnumerateObject()) getLogs[property.Name] = property.Value;

        List<JsonNode> expected = [.. Result(await chain.TestEthRpc("eth_getLogs", getLogs)).AsArray().Select(static l => l!)];
        if (descending) expected.Reverse();

        Assert.That(expected, Is.Not.Empty);
        // the module reads only the coverage of the index, which trails the head as on a node; the chain's log finder
        // reads every block either way
        ILogIndexStorage? index = null;
        if (indexed)
        {
            index = Substitute.For<ILogIndexStorage>();
            index.MinBlockNumber.Returns(1);
            index.MaxBlockNumber.Returns((int)chain.BlockTree.Head!.Number - 2);
        }

        List<JsonNode> pages = await QueryAll(CreateQueryModule(chain, logIndex: index), "eth_queryLogs", "logs", descending, target, from, to, filterJson);
        Assert.That(pages.Select(Canonical), Is.EqualTo(expected.Select(Canonical)));
    }

    [Test]
    public async Task Query_blocks_pages_match_eth_getBlockByNumber([Values] bool descending, [Values(1, 1000)] int target)
    {
        using TestRpcBlockchain chain = await QueryChain();
        (ulong from, ulong to) = QueryRange(chain, descending);

        List<string> expected = [];
        foreach (ulong number in QueryBlockNumbers(from, to))
        {
            JsonObject block = Result(await chain.TestEthRpc("eth_getBlockByNumber", Hex(number), false)).AsObject();
            block.Remove("transactions");
            block.Remove("uncles");
            block.Remove("withdrawals");
            expected.Add(Canonical(block));
        }

        List<JsonNode> pages = await QueryAll(CreateQueryModule(chain), "eth_queryBlocks", "blocks", descending, target, from, to, null);
        Assert.That(pages.Select(Canonical), Is.EqualTo(expected));
    }

    [Test]
    public async Task Query_transactions_pages_match_blocks_and_receipts([Values] bool descending, [Values(1, 1000)] int target, [ValueSource(nameof(QueryTransactionFilters))] object filter)
    {
        using TestRpcBlockchain chain = await QueryChain();
        (ulong from, ulong to) = QueryRange(chain, descending);
        JsonElement filterJson = JsonSerializer.SerializeToElement(filter, Serialization.Json.EthereumJsonSerializer.JsonOptions);
        HashSet<string>? senders = Addresses(filterJson, "from");
        HashSet<string>? recipients = Addresses(filterJson, "to");
        bool bySelector = filterJson.TryGetProperty("selector", out _);

        List<string> expected = [];
        foreach (ulong number in QueryBlockNumbers(from, to))
        {
            JsonArray transactions = Result(await chain.TestEthRpc("eth_getBlockByNumber", Hex(number), true))["transactions"]!.AsArray();
            JsonArray receipts = Result(await chain.TestEthRpc("eth_getBlockReceipts", Hex(number))).AsArray();
            List<string> block = [];
            for (int i = 0; i < transactions.Count; i++)
            {
                JsonObject transaction = transactions[i]!.AsObject();
                string? recipient = transaction["to"]?.GetValue<string>();
                string input = transaction["input"]!.GetValue<string>();
                if ((senders is not null && !senders.Contains(transaction["from"]!.GetValue<string>()))
                    || (recipients is not null && (recipient is null || !recipients.Contains(recipient)))
                    || (bySelector && !input.StartsWith(QuerySelector.ToHexString(true)))) continue;

                foreach (KeyValuePair<string, JsonNode?> field in receipts[i]!.AsObject())
                {
                    if (field.Key is not ("logs" or "transactionHash") && !transaction.ContainsKey(field.Key)) transaction[field.Key] = field.Value?.DeepClone();
                }

                block.Add(Canonical(transaction));
            }

            if (descending) block.Reverse();
            expected.AddRange(block);
        }

        Assert.That(expected, Is.Not.Empty);
        List<JsonNode> pages = await QueryAll(CreateQueryModule(chain), "eth_queryTransactions", "transactions", descending, target, from, to, filterJson);
        Assert.That(pages.Select(Canonical), Is.EqualTo(expected));
    }

    [Test]
    public async Task Query_logs_join_transactions_and_blocks([Values] bool descending)
    {
        using TestRpcBlockchain chain = await QueryChain();
        (ulong from, ulong to) = QueryRange(chain, descending);
        IQueryRpcModule module = CreateQueryModule(chain);
        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = Hex(from),
            toBlock = Hex(to),
            order = descending ? "desc" : "asc",
            fields = new { logs = new[] { "blockNumber", "transactionHash" }, transactions = new[] { "hash", "blockNumber" }, blocks = new[] { "number" } }
        }));

        List<string[]> logs = [.. page["data"]!["logs"]!.AsArray().Select(static l => new[] { l!["blockNumber"]!.GetValue<string>(), l["transactionHash"]!.GetValue<string>() })];
        Assert.That(logs, Is.Not.Empty);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(page["data"]!["transactions"]!.AsArray().Select(static t => t!["hash"]!.GetValue<string>()),
                Is.EqualTo(logs.Select(static l => l[1]).Distinct()));
            Assert.That(page["data"]!["blocks"]!.AsArray().Select(static b => b!["number"]!.GetValue<string>()),
                Is.EqualTo(logs.Select(static l => l[0]).Distinct()));
        }
    }

    [Test]
    public async Task Query_all_fields_can_be_selected_by_name([Values("eth_queryBlocks", "eth_queryTransactions", "eth_queryLogs")] string method)
    {
        using TestRpcBlockchain chain = await QueryChain();
        IQueryRpcModule module = CreateQueryModule(chain);
        string primary = method["eth_query".Length..].ToLowerInvariant();
        JsonArray all = Result(await RpcTest.TestSerializedRequest(module, method, new { })).AsObject()["data"]![primary]!.AsArray();
        string[] names = [.. all.SelectMany(static o => o!.AsObject().Select(static f => f.Key)).Distinct()];

        JsonArray named = Result(await RpcTest.TestSerializedRequest(module, method, new { fields = new Dictionary<string, object> { [primary] = names } }))["data"]![primary]!.AsArray();
        Assert.That(named.Select(static o => Canonical(o!)), Is.EqualTo(all.Select(static o => Canonical(o!))));
    }

    /// <summary>Blocks read back from storage carry no senders; the queries recover them as eth_getBlockByNumber does.</summary>
    [Test]
    public async Task Query_transactions_recover_senders_of_stored_blocks([Values] bool relation)
    {
        using TestRpcBlockchain chain = await QueryChain();
        for (ulong number = 1; number <= chain.BlockTree.Head!.Number; number++)
        {
            foreach (Transaction transaction in chain.BlockTree.FindBlock(number)!.Transactions) transaction.SenderAddress = null;
        }

        JsonNode page = Result(await RpcTest.TestSerializedRequest(CreateQueryModule(chain), relation ? "eth_queryLogs" : "eth_queryTransactions", relation
            ? new { filter = new { topics = new object?[] { QueryTopic } }, fields = new { logs = new[] { "transactionHash" }, transactions = new[] { "from" } } }
            : new { filter = new { from = TestItem.AddressB }, fields = new { transactions = new[] { "from" } } }));

        JsonArray transactions = page["data"]!["transactions"]!.AsArray();
        Address sender = relation ? TestItem.AddressA : TestItem.AddressB;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactions, Is.Not.Empty);
            Assert.That(transactions.Select(static t => t!["from"]?.GetValue<string>()), Is.All.EqualTo(sender.ToString()));
        }
    }

    [TestCase("eth_queryLogs", """{"unknown":1}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"order":"up"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"target":"0x0"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"target":1}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"target":"0x01"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"fromBlock":"1"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"toBlock":"0x01"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"toBlock":"0x1111111111111111111111111111111111111111111111111111111111111111"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"fromBlock":"pending"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"fromBlock":"0x2","toBlock":"0x1"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"order":"desc","fromBlock":"0x1","toBlock":"0x2"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"toBlock":"0xffff"}""", ErrorCodes.StandardResourceNotFound)]
    [TestCase("eth_queryLogs", """{"filter":{"miner":"0x0000000000000000000000000000000000000001"}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"filter":{"address":null}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"filter":{"address":[]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"filter":{"address":[null]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"filter":{"topics":[]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"filter":{"topics":[[]]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"filter":{"topics":[null,null,null,null,null]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"fields":{"blocks":"all"}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"fields":{"logs":[]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"fields":{"logs":["nope"]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"fields":{"logs":"all","receipts":"all"}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryBlocks", """{"fields":{"blocks":["transactions"]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryBlocks", """{"fields":{"blocks":"all","transactions":"all"}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryTransactions", """{"filter":{"selector":"0x01"}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryTransactions", """{"filter":{"selector":"0x1234567"}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryTransactions", """{"filter":{"selector":["a9059cbb"]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryTransactions", """{"fields":{"transactions":["logs"]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryTraces", """{}""", ErrorCodes.MethodNotSupported)]
    [TestCase("eth_queryTransfers", """{}""", ErrorCodes.MethodNotSupported)]
    public async Task Query_rejects_invalid_requests(string method, string request, int code)
    {
        using TestRpcBlockchain chain = await QueryChain();
        using JsonDocument response = JsonDocument.Parse(await RpcTest.TestSerializedRequest(CreateQueryModule(chain), method, JsonDocument.Parse(request).RootElement));
        Assert.That(response.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(code));
    }

    [Test]
    public async Task Query_traces_flatten_stored_frames([Values] bool descending, [Values] bool includeReverted, [Values("eth_queryTraces", "eth_queryTransfers")] string method)
    {
        using TestRpcBlockchain chain = await QueryChain();
        BlockHeader header = chain.BlockTree.FindHeader(1UL)!;
        static ParityTraceAction Call(string callType, Address to, ulong value, string? error, params int[] traceAddress) => new()
        {
            Type = "call",
            CallType = callType,
            From = TestItem.AddressA,
            To = to,
            Value = value,
            Error = error,
            TraceAddress = new(traceAddress),
            Input = new(QuerySelector),
            Result = error is null ? new ParityTraceResult { GasUsed = 1 } : null,
        };
        ParityTraceAction root = Call("call", TestItem.AddressB, 1, null);
        ParityTraceAction failed = Call("call", TestItem.AddressC, 2, "Reverted", 0);
        failed.Subtraces.Add(Call("delegatecall", TestItem.AddressD, 3, null, 0, 0));
        failed.Subtraces.Add(Call("staticcall", TestItem.AddressE, 0, null, 0, 1));
        root.Subtraces.Add(failed);
        ParityTraceAction plain = Call("call", TestItem.AddressF, 0, null, 1);
        plain.Input = new([]);
        root.Subtraces.Add(plain);
        ParityLikeTxTrace trace = new() { TransactionPosition = 0, TransactionHash = TestItem.KeccakA, BlockHash = header.Hash, BlockNumber = header.Number, Action = root };

        JsonNode page = Result(await RpcTest.TestSerializedRequest(CreateQueryModule(chain, new FixedTraceSource(header, trace)), method, new
        {
            fromBlock = "0x1",
            toBlock = "0x1",
            order = descending ? "desc" : "asc",
            filter = new { includeReverted },
            fields = new Dictionary<string, object> { [method == "eth_queryTraces" ? "traces" : "transfers"] = new[] { "type", "to", "input", "reverted", "traceAddress" } }
        }));

        string selector = QuerySelector.ToHexString(true);
        (string Type, Address To, string Input, bool Reverted, int[] TraceAddress)[] frames =
        [
            ("CALL", TestItem.AddressB, selector, false, []),
            ("CALL", TestItem.AddressC, selector, true, [0]),
            ("DELEGATECALL", TestItem.AddressD, selector, true, [0, 0]),
            ("STATICCALL", TestItem.AddressE, selector, true, [0, 1]),
            ("CALL", TestItem.AddressF, "0x", false, [1]),
        ];
        IEnumerable<string> expected = frames
            .Where(f => includeReverted || !f.Reverted)
            .Where(f => method == "eth_queryTraces" || (f.Type == "CALL" && f.To != TestItem.AddressE && f.To != TestItem.AddressF))
            .Select(static f => Canonical(new JsonObject
            {
                ["type"] = f.Type,
                ["to"] = f.To.ToString(),
                ["input"] = f.Input,
                ["reverted"] = f.Reverted,
                ["traceAddress"] = new JsonArray([.. f.TraceAddress.Select(static p => (JsonNode)p)]),
            }));
        if (descending) expected = expected.Reverse();

        Assert.That(page["data"]![method == "eth_queryTraces" ? "traces" : "transfers"]!.AsArray().Select(static f => Canonical(f!)), Is.EqualTo(expected));
    }

    [TestCase("eth_queryTransactions", "transactions", 0)]
    [TestCase("eth_queryLogs", "logs", 0)]
    [TestCase("eth_queryTraces", "traces", 0)]
    [TestCase("eth_queryTransfers", "transfers", 0)]
    [TestCase("eth_queryTransactions", "transactions", 1)]
    [TestCase("eth_queryLogs", "logs", 1)]
    [TestCase("eth_queryTraces", "traces", 1)]
    [TestCase("eth_queryTransfers", "transfers", 1)]
    [TestCase("eth_queryTransactions", "transactions", 2)]
    [TestCase("eth_queryLogs", "logs", 2)]
    [TestCase("eth_queryTraces", "traces", 2)]
    [TestCase("eth_queryTransfers", "transfers", 2)]
    [TestCase("eth_queryTransactions", "transactions", 3)]
    [TestCase("eth_queryLogs", "logs", 3)]
    [TestCase("eth_queryTraces", "traces", 3)]
    [TestCase("eth_queryTransfers", "transfers", 3)]
    [TestCase("eth_queryTransactions", "transactions", 4)]
    [TestCase("eth_queryLogs", "logs", 4)]
    [TestCase("eth_queryTraces", "traces", 4)]
    [TestCase("eth_queryTransfers", "transfers", 4)]
    public async Task Query_requires_receipts_across_the_range_even_without_matches(string method, string primary, int mode)
    {
        using TestRpcBlockchain chain = await QueryChain(mode >= 3);
        ulong tip = chain.BlockTree.Head!.Number;
        IReceiptFinder inner = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
        IReceiptFinder finder = Substitute.For<IReceiptFinder>();
        finder.Get(Arg.Any<Block>()).Returns(call =>
        {
            Block block = call.ArgAt<Block>(0);
            return block.Number == tip - 2 ? System.Array.Empty<TxReceipt>() : inner.Get(block);
        });
        if (mode >= 3)
        {
            ReceiptsRegenerator regenerator = new(null!, chain.SpecProvider, null!, null!, null!, Nethermind.Logging.LimboLogs.Instance);
            finder = new RegeneratingReceiptFinder(finder, chain.ReceiptStorage, chain.BlockFinder, regenerator);
        }
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(new ChainHead(tip, chain.BlockTree.Head.Hash!),
            mode == 0 ? new(true) : new(false, mode is 1 or 3 ? tip - 2 : 0), mode == 2 ? new(true) : new(false, tip - 1), new(false, 0), new(true)));
        IQueryRpcModule module = CreateQueryModule(chain, new FixedTraceSource(chain.BlockTree.Head.Header), receipts: finder, caps: caps);
        Dictionary<string, object> fields = new() { [primary] = "all", ["transactions"] = new[] { "status" } };
        using JsonDocument result = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, method, new
        {
            fromBlock = Hex(tip - 3),
            toBlock = Hex(tip),
            filter = new Dictionary<string, object> { [primary == "logs" ? "address" : "from"] = TestItem.AddressE },
            fields,
        }));
        using (Assert.EnterMultipleScope())
        {
            if (mode >= 3)
            {
                Block missing = chain.BlockFinder.FindBlock(tip - 2)!;
                Assert.Throws<Nethermind.Blockchain.Find.ResourceNotFoundException>(() => finder.Get(missing));
            }
            Assert.That(
                result.RootElement.TryGetProperty("error", out JsonElement error) ? error.GetProperty("code").GetInt32() : (int?)null,
                Is.EqualTo(ErrorCodes.StandardResourceNotFound),
                result.RootElement.GetRawText());
        }
    }

    [Test]
    public async Task Query_rejects_a_page_when_the_tip_is_rewound_during_the_scan()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        ILogFinder inner = chain.Container.Resolve<ILogFinder>();
        ILogFinder finder = Substitute.For<ILogFinder>();
        finder.FindLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (chain.BlockTree.Head!.Number == tip) chain.BlockTree.DeleteChainSlice(tip);
                return inner.FindLogs(call.ArgAt<LogFilter>(0), call.ArgAt<BlockHeader>(1), call.ArgAt<BlockHeader>(2), call.ArgAt<CancellationToken>(3));
            });
        IQueryRpcModule module = CreateQueryModule(chain, logFinder: finder, logIndex: Substitute.For<ILogIndexStorage>());
        using JsonDocument response = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryLogs",
            new { fromBlock = "0x1", toBlock = Hex(tip), target = "0x1" }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.Head!.Number, Is.EqualTo(tip - 1));
            Assert.That(response.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound), response.RootElement.ToString());
        }
    }

    [Test]
    public async Task Query_logs_page_out_of_time_ends_at_the_last_complete_block([Values] bool descending)
    {
        using TestRpcBlockchain chain = await QueryChain();
        (ulong first, ulong to) = QueryRange(chain, descending);
        List<JsonNode> all = [.. Result(await chain.TestEthRpc("eth_getLogs", new Dictionary<string, object?> { ["fromBlock"] = Hex(System.Math.Min(first, to)), ["toBlock"] = Hex(System.Math.Max(first, to)) })).AsArray().Select(static l => l!)];
        if (descending) all.Reverse();
        ulong from = Number(all[0]["blockNumber"]!);
        List<JsonNode> expected = [.. all.Where(l => Number(l["blockNumber"]!) == from)];
        ILogFinder finder = new SlowLogFinder(chain.Container.Resolve<ILogFinder>(), descending ? from - 1 : from + 1);
        IQueryRpcModule module = CreateQueryModule(chain, logFinder: finder, rpcConfig: new JsonRpcConfig { Timeout = 200 });

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs",
            new Dictionary<string, object?> { ["fromBlock"] = Hex(from), ["toBlock"] = Hex(to), ["order"] = descending ? "desc" : "asc" }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected, Is.Not.Empty);
            Assert.That(page["data"]!["logs"]!.AsArray().Select(static l => Canonical(l!)), Is.EqualTo(expected.Select(Canonical)));
            Assert.That(Number(page["cursorBlock"]!["number"]!), Is.EqualTo(from));
        }
    }

    [Test]
    public async Task Query_logs_descending_mid_window_cancel_returns_completed_blocks()
    {
        using TestRpcBlockchain chain = await QueryChain();
        (ulong from, ulong to) = QueryRange(chain, descending: true);
        ILogFinder inner = chain.Container.Resolve<ILogFinder>();
        ILogFinder finder = new MidWindowCancelLogFinder(inner, from - 1);
        IQueryRpcModule module = CreateQueryModule(chain, logFinder: finder, rpcConfig: new JsonRpcConfig { Timeout = 200 });

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs",
            new Dictionary<string, object?> { ["fromBlock"] = Hex(from), ["toBlock"] = Hex(to), ["order"] = "desc" }));

        Assert.That(Number(page["cursorBlock"]!["number"]!), Is.EqualTo(from));
    }

    [Test]
    public async Task Query_partial_fields_match_full_selection()
    {
        using TestRpcBlockchain chain = await QueryChain();
        IQueryRpcModule module = CreateQueryModule(chain);
        (ulong from, ulong to) = QueryRange(chain, descending: false);

        async Task Check(string method, string primary, string[][] subsets)
        {
            List<JsonNode> full = await QueryAll(module, method, primary, false, 1000, from, to, null);
            Assert.That(full, Is.Not.Empty);
            foreach (string[] subset in subsets)
            {
                Dictionary<string, object?> req = new()
                {
                    ["fromBlock"] = Hex(from),
                    ["toBlock"] = Hex(to),
                    ["target"] = "0x3e8",
                    ["fields"] = new Dictionary<string, object?> { [primary] = subset },
                };
                JsonNode page = Result(await RpcTest.TestSerializedRequest(module, method, req));
                List<string> got = [.. page["data"]![primary]!.AsArray().Select(static n => Canonical(n!))];
                List<string> expected = [.. full.Select(item =>
                {
                    JsonObject obj = [];
                    foreach (string k in subset)
                    {
                        if (item.AsObject().TryGetPropertyValue(k, out JsonNode? v)) obj[k] = v?.DeepClone();
                    }
                    return Canonical(obj);
                })];
                Assert.That(got, Is.EqualTo(expected));
            }
        }

        await Check("eth_queryBlocks", "blocks", [["number", "hash", "miner", "timestamp"], ["number", "hash", "size"]]);
        await Check("eth_queryLogs", "logs", [["blockNumber", "transactionIndex", "transactionHash", "topics"], ["address", "data", "logIndex", "removed"]]);
        await Check("eth_queryTransactions", "transactions", [["hash", "from", "to", "status"], ["blockNumber", "transactionIndex", "logsBloom"]]);
    }

    /// <summary>Reads logs like <paramref name="inner"/>, except that a range holding block <paramref name="slow"/> runs until the query is out of time.</summary>
    private sealed class SlowLogFinder(ILogFinder inner, ulong slow) : ILogFinder
    {
        public IEnumerable<FilterLog> FindLogs(LogFilter filter, CancellationToken cancellationToken = default) => inner.FindLogs(filter, cancellationToken);

        public IEnumerable<FilterLog> FindLogs(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, CancellationToken cancellationToken = default)
        {
            if (fromBlock.Number <= slow && slow <= toBlock.Number)
            {
                Assert.That(cancellationToken.WaitHandle.WaitOne(System.TimeSpan.FromSeconds(30)), "the query budget never ran out");
                cancellationToken.ThrowIfCancellationRequested();
            }

            return inner.FindLogs(filter, fromBlock, toBlock, cancellationToken);
        }
    }

    private sealed class MidWindowCancelLogFinder(ILogFinder inner, ulong failBlock) : ILogFinder
    {
        public IEnumerable<FilterLog> FindLogs(LogFilter filter, CancellationToken cancellationToken = default) => inner.FindLogs(filter, cancellationToken);

        public IEnumerable<FilterLog> FindLogs(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, CancellationToken cancellationToken = default)
        {
            foreach (FilterLog log in inner.FindLogs(filter, fromBlock, toBlock, cancellationToken))
            {
                yield return log;
                if (fromBlock.Number <= failBlock && failBlock <= toBlock.Number)
                {
                    Assert.That(cancellationToken.WaitHandle.WaitOne(System.TimeSpan.FromSeconds(30)), "the query budget never ran out");
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
    }

    private sealed class FixedTraceSource(BlockHeader header, params ParityLikeTxTrace[] traces) : IStoredTraceSource
    {
        public IEnumerable<(BlockHeader Header, IReadOnlyList<ParityLikeTxTrace> Traces)> Read(ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken) =>
            [(header, traces)];
    }

    /// <summary>
    /// Builds blocks with log-emitting creations, selector calls and value transfers from two senders, a block with more
    /// logs than the smallest targets, and an empty block.
    /// </summary>
    private static async Task<TestRpcBlockchain> QueryChain(bool early = false)
    {
        TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithConfig(new JsonRpcConfig { Timeout = -1 }).Build(early ? new TestSpecProvider(SpuriousDragon.Instance) : null);
        for (int block = 0; block < 6; block++)
        {
            ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            ulong nonceB = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
            List<Transaction> transactions = [];
            if (block != 4)
            {
                transactions.Add(Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonceA).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject);
                transactions.Add(Build.A.Transaction.WithTo(TestItem.AddressC).WithData(block % 2 == 0 ? [.. QuerySelector, 1] : new byte[] { 1, 2 }).WithValue(1).WithNonce(nonceB)
                    .WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyB).TestObject);
            }

            if (block == 1)
                transactions.Add(Build.A.Transaction.WithTo(TestItem.AddressD).WithData(QuerySelector).WithNonce(nonceA + 1).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject);

            if (block == 2)
                transactions.Add(Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonceA + 1).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject);

            await chain.AddBlock([.. transactions]);
        }

        return chain;
    }

    private static IQueryRpcModule CreateQueryModule(TestRpcBlockchain chain, IStoredTraceSource? traces = null, ILogFinder? logFinder = null, IJsonRpcConfig? rpcConfig = null, ILogIndexStorage? logIndex = null, IReceiptFinder? receipts = null, IEthCapabilitiesProvider? caps = null) => new QueryRpcModule(
        chain.BlockFinder,
        chain.Bridge,
        receipts ?? chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey),
        logFinder ?? chain.Container.Resolve<ILogFinder>(),
        chain.Container.Resolve<FilterStore>(),
        chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
        chain.SpecProvider,
        rpcConfig ?? chain.RpcConfig,
        logIndex ?? chain.Container.Resolve<ILogIndexStorage>(),
        traces,
        caps);

    private static (ulong From, ulong To) QueryRange(TestRpcBlockchain chain, bool descending) =>
        descending ? (chain.BlockTree.Head!.Number, 1UL) : (1UL, chain.BlockTree.Head!.Number);

    private static IEnumerable<ulong> QueryBlockNumbers(ulong from, ulong to)
    {
        for (ulong number = from; ; number = from <= to ? number + 1 : number - 1)
        {
            yield return number;
            if (number == to) yield break;
        }
    }

    /// <summary>Follows <c>cursorBlock</c> through every page of a query, checking that no block is split across pages.</summary>
    private static async Task<List<JsonNode>> QueryAll(IQueryRpcModule module, string method, string primary, bool descending, int target, ulong from, ulong to, JsonElement? filter)
    {
        List<JsonNode> objects = [];
        for (ulong start = from; ;)
        {
            Dictionary<string, object?> request = new() { ["fromBlock"] = Hex(start), ["toBlock"] = Hex(to), ["order"] = descending ? "desc" : "asc", ["target"] = Hex((ulong)target) };
            if (filter is not null) request["filter"] = filter;

            JsonNode page = Result(await RpcTest.TestSerializedRequest(module, method, request));
            ulong cursor = Number(page["cursorBlock"]!["number"]!);
            foreach (JsonNode? item in page["data"]![primary]!.AsArray())
            {
                ulong block = Number(item![primary == "blocks" ? "number" : "blockNumber"]!);
                Assert.That(descending ? block >= cursor && block <= start : block <= cursor && block >= start, $"block {block} outside page {start}..{cursor}");
                objects.Add(item.DeepClone());
            }

            if (cursor == to) return objects;
            start = descending ? cursor - 1 : cursor + 1;
        }
    }

    private static HashSet<string>? Addresses(JsonElement filter, string name) =>
        !filter.TryGetProperty(name, out JsonElement value) ? null
            : value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Select(static a => a.GetString()!.ToLowerInvariant())]
            : [value.GetString()!.ToLowerInvariant()];

    private static JsonNode Result(string response)
    {
        JsonNode json = JsonNode.Parse(response)!;
        Assert.That(json["error"], Is.Null, response);
        return json["result"]!;
    }

    private static string Hex(ulong number) => number.ToHexString(true);

    private static ulong Number(JsonNode quantity) => System.Convert.ToUInt64(quantity.GetValue<string>()[2..], 16);

    /// <summary>Serializes JSON with object properties sorted, so equal objects compare equal whatever their property order.</summary>
    private static string Canonical(JsonNode node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o.OrderBy(static p => p.Key, System.StringComparer.Ordinal).Select(static p => JsonSerializer.Serialize(p.Key) + ":" + (p.Value is null ? "null" : Canonical(p.Value)))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(static v => v is null ? "null" : Canonical(v))) + "]",
        _ => node.ToJsonString(),
    };
}
