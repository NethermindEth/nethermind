// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Evm;
using Nethermind.JsonRpc.Modules.Rpc;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.Modules.TxPool;
using Nethermind.Serialization.Json;
using Nethermind.State.Proofs;
using Nethermind.Stats.Model;
using Spectre.Console;
using System.Buffers;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Nethermind.DocGen;

internal static class JsonRpcGenerator
{
    private static readonly string[] _assemblies = [
        "Nethermind.Consensus.Clique",
        "Nethermind.Era1",
        "Nethermind.EraE",
        "Nethermind.Flashbots",
        "Nethermind.HealthChecks",
        "Nethermind.JsonRpc"
    ];
    internal const string GeneratedJsonWriterInterface = "Nethermind.Serialization.Json.IGeneratedJsonWriter";
    private const string _objectTypeName = "_object_";
    private const string _blockTags = "`earliest`, `finalized`, `latest`, `pending`, or `safe`";
    private const string _blockNumberIfNotStrict = "_integer_ (block number, if `JsonRpc.StrictHexFormat` is `false`)";
    private const string _txPoolSenders = "_object_ with `pending` and `queued`, each a map of sender address to a map of nonce (decimal, or hash for an EIP-8250 keyed transaction) to ";
    private static readonly SortedSet<string> _guessedTypeNames = [with(StringComparer.Ordinal)];
    private static readonly NullabilityInfoContext _nullabilityContext = new();
    private static readonly Dictionary<Type, string> _knownTypeNames = new()
    {
        [typeof(Address)] = "_string_ (address)",
        [typeof(AddressAsKey)] = "_string_ (address)",
        [typeof(BigInteger)] = "_string_ (decimal integer)",
        [typeof(BlockParameter)] = $"_string_ (block number or hash or either of {_blockTags}), _object_ (EIP-1898 `{{blockHash, requireCanonical}}` or `{{blockNumber}}`), or {_blockNumberIfNotStrict}",
        [typeof(BlockTransactions)] = "array of _string_ (hash), or array of _object_ (transaction, same as `result` in `eth_getTransactionByHash`) when full transactions are requested",
        [typeof(Bloom)] = "_string_ (hex data)",
        [typeof(bool)] = "_boolean_",
        [typeof(byte)] = "_integer_",
        [typeof(byte[])] = "_string_ (hex data)",
        [typeof(byte[][])] = "array of _string_ (hex data)",
        [typeof(Capability)] = "_string_ (protocol/version)",
        [typeof(DateTime)] = "_string_ (date-time)",
        [typeof(DateTimeOffset)] = "_string_ (date-time)",
        [typeof(Dictionary<UInt256, ParityStateChange<byte[]>>)] = $"map of storage slot to {StateChange("_string_ (32-byte hex data)")}",
        [typeof(double)] = "_number_",
        [typeof(double[])] = "array of _number_",
        [typeof(FilterAddress)] = "_string_ (address), array of _string_ (address), or `null`",
        [typeof(FilterBlockBound)] = $"_string_ (block number or hash or either of {_blockTags}) or _integer_ (block number)",
        [typeof(FilterBlockHash)] = "_string_ (hash, not allowed with `fromBlock` or `toBlock`)",
        [typeof(FilterTopics)] = "array of (_string_ (hash), array of _string_ (hash), or `null`)",
        [typeof(Hash256)] = "_string_ (hash)",
        [typeof(Hash256[])] = "array of _string_ (hash)",
        [typeof(HexBytes)] = "_string_ (hex data)",
        [typeof(int)] = "_integer_",
        [typeof(IPAddress)] = "_string_",
        [typeof(long)] = "_string_ (hex integer)",
        [typeof(OwnedByteMemory)] = "_string_ (hex data)",
        [typeof(ParityStateChange<byte[]>)] = StateChange("_string_ (hex data)"),
        [typeof(ParityStateChange<UInt256?>)] = StateChange("_string_ (hex integer)"),
        [typeof(PublicKey)] = "_string_ (node id, no \"0x\" prefix)",
        [typeof(RawReceiptsResult)] = "array of _string_ (hex data)",
        [typeof(Signature)] = "_string_ (hex data)",
        [typeof(StorageIndex)] = "_string_ (hex storage slot)",
        [typeof(StorageKeys)] = "array of _string_ (hex storage slot), or a _string_ holding that array as JSON",
        [typeof(StorageValuesRequest)] = "map of address to array of _string_ (hex storage slot), 1 to 1024 slots in total",
        [typeof(StorageValuesResult)] = "map of address to array of _string_ (32-byte hex data)",
        [typeof(string)] = "_string_",
        [typeof(TimeSpan)] = "_string_ (duration)",
        [typeof(TraceCallManyRequest)] = "array of [_object_ (transaction, same as `call` in `trace_call`), array of _string_ (trace type)] pairs",
        [typeof(TxPoolContent)] = $"{_txPoolSenders}_object_ (transaction)",
        [typeof(TxPoolInspection)] = $"{_txPoolSenders}_string_ (`sender: value wei + gas × gasPrice gas`)",
        [typeof(TxType)] = "_string_ (transaction type)",
        [typeof(uint)] = "_integer_",
        [typeof(ulong)] = "_string_ (hex integer)",
        [typeof(UInt256)] = "_string_ (hex integer)",
        [typeof(ValueHash256)] = "_string_ (hash)",
    };

