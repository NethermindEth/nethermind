// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;

namespace Nethermind.Merge.Plugin;

public partial class EngineRpcModule : IEngineRpcModule, IExecutionOnlyNewPayloadV6
{
    private readonly IInclusionChecks _inclusionChecks = inclusionChecks;

    private int _unsupportedForkchoiceUpdatedHandlerLogged;

    internal InclusionInputRetention RetainedInclusionInputs { get; } = new(blockFinder);

    private readonly IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result> _newPayloadWithWitnessHandlerV6 = newPayloadWithWitnessHandlerV6;

    private readonly IAsyncHandler<byte[], GetPayloadV7Result?> _getPayloadHandlerV7 = getPayloadHandlerV7;

    public Task<ResultWrapper<GetPayloadV7Result?>> engine_getPayloadV7(byte[] payloadId)
        => _getPayloadHandlerV7.HandleAsync(payloadId);

    public Task<ResultWrapper<InclusionListBytes>> engine_getInclusionListV1(Hash256? parentBlockHash = null)
        => getInclusionListTransactionsHandler.Handle(parentBlockHash);

    public Task<ResultWrapper<PayloadStatusV2>> engine_newPayloadV6(ExecutionPayloadV4 executionPayload, Hash256?[] blobVersionedHashes, Hash256? parentBeaconBlockRoot,
        byte[][]? executionRequests, byte[][][]? inclusionLists, OmissionClaim[]? omissionClaims)
        => NewPayloadWithInclusionCheck(
            new InclusionListExecutionPayloadParams(executionPayload, blobVersionedHashes, parentBeaconBlockRoot, executionRequests, inclusionLists, omissionClaims),
            EngineApiVersions.NewPayload.V6);

    public Task<ResultWrapper<NewPayloadWithWitnessV1Result>> engine_newPayloadWithWitnessV6(
        ExecutionPayloadV4 executionPayload,
        Hash256?[] blobVersionedHashes,
        Hash256? parentBeaconBlockRoot,
        byte[][]? executionRequests,
        byte[][][]? inclusionLists,
        OmissionClaim[]? omissionClaims)
        => _newPayloadWithWitnessHandlerV6.HandleAsync(
            new InclusionListExecutionPayloadParams(executionPayload, blobVersionedHashes, parentBeaconBlockRoot, executionRequests, inclusionLists, omissionClaims));

    /// <summary>Validates and executes a payload as <c>engine_newPayloadV6</c> does, without the inclusion check.</summary>
    public Task<ResultWrapper<PayloadStatusV1>> NewPayloadV6WithoutInclusionCheck(ExecutionPayloadParams<ExecutionPayloadV4> executionPayloadParams)
        => NewPayload(executionPayloadParams, EngineApiVersions.NewPayload.V6);

    /// <summary>Runs <see cref="NewPayload"/> and, once execution is <c>VALID</c>, completes the inclusion check for
    /// this call's inputs before answering (bogota.md § Inclusion checking).</summary>
    /// <remarks>A check that cannot be decided, its state or execution gas counters being unavailable, answers
    /// <c>SYNCING</c>, since <c>VALID</c> must carry a completed verdict.</remarks>
    protected async Task<ResultWrapper<PayloadStatusV2>> NewPayloadWithInclusionCheck(ExecutionPayloadParams<ExecutionPayloadV4> executionPayloadParams, int version)
    {
        if (executionPayloadParams.ExecutionPayload.BlockHash is not { } blockHash)
            return await NewPayloadWithInclusionCheck(0, executionPayloadParams, version);

        long submission = RetainedInclusionInputs.BeginSubmission(blockHash);
        try
        {
            return await NewPayloadWithInclusionCheck(submission, executionPayloadParams, version);
        }
        finally
        {
            RetainedInclusionInputs.EndSubmission(blockHash);
        }
    }

