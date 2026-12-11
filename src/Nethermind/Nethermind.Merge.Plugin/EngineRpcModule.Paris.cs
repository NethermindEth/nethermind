// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Consensus.Producers;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Memory;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.Rlp.Eip7928;
using ValidationResult = Nethermind.Merge.Plugin.Data.ValidationResult;

namespace Nethermind.Merge.Plugin;

public partial class EngineRpcModule : IEngineRpcModule
{
    private readonly IAsyncHandler<byte[], ExecutionPayload?> _getPayloadHandlerV1 = getPayloadHandlerV1;
    private readonly IAsyncHandler<ExecutionPayload, PayloadStatusV1> _newPayloadV1Handler = newPayloadV1Handler;
    private readonly IForkchoiceUpdatedHandler _forkchoiceUpdatedV1Handler = forkchoiceUpdatedV1Handler;
    private readonly IHandler<TransitionConfigurationV1, TransitionConfigurationV1> _transitionConfigurationHandler = transitionConfigurationHandler;
    private readonly IEngineRequestsTracker _engineRequestsTracker = engineRequestsTracker;
    private readonly PayloadTransactionCountGuard? _transactionCountGuard = transactionCountGuard;
    private readonly SemaphoreSlim _locker = new(1, 1);
    /// <summary>How long an engine API call waits for the lock another call holds.</summary>
    internal static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(8);
    private readonly GCKeeper _gcKeeper = gcKeeper;
    private readonly IBlockProcessingQueue _processingQueue = processingQueue;
    /// <summary>How long the no-GC region is kept for a commit after the answer has gone out.</summary>
    /// <remarks>
    /// Shorter than the budget the request waits on for the same commit, and for a different reason: nothing is
    /// blocked on this, and the one requirement is that a region can never be left standing. A commit slower than
    /// this loses protection for its tail, which is the end to fail on - the alternative keeps collections off for
    /// the whole request budget behind a commit that is stuck.
    /// </remarks>
    private static readonly TimeSpan NoGCRegionCommitBound = TimeSpan.FromSeconds(1);

    public ResultWrapper<TransitionConfigurationV1> engine_exchangeTransitionConfigurationV1(
        TransitionConfigurationV1 beaconTransitionConfiguration) => _transitionConfigurationHandler.Handle(beaconTransitionConfiguration);

    public Task<ResultWrapper<ForkchoiceUpdatedV1Result>> engine_forkchoiceUpdatedV1(ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes = null)
        => ForkchoiceUpdated(forkchoiceState, payloadAttributes, EngineApiVersions.Fcu.V1);

    public Task<ResultWrapper<ExecutionPayload?>> engine_getPayloadV1(byte[] payloadId) =>
        _getPayloadHandlerV1.HandleAsync(payloadId);

    public Task<ResultWrapper<PayloadStatusV1>> engine_newPayloadV1(ExecutionPayload executionPayload)
        => NewPayload(executionPayload, EngineApiVersions.NewPayload.V1);

    protected Task<ResultWrapper<ForkchoiceUpdatedV1Result>> ForkchoiceUpdated(
        ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes, int version) =>
        ExecuteForkchoiceUpdated(version, () => _forkchoiceUpdatedV1Handler.Handle(forkchoiceState, payloadAttributes, version));

    protected Task<ResultWrapper<ForkchoiceUpdatedV1Result>> ForkchoiceUpdatedWithoutPayloadBuild(
        ForkchoiceStateV1 forkchoiceState, int version, IForkchoiceUpdatedBuildHandler handler) =>
        ExecuteForkchoiceUpdated(version, () => handler.HandleWithoutPayloadBuild(forkchoiceState, version));

    private async Task<ResultWrapper<ForkchoiceUpdatedV1Result>> ExecuteForkchoiceUpdated(
        int version, Func<Task<ResultWrapper<ForkchoiceUpdatedV1Result>>> handle)
    {
        _engineRequestsTracker.OnForkchoiceUpdatedCalled();
        if (await _locker.WaitAsync(LockTimeout))
        {
            long startTime = Stopwatch.GetTimestamp();
            try
            {
                return await handle();
            }
            finally
            {
                Metrics.ForkchoiceUpdatedExecutionTime = (long)Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
                _locker.Release();
            }
        }
        else
        {
            if (_logger.IsWarn) _logger.Warn($"engine_forkchoiceUpdated{version} timed out");
            return ResultWrapper<ForkchoiceUpdatedV1Result>.Fail("Timed out", ErrorCodes.Timeout);
        }
    }


    private async Task EndNoGCRegionAfterCommitAsync(IDisposable region, Hash256 blockHash)
    {
        try
        {
            await _processingQueue.WaitForExecutedCopyAsync(blockHash, NoGCRegionCommitBound);
        }
        finally
        {
            region.Dispose();
        }
    }

