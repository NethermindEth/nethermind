// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;

namespace Nethermind.JsonRpc;

public interface IJsonRpcConfig : IConfig
{
    [ConfigItem(
        Description = "Whether to enable the JSON-RPC service.",
        DefaultValue = "false")]
    bool Enabled { get; set; }

    [ConfigItem(Description = "The JSON-RPC service host.", DefaultValue = "127.0.0.1", IsSensitiveWhenMasked = true)]
    string Host { get; set; }

    [ConfigItem(Description = "The request timeout, in milliseconds.", DefaultValue = "20000")]
    int Timeout { get; set; }

    [ConfigItem(
        Description = """
            The max number of concurrent requests waiting in the exclusive (non-sharable) queue for:

            - `eth_getLogs`
            - `eth_getFilterLogs`
            - `eth_newFilter`
            - `eth_newBlockFilter`
            - `eth_newPendingTransactionFilter`
            - `eth_uninstallFilter`

            Calls beyond the limit return HTTP 503 immediately. `0` to lift the limit.
            """,
        DefaultValue = "500")]
    int RequestQueueLimit { get; set; }

    [ConfigItem(
        Description = """
            The max number of concurrent in-flight requests on the shared (sharable) singleton handler.
            Caps heavy methods promoted to sharable — `eth_call`, `eth_estimateGas`,
            `eth_createAccessList` — preventing unbounded concurrency from exhausting memory.
            Light sharable methods (e.g. `eth_blockNumber`, `eth_getBalance`) complete in <1 ms and
            effectively never approach this limit. `eth_sendRawTransactionSync` holds a slot for as long
            as it waits for inclusion; see `RpcTxSyncMaxConcurrentRequests`. `0` to lift the limit.
            """,
        DefaultValue = "10000")]
    int MaxConcurrentSharedRequests { get; set; }

    [ConfigItem(
        Description = "The path to the base file for diagnostic recording.",
        DefaultValue = "logs/rpc.{counter}.txt", IsSensitiveWhenMasked = true)]
    string RpcRecorderBaseFilePath { get; set; }

    [ConfigItem(Description = "The diagnostic recording mode.", DefaultValue = "None")]
    RpcRecorderState RpcRecorderState { get; set; }

    [ConfigItem(Description = "The JSON-RPC service HTTP port.", DefaultValue = "8545", IsPortOption = true)]
    int Port { get; set; }

    [ConfigItem(Description = "The JSON-RPC service WebSockets port.", DefaultValue = "8545", IsPortOption = true)]
    int WebSocketsPort { get; set; }

    [ConfigItem(Description = "The path to connect a UNIX domain socket over.", IsSensitiveWhenMasked = true)]
    string? IpcUnixDomainSocketPath { get; set; }

    [ConfigItem(Description = "Whether to set the IPC socket UNIX file permissions to owner-only (600).", DefaultValue = "true")]
    bool RestrictIpcSocketPermissions { get; set; }

    /// <summary>
    /// Gets or sets the JSON-RPC namespaces enabled over IPC. Defaults to <see langword="null"/>;
    /// a null or empty array uses <see cref="EnabledModules"/>.
    /// </summary>
    [ConfigItem(Description = "An array of JSON-RPC namespaces to enable over the IPC socket, for instance `[engine,eth]`. If not set or empty, the IPC socket uses `JsonRpc.EnabledModules`.")]
    string[]? IpcEnabledModules { get; set; }

    [ConfigItem(
        Description = """
            An array of JSON-RPC namespaces to enable. For instance, `[debug,eth]`.

            Built-in namespaces:

            - `admin`
            - `client`
            - `debug`
            - `engine`
            - `eth`
            - `evm`
            - `health`
            - `net`
            - `parity`
            - `personal`
            - `proof`
            - `rpc`
            - `subscribe`
            - `trace`
            - `txpool`
            - `web3`


            """,
        DefaultValue = "[Eth,Subscribe,Trace,TxPool,Web3,Proof,Net,Parity,Health,Rpc]")]
    string[] EnabledModules { get; set; }

