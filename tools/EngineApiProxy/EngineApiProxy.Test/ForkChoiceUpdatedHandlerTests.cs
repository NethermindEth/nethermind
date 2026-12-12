// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Nodes;
using Nethermind.Core.Crypto;
using Nethermind.EngineApiProxy.Config;
using Nethermind.EngineApiProxy.Handlers;
using Nethermind.EngineApiProxy.Models;
using Nethermind.EngineApiProxy.Services;
using Nethermind.EngineApiProxy.Utilities;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.EngineApiProxy.Test;

public class ForkChoiceUpdatedHandlerTests
{
    private const string ParentBeaconBlockRoot = "0x2222222222222222222222222222222222222222222222222222222222222222";

    [Test]
    public async Task HandleRequest_WithPayloadAttributes_TracksParentBeaconBlockRootOnlyWhenExecutionClientAccepts([Values] bool accepted)
    {
        ProxyConfig config = new();
        using HttpClient httpClient = new() { BaseAddress = new Uri("http://127.0.0.1:1") };
        PayloadTracker payloadTracker = new(LimboLogs.Instance);
        MessageQueue messageQueue = new(LimboLogs.Instance);
        RequestOrchestrator orchestrator = new(httpClient, new BlockDataFetcher(httpClient, LimboLogs.Instance),
            new PayloadAttributesGenerator(config, LimboLogs.Instance), messageQueue, payloadTracker, config, LimboLogs.Instance);
        using ForkChoiceUpdatedHandler handler = new(config, new FixedResponseForwarder(httpClient, config, accepted), messageQueue,
            payloadTracker, orchestrator, LimboLogs.Instance);
        Hash256 headBlockHash = Keccak.Compute("head");

        JsonRpcResponse response = await handler.HandleRequest(CreateForkchoiceUpdated(headBlockHash));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Error is null, Is.EqualTo(accepted), "the execution client's answer is passed through");
            Assert.That(payloadTracker.TryGetParentBeaconBlockRoot(headBlockHash, out string? tracked), Is.EqualTo(accepted),
                "a request the execution client rejects leaves nothing behind");
            Assert.That(tracked, Is.EqualTo(accepted ? ParentBeaconBlockRoot : null));
        }
    }

    private static JsonRpcRequest CreateForkchoiceUpdated(Hash256 headBlockHash) =>
        new("engine_forkchoiceUpdatedV3",
        [
            new JsonObject
            {
                ["headBlockHash"] = headBlockHash.ToString(),
                ["safeBlockHash"] = headBlockHash.ToString(),
                ["finalizedBlockHash"] = headBlockHash.ToString()
            },
            new JsonObject
            {
                ["timestamp"] = "0x1",
                ["prevRandao"] = Keccak.Zero.ToString(),
                ["suggestedFeeRecipient"] = "0x0000000000000000000000000000000000000000",
                ["withdrawals"] = new JsonArray(),
                ["parentBeaconBlockRoot"] = ParentBeaconBlockRoot
            }
        ], 1);

    private sealed class FixedResponseForwarder(HttpClient httpClient, ProxyConfig config, bool accepted)
        : RequestForwarder(httpClient, config, LimboLogs.Instance)
    {
        public override Task<JsonRpcResponse> ForwardRequestToExecutionClient(JsonRpcRequest request, bool logResponse = true) =>
            Task.FromResult(accepted
                ? new JsonRpcResponse(request.Id, new JsonObject
                {
                    ["payloadStatus"] = new JsonObject { ["status"] = "VALID" },
                    ["payloadId"] = "0x0000000000000001"
                })
                : JsonRpcResponse.CreateErrorResponse(request.Id, -32000, "Unauthorized"));
    }
}
