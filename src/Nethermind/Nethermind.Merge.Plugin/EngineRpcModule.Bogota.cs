// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Trie;

namespace Nethermind.Merge.Plugin;

public partial class EngineRpcModule : IEngineRpcModule, IExecutionOnlyNewPayloadV6
{
    /// <summary>An inclusion list retained for a payload that could not yet be validated.</summary>
    private readonly record struct RetainedInclusionList(ulong Number, byte[][] Transactions, bool Accepted);
    private readonly record struct InclusionListAnswer(ulong Number, bool Satisfied);

    private readonly Dictionary<Hash256, InclusionListAnswer> _inclusionListAnswers = [];
    private readonly Dictionary<Hash256, RetainedInclusionList> _retainedInclusionLists = [];
    // Keep even non-tip ACCEPTED lists until evaluation/finality to answer a later FCUv5 (bogota.md (2.1)).
    // Stalled finality can grow this map with chain length; only best-effort SYNCING lists can be evicted.
    private readonly InclusionListInsertionOrder _syncingInclusionListOrder = new();
    // Answers outlive their list, so finality is their normal bound and this one only catches stalled finality.
    private readonly InclusionListInsertionOrder _inclusionListAnswerOrder = new();
    private readonly IBlockTree _inclusionListBlockTree = blockTree;
    private const int MaxRetainedSyncingInclusionLists = 64;
    private const int MaxInclusionListAnswers = 256;
    private ulong _finalizedInclusionListNumber;
    private Hash256? _finalizedInclusionListHash;

    // A concurrent engine_newPayloadV6 must not have its newer list overwritten by an earlier evaluation.
    private readonly Lock _inclusionListLock = new();

    private readonly IInclusionListComplianceEvaluator _inclusionListComplianceEvaluator = inclusionListComplianceEvaluator;

    private readonly IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result> _newPayloadWithWitnessHandlerV6 = newPayloadWithWitnessHandlerV6;

    private readonly IInclusionChecks _inclusionChecks = inclusionChecks;

    private int _unsupportedForkchoiceUpdatedHandlerLogged;

    internal InclusionInputRetention RetainedInclusionInputs { get; } = new(blockTree);

    private readonly IAsyncHandler<byte[], GetPayloadV7Result?> _getPayloadHandlerV7 = getPayloadHandlerV7;

    public Task<ResultWrapper<GetPayloadV7Result?>> engine_getPayloadV7(byte[] payloadId)
        => _getPayloadHandlerV7.HandleAsync(payloadId);

    public Task<ResultWrapper<InclusionListBytes>> engine_getInclusionListV1(Hash256? parentBlockHash = null)
        => getInclusionListTransactionsHandler.Handle(parentBlockHash);

    public Task<ResultWrapper<PayloadStatusV2>> engine_newPayloadV6(ExecutionPayloadV4 executionPayload, Hash256?[] blobVersionedHashes, Hash256? parentBeaconBlockRoot,
        byte[][]? executionRequests, InclusionListsParameter? inclusionListTransactions, OmissionClaim[]? omissionClaims = null)
        => UsesSeparateInclusionLists(executionPayload)
            ? NewPayloadWithInclusionCheck(
                new InclusionListExecutionPayloadParams(executionPayload, blobVersionedHashes, parentBeaconBlockRoot, executionRequests, null, inclusionListTransactions?.Lists, omissionClaims),
                EngineApiVersions.NewPayload.V6)
            : NewPayloadWithInclusionList(
                new ExecutionPayloadParams<ExecutionPayloadV4>(executionPayload, blobVersionedHashes, parentBeaconBlockRoot, executionRequests, inclusionListTransactions?.Transactions, omissionClaims: omissionClaims),
                EngineApiVersions.NewPayload.V6);

