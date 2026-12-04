// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nethermind.Core.Authentication;
using Nethermind.Core.Extensions;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Sockets;

namespace Nethermind.JsonRpc.WebSockets;

public class JsonRpcWebSocketsModule(IJsonRpcProcessor jsonRpcProcessor,
    IJsonRpcService jsonRpcService,
    IJsonRpcLocalStats jsonRpcLocalStats,
    ILogManager logManager,
    IJsonSerializer jsonSerializer,
    IJsonRpcUrlCollection jsonRpcUrlCollection,
    IRpcAuthentication rpcAuthentication,
    long? maxBatchResponseBodySize,
    int processingConcurrency,
    long? maxRequestBodySize = null,
    long maxUnsentResponseSize = 0,
    int sendTimeout = 0,
    ClientAddressResolver? clientResolver = null) : IWebSocketsModule
{
    private readonly ConcurrentDictionary<string, ISocketsClient> _clients = new();

    private readonly IJsonRpcProcessor _jsonRpcProcessor = jsonRpcProcessor;
    private readonly IJsonRpcService _jsonRpcService = jsonRpcService;
    private readonly IJsonRpcLocalStats _jsonRpcLocalStats = jsonRpcLocalStats;
    private readonly ILogManager _logManager = logManager;
    private readonly IJsonSerializer _jsonSerializer = jsonSerializer;
    private readonly IJsonRpcUrlCollection _jsonRpcUrlCollection = jsonRpcUrlCollection;
    private readonly IRpcAuthentication _rpcAuthentication = rpcAuthentication;
    private readonly long? _maxBatchResponseBodySize = maxBatchResponseBodySize;
    private readonly long? _maxRequestBodySize = maxRequestBodySize;
    private readonly int _processingConcurrency = processingConcurrency;

    public string Name { get; } = "json-rpc";

    public async ValueTask<ISocketsClient> CreateClient(WebSocket webSocket, string clientName, HttpContext context)
    {
        int port = context.Connection.LocalPort;

        if (!_jsonRpcUrlCollection.TryGetValue(port, out JsonRpcUrl jsonRpcUrl) || !jsonRpcUrl.RpcEndpoint.HasFlag(RpcEndpoint.Ws))
        {
            throw new InvalidOperationException($"WebSocket-enabled url not defined for port {port}");
        }

        if (jsonRpcUrl.IsAuthenticated && !await _rpcAuthentication.Authenticate(context.Request.Headers.Authorization))
        {
            throw new InvalidOperationException($"WebSocket connection on port {port} should be authenticated");
        }

        JsonRpcSocketsClient<WebSocketMessageStream>? socketsClient = new(
            clientName,
            new WebSocketMessageStream(webSocket, _logManager),
            RpcEndpoint.Ws,
            _jsonRpcProcessor,
            _jsonRpcLocalStats,
            _jsonSerializer,
            jsonRpcUrl,
            _maxBatchResponseBodySize,
            JsonRpcProcessingConcurrency.ForUrl(jsonRpcUrl, _processingConcurrency),
            jsonRpcUrl.MaxRequestBodySize ?? _maxRequestBodySize,
            context.Connection.RemoteIpAddress,
            context.Request.Headers["X-Forwarded-For"],
            maxUnsentResponseSize,
            sendTimeout,
            clientResolver);

        _clients.TryAdd(socketsClient.Id, socketsClient);

        return socketsClient;
    }

    public void RemoveClient(string id)
    {
        if (_clients.TryRemove(id, out ISocketsClient? client))
        {
            client.TryDispose();
        }
    }

    public Task SendAsync(SocketsMessage message) => Task.CompletedTask;
}
