// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Nodes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc.Modules;
using Nethermind.Serialization.Json;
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
    private IReadOnlyList<JsonRpcGenerator.RpcMethod> _methods = null!;

    private JsonArray DocumentMethods => _document["methods"]!.AsArray();

    [OneTimeSetUp]
    public void GenerateDocument()
    {
        string root = Path.Combine(Path.GetTempPath(), $"nethermind-openrpc-{Guid.NewGuid():N}");

        try
        {
            JsonRpcGenerator.GenerateOpenRpc(root);
            _document = JsonNode.Parse(File.ReadAllText(Directory.GetFiles(Path.Combine(root, "static", "openrpc")).Single()))!.AsObject();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        _methods = JsonRpcGenerator.GetMethods();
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

                Assert.That((bool?)node["x-nethermind-requires-authentication"] ?? false, Is.EqualTo(method.Attribute.RequiresAuthentication), method.Name);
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