    private async Task<ResultWrapper<PayloadStatusV2>> NewPayloadWithInclusionCheck(long submission, ExecutionPayloadParams<ExecutionPayloadV4> executionPayloadParams, int version)
    {
        ResultWrapper<PayloadStatusV1> result = await NewPayload(executionPayloadParams, version);

        if (result.Result.ResultType != ResultType.Success)
            return ResultWrapper<PayloadStatusV2>.Fail(result.Result.Error!, result.ErrorCode, result.IsTemporary);

        PayloadStatusV1 status = result.Data;
        PayloadStatusV2 statusV2 = new()
        {
            Status = status.Status,
            LatestValidHash = status.LatestValidHash,
            ValidationError = status.ValidationError
        };

        // newPayload validated both before it could answer VALID.
        if (status.Status == PayloadStatus.Valid
            && executionPayloadParams is { InclusionLists: { } inclusionLists, OmissionClaims: { } claims })
        {
            statusV2.InclusionListSatisfied = await _inclusionChecks.CheckAsync(executionPayloadParams.ExecutionPayload, inclusionLists, claims, CancellationToken.None);
            if (statusV2.InclusionListSatisfied is null)
            {
                statusV2.Status = PayloadStatus.Syncing;
                statusV2.LatestValidHash = null;
            }
        }

        ExecutionPayload executionPayload = executionPayloadParams.ExecutionPayload;
        bool undecided = statusV2.Status is PayloadStatus.Accepted or PayloadStatus.Syncing;
        if (undecided || statusV2.Status == PayloadStatus.Valid)
            RetainedInclusionInputs.Submitted(executionPayload);

        if (undecided && executionPayloadParams is { InclusionLists: { } retainedLists, OmissionClaims: { } retainedClaims })
            RetainedInclusionInputs.Retain(submission, executionPayload, retainedLists, retainedClaims);
        else if (statusV2.InclusionListSatisfied is { } verdict)
            RetainedInclusionInputs.Decide(submission, executionPayload, verdict);
        else
            RetainedInclusionInputs.Release(submission, executionPayload.BlockHash);

        return ResultWrapper<PayloadStatusV2>.Success(statusV2);
    }

    /// <summary>The inclusion verdict for a <c>VALID</c> forkchoice head, from the verdict its
    /// <c>engine_newPayloadV6</c> returned or by checking the inclusion lists and omission claims retained when it
    /// answered <c>ACCEPTED</c> or <c>SYNCING</c> (bogota.md engine_forkchoiceUpdatedV5 point 2).</summary>
    /// <returns>A <c>null</c> verdict when the head was not seen by <c>engine_newPayloadV6</c>, and
    /// <c>Undecidable</c> when the check of its retained inputs cannot be decided yet.</returns>
    private async Task<(bool? Verdict, bool Undecidable)> HeadInclusionVerdict(Hash256 headBlockHash)
    {
        (bool? cached, InclusionInputRetention.Inputs? retained) = RetainedInclusionInputs.Lookup(headBlockHash);
        if (cached.HasValue || retained is null) return (cached, false);

        bool? verdict = await _inclusionChecks.CheckAsync(retained.ExecutionPayload, retained.InclusionLists, retained.OmissionClaims, CancellationToken.None);
        if (verdict is { } satisfied) RetainedInclusionInputs.Decide(retained, satisfied);

        return (verdict, verdict is null);
    }

    /// <remarks>A head whose retained inputs cannot be checked yet answers <c>SYNCING</c> and keeps them for the
    /// next call, since <c>VALID</c> must carry a completed verdict. A build, requested by payload attributes or
    /// simulated, starts only after the head verdict is known, since <c>SYNCING</c> must not begin a payload build.</remarks>
    private async Task<ResultWrapper<ForkchoiceUpdatedV1Result>> ForkchoiceUpdatedWithHeadInclusionVerdict(
        ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes, IForkchoiceUpdatedBuildHandler buildHandler)
    {
        ResultWrapper<ForkchoiceUpdatedV1Result> result =
            await ForkchoiceUpdatedV3WithoutPayloadBuild(forkchoiceState, EngineApiVersions.Fcu.V5, buildHandler);
        if (result.Result.ResultType != ResultType.Success) return result;
        if (result.Data.PayloadStatus.Status == PayloadStatus.Valid) RetainedInclusionInputs.ReleaseFinalized(forkchoiceState.FinalizedBlockHash);

        PayloadStatusV1 status = result.Data.PayloadStatus;
        (bool? verdict, bool undecidable) = status.Status == PayloadStatus.Valid ? await HeadInclusionVerdict(forkchoiceState.HeadBlockHash) : default;
        if (undecidable)
            return ResultWrapper<ForkchoiceUpdatedV1Result>.Success(new ForkchoiceUpdatedV1Result { PayloadStatus = new PayloadStatusV2 { Status = PayloadStatus.Syncing } });

        if (status.Status == PayloadStatus.Valid
            && (payloadAttributes is not null || buildHandler.SimulatesBlockProduction))
        {
            result = await StartBuildUnlessSuperseded(forkchoiceState, payloadAttributes, result, buildHandler);
            if (result.Result.ResultType != ResultType.Success) return result;

            status = result.Data.PayloadStatus;
            if (status.Status != PayloadStatus.Valid) verdict = null;
        }

        return ResultWrapper<ForkchoiceUpdatedV1Result>.Success(new ForkchoiceUpdatedV1Result
        {
            PayloadId = result.Data.PayloadId,
            PayloadStatus = new PayloadStatusV2
            {
                Status = status.Status,
                LatestValidHash = status.LatestValidHash,
                ValidationError = status.ValidationError,
                InclusionListSatisfied = verdict
            }
        });
    }

