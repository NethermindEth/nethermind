// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Nodes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Filters;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using NJsonSchema;
using NJsonSchema.Validation;
using NUnit.Framework;

namespace Nethermind.DocGen.Test;

[TestFixture]
public class OpenRpcGeneratorTests
{
    private const string ZeroAddress = "0x0000000000000000000000000000000000000000";
    private const string ZeroHash = "0x0000000000000000000000000000000000000000000000000000000000000000";

    private JsonObject _document = null!;
    private byte[] _file = null!;
    private IReadOnlyList<JsonRpcGenerator.RpcMethod> _methods = null!;

    private JsonArray DocumentMethods => _document["methods"]!.AsArray();

    [OneTimeSetUp]
    public void GenerateDocument()
    {
        string root = Path.Combine(Path.GetTempPath(), $"nethermind-openrpc-{Guid.NewGuid():N}");

        try
        {
            JsonRpcGenerator.GenerateOpenRpc(root);
            _file = File.ReadAllBytes(Directory.GetFiles(Path.Combine(root, "static", "openrpc")).Single());
            _document = JsonNode.Parse(_file)!.AsObject();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        _methods = JsonRpcGenerator.GetMethods();
    }

    [Test]
    public void File_is_utf8_without_bom_and_ends_in_one_newline()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_file[0], Is.EqualTo((byte)'{'));
            Assert.That(_file[^2..], Is.EqualTo("}\n"u8.ToArray()));
        }
    }

    [Test]
    public void Document_lists_every_method_once_with_its_chain_variants()
    {
        Dictionary<string, JsonObject> documented = DocumentMethods.Select(m => m!.AsObject()).ToDictionary(m => (string)m["name"]!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(documented.Keys, Is.EquivalentTo(_methods.Where(m => !m.IsVariant).Select(m => m.Name)));

            foreach (JsonRpcGenerator.RpcMethod variant in _methods.Where(m => m.IsVariant))
                Assert.That(documented[variant.Name]["x-nethermind-variants"]?.AsArray().Select(v => (string?)v!["x-nethermind-chain"]),
                    Does.Contain(variant.Chain), variant.Heading);
        }
    }

    [Test]
    public void Every_reference_resolves_to_a_component()
    {
        JsonObject components = _document["components"]!["schemas"]!.AsObject();
        const string prefix = "#/components/schemas/";
        string[] references = [.. Descendants(_document).OfType<JsonObject>().Select(o => (string?)o["$ref"]).OfType<string>().Distinct()];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(references, Is.Not.Empty);
            Assert.That(references, Has.All.StartsWith(prefix));
            Assert.That(references.Select(r => r[prefix.Length..]).Where(c => !components.ContainsKey(c)), Is.Empty);
            // A component is named after the object on the wire, never after the converter that writes it
            Assert.That(components.Select(c => c.Key), Has.None.EndsWith("Converter"));
        }
    }

    [Test]
    public void Params_are_the_parameters_clients_send()
    {
        Dictionary<string, JsonObject> documented = DocumentMethods.Select(m => m!.AsObject()).ToDictionary(m => (string)m["name"]!);

        using (Assert.EnterMultipleScope())
        {
            foreach (JsonRpcGenerator.RpcMethod method in _methods.Where(m => !m.IsVariant))
            {
                Assert.That(documented[method.Name]["params"]!.AsArray().Select(p => (string?)p!["name"]),
                    Is.EqualTo(JsonRpcGenerator.GetJsonParameters(method.Method).Select(p => p.Name)), method.Name);
            }
        }
    }

    [Test]
    public void Every_default_is_valid_for_its_parameter()
    {
        (string Method, JsonObject Parameter)[] defaults = [.. DocumentMethods
            .SelectMany(m => m!["params"]!.AsArray().Select(p => ((string)m["name"]!, p!.AsObject())))
            .Where(p => p.Item2["schema"]!.AsObject().ContainsKey("default"))];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(defaults, Is.Not.Empty);

            foreach ((string method, JsonObject parameter) in defaults)
            {
                JsonNode schema = parameter["schema"]!;
                Assert.That(Validate(schema, schema["default"]?.ToJsonString() ?? "null"), Is.Empty, $"{method}({parameter["name"]})");
            }
        }
    }

    [Test]
    public void Extensions_state_the_method_attributes()
    {
        Dictionary<string, JsonObject> documented = DocumentMethods.Select(m => m!.AsObject()).ToDictionary(m => (string)m["name"]!);

        using (Assert.EnterMultipleScope())
        {
            foreach (JsonRpcGenerator.RpcMethod method in _methods.Where(m => !m.IsVariant))
            {
                JsonObject node = documented[method.Name];

                bool isEngine = method.Module == "engine";
                bool isAuthenticated = isEngine || method.Attribute.RequiresAuthentication;
                bool isHttp = method.Attribute.Availability.HasFlag(RpcEndpoint.Http);

                // The Engine API port authenticates every request with a JWT; a method without HTTP is called over WebSocket
                Assert.That((bool?)node["x-nethermind-requires-authentication"] ?? false, Is.EqualTo(isAuthenticated), method.Name);
                // The Engine API port serves a module other than engine only when JsonRpc.EngineEnabledModules lists it
                if (method.Attribute.RequiresAuthentication)
                    Assert.That((string?)node["description"], Does.Contain($"`{method.Module}` added to `JsonRpc.EngineEnabledModules`"), method.Name);
                Assert.That((string?)node["servers"]?[0]?["url"],
                    isAuthenticated || !isHttp ? Is.EqualTo($"{(isHttp ? "http" : "ws")}://localhost:{(isAuthenticated ? 8551 : 8545)}") : Is.Null, method.Name);
                Assert.That((bool?)node["x-nethermind-implemented"] ?? true, Is.EqualTo(method.Attribute.IsImplemented), method.Name);
                Assert.That(node.ContainsKey("x-nethermind-transports"), Is.EqualTo(method.Attribute.Availability != RpcEndpoint.All), method.Name);
            }
        }
    }

    private static IEnumerable<TestCaseData> WireValues()
    {
        static TestCaseData Result(string method, string json, bool valid) =>
            new TestCaseData(method, null, json, valid).SetArgDisplayNames(method, "result", json, valid ? "valid" : "invalid");

        static TestCaseData Param(string method, string parameter, string json, bool valid) =>
            new TestCaseData(method, parameter, json, valid).SetArgDisplayNames(method, parameter, json, valid ? "valid" : "invalid");

        // A block or blob the node does not have is a null item
        foreach (string method in new[]
        {
            "engine_getPayloadBodiesByHashV1", "engine_getPayloadBodiesByHashV2", "engine_getPayloadBodiesByRangeV1", "engine_getPayloadBodiesByRangeV2",
            "engine_getBlobsV1", "engine_getBlobsV3", "engine_getBlobsV4",
        })
            yield return Result(method, "[null]", true);

        // A missing blob fails the whole V2 request instead
        yield return Result("engine_getBlobsV2", "null", true);
        yield return Result("engine_getBlobsV2", "[null]", false);
        yield return Result("engine_getBlobsV4", """[{"blob_cells":[null],"proofs":[null]}]""", true);

        // With `file`, the list goes to the file instead
        yield return Result("debug_getBadBlocks", "null", true);
        yield return Result("debug_getBadBlocks", "[]", true);

        // A JavaScript or native tracer writes its own result in place of the struct-log object
        yield return Result("debug_traceTransaction", "[]", true);
        yield return Result("debug_traceCall", "7", true);
        yield return Result("debug_traceBlockByNumber", $$"""[{"result":[],"txHash":"{{ZeroHash}}"}]""", true);

        // A failed trace writes `error`, beside `result: null` when the collection includes error results
        yield return Result("debug_traceBlockByNumber", $$"""[{"error":"execution reverted","txHash":"{{ZeroHash}}"}]""", true);
        yield return Result("debug_traceBlockByNumber", $$"""[{"error":"execution reverted","result":null,"txHash":"{{ZeroHash}}"}]""", true);
        yield return Result("debug_traceBlockByNumber", $$"""[{"error":1,"txHash":"{{ZeroHash}}"}]""", false);

        // A batch or transaction the node has no record of is a successful null
        foreach (string method in new[]
        {
            "taikoAuth_lastL1OriginByBatchID", "taikoAuth_lastCertainL1OriginByBatchID", "taikoAuth_lastBlockIDByBatchID",
            "taikoAuth_lastCertainBlockIDByBatchID", "eth_getTransactionAndReceiptProof",
        })
            yield return Result(method, "null", true);

        // `false` when not syncing, never `true`
        yield return Result("eth_syncing", "false", true);
        yield return Result("eth_syncing", "true", false);

        // The readers accept null for members the writers never write as null
        yield return Param("eth_call", "stateOverride", $$$"""{"{{{ZeroAddress}}}":{"nonce":null}}""", true);
        yield return Param("debug_traceTransaction", "options", """{"disableStack":null}""", true);
        yield return Param("debug_traceTransaction", "options", """{"limit":null}""", true);
        yield return Param("debug_traceTransaction", "options", """{"disableStack":"yes"}""", false);
        // Without GethTraceOptionsConverter, the options are read as GethTraceOptions, whose booleans reject null
        yield return Param("debug_simulateV1", "options", """{"disableStack":null}""", false);
        yield return Param("debug_traceCallMany", "options", """{"disableStack":null}""", false);
        yield return Param("debug_traceCallMany", "options", """{"disableStack":true}""", true);

        // Only the request form of a type used both ways admits them
        yield return Result("eth_getTransactionReceipt", """{"blockHash":null}""", false);
        yield return Param("debug_insertReceipts", "receiptForRpc", """[{"blockHash":null}]""", true);

        // Quantity schemas are the canonical hex form
        yield return Param("admin_importEraHistory", "from", "\"0x0\"", true);
        yield return Param("admin_importEraHistory", "from", "\"0x00\"", false);
        yield return Result("eth_blockNumber", "\"0x1\"", true);

        // Byte data is whole bytes, as EIP-1474 DATA
        foreach ((string data, bool valid) in new[] { ("0x", true), ("0x01", true), ("0x0f", true), ("0x1", false), ("0xf", false) })
            yield return Result("eth_getCode", $"\"{data}\"", valid);

        // Within maps too, such as the slots of eth_getStorageValues and the values of a Parity state diff
        string address = $"0x{new string('0', 40)}";
        string slot = $"0x{new string('0', 64)}";
        foreach ((string data, bool valid) in new[] { (slot, true), ("0x01", false), ("0x1", false) })
            yield return Result("eth_getStorageValues", $$"""{"{{address}}":["{{data}}"]}""", valid);
        string StateDiff(JsonNode code, JsonObject storage) => new JsonObject
        {
            ["stateDiff"] = new JsonObject { [address] = new JsonObject { ["balance"] = "=", ["code"] = code, ["nonce"] = "=", ["storage"] = storage } },
        }.ToJsonString();
        foreach ((string data, bool valid) in new[] { ("0x01", true), ("0x1", false) })
            yield return Result("trace_replayTransaction", StateDiff(new JsonObject { ["+"] = data }, []), valid);
        foreach ((string data, bool valid) in new[] { (slot, true), ("0x1", false) })
            yield return Result("trace_replayTransaction", StateDiff("=", new JsonObject { [slot] = new JsonObject { ["*"] = new JsonObject { ["from"] = slot, ["to"] = data } } }), valid);

        // A response object has every member its writer always writes
        yield return Result("eth_getTransactionReceipt", "{}", false);
        yield return Param("debug_insertReceipts", "receiptForRpc", "[{}]", true);

        // XdcEpochNumberConverter reads a JSON number in any mode
        yield return Param("XDPoS_getBlockInfoByEpochNum", "epochNumber", "7", true);
        yield return Param("XDPoS_getBlockInfoByEpochNum", "epochNumber", "\"0x7\"", true);
        yield return Param("XDPoS_getBlockInfoByEpochNum", "epochNumber", "\"07\"", false);
    }

    [TestCaseSource(nameof(WireValues))]
    public void Schema_admits_exactly_the_values_on_the_wire(string method, string? parameter, string json, bool valid)
    {
        JsonObject node = DocumentMethods.Single(m => (string)m!["name"]! == method)!.AsObject();
        JsonNode schema = parameter is null
            ? node["result"]!["schema"]!
            : node["params"]!.AsArray().Single(p => (string)p!["name"]! == parameter)!["schema"]!;

        Assert.That(Validate(schema, json), valid ? Is.Empty : Is.Not.Empty);
    }

    [Test]
    public void Transaction_result_schema_admits_each_transaction_type(
        [Values(TxType.Legacy, TxType.AccessList, TxType.EIP1559, TxType.Blob, TxType.SetCode)] TxType type)
    {
        Transaction transaction = new()
        {
            Type = type,
            ChainId = 1,
            Nonce = 1,
            GasLimit = 21_000,
            GasPrice = 1,
            DecodedMaxFeePerGas = 1,
            To = Address.Zero,
            Value = 1,
            Data = Array.Empty<byte>(),
            SenderAddress = Address.Zero,
            Signature = new Signature(1, 1, 27),
            Hash = Keccak.Zero,
            AccessList = type is TxType.Legacy ? null : AccessList.Empty,
            MaxFeePerBlobGas = type is TxType.Blob ? 1 : null,
            BlobVersionedHashes = type is TxType.Blob ? [new byte[32]] : null,
            AuthorizationList = type is TxType.SetCode ? [new AuthorizationTuple(1, Address.Zero, 0, 0, 1, 1)] : null,
        };
        string json = new EthereumJsonSerializer().Serialize(TransactionForRpc.FromTransaction(transaction, new TransactionForRpcContext(1)));
        JsonNode schema = DocumentMethods.Single(m => (string)m!["name"]! == "eth_getTransactionByHash")!["result"]!["schema"]!;

        Assert.That(Validate(schema, json), Is.Empty, json);
    }

    [Test]
    public void Transaction_result_schema_rejects_a_type_without_its_fields(
        [Values(TxType.AccessList, TxType.EIP1559, TxType.Blob, TxType.SetCode)] TxType type)
    {
        Transaction transaction = new()
        {
            Type = TxType.Legacy,
            Nonce = 1,
            GasLimit = 21_000,
            GasPrice = 1,
            To = Address.Zero,
            Value = 1,
            Data = Array.Empty<byte>(),
            SenderAddress = Address.Zero,
            Signature = new Signature(1, 1, 27),
            Hash = Keccak.Zero,
        };
        JsonObject json = JsonNode.Parse(new EthereumJsonSerializer().Serialize(TransactionForRpc.FromTransaction(transaction, new TransactionForRpcContext(1))))!.AsObject();
        json["type"] = $"0x{(byte)type:x}";

        Assert.That(Validate(ResultSchema("eth_getTransactionByHash"), json.ToJsonString()), Is.Not.Empty, json.ToJsonString());
    }

    [TestCase("engine_getPayloadV2")]
    [TestCase("engine_getPayloadV3")]
    [TestCase("engine_getPayloadV4")]
    [TestCase("engine_getPayloadV5")]
    [TestCase("engine_getPayloadV6")]
    public void GetPayload_result_schema_requires_the_execution_payload(string method)
    {
        JsonNode schema = ResultSchema(method);

        while (schema["$ref"] is JsonNode reference)
            schema = _document["components"]!["schemas"]![((string)reference!)["#/components/schemas/".Length..]]!;

        Assert.That(schema["required"]?.AsArray().Select(n => (string?)n), Does.Contain("executionPayload"), schema.ToJsonString());
    }

    private static IEnumerable<TestCaseData> SerializedResults()
    {
        TxReceipt txReceipt = new()
        {
            TxType = TxType.EIP1559,
            StatusCode = 1,
            BlockHash = Keccak.Zero,
            TxHash = Keccak.Zero,
            BlockNumber = 1,
            Index = 0,
            GasUsed = 21_000,
            GasUsedTotal = 21_000,
            Sender = Address.Zero,
            Recipient = Address.Zero,
            Bloom = Bloom.Empty,
            Logs = [new LogEntry(Address.Zero, [1], [Keccak.Zero])],
        };
        yield return new TestCaseData("eth_getTransactionReceipt", new ReceiptForRpc(Keccak.Zero, txReceipt, 1, new TxGasInfo(1, null, null)))
            .SetArgDisplayNames("receipt");

        // The writer omits a null reference member, whatever its annotation, such as `from` and the logs' `transactionHash`
        yield return new TestCaseData("eth_getTransactionReceipt",
                new ReceiptForRpc(Keccak.Zero, new TxReceipt { Logs = [new LogEntry(Address.Zero, [], [])] }, 0, new TxGasInfo(null, null, null)))
            .SetArgDisplayNames("receipt without references");
        yield return new TestCaseData("eth_getBlockByNumber", new BlockForRpc { Withdrawals = [new Withdrawal()] })
            .SetArgDisplayNames("block without references");

        BlockHeader header = new(Keccak.Zero, Keccak.OfAnEmptySequenceRlp, Address.Zero, 0, 1, 30_000_000, 1, [])
        {
            Hash = Keccak.Zero,
            Bloom = Bloom.Empty,
            StateRoot = Keccak.EmptyTreeHash,
            TxRoot = Keccak.EmptyTreeHash,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            MixHash = Keccak.Zero,
            BaseFeePerGas = 1,
        };
        Transaction transaction = new()
        {
            Type = TxType.EIP1559,
            ChainId = 1,
            GasLimit = 21_000,
            DecodedMaxFeePerGas = 1,
            To = Address.Zero,
            Data = new byte[] { 1 },
            SenderAddress = Address.Zero,
            Signature = new Signature(1, 1, 27),
            Hash = Keccak.Zero,
            AccessList = AccessList.Empty,
        };
        Block block = new(header, new BlockBody([transaction], []));
        yield return new TestCaseData("eth_getBlockByNumber", new BlockForRpc(block, totalDifficulty: null, false, MainnetSpecProvider.Instance))
            .SetArgDisplayNames("block with transaction hashes");
        yield return new TestCaseData("eth_getBlockByNumber", new BlockForRpc(block, totalDifficulty: null, true, MainnetSpecProvider.Instance))
            .SetArgDisplayNames("block with transactions");
        yield return new TestCaseData("eth_getBlockByNumber", new BlockForRpc(block, totalDifficulty: null, false, MainnetSpecProvider.Instance) { Step = 1 })
            .SetArgDisplayNames("block with step");
        yield return new TestCaseData("eth_getLogs", new[] { new FilterLog(0, 1, 1, Keccak.Zero, 0, Keccak.Zero, Address.Zero, [1], [Keccak.Zero]) })
            .SetArgDisplayNames("log");
        yield return new TestCaseData("eth_syncing", new SyncingResult { IsSyncing = true, StartingBlock = 0, CurrentBlock = 1, HighestBlock = 2 })
            .SetArgDisplayNames("syncing");
    }

    [TestCaseSource(nameof(SerializedResults))]
    public void Result_schema_admits_the_serialized_result(string method, object result)
    {
        string json = new EthereumJsonSerializer().Serialize(result);

        Assert.That(Validate(ResultSchema(method), json), Is.Empty, json);
    }

    // The block holds either the hashes or the transactions, never both
    [Test]
    public void Block_result_schema_rejects_hashes_mixed_with_transactions()
    {
        object block = SerializedResults().Single(c => c.ArgDisplayNames?[0] == "block with transactions").Arguments[1]!;
        JsonObject json = JsonNode.Parse(new EthereumJsonSerializer().Serialize(block))!.AsObject();
        json["transactions"]!.AsArray().Add(ZeroHash);

        Assert.That(Validate(ResultSchema("eth_getBlockByNumber"), json.ToJsonString()), Is.Not.Empty);
    }

    // ByteConverter writes the frame mode, flags and signature scheme as quantities
    private static IEnumerable<TestCaseData> SerializedComponents()
    {
        yield return new TestCaseData("FrameForRpc", new FrameForRpc { Mode = 2, Flags = 1, Data = new byte[] { 1 } }).SetArgDisplayNames("frame");
        yield return new TestCaseData("FrameSignatureForRpc", new FrameSignatureForRpc { Scheme = 1, Msg = new byte[32], Signature = new byte[65] })
            .SetArgDisplayNames("frame signature");
    }

    [TestCaseSource(nameof(SerializedComponents))]
    public void Component_schema_admits_the_serialized_object(string component, object value)
    {
        string json = new EthereumJsonSerializer().Serialize(value);

        Assert.That(Validate(new JsonObject { ["$ref"] = $"#/components/schemas/{component}" }, json), Is.Empty, json);
    }

    // An odd-length hash among the hashes, or odd-length input in a full transaction
    [TestCase("block with transaction hashes")]
    [TestCase("block with transactions")]
    public void Block_result_schema_rejects_odd_length_transaction_data(string sample)
    {
        object block = SerializedResults().Single(c => c.ArgDisplayNames?[0] == sample).Arguments[1]!;
        JsonObject json = JsonNode.Parse(new EthereumJsonSerializer().Serialize(block))!.AsObject();
        JsonArray transactions = json["transactions"]!.AsArray();

        if (transactions[0] is JsonObject transaction)
            transaction["input"] = "0x1";
        else
            transactions[0] = $"0x{new string('0', 63)}";

        Assert.That(Validate(ResultSchema("eth_getBlockByNumber"), json.ToJsonString()), Is.Not.Empty);
    }

    [TestCase("eth_getTransactionReceipt", "blockNumber")]
    [TestCase("eth_getTransactionReceipt", "to")]
    [TestCase("eth_getBlockByNumber", "number")]
    [TestCase("eth_getBlockByNumber", "hash")]
    public void Result_schema_rejects_a_result_without_a_member_always_written(string method, string member)
    {
        object result = SerializedResults().First(c => (string)c.Arguments[0]! == method).Arguments[1]!;
        JsonObject json = JsonNode.Parse(new EthereumJsonSerializer().Serialize(result))!.AsObject();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json.Remove(member), Is.True);
            Assert.That(Validate(ResultSchema(method), json.ToJsonString()), Is.Not.Empty);
        }
    }

    private JsonNode ResultSchema(string method) => DocumentMethods.Single(m => (string)m!["name"]! == method)!["result"]!["schema"]!;

    /// <summary>Validates <paramref name="json"/> against a schema of the document, with the components it refers to.</summary>
    private ICollection<ValidationError> Validate(JsonNode schema, string json)
    {
        JsonObject root = new()
        {
            ["allOf"] = new JsonArray(schema.DeepClone()),
            ["definitions"] = _document["components"]!["schemas"]!.DeepClone(),
        };

        return JsonSchema.FromJsonAsync(root.ToJsonString().Replace("#/components/schemas/", "#/definitions/", StringComparison.Ordinal))
            .GetAwaiter().GetResult()
            .Validate(json);
    }

    private static IEnumerable<JsonNode> Descendants(JsonNode node)
    {
        yield return node;

        IEnumerable<JsonNode?> children = node switch
        {
            JsonObject o => o.Select(p => p.Value),
            JsonArray a => a,
            _ => [],
        };

        foreach (JsonNode child in children.OfType<JsonNode>())
        {
            foreach (JsonNode descendant in Descendants(child))
                yield return descendant;
        }
    }
}
