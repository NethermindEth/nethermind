// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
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
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.Modules.TxPool;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Merge.Plugin;
using Nethermind.Serialization.Json;
using Nethermind.State.Proofs;
using Nethermind.Stats.Model;
using Nethermind.Taiko.Rpc;
using Nethermind.Xdc.RPC;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Nethermind.DocGen;

internal static partial class JsonRpcGenerator
{
    private const string _blockTags = "`earliest`, `finalized`, `latest`, `pending`, or `safe`";
    // Tracing parses `pending` but fails it (TraceRpcModule.PendingNotSupported)
    private const string _traceBlockTags = "`earliest`, `finalized`, `latest`, or `safe`; `pending` fails with `-32602`";
    private const string _blockNumberIfNotStrict = "_integer_ (block number, if `JsonRpc.StrictHexFormat` is `false`)";
    private const string _txPoolSenders = "_object_ with `pending` and `queued`, each a map of sender address to a map of nonce (decimal, or hash for an EIP-8250 keyed transaction) to ";
    private static readonly Dictionary<Type, string> _knownTypeNames = new()
    {
        [typeof(Address)] = "_string_ (address)",
        [typeof(AddressAsKey)] = "_string_ (address)",
        [typeof(BigInteger)] = "_string_ (decimal integer)",
        [typeof(BlockParameter)] = BlockParameterLabel(_blockTags),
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
        [typeof(SignedQuantity)] = "_string_ (signed hex integer)",
        [typeof(StorageIndex)] = "_string_ (hex storage slot)",
        [typeof(StorageKeys)] = "array of _string_ (hex storage slot), or a _string_ holding that array as JSON",
        [typeof(StorageValuesRequest)] = "map of address to array of _string_ (hex storage slot), 1 to 1024 slots in total",
        [typeof(StorageValuesResult)] = "map of address to array of _string_ (32-byte hex data)",
        [typeof(string)] = "_string_",
        [typeof(TimeSpan)] = "_string_ (duration)",
        // ParsedTraceDuration, internal to Nethermind.Blockchain, read and written as the duration text
        [(typeof(GethTraceOptions).GetProperty("ParsedTimeout", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMemberException(nameof(GethTraceOptions), "ParsedTimeout")).PropertyType] = "_string_ (duration)",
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
        // Writes the byte as a quantity, as the frame mode, flags and signature scheme
        [typeof(ByteConverter)] = "_string_ (hex integer)",
        // Internal to Nethermind.Merge.Plugin, so reached through a parameter it converts
        [typeof(IEngineRpcModule).GetMethod(nameof(IEngineRpcModule.engine_getBlobsV4))!.GetParameters()[1].GetCustomAttribute<JsonRpcParameterAttribute>()!.ConverterType!] =
            BlobCellBitsLabel,
        // Internal to Nethermind.JsonRpc, so reached through a member it converts
        [typeof(TraceFilterForRpc).GetProperty(nameof(TraceFilterForRpc.FromBlock))!.GetCustomAttribute<JsonConverterAttribute>()!.ConverterType!] =
            $"_string_ (block number or either of {_traceBlockTags}), _object_ (EIP-1898 `{{blockNumber}}`), or {_blockNumberIfNotStrict}",
        [typeof(MemoryHexConverter)] = "array of _string_ (32-byte hex data)",
        [typeof(PublicKeyConverter)] = "_string_ (hex data)",
        [typeof(StackHexConverter)] = "array of _string_ (hex integer)",
        [typeof(StorageCellIndexConverter)] = "array of _string_ (32-byte hex data)",
        [typeof(StorageHexConverter)] = "map of _string_ (32-byte hex data)",
        // Internal to Nethermind.Xdc: reads a JSON number in any mode, else a quantity as ULongConverter does
        [typeof(IXdcRpcModule).GetMethod(nameof(IXdcRpcModule.XDPoS_getBlockInfoByEpochNum))!.GetParameters()[0].GetCustomAttribute<JsonRpcParameterAttribute>()!.ConverterType!] =
            "_integer_ or _string_ (hex integer)",
    };

    // Labels for objects whose converter writes them in another form, or writes another value in some cases
    private static readonly Dictionary<Type, string> _knownConverterObjectNames = new()
    {
        [typeof(AccessListForRpc.JsonConverter)] = "array of _object_",
        [typeof(GethLikeTxTraceCollectionConverter)] = "array of _object_ (`error` _string_ in place of `result` when a JavaScript tracer fails)",
        [typeof(GethLikeTxTraceConverter)] = "_object_ (the tracer's own result instead when `tracer` is set)",
        [typeof(SyncingResultJsonConverter)] = "`false` when not syncing, else _object_",
    };

    // Converters that write a value of any JSON type in place of their object in some cases
    private static readonly HashSet<Type> _anyValueConverters = [typeof(GethLikeTxTraceConverter)];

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
        [typeof(GethLikeTxTraceCollectionConverter)] =
        [
            ("error", typeof(string), null), ("result", typeof(GethLikeTxTrace), null), ("txHash", typeof(Hash256), null),
        ],
        // Forced raw number conversion writes gas as a JSON number, and the EIP-8037 totals are written as numbers too
        [typeof(GethLikeTxTraceConverter)] =
        [
            ("failed", typeof(bool), null), ("gas", typeof(int), null), ("gasRefund", typeof(int), null),
            ("regularGasUsed", typeof(int), null), ("returnValue", typeof(byte[]), null), ("stateGasUsed", typeof(int), null),
            ("structLogs", typeof(List<GethTxTraceEntry>), null),
        ],
        // A call or create action; a reward writes author, rewardType and value instead,
        // and a self-destruct writes address, balance and refundAddress
        [typeof(ParityTraceActionConverter)] =
        [
            ("address", typeof(Address), null), ("author", typeof(Address), null), ("balance", typeof(UInt256), null),
            ("callType", typeof(string), null), ("creationMethod", typeof(string), null), ("from", typeof(Address), null),
            ("gas", typeof(ulong), null), ("init", typeof(byte[]), null), ("input", typeof(byte[]), null),
            ("refundAddress", typeof(Address), null), ("rewardType", typeof(string), null), ("stateGasReservoir", typeof(ulong), null),
            ("to", typeof(Address), null), ("value", typeof(UInt256), null),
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
            ("output", typeof(byte[]), null), ("stateGasUsed", typeof(SignedQuantity), null),
        ],
        // Writes cost, off and used as JSON numbers, which the int type stands for; op is left out when pc is outside the code
        [typeof(ParityVmOperationTraceConverter)] =
        [
            ("cost", typeof(int), null), ("ex", typeof(ParityVmOperationExecution), null), ("op", typeof(string), null),
            ("pc", typeof(int), null), ("stateGasCost", typeof(int), null), ("sub", typeof(ParityVmTrace), null),
        ],
        // push and store values are written without leading zeros, which the UInt256 type stands for
        [typeof(ParityVmOperationExecution)] =
        [
            ("mem", typeof(ParityMemoryChangeTrace), null), ("push", typeof(UInt256[]), null),
            ("stateUsed", typeof(int), null), ("store", typeof(ParityStorageChangeTrace), null), ("used", typeof(int), null),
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
        // A failed trace writes error in place of result, or beside a null result when the collection includes error results
        [typeof(GethLikeTxTraceCollectionConverter)] = ["error", "result"],
        // A trace has the EIP-8037 totals from Amsterdam
        [typeof(GethLikeTxTraceConverter)] = ["gasRefund", "regularGasUsed", "stateGasUsed"],
        [typeof(ParityTraceActionFromReplayJsonConverter)] = ["error"],
        // From Amsterdam a call or create has its state gas, and an operation or its ex only the state gas that is not zero
        [typeof(ParityTraceActionConverter)] = ["stateGasReservoir"],
        [typeof(ParityTraceResultConverter)] = ["address", "code", "output", "stateGasUsed"],
        // trace_call and trace_callMany build the trace without the hash
        [typeof(ParityTxTraceFromReplayJsonConverter)] = ["transactionHash"],
        [typeof(ParityVmOperationExecution)] = ["stateUsed"],
        [typeof(ParityVmOperationTraceConverter)] = ["op", "stateGasCost"],
    };

    // Members every concrete type writes, though the abstract base declares them nullable
    private static readonly HashSet<(Type DeclaringType, string Name)> _writtenNonNullMembers =
    [
        (typeof(TransactionForRpc), nameof(TransactionForRpc.Gas)), (typeof(TransactionForRpc), nameof(TransactionForRpc.Type)),
    ];

    // Namespaces a plugin registers only under a condition, with the page that explains it (Markdown only)
    private static readonly Dictionary<string, (string Text, string? Link)> _namespaceRequirements = new(StringComparer.Ordinal)
    {
        // Flashbots.Enabled registers FlashbotsModule
        ["flashbots"] = ("The `flashbots` methods are registered by the Flashbots plugin, which loads only when `Flashbots.Enabled` is `true`.", null),
        // LogIndexStorage.Enabled is LogIndexConfig.Enabled; LogIndexRpcModule.logIndex_blockNumbers checks it
        ["logindex"] = ($"The log index is built only when {Option(typeof(Nethermind.Db.LogIndex.ILogIndexConfig), nameof(Nethermind.Db.LogIndex.ILogIndexConfig.Enabled))} is `true`: otherwise `logIndex_blockNumbers` fails with `-32002`.", null),
        // TraceStorePlugin.Enabled registers IOtsRpcModule; without it the methods are unknown
        ["ots"] = ("The `ots` methods are registered by the TraceStore plugin, so they exist only when `TraceStore.Enabled` is `true`: otherwise a call fails with `-32601` and `rpc_modules` does not list `ots`.",
            "See [Otterscan](../otterscan.md#enable)."),
        ["rbuilder"] = ("The `rbuilder` methods are registered by the Flashbots plugin, which loads only when `Flashbots.Enabled` is `true`.", null),
        // MergePlugin.MergeEnabled registers ITestingRpcModule
        ["testing"] = ("The `testing` methods are registered by the Merge plugin, which loads only when `Merge.Enabled` is `true` (the default) and the chain specification's seal engine is `BeaconChain` or `Ethash`.", null),
        // TrustedInputPlugin.Enabled
        ["trustedinput"] = ("The `trustedinput` methods are registered by the TrustedInput plugin, which loads only when `TrustedInput.Enabled` is `true`.", null),
    };

    // Trace methods that parse a block parameter and then fail `pending` (TraceRpcModule.PendingNotSupported)
    private static readonly HashSet<string> _pendingRejectingMethods =
    [
        "trace_block", "trace_call", "trace_callMany", "trace_replayBlockTransactions",
    ];

    private const string EngineEndpointNote =
        "The `engine` methods are served on the Engine API endpoint, set by `JsonRpc.EngineHost` and `JsonRpc.EnginePort`, on a `JsonRpc.AdditionalRpcUrls` entry with the `engine` module, and over IPC when `JsonRpc.IpcEnabledModules` includes `Engine`. HTTP and WebSocket requests need a JWT signed with the secret in `JsonRpc.JwtSecretFile`, unless their `AdditionalRpcUrls` entry ends in `no-auth`; IPC requests need none. See [JWT](../engine-api.md#jwt) for how to create the `$JWT` the request examples send.";

    private static string BlockParameterLabel(string tags) =>
        $"_string_ (block number or hash or either of {tags}), _object_ (EIP-1898 `{{blockHash, requireCanonical}}` or `{{blockNumber}}`), or {_blockNumberIfNotStrict}";

    // The Engine API cell bitfield (BlobCellBitArrayConverter): BitArray.CopyTo writes bit `i` as bit `i % 8` of byte `i / 8`
    internal static string BlobCellBitsLabel =>
        $"_string_ ({BlobCellMask.FixedByteLength}-byte hex data, a bitfield of {BlobCellMask.CellCount} cells: bit `i` is bit `i % 8` of byte `i / 8`)";

    // A label for a parameter whose method narrows what its type's label allows, or whose converter writes another form
    private static string? GetParameterLabel(string method, ParameterInfo parameter)
    {
        if (_pendingRejectingMethods.Contains(method) && (Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType) == typeof(BlockParameter))
            return BlockParameterLabel(_traceBlockTags);

        return parameter.GetCustomAttribute<JsonRpcParameterAttribute>()?.ConverterType is { } converterType
            && _knownConverterTypeNames.TryGetValue(converterType, out string? label)
                ? label
                : null;
    }

    // Sentences of method descriptions that state too broadly what the code does, with what it does
    private static readonly (string Sentence, string Replacement)[] _descriptionCorrections =
    [
        // TransactionJsonConverter.DeriveTxType reads the first non-null `type` and keeps every non-null occurrence
        // of a selecting field, so a later null duplicate does not undo it
        ("For duplicate fields, the last value is used.",
            "For duplicate fields, the last value is used, except for transaction type selection: it uses the first non-null `type` " +
            "and every non-null occurrence of the fields that select a type, even when a later duplicate is `null` (see the `type` field)."),
    ];

    private static string? GetMethodDescription(JsonRpcMethodAttribute attribute) =>
        attribute.Description is { } description
            ? _descriptionCorrections.Aggregate(description, (text, c) => text.Replace(c.Sentence, c.Replacement, StringComparison.Ordinal))
            : null;

    // Types whose converter reads and writes another type in their place
    private static readonly Dictionary<Type, Type> _knownWireTypes = new()
    {
        [typeof(AuthorizationListForRpc)] = typeof(IEnumerable<AuthorizationListForRpc.RpcAuthTuple>),
    };

    // Parameter converters that read and write another type in place of the parameter's. GethTraceOptionsConverter,
    // internal to Nethermind.Blockchain, reads its WireOptions; a parameter without it reads GethTraceOptions itself.
    private static readonly Dictionary<Type, Type> _knownConverterWireTypes = new()
    {
        [GethTraceOptionsConverter] = GethTraceOptionsConverter.GetNestedType("WireOptions", BindingFlags.NonPublic)
            ?? throw new MissingMemberException(GethTraceOptionsConverter.Name, "WireOptions"),
    };

    // OpenRPC component names for the objects that converters write in place of their type's, named after the wire
    // object rather than the converter, and distinct from the components of the types themselves
    private static readonly Dictionary<Type, string> _converterComponentNames = new()
    {
        // WireOptions reads each flag as nullable, where GethTraceOptions itself rejects null
        [GethTraceOptionsConverter] = "GethTraceOptionsWithNulls",
        // The call, create, reward or self-destruct action of a trace entry; ParityTraceAction itself is written whole
        [typeof(ParityTraceActionConverter)] = "ParityAction",
        // An action and its subtraces as entries of the flat replay trace list
        [typeof(ParityTraceActionFromReplayJsonConverter)] = "ParityReplayTraceAction",
    };

    private static Type GethTraceOptionsConverter => typeof(IDebugRpcModule).GetMethod(nameof(IDebugRpcModule.debug_traceTransaction))!.GetParameters()[1]
        .GetCustomAttribute<JsonRpcParameterAttribute>()!.ConverterType!;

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

    // Methods whose declared `object` result has a form only the implementation states
    private static readonly Dictionary<string, string> _knownResultLabels = new()
    {
        // ConfigProvider.GetRawValue returns a config source's raw text, else the value of the config object
        [nameof(IDebugRpcModule.debug_getConfigValue)] =
            "_string_ (the option's text, when a configuration file, environment variable, or command-line argument sets it), else the option's value in its own JSON type",
    };

    // Requirements a method's implementation checks that its attributes do not state
    private static readonly Dictionary<string, string> _methodRequirements = new()
    {
        // EthRpcModule.eth_signTransaction and TransactionForRpc.MissingSigningField; FrameTransactionForRpc.ToTransaction
        // rejects maxFee with maxFeePerGas or maxFeePerBlobGas
        [nameof(IEthRpcModule.eth_signTransaction)] =
            $"Disabled unless {Option(typeof(IJsonRpcConfig), nameof(IJsonRpcConfig.EnableEthSignTransaction))} is `true`: otherwise it fails with `-32601`. " +
            "The transaction must set `gas`, `nonce`, and its fees: `gasPrice`, or `maxFeePerGas` and `maxPriorityFeePerGas`. " +
            "A frame transaction may instead set `maxFee` and `maxPriorityFeePerGas`, without `maxFeePerGas` or `maxFeePerBlobGas`.",
        // Both rent JsonRpc.Timeout for the whole block, and JsonRpcService answers a timeout with ErrorCodes.Timeout
        [nameof(IDebugRpcModule.debug_standardTraceBlockToFile)] = TraceToFileTimeout,
        [nameof(IDebugRpcModule.debug_standardTraceBadBlockToFile)] = TraceToFileTimeout,
        // OtsTraceReader.Read fails a block without stored traces
        [nameof(IOtsRpcModule.ots_searchTransactionsAfter)] = OtsStoredTraces("Each block the search reads"),
        [nameof(IOtsRpcModule.ots_searchTransactionsBefore)] = OtsStoredTraces("Each block the search reads"),
        [nameof(IOtsRpcModule.ots_traceTransaction)] = OtsStoredTraces("The transaction's block"),
    };

    private static string TraceToFileTimeout =>
        $"Tracing a block with many transactions can outlast the request timeout, {Option(typeof(IJsonRpcConfig), nameof(IJsonRpcConfig.Timeout))} in milliseconds, and fail with `-32016`; raise it for such blocks.";

    private static string OtsStoredTraces(string subject) =>
        $"{subject} needs stored traces, with `TraceStore.TraceTypes` including `Trace`: otherwise it fails with `-32002`, as it does for blocks processed before TraceStore was enabled.";

    // A configuration option and its default, from its ConfigItem attribute
    private static string Option(Type configInterface, string property) =>
        $"`{configInterface.Name[1..^"Config".Length]}.{property}` (default `{configInterface.GetProperty(property)!.GetCustomAttribute<Nethermind.Config.ConfigItemAttribute>()!.DefaultValue}`)";

    // Markers for the forms Filter.ReadJson accepts; its range bounds are parsed from their text, so they take no EIP-1898 object
    private sealed class FilterAddress;
    private sealed class FilterBlockBound;
    private sealed class FilterBlockHash;
    private sealed class FilterTopics;

    // The `ex` object ParityVmOperationTraceConverter writes from the operation's own members
    private sealed class ParityVmOperationExecution;

    // A hex quantity with a leading `-` when negative, as ParityTraceResultConverter writes stateGasUsed
    private sealed class SignedQuantity;

    private const string StateChangeLabel =
        "`\"=\"` (unchanged), or _object_ `{\"+\": value}` (added), `{\"-\": value}` (removed) or `{\"*\": {\"from\": value, \"to\": value}}` (changed), with each value ";

    private static string StateChange(string value) => StateChangeLabel + value;

    // Assemblies whose RPC modules are registered only on the networks of one chain
    private static readonly Dictionary<string, string> _chainAssemblies = new()
    {
        ["Nethermind.Taiko"] = "Taiko",
        ["Nethermind.Xdc"] = "XDC",
    };

    // Successful null results the attributes do not declare. The result type annotations are no guide: many are
    // nullable for methods that fail instead of returning null.
    private static readonly Dictionary<string, string> _nullResults = new()
    {
        // GetBlobsHandlerV2: NotFound unless AllowPartialReturn (V3), and while behind the head
        [nameof(IEngineRpcModule.engine_getBlobsV2)] = "`result` is `null` when any requested blob is missing from the pool, or while the node is behind the chain head.",
        [nameof(IEngineRpcModule.engine_getBlobsV3)] = "`result` is `null` while the node is behind the chain head.",
        // GetBlobsHandlerV4: NotAvailable while syncing
        [nameof(IEngineRpcModule.engine_getBlobsV4)] = "`result` is `null` while the node is syncing.",
        // DebugRpcModule.debug_getBadBlocks moves the written file into place and answers null
        [nameof(IDebugRpcModule.debug_getBadBlocks)] = "`result` is `null` when `file` is given and the list is written to it.",
        // TaikoEngineRpcModule answers L1OriginByBatchIdNullResult and BlockIdBatchLookupNullResult; the threshold is the
        // network's last Pacaya block
        [nameof(ITaikoEngineRpcModule.taikoAuth_lastL1OriginByBatchID)] =
            "`result` is `null` when no block of the batch is found, when its last block is below the network's batch lookup threshold, or when that block has no L1 origin.",
        [nameof(ITaikoEngineRpcModule.taikoAuth_lastCertainL1OriginByBatchID)] =
            "`result` is `null` when the database has no last block for the batch, when that block is below the network's batch lookup threshold, or when it has no L1 origin.",
        [nameof(ITaikoEngineRpcModule.taikoAuth_lastBlockIDByBatchID)] =
            "`result` is `null` when the batch's last block is below the network's batch lookup threshold.",
        [nameof(ITaikoEngineRpcModule.taikoAuth_lastCertainBlockIDByBatchID)] =
            "`result` is `null` when the database has no last block for the batch, or when that block is below the network's batch lookup threshold.",
        // XdcExtendedEthModule answers null for a transaction it cannot prove
        [nameof(IXdcExtendedEthRpcModule.eth_getTransactionAndReceiptProof)] =
            "`result` is `null` when the transaction, its block, or its receipt is not found.",
    };

    // Results whose array items can be null: GetBlobsHandler adds null for a missing blob, BlobsV2DirectResponse writes
    // one under AllowPartialReturn (V3), GetBlobsHandlerV4 leaves a blob without cells null, and
    // PayloadBodiesHandlerHelper keeps a null in the place of each block it does not find
    private static readonly Dictionary<string, string> _nullItemResults = new()
    {
        [nameof(IEngineRpcModule.engine_getBlobsV1)] = "A blob missing from the pool is a `null` item.",
        [nameof(IEngineRpcModule.engine_getBlobsV3)] = "A blob missing from the pool is a `null` item.",
        [nameof(IEngineRpcModule.engine_getBlobsV4)] = "A blob with no cells in the pool is a `null` item. In each item, `blob_cells` and `proofs` follow the set bits of `indicesBitarray` in increasing order, with `null` for a requested cell that is unavailable and for its proof.",
        [nameof(IEngineRpcModule.engine_getPayloadBodiesByHashV1)] = PayloadBodiesByHashNullItems,
        [nameof(IEngineRpcModule.engine_getPayloadBodiesByHashV2)] = PayloadBodiesByHashNullItems,
        [nameof(IEngineRpcModule.engine_getPayloadBodiesByRangeV1)] = PayloadBodiesByRangeNullItems,
        [nameof(IEngineRpcModule.engine_getPayloadBodiesByRangeV2)] = PayloadBodiesByRangeNullItems,
    };

    private const string PayloadBodiesByHashNullItems = "A block that is not known, or whose body is not stored, is a `null` item.";
    private const string PayloadBodiesByRangeNullItems = "A number without a canonical block, or a block whose body is not stored, is a `null` item.";

    // Results declared with nullable items that are never written as null: GetBlobsHandlerV2 answers a null result instead
    // unless AllowPartialReturn (V3)
    private static readonly HashSet<string> _nonNullItemResults = [nameof(IEngineRpcModule.engine_getBlobsV2)];

    // Array members whose items are written as null: GetBlobsHandlerV4.CreateResponseEntry leaves an unavailable
    // requested cell and its proof null, and BlobsV4DirectResponse writes them
    private static readonly HashSet<(Type Type, string Member)> _nullItemMembers =
    [
        (typeof(Nethermind.Merge.Plugin.Data.BlobCellsAndProofs), "blob_cells"),
        (typeof(Nethermind.Merge.Plugin.Data.BlobCellsAndProofs), "proofs"),
    ];

    private static bool ResultCanBeNull(string method, JsonRpcMethodAttribute attr) => attr.ResultCanBeNull || _nullResults.ContainsKey(method);

    // JsonRpcContext authenticates IPC and JWT URLs: the engine URL serves EngineEnabledModules, JsonRpcUrl.Parse leaves
    // a `no-auth` entry unauthenticated, and JsonRpcUrlCollection skips an engine entry while the engine URL is set
    private static string AuthenticationNote(string module, string jwt) =>
        $"Requires an authenticated connection: the Engine API port with `{module}` added to `JsonRpc.EngineEnabledModules` and a {jwt}, or IPC with `{module}` enabled. " +
        $"An `AdditionalRpcUrls` entry listing both `engine` and `{module}` also works with a JWT, unless it ends in `no-auth`; such an entry is skipped while `JsonRpc.EnginePort` is set and `JsonRpc.EngineHost` is not blank.";
}