    public Task<ResultWrapper<NewPayloadWithWitnessV1Result>> engine_newPayloadWithWitnessV6(
        ExecutionPayloadV4 executionPayload,
        Hash256?[] blobVersionedHashes,
        Hash256? parentBeaconBlockRoot,
        byte[][]? executionRequests,
        InclusionListsParameter? inclusionListTransactions,
        OmissionClaim[]? omissionClaims = null)
        => _newPayloadWithWitnessHandlerV6.HandleAsync(UsesSeparateInclusionLists(executionPayload)
            ? new InclusionListExecutionPayloadParams(executionPayload, blobVersionedHashes, parentBeaconBlockRoot, executionRequests, null, inclusionListTransactions?.Lists, omissionClaims)
            : new InclusionListExecutionPayloadParams(executionPayload, blobVersionedHashes, parentBeaconBlockRoot, executionRequests, inclusionListTransactions?.Transactions, omissionClaims: omissionClaims));

    /// <summary>Whether the payload's fork takes the EIP-8369 separate inclusion lists and omission claims rather than
    /// the flat inclusion list.</summary>
    private bool UsesSeparateInclusionLists(ExecutionPayload? executionPayload) =>
        executionPayload is not null && _specProvider.GetSpec(ForkActivation.TimestampOnly(executionPayload.Timestamp)).IsEip8369Enabled;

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

    /// <summary>Runs <see cref="NewPayload"/> and maps its result onto the Bogota <see cref="PayloadStatusV2"/> shape.</summary>
    protected async Task<ResultWrapper<PayloadStatusV2>> NewPayloadWithInclusionList(IExecutionPayloadParams executionPayloadParams, int version)
    {
        ResultWrapper<PayloadStatusV1> result = await NewPayload(executionPayloadParams, version);

        if (result.Result.ResultType != ResultType.Success)
            return ResultWrapper<PayloadStatusV2>.Fail(result.Result.Error!, result.ErrorCode, result.IsTemporary);

        PayloadStatusV1 status = result.Data;
        // INCLUSION_LIST_UNSATISFIED is pipeline-internal: on the wire the block is VALID and the
        // compliance answer moves into inclusionListSatisfied (execution-apis#609).
        bool unsatisfied = status.Status == PayloadStatus.InclusionListUnsatisfied;
        bool? inclusionListSatisfied = status.Status switch
        {
            PayloadStatus.InclusionListUnsatisfied => false,
            PayloadStatus.Valid => true,
            _ => null
        };

        if (inclusionListSatisfied is { } satisfied && status.LatestValidHash is { } validHash)
        {
            SetInclusionListAnswer(validHash,
                executionPayloadParams.ExecutionPayload.BlockNumber, satisfied);
        }
        else if (status.Status is PayloadStatus.Accepted or PayloadStatus.Syncing
            && executionPayloadParams is { InclusionListTransactions: { } retained, ExecutionPayload.BlockHash: { } blockHash })
        {
            SetRetainedInclusionList(blockHash,
                executionPayloadParams.ExecutionPayload.BlockNumber, retained,
                status.Status == PayloadStatus.Accepted);
        }

        return ResultWrapper<PayloadStatusV2>.Success(new PayloadStatusV2
        {
            Status = unsatisfied ? PayloadStatus.Valid : status.Status,
            LatestValidHash = status.LatestValidHash,
            ValidationError = status.ValidationError,
            InclusionListSatisfied = inclusionListSatisfied
        });
    }

    public Task<ResultWrapper<ForkchoiceUpdatedV2Result>> engine_forkchoiceUpdatedV5(
        ForkchoiceStateV1 forkchoiceState,
        PayloadAttributes? payloadAttributes = null,
        BitArray? custodyColumns = null)
    {
        if (UsesSeparateInclusionLists(forkchoiceState, payloadAttributes))
            return ForkchoiceUpdatedWithSeparateInclusionLists(forkchoiceState, payloadAttributes, custodyColumns);

        return ValidateAndApplyCustodyColumns(custodyColumns) is { } error
            ? Task.FromResult(ResultWrapper<ForkchoiceUpdatedV2Result>.Fail(error, ErrorCodes.InvalidParams))
            : ForkchoiceUpdatedWithInclusionList(forkchoiceState, payloadAttributes, EngineApiVersions.Fcu.V5);
    }

