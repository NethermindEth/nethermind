// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.Merge.Plugin;

/// <summary>An engine module that executes a payload as <c>engine_newPayloadV6</c> does, without the inclusion check.</summary>
public interface IExecutionOnlyNewPayloadV6
{
    Task<ResultWrapper<PayloadStatusV1>> NewPayloadV6WithoutInclusionCheck(ExecutionPayloadParams<ExecutionPayloadV4> executionPayloadParams);
}

public static class ExecutionOnlyNewPayloadV6Extensions
{
    /// <summary>Runs <see cref="IExecutionOnlyNewPayloadV6.NewPayloadV6WithoutInclusionCheck"/> when the engine supports it,
    /// otherwise falls back to <c>engine_newPayloadV6</c>.</summary>
    public static async Task<ResultWrapper<PayloadStatusV1>> NewPayloadV6WithoutInclusionCheck(
        this IEngineRpcModule engine,
        ExecutionPayloadParams<ExecutionPayloadV4> executionPayloadParams)
    {
        if (engine is IExecutionOnlyNewPayloadV6 executionOnly)
            return await executionOnly.NewPayloadV6WithoutInclusionCheck(executionPayloadParams);

        ResultWrapper<PayloadStatusV2> result = await engine.engine_newPayloadV6(
            executionPayloadParams.ExecutionPayload,
            executionPayloadParams.BlobVersionedHashes!,
            executionPayloadParams.ParentBeaconBlockRoot,
            executionPayloadParams.ExecutionRequests,
            executionPayloadParams.InclusionLists,
            executionPayloadParams.OmissionClaims);
        return ResultWrapper<PayloadStatusV1>.From(result);
    }
}
