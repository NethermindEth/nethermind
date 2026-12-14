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

    [TestCase("VALID", "0x0000000000000001")]
    [TestCase("SYNCING", null)]
    [TestCase(null, null)]
    public async Task HandleRequest_TracksParentBeaconBlockRootOnlyWithPayloadId(string? status, string? payloadId)
    {
        ProxyConfig config = new();
        using HttpClient httpClient = new() { BaseAddress = new Uri("http://127.0.0.1:1") };
        PayloadTracker payloadTracker = new(LimboLogs.Instance);
        MessageQueue messageQueue = new(LimboLogs.Instance);
        RequestOrchestrator orchestrator = new(httpClient, new BlockDataFetcher(httpClient, LimboLogs.Instance),
            new PayloadAttributesGenerator(config, LimboLogs.Instance), messageQueue, payloadTracker, config, LimboLogs.Instance);
        using ForkChoiceUpdatedHandler handler = new(config, new FixedResponseForwarder(httpClient, config, status, payloadId), messageQueue,
            payloadTracker, orchestrator, LimboLogs.Instance);
        Hash256 headBlockHash = Keccak.Compute("head");

        JsonRpcResponse response = await handler.HandleRequest(CreateForkchoiceUpdated(headBlockHash));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Error is null, Is.EqualTo(status is not null));
            Assert.That(payloadTracker.TryGetPayloadId(headBlockHash, out string? trackedId), Is.EqualTo(payloadId is not null));
            Assert.That(trackedId, Is.EqualTo(payloadId));
            Assert.That(payloadTracker.TryGetParentBeaconBlockRoot(headBlockHash, out string? tracked), Is.EqualTo(payloadId is not null));
            Assert.That(tracked, Is.EqualTo(payloadId is null ? null : ParentBeaconBlockRoot));
        }
    }

    [TestCase("VALID", true)]
    [TestCase("ACCEPTED", true)]
    [TestCase("SYNCING", false)]
    [TestCase("INVALID", false)]
    [TestCase(null, false)]
    public async Task NewPayload_tracks_only_accepted_responses(string? status, bool accepted)
    {
        ProxyConfig config = new() { ValidationMode = ValidationMode.Merged };
        using HttpClient httpClient = new() { BaseAddress = new Uri("http://127.0.0.1:1") };
        PayloadTracker payloadTracker = new(LimboLogs.Instance);
        MessageQueue messageQueue = new(LimboLogs.Instance);
        RequestOrchestrator orchestrator = new(httpClient, new BlockDataFetcher(httpClient, LimboLogs.Instance),
            new PayloadAttributesGenerator(config, LimboLogs.Instance), messageQueue, payloadTracker, config, LimboLogs.Instance);
        NewPayloadHandler handler = new(config, new FixedResponseForwarder(httpClient, config, status, null),
            messageQueue, payloadTracker, orchestrator, LimboLogs.Instance);
        string previous = Keccak.Compute("previous").ToString();
        string candidate = Keccak.Compute("candidate").ToString();
        payloadTracker.RegisterNewPayload(previous, Keccak.Zero.ToString());

        await handler.HandleRequest(new JsonRpcRequest("engine_newPayloadV3",
            [new JsonObject { ["blockHash"] = candidate, ["parentHash"] = previous }], 1));

        Assert.That(payloadTracker.LastTrackedBlockHash, Is.EqualTo(accepted ? candidate : previous));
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

    private sealed class FixedResponseForwarder(HttpClient httpClient, ProxyConfig config, string? status, string? payloadId)
        : RequestForwarder(httpClient, config, LimboLogs.Instance)
    {
        public override Task<JsonRpcResponse> ForwardRequestToExecutionClient(JsonRpcRequest request, bool logResponse = true) =>
            Task.FromResult(status is not null
                ? new JsonRpcResponse(request.Id, request.Method == "engine_newPayloadV3" ? new JsonObject { ["status"] = status } : new JsonObject
                {
                    ["payloadStatus"] = new JsonObject { ["status"] = status },
                    ["payloadId"] = payloadId
                })
                : JsonRpcResponse.CreateErrorResponse(request.Id, -32000, "Unauthorized"));
    }
}