    /// <summary>Whether the fork of the build, or without one of the head, takes the EIP-8369 separate inclusion lists.</summary>
    private bool UsesSeparateInclusionLists(ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes)
    {
        ulong? timestamp = payloadAttributes?.Timestamp
            ?? (forkchoiceState.HeadBlockHash is { } head ? _blockFinder.FindHeader(head, BlockTreeLookupOptions.DoNotCreateLevelIfMissing)?.Timestamp : null);
        return timestamp is { } time && _specProvider.GetSpec(ForkActivation.TimestampOnly(time)).IsEip8369Enabled;
    }

    /// <summary>Registers any inclusion list for the build, then runs <see cref="ForkchoiceUpdatedV3"/> and maps
    /// its result onto the Bogota <see cref="ForkchoiceUpdatedV2Result"/> shape.</summary>
    protected async Task<ResultWrapper<ForkchoiceUpdatedV2Result>> ForkchoiceUpdatedWithInclusionList(
        ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes, int version)
    {
        // Out of fork the attributes are rejected below with -38005, so don't retain the list at all.
        if (payloadAttributes?.InclusionListTransactions is { } ilTxs
            && _specProvider.GetSpec(ForkActivation.TimestampOnly(payloadAttributes.Timestamp)) is { IsEip7805Enabled: true } spec)
        {
            // An oversized IL is a no-op, not a protocol error. Set only registers the list: decoding and
            // sender recovery are deferred to the build, so an update that never builds pays nothing.
            if (ExceedsAggregateInclusionListBound(ilTxs))
            {
                if (_logger.IsWarn) _logger.Warn($"engine_forkchoiceUpdatedV{version}: discarding oversized inclusion list ({ilTxs.Length} entries); building without it.");
            }
            else
            {
                inclusionListTxSource.Set(ilTxs, spec);
            }
        }

        ResultWrapper<ForkchoiceUpdatedV1Result> result = await ForkchoiceUpdatedV3(forkchoiceState, payloadAttributes, version);
        if (result.Result.ResultType != ResultType.Success)
            return ResultWrapper<ForkchoiceUpdatedV2Result>.Fail(result.Result.Error!, result.ErrorCode, result.IsTemporary);

        if (result.Data.PayloadStatus.Status is PayloadStatus.Valid or PayloadStatus.Syncing)
            PruneFinalizedInclusionLists(forkchoiceState.FinalizedBlockHash);

        bool? inclusionListSatisfied = result.Data.PayloadStatus.Status == PayloadStatus.Valid
            ? GetInclusionListSatisfied(forkchoiceState.HeadBlockHash)
            : null;

        return ResultWrapper<ForkchoiceUpdatedV2Result>.Success(ForkchoiceUpdatedV2Result.From(result.Data, inclusionListSatisfied));
    }

    /// <summary>Inclusion-list compliance of a <c>VALID</c> forkchoice head (bogota.md
    /// <c>engine_forkchoiceUpdatedV5</c> (2)).</summary>
    /// <remarks>
    /// Uses the answer <c>engine_newPayloadV6</c> already computed, falling back to evaluating the list retained for a
    /// payload that resolved to <c>ACCEPTED</c>/<c>SYNCING</c>. Concurrent calls for one head recompute the same value.
    /// </remarks>
    /// <returns><c>null</c> when no list was retained for the head, or its state is no longer readable.</returns>
    private bool? GetInclusionListSatisfied(Hash256 headBlockHash)
    {
        byte[][] retained;
        lock (_inclusionListLock)
        {
            if (_inclusionListAnswers.TryGetValue(headBlockHash, out InclusionListAnswer cached)) return cached.Satisfied;
            if (!_retainedInclusionLists.TryGetValue(headBlockHash, out RetainedInclusionList state)) return null;
            retained = state.Transactions;
        }

        bool? evaluated;
        try
        {
            // Sender recovery and state reads delay the payloadId response; accepted, as only a head newPayloadV6
            // left unanswered pays it, and publishing the answer caps it at once per head.
            evaluated = _inclusionListComplianceEvaluator.TryEvaluate(headBlockHash, retained);
        }
        // The head is already applied and a build may be under way, and bogota.md permits a null answer, so
        // a state read that hits a pruned or still-healing subtrie must not fail the forkchoice update.
        catch (TrieException exception)
        {
            _logger.DebugError($"Cannot evaluate the inclusion list of head {headBlockHash}: {exception}");
            return null;
        }
        catch (Exception exception)
        {
            if (_logger.IsError) _logger.Error($"Cannot evaluate the inclusion list of head {headBlockHash}: {exception}");
            // bogota.md lets a retained list go only once its payload is no longer a tip, so a failure here
            // cannot discard one: the entry survives and the next update to this head retries.
            return null;
        }

        if (evaluated is not { } answer)
        {
            // Routine while the head's state is still healing, and the entry survives so the next update retries.
            if (_logger.IsDebug) _logger.Debug($"Cannot evaluate the inclusion list of head {headBlockHash}; reporting inclusionListSatisfied as null.");
            return null;
        }

        PublishInclusionListAnswer(headBlockHash, retained, answer);

        return answer;
    }

