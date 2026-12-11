// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Test;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Test;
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

    /// <summary>forkchoiceUpdatedV5 takes only the payload attributes shape of the fork, and the build it starts is served
    /// by getPayloadV6 at Bogota and by getPayloadV7 at <see cref="Eip8369Prototype"/>, never the other way round.</summary>
    [Test]
    public async Task Fcu_and_getPayload_follow_the_inclusion_list_shape_of_the_payload_fork([Values] bool eip8369, [Values] bool separateLists)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(eip8369 ? Eip8369Prototype.Instance : Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 head = chain.BlockTree.HeadHash;
        PayloadAttributes attributes = separateLists
            ? BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [])
            : BuildBogotaPayloadAttributes(inclusionList: []);

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(head, Keccak.Zero, head), attributes);

        if (eip8369 != separateLists)
        {
            Assert.That(fcu.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidPayloadAttributes));
            return;
        }

        byte[] payloadId = Bytes.FromHexString(fcu.Data.PayloadId!);
        int v6 = (await rpc.engine_getPayloadV6(payloadId)).ErrorCode;
        int v7 = (await rpc.engine_getPayloadV7(payloadId)).ErrorCode;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(v6, Is.EqualTo(eip8369 ? MergeErrorCodes.UnsupportedFork : ErrorCodes.None));
            Assert.That(v7, Is.EqualTo(eip8369 ? ErrorCodes.None : MergeErrorCodes.UnsupportedFork));
        }
    }

    /// <summary>bogota.md engine_forkchoiceUpdatedV5 point 2 across the activation: the last flat head keeps the verdict
    /// of its newPayloadV6 while the build on it takes the separate lists of the child's fork.</summary>
    [Test]
    public async Task ForkchoiceUpdatedV5_reports_the_flat_head_verdict_when_building_the_first_separate_lists_payload([Values] bool censored)
    {
        const ulong activation = 1_000;
        CustomSpecProvider specProvider = new((new ForkActivation(0), Bogota.Instance), (new ForkActivation(0, activation), Eip8369Prototype.Instance));
        using MergeTestBlockchain chain = await CreateBlockchain(mergeConfig: new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddSingleton<ISpecProvider>(specProvider));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 genesis = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> flatBuild = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(genesis, Keccak.Zero, genesis), BuildBogotaPayloadAttributes(inclusionList: [], timestamp: activation - 1));
        GetPayloadV6Result flat = (await rpc.engine_getPayloadV6(Bytes.FromHexString(flatBuild.Data.PayloadId!))).Data!;
        Hash256 flatHead = flat.ExecutionPayload.BlockHash;
        ResultWrapper<PayloadStatusV2> newPayload = await rpc.engine_newPayloadV6(flat.ExecutionPayload, [], Keccak.Zero, flat.ExecutionRequests,
            censored ? (byte[][])[Rlp.Encode(BuildInclusionListTransfer())] : (byte[][])[]);

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(flatHead, Keccak.Zero, genesis), BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], timestamp: activation, slotNumber: 2));

        Assert.That(fcu.Data?.PayloadId, Is.Not.Null, fcu.Result.Error);
        byte[] payloadId = Bytes.FromHexString(fcu.Data!.PayloadId!);
        int v6 = (await rpc.engine_getPayloadV6(payloadId)).ErrorCode;
        int v7 = (await rpc.engine_getPayloadV7(payloadId)).ErrorCode;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(newPayload.Data.InclusionListSatisfied, Is.EqualTo(!censored));
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcu.Data.PayloadStatus.InclusionListSatisfied, Is.EqualTo(!censored));
            Assert.That(v6, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
            Assert.That(v7, Is.EqualTo(ErrorCodes.None));
        }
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