    [ConfigItem(
        Description = "An array of additional JSON-RPC URLs to listen at with protocol and JSON-RPC namespace list. For instance, `[http://localhost:8546|http;ws|eth;web3]`.",
        DefaultValue = "[]", IsSensitiveWhenMasked = true)]
    string[] AdditionalRpcUrls { get; set; }

    [ConfigItem(Description = "The maximum gas limit for `eth_call` and `eth_estimateGas`.", DefaultValue = "200000000")]
    ulong? GasCap { get; set; }

    [ConfigItem(
        Description = "The interval, in seconds, between the JSON-RPC stats report log.",
        DefaultValue = "300")]
    int ReportIntervalSeconds { get; set; }

    [ConfigItem(
        Description = "Whether to buffer responses before sending them. This allows using of `Content-Length` instead of `Transfer-Encoding: chunked`. Note that it may degrade performance on large responses. The max buffered response length is 2GB. Chunked responses can be larger.",
        DefaultValue = "false")]
    bool BufferResponses { get; set; }

    [ConfigItem(
        Description = "The path to a file with the list of new-line-separated JSON-RPC calls. If specified, only the calls from that file are allowed.",
        DefaultValue = "Data/jsonrpc.filter", IsSensitiveWhenMasked = true)]
    string CallsFilterFilePath { get; set; }

    [ConfigItem(Description = "The max length of an HTTP request body or a WebSocket message, in bytes.", DefaultValue = "30000000")]
    long? MaxRequestBodySize { get; set; }

    [ConfigItem(
        Description = "The max number of logs per response for the `eth_getLogs` JSON-RPC method, and of block numbers per response for `logIndex_blockNumbers`. `0` to lift the limit.",
        DefaultValue = "20000")]
    public int MaxLogsPerResponse { get; set; }

    [ConfigItem(
        Description = "The max number of `eth_subscribe` and `admin_subscribe` subscriptions of one WebSocket or IPC connection. A call above this limit returns a `LimitExceeded` error. `0` to lift the limit.",
        DefaultValue = "1000")]
    public int MaxSubscriptionsPerConnection { get; set; }

    [ConfigItem(
        Description = "The max number of `eth_subscribe` and `admin_subscribe` subscriptions of all connections together. A call above this limit returns a `LimitExceeded` error. IPC and authenticated connections are not refused by this limit. `0` to lift the limit.",
        DefaultValue = "10000")]
    public int MaxSubscriptions { get; set; }

    [ConfigItem(
        Description = "The max number of blocks the `overlay_getLogs` JSON-RPC method re-executes in one call. `0` to lift the limit.",
        DefaultValue = "1000")]
    int OverlayMaxBlockRange { get; set; }

    [ConfigItem(
        Description = "Whether to stream `debug_trace*` and `trace_*` responses as the EVM executes (lower TTFB and bounded memory). For `debug_trace*` can be overridden per-call via `GethTraceOptions.StreamMode`.",
        DefaultValue = "true")]
    public bool EnableTracingStreamMode { get; set; }

    [ConfigItem(
        Description = "Whether to stream `eth_getLogs` and `eth_getFilterLogs` responses as logs are found. When enabled, unauthenticated responses stop at `MaxLogsPerResponse` or `MaxLogsResponseBodySize` instead of buffering the full result and returning a limit error.",
        DefaultValue = "false")]
    public bool EnableLogsStreamMode { get; set; }

    [ConfigItem(
        Description = "The max response body size, in bytes, for streamed `eth_getLogs` and `eth_getFilterLogs` JSON-RPC responses. Ignored unless `EnableLogsStreamMode` is enabled. `null` to use `MaxBatchResponseBodySize`.",
        DefaultValue = "null")]
    public long? MaxLogsResponseBodySize { get; set; }