    internal void SetInclusionListAnswer(Hash256 blockHash, ulong number, bool answer)
    {
        lock (_inclusionListLock)
        {
            if (!IsAfterFinalization(blockHash, number)) return;
            RemoveRetainedInclusionList(blockHash);
            AddInclusionListAnswer(blockHash, number, answer);
        }
    }

    internal void SetRetainedInclusionList(Hash256 blockHash, ulong number, byte[][] retained, bool accepted)
    {
        lock (_inclusionListLock)
        {
            RemoveInclusionListAnswer(blockHash);
            if (!IsAfterFinalization(blockHash, number)) return;
            RemoveRetainedInclusionList(blockHash);
            _retainedInclusionLists[blockHash] = new RetainedInclusionList(number, retained, accepted);
            if (!accepted)
            {
                _syncingInclusionListOrder.Add(blockHash);
                if (_syncingInclusionListOrder.Count > MaxRetainedSyncingInclusionLists)
                    RemoveRetainedInclusionList(_syncingInclusionListOrder.Oldest);
            }
        }
    }

    internal bool HasRetainedInclusionList(Hash256 blockHash)
    {
        lock (_inclusionListLock) return _retainedInclusionLists.ContainsKey(blockHash);
    }

    internal int RetainedInclusionListCount
    {
        get { lock (_inclusionListLock) return _retainedInclusionLists.Count; }
    }

    internal bool HasInclusionListAnswer(Hash256 blockHash)
    {
        lock (_inclusionListLock) return _inclusionListAnswers.ContainsKey(blockHash);
    }

    /// <summary>Stores what evaluating <paramref name="retained"/> established for <paramref name="blockHash"/>,
    /// but only while that is still the list retained for it.</summary>
    /// <remarks>A concurrent <c>engine_newPayloadV6</c> may have retained a newer list, which outranks anything
    /// derived from the older one.</remarks>
    private void PublishInclusionListAnswer(Hash256 blockHash, byte[][] retained, bool answer)
    {
        lock (_inclusionListLock)
        {
            if (_retainedInclusionLists.TryGetValue(blockHash, out RetainedInclusionList current)
                && ReferenceEquals(current.Transactions, retained))
            {
                RemoveRetainedInclusionList(blockHash);
                if (IsAfterFinalization(blockHash, current.Number))
                    AddInclusionListAnswer(blockHash, current.Number, answer);
            }
        }
    }

    private bool IsAfterFinalization(Hash256 blockHash, ulong number) =>
        _finalizedInclusionListHash is null || number > _finalizedInclusionListNumber || blockHash == _finalizedInclusionListHash;

    private void PruneFinalizedInclusionLists(Hash256 finalizedHash)
    {
        // Read outside the lock: a stale value only costs the header lookup.
        if (finalizedHash == Hash256.Zero || finalizedHash == _finalizedInclusionListHash
            || _inclusionListBlockTree.FindHeader(finalizedHash,
                BlockTreeLookupOptions.DoNotCreateLevelIfMissing) is not { Number: ulong number }) return;

        lock (_inclusionListLock)
        {
            if (_finalizedInclusionListHash == finalizedHash) return;
            if (_finalizedInclusionListHash is not null && number < _finalizedInclusionListNumber) return;
            _finalizedInclusionListNumber = number;
            _finalizedInclusionListHash = finalizedHash;

            foreach ((Hash256 hash, RetainedInclusionList entry) in _retainedInclusionLists)
                if (entry.Number <= number && hash != finalizedHash) RemoveRetainedInclusionList(hash);
            foreach ((Hash256 hash, InclusionListAnswer entry) in _inclusionListAnswers)
                if (entry.Number <= number && hash != finalizedHash) RemoveInclusionListAnswer(hash);
        }
    }