    // Labels for members whose own converter writes something other than their type's label
    private static readonly Dictionary<Type, string> _knownConverterTypeNames = new()
    {
        [typeof(BlockNonceConverter)] = "_string_ (8-byte hex data)",
        // Internal to Nethermind.JsonRpc, so reached through a member it converts
        [typeof(TraceFilterForRpc).GetProperty(nameof(TraceFilterForRpc.FromBlock))!.GetCustomAttribute<JsonConverterAttribute>()!.ConverterType!] =
            $"_string_ (block number or either of {_blockTags}), _object_ (EIP-1898 `{{blockNumber}}`), or {_blockNumberIfNotStrict}",
        [typeof(MemoryHexConverter)] = "array of _string_ (32-byte hex data)",
        [typeof(PublicKeyConverter)] = "_string_ (hex data)",
        [typeof(StackHexConverter)] = "array of _string_ (hex integer)",
        [typeof(StorageCellIndexConverter)] = "array of _string_ (32-byte hex data)",
        [typeof(StorageHexConverter)] = "map of _string_ (32-byte hex data)",
    };

    // Labels for objects whose converter writes them in another form, or writes another value in some cases
    private static readonly Dictionary<Type, string> _knownConverterObjectNames = new()
    {
        [typeof(AccessListForRpc.JsonConverter)] = "array of _object_",
        [typeof(GethLikeTxTraceCollectionConverter)] = "array of _object_ (`error` _string_ in place of `result` when a JavaScript tracer fails)",
        [typeof(GethLikeTxTraceConverter)] = "_object_ (the tracer's own result instead when `tracer` is set)",
        [typeof(SyncingResultJsonConverter)] = "`false` when not syncing, else _object_",
    };