    [ConfigItem(
        Description = "The max opcode log size, in bytes, per transaction of a `debug_trace*` or `debug_simulateV1` trace held in memory rather than streamed. Larger or unlimited `limit` trace options are lowered to it. For `debug_traceCall`, `debug_traceTransaction` and `debug_traceBlock*`, `limit` counts opcode steps, and this byte cap applies independently of it. For `callTracer` and `keccak256PreimageTracer` this is a request-wide limit on collected call data, logs, or preimages. It is also the max size, in bytes, of the trace data (call inputs, return data, code, memory, stack and storage changes) that a buffered `trace_*` request keeps over all the blocks it traces, and that a streamed `trace_*` request keeps per transaction; a larger trace fails. The transactions of a block streamed in parallel by `trace_block` or `trace_replayBlockTransactions` wait for room within it rather than fail, but for the earliest one not released yet, so together they keep at most twice as much; those of `trace_filter` fail when they do not fit together. `trace_simulateV1` keeps at most a third of it, as its response is serialized whole after the traces. `0` or negative to lift the limit.",
        DefaultValue = "268435456")]
    public long MaxBufferedTraceLogSize { get; set; }

    [ConfigItem(
        Description = "Allow inline JavaScript in debug traces and simulations. Enable only for trusted callers. Shipped tracers remain available by name.",
        DefaultValue = "false")]
    public bool EnableInlineJsTracers { get; set; }

    [ConfigItem(
        Description = "The max number of elements a JavaScript tracer can pass to one call of a collection built-in, such as `Array.prototype.fill`, `Array.from` or `Object.keys`. Larger calls fail the trace. `Array.prototype.sort` and `Array.prototype.toSorted` use the lower of this limit and 65536 elements. The default keeps calls below the V8 heap limit. Raise it for tracers that build larger collections.",
        DefaultValue = "1048576")]
    public int JsTracerMaxCollectionLength { get; set; }

    [ConfigItem(
        Description = "The max length, in characters, of the text a JavaScript tracer can pass to `JSON.parse`. Longer text fails the trace.",
        DefaultValue = "33554432")]
    public int JsTracerMaxJsonParseLength { get; set; }

    [ConfigItem(
        Description = "The number of concurrent instances of the Debug RPC module (`debug_trace*`, `debug_getRawBlock`, etc.). Calls beyond this cap wait up to `Timeout`, then fail with `ModuleTimeout`. Defaults to the number of logical processors capped at 16. JavaScript tracers, shipped or inline, run in separate worker processes, at most 4 at a time and one per JavaScript tracer of a `muxTracer`: a call that needs a worker while all 4 are busy fails at once with `Too many requests` (-32005) rather than waiting.")]
    public int? DebugModuleConcurrentInstances { get; set; }

    [ConfigItem(
        Description = "The number of concurrent instances of the Trace RPC module (`trace_block`, `trace_transaction`, `trace_replay*`, etc.). Calls beyond this cap wait up to `Timeout`, then fail with `ModuleTimeout`. Each instance holds block-processing environments for the life of the process. Instances are created on demand up to this cap, or all at startup with `PreloadRpcModules`, even if the Trace module is not enabled. Defaults to the number of logical processors.")]
    public int? TraceModuleConcurrentInstances { get; set; }

    [ConfigItem(
        Description = "The maximum number of workers tracing block transactions at once across the whole node in `debug_traceBlock*` and `trace_block`, for blocks whose transactions can each be traced alone on the state before it: blocks that carry an access list, and, with `FlatDb.HistoryTransactionIndexEnabled`, blocks covered by the transaction index. Debug and trace, and both kinds of block, share this one budget. `0` or `1` traces such blocks sequentially; larger values are capped at the number of logical processors and at 16. Once a block has been traced in parallel, the node keeps up to this many processing environments and twice this many background threads for debug, and as many again for trace. The deprecated `FlatDb.HistoryTransactionIndexTraceParallelism`, when set to anything but `0`, sizes this budget instead.",
        DefaultValue = "4")]
    public int TraceBlockParallelism { get; set; }

    [ConfigItem(
        Description = """
            The number of concurrent instances for non-sharable calls:

            - `eth_getLogs`
            - `eth_getFilterLogs`
            - `eth_newBlockFilter`
            - `eth_newFilter`
            - `eth_newPendingTransactionFilter`
            - `eth_uninstallFilter`

            This limits the load on the CPU and I/O to reasonable levels. If the limit is exceeded,
            HTTP 503 is returned along with the JSON-RPC error. Also acts as the hard active
            concurrency cap on the override-path env pool used by sharable `eth_call` /
            `eth_estimateGas` / `eth_createAccessList` when called with state or blob-base-fee
            overrides: calls beyond this cap fail with a `LimitExceeded` JSON-RPC error. Defaults
            to the number of logical processors.
            """)]
    int? EthModuleConcurrentInstances { get; set; }

