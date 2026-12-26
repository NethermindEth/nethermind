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

/// <summary>
/// <c>engine_forkchoiceUpdated</c> on a chain without consensus-layer withdrawals: payload attributes that carry any,
/// and that the stock shape and version rules accept, are refused as invalid (<c>-38003</c>), as arkiv-reth refuses them,
/// once the stock handler has answered the call's forkchoice state, sent without them, <c>VALID</c>; the payload they
/// ask for is not started. Any other call goes to the stock handler as it is.
/// </summary>
/// <remarks>
/// <para>
/// The refusal answers as reth answers attributes it refuses: the stock answer is awaited, and an error or a status other
/// than <c>VALID</c> (<c>SYNCING</c>, <c>INVALID</c>) is the answer instead. A <c>VALID</c> answer need not have moved the
/// head or the safe and finalized blocks: the stock handler skips a head that is a canonical ancestor of the finalized block.
/// The stock timestamp check needs attributes, so it does not run here: attributes with withdrawals and a stale timestamp
/// get this refusal, with the same code.
/// </para>
/// <para>
/// The stock handler can build a simulated payload for an update without attributes when <c>Merge.SimulateBlockProduction</c>
/// is set, once it takes the update as far as payload building, the update sent from here included: an Arkiv node
/// refuses that setting as it is composed
/// (<see cref="ArkivModule.RefuseUnsupportedConfiguration"/>).
/// </para>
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