    // Members written by hand-rolled object converters, which expose no serializer contract to read them from
    private static readonly Dictionary<Type, (string Name, Type Type, Type? Converter)[]> _knownConverterMembers = new()
    {
        // The members of each access list item
        [typeof(AccessListForRpc.JsonConverter)] =
        [
            ("address", typeof(Address), null), ("storageKeys", typeof(IEnumerable<UInt256>), typeof(StorageCellIndexConverter)),
        ],
        // The keys a simulated block is read from
        [typeof(BlockStateCallConverter<TransactionForRpc>)] =
        [
            ("blockOverrides", typeof(BlockOverride), null), ("calls", typeof(TransactionForRpc[]), null),
            ("stateOverrides", typeof(Dictionary<Address, AccountOverride>), null),
        ],
        [typeof(GethLikeTxTraceCollectionConverter)] = [("result", typeof(GethLikeTxTrace), null), ("txHash", typeof(Hash256), null)],
        // Forced raw number conversion writes gas as a JSON number
        [typeof(GethLikeTxTraceConverter)] =
        [
            ("failed", typeof(bool), null), ("gas", typeof(int), null), ("returnValue", typeof(byte[]), null),
            ("structLogs", typeof(List<GethTxTraceEntry>), null),
        ],
        // A call or create action; a reward writes author, rewardType and value instead,
        // and a self-destruct writes address, balance and refundAddress
        [typeof(ParityTraceActionConverter)] =
        [
            ("address", typeof(Address), null), ("author", typeof(Address), null), ("balance", typeof(UInt256), null),
            ("callType", typeof(string), null), ("creationMethod", typeof(string), null), ("from", typeof(Address), null),
            ("gas", typeof(ulong), null), ("init", typeof(byte[]), null), ("input", typeof(byte[]), null),
            ("refundAddress", typeof(Address), null), ("rewardType", typeof(string), null), ("to", typeof(Address), null),
            ("value", typeof(UInt256), null),
        ],
        [typeof(ParityAccountStateChangeJsonConverter)] =
        [
            ("balance", typeof(ParityStateChange<UInt256?>), null), ("code", typeof(ParityStateChange<byte[]>), null),
            ("nonce", typeof(ParityStateChange<UInt256?>), null), ("storage", typeof(Dictionary<UInt256, ParityStateChange<byte[]>>), null),
        ],
        // A create writes address and code, any other call writes output
        [typeof(ParityTraceResultConverter)] =
        [
            ("address", typeof(Address), null), ("code", typeof(byte[]), null), ("gasUsed", typeof(ulong), null),
            ("output", typeof(byte[]), null),
        ],
        // Writes cost, off and used as JSON numbers, which the int type stands for; op is left out when pc is outside the code
        [typeof(ParityVmOperationTraceConverter)] =
        [
            ("cost", typeof(int), null), ("ex", typeof(ParityVmOperationExecution), null), ("op", typeof(string), null),
            ("pc", typeof(int), null), ("sub", typeof(ParityVmTrace), null),
        ],
        // push and store values are written without leading zeros, which the UInt256 type stands for
        [typeof(ParityVmOperationExecution)] =
        [
            ("mem", typeof(ParityMemoryChangeTrace), null), ("push", typeof(UInt256[]), null),
            ("store", typeof(ParityStorageChangeTrace), null), ("used", typeof(int), null),
        ],
        // Written by ParityVmOperationTraceConverter rather than their own contracts, so keyed by the type
        [typeof(ParityMemoryChangeTrace)] = [("data", typeof(byte[]), null), ("off", typeof(int), null)],
        [typeof(ParityStorageChangeTrace)] = [("key", typeof(UInt256), null), ("val", typeof(UInt256), null)],
        [typeof(ParityVmTraceConverter)] = [("code", typeof(byte[]), null), ("ops", typeof(ParityVmOperationTrace[]), null)],
        // Writes the action and each of its subtraces as one flat list of entries
        [typeof(ParityTraceActionFromReplayJsonConverter)] =
        [
            ("action", typeof(ParityTraceAction), typeof(ParityTraceActionConverter)), ("error", typeof(string), null),
            ("result", typeof(ParityTraceResult), null), ("subtraces", typeof(int), null),
            ("traceAddress", typeof(int[]), null), ("type", typeof(string), null),
        ],
        [typeof(ParityTxTraceFromReplayJsonConverter)] =
        [
            ("output", typeof(byte[]), null), ("stateDiff", typeof(Dictionary<Address, ParityAccountStateChange>), null),
            ("trace", typeof(ParityTraceAction[]), typeof(ParityTraceActionFromReplayJsonConverter)),
            ("transactionHash", typeof(Hash256), null), ("vmTrace", typeof(ParityVmTrace), null),
        ],
        [typeof(ProofJsonConverter)] =
        [
            ("accountProof", typeof(byte[][]), null), ("address", typeof(Address), null), ("balance", typeof(UInt256), null),
            ("codeHash", typeof(Hash256), null), ("nonce", typeof(ulong), null), ("storageHash", typeof(Hash256), null),
            ("storageProof", typeof(StorageProof[]), null),
        ],
        // Written only while syncing
        [typeof(SyncingResultJsonConverter)] =
        [
            ("currentBlock", typeof(ulong), null), ("healedBytecodes", typeof(ulong?), null), ("healedTrienodes", typeof(ulong?), null),
            ("highestBlock", typeof(ulong), null), ("startingBlock", typeof(ulong), null), ("syncedAccounts", typeof(ulong?), null),
            ("syncedBytecodes", typeof(ulong?), null), ("syncedStorage", typeof(ulong?), null), ("warpChunksAmount", typeof(ulong?), null),
            ("warpChunksProcessed", typeof(ulong?), null),
        ],
        // Read by Filter.ReadJson rather than a converter, so keyed by the type
        [typeof(Filter)] =
        [
            ("address", typeof(FilterAddress), null), ("blockHash", typeof(FilterBlockHash), null),
            ("fromBlock", typeof(FilterBlockBound), null), ("toBlock", typeof(FilterBlockBound), null),
            ("topics", typeof(FilterTopics), null), ("useIndex", typeof(bool), null),
        ],
    };

    // The members of _knownConverterMembers, under the same key, that their converter writes as null
    private static readonly Dictionary<Type, string[]> _knownConverterNullMembers = new()
    {
        // A failed call has no result
        [typeof(ParityTraceActionFromReplayJsonConverter)] = ["result"],
        // Each is null when the trace does not produce it, as stateDiff and vmTrace are when not requested
        [typeof(ParityTxTraceFromReplayJsonConverter)] = ["output", "stateDiff", "vmTrace"],
        [typeof(ParityVmOperationExecution)] = ["mem", "push", "store"],
        // ex is null for an operation that halted exceptionally, sub for one that enters no frame
        [typeof(ParityVmOperationTraceConverter)] = ["ex", "sub"],
    };

    // The members of _knownConverterMembers, under the same key, that their converter leaves out in some cases
    private static readonly Dictionary<Type, string[]> _knownConverterOmittedMembers = new()
    {
        [typeof(ParityTraceActionFromReplayJsonConverter)] = ["error"],
        [typeof(ParityTraceResultConverter)] = ["address", "code", "output"],
        // trace_call and trace_callMany build the trace without the hash
        [typeof(ParityTxTraceFromReplayJsonConverter)] = ["transactionHash"],
        [typeof(ParityVmOperationTraceConverter)] = ["op"],
    };