    protected async Task<ResultWrapper<PayloadStatusV1>> NewPayload(IExecutionPayloadParams executionPayloadParams, int version)
    {
        _engineRequestsTracker.OnNewPayloadCalled();
        ExecutionPayload executionPayload = executionPayloadParams.ExecutionPayload;
        executionPayload.ExecutionRequests = executionPayloadParams.ExecutionRequests;
        executionPayload.InclusionListTransactions = executionPayloadParams.InclusionListTransactions;

        if (!executionPayload.ValidateForkOnNewPayload(_specProvider, version))
        {
            // A payload that does not match the method's structure is invalid params before it is an unsupported fork.
            if (executionPayload.HasUnboundField)
            {
                string unboundError = executionPayload.UnboundFieldError;
                if (_logger.IsWarn) _logger.Warn(unboundError);
                return ResultWrapper<PayloadStatusV1>.Fail(unboundError, ErrorCodes.InvalidParams);
            }

            if (_logger.IsWarn) _logger.Warn($"The payload is not supported by the current fork");
            return ResultWrapper<PayloadStatusV1>.Fail(MergeErrorMessages.UnsupportedFork, version < EngineApiVersions.NewPayload.V2 ? ErrorCodes.InvalidParams : MergeErrorCodes.UnsupportedFork);
        }

        IReleaseSpec releaseSpec = _specProvider.GetSpec(executionPayload.BlockNumber, executionPayload.Timestamp);
        // The converter reads "0x" as the EIP-7668 bloom; before the fork it is the zero bloom, as it always was.
        if (executionPayload.LogsBloom is { IsZeroLength: true } && !releaseSpec.IsEip7668Enabled) executionPayload.LogsBloom = new Bloom();

        ResultWrapper<PayloadStatusV1>? ValidateParams(ExecutionPayloadPreparation? preparation = null, Action? startRecovery = null)
        {
            ValidationResult validationResult = preparation is null
                ? executionPayloadParams.ValidateParams(releaseSpec, version, _transactionCountGuard, out string? error, out Hash256? latestValidHash)
                : preparation.ValidateParams(executionPayloadParams, releaseSpec, version, _transactionCountGuard, startRecovery!, out error, out latestValidHash);
            if (validationResult == ValidationResult.Success) return null;
            if (_logger.IsWarn) _logger.Warn(error!);
            return validationResult == ValidationResult.Fail
                ? ResultWrapper<PayloadStatusV1>.Fail(error!, ErrorCodes.InvalidParams)
                : ResultWrapper<PayloadStatusV1>.Success(PayloadStatusV1.Invalid(latestValidHash, error));
        }

        // Keep recovery serialized with the handler that owns it. A contended call still validates before waiting.
        NewPayloadHandler? handler = _newPayloadV1Handler as NewPayloadHandler;
        PayloadTransactions? committed = null;
        if (handler is not null && executionPayload is ExecutionPayloadV4 amsterdam)
        {
            committed = handler.GetCommittedTransactions(executionPayload.BlockHash);
            amsterdam.PreparedAccessList = committed?.AccessList;
        }
        bool prepareTogether = handler is not null && executionPayload.BlockAccessList is { Length: >= BlockAccessListDecoder.MinParallelPayloadBytes }
            && Environment.ProcessorCount > 1 && _locker.Wait(0);
        if (!prepareTogether && ValidateParams() is { } invalid) return invalid;

        if (prepareTogether || await _locker.WaitAsync(LockTimeout))
        {
            long? startTime = null;
            try
            {
                using ExecutionPayloadPreparation? preparation = prepareTogether ? new(executionPayload, committed, deferRoot: true) : null;
                if (preparation is not null &&
                    ValidateParams(preparation, () => handler!.StartSenderRecovery(executionPayload, preparation.SenderRecoveryToken)) is { } rejected)
                    return rejected;
                startTime = Stopwatch.GetTimestamp();
                IDisposable? region = _gcKeeper.TryStartNoGCRegion();
                try
                {
                    ResultWrapper<PayloadStatusV1> result = preparation is null
                        ? await _newPayloadV1Handler.HandleAsync(executionPayload)
                        : await handler!.HandleAsync(executionPayload, preparation);
                    // The answer is out before the block is committed; the region stays for the commit's allocations
                    // and ends when the block leaves the queue, on the thread that sees it leave.
                    _ = EndNoGCRegionAfterCommitAsync(region, executionPayload.BlockHash);
                    region = null;
                    return result;
                }
                finally
                {
                    region?.Dispose();
                }
            }
            catch (BlockchainException exception)
            {
                _logger.DebugError($"engine_newPayloadV{version} failed: {exception}");
                return ResultWrapper<PayloadStatusV1>.Fail(exception.Message, ErrorCodes.UnknownBlockError);
            }
            catch (Exception exception)
            {
                if (_logger.IsError) _logger.Error($"engine_newPayloadV{version} failed: {exception}");
                return ResultWrapper<PayloadStatusV1>.Fail(exception.Message);
            }
            finally
            {
                if (startTime is long started) Metrics.NewPayloadExecutionTime = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                _locker.Release();
            }
        }
        else
        {
            if (_logger.IsWarn) _logger.Warn($"engine_newPayloadV{version} timed out");
            return ResultWrapper<PayloadStatusV1>.Fail("Timed out", ErrorCodes.Timeout);
        }
    }
}