    [ConfigItem(Description = "The maximum number of `eth_call`, `eth_estimateGas` and `eth_createAccessList` requests that execute at a time, with or without overrides. A request above this number waits for a free slot for up to `JsonRpc.Timeout` and then fails with a `ModuleTimeout` JSON-RPC error. Waiting requests do not hold a thread and count toward `JsonRpc.RequestQueueLimit`; a request that would exceed it fails at once with a `LimitExceeded` JSON-RPC error. `0` or negative disables the limit. Defaults to four times the number of logical processors.")]
    int? EthCallMaxConcurrentRequests { get; set; }

    /// <summary>Whether read-only calls run hot code in basic blocks. Defaults to false.</summary>
    /// <remarks>Plugins that omit this option use ordinary dispatch.</remarks>
    [ConfigItem(Description = "Whether to enable the experimental EVM basic block runner for read-only calls, including `eth_call`, `eth_estimateGas` and `eth_createAccessList`.", DefaultValue = "false", HiddenFromDocs = true)]
    bool EnableBasicBlockRunner { get => false; set { } }

    [ConfigItem(Description = "The path to the JWT secret file required for the Engine API authentication.", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    public string? JwtSecretFile { get; set; }

    [ConfigItem(Description = "Whether to disable authentication of the Engine API. Should not be used in production environments.", DefaultValue = "false", HiddenFromDocs = true)]
    public bool UnsecureDevNoRpcAuthentication { get; set; }

    [ConfigItem(
        Description = "Deprecated. JSON-RPC request parameters are omitted from logs.",
        DefaultValue = "null")]
    int? MaxLoggedRequestParametersCharacters { get; set; }

    [ConfigItem(
        Description = "An array of the method names not to log.",
        DefaultValue = "[engine_newPayloadV1,engine_newPayloadV2,engine_newPayloadV3,engine_forkchoiceUpdatedV1,engine_forkchoiceUpdatedV2,flashbots_validateBuilderSubmissionV3,eth_signTransaction]")]
    public string[]? MethodsLoggingFiltering { get; set; }

    [ConfigItem(Description = "The Engine API host.", DefaultValue = "127.0.0.1", IsSensitiveWhenMasked = true)]
    string EngineHost { get; set; }

    [ConfigItem(Description = "The Engine API port.", DefaultValue = "null", IsPortOption = true)]
    int? EnginePort { get; set; }

    [ConfigItem(
        Description = "An array of additional JSON-RPC URLs to listen at with protocol and JSON-RPC namespace list for Engine API.",
        DefaultValue = "[Net,Eth,Subscribe,Web3]")]
    string[] EngineEnabledModules { get; set; }

    [ConfigItem(Description = "The max number of JSON-RPC requests in a batch.", DefaultValue = "1024")]
    int MaxBatchSize { get; set; }

    [ConfigItem(Description = "The maximum depth of JSON response object tree.", DefaultValue = "4096")]
    int JsonSerializationMaxDepth { get; set; }

    [ConfigItem(Description = "The max batch size limit for batched JSON-RPC calls.", DefaultValue = "33554432")]
    long? MaxBatchResponseBodySize { get; set; }

    [ConfigItem(Description = "The max total size, in bytes, of HTTP JSON-RPC responses to unauthenticated URLs that are written but not yet sent. One response alone can use all of it. While a remote address has other unsent responses, it can hold at most 1/16 of it. IPv6 addresses are grouped by their /64 prefix, and a connection without a known address counts alone. A response that would go above either limit is not sent and its connection is closed; responses already in progress are not affected. Streamed results are not counted when `BufferResponses` is off, and bytes that a streamed result flushes are released when the streamed result ends. A batch that reaches `MaxBatchResponseBodySize` first, when that value is not above the share of one address, ends with the batch limit errors instead. For a connection from a loopback address or from `TrustedProxyNetworks`, the address is taken from the `X-Forwarded-For` header when it has one. `0` or negative to disable this limit.", DefaultValue = "536870912")]
    long MaxUnsentResponsesSize { get; set; }

    [ConfigItem(Description = "The max number of HTTP JSON-RPC responses to unauthenticated URLs that one remote address, or one IPv6 /64 prefix, can have with more than 1 MiB written but not yet sent. Smaller responses, and responses still being written below that size, are not counted. A further response above 1 MiB is not sent and its connection is closed. For a connection from a loopback address or from `TrustedProxyNetworks`, the address is taken from the `X-Forwarded-For` header when it has one. `0` or negative to disable. Ignored when `MaxUnsentResponsesSize` is disabled.", DefaultValue = "8")]
    int MaxUnsentResponsesPerAddress { get; set; }

    [ConfigItem(Description = "The min rate, in bytes per second, at which a caller of an unauthenticated HTTP JSON-RPC URL must read a response, after a grace period of 10 seconds. The server closes the connection of a caller that reads more slowly. `0` disables the rate, also the server default one.", DefaultValue = "65536")]
    int MinResponseDataRate { get; set; }

    [ConfigItem(Description = "The max block count limit for the `eth_simulate` JSON-RPC method.", DefaultValue = "256")]
    long? MaxSimulateBlocksCap { get; set; }

    [ConfigItem(Description = "The max total call count, across all blocks, for `eth_simulateV1`, `debug_simulateV1`, `trace_simulateV1` and, with bundle overrides, `debug_traceCallMany`.", DefaultValue = "10000")]
    long? MaxSimulateCallsCap { get; set; }

    [ConfigItem(Description = "The max call count per block (per bundle for `debug_traceCallMany`) for the methods that `MaxSimulateCallsCap` covers.", DefaultValue = "5000")]
    long? MaxSimulateCallsPerBlockCap { get; set; }

    [ConfigItem(Description = "The max total size, in bytes, of the return data, revert data and error messages of all calls in one `eth_simulateV1` request. A request whose calls return more fails with a client limit error.", DefaultValue = "33554432")]
    long? MaxSimulateReturnDataSize { get => null; set { } }

    [ConfigItem(Description = "The error margin used in the `eth_estimateGas` JSON-RPC method, in basis points.", DefaultValue = "150")]
    int EstimateErrorMargin { get; set; }

    [ConfigItem(Description = "Maximum total tx fee (gasPrice * gasLimit, in wei) the node will sign in eth_signTransaction. 0 disables the cap. Default 1 ETH.", DefaultValue = "1000000000000000000")]
    ulong RpcTxFeeCap { get; set; }

    [ConfigItem(Description = "Whether to enable eth_signTransaction. Disabled by default; enable only on nodes that explicitly manage unlocked accounts.", DefaultValue = "false")]
    bool EnableEthSignTransaction { get; set; }

    [ConfigItem(Description = "The JSON-RPC server CORS origins. Also limits WebSocket connections: a handshake with an `Origin` header not in this list is refused with HTTP 403; handshakes without an `Origin` header are accepted.", DefaultValue = "*", IsSensitiveWhenMasked = true)]
    string[] CorsOrigins { get; set; }

    [ConfigItem(Description = "The `Host` header values the JSON-RPC server accepts on URLs without authentication, as host names without a port, for example `localhost` or `*.example.com`. Matching ignores the port and case. Requests with other host names get HTTP 403. Requests with an IP address or without a `Host` header are always accepted. `*` accepts all hosts. To stop web pages from calling the server, also limit `CorsOrigins`.", DefaultValue = "*", IsSensitiveWhenMasked = true)]
    string[] AllowedHosts { get; set; }

    [ConfigItem(Description = "The `Host` header values the JSON-RPC server accepts on authenticated (Engine API) URLs. The rules are the same as for `AllowedHosts`.", DefaultValue = "*", IsSensitiveWhenMasked = true)]
    string[] EngineAllowedHosts { get; set; }

    [ConfigItem(Description = "The number of requests one public WebSocket connection processes at a time. Requests pipelined on one connection are processed and answered in any order; each response carries its request id, and a batch is still processed and answered in order as one message. Connections that are authenticated or enable the Engine module always process their requests one by one. Set to 1 if a client relies on the order, for example when it pipelines dependent transactions such as blob transactions with consecutive nonces.", DefaultValue = "16")]
    int WebSocketsProcessingConcurrency { get; set; }

    [ConfigItem(Description = "The max size, in bytes, of a written but not yet sent response on one WebSocket connection to an unauthenticated URL. A connection is closed when its response is larger, or when the send does not complete within `JsonRpc.Timeout` plus one second for each 64 KiB of the response, at most five minutes more. `0` or negative to disable both.", DefaultValue = "67108864")]
    long MaxUnsentWebSocketResponseSize { get; set; }

    [ConfigItem(Description = "The number of requests one IPC connection processes at a time. Requests pipelined on one connection are processed and answered in any order; each response carries its request id, and a batch is still processed and answered in order as one message. When `JsonRpc.EnabledModules` includes the Engine module, IPC always processes its requests one by one. Set to 1 if a client relies on the order, for example when it pipelines dependent transactions such as blob transactions with consecutive nonces.", DefaultValue = "16")]
    int IpcProcessingConcurrency { get; set; }

    [ConfigItem(Description = "The number of consecutive `eth_call`, `eth_estimateGas` and `eth_createAccessList` requests of one batch that execute at a time, capped at `JsonRpc.EthModuleConcurrentInstances`. `debug_traceCall` and `debug_traceTransaction` with a native tracer join them while the batch window (this number, capped at `JsonRpc.EthModuleConcurrentInstances` and the batch length) is at most `JsonRpc.DebugModuleConcurrentInstances`, and `trace_transaction` joins them while the window is at most `JsonRpc.TraceModuleConcurrentInstances` and `JsonRpc.EnableTracingStreamMode` is off. Responses keep the request order, and any other request in the batch waits for the ones before it and executes alone. Set to 1 to execute batch requests one by one.", DefaultValue = "4")]
    int BatchProcessingConcurrency { get; set; }

    [ConfigItem(Description = "Enable per-method call metric", DefaultValue = "true")]
    bool EnablePerMethodMetrics { get; set; }

    [ConfigItem(Description = "The eth_filters timeout, in milliseconds.", DefaultValue = "900000")]
    int FiltersTimeout { get; set; }

    [ConfigItem(
        Description = "The max number of filters installed at a time by all clients together with the `eth_newFilter`, `eth_newBlockFilter`, and `eth_newPendingTransactionFilter` JSON-RPC methods. Calls beyond the limit return error `-32005`. `0` or less to lift the limit.",
        DefaultValue = "10000")]
    int MaxFilters { get; set; }

    [ConfigItem(
        Description = """
            The max number of filters a single client can have installed at once with `eth_newFilter`,
            `eth_newBlockFilter` and `eth_newPendingTransactionFilter`. A client is the remote IP address (an IPv6 /64)
            of HTTP and WebSocket calls. For a connection from a loopback address or from `TrustedProxyNetworks`,
            the address is taken from the `X-Forwarded-For` header when it has one. IPC is not limited.
            Calls beyond the limit return error `-32005`. `0` to lift the limit.
            """,
        DefaultValue = "1000")]
    int MaxFiltersPerClient { get; set; }

    [ConfigItem(Description = "Preload rpc modules. Useful in rpc provider to reduce latency on first request.", DefaultValue = "false")]
    bool PreloadRpcModules { get; set; }

    [ConfigItem(
        Description = "Enable strict parsing rules for Block Params and Hashes in RPC requests. this will decrease compatibility but increase compliance with the spec.",
        DefaultValue = "true")]
    bool StrictHexFormat { get; set; }

    [ConfigItem(Description = "Default server-side wait, in milliseconds, for eth_sendRawTransactionSync when the caller omits the timeout argument.", DefaultValue = "20000")]
    int RpcTxSyncDefaultTimeoutMs { get; set; }

    [ConfigItem(Description = "Maximum server-side wait, in milliseconds, that eth_sendRawTransactionSync will accept; client-supplied timeouts above this are clamped down.", DefaultValue = "60000")]
    int RpcTxSyncMaxTimeoutMs { get; set; }

    /// <summary>
    /// Maximum number of concurrent eth_sendRawTransactionSync calls. Defaults to 128; 0 disables this limit.
    /// </summary>
    [ConfigItem(Description = "Maximum number of concurrent eth_sendRawTransactionSync calls, independent of EthModuleConcurrentInstances. Excess calls are rejected before submitting the transaction. Each pending call also counts against MaxConcurrentSharedRequests for up to RpcTxSyncMaxTimeoutMs, so keep this well below MaxConcurrentSharedRequests. 0 disables this limit; MaxConcurrentSharedRequests then remains the only bound (none if it is 0 too).", DefaultValue = "128")]
    int RpcTxSyncMaxConcurrentRequests { get; set; }

    [ConfigItem(Description = "The maximum number of blocks one `eth_feeHistory` call returns, from 1 to 1024; `0`, negative values and values above 1024 mean 1024. A larger `blockCount` is lowered to it, so the response then covers fewer blocks than requested.", DefaultValue = "1024")]
    int FeeHistoryMaxBlockCount { get; set; }

    [ConfigItem(Description = "The maximum number of `eth_feeHistory` calls at once that need blocks missing from the fee cache of recent blocks. Calls served from that cache take no slot; one successful read of a cached block's reward data is shared by the calls that ask for it. Calls beyond the cap return `LimitExceeded` at once instead of waiting; a newest block whose header is not found gets the usual not-found error instead. Right after a restart, recent blocks count until each has been read once. `0` or negative to lift the limit. Defaults to a quarter of the number of logical processors, at least 1.")]
    int? FeeHistoryMaxConcurrentRequests { get; set; }

    [ConfigItem(
        Description = """
            Additional CIDR networks treated as trusted local sources for the JSON-RPC fast lane.
            Loopback and RFC1918 ranges (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16) are always trusted.
            Invalid entries are logged and ignored.
            """,
        DefaultValue = "[]")]
    string[] AdditionalTrustedNetworks { get; set; }

    [ConfigItem(
        Description = """
            IPv4 CIDR networks of reverse proxies whose `X-Forwarded-For` header the HTTP JSON-RPC unsent response limits per address and `MaxFiltersPerClient` use. Loopback addresses are always trusted.
            The header is used only from trusted proxies. The limits per address apply to the right-most address in it that is not itself a trusted proxy, so the proxy must append the address of its caller to the header. This applies to loopback proxies too. A proxy that passes its caller's header through without appending to it, or a TCP tunnel, gives no reliable client address.
            Without the header, or if it has no such address, the proxy address is used.
            Invalid entries are logged and ignored.
            """,
        DefaultValue = "[]")]
    string[] TrustedProxyNetworks { get; set; }

    [ConfigItem(
        Description = """
            Whether to accept HTTP JSON-RPC request bodies compressed with `gzip`, `deflate`, or `br`, as declared by the `Content-Encoding` header.
            A per-port size limit or `MaxRequestBodySize` is required and applies to the decompressed body. If neither limit is set, requests with a non-identity `Content-Encoding` get HTTP 415. When disabled, `Content-Encoding` is ignored and request bodies are parsed as received.
            """,
        DefaultValue = "false")]
    bool RequestDecompressionEnabled { get; set; }

    [ConfigItem(
        Description = """
            Whether to compress HTTP JSON-RPC responses to clients on loopback, RFC1918, and `AdditionalTrustedNetworks` addresses that accept a compressed response.
            Enable when a reverse proxy or sidecar on such an address forwards requests from remote clients. Responses on authenticated URLs, such as the Engine API, are never compressed.
            """,
        DefaultValue = "false")]
    bool CompressTrustedResponses { get; set; }

    [ConfigItem(
        Description = """
            Whether to process JSON-RPC requests to URLs without authentication on the thread that completed the socket read, rather than dispatching them to the thread pool.
            In a benchmark with one in-flight request, cheap nonblocking calls ran faster by skipping extra scheduling hops. Cancellable HTTP calls yield once before module rental so a disconnect that has already signalled cancellation is observed before the request enters the module pool. A long synchronous call holds that thread until it returns, which can delay other requests under load. Responses, including WebSocket messages, are sent on the thread that writes them. WebSocket calls do not use the cancellation yield, so backlogged continuations can still run inline.
            """,
        DefaultValue = "false")]
    bool PreferInlineScheduling { get; set; }
}