    // Members every concrete type writes, though the abstract base declares them nullable
    private static readonly HashSet<(Type DeclaringType, string Name)> _writtenNonNullMembers =
    [
        (typeof(TransactionForRpc), nameof(TransactionForRpc.Gas)), (typeof(TransactionForRpc), nameof(TransactionForRpc.Type)),
    ];

    private static readonly DefaultJsonTypeInfoResolver _metadataResolver = new();

    // Methods whose declared result type hides the type that the serializer writes
    private static readonly Dictionary<string, Type> _knownResultTypes = new()
    {
        [nameof(IDebugRpcModule.debug_traceBadBlock)] = typeof(GethLikeTxTraceCollection),
        [nameof(IDebugRpcModule.debug_traceBlock)] = typeof(GethLikeTxTraceCollection),
        [nameof(IDebugRpcModule.debug_traceBlockByHash)] = typeof(GethLikeTxTraceCollection),
        [nameof(IDebugRpcModule.debug_traceBlockByNumber)] = typeof(GethLikeTxTraceCollection),
        [nameof(IDebugRpcModule.debug_traceBlockFromFile)] = typeof(GethLikeTxTraceCollection),
        [nameof(IEthRpcModule.eth_config)] = typeof(ForkConfigSummary),
    };

    // Markers for the forms Filter.ReadJson accepts; its range bounds are parsed from their text, so they take no EIP-1898 object
    private sealed class FilterAddress;
    private sealed class FilterBlockBound;
    private sealed class FilterBlockHash;
    private sealed class FilterTopics;

    // The `ex` object ParityVmOperationTraceConverter writes from the operation's own members
    private sealed class ParityVmOperationExecution;

    private static string StateChange(string value) =>
        "`\"=\"` (unchanged), or _object_ `{\"+\": value}` (added), `{\"-\": value}` (removed) or `{\"*\": {\"from\": value, \"to\": value}}` (changed), with each value " + value;

    internal static void Generate(string path)
    {
        path = Path.Join(path, "docs", "interacting", "json-rpc-ns");

        string?[] excluded = new[] {
            typeof(IContextAwareRpcModule).FullName,
            typeof(IEvmRpcModule).FullName,
            typeof(IRpcModule).FullName,
            typeof(IRpcRpcModule).FullName,
            typeof(ISubscribeRpcModule).FullName
        };
        IOrderedEnumerable<Type> types = _assemblies.SelectMany(a => Assembly.Load(a).GetTypes())
            .Where(t => t.IsInterface && typeof(IRpcModule).IsAssignableFrom(t) &&
                !excluded.Any(x => x is not null && (t.FullName?.Contains(x, StringComparison.Ordinal) ?? false)))
            .OrderBy(t => t.Name);

        foreach (string file in Directory.EnumerateFiles(path))
        {
            if (file.EndsWith(".md", StringComparison.Ordinal) &&
                // Skip eth_subscribe.md and eth_unsubscribe.md
                !file.EndsWith("subscribe.md", StringComparison.Ordinal))
            {
                File.Delete(file);
            }
        }

        Dictionary<string, IEnumerable<MethodInfo>> methodMap = [];

        foreach (Type type in types)
        {
            RpcModuleAttribute? attr = type.GetCustomAttribute<RpcModuleAttribute>();

            if (attr is null)
            {
                AnsiConsole.MarkupLine($"[yellow]{type.Name} module type is missing[/]");
                continue;
            }

            string ns = attr.ModuleType.ToLowerInvariant();
            MethodInfo[] methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public);

            if (!methodMap.TryAdd(ns, methods))
                methodMap[ns] = methodMap[ns].Concat(methods);
        }

        if (methodMap.TryGetValue("eth", out IEnumerable<MethodInfo>? ethMethods))
        {
            // Inject the `subscribe` methods into `eth`
            methodMap["eth"] = ethMethods!
                .Concat(typeof(ISubscribeRpcModule).GetMethods(BindingFlags.Instance | BindingFlags.Public));
        }

        int i = 0;

        foreach ((string ns, IEnumerable<MethodInfo> methods) in methodMap)
        {
            methodMap[ns] = methods.OrderBy(m => m.Name);

            WriteMarkdown(path, ns, methodMap[ns], i++);
        }

        if (_guessedTypeNames.Count != 0)
            AnsiConsole.MarkupLine(
                $"[yellow]Documented from CLR shape, no serializer contract:[/] {string.Join(", ", _guessedTypeNames)}");

