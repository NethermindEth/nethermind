// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Test;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

public partial class EngineModuleTests
{
    /// <summary>Bogota takes the flat inclusion list of bogota.md and <see cref="Eip8369Prototype"/> the separate lists and
    /// omission claims of execution-apis#911, so each rejects the other's shape.</summary>
    [Test]
    public async Task NewPayloadV6_takes_the_inclusion_list_shape_of_the_payload_fork([Values] bool eip8369, [Values] bool separateLists)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(eip8369 ? Eip8369Prototype.Instance : Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = eip8369
            ? await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash)
            : await BuildEmptyBogotaPayload(rpc, chain.BlockTree.HeadHash);

        object[] parameters = separateLists
            ? [payload, Array.Empty<string>(), Keccak.Zero, Array.Empty<string>(), AtPositions(), Array.Empty<OmissionClaim>()]
            : [payload, Array.Empty<string>(), Keccak.Zero, Array.Empty<string>(), new[] { "0x01" }];
        string response = await RpcTest.TestSerializedRequest(rpc, nameof(IEngineRpcModule.engine_newPayloadV6), parameters);

        Assert.That(response, eip8369 == separateLists
            ? Does.Contain("\"status\":\"VALID\"")
            : Does.Contain($"\"code\":{ErrorCodes.InvalidParams}"));
    }

    private async Task<ExecutionPayloadV4> BuildEmptyBogotaPayload(IEngineRpcModule rpc, Hash256 parent)
    {
        ResultWrapper<ForkchoiceUpdatedV2Result> build = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(parent, Keccak.Zero, parent), BuildBogotaPayloadAttributes(inclusionList: []));
        string payloadId = build.Data.PayloadId ?? throw new AssertionException($"No payload build started: {build.Result.Error}");
        GetPayloadV6Result built = (await rpc.engine_getPayloadV6(Bytes.FromHexString(payloadId))).Data
            ?? throw new AssertionException("The started build has no payload");
        return built.ExecutionPayload;
    }
}
