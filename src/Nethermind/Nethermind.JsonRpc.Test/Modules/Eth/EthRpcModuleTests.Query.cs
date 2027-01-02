// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Receipts;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Find;
using Nethermind.Int256;
using Nethermind.Db.LogIndex;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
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
    [TestCase("eth_queryLogs", """{"toBlock":"0x0111111111111111111111111111111111111111111111111111111111111111"}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"toBlock":"0x1111111111111111111111111111111111111111111111111111111111111111"}""", ErrorCodes.StandardResourceNotFound)]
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
    [TestCase("eth_queryTransactions", """{"fields":{"transactions":["data"]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryTransactions", """{"fields":{"transactions":["frameReceipts"]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryTransactions", """{"fields":{"transactions":["blobs"]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryTransactions", """{"fields":{"transactions":["commitments"]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryTransactions", """{"fields":{"transactions":["proofs"]}}""", ErrorCodes.InvalidParams)]
    [TestCase("eth_queryLogs", """{"fields":{"logs":["logIndex"],"transactions":["blobs"]}}""", ErrorCodes.InvalidParams)]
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
            finder = new RegeneratingReceiptFinder(finder, chain.BlockFinder, regenerator);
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

    [Test]
    public async Task Query_rejects_mixed_branch_when_reorg_changes_canonical_chain_during_scan()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        long beforeVersion = chain.BlockTree.CanonicalChainVersion;

        // Forward block appends leave CanonicalChainVersion unchanged.
        await chain.AddBlock();
        Assert.That(chain.BlockTree.CanonicalChainVersion, Is.EqualTo(beforeVersion));

        // Simulate an in-flight ascending reorg at the moment the query scans: CanonicalChainVersion bumps even if endpoint IsMainChain checks still return true.
        int versionCalls = 0;
        IBlockFinder wrapped = new VersionChangingBlockFinder(chain.BlockFinder, () => ++versionCalls == 1 ? 0L : 2L);

        IQueryRpcModule module = CreateQueryModule(chain, blockFinder: wrapped);
        using JsonDocument midReorg = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks",
            new { fromBlock = "0x1", toBlock = Hex(tip), fields = new { blocks = new[] { "number", "hash" } } }));
        Assert.That(midReorg.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));

        // Also verify real BlockTree bumps CanonicalChainVersion on canonical replacement (reorg).
        Block parent = chain.BlockTree.FindBlock(tip - 1)!;
        Block replacement = Build.A.Block.WithParent(parent).WithNonce(999).WithBloom(Bloom.Empty).WithExtraData([1, 2, 3]).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.SuggestBlock(replacement, BlockTreeSuggestOptions.None), Is.EqualTo(AddBlockResult.Added));
            Assert.That(chain.BlockTree.TryUpdateMainChain(replacement.Header, true, forceUpdateHeadBlock: true, replacement), Is.True);
            Assert.That(chain.BlockTree.CanonicalChainVersion, Is.GreaterThan(beforeVersion));
        }

        // An IBlockFinder that does not override CanonicalChainVersion defaults to -1 (unknown),
        // so the reorg guard fails closed instead of trusting it.
        IBlockFinder untrustedFinder = new DefaultVersionBlockFinder(chain.BlockTree);
        Assert.That(untrustedFinder.CanonicalChainVersion, Is.EqualTo(-1L));
        IQueryRpcModule untrustedModule = CreateQueryModule(chain, blockFinder: untrustedFinder);
        using JsonDocument untrustedResp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(untrustedModule, "eth_queryBlocks",
            new { fromBlock = "0x1", toBlock = "0x1", fields = new { blocks = new[] { "number" } } }));
        Assert.That(untrustedResp.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
    }

    private sealed class DefaultVersionBlockFinder(IBlockFinder inner) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => inner.GetLowestBlock();
    }

    private sealed class VersionChangingBlockFinder(IBlockFinder inner, System.Func<long> version) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public long CanonicalChainVersion => version();
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => true;
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => true;
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => inner.GetLowestBlock();
    }

    [Test]
    public async Task Query_logs_ascending_found_logs_stops_at_target_without_scanning_remainder()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        // Start with an empty block followed by two consecutive matching blocks so ScanLogs's first 1-block window
        // covers the empty block and its widened second window contains BOTH matching hits.
        await chain.AddBlock();
        ulong emptyBlock = chain.BlockTree.Head!.Number;
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction tx1 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonce++).WithGasLimit(200_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(tx1);
        ulong firstHitBlock = chain.BlockTree.Head!.Number;
        Transaction tx2 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonce++).WithGasLimit(200_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(tx2);
        ulong secondHitBlock = chain.BlockTree.Head!.Number;

        IReceiptFinder innerReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
        HashSet<ulong> receiptReadBlocks = [];
        IReceiptFinder trackingReceipts = new RecordingReceiptFinder(innerReceipts, bn => receiptReadBlocks.Add(bn));

        ILogFinder productionLogFinder = new LogFinder(
            chain.BlockFinder,
            trackingReceipts,
            chain.ReceiptStorage,
            Nethermind.Logging.LimboLogs.Instance,
            chain.Container.Resolve<IReceiptsRecovery>(),
            chain.SpecProvider,
            NullBlockTimestampMsProvider.Instance);
        List<(ulong From, ulong To)> observedWindows = [];
        ILogFinder windowRecordingLogFinder = new WindowRecordingLogFinder(productionLogFinder, (lo, hi) => observedWindows.Add((lo, hi)));

        ILogIndexStorage index = Substitute.For<ILogIndexStorage>();
        index.MinBlockNumber.Returns((int)emptyBlock);
        index.MaxBlockNumber.Returns((int)secondHitBlock);
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(new ChainHead(secondHitBlock, chain.BlockTree.Head.Hash!),
            new(true), new(false, 0), new(false, 0), new(true)));

        // Window 1 covers [emptyBlock..emptyBlock]; window 2 covers [firstHitBlock..secondHitBlock].
        // Yielding per FoundLogs chunk must stop at firstHitBlock (target=1) without ever reading secondHitBlock's receipts.
        IQueryRpcModule module = CreateQueryModule(chain, logFinder: windowRecordingLogFinder, logIndex: index, caps: caps);
        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = Hex(emptyBlock),
            toBlock = Hex(secondHitBlock),
            target = "0x1",
            filter = new { topics = new object?[] { QueryTopic } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(observedWindows, Has.Some.Matches<(ulong From, ulong To)>(w => w.From <= firstHitBlock && w.To >= secondHitBlock),
                "second window must contain both matching hits");
            Assert.That(Number(page["cursorBlock"]!["number"]!), Is.EqualTo(firstHitBlock));
            Assert.That(page["data"]!["logs"]!.AsArray(), Is.Not.Empty);
            Assert.That(receiptReadBlocks, Does.Contain(firstHitBlock));
            Assert.That(receiptReadBlocks, Does.Not.Contain(secondHitBlock),
                "receipt iterator must not read ahead into secondHitBlock once firstHitBlock satisfies target");
        }
    }

    private sealed class RecordingReceiptFinder(IReceiptFinder inner, System.Action<ulong> onRead) : IReceiptFinder
    {
        public Hash256? FindBlockHash(Hash256 txHash) => inner.FindBlockHash(txHash);
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true)
        {
            onRead(block.Number);
            return inner.Get(block, recover, recoverSender);
        }
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => inner.Get(blockHash, recover);
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            onRead(blockNumber);
            return inner.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);
        }
    }

    private sealed class WindowRecordingLogFinder(ILogFinder inner, System.Action<ulong, ulong> onWindow) : ILogFinder
    {
        public IEnumerable<FilterLog> FindLogs(LogFilter filter, CancellationToken cancellationToken = default) => inner.FindLogs(filter, cancellationToken);
        public IEnumerable<FilterLog> FindLogs(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, CancellationToken cancellationToken = default)
        {
            onWindow(fromBlock.Number, toBlock.Number);
            return inner.FindLogs(filter, fromBlock, toBlock, cancellationToken);
        }
    }

    private sealed class DelayingReceiptFinder(IReceiptFinder inner, ulong slowFromBlock, int delayMs) : IReceiptFinder
    {
        public Hash256? FindBlockHash(Hash256 txHash) => inner.FindBlockHash(txHash);
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true)
        {
            if (block.Number >= slowFromBlock) Thread.Sleep(delayMs);
            return inner.Get(block, recover, recoverSender);
        }
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => inner.Get(blockHash, recover);
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            if (blockNumber >= slowFromBlock) Thread.Sleep(delayMs);
            return inner.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);
        }
    }

    private sealed class DelayingReceiptStorage(IReceiptStorage inner, ulong slowFromBlock, int delayMs) : IReceiptStorage
    {
        public Hash256? FindBlockHash(Hash256 txHash) => inner.FindBlockHash(txHash);
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true)
        {
            if (block.Number >= slowFromBlock) Thread.Sleep(delayMs);
            return inner.Get(block, recover, recoverSender);
        }
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => inner.Get(blockHash, recover);
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            if (blockNumber >= slowFromBlock) Thread.Sleep(delayMs);
            return inner.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);
        }
        public void Insert(Block block, TxReceipt[]? txReceipts, bool ensureCanonical, WriteFlags writeFlags = WriteFlags.None, ulong? lastBlockNumber = null) =>
            inner.Insert(block, txReceipts, ensureCanonical, writeFlags, lastBlockNumber);
        public void Insert(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec, bool ensureCanonical, WriteFlags writeFlags = WriteFlags.None, ulong? lastBlockNumber = null) =>
            inner.Insert(block, txReceipts, spec, ensureCanonical, writeFlags, lastBlockNumber);
        public bool HasBlock(ulong blockNumber, Hash256 hash) => inner.HasBlock(blockNumber, hash);
        public void Flush() => inner.Flush();
        public void RemoveReceipts(Block block) => inner.RemoveReceipts(block);
        public long RemovalVersion => inner.RemovalVersion;
        public event System.EventHandler<BlockReplacementEventArgs>? NewCanonicalReceipts { add => inner.NewCanonicalReceipts += value; remove => inner.NewCanonicalReceipts -= value; }
        public event System.EventHandler<ReceiptsEventArgs>? ReceiptsInserted { add => inner.ReceiptsInserted += value; remove => inner.ReceiptsInserted -= value; }
    }

    [Test]
    public async Task Query_blocks_header_only_rejects_interior_header_gap([Values] bool descending)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithConfig(new JsonRpcConfig { Timeout = -1 }).Build();
        // Insert an upper header at height 5 marked canonical while heights 1..4 are missing (fast header sync scenario).
        BlockHeader upper = Build.A.BlockHeader.WithNumber(5).WithParentHash(TestItem.KeccakA).TestObject;
        chain.BlockTree.BulkInsertHeader([upper], new UInt256?[] { UInt256.One });

        IQueryRpcModule module = CreateQueryModule(chain);
        using JsonDocument response = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = descending ? "0x5" : "0x0",
            toBlock = descending ? "0x0" : "0x5",
            order = descending ? "desc" : "asc",
            target = "0x1",
            fields = new { blocks = new[] { "number" } },
        }));

        Assert.That(response.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
    }

    [Test]
    public async Task Query_transactions_with_null_receipt_storage_rejects_nonmatching_filter()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        // EthCapabilitiesProvider reports Receipts available when FastSync=false even if StoreReceipts=false installed NullReceiptStorage.
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(new ChainHead(tip, chain.BlockTree.Head.Hash!),
            new(true), new(false, 0), new(false, 0), new(true)));

        IQueryRpcModule module = CreateQueryModule(chain,
            receipts: NullReceiptStorage.Instance,
            caps: caps,
            receiptConfig: new ReceiptConfig { StoreReceipts = false });

        using JsonDocument nonMatching = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x1",
            toBlock = Hex(tip),
            filter = new { from = TestItem.AddressE },
            fields = new { transactions = new[] { "status" } },
        }));

        Assert.That(nonMatching.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
    }

    [Test]
    public async Task Query_pre_byzantium_transaction_status_uses_authoritative_outcome_or_fails()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { Timeout = -1 })
            .Build(new TestSpecProvider(SpuriousDragon.Instance));

        // Deploy a contract that always halts with INVALID (0xfe) so tx 1 fails while tx 0 is a successful 0-log transfer.
        byte[] deployBad = Prepare.EvmCode
            .PushData(new byte[] { 0xfe }).PushData(0).Op(Instruction.MSTORE8)
            .PushData(1).PushData(0).Op(Instruction.RETURN).Done;
        ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        await chain.AddBlock(Build.A.Transaction.WithCode(deployBad).WithNonce(nonceA).WithGasLimit(500_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject);
        Address badContract = ContractAddress.From(TestItem.AddressA, nonceA);

        Transaction okZeroLogTx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonceA + 1).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction failedTx = Build.A.Transaction.WithTo(badContract).WithNonce(nonceA + 2).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(okZeroLogTx, failedTx);
        Block block = chain.BlockTree.Head!;

        // Ensure pre-Byzantium receipt preserves PostTransactionState so ReceiptForRpc leaves Status null.
        TxReceipt[] receipts = chain.ReceiptStorage.Get(block);
        Assert.That(receipts, Has.Length.EqualTo(2));
        Assert.That(receipts[0].PostTransactionState, Is.Not.Null);

        // Without authoritative trace source: selecting status fails with -32001 (never returns {}).
        IQueryRpcModule noTraces = CreateQueryModule(chain);
        using JsonDocument failStatus = JsonDocument.Parse(await RpcTest.TestSerializedRequest(noTraces, "eth_queryTransactions", new
        {
            fromBlock = Hex(block.Number),
            toBlock = Hex(block.Number),
            fields = new { transactions = new[] { "status" } },
        }));
        Assert.That(failStatus.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));

        // Without status selected: query succeeds on pre-Byzantium blocks.
        JsonNode withoutStatus = Result(await RpcTest.TestSerializedRequest(noTraces, "eth_queryTransactions", new
        {
            fromBlock = Hex(block.Number),
            toBlock = Hex(block.Number),
            fields = new { transactions = new[] { "hash", "gasUsed" } },
        }));
        Assert.That(withoutStatus["data"]!["transactions"]!.AsArray(), Has.Count.EqualTo(2));

        // With authoritative trace outcomes: 0-log success returns 0x1, failed call returns 0x0.
        ParityLikeTxTrace okTrace = new()
        {
            BlockHash = block.Hash,
            BlockNumber = block.Number,
            TransactionHash = okZeroLogTx.Hash,
            TransactionPosition = 0,
            Action = new ParityTraceAction { Type = "call", CallType = "call", From = TestItem.AddressA, To = TestItem.AddressC, Error = null }
        };
        ParityLikeTxTrace failTrace = new()
        {
            BlockHash = block.Hash,
            BlockNumber = block.Number,
            TransactionHash = failedTx.Hash,
            TransactionPosition = 1,
            Action = new ParityTraceAction { Type = "call", CallType = "call", From = TestItem.AddressA, To = badContract, Error = "Bad instruction" }
        };
        IQueryRpcModule withTraces = CreateQueryModule(chain, traces: new FixedTraceSource(block.Header, okTrace, failTrace));
        JsonNode withStatus = Result(await RpcTest.TestSerializedRequest(withTraces, "eth_queryTransactions", new
        {
            fromBlock = Hex(block.Number),
            toBlock = Hex(block.Number),
            fields = new { transactions = new[] { "transactionIndex", "status" } },
        }));
        JsonArray txs = withStatus["data"]!["transactions"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txs, Has.Count.EqualTo(2));
            Assert.That(txs[0]!["status"]?.GetValue<string>(), Is.EqualTo("0x1"));
            Assert.That(txs[1]!["status"]?.GetValue<string>(), Is.EqualTo("0x0"));
        }
    }

    [Test]
    public async Task Query_logs_eip8116_enforces_block_wide_log_index_and_ordering([Values] bool descending, [Values] bool filtered)
    {
        OverridableReleaseSpec eip8116Spec = new(Prague.Instance) { IsEip8116Enabled = true };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { Timeout = -1 })
            .Build(new TestSpecProvider(eip8116Spec));

        ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        ulong nonceB = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
        // Two transactions in the same block, each emitting 2 logs (4 logs total in the block).
        Transaction tx0 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonceA).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction tx1 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonceB).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        await chain.AddBlock(tx0, tx1);
        ulong blockNum = chain.BlockTree.Head!.Number;
        Address contract1 = ContractAddress.From(TestItem.AddressB, nonceB);

        // Confirm eth_getLogs emits receipt-local indexes (0, 1, 0, 1) under EIP-8116.
        JsonArray getLogs = Result(await chain.TestEthRpc("eth_getLogs", new { fromBlock = Hex(blockNum), toBlock = Hex(blockNum) })).AsArray();
        Assert.That(getLogs.Select(static l => Number(l!["logIndex"]!)), Is.EqualTo(new ulong[] { 0, 1, 0, 1 }));

        // MIP-16 eth_queryLogs must emit block-wide logIndex (counting preceding tx logs even when filtered out) sorted by (blockNumber, logIndex).
        Dictionary<string, object?> req = new()
        {
            ["fromBlock"] = Hex(blockNum),
            ["toBlock"] = Hex(blockNum),
            ["order"] = descending ? "desc" : "asc",
        };
        if (filtered) req["filter"] = new { address = contract1 };

        JsonNode page = Result(await RpcTest.TestSerializedRequest(CreateQueryModule(chain), "eth_queryLogs", req));
        ulong[] expected = filtered
            ? (descending ? [3, 2] : [2, 3])
            : (descending ? [3, 2, 1, 0] : [0, 1, 2, 3]);
        Assert.That(page["data"]!["logs"]!.AsArray().Select(static l => Number(l!["logIndex"]!)), Is.EqualTo(expected));
    }

    [Test]
    public async Task Query_transactions_excludes_frame_receipts_on_all_selection()
    {
        OverridableReleaseSpec frameSpec = new(Bogota.Instance) { IsEip8141Enabled = true };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { Timeout = -1 })
            .Build(new TestSpecProvider(frameSpec));

        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1)
            .WithNonce(chain.ReadOnlyState.GetNonce(TestItem.AddressA))
            .WithGasLimit(100_000).WithGasPrice(20.GWei)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(tx);
        Block block = chain.BlockTree.Head!;

        // Supply a receipt shaped like a FrameTx receipt carrying frameReceipts with embedded logs.
        TxReceipt frameReceipt = new()
        {
            TxType = TxType.FrameTx,
            TxHash = tx.Hash,
            Index = 0,
            BlockHash = block.Hash,
            BlockNumber = block.Number,
            Sender = tx.SenderAddress,
            Recipient = tx.To,
            StatusCode = StatusCode.Success,
            GasUsed = 21_000,
            GasUsedTotal = 21_000,
            Payer = tx.SenderAddress,
            Logs = [new LogEntry(TestItem.AddressC, [0x01], [QueryTopic])],
            FrameReceipts = [new TxFrameReceipt(TxFrameReceipt.StatusSuccess, 21_000, 0, [new LogEntry(TestItem.AddressC, [0x01], [QueryTopic])])],
        };
        IReceiptFinder finder = Substitute.For<IReceiptFinder>();
        finder.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns([frameReceipt]);

        JsonNode page = Result(await RpcTest.TestSerializedRequest(CreateQueryModule(chain, receipts: finder), "eth_queryTransactions", new
        {
            fromBlock = Hex(block.Number),
            toBlock = Hex(block.Number),
            fields = new { transactions = "all" },
        }));

        JsonObject txObj = page["data"]!["transactions"]!.AsArray()[0]!.AsObject();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txObj.ContainsKey("logs"), Is.False);
            Assert.That(txObj.ContainsKey("frameReceipts"), Is.False);
        }
    }

    [Test]
    public async Task Query_rpc_methods_are_not_sharable_and_respect_bounded_pool()
    {
        MethodInfo[] methods = typeof(IQueryRpcModule).GetMethods();
        Assert.That(methods, Has.Length.EqualTo(5));
        foreach (MethodInfo method in methods)
        {
            JsonRpcMethodAttribute? attr = method.GetCustomAttribute<JsonRpcMethodAttribute>();
            Assert.That(attr, Is.Not.Null, method.Name);
            Assert.That(attr!.IsSharable, Is.False, $"{method.Name} must use the bounded exclusive pool path");
        }

        IRpcModuleFactory<IQueryRpcModule> factory = Substitute.For<IRpcModuleFactory<IQueryRpcModule>>();
        factory.Create().Returns(_ => Substitute.For<IQueryRpcModule>());
        BoundedModulePool<IQueryRpcModule> pool = new(factory, exclusiveCapacity: 1, timeout: 50);

        IQueryRpcModule first = await pool.GetModule(canBeShared: false);
        try
        {
            Assert.That(async () => await pool.GetModule(canBeShared: false), Throws.InstanceOf<ModuleRentalTimeoutException>());
        }
        finally
        {
            pool.ReturnModule(first);
        }
    }

    [Test]
    public async Task Query_budget_expiry_during_availability_check_returns_limit_exceeded()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        IReceiptFinder innerReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
        IReceiptFinder slowReceipts = new DelayingReceiptFinder(innerReceipts, slowFromBlock: 1, delayMs: 250);
        IQueryRpcModule module = CreateQueryModule(
            chain,
            receipts: slowReceipts,
            rpcConfig: new JsonRpcConfig { Timeout = 80 },
            caps: null);

        using JsonDocument response = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x1",
            toBlock = Hex(tip),
            fields = new { transactions = new[] { "hash", "status" } },
        }));

        Assert.That(response.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded), response.RootElement.ToString());
    }

    [Test]
    public async Task Query_budget_expiry_during_transaction_join_returns_partial_page_or_limit_exceeded()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        JsonArray allLogs = Result(await chain.TestEthRpc("eth_getLogs", new { fromBlock = "0x1", toBlock = Hex(tip) })).AsArray();
        List<ulong> logBlocks = [.. allLogs.Select(static l => Number(l!["blockNumber"]!)).Distinct().Order()];
        Assert.That(logBlocks.Count, Is.GreaterThanOrEqualTo(2));
        ulong firstBlock = logBlocks[0];
        ulong secondBlock = logBlocks[1];

        IReceiptStorage slowSecondJoinReceipts = new DelayingReceiptStorage(chain.ReceiptStorage, slowFromBlock: secondBlock, delayMs: 300);
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(new ChainHead(tip, chain.BlockTree.Head.Hash!),
            new(true), new(false, 0), new(false, 0), new(true)));

        // Fast LogFinder (real receipts) scans logs, while transaction join uses slowSecondJoinReceipts:
        // block firstBlock completes with its joined transactions, then secondBlock's join hits the budget.
        IQueryRpcModule module = CreateQueryModule(
            chain,
            receipts: slowSecondJoinReceipts,
            logFinder: chain.Container.Resolve<ILogFinder>(),
            rpcConfig: new JsonRpcConfig { Timeout = 160 },
            caps: caps);

        JsonNode partial = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = Hex(firstBlock),
            toBlock = Hex(secondBlock),
            fields = new
            {
                logs = new[] { "blockNumber", "transactionIndex", "logIndex" },
                transactions = new[] { "blockNumber", "transactionIndex", "gasUsed" },
            },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Number(partial["cursorBlock"]!["number"]!), Is.LessThan(secondBlock));
            Assert.That(Number(partial["cursorBlock"]!["number"]!), Is.GreaterThanOrEqualTo(firstBlock));
            Assert.That(partial["data"]!["logs"]!.AsArray().Select(static l => Number(l!["blockNumber"]!)), Is.All.EqualTo(firstBlock));
            Assert.That(partial["data"]!["transactions"]!.AsArray(), Is.Not.Empty);
            Assert.That(partial["data"]!["transactions"]!.AsArray().Select(static t => Number(t!["blockNumber"]!)), Is.All.EqualTo(firstBlock));
        }

        // When fromBlock itself exceeds the budget during its transaction join, return -32005 (not -32016).
        using JsonDocument firstBlockTimeout = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = Hex(secondBlock),
            toBlock = Hex(secondBlock),
            fields = new
            {
                logs = new[] { "blockNumber", "transactionIndex", "logIndex" },
                transactions = new[] { "blockNumber", "transactionIndex", "gasUsed" },
            },
        }));

        Assert.That(firstBlockTimeout.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded), firstBlockTimeout.RootElement.ToString());
    }

    [Test]
    public async Task Query_logs_ascending_with_log_index_and_empty_from_block_returns_cursor_on_budget_expiry([Values] bool filtered)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { Timeout = -1 })
            .Build();
        await chain.AddBlock();
        await chain.AddBlock();
        await chain.AddBlock();
        ulong tip = chain.BlockTree.Head!.Number;
        Assert.That(tip, Is.GreaterThanOrEqualTo(3UL));

        ILogIndexStorage index = Substitute.For<ILogIndexStorage>();
        index.MinBlockNumber.Returns(1);
        index.MaxBlockNumber.Returns((int)tip);
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(new ChainHead(tip, chain.BlockTree.Head.Hash!),
            new(true), new(false, 0), new(false, 0), new(true)));

        // Block 1 has no logs; block 2 stalls past the page budget. Even with LogIndex covering 1..tip,
        // both unfiltered (linear fallback) and filtered ascending queries must report progress for block 1
        // and return a zero-log page with cursorBlock = 1 instead of -32005.
        ILogFinder finder = new SlowLogFinder(chain.Container.Resolve<ILogFinder>(), slow: 2);
        IQueryRpcModule module = CreateQueryModule(
            chain,
            logFinder: finder,
            logIndex: index,
            rpcConfig: new JsonRpcConfig { Timeout = 160 },
            caps: caps);

        Dictionary<string, object?> req = new()
        {
            ["fromBlock"] = "0x1",
            ["toBlock"] = Hex(tip),
        };
        if (filtered)
        {
            req["filter"] = new { address = TestItem.AddressF.ToString(true, false) };
        }

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", req));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(page["data"]!["logs"]!.AsArray(), Is.Empty);
            Assert.That(Number(page["cursorBlock"]!["number"]!), Is.EqualTo(1UL));
        }
    }

    [Test]
    public async Task Query_response_byte_budget_stops_at_previous_block_or_returns_limit_exceeded()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        QueryRpcModule impl = (QueryRpcModule)CreateQueryModule(chain);
        IQueryRpcModule module = impl;

        // Fit block 1..2 (each ~1 KB of tx objects), stop before the entire range finishes.
        impl.MaxResponseBytes = 2500;
        JsonNode partial = Result(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x1",
            toBlock = Hex(tip),
            fields = new { transactions = "all" },
        }));
        Assert.That(Number(partial["cursorBlock"]!["number"]!), Is.LessThan(tip));

        // When fromBlock alone exceeds MaxResponseBytes, return -32005.
        impl.MaxResponseBytes = 100;
        using JsonDocument tooSmall = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x4",
            toBlock = Hex(tip),
            fields = new { transactions = "all" },
        }));
        Assert.That(tooSmall.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded));
    }

    [Test]
    public async Task Query_omitted_descending_endpoint_resolves_to_genesis_not_lowest_served()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        // Simulate a node whose LowestServedBlock (EarliestBlockNumber) is > 0 while headers exist back to genesis.
        IBlockFinder finder = new LowestServedBlockFinder(chain.BlockTree, earliestBlock: 3UL);
        IQueryRpcModule module = CreateQueryModule(chain, blockFinder: finder);

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            order = "desc",
            target = "0x1",
            fields = new { blocks = new[] { "number" } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Number(page["fromBlock"]!["number"]!), Is.EqualTo(tip));
            Assert.That(Number(page["toBlock"]!["number"]!), Is.EqualTo(0UL));
            Assert.That(Number(page["cursorBlock"]!["number"]!), Is.EqualTo(tip));
        }
    }

    [Test]
    public async Task Query_identical_latest_bounds_resolve_head_once()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong prevTip = chain.BlockTree.Head!.Number - 1;
        Block prevBlock = chain.BlockTree.FindBlock(prevTip)!;
        Block curBlock = chain.BlockTree.Head!;
        int headReads = 0;
        // SearchForHeader(Latest) reads Head twice internally (null-check + Header); if fromBlock and toBlock each
        // resolved Latest separately, the second call (reads >= 3) would see curBlock and fail descending with -32602.
        IBlockFinder finder = new AdvancingHeadBlockFinder(chain.BlockTree, () => ++headReads <= 2 ? prevBlock : curBlock);
        IQueryRpcModule module = CreateQueryModule(chain, blockFinder: finder, caps: null);

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = "latest",
            toBlock = "latest",
            order = "desc",
            fields = new { blocks = new[] { "number" } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Number(page["fromBlock"]!["number"]!), Is.EqualTo(prevTip));
            Assert.That(Number(page["toBlock"]!["number"]!), Is.EqualTo(prevTip));
            Assert.That(headReads, Is.LessThanOrEqualTo(2));
        }
    }

    [Test]
    public async Task Query_transactions_does_not_commit_block_after_budget_expiry()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        // Block 4 has transactions; DelayingReceiptStorage passes fast HasBlock preflight, then blocks 250ms inside ScanTransactions' GetReceiptsOrThrow (exceeding 60ms budget).
        IReceiptStorage slowReceipts = new DelayingReceiptStorage(chain.ReceiptStorage, slowFromBlock: 4, delayMs: 250);
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(new ChainHead(tip, chain.BlockTree.Head.Hash!),
            new(true), new(false, 0), new(false, 0), new(true)));
        IQueryRpcModule module = CreateQueryModule(chain, receipts: slowReceipts, rpcConfig: new JsonRpcConfig { Timeout = 120 }, caps: caps);

        // First block crosses deadline -> must fail with -32005 rather than committing it.
        using JsonDocument firstOverBudget = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x4",
            toBlock = Hex(tip),
            fields = new { transactions = new[] { "hash", "gasUsed" } },
        }));
        Assert.That(firstOverBudget.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded));
    }

    [Test]
    public async Task Query_target_exceeding_ulong_max_is_valid_and_ends_at_range()
    {
        using TestRpcBlockchain chain = await QueryChain();
        IQueryRpcModule module = CreateQueryModule(chain);

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = "0x0",
            toBlock = "0x0",
            target = "0x10000000000000000",
            fields = new { blocks = new[] { "number" } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Number(page["cursorBlock"]!["number"]!), Is.EqualTo(0UL));
            Assert.That(page["data"]!["blocks"]!.AsArray(), Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task Query_transactions_from_filter_recovers_senders_without_receipt_finder()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        // Clear cached SenderAddress on a block and install a throwing receipt finder (simulating DeriveFromState with pruned parent state).
        Block block = chain.BlockTree.FindBlock(4UL)!;
        Assert.That(block.Transactions, Is.Not.Empty);
        Address expectedSender = block.Transactions[0].SenderAddress!;
        block.Transactions[0].SenderAddress = null;

        IReceiptFinder failingReceipts = Substitute.For<IReceiptFinder>();
        failingReceipts.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(_ => throw new ResourceNotFoundException("pruned"));
        Nethermind.Facade.IBlockchainBridge bridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
        bridge.When(b => b.RecoverTxSenders(Arg.Any<Block>())).Do(_ => throw new ResourceNotFoundException("RecoverTxSenders should not be called when receipts are unnecessary"));
        bridge.RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>()).Returns(call => chain.Bridge.RecoverTxSender(call.ArgAt<Transaction>(0), call.ArgAt<bool>(1)));

        IQueryRpcModule module = new QueryRpcModule(
            chain.BlockFinder,
            bridge,
            failingReceipts,
            chain.Container.Resolve<ILogFinder>(),
            chain.Container.Resolve<FilterStore>(),
            new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            new JsonRpcConfig { Timeout = -1 },
            chain.Container.Resolve<ILogIndexStorage>());

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x4",
            toBlock = "0x4",
            filter = new { from = expectedSender.ToString(true, false) },
            fields = new { transactions = new[] { "hash", "from" } },
        }));

        Assert.That(page["data"]!["transactions"]!.AsArray(), Is.Not.Empty);
    }

    [Test]
    public async Task Query_transactions_detects_missing_receipts_even_when_capabilities_report_zero_floor()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        Block block4 = chain.BlockTree.FindBlock(4UL)!;
        // Simulate full-sync restart with StoreReceipts=true after block 4 had no stored receipts,
        // while EthCapabilitiesProvider still advertises Receipts(Disabled=false, OldestBlock=0).
        chain.ReceiptStorage.RemoveReceipts(block4);
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(new ChainHead(tip, chain.BlockTree.Head.Hash!),
            new(true), new(false, 0), new(false, 0), new(true)));

        IQueryRpcModule module = CreateQueryModule(chain, receipts: chain.ReceiptStorage, caps: caps, receiptConfig: new ReceiptConfig { StoreReceipts = true });
        using JsonDocument resp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x4",
            toBlock = "0x4",
            filter = new { to = TestItem.AddressF.ToString(true, false) },
            fields = new { transactions = new[] { "hash", "status" } },
        }));

        Assert.That(resp.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
    }

    [Test]
    public async Task Query_explicit_earliest_resolves_to_genesis_even_when_lowest_served_block_is_higher()
    {
        using TestRpcBlockchain chain = await QueryChain();
        LowestServedBlockFinder finder = new(chain.BlockFinder, earliestBlock: 100);
        IQueryRpcModule module = CreateQueryModule(chain, blockFinder: finder);

        JsonNode asc = Result(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = "earliest",
            toBlock = "0x5",
            order = "asc",
            fields = new { blocks = new[] { "number" } },
        }));

        JsonNode descExplicit = Result(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = "0x5",
            toBlock = "earliest",
            order = "desc",
            fields = new { blocks = new[] { "number" } },
        }));

        JsonNode descOmitted = Result(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = "0x5",
            order = "desc",
            fields = new { blocks = new[] { "number" } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asc["fromBlock"]!["number"]!.GetValue<string>(), Is.EqualTo("0x0"));
            Assert.That(asc["toBlock"]!["number"]!.GetValue<string>(), Is.EqualTo("0x5"));
            Assert.That(descExplicit["toBlock"]!["number"]!.GetValue<string>(), Is.EqualTo("0x0"));
            Assert.That(descExplicit.ToJsonString(), Is.EqualTo(descOmitted.ToJsonString()));
        }
    }

    [Test]
    public async Task Query_block_bounds_above_uint64_return_not_found_or_invalid_when_inverted()
    {
        using TestRpcBlockchain chain = await QueryChain();
        IQueryRpcModule module = CreateQueryModule(chain);

        using JsonDocument ascTooHigh = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = "0x0",
            toBlock = "0x10000000000000000",
            order = "asc",
        }));
        using JsonDocument ascInverted = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = "0x10000000000000000",
            toBlock = "0x0",
            order = "asc",
        }));
        using JsonDocument descInverted = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = "0x10000000000000000",
            toBlock = "0x20000000000000000",
            order = "desc",
        }));
        using JsonDocument descTooHigh = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", new
        {
            fromBlock = "0x10000000000000000",
            toBlock = "0x0",
            order = "desc",
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ascTooHigh.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
            Assert.That(ascInverted.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(descInverted.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(descTooHigh.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
        }
    }

    [Test]
    public async Task Query_stored_receipt_preflight_fast_path_works_through_full_info_receipt_finder()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong head = chain.BlockTree.Head!.Number;
        CountingFindBlockFinder countingFinder = new(chain.BlockFinder);
        CountingReceiptStorage countingReceipts = new(chain.ReceiptStorage);

        FullInfoReceiptFinder fullInfoFinder = new(countingReceipts, Substitute.For<IReceiptsRecovery>(), chain.BlockFinder);
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        // Simulate finite TxLookupLimit: caps.Receipts (tx-hash lookup) floor is head while caps.Logs (block receipts) floor is 0.
        caps.GetCapabilities().Returns(new EthCapabilities(
            new ChainHead(head, chain.BlockTree.Head.Hash!),
            new ResourceAvailability(true),
            new ResourceAvailability(false, head),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(true))
        { Logs = new ResourceAvailability(false, 0) });

        // Page 1 over 1..head certifies stored receipts via IReceiptStorage.HasBlock without loading block bodies.
        IQueryRpcModule module = CreateQueryModule(
            chain,
            receipts: fullInfoFinder,
            receiptStorage: countingReceipts,
            caps: caps,
            receiptConfig: new ReceiptConfig { StoreReceipts = true, DeriveFromState = false },
            blockFinder: countingFinder);

        JsonNode page1 = Result(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x1",
            toBlock = Hex(head),
            target = "0x1",
            fields = new { transactions = new[] { "hash", "status" } },
        }));

        int headersAfterPage1 = countingFinder.FindHeaderCalls;
        int hasBlockAfterPage1 = countingReceipts.HasBlockCalls;
        int findBlockAfterPage1 = countingFinder.FindBlockCalls;

        // Page 2 over 2..head must reuse certified receipt coverage: zero HasBlock probes and O(1) header probes.
        JsonNode page2 = Result(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x2",
            toBlock = Hex(head),
            target = "0x1",
            fields = new { transactions = new[] { "hash", "status" } },
        }));

        int page2HeaderDelta = countingFinder.FindHeaderCalls - headersAfterPage1;
        int page2HasBlockDelta = countingReceipts.HasBlockCalls - hasBlockAfterPage1;
        int page2FindBlockDelta = countingFinder.FindBlockCalls - findBlockAfterPage1;

        // Removing receipts for a block in the cached range must invalidate the coverage cache immediately.
        Block lastNonEmpty = chain.BlockTree.FindBlock(head)!;
        Assert.That(lastNonEmpty.Transactions, Is.Not.Empty);
        chain.ReceiptStorage.RemoveReceipts(lastNonEmpty);

        using JsonDocument afterRemoval = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = "0x2",
            toBlock = Hex(head),
            filter = new { address = new Address("0x000000000000000000000000000000000000dead").ToString(true, false) },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Number(page1["cursorBlock"]!["number"]!), Is.LessThan(head));
            Assert.That(Number(page2["cursorBlock"]!["number"]!), Is.GreaterThanOrEqualTo(2UL));
            Assert.That(hasBlockAfterPage1, Is.GreaterThan(0), "first page must verify stored receipts");
            Assert.That(page2HasBlockDelta, Is.EqualTo(0), "second page must reuse cached receipt coverage with zero HasBlock probes");
            Assert.That(page2HeaderDelta, Is.LessThanOrEqualTo(4), "second page must only perform O(1) endpoint header checks");
            Assert.That(page2FindBlockDelta, Is.LessThanOrEqualTo(2), "second page must only load scanned block(s), not preflight the remaining range");
            Assert.That(afterRemoval.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
        }
    }

    private sealed class CountingReceiptStorage(IReceiptStorage inner) : IReceiptStorage
    {
        public int HasBlockCalls { get; private set; }
        public long RemovalVersion => inner.RemovalVersion;
        public Hash256? FindBlockHash(Hash256 txHash) => inner.FindBlockHash(txHash);
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => inner.Get(block, recover, recoverSender);
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => inner.Get(blockHash, recover);
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator) => inner.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);
        public void Insert(Block block, TxReceipt[]? txReceipts, bool ensureCanonical, WriteFlags writeFlags = WriteFlags.None, ulong? lastBlockNumber = null) =>
            inner.Insert(block, txReceipts, ensureCanonical, writeFlags, lastBlockNumber);
        public void Insert(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec, bool ensureCanonical, WriteFlags writeFlags = WriteFlags.None, ulong? lastBlockNumber = null) =>
            inner.Insert(block, txReceipts, spec, ensureCanonical, writeFlags, lastBlockNumber);
        public bool HasBlock(ulong blockNumber, Hash256 hash)
        {
            HasBlockCalls++;
            return inner.HasBlock(blockNumber, hash);
        }
        public void Flush() => inner.Flush();
        public void RemoveReceipts(Block block) => inner.RemoveReceipts(block);
        public event System.EventHandler<BlockReplacementEventArgs>? NewCanonicalReceipts { add => inner.NewCanonicalReceipts += value; remove => inner.NewCanonicalReceipts -= value; }
        public event System.EventHandler<ReceiptsEventArgs>? ReceiptsInserted { add => inner.ReceiptsInserted += value; remove => inner.ReceiptsInserted -= value; }
    }

    private sealed class CountingFindBlockFinder(IBlockFinder inner) : IBlockFinder
    {
        public int FindBlockCalls { get; private set; }
        public int FindHeaderCalls { get; private set; }
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public long CanonicalChainVersion => inner.CanonicalChainVersion;
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
        {
            FindBlockCalls++;
            return inner.FindBlock(blockHash, options, blockNumber);
        }
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options)
        {
            FindBlockCalls++;
            return inner.FindBlock(blockNumber, options);
        }
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
        {
            FindHeaderCalls++;
            return inner.FindHeader(blockHash, options, blockNumber);
        }
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options)
        {
            FindHeaderCalls++;
            return inner.FindHeader(blockNumber, options);
        }
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => inner.GetLowestBlock();
    }

    [Test]
    public async Task Query_access_list_byte_budget_and_authorization_list_count_are_accurate()
    {
        // AuthorizationListForRpc.Count must use the original collection length without projecting/allocating tuples.
        AuthorizationTuple[] tuples =
        [
            new(1, TestItem.AddressA, 0, new Signature(new byte[65])),
            new(1, TestItem.AddressB, 1, new Signature(new byte[65])),
            new(1, TestItem.AddressC, 2, new Signature(new byte[65])),
        ];
        AuthorizationListForRpc authRpc = AuthorizationListForRpc.FromAuthorizationList(tuples);
        Assert.That(authRpc.Count, Is.EqualTo(3));

        // EIP-2930 transaction with 32 access-list addresses and empty storageKeys serializes to ~2,384 bytes when selecting accessList.
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithConfig(new JsonRpcConfig { Timeout = -1 }).Build();
        AccessList.Builder builder = new();
        for (int i = 1; i <= 32; i++)
        {
            byte[] bytes = new byte[20];
            bytes[19] = (byte)i;
            builder.AddAddress(new Address(bytes));
        }
        AccessList accessList = builder.Build();
        for (int b = 0; b < 2; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction
                .WithType(TxType.AccessList)
                .WithChainId(chain.SpecProvider.ChainId)
                .WithTo(TestItem.AddressC)
                .WithAccessList(accessList)
                .WithNonce(nonce)
                .WithGasLimit(200_000)
                .WithGasPrice(20.GWei)
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject;
            await chain.AddBlock(tx);
        }

        ulong head = chain.BlockTree.Head!.Number;
        QueryRpcModule impl = (QueryRpcModule)CreateQueryModule(chain);
        // Budget of 3,500 bytes fits 1 block (~2,384 bytes serialized) but MUST NOT fit 2 blocks (~4,768 bytes serialized).
        impl.MaxResponseBytes = 3_500;
        IQueryRpcModule module = impl;

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = Hex(head - 1),
            toBlock = Hex(head),
            fields = new { transactions = new[] { "accessList" } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Number(page["cursorBlock"]!["number"]!), Is.EqualTo(head - 1));
            Assert.That(page["data"]!["transactions"]!.AsArray().Count, Is.EqualTo(1));
        }
    }

    private sealed class LowestServedBlockFinder(IBlockFinder inner, ulong earliestBlock) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public ulong EarliestBlockNumber => earliestBlock;
        public long CanonicalChainVersion => inner.CanonicalChainVersion;
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => earliestBlock;
    }

    private sealed class AdvancingHeadBlockFinder(IBlockFinder inner, System.Func<Block?> getHead) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => getHead();
        public long CanonicalChainVersion => inner.CanonicalChainVersion;
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => inner.GetLowestBlock();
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

    [Test]
    public async Task Query_ascending_logs_slow_join_after_empty_gap_returns_exact_gap_cursor()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithConfig(new JsonRpcConfig { Timeout = -1 }).Build();
        ulong nonce1 = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction hit1 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonce1).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(hit1);
        ulong bHit1 = chain.BlockTree.Head!.Number;

        await chain.AddBlock(); // empty block between two hits
        ulong bEmpty = chain.BlockTree.Head!.Number;

        ulong nonce2 = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction hit2 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonce2).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(hit2);
        ulong bHit2 = chain.BlockTree.Head!.Number;

        // Delay receipt loading on bHit2 while keeping HasBlock fast so preflight passes and the join on bHit2 times out.
        IReceiptStorage slowReceipts = new DelayingReceiptStorage(chain.ReceiptStorage, bHit2, 250);
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(
            new ChainHead(bHit2, chain.BlockTree.Head.Hash!),
            new ResourceAvailability(true),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(true)));

        // Production LogFinder emits FoundLogs; window 1 is bHit1, window 2 scans bEmpty..bHit2.
        // When the join for bHit2 times out, cursorBlock MUST be bEmpty (not bHit1).
        IQueryRpcModule module = CreateQueryModule(
            chain,
            receipts: slowReceipts,
            receiptStorage: slowReceipts,
            rpcConfig: new JsonRpcConfig { Timeout = 120 },
            caps: caps,
            receiptConfig: new ReceiptConfig { StoreReceipts = true, DeriveFromState = false });

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = Hex(bHit1),
            toBlock = Hex(bHit2),
            filter = new { topics = new object?[] { QueryTopic } },
            fields = new { logs = new[] { "blockNumber", "transactionIndex" }, transactions = new[] { "gasUsed" } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Number(page["cursorBlock"]!["number"]!), Is.EqualTo(bEmpty));
            Assert.That(page["data"]!["logs"]!.AsArray().Count, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Query_inverted_range_with_missing_numeric_endpoint_returns_invalid_params()
    {
        using TestRpcBlockchain chain = await QueryChain();
        IQueryRpcModule module = CreateQueryModule(chain);

        (object Req, int Expected)[] cases =
        [
            (new { fromBlock = "0xffff", toBlock = "0x0", order = "asc" }, ErrorCodes.InvalidParams),
            (new { fromBlock = "0x0", toBlock = "0xffff", order = "desc" }, ErrorCodes.InvalidParams),
            (new { fromBlock = "0xffff", toBlock = "latest", order = "asc" }, ErrorCodes.InvalidParams),
            (new { fromBlock = "latest", toBlock = "0xffff", order = "desc" }, ErrorCodes.InvalidParams),
            (new { fromBlock = "0x0", toBlock = "0xffff", order = "asc" }, ErrorCodes.StandardResourceNotFound),
            (new { fromBlock = "0xffff", toBlock = "0x0", order = "desc" }, ErrorCodes.StandardResourceNotFound),
        ];

        using (Assert.EnterMultipleScope())
        {
            foreach ((object req, int expected) in cases)
            {
                using JsonDocument doc = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryBlocks", req));
                Assert.That(doc.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(expected), $"{req}");
            }
        }
    }

    [Test]
    public async Task Query_descending_logs_bounds_window_bytes_and_releases_excluded_chunks()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong head = chain.BlockTree.Head!.Number;
        QueryRpcModule impl = (QueryRpcModule)CreateQueryModule(chain);
        // Budget allows ~1-2 logs per page so a multi-block descending window must halve by byte budget and not retain excluded chunks.
        impl.MaxResponseBytes = 900;

        using ResultWrapper<QueryResponse> wrapper = impl.eth_queryLogs(JsonSerializer.SerializeToElement(new
        {
            fromBlock = Hex(head),
            toBlock = "0x1",
            order = "desc",
            filter = new { topics = new object?[] { QueryTopic.ToString() } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrapper.Result.ResultType, Is.EqualTo(ResultType.Success), wrapper.Result.Error);
            Assert.That(wrapper.Data.CursorBlock.Number, Is.GreaterThan(1UL));
            Assert.That(wrapper.Data.Owned.Count, Is.LessThanOrEqualTo(wrapper.Data.Data["logs"].Count));
        }
    }

    [Test]
    public async Task Query_hash_only_transactions_drop_unselected_calldata_and_propagate_block_timestamp_ms()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithConfig(new JsonRpcConfig { Timeout = -1 }).Build();
        byte[] largeCalldata = new byte[4096];
        System.Array.Fill(largeCalldata, (byte)0xab);
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction tx = Build.A.Transaction
            .WithTo(TestItem.AddressC)
            .WithData(largeCalldata)
            .WithNonce(nonce)
            .WithGasLimit(500_000)
            .WithGasPrice(20.GWei)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        await chain.AddBlock(tx);
        Block block = chain.BlockTree.Head!;

        IBlockTimestampMsProvider tsMsProvider = Substitute.For<IBlockTimestampMsProvider>();
        tsMsProvider.GetTimestampMs(Arg.Any<BlockHeader>()).Returns(ci => ci.Arg<BlockHeader>().Timestamp * 1000UL + 321UL);

        QueryRpcModule impl = (QueryRpcModule)CreateQueryModule(chain, blockTimestampMsProvider: tsMsProvider);

        // Hash-only projection must NOT retain the 4 KiB calldata on the DTO.
        using ResultWrapper<QueryResponse> hashOnly = impl.eth_queryTransactions(JsonSerializer.SerializeToElement(new
        {
            fromBlock = Hex(block.Number),
            toBlock = Hex(block.Number),
            fields = new { transactions = new[] { "hash" } },
        }));
        LegacyTransactionForRpc dto = (LegacyTransactionForRpc)hashOnly.Data.Data["transactions"][0].Parts[0];

        // Selecting blockTimestampMs must emit the provider's millisecond timestamp.
        JsonNode tsPage = Result(await RpcTest.TestSerializedRequest((IQueryRpcModule)impl, "eth_queryTransactions", new
        {
            fromBlock = Hex(block.Number),
            toBlock = Hex(block.Number),
            fields = new { transactions = new[] { "hash", "blockTimestampMs" } },
        }));

        ulong expectedMs = block.Header.Timestamp * 1000UL + 321UL;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.Input, Is.Null, "unselected calldata must not be retained on TransactionForRpc");
            Assert.That(tsPage["data"]!["transactions"]![0]!["blockTimestampMs"]?.GetValue<string>(), Is.EqualTo(Hex(expectedMs)));
        }
    }

    [Test]
    public async Task Query_byte_budget_conservatively_bounds_all_blocks_and_authorization_lists()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong head = chain.BlockTree.Head!.Number;
        QueryRpcModule impl = (QueryRpcModule)CreateQueryModule(chain);

        // Measure one serialized Prague-like joined block + (hash, blockHash) tx on a non-empty block,
        // then set MaxResponseBytes just above 1 block and below 2 blocks.
        ulong firstTxBlock = head - 5;
        string singleBlockJson = await RpcTest.TestSerializedRequest((IQueryRpcModule)impl, "eth_queryTransactions", new
        {
            fromBlock = Hex(firstTxBlock),
            toBlock = Hex(firstTxBlock),
            fields = new { transactions = new[] { "hash", "blockHash" }, blocks = "all" },
        });
        JsonNode singleData = Result(singleBlockJson)["data"]!;
        int actualOneBlockBytes = singleData["blocks"]![0]!.ToJsonString().Length + singleData["transactions"]!.ToJsonString().Length;

        // With MaxResponseBytes = actualOneBlockBytes + 1000, a multi-block query MUST stop after firstTxBlock (never admitting 2 blocks above budget).
        impl.MaxResponseBytes = actualOneBlockBytes + 1000;
        JsonNode paged = Result(await RpcTest.TestSerializedRequest((IQueryRpcModule)impl, "eth_queryTransactions", new
        {
            fromBlock = Hex(firstTxBlock),
            toBlock = Hex(head),
            fields = new { transactions = new[] { "hash", "blockHash" }, blocks = "all" },
        }));

        Assert.That(Number(paged["cursorBlock"]!["number"]!), Is.EqualTo(firstTxBlock));

        // EIP-7702 SetCode transaction with 7 full-width authorization tuples serializes to ~1,766 bytes for {"authorizationList":[...]}.
        // Setting MaxResponseBytes = 1,650 (between the old 220/tuple estimate of 1,582 and actual ~1,766) must reject with -32005.
        AuthorizationTuple[] sevenTuples = new AuthorizationTuple[7];
        for (int i = 0; i < 7; i++)
        {
            byte[] sigBytes = new byte[65];
            System.Array.Fill(sigBytes, (byte)(0x10 + i), 0, 64);
            sigBytes[64] = 27;
            sevenTuples[i] = new AuthorizationTuple(1, TestItem.AddressB, (ulong)i, new Signature(sigBytes));
        }

        Transaction setCodeTx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithChainId(chain.SpecProvider.ChainId)
            .WithTo(TestItem.AddressC)
            .WithAuthorizationCode(sevenTuples)
            .WithNonce(0)
            .WithGasLimit(500_000)
            .WithMaxFeePerGas(30.GWei)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        Block setCodeBlock = Build.A.Block.WithParent(chain.BlockTree.Head!).WithTransactions([setCodeTx]).TestObject;
        SingleSyntheticBlockFinder setCodeFinder = new(chain.BlockFinder, setCodeBlock);

        QueryRpcModule setCodeImpl = (QueryRpcModule)CreateQueryModule(chain, blockFinder: setCodeFinder);
        setCodeImpl.MaxResponseBytes = 1_650;
        using JsonDocument authDoc = JsonDocument.Parse(await RpcTest.TestSerializedRequest((IQueryRpcModule)setCodeImpl, "eth_queryTransactions", new
        {
            fromBlock = Hex(setCodeBlock.Number),
            toBlock = Hex(setCodeBlock.Number),
            fields = new { transactions = new[] { "authorizationList" } },
        }));
        Assert.That(authDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded));
    }

    [Test]
    public async Task Query_frame_tx_nonce_keys_exceeding_byte_budget_returns_limit_exceeded()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithConfig(new JsonRpcConfig { Timeout = -1 }).Build();
        UInt256[] keys = new UInt256[16];
        for (int i = 0; i < keys.Length; i++)
        {
            // Full-width 256-bit strictly increasing keys (~69 bytes each -> ~1,119 bytes total JSON for {"nonceKeys":[...]}).
            keys[i] = UInt256.MaxValue - (UInt256)(keys.Length - 1 - i);
        }

        Transaction frameTx = new()
        {
            Type = TxType.FrameTx,
            ChainId = chain.SpecProvider.ChainId,
            SenderAddress = TestItem.AddressA,
            NonceKeys = keys,
            Frames = [new TxFrame(FrameMode.Default, FrameFlags.None, TestItem.AddressC, 50_000, 0, UInt256.Zero, System.ReadOnlyMemory<byte>.Empty)],
            Hash = Keccak.Compute("frame-nonce-keys-budget"),
        };
        Block frameBlock = Build.A.Block.WithParent(chain.BlockTree.Head!).WithTransactions([frameTx]).TestObject;
        SingleSyntheticBlockFinder finder = new(chain.BlockFinder, frameBlock);

        QueryRpcModule impl = (QueryRpcModule)CreateQueryModule(chain, blockFinder: finder);
        impl.MaxResponseBytes = 1_024;
        using JsonDocument doc = JsonDocument.Parse(await RpcTest.TestSerializedRequest((IQueryRpcModule)impl, "eth_queryTransactions", new
        {
            fromBlock = Hex(frameBlock.Number),
            toBlock = Hex(frameBlock.Number),
            fields = new { transactions = new[] { "nonceKeys" } },
        }));

        Assert.That(doc.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded));
    }

    private sealed class SingleSyntheticBlockFinder(IBlockFinder inner, Block block) : IBlockFinder
    {
        public Hash256? HeadHash => block.Hash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => block;
        public long CanonicalChainVersion => inner.CanonicalChainVersion;
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) =>
            blockHash == block.Hash ? block : inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) =>
            blockNumber == block.Number ? block : inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) =>
            (blockNumber == block.Number && blockHash == block.Hash) || inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) =>
            blockHash == block.Hash ? block.Header : inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) =>
            blockNumber == block.Number ? block.Header : inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => blockNumber == block.Number ? block.Hash : inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => blockHeader.Hash == block.Hash || inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => blockHash == block.Hash || inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => block.Header;
        public ulong GetLowestBlock() => inner.GetLowestBlock();
    }

    [Test]
    public async Task Query_ascending_logs_rejected_hit_after_empty_gap_releases_excluded_chunk()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithConfig(new JsonRpcConfig { Timeout = -1 }).Build();
        ulong nonce1 = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction hit1 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonce1).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(hit1);
        ulong bHit1 = chain.BlockTree.Head!.Number;

        await chain.AddBlock();
        ulong bEmpty = chain.BlockTree.Head!.Number;

        ulong nonce2 = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction hit2 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonce2).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(hit2);
        ulong bHit2 = chain.BlockTree.Head!.Number;

        // No target, MaxLogsPerResponse=1: window 1 commits bHit1 (1 log, 1 chunk); window 2 scans bEmpty..bHit2,
        // commits bEmpty (0 logs), then rejects bHit2 (exceeds MaxLogsPerResponse) and MUST release bHit2's chunk.
        QueryRpcModule impl = (QueryRpcModule)CreateQueryModule(chain, rpcConfig: new JsonRpcConfig { Timeout = -1, MaxLogsPerResponse = 1 });
        using ResultWrapper<QueryResponse> wrapper = impl.eth_queryLogs(JsonSerializer.SerializeToElement(new
        {
            fromBlock = Hex(bHit1),
            toBlock = Hex(bHit2),
            filter = new { topics = new object?[] { QueryTopic.ToString() } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrapper.Result.ResultType, Is.EqualTo(ResultType.Success), wrapper.Result.Error);
            Assert.That(wrapper.Data.CursorBlock.Number, Is.EqualTo(bEmpty));
            Assert.That(wrapper.Data.Data["logs"], Has.Count.EqualTo(1));
            Assert.That(wrapper.Data.Owned, Has.Count.EqualTo(1), "rejected hit block's pooled chunk must not remain in Owned");
        }
    }

    [Test]
    public async Task Query_ascending_logs_eip8116_slow_receipt_read_after_empty_gap_returns_exact_gap_cursor()
    {
        OverridableReleaseSpec eip8116Spec = new(Prague.Instance) { IsEip8116Enabled = true };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { Timeout = -1 })
            .Build(new TestSpecProvider(eip8116Spec));

        ulong nonce1 = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction hit1 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonce1).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(hit1);
        ulong bHit1 = chain.BlockTree.Head!.Number;

        await chain.AddBlock();
        ulong bEmpty = chain.BlockTree.Head!.Number;

        ulong nonce2 = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction hit2 = Build.A.Transaction.WithCode(QueryLogsInitCode).WithNonce(nonce2).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(hit2);
        ulong bHit2 = chain.BlockTree.Head!.Number;

        // Stall TryGetReceiptsIterator on bHit2 (used by EIP-8116 ComputeTxLogOffsets) after preflight passes.
        // The empty gap bEmpty must already be committed before the EIP-8116 receipt read on bHit2 runs.
        IReceiptStorage slowReceipts = new DelayingReceiptStorage(chain.ReceiptStorage, bHit2, 250);
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(
            new ChainHead(bHit2, chain.BlockTree.Head.Hash!),
            new ResourceAvailability(true),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(true)));

        IQueryRpcModule module = CreateQueryModule(
            chain,
            receipts: slowReceipts,
            receiptStorage: slowReceipts,
            rpcConfig: new JsonRpcConfig { Timeout = 120 },
            caps: caps,
            receiptConfig: new ReceiptConfig { StoreReceipts = true, DeriveFromState = false });

        JsonNode page = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = Hex(bHit1),
            toBlock = Hex(bHit2),
            filter = new { topics = new object?[] { QueryTopic } },
            fields = new { logs = new[] { "logIndex" } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Number(page["cursorBlock"]!["number"]!), Is.EqualTo(bEmpty));
            Assert.That(page["data"]!["logs"]!.AsArray().Count, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Query_frame_tx_frames_only_exceeding_byte_budget_returns_limit_exceeded()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithConfig(new JsonRpcConfig { Timeout = -1 }).Build();

        // Case 1: 1 VERIFY (flags 3, no target, 50_000 gas) + 31 SENDER (flags 0, explicit target, 21_000 gas) -> 4,758 bytes actual.
        TxFrame[] frames32 = new TxFrame[32];
        frames32[0] = new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 50_000, 0, UInt256.Zero, System.ReadOnlyMemory<byte>.Empty);
        for (int i = 1; i < frames32.Length; i++)
            frames32[i] = new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressC, 21_000, 0, UInt256.Zero, System.ReadOnlyMemory<byte>.Empty);

        Transaction frameTx32 = new()
        {
            Type = TxType.FrameTx,
            ChainId = chain.SpecProvider.ChainId,
            SenderAddress = TestItem.AddressA,
            Frames = frames32,
            Hash = Keccak.Compute("frame-32-budget"),
        };
        Block block32 = Build.A.Block.WithParent(chain.BlockTree.Head!).WithTransactions([frameTx32]).TestObject;
        QueryRpcModule impl32 = (QueryRpcModule)CreateQueryModule(chain, blockFinder: new SingleSyntheticBlockFinder(chain.BlockFinder, block32));
        impl32.MaxResponseBytes = 4_700;

        using JsonDocument doc32 = JsonDocument.Parse(await RpcTest.TestSerializedRequest((IQueryRpcModule)impl32, "eth_queryTransactions", new
        {
            fromBlock = Hex(block32.Number),
            toBlock = Hex(block32.Number),
            fields = new { transactions = new[] { "frames" } },
        }));

        // Case 2: 1 VERIFY + 63 SENDER with non-zero gas & value -> ~9,560 bytes actual.
        TxFrame[] frames64 = new TxFrame[64];
        frames64[0] = new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 50_000, 0, UInt256.Zero, System.ReadOnlyMemory<byte>.Empty);
        for (int i = 1; i < frames64.Length; i++)
            frames64[i] = new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressC, 50_000, 0, UInt256.One, System.ReadOnlyMemory<byte>.Empty);

        Transaction frameTx64 = new()
        {
            Type = TxType.FrameTx,
            ChainId = chain.SpecProvider.ChainId,
            SenderAddress = TestItem.AddressA,
            Frames = frames64,
            Hash = Keccak.Compute("frame-64-budget"),
        };
        Block block64 = Build.A.Block.WithParent(chain.BlockTree.Head!).WithTransactions([frameTx64]).TestObject;
        QueryRpcModule impl64 = (QueryRpcModule)CreateQueryModule(chain, blockFinder: new SingleSyntheticBlockFinder(chain.BlockFinder, block64));
        impl64.MaxResponseBytes = 9_500;

        using JsonDocument doc64 = JsonDocument.Parse(await RpcTest.TestSerializedRequest((IQueryRpcModule)impl64, "eth_queryTransactions", new
        {
            fromBlock = Hex(block64.Number),
            toBlock = Hex(block64.Number),
            fields = new { transactions = new[] { "frames" } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(doc32.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded));
            Assert.That(doc64.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.LimitExceeded));
        }
    }

    [Test]
    public async Task Query_client_cancellation_aborts_instead_of_returning_partial_page()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong head = chain.BlockTree.Head!.Number;
        using CancellationTokenSource clientCts = new();
        IQueryRpcModule module = CreateQueryModule(chain);

        // Pre-canceled request must throw OperationCanceledException rather than returning -32005.
        clientCts.Cancel();
        JsonElement req = JsonSerializer.SerializeToElement(new { fromBlock = "0x0", toBlock = Hex(head) });
        Assert.That(() => module.eth_queryBlocks(req, clientCts.Token), Throws.InstanceOf<System.OperationCanceledException>());

        // Canceling mid-scan after block 1 completes must throw OperationCanceledException rather than returning a partial page.
        using CancellationTokenSource midCts = new();
        int findHeaderCount = 0;
        IBlockFinder cancelingFinder = new CallbackHeaderBlockFinder(chain.BlockFinder, num =>
        {
            if (num >= 2 && System.Threading.Interlocked.Increment(ref findHeaderCount) >= 2)
                midCts.Cancel();
        });
        IQueryRpcModule midModule = CreateQueryModule(chain, blockFinder: cancelingFinder);
        Assert.That(() => midModule.eth_queryBlocks(req, midCts.Token), Throws.InstanceOf<System.OperationCanceledException>());
    }

    private sealed class CallbackHeaderBlockFinder(IBlockFinder inner, System.Action<ulong> onFindHeader) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public long CanonicalChainVersion => inner.CanonicalChainVersion;
        public bool IsCanonicalUnchangedThrough(long fromVersion, long toVersion, ulong maxBlockNumber) =>
            inner.IsCanonicalUnchangedThrough(fromVersion, toVersion, maxBlockNumber);
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options)
        {
            onFindHeader(blockNumber);
            return inner.FindHeader(blockNumber, options);
        }
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => inner.GetLowestBlock();
    }

    [Test]
    public async Task Query_hash_only_transactions_skip_sender_recovery()
    {
        using TestRpcBlockchain chain = await QueryChain();
        Block block = chain.BlockTree.FindBlock(4UL)!;
        Assert.That(block.Transactions, Is.Not.Empty);
        block.Transactions[0].SenderAddress = null;

        Nethermind.Facade.IBlockchainBridge bridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
        bridge.RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>()).Returns(_ => throw new System.InvalidOperationException("RecoverTxSender must not be called when 'from' is unselected"));

        IQueryRpcModule module = new QueryRpcModule(
            chain.BlockFinder,
            bridge,
            chain.ReceiptStorage,
            chain.Container.Resolve<ILogFinder>(),
            chain.Container.Resolve<FilterStore>(),
            new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            new JsonRpcConfig { Timeout = -1 },
            chain.Container.Resolve<ILogIndexStorage>(),
            receiptStorage: chain.ReceiptStorage);

        JsonNode txPage = Result(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", new
        {
            fromBlock = "0x4",
            toBlock = "0x4",
            fields = new { transactions = new[] { "hash" } },
        }));

        JsonNode logJoinPage = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = "0x4",
            toBlock = "0x4",
            fields = new { logs = new[] { "logIndex" }, transactions = new[] { "hash" } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txPage["data"]!["transactions"]!.AsArray(), Is.Not.Empty);
            Assert.That(logJoinPage["data"]!["transactions"]!.AsArray(), Is.Not.Empty);
            bridge.DidNotReceive().RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>());
        }
    }

    [Test]
    public async Task Query_logs_concurrent_receipt_pruning_returns_resource_not_found()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong head = chain.BlockTree.Head!.Number;
        // Block 4 has logs; remove its receipts right as LogFinder is invoked (after preflight passes)
        // to simulate HistoryPruner.ReclaimBoth pruning mid-scan.
        Block logBlock = chain.BlockTree.FindBlock(4UL)!;
        bool pruned = false;
        ILogFinder innerLogFinder = chain.Container.Resolve<ILogFinder>();
        ILogFinder pruningLogFinder = new PruningDuringScanLogFinder(innerLogFinder, () =>
        {
            if (!pruned)
            {
                pruned = true;
                chain.ReceiptStorage.RemoveReceipts(logBlock);
            }
        });

        IQueryRpcModule module = CreateQueryModule(
            chain,
            receipts: chain.ReceiptStorage,
            receiptStorage: chain.ReceiptStorage,
            logFinder: pruningLogFinder,
            receiptConfig: new ReceiptConfig { StoreReceipts = true, DeriveFromState = false });

        using JsonDocument resp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = "0x4",
            toBlock = Hex(head),
            filter = new { topics = new object?[] { QueryTopic } },
        }));

        Assert.That(resp.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
    }

    [Test]
    public async Task Query_logs_concurrent_body_and_receipt_pruning_under_derive_from_state_returns_resource_not_found()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong head = chain.BlockTree.Head!.Number;
        Block logBlock = chain.BlockTree.FindBlock(4UL)!;
        // Capture block 4's logs before removing its stored receipts (simulating DeriveFromState regeneration).
        // Leave RemovalVersion unchanged throughout the request; prune block 4's body and advance
        // Blocks.OldestBlock ONLY AFTER the scan finishes yielding block 4's logs so the rejection
        // isolates QueryRpcModule's post-scan body-floor recheck rather than RegeneratingReceiptFinder.
        ILogFinder realLogFinder = chain.Container.Resolve<ILogFinder>();
        BlockHeader headHeader = chain.BlockTree.Head!.Header;
        FilterLog[] preCapturedLogs = [.. realLogFinder.FindLogs(new LogFilter(0, new BlockParameter(4UL), new BlockParameter(head), AddressFilter.AnyAddress, Nethermind.Facade.Filters.Topics.SequenceTopicsFilter.AnyTopic), logBlock.Header, headHeader)];
        chain.ReceiptStorage.RemoveReceipts(logBlock);
        long removalVersionBefore = chain.ReceiptStorage.RemovalVersion;

        ulong bodyFloor = 0;
        PrunableBodyBlockFinder prunableFinder = new(chain.BlockFinder, () => bodyFloor);

        Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<ReceiptsRegenerationEnv> failingEnv =
            Substitute.For<Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<ReceiptsRegenerationEnv>>();
        failingEnv.TryBuildAndOverrideAtTarget(Arg.Any<BlockHeader>(), Arg.Any<Dictionary<Address, AccountOverride>?>(), out Arg.Any<Nethermind.State.OverridableEnv.Scope<ReceiptsRegenerationEnv>?>())
            .Returns(false);
        ReceiptsRegenerator regenerator = new(
            failingEnv,
            chain.SpecProvider,
            new Nethermind.Blockchain.Receipts.ReceiptsRootCalculator(),
            chain.Container.Resolve<Nethermind.Crypto.IEthereumEcdsa>(),
            Nethermind.Consensus.NoPoS.Instance,
            Nethermind.Logging.LimboLogs.Instance);
        RegeneratingReceiptFinder regeneratingFinder = new(
            chain.ReceiptStorage,
            prunableFinder,
            regenerator);

        Nethermind.Facade.IBlockchainBridge bridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
        bridge.HasFullStateForBlock(Arg.Any<BlockHeader>()).Returns(true);

        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(_ => new EthCapabilities(
            new ChainHead(head, chain.BlockTree.Head.Hash!),
            new ResourceAvailability(false, head),
            new ResourceAvailability(false, bodyFloor),
            new ResourceAvailability(false, bodyFloor),
            new ResourceAvailability(false, head)));

        bool pruned = false;
        ILogFinder postScanPruningLogFinder = Substitute.For<ILogFinder>();
        postScanPruningLogFinder.FindLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ulong lo = ci.ArgAt<BlockHeader>(1).Number;
                ulong hi = ci.ArgAt<BlockHeader>(2).Number;
                List<FilterLog> slice = [.. preCapturedLogs.Where(l => (ulong)l.BlockNumber >= lo && (ulong)l.BlockNumber <= hi)];
                if (!pruned && lo <= 4UL && hi >= 4UL)
                {
                    pruned = true;
                    bodyFloor = 5; // removes block 4 body and advances Blocks.OldestBlock without changing RemovalVersion
                }
                return slice;
            });

        IQueryRpcModule module = new QueryRpcModule(
            prunableFinder,
            bridge,
            regeneratingFinder,
            postScanPruningLogFinder,
            chain.Container.Resolve<FilterStore>(),
            new BlockForRpcFactory(prunableFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            new JsonRpcConfig { Timeout = -1 },
            chain.Container.Resolve<ILogIndexStorage>(),
            capabilitiesProvider: caps,
            receiptConfig: new ReceiptConfig { StoreReceipts = true, DeriveFromState = true },
            receiptStorage: chain.ReceiptStorage);

        using JsonDocument resp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = "0x4",
            toBlock = Hex(head),
            filter = new { topics = new object?[] { QueryTopic } },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pruned, Is.True);
            Assert.That(chain.ReceiptStorage.RemovalVersion, Is.EqualTo(removalVersionBefore));
            Assert.That(resp.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
            Assert.That(resp.RootElement.GetProperty("error").GetProperty("message").GetString(), Does.Contain("receipts of block 4 are not available"));
        }
    }

    private sealed class PruningDuringScanLogFinder(ILogFinder inner, System.Action onFindLogs) : ILogFinder
    {
        public IEnumerable<FilterLog> FindLogs(LogFilter filter, CancellationToken cancellationToken = default) => inner.FindLogs(filter, cancellationToken);
        public IEnumerable<FilterLog> FindLogs(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, CancellationToken cancellationToken = default)
        {
            // Obtain the lazy FoundLogs first so LogFinder's endpoint checks pass, then prune before iteration.
            IEnumerable<FilterLog> result = inner.FindLogs(filter, fromBlock, toBlock, cancellationToken);
            onFindLogs();
            return result;
        }
    }

    [Test]
    public async Task Query_regenerating_receipts_preflight_checks_parent_full_state_without_executing_blocks()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong head = chain.BlockTree.Head!.Number;
        // Remove stored receipts for blocks 1..head so every nonempty block requires regeneration.
        for (ulong n = 1; n <= head; n++)
        {
            Block? blk = chain.BlockTree.FindBlock(n);
            if (blk is not null) chain.ReceiptStorage.RemoveReceipts(blk);
        }

        int envBuilds = 0;
        Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<ReceiptsRegenerationEnv> envSource =
            Substitute.For<Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<ReceiptsRegenerationEnv>>();
        envSource.TryBuildAndOverrideAtTarget(Arg.Any<BlockHeader>(), Arg.Any<Dictionary<Address, AccountOverride>?>(), out Arg.Any<Nethermind.State.OverridableEnv.Scope<ReceiptsRegenerationEnv>?>())
            .Returns(_ =>
            {
                System.Threading.Interlocked.Increment(ref envBuilds);
                return false;
            });

        ReceiptsRegenerator regenerator = new(
            envSource,
            chain.SpecProvider,
            new Nethermind.Blockchain.Receipts.ReceiptsRootCalculator(),
            chain.Container.Resolve<Nethermind.Crypto.IEthereumEcdsa>(),
            Nethermind.Consensus.NoPoS.Instance,
            Nethermind.Logging.LimboLogs.Instance);

        RegeneratingReceiptFinder regeneratingFinder = new(
            chain.ReceiptStorage,
            chain.BlockFinder,
            regenerator);

        ulong fullStateFloor = 0;
        Nethermind.Facade.IBlockchainBridge bridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
        bridge.HasFullStateForBlock(Arg.Any<BlockHeader>()).Returns(ci => ci.Arg<BlockHeader>().Number >= fullStateFloor);
        bridge.RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>()).Returns(ci => chain.Bridge.RecoverTxSender(ci.ArgAt<Transaction>(0), ci.ArgAt<bool>(1)));

        // Simulate FlatStateBoundary reporting State.OldestBlock = head while HistoricalFlatDbManager serves 0..head.
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(
            new ChainHead(head, chain.BlockTree.Head.Hash!),
            new ResourceAvailability(false, head),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, head)));

        ILogFinder emptyLogFinder = Substitute.For<ILogFinder>();
        emptyLogFinder.FindLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
            .Returns(_ => System.Array.Empty<FilterLog>());

        IQueryRpcModule module = new QueryRpcModule(
            chain.BlockFinder,
            bridge,
            regeneratingFinder,
            emptyLogFinder,
            chain.Container.Resolve<FilterStore>(),
            new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            new JsonRpcConfig { Timeout = -1 },
            chain.Container.Resolve<ILogIndexStorage>(),
            capabilitiesProvider: caps,
            receiptConfig: new ReceiptConfig { StoreReceipts = true, DeriveFromState = true },
            receiptStorage: chain.ReceiptStorage);

        // Preflight must certify 1..head via HasFullStateForBlock(parent) without executing any block.
        JsonNode page1 = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = "0x1",
            toBlock = Hex(head),
            filter = new { address = new Address("0x000000000000000000000000000000000000dead").ToString(true, false) },
        }));

        // Advance full-state floor past parent of block 1 -> must invalidate cache and return -32001.
        fullStateFloor = 2;
        using JsonDocument afterPrune = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = "0x1",
            toBlock = Hex(head),
            filter = new { address = new Address("0x000000000000000000000000000000000000dead").ToString(true, false) },
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page1["data"]!["logs"]!.AsArray(), Is.Empty);
            Assert.That(envBuilds, Is.EqualTo(0), "preflight must certify regeneration prerequisites via HasFullStateForBlock without executing blocks");
            Assert.That(afterPrune.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
        }
    }

    [Test]
    public async Task Query_derive_from_state_warm_receipt_cache_eviction_without_remove_receipts_returns_not_found()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong head = chain.BlockTree.Head!.Number;
        Block targetBlock = chain.BlockTree.FindBlock(4UL)!;
        Assert.That(targetBlock.Transactions, Is.Not.Empty);

        // Simulate PersistentReceiptStorage with DeriveFromState=true where InsertDeferred populates _receiptsCache
        // without writing the receipt body to disk; LRU eviction drops HasBlock to false without changing RemovalVersion.
        bool cacheWarm = true;
        IReceiptStorage ephemeralStorage = Substitute.For<IReceiptStorage>();
        ephemeralStorage.RemovalVersion.Returns(0L);
        ephemeralStorage.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(_ => cacheWarm);
        ephemeralStorage.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(ci => cacheWarm ? chain.ReceiptStorage.Get(ci.Arg<Block>()) : []);

        Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<ReceiptsRegenerationEnv> failingEnv =
            Substitute.For<Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<ReceiptsRegenerationEnv>>();
        failingEnv.TryBuildAndOverrideAtTarget(Arg.Any<BlockHeader>(), Arg.Any<Dictionary<Address, AccountOverride>?>(), out Arg.Any<Nethermind.State.OverridableEnv.Scope<ReceiptsRegenerationEnv>?>())
            .Returns(false);
        ReceiptsRegenerator regenerator = new(
            failingEnv,
            chain.SpecProvider,
            new Nethermind.Blockchain.Receipts.ReceiptsRootCalculator(),
            chain.Container.Resolve<Nethermind.Crypto.IEthereumEcdsa>(),
            Nethermind.Consensus.NoPoS.Instance,
            Nethermind.Logging.LimboLogs.Instance);
        RegeneratingReceiptFinder regeneratingFinder = new(
            ephemeralStorage,
            chain.BlockFinder,
            regenerator);

        ulong fullStateFloor = 0;
        Nethermind.Facade.IBlockchainBridge bridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
        bridge.HasFullStateForBlock(Arg.Any<BlockHeader>()).Returns(ci => ci.Arg<BlockHeader>().Number >= fullStateFloor);
        bridge.RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>()).Returns(ci => chain.Bridge.RecoverTxSender(ci.ArgAt<Transaction>(0), ci.ArgAt<bool>(1)));

        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(
            new ChainHead(head, chain.BlockTree.Head.Hash!),
            new ResourceAvailability(false, head),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, head)));

        IQueryRpcModule module = new QueryRpcModule(
            chain.BlockFinder,
            bridge,
            regeneratingFinder,
            chain.Container.Resolve<ILogFinder>(),
            chain.Container.Resolve<FilterStore>(),
            new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            new JsonRpcConfig { Timeout = -1 },
            chain.Container.Resolve<ILogIndexStorage>(),
            capabilitiesProvider: caps,
            receiptConfig: new ReceiptConfig { StoreReceipts = true, DeriveFromState = true },
            receiptStorage: ephemeralStorage);

        object nonMatchingStatusQuery = new
        {
            fromBlock = "0x4",
            toBlock = "0x4",
            filter = new { to = new Address("0x000000000000000000000000000000000000dead").ToString(true, false) },
            fields = new { transactions = new[] { "status" } },
        };

        // Case 1: Warm _receiptsCache + live parent state -> succeeds, then LRU eviction + parent state expiry (with unchanged RemovalVersion) -> -32001.
        JsonNode warmWithState = Result(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", nonMatchingStatusQuery));
        cacheWarm = false;
        fullStateFloor = 4;
        using JsonDocument afterEviction1 = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", nonMatchingStatusQuery));

        // Case 2: Warm _receiptsCache with already-expired parent state -> succeeds without caching durable receipt, then LRU eviction -> -32001.
        cacheWarm = true;
        JsonNode warmWithoutState = Result(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", nonMatchingStatusQuery));
        cacheWarm = false;
        using JsonDocument afterEviction2 = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryTransactions", nonMatchingStatusQuery));

        // Case 3: Durable disk-backed receipts below snap pivot (HasDurableBlock=true, parent state unavailable)
        // MUST be cached against RemovalVersion so paging does not re-probe HasDurableBlock/HasBlock per page.
        int durableProbes = 0;
        IReceiptStorage durableStorage = Substitute.For<IReceiptStorage>();
        durableStorage.RemovalVersion.Returns(0L);
        durableStorage.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(true);
        durableStorage.HasDurableBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(_ =>
        {
            System.Threading.Interlocked.Increment(ref durableProbes);
            return true;
        });
        durableStorage.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(ci => chain.ReceiptStorage.Get(ci.Arg<Block>()));
        RegeneratingReceiptFinder durableRegenFinder = new(durableStorage, chain.BlockFinder, regenerator);
        IQueryRpcModule durableModule = new QueryRpcModule(
            chain.BlockFinder,
            bridge,
            durableRegenFinder,
            chain.Container.Resolve<ILogFinder>(),
            chain.Container.Resolve<FilterStore>(),
            new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            new JsonRpcConfig { Timeout = -1 },
            chain.Container.Resolve<ILogIndexStorage>(),
            capabilitiesProvider: caps,
            receiptConfig: new ReceiptConfig { StoreReceipts = true, DeriveFromState = true },
            receiptStorage: durableStorage);

        _ = Result(await RpcTest.TestSerializedRequest(durableModule, "eth_queryTransactions", new
        {
            fromBlock = "0x1",
            toBlock = Hex(head),
            target = "0x1",
            fields = new { transactions = new[] { "status" } },
        }));
        int probesAfterPage1 = durableProbes;
        _ = Result(await RpcTest.TestSerializedRequest(durableModule, "eth_queryTransactions", new
        {
            fromBlock = "0x2",
            toBlock = Hex(head),
            target = "0x1",
            fields = new { transactions = new[] { "status" } },
        }));
        int probesDeltaPage2 = durableProbes - probesAfterPage1;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warmWithState["data"]!["transactions"]!.AsArray(), Is.Empty);
            Assert.That(afterEviction1.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
            Assert.That(warmWithoutState["data"]!["transactions"]!.AsArray(), Is.Empty);
            Assert.That(afterEviction2.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
            Assert.That(probesAfterPage1, Is.GreaterThan(0));
            Assert.That(probesDeltaPage2, Is.EqualTo(0), "disk-backed receipts below snap pivot must reuse cached durable coverage");
        }
    }

    [Test]
    public async Task Query_regenerating_logs_warm_cache_fails_after_body_pruning_while_parent_state_remains()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong head = chain.BlockTree.Head!.Number;
        for (ulong n = 1; n <= head; n++)
        {
            Block? blk = chain.BlockTree.FindBlock(n);
            if (blk is not null) chain.ReceiptStorage.RemoveReceipts(blk);
        }

        Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<ReceiptsRegenerationEnv> failingEnv =
            Substitute.For<Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<ReceiptsRegenerationEnv>>();
        failingEnv.TryBuildAndOverrideAtTarget(Arg.Any<BlockHeader>(), Arg.Any<Dictionary<Address, AccountOverride>?>(), out Arg.Any<Nethermind.State.OverridableEnv.Scope<ReceiptsRegenerationEnv>?>())
            .Returns(false);
        ReceiptsRegenerator regenerator = new(
            failingEnv,
            chain.SpecProvider,
            new Nethermind.Blockchain.Receipts.ReceiptsRootCalculator(),
            chain.Container.Resolve<Nethermind.Crypto.IEthereumEcdsa>(),
            Nethermind.Consensus.NoPoS.Instance,
            Nethermind.Logging.LimboLogs.Instance);

        ulong bodyOldest = 0;
        IBlockFinder prunableBlockFinder = new PrunableBodyBlockFinder(chain.BlockFinder, () => bodyOldest);
        RegeneratingReceiptFinder regeneratingFinder = new(
            chain.ReceiptStorage,
            prunableBlockFinder,
            regenerator);

        Nethermind.Facade.IBlockchainBridge bridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
        bridge.HasFullStateForBlock(Arg.Any<BlockHeader>()).Returns(true);

        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(_ => new EthCapabilities(
            new ChainHead(head, chain.BlockTree.Head.Hash!),
            new ResourceAvailability(false, head),
            new ResourceAvailability(false, bodyOldest),
            new ResourceAvailability(false, bodyOldest),
            new ResourceAvailability(false, head)));

        ILogFinder emptyLogFinder = Substitute.For<ILogFinder>();
        emptyLogFinder.FindLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
            .Returns(_ => System.Array.Empty<FilterLog>());

        IQueryRpcModule module = new QueryRpcModule(
            prunableBlockFinder,
            bridge,
            regeneratingFinder,
            emptyLogFinder,
            chain.Container.Resolve<FilterStore>(),
            new BlockForRpcFactory(prunableBlockFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            new JsonRpcConfig { Timeout = -1 },
            chain.Container.Resolve<ILogIndexStorage>(),
            capabilitiesProvider: caps,
            receiptConfig: new ReceiptConfig { StoreReceipts = true, DeriveFromState = true },
            receiptStorage: chain.ReceiptStorage);

        // Warm the RequiresState coverage cache while bodies are present.
        JsonNode warmPage = Result(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = "0x4",
            toBlock = Hex(head),
            filter = new { address = new Address("0x000000000000000000000000000000000000dead").ToString(true, false) },
        }));
        Assert.That(warmPage["data"]!["logs"]!.AsArray(), Is.Empty);

        // Prune block 4's body while flat history still covers its parent state.
        bodyOldest = 5;
        using JsonDocument afterBodyPrune = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryLogs", new
        {
            fromBlock = "0x4",
            toBlock = Hex(head),
            filter = new { address = new Address("0x000000000000000000000000000000000000dead").ToString(true, false) },
        }));
        Assert.That(afterBodyPrune.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
    }

    private sealed class PrunableBodyBlockFinder(IBlockFinder inner, System.Func<ulong> bodyFloor) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public long CanonicalChainVersion => inner.CanonicalChainVersion;
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
        {
            ulong floor = bodyFloor();
            if (blockNumber is { } bn && bn < floor) return null;
            if (floor > 0 && inner.FindHeader(blockHash, options, blockNumber) is { } hdr && hdr.Number < floor) return null;
            return inner.FindBlock(blockHash, options, blockNumber);
        }
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) =>
            blockNumber < bodyFloor() ? null : inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) =>
            blockNumber >= bodyFloor() && inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => bodyFloor();
    }

    [Test]
    public async Task Query_tip_reorg_above_queried_range_succeeds_while_in_range_reorg_rejects()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        Assert.That(tip, Is.GreaterThanOrEqualTo(4UL));

        // 1. A one-block tip reorg at `tip` overlapping a numeric query on `1..(tip - 2)` must NOT fail with -32001.
        bool didTipReorg = false;
        Block tipParent = chain.BlockTree.FindBlock(tip - 1)!;
        Block tipReplacement = Build.A.Block.WithParent(tipParent).WithNonce(777).WithBloom(Bloom.Empty).WithExtraData([7, 7, 7]).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.SuggestBlock(tipReplacement, BlockTreeSuggestOptions.ForceDontSetAsMain), Is.EqualTo(AddBlockResult.Added));
            Assert.That(chain.BlockTree.IsMainChain(tipReplacement.Header), Is.False);
        }
        long versionBeforeTipReorg = chain.BlockTree.CanonicalChainVersion;

        IBlockFinder tipReorgFinder = new CallbackHeaderBlockFinder(chain.BlockTree, bn =>
        {
            if (!didTipReorg && bn == 2)
            {
                didTipReorg = true;
                Assert.That(chain.BlockTree.TryUpdateMainChain(tipReplacement.Header, true, forceUpdateHeadBlock: true, tipReplacement), Is.True);
            }
        });
        IQueryRpcModule tipReorgModule = CreateQueryModule(chain, blockFinder: tipReorgFinder);
        JsonNode stablePage = Result(await RpcTest.TestSerializedRequest(tipReorgModule, "eth_queryBlocks", new
        {
            fromBlock = "0x1",
            toBlock = Hex(tip - 2),
            fields = new { blocks = new[] { "number", "hash" } },
        }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(didTipReorg, Is.True);
            Assert.That(chain.BlockTree.IsMainChain(tipReplacement.Header), Is.True);
            Assert.That(chain.BlockTree.CanonicalChainVersion, Is.GreaterThan(versionBeforeTipReorg));
            Assert.That(Number(stablePage["cursorBlock"]!["number"]!), Is.EqualTo(tip - 2));
            Assert.That(stablePage["data"]!["blocks"]!.AsArray(), Has.Count.EqualTo((int)(tip - 2)));
        }

        // 2. A reorg touching a block INSIDE the queried range (`tip - 1`) MUST still reject with -32001.
        bool didInRangeReorg = false;
        Block deeperParent = chain.BlockTree.FindBlock(tip - 2)!;
        Block deeperReplacement = Build.A.Block.WithParent(deeperParent).WithNonce(888).WithBloom(Bloom.Empty).WithExtraData([8, 8, 8]).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.SuggestBlock(deeperReplacement, BlockTreeSuggestOptions.ForceDontSetAsMain), Is.EqualTo(AddBlockResult.Added));
            Assert.That(chain.BlockTree.IsMainChain(deeperReplacement.Header), Is.False);
        }
        long versionBeforeInRangeReorg = chain.BlockTree.CanonicalChainVersion;

        IBlockFinder inRangeFinder = new CallbackHeaderBlockFinder(chain.BlockTree, bn =>
        {
            if (!didInRangeReorg && bn == 2)
            {
                didInRangeReorg = true;
                Assert.That(chain.BlockTree.TryUpdateMainChain(deeperReplacement.Header, true, forceUpdateHeadBlock: true, deeperReplacement), Is.True);
            }
        });
        IQueryRpcModule inRangeModule = CreateQueryModule(chain, blockFinder: inRangeFinder);
        using JsonDocument inRangeResp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(inRangeModule, "eth_queryBlocks", new
        {
            fromBlock = "0x1",
            toBlock = Hex(tip - 1),
            fields = new { blocks = new[] { "number", "hash" } },
        }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(didInRangeReorg, Is.True);
            Assert.That(chain.BlockTree.IsMainChain(deeperReplacement.Header), Is.True);
            Assert.That(chain.BlockTree.CanonicalChainVersion, Is.GreaterThan(versionBeforeInRangeReorg));
            Assert.That(inRangeResp.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
        }

        // 2b. Switch-and-restore (ABA) reorg inside 1..4 where a temporary branch at block 3 fails the miner filter
        //     and the original chain is restored before block 4. Endpoints (1, 4) and every returned row remain
        //     canonical at final validation, so only IsCanonicalUnchangedThrough's minLevel <= maxBlockNumber rejects it.
        Block orig2 = chain.BlockTree.FindBlock(2UL)!;
        Block orig3 = chain.BlockTree.FindBlock(3UL)!;
        Block orig4 = chain.BlockTree.FindBlock(4UL)!;
        Address altMiner = orig3.Beneficiary == TestItem.AddressF ? TestItem.AddressE : TestItem.AddressF;
        Block alt3 = Build.A.Block.WithParent(orig2).WithBeneficiary(altMiner).WithNonce(999).WithBloom(Bloom.Empty).WithExtraData([9, 9, 9]).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.SuggestBlock(alt3, BlockTreeSuggestOptions.ForceDontSetAsMain), Is.EqualTo(AddBlockResult.Added));
            Assert.That(chain.BlockTree.IsMainChain(alt3.Header), Is.False);
        }

        bool abaSwitched = false;
        bool abaRestored = false;
        IBlockFinder abaFinder = new CallbackHeaderBlockFinder(chain.BlockTree, bn =>
        {
            if (!abaSwitched && bn == 3)
            {
                abaSwitched = true;
                Assert.That(chain.BlockTree.TryUpdateMainChain(alt3.Header, true, forceUpdateHeadBlock: true, alt3), Is.True);
            }
            else if (abaSwitched && !abaRestored && bn == 4)
            {
                abaRestored = true;
                Assert.That(chain.BlockTree.TryUpdateMainChain(orig4.Header, true, forceUpdateHeadBlock: true, orig3, orig4), Is.True);
            }
        });
        IQueryRpcModule abaModule = CreateQueryModule(chain, blockFinder: abaFinder);
        using JsonDocument abaResp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(abaModule, "eth_queryBlocks", new
        {
            fromBlock = "0x1",
            toBlock = "0x4",
            filter = new { miner = orig3.Beneficiary!.ToString(true, false) },
            fields = new { blocks = new[] { "number", "hash" } },
        }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(abaSwitched, Is.True);
            Assert.That(abaRestored, Is.True);
            Assert.That(chain.BlockTree.IsMainChain(orig3.Header), Is.True);
            Assert.That(chain.BlockTree.IsMainChain(orig4.Header), Is.True);
            Assert.That(abaResp.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
        }

        // 2c. Beacon-main sibling ABA swap via BeaconHeaderInsert (setAsMain = false) when slot 0 is also beacon-main.
        //     InsertBlockInfo swaps the beacon sibling into slot 0 without setAsMain, so BlockTree must still track
        //     the canonical slot-0 mutation and reject the inconsistent miner-filtered page with -32001.
        Block beaconAlt3 = Build.A.Block.WithParent(orig2).WithBeneficiary(altMiner).WithNonce(1000).WithBloom(Bloom.Empty).WithExtraData([8, 8, 8]).TestObject;
        Assert.That(chain.BlockTree.Insert(orig3.Header, BlockTreeInsertHeaderOptions.BeaconHeaderInsert), Is.EqualTo(AddBlockResult.Added));
        bool beaconSwitched = false;
        bool beaconRestored = false;
        long versionBeforeBeaconAba = chain.BlockTree.CanonicalChainVersion;
        IBlockFinder beaconAbaFinder = new CallbackHeaderBlockFinder(chain.BlockTree, bn =>
        {
            if (!beaconSwitched && bn == 3)
            {
                beaconSwitched = true;
                chain.BlockTree.Insert(beaconAlt3.Header, BlockTreeInsertHeaderOptions.BeaconHeaderInsert);
            }
            else if (beaconSwitched && !beaconRestored && bn == 4)
            {
                beaconRestored = true;
                chain.BlockTree.Insert(orig3.Header, BlockTreeInsertHeaderOptions.BeaconHeaderInsert);
            }
        });
        IQueryRpcModule beaconAbaModule = CreateQueryModule(chain, blockFinder: beaconAbaFinder);
        using JsonDocument beaconAbaResp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(beaconAbaModule, "eth_queryBlocks", new
        {
            fromBlock = "0x1",
            toBlock = "0x4",
            filter = new { miner = orig3.Beneficiary!.ToString(true, false) },
            fields = new { blocks = new[] { "number", "hash" } },
        }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(beaconSwitched, Is.True);
            Assert.That(beaconRestored, Is.True);
            Assert.That(chain.BlockTree.CanonicalChainVersion, Is.GreaterThan(versionBeforeBeaconAba));
            Assert.That(chain.BlockTree.IsMainChain(orig3.Header), Is.True);
            Assert.That(chain.BlockTree.IsMainChain(orig4.Header), Is.True);
            Assert.That(beaconAbaResp.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
        }

        // 3. Momentary in-flight canonical mutation at entry (-2) waits briefly for a stable version instead of failing.
        int polls = 0;
        IBlockFinder inFlightFinder = new VersionChangingBlockFinder(chain.BlockTree, () =>
            ++polls == 1 ? IBlockFinder.InFlightCanonicalMutationVersion : chain.BlockTree.CanonicalChainVersion);
        IQueryRpcModule inFlightModule = CreateQueryModule(chain, blockFinder: inFlightFinder);
        JsonNode afterWait = Result(await RpcTest.TestSerializedRequest(inFlightModule, "eth_queryBlocks", new
        {
            fromBlock = "0x1",
            toBlock = "0x2",
            fields = new { blocks = new[] { "number" } },
        }));
        Assert.That(afterWait["data"]!["blocks"]!.AsArray(), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Query_logs_partial_page_waits_for_in_flight_final_version_using_request_deadline()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        Assert.That(tip, Is.GreaterThanOrEqualTo(4UL));
        ILogFinder baseLogFinder = chain.Container.Resolve<ILogFinder>();
        ILogIndexStorage noLogIndex = Substitute.For<ILogIndexStorage>();

        // 1. After SlowLogFinder exhausts the scan budget on block 2 (returning cursor 1), an unrelated tip reorg
        //    still in flight for multiple final version reads must use the remaining request deadline and return
        //    the completed partial page rather than failing with -32005.
        Block tipParent = chain.BlockTree.FindBlock(tip - 1)!;
        Block tipReplacement = Build.A.Block.WithParent(tipParent).WithNonce(901).WithBloom(Bloom.Empty).WithExtraData([9, 0, 1]).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.SuggestBlock(tipReplacement, BlockTreeSuggestOptions.ForceDontSetAsMain), Is.EqualTo(AddBlockResult.Added));
            Assert.That(chain.BlockTree.IsMainChain(tipReplacement.Header), Is.False);
        }

        bool tipScanBudgetExhausted = false;
        int tipFinalPolls = 0;
        ILogFinder tipSlowFinder = new BudgetTrackingSlowLogFinder(new SlowLogFinder(baseLogFinder, 2UL), () => tipScanBudgetExhausted = true);
        IBlockFinder tipVersionFinder = new DelegatingVersionBlockFinder(chain.BlockTree, () =>
        {
            if (!tipScanBudgetExhausted) return chain.BlockTree.CanonicalChainVersion;
            int poll = ++tipFinalPolls;
            if (poll == 1) return IBlockFinder.InFlightCanonicalMutationVersion;
            if (poll == 2)
            {
                Assert.That(chain.BlockTree.TryUpdateMainChain(tipReplacement.Header, true, forceUpdateHeadBlock: true, tipReplacement), Is.True);
                return IBlockFinder.InFlightCanonicalMutationVersion;
            }
            return chain.BlockTree.CanonicalChainVersion;
        });
        IQueryRpcModule tipModule = CreateQueryModule(chain, logFinder: tipSlowFinder, logIndex: noLogIndex, blockFinder: tipVersionFinder, rpcConfig: new JsonRpcConfig { Timeout = 200 });
        JsonNode partialPage = Result(await RpcTest.TestSerializedRequest(tipModule, "eth_queryLogs", new
        {
            fromBlock = "0x1",
            toBlock = Hex(tip - 2),
        }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tipScanBudgetExhausted, Is.True);
            Assert.That(tipFinalPolls, Is.GreaterThanOrEqualTo(3));
            Assert.That(chain.BlockTree.IsMainChain(tipReplacement.Header), Is.True);
            Assert.That(Number(partialPage["cursorBlock"]!["number"]!), Is.EqualTo(1UL));
        }

        // 2. Under the same expired scan budget + in-flight final version reads, a reorg touching the queried range
        //    must still be rejected with -32001 once the mutation settles.
        Block deeperParent = chain.BlockTree.FindBlock(tip - 2)!;
        Block deeperReplacement = Build.A.Block.WithParent(deeperParent).WithNonce(902).WithBloom(Bloom.Empty).WithExtraData([9, 0, 2]).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.SuggestBlock(deeperReplacement, BlockTreeSuggestOptions.ForceDontSetAsMain), Is.EqualTo(AddBlockResult.Added));
            Assert.That(chain.BlockTree.IsMainChain(deeperReplacement.Header), Is.False);
        }

        bool inRangeScanBudgetExhausted = false;
        int inRangeFinalPolls = 0;
        ILogFinder inRangeSlowFinder = new BudgetTrackingSlowLogFinder(new SlowLogFinder(baseLogFinder, 2UL), () => inRangeScanBudgetExhausted = true);
        IBlockFinder inRangeVersionFinder = new DelegatingVersionBlockFinder(chain.BlockTree, () =>
        {
            if (!inRangeScanBudgetExhausted) return chain.BlockTree.CanonicalChainVersion;
            int poll = ++inRangeFinalPolls;
            if (poll == 1) return IBlockFinder.InFlightCanonicalMutationVersion;
            if (poll == 2)
            {
                Assert.That(chain.BlockTree.TryUpdateMainChain(deeperReplacement.Header, true, forceUpdateHeadBlock: true, deeperReplacement), Is.True);
                return IBlockFinder.InFlightCanonicalMutationVersion;
            }
            return chain.BlockTree.CanonicalChainVersion;
        });
        IQueryRpcModule inRangeModule = CreateQueryModule(chain, logFinder: inRangeSlowFinder, logIndex: noLogIndex, blockFinder: inRangeVersionFinder, rpcConfig: new JsonRpcConfig { Timeout = 200 });
        using JsonDocument inRangeResp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(inRangeModule, "eth_queryLogs", new
        {
            fromBlock = "0x1",
            toBlock = Hex(tip - 1),
        }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(inRangeScanBudgetExhausted, Is.True);
            Assert.That(inRangeFinalPolls, Is.GreaterThanOrEqualTo(3));
            Assert.That(chain.BlockTree.IsMainChain(deeperReplacement.Header), Is.True);
            Assert.That(inRangeResp.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.StandardResourceNotFound));
        }
    }

    private sealed class BudgetTrackingSlowLogFinder(ILogFinder inner, System.Action onBudgetExhausted) : ILogFinder
    {
        public IEnumerable<FilterLog> FindLogs(LogFilter filter, CancellationToken cancellationToken = default) =>
            inner.FindLogs(filter, cancellationToken);

        public IEnumerable<FilterLog> FindLogs(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, CancellationToken cancellationToken = default)
        {
            try
            {
                return inner.FindLogs(filter, fromBlock, toBlock, cancellationToken);
            }
            catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                onBudgetExhausted();
                throw;
            }
        }
    }

    private sealed class DelegatingVersionBlockFinder(IBlockFinder inner, System.Func<long> version) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public long CanonicalChainVersion => version();
        public bool IsCanonicalUnchangedThrough(long fromVersion, long toVersion, ulong maxBlockNumber) =>
            inner.IsCanonicalUnchangedThrough(fromVersion, toVersion, maxBlockNumber);
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => inner.GetLowestBlock();
    }

    [Test]
    public async Task Query_blocks_caller_cancellation_during_final_canonical_check_aborts_immediately()
    {
        using TestRpcBlockchain chain = await QueryChain();
        ulong tip = chain.BlockTree.Head!.Number;
        Assert.That(tip, Is.GreaterThanOrEqualTo(4UL));

        // 1. Multi-block page: canceling the caller token on the first IsMainChain(Hash256, ...) lookup
        //    must stop before inspecting remaining blocks and throw OperationCanceledException instead of returning success.
        using CancellationTokenSource multiCts = new();
        int multiHashLookups = 0;
        IBlockFinder multiFinder = new CancelOnHashMainChainBlockFinder(chain.BlockFinder, () =>
        {
            multiHashLookups++;
            multiCts.Cancel();
        });
        IQueryRpcModule multiModule = CreateQueryModule(chain, blockFinder: multiFinder);
        using JsonDocument multiReq = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            fromBlock = "0x1",
            toBlock = Hex(tip),
            fields = new { blocks = new[] { "number", "hash" } },
        }));
        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<System.OperationCanceledException>(() => multiModule.eth_queryBlocks(multiReq.RootElement, multiCts.Token));
            Assert.That(multiHashLookups, Is.EqualTo(1));
        }

        // 2. Single-block page: canceling during the only IsMainChain(Hash256, ...) lookup must still abort before returning success.
        using CancellationTokenSource singleCts = new();
        int singleHashLookups = 0;
        IBlockFinder singleFinder = new CancelOnHashMainChainBlockFinder(chain.BlockFinder, () =>
        {
            singleHashLookups++;
            singleCts.Cancel();
        });
        IQueryRpcModule singleModule = CreateQueryModule(chain, blockFinder: singleFinder);
        using JsonDocument singleReq = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            fromBlock = "0x1",
            toBlock = "0x1",
            fields = new { blocks = new[] { "number", "hash" } },
        }));
        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<System.OperationCanceledException>(() => singleModule.eth_queryBlocks(singleReq.RootElement, singleCts.Token));
            Assert.That(singleHashLookups, Is.EqualTo(1));
        }
    }

    private sealed class CancelOnHashMainChainBlockFinder(IBlockFinder inner, System.Action onHashMainChain) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public long CanonicalChainVersion => inner.CanonicalChainVersion;
        public bool IsCanonicalUnchangedThrough(long fromVersion, long toVersion, ulong maxBlockNumber) =>
            inner.IsCanonicalUnchangedThrough(fromVersion, toVersion, maxBlockNumber);
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(System.ReadOnlyMemory<ulong> blockNumbers, System.Func<System.ReadOnlySpan<byte>, bool> bloomMatches, System.Memory<BlockHeader?> headers, System.Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true)
        {
            onHashMainChain();
            return inner.IsMainChain(blockHash, throwOnMissingHash);
        }
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => inner.GetLowestBlock();
    }

    private static IQueryRpcModule CreateQueryModule(TestRpcBlockchain chain, IStoredTraceSource? traces = null, ILogFinder? logFinder = null, IJsonRpcConfig? rpcConfig = null, ILogIndexStorage? logIndex = null, IReceiptFinder? receipts = null, IEthCapabilitiesProvider? caps = null, IReceiptConfig? receiptConfig = null, IBlockFinder? blockFinder = null, IReceiptStorage? receiptStorage = null, IBlockTimestampMsProvider? blockTimestampMsProvider = null) => new QueryRpcModule(
        blockFinder ?? chain.BlockFinder,
        chain.Bridge,
        receipts ?? chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey),
        logFinder ?? chain.Container.Resolve<ILogFinder>(),
        chain.Container.Resolve<FilterStore>(),
        chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(blockFinder ?? chain.BlockFinder, blockTimestampMsProvider ?? NullBlockTimestampMsProvider.Instance),
        chain.SpecProvider,
        rpcConfig ?? chain.RpcConfig,
        logIndex ?? chain.Container.Resolve<ILogIndexStorage>(),
        traces,
        caps,
        receiptConfig,
        receiptStorage,
        blockTimestampMsProvider);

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