    private void RemoveRetainedInclusionList(Hash256 blockHash)
    {
        if (!_retainedInclusionLists.Remove(blockHash, out RetainedInclusionList entry)) return;
        if (!entry.Accepted) _syncingInclusionListOrder.Remove(blockHash);
    }

    private void AddInclusionListAnswer(Hash256 blockHash, ulong number, bool satisfied)
    {
        _inclusionListAnswers[blockHash] = new InclusionListAnswer(number, satisfied);
        _inclusionListAnswerOrder.Add(blockHash);
        if (_inclusionListAnswerOrder.Count > MaxInclusionListAnswers)
            RemoveInclusionListAnswer(_inclusionListAnswerOrder.Oldest);
    }

    private void RemoveInclusionListAnswer(Hash256 blockHash)
    {
        if (_inclusionListAnswers.Remove(blockHash)) _inclusionListAnswerOrder.Remove(blockHash);
    }

    /// <summary>Insertion order of a bounded map's keys, so its oldest entry can be found in O(1).</summary>
    private sealed class InclusionListInsertionOrder
    {
        private readonly LinkedList<Hash256> _order = new();
        private readonly Dictionary<Hash256, LinkedListNode<Hash256>> _nodes = [];

        public int Count => _nodes.Count;

        public Hash256 Oldest => _order.First!.Value;

        public void Add(Hash256 hash)
        {
            Remove(hash);
            _nodes[hash] = _order.AddLast(hash);
        }

        public void Remove(Hash256 hash)
        {
            if (_nodes.Remove(hash, out LinkedListNode<Hash256>? node)) _order.Remove(node);
        }
    }

    // Mirrors the newPayloadV6 aggregate bound (IExecutionPayloadParams.ValidateInitialParams).
    private static bool ExceedsAggregateInclusionListBound(byte[][] inclusionListTransactions)
    {
        if (inclusionListTransactions.Length > Eip7805Constants.MaxAggregateInclusionListTransactions) return true;
        long totalBytes = 0;
        for (int i = 0; i < inclusionListTransactions.Length; i++)
        {
            totalBytes += inclusionListTransactions[i]?.Length ?? 0;
            if (totalBytes > Eip7805Constants.MaxAggregateInclusionListBytes) return true;
        }
        return false;
    }

    /// <summary>The inclusion verdict for a <c>VALID</c> forkchoice head, from the verdict its
    /// <c>engine_newPayloadV6</c> returned or by checking the inclusion lists and omission claims retained when it
    /// answered <c>ACCEPTED</c> or <c>SYNCING</c> (bogota.md engine_forkchoiceUpdatedV5 point 2).</summary>
    /// <remarks>A head submitted with the flat inclusion list, as the last one before EIP-8369 activates, reports
    /// what was recorded for that list.</remarks>
    /// <returns>A <c>null</c> verdict when the head was not seen by <c>engine_newPayloadV6</c>, and
    /// <c>Undecidable</c> when the check of its retained inputs cannot be decided yet.</returns>
    private async Task<(bool? Verdict, bool Undecidable)> HeadInclusionVerdict(Hash256 headBlockHash)
    {
        (bool? cached, InclusionInputRetention.Inputs? retained) = RetainedInclusionInputs.Lookup(headBlockHash);
        if (cached.HasValue) return (cached, false);
        if (retained is null) return (GetInclusionListSatisfied(headBlockHash), false);

        bool? verdict = await _inclusionChecks.CheckAsync(retained.ExecutionPayload, retained.InclusionLists, retained.OmissionClaims, CancellationToken.None);
        if (verdict is { } satisfied) RetainedInclusionInputs.Decide(retained, satisfied);

        return (verdict, verdict is null);
    }