    internal static IForkchoiceUpdatedBuildHandler? GetForkchoiceUpdatedBuildHandler(IForkchoiceUpdatedHandler forkchoiceUpdatedHandler) =>
        forkchoiceUpdatedHandler switch
        {
            ReprocessingForkchoiceUpdatedHandler reprocessing =>
                reprocessing.SupportsDeferredPayloadBuild ? reprocessing : null,
            IForkchoiceUpdatedBuildHandler handler => handler,
            _ => null
        };

    private void LogUnsupportedForkchoiceUpdatedHandlerOnce()
    {
        if (Interlocked.Exchange(ref _unsupportedForkchoiceUpdatedHandlerLogged, 1) != 0 || !_logger.IsError) return;

        IForkchoiceUpdatedHandler handler = _forkchoiceUpdatedV1Handler is ReprocessingForkchoiceUpdatedHandler reprocessing
            ? reprocessing.Inner
            : _forkchoiceUpdatedV1Handler;
        _logger.Error($"engine_forkchoiceUpdatedV{EngineApiVersions.Fcu.V5} is rejected with {MergeErrorCodes.UnsupportedFork}: {handler.GetType().Name} does not implement {nameof(IForkchoiceUpdatedBuildHandler)}");
    }

    /// <summary>Starts the build for a forkchoice already applied by this call, under the engine lock.</summary>
    /// <returns><paramref name="applied"/>, with no build, when a later forkchoice update replaced that state while
    /// the head check ran, so the earlier update is not applied over the later one.</returns>
    private async Task<ResultWrapper<ForkchoiceUpdatedV1Result>> StartBuildUnlessSuperseded(
        ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes,
        ResultWrapper<ForkchoiceUpdatedV1Result> applied, IForkchoiceUpdatedBuildHandler buildHandler)
    {
        if (!await _locker.WaitAsync(LockTimeout))
        {
            if (_logger.IsWarn) _logger.Warn($"engine_forkchoiceUpdated{EngineApiVersions.Fcu.V5} timed out");
            return ResultWrapper<ForkchoiceUpdatedV1Result>.Fail("Timed out", ErrorCodes.Timeout);
        }

        try
        {
            bool superseded = _blockFinder.HeadHash != forkchoiceState.HeadBlockHash
                || IsReplaced(forkchoiceState.SafeBlockHash, _blockFinder.SafeHash)
                || IsReplaced(forkchoiceState.FinalizedBlockHash, _blockFinder.FinalizedHash);

            if (superseded) return applied;

            return buildHandler.StartPayloadBuild(forkchoiceState, payloadAttributes, EngineApiVersions.Fcu.V5);
        }
        finally
        {
            _locker.Release();
        }

        static bool IsReplaced(Hash256 requested, Hash256? current) => requested != Keccak.Zero && requested != current;
    }

    public Task<ResultWrapper<ForkchoiceUpdatedV1Result>> engine_forkchoiceUpdatedV5(
        ForkchoiceStateV1 forkchoiceState,
        PayloadAttributes? payloadAttributes = null,
        BitArray? custodyColumns = null)
    {
        if (GetForkchoiceUpdatedBuildHandler(_forkchoiceUpdatedV1Handler) is not { } buildHandler)
        {
            LogUnsupportedForkchoiceUpdatedHandlerOnce();
            return Task.FromResult(ResultWrapper<ForkchoiceUpdatedV1Result>.Fail(MergeErrorMessages.UnsupportedFork, MergeErrorCodes.UnsupportedFork));
        }

        if (ValidateAndApplyCustodyColumns(custodyColumns) is { } error)
            return Task.FromResult(ResultWrapper<ForkchoiceUpdatedV1Result>.Fail(error, ErrorCodes.InvalidParams));

        // bogota.md engine_forkchoiceUpdatedV5 point 1.1 precedes the fork check. Absent lists are left to the
        // attributes' own version checks.
        if (payloadAttributes?.InclusionLists is { } inclusionLists)
        {
            if (InclusionLists.Validate(inclusionLists) is { } attributesError)
                return Task.FromResult(ResultWrapper<ForkchoiceUpdatedV1Result>.Fail(attributesError, MergeErrorCodes.InvalidPayloadAttributes));

            // Out of fork the attributes are rejected with -38005, so the lists are not retained at all. Set only
            // registers them: decoding and sender recovery are deferred to the build, so an update that never builds
            // pays nothing.
            if (_specProvider.GetSpec(ForkActivation.TimestampOnly(payloadAttributes.Timestamp)) is { IsEip7805Enabled: true } spec)
                inclusionListTxSource.Set(inclusionLists, spec);
        }

        return ForkchoiceUpdatedWithHeadInclusionVerdict(forkchoiceState, payloadAttributes, buildHandler);
    }
}
