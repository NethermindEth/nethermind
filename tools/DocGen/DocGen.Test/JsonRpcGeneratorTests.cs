// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Consensus.AuRa;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Parity;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using NUnit.Framework;

namespace Nethermind.DocGen.Test;

[TestFixture]
public class JsonRpcGeneratorTests
{
    private string _docsRoot = null!;

    private string RpcDirectory => Path.Combine(_docsRoot, "docs", "interacting", "json-rpc-ns");

    [OneTimeSetUp]
    public void GenerateDocs()
    {
        _docsRoot = Path.Combine(Path.GetTempPath(), $"nethermind-docgen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(RpcDirectory);
        File.WriteAllText(Path.Combine(RpcDirectory, "eth_subscribe.md"), string.Empty);
        File.WriteAllText(Path.Combine(RpcDirectory, "eth_unsubscribe.md"), string.Empty);

        JsonRpcGenerator.Generate(_docsRoot);
    }

    [OneTimeTearDown]
    public void TearDown() => Directory.Delete(_docsRoot, recursive: true);

    [TestCase("eth", "eth_sendTransaction", "Conflicting non-null")]
    [TestCase("eth", "eth_signTransaction", "Conflicting non-null")]
    [TestCase("eth", "eth_fillTransaction", "Conflicting non-null")]
    [TestCase("eth", "eth_call", "A non-null `input` takes precedence over `data`.")]
    [TestCase("eth", "eth_simulateV1", "block). A non-null `input` takes precedence over `data`.")]
    [TestCase("eth", "eth_estimateGas", "A non-null `input` takes precedence over `data`.")]
    [TestCase("eth", "eth_createAccessList", "A non-null `input` takes precedence over `data`.")]
    [TestCase("debug", "debug_traceCall", "A non-null `input` takes precedence over `data`.")]
    [TestCase("trace", "trace_call", "A non-null `input` takes precedence over `data`.")]
    public void Call_and_submission_descriptions_document_alias_and_binding_policy(string ns, string method, string aliasPolicy)
    {
        string doc = File.ReadAllText(Path.Combine(RpcDirectory, $"{ns}.md"));
        string methodDoc = doc.Split($"### {method}\n", 2, StringSplitOptions.None)[1];
        string description = methodDoc[..methodDoc.IndexOf("<Tabs>", StringComparison.Ordinal)];
        Assert.That(description, Does.Contain(aliasPolicy)
            .And.Contain("decoded as byte arrays")
            .And.Contain("during Blob transaction conversion, not JSON decoding")
            .And.Contain("For duplicate fields, the last value is used, except for transaction type selection")
            .And.Not.Contain("For duplicate fields, the last value is used.")
            .And.Not.Contain("Geth"));
    }

    [TestCase("trace", "trace_get", "- `callType`:", "`includeInTrace`")]
    [TestCase("trace", "trace_filter", "- `creationMethod`:", "`isPrecompiled`")]
    [TestCase("trace", "trace_replayTransaction", "- `refundAddress`:", "`includeInTrace`")]
    [TestCase("trace", "trace_simulateV1", "- `traces`:", "- `calls`:")]
    [TestCase("debug", "debug_simulateV1", "- `traces`:", "- `calls`:")]
    [TestCase("eth", "eth_simulateV1", "- `calls`:", "- `traces`:")]
    [TestCase("eth", "eth_getBlockByHash", "- `transactions`: optional array of _string_ (hash), or array of _object_ (transaction, same as `result` in `eth_getTransactionByHash`) when full transactions are requested", "- `hashes`:")]
    [TestCase("debug", "debug_getBadBlocks", "Each `block` carries full transaction objects.", "- `hashes`:")]
    [TestCase("eth", "eth_createAccessList", "- `accessList`: array of _object_", "- `accessList`: _object_")]
    [TestCase("eth", "eth_getProof", "- `storageHash`:", "- `storageRoot`:")]
    [TestCase("eth", "eth_syncing", "`result`: `false` when not syncing, else _object_", "- `isSyncing`:")]
    [TestCase("debug", "debug_getRawBlockAccessList", "`result`: _string_ (hex data)", "- `memory`:")]
    [TestCase("debug", "debug_traceTransaction", "- `structLogs`:", "- `customTracerResult`:")]
    [TestCase("eth", "eth_getHeaderByNumber", "- `nonce`: _string_ (8-byte hex data) or `null`", "- `baseFeePerGas`: _string_ (hex integer) or `null`")]
    [TestCase("eth", "eth_capabilities", "- `deleteStrategy`: optional _object_", "- `deleteStrategy`: _object_")]
    [TestCase("eth", "eth_config", "- `next`: _object_ or `null`", "- `next`: optional")]
    [TestCase("eth", "eth_config", "- `precompiles`: map of _string_ (address)", "`result`: _object_\n\n")]
    [TestCase("trace", "trace_get", "- `from`: _string_ (address)\n", "- `from`: _string_ (address) or `null`")]
    [TestCase("debug", "debug_simulateV1", "- `traces`: array of _object_ (the tracer's own result instead when `tracer` is set)", "- `customTracerResult`:")]
    [TestCase("eth", "eth_getTransactionByHash", "- `gas`: _string_ (hex integer)\n", "(transaction type) or `null`")]
    [TestCase("eth", "eth_getStorageValues", "`result`: map of address to array of _string_ (32-byte hex data)", "- `slots`:")]
    [TestCase("debug", "debug_getRawReceipts", "`result`: array of _string_ (hex data)", "- `receipts`:")]
    [TestCase("txpool", "txpool_content", "each a map of sender address to a map of nonce (decimal, or hash for an EIP-8250 keyed transaction) to _object_ (transaction)", "- `info`:")]
    [TestCase("txpool", "txpool_inspect", "to _string_ (`sender: value wei + gas × gasPrice gas`)", "- `info`:")]
    [TestCase("trace", "trace_replayTransaction", "- `balance`: `\"=\"` (unchanged), or _object_ `{\"+\": value}` (added)", "- `after`:")]
    [TestCase("trace", "trace_replayTransaction", "- `ops`: array of _object_", "- `operations`:")]
    [TestCase("trace", "trace_replayTransaction", "- `push`: array of _string_ (hex integer) or `null`", "- `push`: array of _string_ (hex data)")]
    [TestCase("trace", "trace_replayTransaction", "- `val`: _string_ (hex integer)", "- `val`: _string_ (hex data)")]
    public void Response_documents_wire_shape(string ns, string method, string documented, string notDocumented)
    {
        string response = ReadResponse(ns, method);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Does.Contain(documented));
            Assert.That(response, Does.Not.Contain(notDocumented));
        }
    }

    [TestCase("eth", "eth_getProof", "3. `blockParameter`: _string_ (block number or hash or either of `earliest`, `finalized`, `latest`, `pending`, or `safe`), _object_ (EIP-1898 `{blockHash, requireCanonical}` or `{blockNumber}`), or _integer_ (block number, if `JsonRpc.StrictHexFormat` is `false`)", "`safe`)\n")]
    [TestCase("eth", "eth_getLogs", "- `topics`: array of (_string_ (hash), array of _string_ (hash), or `null`)", "EIP-1898")]
    [TestCase("eth", "eth_newFilter", "- `address`: _string_ (address), array of _string_ (address), or `null`", "EIP-1898")]
    [TestCase("eth", "eth_newFilter", "- `fromBlock`: _string_ (block number or hash or either of `earliest`, `finalized`, `latest`, `pending`, or `safe`) or _integer_ (block number)", "- `topics`: array of array")]
    [TestCase("eth", "eth_newFilter", "- `blockHash`: _string_ (hash, not allowed with `fromBlock` or `toBlock`)", "- `topics`: array of array")]
    [TestCase("eth", "eth_getStorageValues", "1. `requests`: map of address to array of _string_ (hex storage slot), 1 to 1024 slots in total", "- `entries`:")]
    [TestCase("trace", "trace_filter", "- `fromBlock`: _string_ (block number or either of `earliest`, `finalized`, `latest`, or `safe`; `pending` fails with `-32602`), _object_ (EIP-1898 `{blockNumber}`)", "requireCanonical")]
    [TestCase("eth", "eth_getProof", "2. `storageKeys`: array of _string_ (hex storage slot), or a _string_ holding that array as JSON", "- `count`:")]
    [TestCase("eth", "eth_getStorageAt", "2. `positionIndex`: _string_ (hex storage slot)", "- `value`:")]
    [TestCase("eth", "eth_call", "1. `transactionCall`: _object_", "or `null`")]
    public void Parameters_document_accepted_input(string ns, string method, string documented, string notDocumented)
    {
        string parameters = ReadParameters(ns, method);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parameters, Does.Contain(documented));
            Assert.That(parameters, Does.Not.Contain(notDocumented));
        }
    }

    [Test]
    public void Trace_callMany_documents_calls_as_wire_array_of_pairs()
    {
        string doc = File.ReadAllText(Path.Combine(RpcDirectory, "trace.md"));
        int start = doc.IndexOf("### trace_callMany\n", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0));
        int end = doc.IndexOf("\n### ", start + 1, StringComparison.Ordinal);
        string methodDoc = end < 0 ? doc[start..] : doc[start..end];
        int parametersStart = methodDoc.IndexOf("<TabItem value=\"params\"", StringComparison.Ordinal);
        Assert.That(parametersStart, Is.GreaterThanOrEqualTo(0));
        int parametersEnd = methodDoc.IndexOf("</TabItem>", parametersStart, StringComparison.Ordinal);
        Assert.That(parametersEnd, Is.GreaterThan(parametersStart));
        string parameters = methodDoc[parametersStart..parametersEnd];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parameters, Does.Contain("1. `calls`: array of [_object_ (transaction, same as `call` in `trace_call`), array of _string_ (trace type)] pairs"));
            Assert.That(parameters, Does.Not.Contain("- `calls`:"));
            Assert.That(parameters, Does.Contain("2. `blockParameter`: _string_"));
        }
    }

    [TestCase("call", null)]
    [TestCase("create", null)]
    [TestCase("reward", null)]
    [TestCase("suicide", null)]
    [TestCase("call", "execution reverted")]
    public void Replay_response_documents_properties_written_by_each_converter_branch(string actionType, string? error)
    {
        ParityTxTraceFromReplay trace = new()
        {
            TransactionHash = Keccak.Zero,
            Action = new ParityTraceAction
            {
                Type = actionType,
                CallType = actionType,
                CreationMethod = actionType == "create" ? "create" : null,
                Error = error,
                StateGasReservoir = 1,
                Result = error is null ? new ParityTraceResult { Output = [], StateGasUsed = -1 } : null
            },
            VmTrace = new ParityVmTrace { Code = [], Operations = [new ParityVmOperationTrace { StateGasCost = -1, StateUsed = 1 }] }
        };
        using JsonDocument wire = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(trace));
        string response = ReadResponse("trace", "trace_replayTransaction");

        using (Assert.EnterMultipleScope())
        {
            AssertDocumentedProperties(wire.RootElement, response, 2);
            string traceResponse = ReadPropertyBlock(response, "trace", 2);
            AssertDocumentedProperties(wire.RootElement.GetProperty("trace")[0], traceResponse, 4);
            string actionResponse = ReadPropertyBlock(traceResponse, "action", 4);
            AssertDocumentedProperties(wire.RootElement.GetProperty("trace")[0].GetProperty("action"), actionResponse, 6);
            if (error is null)
            {
                string resultResponse = ReadPropertyBlock(traceResponse, "result", 4);
                AssertDocumentedProperties(wire.RootElement.GetProperty("trace")[0].GetProperty("result"), resultResponse, 6);
                Assert.That(resultResponse, Does.Contain("- `stateGasUsed`: optional _string_ (signed hex integer)"));
            }

            string operationResponse = ReadPropertyBlock(ReadPropertyBlock(response, "vmTrace", 2), "ops", 4);
            JsonElement operation = wire.RootElement.GetProperty("vmTrace").GetProperty("ops")[0];
            AssertDocumentedProperties(operation, operationResponse, 6);
            AssertDocumentedProperties(operation.GetProperty("ex"), ReadPropertyBlock(operationResponse, "ex", 6), 8);
        }
    }

    [Test]
    public void Replay_response_documents_exactly_the_members_written_only_sometimes_as_optional()
    {
        // Without a hash and an error, as trace_call writes a successful call
        static JsonDocument Serialize(ParityTraceResult result) => JsonDocument.Parse(new EthereumJsonSerializer().Serialize(new ParityTxTraceFromReplay
        {
            Action = CallAction(result),
            // An operation outside the empty code is written without op
            VmTrace = new ParityVmTrace { Code = [], Operations = [new ParityVmOperationTrace()] }
        }));

        using JsonDocument create = Serialize(new ParityTraceResult { Address = Address.Zero, Code = [], StateGasUsed = -1 });
        using JsonDocument call = Serialize(new ParityTraceResult { Output = [] });
        JsonElement[] roots = [create.RootElement, call.RootElement];
        string response = ReadResponse("trace", "trace_replayTransaction");
        string traceResponse = ReadPropertyBlock(response, "trace", 2);

        using (Assert.EnterMultipleScope())
        {
            AssertOptionalExactlyWhenOmitted(roots, response, 2);
            AssertOptionalExactlyWhenOmitted([.. roots.Select(r => r.GetProperty("trace")[0])], traceResponse, 4);
            AssertOptionalExactlyWhenOmitted([.. roots.Select(r => r.GetProperty("trace")[0].GetProperty("result"))],
                ReadPropertyBlock(traceResponse, "result", 4), 6);
            AssertOptionalExactlyWhenOmitted([.. roots.Select(r => r.GetProperty("vmTrace").GetProperty("ops")[0])],
                ReadPropertyBlock(ReadPropertyBlock(response, "vmTrace", 2), "ops", 4), 6);
        }
    }

    /// <summary>Asserts a member is documented as optional if and only if one of <paramref name="values"/> leaves it out.</summary>
    private static void AssertOptionalExactlyWhenOmitted(JsonElement[] values, string response, int indentation)
    {
        string prefix = $"{new string(' ', indentation)}- `";

        foreach (JsonElement value in values)
            AssertDocumentedProperties(value, response, indentation);

        foreach (string line in response.Split('\n').Where(l => l.StartsWith(prefix, StringComparison.Ordinal)))
        {
            string name = line[prefix.Length..line.IndexOf('`', prefix.Length)];
            Assert.That(line.Contains("`: optional ", StringComparison.Ordinal), Is.EqualTo(values.Any(v => !v.TryGetProperty(name, out _))), line);
        }
    }

    private static IEnumerable<TestCaseData> ResultsWithOmittedMembers()
    {
        ResourceAvailability disabled = new(true);
        yield return new TestCaseData("eth", "eth_capabilities", "state",
            new EthCapabilities(new ChainHead(1, Keccak.Zero), disabled, disabled, disabled, disabled));
        yield return new TestCaseData("eth", "eth_config", "current", new ForkConfigSummary
        {
            Current = new ForkConfig { ActivationTime = 1, BlobSchedule = null, ChainId = 1, ForkId = [0, 0, 0, 0], Precompiles = [], SystemContracts = [] },
            Next = null,
            Last = null
        });
    }

    [TestCaseSource(nameof(ResultsWithOmittedMembers))]
    public void Response_documents_members_omitted_from_wire_as_optional(string ns, string method, string property, object result)
    {
        using JsonDocument wire = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(result));
        string response = ReadResponse(ns, method);
        JsonElement value = wire.RootElement.GetProperty(property);
        const string prefix = "    - `";
        string[] lines = [.. ReadPropertyBlock(response, property, 2).Split('\n').Where(l => l.StartsWith(prefix, StringComparison.Ordinal))];
        string[] omitted = [.. lines.Where(l => !value.TryGetProperty(l[prefix.Length..l.IndexOf('`', prefix.Length)], out _))];

        using (Assert.EnterMultipleScope())
        {
            AssertDocumentedProperties(wire.RootElement, response, 2);
            AssertDocumentedProperties(value, string.Join('\n', lines), 4);
            Assert.That(omitted, Is.Not.Empty);
            Assert.That(omitted, Has.All.Contains("`: optional "));
        }
    }

    private static IEnumerable<TestCaseData> ConverterWrittenResults()
    {
        yield return new TestCaseData("eth", "eth_getProof", new AccountProof());
        yield return new TestCaseData("eth", "eth_syncing", new SyncingResult
        {
            IsSyncing = true,
            SyncedAccounts = 0,
            SyncedStorage = 0,
            SyncedBytecodes = 0,
            HealedTrienodes = 0,
            HealedBytecodes = 0,
            WarpChunksAmount = 0,
            WarpChunksProcessed = 0
        });
    }

    [TestCaseSource(nameof(ConverterWrittenResults))]
    public void Response_documents_properties_written_by_class_converter(string ns, string method, object result)
    {
        using JsonDocument wire = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(result));

        AssertDocumentedPropertiesMatch(wire.RootElement, ReadResponse(ns, method), 2);
    }

    [TestCase("debug_traceTransaction", false)]
    [TestCase("debug_traceBlockByNumber", true)]
    public void Trace_response_documents_struct_log_entries(string method, bool isBlockTrace)
    {
        GethLikeTxTrace trace = CreateTraceWithStructLog();
        using JsonDocument wire = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(
            isBlockTrace ? CreateBlockTraceWithFailure(trace) : (object)trace));
        GethLikeTxTrace preFork = CreateTraceWithStructLog();
        preFork.Eip8037Gas = null;
        using JsonDocument preForkWire = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(preFork));
        string response = ReadResponse("debug", method);
        JsonElement traceElement = isBlockTrace ? wire.RootElement[0].GetProperty("result") : wire.RootElement;
        int indentation = isBlockTrace ? 4 : 2;
        string traceResponse = isBlockTrace ? ReadPropertyBlock(response, "result", 2) : response;

        using (Assert.EnterMultipleScope())
        {
            if (isBlockTrace)
            {
                // A failed trace writes `error` beside a null `result`, so the entry documents both forms
                JsonElement failed = wire.RootElement[1];
                Assert.That(failed.GetProperty("result").ValueKind, Is.EqualTo(JsonValueKind.Null));
                AssertDocumentedProperties(failed, response, 2);

                JsonObject entry = JsonNode.Parse(wire.RootElement[0].GetRawText())!.AsObject();
                entry["error"] = failed.GetProperty("error").GetString();
                using JsonDocument union = JsonDocument.Parse(entry.ToJsonString());
                AssertDocumentedPropertiesMatch(union.RootElement, response, 2);
            }

            AssertDocumentedPropertiesMatch(traceElement, traceResponse, indentation);
            // Before Amsterdam a trace leaves the EIP-8037 totals out, so the response marks them, and only them, optional
            Assert.That(traceElement.EnumerateObject().Select(static p => p.Name).Where(n => !preForkWire.RootElement.TryGetProperty(n, out _)),
                Is.EquivalentTo(new[] { "gasRefund", "regularGasUsed", "stateGasUsed" }));
            AssertOptionalExactlyWhenOmitted([traceElement, preForkWire.RootElement], traceResponse, indentation);
            AssertDocumentedPropertiesMatch(traceElement.GetProperty("structLogs")[0],
                ReadPropertyBlock(traceResponse, "structLogs", indentation), indentation + 2);
            Assert.That(traceResponse.Split('\n'), Has.Some.EqualTo($"{new string(' ', indentation)}- `gas`: _integer_"));
        }
    }

    // A successful trace and a failed one, with the failure written beside a null result
    private static GethLikeTxTraceStreamingResult CreateBlockTraceWithFailure(GethLikeTxTrace trace)
    {
        GethLikeTxTrace failed = new() { TxHash = Keccak.Zero };
        typeof(GethLikeTxTrace).GetProperty("TraceError", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(failed, "execution reverted");
        GethLikeTxTraceStreamingResult result = new([trace, failed]);
        typeof(GethLikeTxTraceStreamingResult).GetProperty("IncludeErrorResult", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(result, true);

        return result;
    }

    private static GethLikeTxTrace CreateTraceWithStructLog() => new()
    {
        TxHash = Keccak.Zero,
        Eip8037Gas = new TwoDimensionalGas(1, 2, 3),
        Entries =
        [
            new GethTxTraceEntry
            {
                Opcode = "SSTORE",
                Error = "out of gas",
                StateGasCost = 1,
                StateGasReservoir = 2,
                Refund = 1,
                Stack = new ReadOnlyMemory<byte>(new byte[32]),
                Memory = new ReadOnlyMemory<byte>(new byte[32]),
                Storage = new Dictionary<UInt256, UInt256> { [UInt256.One] = UInt256.One },
                ReturnData = new ReadOnlyMemory<byte>([1])
            }
        ]
    };

    [Test]
    public void Create_access_list_response_documents_access_list_items()
    {
        AccessList accessList = new AccessList.Builder().AddAddress(Address.Zero).AddStorage(UInt256.One).Build();
        AccessListResultForRpc result = new(AccessListForRpc.FromAccessList(accessList), UInt256.One, null);
        using JsonDocument wire = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(result));
        string accessListResponse = ReadPropertyBlock(ReadResponse("eth", "eth_createAccessList"), "accessList", 2);

        using (Assert.EnterMultipleScope())
        {
            AssertDocumentedPropertiesMatch(wire.RootElement.GetProperty("accessList")[0], accessListResponse, 4);
            Assert.That(accessListResponse, Does.Contain("- `storageKeys`: array of _string_ (32-byte hex data)"));
        }
    }

    [Test]
    public void Generated_writer_is_recognized_by_interface_name(
        [Values(typeof(BlockForRpc), typeof(ReceiptForRpc), typeof(LogEntryForRpc))] Type type) =>
        Assert.That(EthereumJsonSerializer.JsonOptions.GetTypeInfo(type).Converter.GetType()
            .GetInterface(JsonRpcGenerator.GeneratedJsonWriterInterface), Is.Not.Null);

    private static IEnumerable<TestCaseData> MethodOverrides() =>
        JsonRpcGenerator.GetMethodOverrides().Distinct().Select(o => new TestCaseData(o.Table, o.Method).SetArgDisplayNames(o.Table, o.Method));

    [TestCaseSource(nameof(MethodOverrides))]
    public void Validation_fails_when_an_overridden_method_is_gone(string table, string method)
    {
        IReadOnlyList<JsonRpcGenerator.RpcMethod> methods = [.. JsonRpcGenerator.GetMethods().Where(m => m.Name != method)];

        Assert.That(() => JsonRpcGenerator.ValidateOverrides(methods),
            Throws.InvalidOperationException.With.Message.Contains($"{table}: method {method}"));
    }

    [Test]
    public void Validation_fails_when_a_required_namespace_is_gone()
    {
        IReadOnlyList<JsonRpcGenerator.RpcMethod> methods = [.. JsonRpcGenerator.GetMethods().Where(m => m.Page != "ots")];

        Assert.That(() => JsonRpcGenerator.ValidateOverrides(methods),
            Throws.InvalidOperationException.With.Message.Contains("_namespaceRequirements: namespace ots"));
    }

    // A new shared version of a method with version notes, or a new result with nullable items, needs its own entry
    [TestCase("engine_newPayloadV1", "engine_newPayloadV99", "_engineVersionNotes: engine_newPayloadV99 has no note")]
    [TestCase("engine_getPayloadV1", "engine_getPayloadV99", "_engineVersionNotes: engine_getPayloadV99 has no note")]
    [TestCase("engine_getPayloadBodiesByHashV1", "engine_getPayloadBodiesByHashV99", "_nullItemResults: engine_getPayloadBodiesByHashV99 declares nullable result items")]
    [TestCase("engine_getBlobsV1", "engine_getBlobsV99", "_nullItemResults: engine_getBlobsV99 declares nullable result items")]
    public void Validation_fails_for_a_new_method_without_its_entry(string existing, string added, string expected)
    {
        IReadOnlyList<JsonRpcGenerator.RpcMethod> declared = JsonRpcGenerator.GetMethods();
        JsonRpcGenerator.RpcMethod template = declared.Single(m => m.Name == existing && !m.IsVariant);
        IReadOnlyList<JsonRpcGenerator.RpcMethod> methods = [.. declared, template with { Name = added }];

        Assert.That(() => JsonRpcGenerator.ValidateOverrides(methods), Throws.InvalidOperationException.With.Message.Contains(expected));
    }

    [Test]
    public void Validation_fails_when_a_null_item_result_is_no_array()
    {
        IReadOnlyList<JsonRpcGenerator.RpcMethod> declared = JsonRpcGenerator.GetMethods();
        System.Reflection.MethodInfo objectResult = declared.Single(m => m.Name == "engine_getPayloadV1").Method;
        IReadOnlyList<JsonRpcGenerator.RpcMethod> methods = [.. declared.Select(m => m.Name == "engine_getPayloadBodiesByHashV1" ? m with { Method = objectResult } : m)];

        Assert.That(() => JsonRpcGenerator.ValidateOverrides(methods),
            Throws.InvalidOperationException.With.Message.Contains("_nullItemResults: engine_getPayloadBodiesByHashV1 returns no array"));
    }

    // The tables are keyed by name, so a chain-specific variant must keep the result or parameters an entry describes
    [TestCase("_knownResultTypes", "debug_traceBlock", "another result type")]
    [TestCase("_knownResultLabels", "debug_getConfigValue", "another result type")]
    [TestCase("_nullResults", "debug_getBadBlocks", "another result type")]
    [TestCase("_nullItemResults", "engine_getBlobsV1", "another result type")]
    [TestCase("_nonNullItemResults", "engine_getBlobsV2", "another result type")]
    [TestCase("_pendingRejectingMethods", "trace_block", "other parameters")]
    [TestCase("_rawJsonParameters", "eth_subscribe", "other parameters")]
    public void Validation_fails_for_a_variant_unlike_its_overridden_method(string table, string method, string difference)
    {
        IReadOnlyList<JsonRpcGenerator.RpcMethod> declared = JsonRpcGenerator.GetMethods();
        MethodInfo other = declared.Single(m => m.Name == "eth_blockNumber" && !m.IsVariant).Method;
        JsonRpcGenerator.RpcMethod variant = declared.Single(m => m.Name == method && !m.IsVariant) with { Method = other, Chain = "Test", IsVariant = true };

        Assert.That(() => JsonRpcGenerator.ValidateOverrides([.. declared, variant]),
            Throws.InvalidOperationException.With.Message.Contains($"{table}: {method} has a Test variant with {difference}"));
    }

    // A note names the forks where its method starts and stops taking a block, which must be where the method's own fork
    // check changes
    [TestCase("engine_newPayloadV")]
    [TestCase("engine_getPayloadV")]
    public void Version_notes_name_the_forks_the_method_checks(string prefix)
    {
        JsonRpcGenerator.RpcMethod[] methods = [.. JsonRpcGenerator.GetMethods()
            .Where(m => m.Name.StartsWith(prefix, StringComparison.Ordinal) && JsonRpcGenerator.GetVersionNote(m) is not null)];

        Assert.That(methods, Is.Not.Empty);

        using (Assert.EnterMultipleScope())
        {
            foreach (JsonRpcGenerator.RpcMethod method in methods)
            {
                int version = int.Parse(method.Name[prefix.Length..], CultureInfo.InvariantCulture);
                string note = JsonRpcGenerator.GetVersionNote(method)!;
                Match bounds = Regex.Match(note, "[Ff]or a block (?:from (?<from>[A-Z][a-z]+))?(?: and )?(?:before (?<before>[A-Z][a-z]+))?");
                List<string> checkedForks = [];
                bool eip7805 = note.Contains("EIP-7805 enabled", StringComparison.Ordinal);

                if (method.Name == "engine_newPayloadV6")
                {
                    Assert.That(note, Does.Contain("from Amsterdam with EIP-7805 enabled"));
                    Assert.That(bounds.Groups["from"].Value, Is.EqualTo(nameof(Amsterdam)));
                }

                Assert.That(bounds.Groups["from"].Success || bounds.Groups["before"].Success, Is.True, $"{method.Name} names no fork");

                // A block of the fork it is from is taken and one of the fork before is not; the fork it is before the other way round
                foreach ((Group bound, bool isFrom) in new[] { (bounds.Groups["from"], true), (bounds.Groups["before"], false) }.Where(b => b.Item1.Success))
                {
                    NamedReleaseSpec fork = GetFork(bound.Value);
                    IReleaseSpec checkedFork = eip7805 ? GetFork("Eip7805Prototype") : fork;
                    IReleaseSpec checkedParent = eip7805 ? Amsterdam.Instance : fork.Parent!;
                    Assert.That(Takes(method.Method, version, checkedFork, checkedFork.WithdrawalsEnabled), Is.EqualTo(isFrom), $"{method.Name} at {bound.Value}");
                    Assert.That(Takes(method.Method, version, checkedParent, checkedParent.WithdrawalsEnabled), Is.EqualTo(!isFrom), $"{method.Name} before {bound.Value}");
                    checkedForks.Add(bound.Value);
                }

                foreach (Match included in Regex.Matches(note, "including (?<fork>[A-Z][a-z]+)"))
                {
                    NamedReleaseSpec fork = GetFork(included.Groups["fork"].Value);
                    Assert.That(Takes(method.Method, version, fork, fork.WithdrawalsEnabled), Is.True, $"{method.Name} including {fork.Name}");
                    checkedForks.Add(included.Groups["fork"].Value);
                }

                // `withdrawals` must be absent before the fork that brings them and present from it
                foreach (Match withdrawals in Regex.Matches(note, "(?<with>with|without) `withdrawals` (?<side>before|from) (?<fork>[A-Z][a-z]+)"))
                {
                    NamedReleaseSpec fork = GetFork(withdrawals.Groups["fork"].Value);
                    bool with = withdrawals.Groups["with"].Value == "with";
                    bool isFrom = withdrawals.Groups["side"].Value == "from";
                    Assert.That(Takes(method.Method, version, isFrom ? fork : fork.Parent!, with), Is.True, $"{method.Name}: {withdrawals.Value}");
                    Assert.That(Takes(method.Method, version, isFrom ? fork.Parent! : fork, with), Is.False, $"{method.Name}: {withdrawals.Value}");
                    checkedForks.Add(withdrawals.Groups["fork"].Value);
                }

                string[] namedForks = [.. Regex.Matches(note, "[A-Z][a-z]+").Select(m => m.Value).Where(w => GetForkType(w) is not null)];
                Assert.That(namedForks, Is.SubsetOf(checkedForks), $"{method.Name} names a fork no check covers");
            }
        }
    }

    // Whether the method takes a block of the fork, by the check its handler or its payload runs
    private static bool Takes(MethodInfo method, int version, IReleaseSpec spec, bool withWithdrawals)
    {
        if (method.Name.StartsWith("engine_getPayloadV", StringComparison.Ordinal))
        {
            Type handler = typeof(GetPayloadV1Handler).Assembly.GetType($"{typeof(GetPayloadV1Handler).Namespace}.GetPayloadV{version}Handler", throwOnError: true)!;
            MethodInfo validateFork = handler.GetMethod("ValidateFork", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMethodException(handler.Name, "ValidateFork");

            return (bool)validateFork.Invoke(RuntimeHelpers.GetUninitializedObject(handler), [spec])!;
        }

        ExecutionPayload payload = (ExecutionPayload)Activator.CreateInstance(method.GetParameters()[0].ParameterType)!;
        payload.Withdrawals = withWithdrawals ? [] : null;

        // The payload of the methods before Cancun also checks its withdrawals against the fork
        return payload.ValidateForkOnNewPayload(new TestSingleReleaseSpecProvider(spec), version) &&
            (payload.GetType() != typeof(ExecutionPayload) || payload.ValidateParams(spec, version, out _) == Nethermind.Merge.Plugin.Data.ValidationResult.Success);
    }

    [Test]
    public void Payload_attributes_note_gives_each_fork_its_version()
    {
        string note = JsonRpcGenerator.GetVersionNote(JsonRpcGenerator.GetMethods().Single(m => m.Name == "engine_forkchoiceUpdatedV1" && !m.IsVariant))!;
        MatchCollection versions = Regex.Matches(note, "(?<version>[0-9]) (?<from>[A-Z][a-z]+)(?: to (?<to>[A-Z][a-z]+))?");

        Assert.That(versions, Is.Not.Empty);

        using (Assert.EnterMultipleScope())
        {
            foreach (Match version in versions)
            {
                foreach (Group fork in new[] { version.Groups["from"], version.Groups["to"] }.Where(g => g.Success))
                    Assert.That(GetFork(fork.Value).EngineApiForkchoiceVersion, Is.EqualTo(int.Parse(version.Groups["version"].Value, CultureInfo.InvariantCulture)), fork.Value);
            }
        }
    }

    private static NamedReleaseSpec GetFork(string name)
    {
        Type fork = GetForkType(name) ?? throw new AssertionException($"{name} is no fork of Nethermind.Specs");

        return (NamedReleaseSpec)typeof(NamedReleaseSpec<>).MakeGenericType(fork).GetProperty(nameof(Paris.Instance))!.GetValue(null)!;
    }

    private static Type? GetForkType(string name) =>
        typeof(Paris).Assembly.GetType($"{typeof(Paris).Namespace}.{name}") is { } type && type.IsSubclassOf(typeof(NamedReleaseSpec)) ? type : null;

    // A null-item member entry needs a member of that name written as an array, not a renamed one or hex data
    [TestCase(typeof(BlobCellsAndProofs), "blob_cells", true)]
    [TestCase(typeof(BlobCellsAndProofs), "blobCells", false)]
    [TestCase(typeof(BlobAndProofV1), "blob", false)]
    public void Null_item_members_are_array_members(Type type, string member, bool expected) =>
        Assert.That(JsonRpcGenerator.IsArrayMember(type, member), Is.EqualTo(expected));

    private static ParityTraceAction CallAction(ParityTraceResult? result, string? error = null) => new()
    {
        Type = "call",
        CallType = "call",
        From = Address.Zero,
        To = Address.Zero,
        Input = CappedArray<byte>.Empty,
        Error = error,
        Result = result,
        TraceAddress = CappedArray<int>.Empty
    };

    private static IEnumerable<TestCaseData> ResultsWithNullMembers()
    {
        yield return new TestCaseData("eth", "eth_getHeaderByNumber",
            new AuRaBlockHeaderForRpc(new AuRaBlockHeader(Keccak.Zero, Keccak.OfAnEmptySequenceRlp, Address.Zero, 0, 1, 0, 0, [])
            {
                Hash = Keccak.Zero,
                Bloom = Bloom.Empty,
                AuRaSignature = [1]
            }))
            .SetArgDisplayNames("AuRa header");
        yield return new TestCaseData("parity", "parity_pendingTransactions",
            new ParityTransaction(new Transaction { SenderAddress = Address.Zero, Signature = new Signature(1, 1, 27) }, [], null!))
            .SetArgDisplayNames("pending contract creation");
        yield return new TestCaseData("parity", "parity_pendingTransactions",
            new ParityTransaction(new Transaction { SenderAddress = Address.Zero }, [], null!))
            .SetArgDisplayNames("unsigned frame transaction");
        yield return new TestCaseData("eth", "eth_getBlockByNumber", new BlockForRpc())
            .SetArgDisplayNames("pending block");
        yield return new TestCaseData("eth", "eth_getTransactionReceipt", new ReceiptForRpc())
            .SetArgDisplayNames("receipt without recipient");
        yield return new TestCaseData("trace", "trace_get", ParityTxTraceFromStore.FromTxTrace(new ParityLikeTxTrace
        {
            BlockHash = Keccak.Zero,
            Action = new ParityTraceAction { Type = "reward", RewardType = "block", Author = Address.Zero, Result = null, TraceAddress = CappedArray<int>.Empty }
        }).Single()).SetArgDisplayNames("reward trace");
        yield return new TestCaseData("trace", "trace_get", ParityTxTraceFromStore.FromTxTrace(new ParityLikeTxTrace
        {
            BlockHash = Keccak.Zero,
            Action = new ParityTraceAction { Type = "reward", RewardType = "block", Author = Address.Zero, Result = null }
        }).Single()).SetArgDisplayNames("reward trace without trace address");
        yield return new TestCaseData("trace", "trace_replayTransaction", new ParityTxTraceFromReplay { Action = CallAction(null, "Reverted") })
            .SetArgDisplayNames("failed call without state diff or vm trace");
        yield return new TestCaseData("trace", "trace_replayTransaction", new ParityTxTraceFromReplay
        {
            Output = [],
            StateChanges = [],
            Action = CallAction(new ParityTraceResult { Output = [] }),
            VmTrace = new ParityVmTrace { Code = [], Operations = [new ParityVmOperationTrace { Halted = true }, new ParityVmOperationTrace()] }
        }).SetArgDisplayNames("vm trace with halted and empty operations");
    }

    [TestCaseSource(nameof(ResultsWithNullMembers))]
    public void Response_documents_members_written_as_null(string ns, string method, object result)
    {
        using JsonDocument wire = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(result));
        int nullProperties;

        using (Assert.EnterMultipleScope())
            nullProperties = AssertNullPropertiesDocumented(wire.RootElement, ReadResponse(ns, method), 2);

        Assert.That(nullProperties, Is.Not.Zero);
    }

    /// <summary>Asserts each null property of <paramref name="value"/> and of its nested objects is documented as nullable.</summary>
    /// <returns>The number of null properties found.</returns>
    private static int AssertNullPropertiesDocumented(JsonElement value, string response, int indentation)
    {
        string[] lines = response.Split('\n');
        int nullProperties = 0;

        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (property.Value.ValueKind is JsonValueKind.Null)
            {
                nullProperties++;
                Assert.That(lines.Any(line =>
                        line.StartsWith($"{new string(' ', indentation)}- `{property.Name}`:", StringComparison.Ordinal) &&
                        line.EndsWith(" or `null`", StringComparison.Ordinal)), Is.True,
                    $"{property.Name} is written as null but not documented as nullable");
                continue;
            }

            JsonElement[] children = property.Value.ValueKind switch
            {
                JsonValueKind.Object => [property.Value],
                JsonValueKind.Array => [.. property.Value.EnumerateArray().Where(item => item.ValueKind is JsonValueKind.Object)],
                _ => []
            };

            if (children.Length == 0)
                continue;

            string childResponse = ReadPropertyBlock(response, property.Name, indentation);
            foreach (JsonElement child in children)
                nullProperties += AssertNullPropertiesDocumented(child, childResponse, indentation + 2);
        }

        return nullProperties;
    }

    private static void AssertDocumentedProperties(JsonElement value, string response, int indentation)
    {
        foreach (JsonProperty property in value.EnumerateObject())
            Assert.That(response.Split('\n'), Has.Some.StartsWith($"{new string(' ', indentation)}- `{property.Name}`:"),
                $"serialized property {property.Name} is missing from its response object");
    }

    // Holds only for converters that write every member on every call
    private static void AssertDocumentedPropertiesMatch(JsonElement value, string response, int indentation)
    {
        AssertDocumentedProperties(value, response, indentation);

        string prefix = $"{new string(' ', indentation)}- `";

        foreach (string line in response.Split('\n').Where(l => l.StartsWith(prefix, StringComparison.Ordinal)))
        {
            string name = line[prefix.Length..line.IndexOf('`', prefix.Length)];
            Assert.That(value.TryGetProperty(name, out _), Is.True, $"documented property {name} is not serialized");
        }
    }

    private static string ReadPropertyBlock(string response, string property, int indentation)
    {
        string[] lines = response.Split('\n');
        string prefix = $"{new string(' ', indentation)}- `{property}`:";
        int start = Array.FindIndex(lines, line => line.StartsWith(prefix, StringComparison.Ordinal));
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"{property} is missing from its response object");
        int end = start + 1;
        string childIndentation = new(' ', indentation + 2);
        while (end < lines.Length && (string.IsNullOrWhiteSpace(lines[end]) || lines[end].StartsWith(childIndentation, StringComparison.Ordinal)))
            end++;
        return string.Join('\n', lines[(start + 1)..end]);
    }

    private string ReadParameters(string ns, string method)
    {
        string doc = File.ReadAllText(Path.Combine(RpcDirectory, $"{ns}.md"));
        int start = doc.IndexOf($"### {method}\n", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"{method} is not documented");

        int end = doc.IndexOf("\n### ", start + 1, StringComparison.Ordinal);
        string methodDoc = end < 0 ? doc[start..] : doc[start..end];
        int parameters = methodDoc.IndexOf("<TabItem value=\"params\"", StringComparison.Ordinal);
        Assert.That(parameters, Is.GreaterThanOrEqualTo(0), $"{method} has no parameters");

        return methodDoc[parameters..methodDoc.IndexOf("</TabItem>", parameters, StringComparison.Ordinal)];
    }

    private string ReadResponse(string ns, string method)
    {
        string doc = File.ReadAllText(Path.Combine(RpcDirectory, $"{ns}.md"));
        int start = doc.IndexOf($"### {method}\n", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"{method} is not documented");

        int end = doc.IndexOf("\n### ", start + 1, StringComparison.Ordinal);
        string methodDoc = end < 0 ? doc[start..] : doc[start..end];
        int response = methodDoc.IndexOf("<TabItem value=\"response\"", StringComparison.Ordinal);
        Assert.That(response, Is.GreaterThanOrEqualTo(0), $"{method} has no response");

        return methodDoc[response..];
    }
}