        // The probe names number and boolean output before the label is consulted, so such an entry never applies
        foreach ((Type converterType, string label) in _knownConverterTypeNames)
        {
            if (TryProbeScalarKind(converterType, out JsonTokenType token) && token is not JsonTokenType.String)
                AnsiConsole.MarkupLine(
                    $"[yellow]Unreachable converter label, the probe names it {token}:[/] {converterType.Name} = {label}");
        }
    }

    private static void WriteMarkdown(string path, string ns, IEnumerable<MethodInfo> methods, int sidebarIndex)
    {
        string fileName = Path.Join(path, $"{ns}.md");

        using FileStream stream = File.Open(fileName, FileMode.Create);
        using StreamWriter file = new(stream);
        file.NewLine = "\n";

        file.WriteLine($"""
            ---
            title: {ns} namespace
            sidebar_label: {ns}
            sidebar_position: {sidebarIndex}
            ---

            import Tabs from "@theme/Tabs";
            import TabItem from "@theme/TabItem";

            """);

        foreach (MethodInfo method in methods)
        {
            JsonRpcMethodAttribute? attr = method.GetCustomAttribute<JsonRpcMethodAttribute>();

            if (attr is null || !attr.IsImplemented)
                continue;

            if (method.Name.Equals("eth_subscribe", StringComparison.Ordinal) ||
                method.Name.Equals("eth_unsubscribe", StringComparison.Ordinal))
            {
                WriteFromFile(file, Path.Join(path, $"{method.Name}.md"));

                continue;
            }

            file.WriteLine($"""
                ### {method.Name}

                """);

            if (!string.IsNullOrEmpty(attr.Description))
                file.WriteLine($"""
                    {attr.Description}

                    """);

            file.WriteLine("""
                <Tabs>
                """);

            WriteParameters(file, method);
            WriteRequest(file, method);
            WriteResponse(file, method, attr);

            file.WriteLine($"""
                </Tabs>

                """);
        }

        file.Close();

        AnsiConsole.MarkupLine($"[green]Generated[/] {fileName}");
    }

    // The dispatcher supplies the trailing CancellationToken, so clients never send it.
    private static ParameterInfo[] GetJsonParameters(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        return parameters is [.., { ParameterType: var lastType }] && lastType == typeof(CancellationToken) ? parameters[..^1] : parameters;
    }

    private static void WriteParameters(StreamWriter file, MethodInfo method)
    {
        ParameterInfo[] parameters = GetJsonParameters(method);

        if (parameters.Length == 0)
            return;

        file.WriteLine($"""
            <TabItem value="params" label="Parameters">

            """);

        int i = 1;

        foreach (ParameterInfo p in parameters)
        {
            JsonRpcParameterAttribute? attr = p.GetCustomAttribute<JsonRpcParameterAttribute>();

            file.Write($"{i++}. `{p.Name}`: ");

            WriteExpandedType(file, p.ParameterType, 2);

            file.WriteLine();
        }

        file.WriteLine("""

            </TabItem>
            """);
    }

    private static void WriteRequest(StreamWriter file, MethodInfo method)
    {
        string parameters = string.Join(", ", GetJsonParameters(method).Select(p => p.Name));

        file.WriteLine($$"""
            <TabItem value="request" label="Request" default>

            ```bash
            curl localhost:8545 \
              -X POST \
              -H "Content-Type: application/json" \
              --data '{
                  "jsonrpc": "2.0",
                  "id": 0,
                  "method": "{{method.Name}}",
                  "params": [{{parameters}}]
                }'
            ```

            </TabItem>
            """);
    }

    private static void WriteResponse(StreamWriter file, MethodInfo method, JsonRpcMethodAttribute attr)
    {
        if (method.ReturnType == typeof(void))
            return;

        file.WriteLine("""
            <TabItem value="response" label="Response">

            """);

        if (!string.IsNullOrEmpty(attr.ResponseDescription))
            file.WriteLine($"""
                {attr.ResponseDescription}

                """);

        file.Write("""
            ```json
            {
              "jsonrpc": "2.0",
              "id": 0,
              "result": result
            }
            ```
            
            `result`: 
            """);

        WriteExpandedType(file, _knownResultTypes.GetValueOrDefault(method.Name) ?? GetReturnType(method.ReturnType), documentNull: true);

        if (attr.ResultCanBeNull)
            file.WriteLine("""

                `result` may be `null` in a successful response.
                """);

        file.WriteLine("""
            
            </TabItem>
            """);
    }

    private static void WriteExpandedType(StreamWriter file, Type type, int indentation = 0, bool omitTypeName = false, IEnumerable<string?>? parentTypes = null, Type? converterType = null, bool documentNull = false)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        parentTypes ??= new List<string>();

        // A converter with its own members writes a different object than the type's, so it is its own node
        string? nodeName = converterType is not null && _knownConverterMembers.ContainsKey(converterType)
            ? converterType.FullName
            : type.FullName;

        if (parentTypes.Any(a => nodeName?.Equals(a, StringComparison.Ordinal) ?? false))
        {
            file.WriteLine($"{Indent(indentation + 2)}<!--[circular ref]-->");

            return;
        }

        string jsonType = GetJsonTypeName(type);

        if (!jsonType.Equals(_objectTypeName, StringComparison.Ordinal))
        {
            if (TryGetEnumerableItemType(type, out Type? itemType, out bool isDictionary))
            {
                file.Write($"{(isDictionary ? "map" : "array")} of ");

                WriteExpandedType(file, itemType!, documentNull: documentNull);
            }
            else
                file.WriteLine(jsonType);

            return;
        }

        if (!omitTypeName)
            file.WriteLine(GetObjectTypeName(type, converterType));

        if (IsOpaqueJson(type))
            return;

        foreach ((string name, Type memberType, Type? memberConverter, bool canBeNull, bool canBeOmitted) in GetSerializedMembers(type, converterType))
        {
            string memberJsonType = GetJsonTypeName(memberType, memberConverter);
            bool isObject = memberJsonType.Equals(_objectTypeName, StringComparison.Ordinal);
            Type? itemType = null;
            bool isObjectCollection = !isObject && memberJsonType.Contains($" of {_objectTypeName}", StringComparison.Ordinal) &&
                TryGetEnumerableItemType(memberType, out itemType, out bool _);
            string memberTypeName = isObject ? GetObjectTypeName(memberType, memberConverter) : memberJsonType;

            if (isObjectCollection && memberJsonType.EndsWith(_objectTypeName, StringComparison.Ordinal))
                memberTypeName = memberJsonType[..^_objectTypeName.Length] + GetObjectTypeName(itemType!, memberConverter);

            file.WriteLine($"{Indent(indentation + 2)}- `{name}`: {(documentNull && canBeOmitted ? "optional " : string.Empty)}{memberTypeName}{(documentNull && canBeNull ? " or `null`" : string.Empty)}");

            if (isObject)
                WriteExpandedType(file, memberType, indentation + 2, true, parentTypes.Append(nodeName), memberConverter, documentNull);
            else if (isObjectCollection)
                // A converter on a collection of objects writes its items
                WriteExpandedType(file, itemType!, indentation + 2, true, parentTypes.Append(nodeName), memberConverter, documentNull);
        }
    }

    private static void WriteFromFile(StreamWriter file, string fileName)
    {
        file.Flush();

        using FileStream sourceFile = File.OpenRead(fileName);

        try
        {
            sourceFile.CopyTo(file.BaseStream);
        }
        catch (Exception)
        {
            AnsiConsole.WriteLine($"[red]Failed copying from[/] {fileName}");
        }
    }

    private static string GetJsonTypeName(Type type, Type? converterType = null)
    {
        if (type.IsByRef && type.GetElementType() is { } elementType)
            type = elementType;

        type = Nullable.GetUnderlyingType(type) ?? type;

        // Only explicit member converters: probing a type's default serialization is unsound for
        // value-dependent unions (e.g. `eth_syncing` returns `false` or an object).
        if (converterType is not null && TryProbeScalarKind(converterType, out JsonTokenType token))
        {
            if (token is JsonTokenType.Number)
                return IsFloatingPoint(type) ? "_number_" : "_integer_";
            if (token is JsonTokenType.True or JsonTokenType.False)
                return "_boolean_";
            // a string falls through to keep its flavour from the editorial mapping below
        }

        if (converterType is not null && _knownConverterTypeNames.TryGetValue(converterType, out string? converterName))
            return converterName;

        if (_knownTypeNames.TryGetValue(type, out string? knownName))
            return knownName;

        // An enum serializes as its numeric value unless a converter writes the member name instead
        if (type.IsEnum)
            return type.GetCustomAttribute<JsonConverterAttribute>() is null ? "_integer_" : "_string_";

        if (type.IsGenericType)
        {
            Type definition = type.GetGenericTypeDefinition();

            // Buffer wrappers are written by a converter: as hex when they hold bytes, else as their items
            if (definition == typeof(ArrayPoolList<>) || definition == typeof(CappedArray<>)
                || definition == typeof(Memory<>) || definition == typeof(ReadOnlyMemory<>))
            {
                Type bufferItemType = type.GetGenericArguments()[0];

                return bufferItemType == typeof(byte) ? "_string_ (hex data)" : $"array of {GetJsonTypeName(bufferItemType)}";
            }
        }

        if (TryGetEnumerableItemType(type, out Type? itemType, out bool isDictionary))
            return $"{(isDictionary ? "map" : "array")} of {GetJsonTypeName(itemType!)}";

        return _objectTypeName;
    }

    private static bool IsFloatingPoint(Type type) =>
        type == typeof(double) || type == typeof(float) || type == typeof(decimal);

    // Reads the JSON token the converter actually emits, so number/string/boolean comes from the
    // serializer rather than the CLR type.
    private static bool TryProbeScalarKind(Type converterType, out JsonTokenType token)
    {
        token = JsonTokenType.None;

        // Value type from the converter's own JsonConverter<T> base: nullable converters declare Write
        // against `T?`, and a JsonConverterFactory declares none (null here).
        Type? valueType = ConverterValueType(converterType);

        if (valueType is null)
            return false;

        try
        {
            // Non-null underlying value, else a nullable converter writes null
            object? sample = Activator.CreateInstance(Nullable.GetUnderlyingType(valueType) ?? valueType);

            if (sample is null)
                return false;

            ArrayBufferWriter<byte> buffer = new();

            using (Utf8JsonWriter writer = new(buffer))
                InvokeConverterWrite(converterType, valueType, sample, writer);

            Utf8JsonReader reader = new(buffer.WrittenSpan);
            reader.Read();
            token = reader.TokenType;

            return token is JsonTokenType.Number or JsonTokenType.String or JsonTokenType.True or JsonTokenType.False;
        }
        // Not a documentable scalar (uninstantiable, converter rejects the sample); fall back to the mapping
        catch (Exception)
        {
            return false;
        }
    }

    private static Type? ConverterValueType(Type converterType)
    {
        for (Type? t = converterType; t is not null; t = t.BaseType)
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(JsonConverter<>))
                return t.GetGenericArguments()[0];

        return null;
    }

    private static void InvokeConverterWrite(Type converterType, Type valueType, object sample, Utf8JsonWriter writer)
    {
        JsonConverter converter = (JsonConverter)Activator.CreateInstance(converterType)!;
        MethodInfo write = converterType.GetMethod(
            nameof(JsonConverter<>.Write),
            [typeof(Utf8JsonWriter), valueType, typeof(JsonSerializerOptions)])!;

        write.Invoke(converter, [writer, sample, EthereumJsonSerializer.JsonOptions]);
    }

    private static Type GetReturnType(Type type)
    {
        Type returnType = type.IsGenericType
            ? type.GetGenericTypeDefinition() == typeof(Task<>)
                ? type.GetGenericArguments()[0].GetGenericArguments()[0]
                : type.GetGenericArguments()[0]
            : type;

        return Nullable.GetUnderlyingType(returnType) ?? returnType;
    }

    private static bool IsOpaqueJson(Type type) =>
        typeof(JsonNode).IsAssignableFrom(type) || type == typeof(JsonElement) || type == typeof(JsonDocument) || type == typeof(object);

    private static JsonTypeInfo? GetContract(Type type)
    {
        try
        {
            if (!EthereumJsonSerializer.JsonOptions.TryGetTypeInfo(type, out JsonTypeInfo? typeInfo))
                return null;

            // A [GenerateJsonWriter] writer writes exactly the type's metadata contract, which the reflection resolver still builds
            return typeInfo.Converter.GetType().GetInterface(GeneratedJsonWriterInterface) is null
                ? typeInfo
                : _metadataResolver.GetTypeInfo(type, EthereumJsonSerializer.JsonOptions);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Types the serializer refuses to model (by-ref, pointer, open generic, colliding member
            // names) throw instead of reporting false; each falls back to its CLR shape
            return null;
        }
    }

    // The member's converter, else the type's own, decides the shape of the object
    private static Type? GetShapeConverter(Type type, Type? converterType) =>
        converterType ?? GetContract(Nullable.GetUnderlyingType(type) ?? type)?.Converter.GetType();

    private static string GetObjectTypeName(Type type, Type? converterType) =>
        GetShapeConverter(type, converterType) is { } shapeConverter &&
        _knownConverterObjectNames.TryGetValue(shapeConverter, out string? name)
            ? name
            : _objectTypeName;

    private static IEnumerable<(string Name, Type Type, Type? Converter, bool CanBeNull, bool CanBeOmitted)> GetSerializedMembers(Type type, Type? converterType)
    {
        JsonTypeInfo? contract = GetContract(type);
        Type? shapeConverter = GetShapeConverter(type, converterType);
        Type membersKey = shapeConverter is not null && _knownConverterMembers.ContainsKey(shapeConverter) ? shapeConverter : type;

        if (_knownConverterMembers.TryGetValue(membersKey, out (string Name, Type Type, Type? Converter)[]? members))
        {
            string[] nullMembers = _knownConverterNullMembers.GetValueOrDefault(membersKey, []);
            string[] omittedMembers = _knownConverterOmittedMembers.GetValueOrDefault(membersKey, []);

            return members.Select(m => (m.Name, m.Type, m.Converter, CanBeNull: nullMembers.Contains(m.Name),
                CanBeOmitted: omittedMembers.Contains(m.Name)));
        }

        if (contract?.Kind is JsonTypeInfoKind.Object)
            return contract.Properties
                .Where(p => p.Get is not null && !IsNullForSpecialization(type, p))
                .Select(p => (Name: p.Name, Type: p.PropertyType, Converter: MemberConverter(p.AttributeProvider),
                    CanBeNull: (p.IsGetNullable && IsWrittenWhenNull(p.AttributeProvider as MemberInfo)) ||
                        WritesDefaultAsNull(p.PropertyType, MemberConverter(p.AttributeProvider), p.AttributeProvider as MemberInfo),
                    CanBeOmitted: IsOmitted(p.AttributeProvider as MemberInfo, p.IsGetNullable)))
                .OrderBy(m => m.Name, StringComparer.Ordinal);

        // A hand-rolled converter exposes no contract members, leaving the CLR shape as the only guess
        _guessedTypeNames.Add($"{type.Namespace}.{type.Name}");

        const BindingFlags memberFlags = BindingFlags.Public | BindingFlags.Instance;

        // The serializer sets IncludeFields, so public fields reach the wire alongside properties
        return type.GetProperties(memberFlags).Select(p => (Member: (MemberInfo)p, Type: p.PropertyType))
            .Concat(type.GetFields(memberFlags).Select(f => (Member: (MemberInfo)f, Type: f.FieldType)))
            .Where(m => m.Member.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition is not JsonIgnoreCondition.Always)
            .Select(m => (Name: GetFallbackName(m.Member), Type: m.Type, Converter: MemberConverter(m.Member),
                CanBeNull: (IsNullable(m.Member) && IsWrittenWhenNull(m.Member)) ||
                    WritesDefaultAsNull(m.Type, MemberConverter(m.Member), m.Member),
                CanBeOmitted: IsOmitted(m.Member, IsNullable(m.Member))))
            .OrderBy(m => m.Name, StringComparer.Ordinal);
    }

    // Unknown (nullable-oblivious) counts as nullable, as the serializer's own contract treats it
    private static bool IsNullable(MemberInfo member) =>
        !_writtenNonNullMembers.Contains((member.DeclaringType!, member.Name)) &&
        (member is PropertyInfo property ? _nullabilityContext.Create(property) : _nullabilityContext.Create((FieldInfo)member))
            .ReadState is not NullabilityState.NotNull;

    // A null member is omitted under WhenWritingNull (the serializer default) and only reaches the wire under Never or WhenReading
    private static bool IsWrittenWhenNull(MemberInfo? member) =>
        GetIgnoreCondition(member) is JsonIgnoreCondition.Never or JsonIgnoreCondition.WhenReading;

    private static bool IsOmitted(MemberInfo? member, bool isNullable) =>
        GetIgnoreCondition(member) switch
        {
            JsonIgnoreCondition.WhenWritingDefault => true,
            JsonIgnoreCondition.WhenWritingNull => isNullable,
            _ => false
        };

    private static JsonIgnoreCondition GetIgnoreCondition(MemberInfo? member) =>
        member?.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition ?? EthereumJsonSerializer.JsonOptions.DefaultIgnoreCondition;

    // The serializer never omits a struct as null, but some converters, such as those of Memory<byte> and CappedArray<T>,
    // write its default value as null
    private static bool WritesDefaultAsNull(Type type, Type? converterType, MemberInfo? member)
    {
        if (!type.IsValueType || Nullable.GetUnderlyingType(type) is not null ||
            GetIgnoreCondition(member) is JsonIgnoreCondition.WhenWritingDefault)
            return false;

        try
        {
            object sample = Activator.CreateInstance(type)!;
            ArrayBufferWriter<byte> buffer = new();

            using (Utf8JsonWriter writer = new(buffer))
            {
                if (converterType is null)
                    JsonSerializer.Serialize(writer, sample, type, EthereumJsonSerializer.JsonOptions);
                else
                    InvokeConverterWrite(converterType, type, sample, writer);
            }

            return buffer.WrittenSpan.SequenceEqual("null"u8);
        }
        // A struct the serializer or converter cannot write by default is not documented as null
        catch (Exception)
        {
            return false;
        }
    }

    // SimulateBlockResult<TTrace> returns null from one of these by its type argument, so the serializer never writes it
    private static bool IsNullForSpecialization(Type type, JsonPropertyInfo property) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(SimulateBlockResult<>) &&
        property.AttributeProvider is MemberInfo { Name: { } name } &&
        name == (type.GetGenericArguments()[0] == typeof(SimulateCallResult)
            ? nameof(SimulateBlockResult<>.Traces)
            : nameof(SimulateBlockResult<>.Calls));

    // The member's [JsonConverter], if any: lets two fields of the same type document different wire forms
    private static Type? MemberConverter(ICustomAttributeProvider? member) =>
        member?.GetCustomAttributes(typeof(JsonConverterAttribute), inherit: false) is [JsonConverterAttribute { ConverterType: { } converterType }]
            ? converterType
            : null;

    private static string GetFallbackName(MemberInfo member) =>
        member.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
            ?? JsonNamingPolicy.CamelCase.ConvertName(member.Name);

    private static string Indent(int depth) => string.Empty.PadLeft(depth, ' ');

    private static bool TryGetEnumerableItemType(Type type, out Type? itemType, out bool isDictionary)
    {
        JsonTypeInfo? contract = GetContract(type);

        isDictionary = contract?.Kind is JsonTypeInfoKind.Dictionary;
        itemType = contract?.Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary
            ? contract.ElementType
            : null;

        return itemType is not null;
    }
}