    /// <remarks>A head whose retained inputs cannot be checked yet answers <c>SYNCING</c> and keeps them for the
    /// next call, since <c>VALID</c> must carry a completed verdict. A build, requested by payload attributes or
    /// simulated, starts only after the head verdict is known, since <c>SYNCING</c> must not begin a payload build.</remarks>
    private async Task<ResultWrapper<ForkchoiceUpdatedV2Result>> ForkchoiceUpdatedWithHeadInclusionVerdict(
        ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes, IForkchoiceUpdatedBuildHandler buildHandler)
    {
        ResultWrapper<ForkchoiceUpdatedV1Result> result =
            await ForkchoiceUpdatedV3WithoutPayloadBuild(forkchoiceState, EngineApiVersions.Fcu.V5, buildHandler);
        if (result.Result.ResultType != ResultType.Success) return Failed(result);
        if (result.Data.PayloadStatus.Status == PayloadStatus.Valid) RetainedInclusionInputs.ReleaseFinalized(forkchoiceState.FinalizedBlockHash);

        PayloadStatusV1 status = result.Data.PayloadStatus;
        (bool? verdict, bool undecidable) = status.Status == PayloadStatus.Valid ? await HeadInclusionVerdict(forkchoiceState.HeadBlockHash) : default;
        if (undecidable)
            return ResultWrapper<ForkchoiceUpdatedV2Result>.Success(new ForkchoiceUpdatedV2Result());

        if (status.Status == PayloadStatus.Valid
            && (payloadAttributes is not null || buildHandler.SimulatesBlockProduction))
        {
            result = await StartBuildUnlessSuperseded(forkchoiceState, payloadAttributes, result, buildHandler);
            if (result.Result.ResultType != ResultType.Success) return Failed(result);

            status = result.Data.PayloadStatus;
            if (status.Status != PayloadStatus.Valid) verdict = null;
        }

        return ResultWrapper<ForkchoiceUpdatedV2Result>.Success(ForkchoiceUpdatedV2Result.From(result.Data, verdict));

        static ResultWrapper<ForkchoiceUpdatedV2Result> Failed(ResultWrapper<ForkchoiceUpdatedV1Result> failed) =>
            ResultWrapper<ForkchoiceUpdatedV2Result>.Fail(failed.Result.Error!, failed.ErrorCode, failed.IsTemporary);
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

    private Task<ResultWrapper<ForkchoiceUpdatedV2Result>> ForkchoiceUpdatedWithSeparateInclusionLists(
        ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes, BitArray? custodyColumns)
    {
        if (GetForkchoiceUpdatedBuildHandler(_forkchoiceUpdatedV1Handler) is not { } buildHandler)
        {
            LogUnsupportedForkchoiceUpdatedHandlerOnce();
            return Task.FromResult(ResultWrapper<ForkchoiceUpdatedV2Result>.Fail(MergeErrorMessages.UnsupportedFork, MergeErrorCodes.UnsupportedFork));
        }

        if (ValidateAndApplyCustodyColumns(custodyColumns) is { } error)
            return Task.FromResult(ResultWrapper<ForkchoiceUpdatedV2Result>.Fail(error, ErrorCodes.InvalidParams));

        // bogota.md engine_forkchoiceUpdatedV5 point 1.1 precedes the fork check. Absent lists are left to the
        // attributes' own version checks.
        if (payloadAttributes?.InclusionLists is { } inclusionLists)
        {
            if (InclusionLists.Validate(inclusionLists) is { } attributesError)
                return Task.FromResult(ResultWrapper<ForkchoiceUpdatedV2Result>.Fail(attributesError, MergeErrorCodes.InvalidPayloadAttributes));

            // Out of fork the attributes are rejected with -38005, so the lists are not retained at all. Set only
            // registers them: decoding and sender recovery are deferred to the build, so an update that never builds
            // pays nothing.
            if (_specProvider.GetSpec(ForkActivation.TimestampOnly(payloadAttributes.Timestamp)) is { IsEip7805Enabled: true } spec)
                inclusionListTxSource.Set(inclusionLists, spec);
        }

        return ForkchoiceUpdatedWithHeadInclusionVerdict(forkchoiceState, payloadAttributes, buildHandler);
    }
}
