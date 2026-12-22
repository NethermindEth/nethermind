// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;

namespace Nethermind.Arkiv.Execution;

/// <summary>Refuses payload attributes that carry withdrawals, which an Arkiv chain does not have, as invalid (<c>-38003</c>), as arkiv-reth does.</summary>
/// <remarks>
/// The forkchoice state is applied first, without the attributes, and an error or a status other than <c>VALID</c> is the
/// answer instead, as in reth. The stock timestamp check needs attributes, so a stale timestamp gets this refusal, with
/// the same code.
/// </remarks>
public sealed class ArkivForkchoiceUpdatedHandler(IForkchoiceUpdatedHandler inner, ISpecProvider specProvider) : IForkchoiceUpdatedHandler
{
    public Task<ResultWrapper<ForkchoiceUpdatedV1Result>> Handle(ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes, int fcuVersion) =>
        payloadAttributes?.Withdrawals is { Length: > 0 } withdrawals
        && payloadAttributes.Validate(specProvider, fcuVersion, out _) == PayloadAttributesValidationResult.Success
            ? ApplyAndRefuse(forkchoiceState, withdrawals, fcuVersion)
            : inner.Handle(forkchoiceState, payloadAttributes, fcuVersion);

    private async Task<ResultWrapper<ForkchoiceUpdatedV1Result>> ApplyAndRefuse(ForkchoiceStateV1 forkchoiceState, Withdrawal[] withdrawals, int fcuVersion)
    {
        ResultWrapper<ForkchoiceUpdatedV1Result> applied = await inner.Handle(forkchoiceState, null, fcuVersion);
        return applied.Result.ResultType == ResultType.Failure || applied.Data.PayloadStatus.Status != PayloadStatus.Valid
            ? applied
            : ResultWrapper<ForkchoiceUpdatedV1Result>.Fail(
                $"Arkiv does not support consensus-layer withdrawals; the payload attributes carry {withdrawals.Length}",
                MergeErrorCodes.InvalidPayloadAttributes);
    }
}
