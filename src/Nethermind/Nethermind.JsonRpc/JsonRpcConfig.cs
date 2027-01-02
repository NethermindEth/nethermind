// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Core.Extensions;
using Nethermind.JsonRpc.Modules;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc;

public class JsonRpcConfig : IJsonRpcConfig
{
    public static readonly JsonRpcConfig Default = new();
    private int? _webSocketsPort;
    private string[] _enabledModules = ModuleType.DefaultModules.ToArray();
    public bool Enabled { get; set; }
    public string Host { get; set; } = "127.0.0.1";
    public int Timeout { get; set; } = 20000;
    public int RequestQueueLimit { get; set; } = 500;
    public int MaxConcurrentSharedRequests { get; set; } = 10000;
    public string RpcRecorderBaseFilePath { get; set; } = "logs/rpc.{counter}.txt";

    public RpcRecorderState RpcRecorderState { get; set; } = RpcRecorderState.None;

    public int Port { get; set; } = 8545;

    public int WebSocketsPort
    {
        get => _webSocketsPort ?? Port;
        set => _webSocketsPort = value;
    }

    public string? IpcUnixDomainSocketPath { get; set; } = null;

    public bool RestrictIpcSocketPermissions { get; set; } = true;

    /// <inheritdoc/>
    public string[]? IpcEnabledModules { get; set; } = null;

    public string[] EnabledModules
    {
        get => _enabledModules;
        set
        {
            _enabledModules = value.Where(static m => !string.IsNullOrWhiteSpace(m)).ToArray();
        }
    }

    public string[] AdditionalRpcUrls { get; set; } = [];
    public ulong? GasCap { get; set; } = 200000000;
    public int ReportIntervalSeconds { get; set; } = 300;
    public bool BufferResponses { get; set; }
    public string CallsFilterFilePath { get; set; } = "Data/jsonrpc.filter";
    public long? MaxRequestBodySize { get; set; } = 30000000;
    public int MaxLogsPerResponse { get; set; } = 20_000;
    public int MaxSubscriptionsPerConnection { get; set; } = 1_000;
    public int MaxSubscriptions { get; set; } = 10_000;
    public int OverlayMaxBlockRange { get; set; } = 1_000;
    public bool EnableTracingStreamMode { get; set; } = true;
    public bool EnableLogsStreamMode { get; set; } = false;
    public long? MaxLogsResponseBodySize { get; set; } = null;
    public long MaxBufferedTraceLogSize { get; set; } = 256.MiB;
    public bool EnableInlineJsTracers { get; set; }
    public int JsTracerMaxCollectionLength { get; set; } = Engine.DefaultMaxCollectionLength;
    public int JsTracerMaxJsonParseLength { get; set; } = Engine.DefaultMaxJsonParseLength;
    public int? DebugModuleConcurrentInstances { get; set; } = null;
    public int? TraceModuleConcurrentInstances { get; set; } = null;
    public int TraceBlockParallelism { get; set; } = 4;
    public int? EthModuleConcurrentInstances { get; set; } = null;
    public int? EthCallMaxConcurrentRequests { get; set; } = null;
    public bool EnableBasicBlockRunner { get; set; }
    public string? JwtSecretFile { get; set; } = null;
    public bool UnsecureDevNoRpcAuthentication { get; set; }
    public int? MaxLoggedRequestParametersCharacters { get; set; } = null;
    public string[]? MethodsLoggingFiltering { get; set; } =
    {
        "engine_newPayloadV1",
        "engine_newPayloadV2",
        "engine_newPayloadV3",
        "engine_forkchoiceUpdatedV1",
        "engine_forkchoiceUpdatedV2",
        "flashbots_validateBuilderSubmissionV3",
        "eth_signTransaction"
    };
    public string EngineHost { get; set; } = "127.0.0.1";
    public int? EnginePort { get; set; } = null;
    public string[] EngineEnabledModules { get; set; } = ModuleType.DefaultEngineModules.ToArray();
    public int MaxBatchSize { get; set; } = 1024;
    public int JsonSerializationMaxDepth { get; set; } = EthereumJsonSerializer.DefaultMaxDepth;
    public long? MaxBatchResponseBodySize { get; set; } = 32.MiB;
    public long MaxUnsentResponsesSize { get; set; } = 512.MiB;
    public int MinResponseDataRate { get; set; } = 64 * 1024;
    public int MaxUnsentResponsesPerAddress { get; set; } = 8;
    public long? MaxSimulateBlocksCap { get; set; } = 256;
    public long? MaxSimulateCallsCap { get; set; } = 10000;
    public long? MaxSimulateCallsPerBlockCap { get; set; } = 5000;
    public long? MaxSimulateReturnDataSize { get; set; } = 32.MiB;
    public int EstimateErrorMargin { get; set; } = 150;
    public ulong RpcTxFeeCap { get; set; } = (ulong)1.Ether;
    public bool EnableEthSignTransaction { get; set; }
    public string[] CorsOrigins { get; set; } = ["*"];
    public string[] AllowedHosts { get; set; } = ["*"];
    public string[] EngineAllowedHosts { get; set; } = ["*"];
    public int WebSocketsProcessingConcurrency { get; set; } = 16;
    public long MaxUnsentWebSocketResponseSize { get; set; } = 64.MiB;
    public int IpcProcessingConcurrency { get; set; } = 16;
    public int BatchProcessingConcurrency { get; set; } = 4;
    public bool EnablePerMethodMetrics { get; set; } = true;
    public int FiltersTimeout { get; set; } = 900000;
    public int MaxFilters { get; set; } = 10_000;
    public int MaxFiltersPerClient { get; set; } = 1000;
    public bool PreloadRpcModules { get; set; }
    public bool StrictHexFormat { get; set; } = true;
    public int RpcTxSyncDefaultTimeoutMs { get; set; } = 20_000;
    public int RpcTxSyncMaxTimeoutMs { get; set; } = 60_000;
    public int RpcTxSyncMaxConcurrentRequests { get; set; } = 128;
    public int FeeHistoryMaxBlockCount { get; set; } = 1024;
    public int? FeeHistoryMaxConcurrentRequests { get; set; } = null;
    public string[] AdditionalTrustedNetworks { get; set; } = [];
    public string[] TrustedProxyNetworks { get; set; } = [];
    public bool RequestDecompressionEnabled { get; set; }
    public bool CompressTrustedResponses { get; set; }
    public bool PreferInlineScheduling { get; set; }
};
