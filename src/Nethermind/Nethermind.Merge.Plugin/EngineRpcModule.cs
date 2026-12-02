// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Consensus.Transactions;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Memory;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.TxPool;

namespace Nethermind.Merge.Plugin;

public partial class EngineRpcModule(
    IAsyncHandler<byte[], ExecutionPayload?> getPayloadHandlerV1,
    IAsyncHandler<byte[], GetPayloadV2Result?> getPayloadHandlerV2,
    IAsyncHandler<byte[], GetPayloadV3Result?> getPayloadHandlerV3,
    IAsyncHandler<byte[], GetPayloadV4Result?> getPayloadHandlerV4,
    IAsyncHandler<byte[], GetPayloadV5Result?> getPayloadHandlerV5,
    IAsyncHandler<byte[], GetPayloadV6Result?> getPayloadHandlerV6,
    IAsyncHandler<byte[], GetPayloadV8Result?> getPayloadHandlerV8,
    IAsyncHandler<ExecutionPayload, PayloadStatusV1> newPayloadV1Handler,
    IForkchoiceUpdatedHandler forkchoiceUpdatedV1Handler,
    IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV1Result?>> executionGetPayloadBodiesByHashV1Handler,
    IGetPayloadBodiesByRangeV1Handler executionGetPayloadBodiesByRangeV1Handler,
    IHandler<TransitionConfigurationV1, TransitionConfigurationV1> transitionConfigurationHandler,
    IHandler<HashSet<string>, IReadOnlyList<string>> capabilitiesHandler,
    IAsyncHandler<byte[][], IReadOnlyList<BlobAndProofV1?>> getBlobsHandler,
    IAsyncHandler<GetBlobsHandlerV2Request, IReadOnlyList<BlobAndProofV2?>?> getBlobsHandlerV2,
    IAsyncHandler<GetBlobsHandlerV4Request, IReadOnlyList<BlobCellsAndProofs?>?> getBlobsHandlerV4,
    IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV2Result?>> getPayloadBodiesByHashV2Handler,
    IGetPayloadBodiesByRangeV2Handler getPayloadBodiesByRangeV2Handler,
    IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV3Result?>> getPayloadBodiesByHashV3Handler,
    IGetPayloadBodiesByRangeV3Handler getPayloadBodiesByRangeV3Handler,
    IHandler<Hash256?, InclusionListBytes> getInclusionListTransactionsHandler,
    IInclusionListTxSource inclusionListTxSource,
    IInclusionListComplianceEvaluator inclusionListComplianceEvaluator,
    IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV3>, NewPayloadWithWitnessV1Result> newPayloadWithWitnessHandlerV4,
    IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV4>, NewPayloadWithWitnessV1Result> newPayloadWithWitnessHandlerV5,
    IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result> newPayloadWithWitnessHandlerV6,
    IEngineRequestsTracker engineRequestsTracker,
    IBlobCustodyTracker blobCustodyTracker,
    ISpecProvider specProvider,
    GCKeeper gcKeeper,
    IBlockProcessingQueue processingQueue,
    ILogManager logManager,
    IBlockTree blockTree,
    PayloadTransactionCountGuard? transactionCountGuard) : IEngineRpcModule
{
    /// <summary>Initializes the module without a <see cref="PayloadTransactionCountGuard"/>.</summary>
    public EngineRpcModule(
        IAsyncHandler<byte[], ExecutionPayload?> getPayloadHandlerV1,
        IAsyncHandler<byte[], GetPayloadV2Result?> getPayloadHandlerV2,
        IAsyncHandler<byte[], GetPayloadV3Result?> getPayloadHandlerV3,
        IAsyncHandler<byte[], GetPayloadV4Result?> getPayloadHandlerV4,
        IAsyncHandler<byte[], GetPayloadV5Result?> getPayloadHandlerV5,
        IAsyncHandler<byte[], GetPayloadV6Result?> getPayloadHandlerV6,
        IAsyncHandler<byte[], GetPayloadV8Result?> getPayloadHandlerV8,
        IAsyncHandler<ExecutionPayload, PayloadStatusV1> newPayloadV1Handler,
        IForkchoiceUpdatedHandler forkchoiceUpdatedV1Handler,
        IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV1Result?>> executionGetPayloadBodiesByHashV1Handler,
        IGetPayloadBodiesByRangeV1Handler executionGetPayloadBodiesByRangeV1Handler,
        IHandler<TransitionConfigurationV1, TransitionConfigurationV1> transitionConfigurationHandler,
        IHandler<HashSet<string>, IReadOnlyList<string>> capabilitiesHandler,
        IAsyncHandler<byte[][], IReadOnlyList<BlobAndProofV1?>> getBlobsHandler,
        IAsyncHandler<GetBlobsHandlerV2Request, IReadOnlyList<BlobAndProofV2?>?> getBlobsHandlerV2,
        IAsyncHandler<GetBlobsHandlerV4Request, IReadOnlyList<BlobCellsAndProofs?>?> getBlobsHandlerV4,
        IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV2Result?>> getPayloadBodiesByHashV2Handler,
        IGetPayloadBodiesByRangeV2Handler getPayloadBodiesByRangeV2Handler,
        IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV3Result?>> getPayloadBodiesByHashV3Handler,
        IGetPayloadBodiesByRangeV3Handler getPayloadBodiesByRangeV3Handler,
        IHandler<Hash256?, InclusionListBytes> getInclusionListTransactionsHandler,
        IInclusionListTxSource inclusionListTxSource,
        IInclusionListComplianceEvaluator inclusionListComplianceEvaluator,
        IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV3>, NewPayloadWithWitnessV1Result> newPayloadWithWitnessHandlerV4,
        IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV4>, NewPayloadWithWitnessV1Result> newPayloadWithWitnessHandlerV5,
        IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result> newPayloadWithWitnessHandlerV6,
        IEngineRequestsTracker engineRequestsTracker,
        IBlobCustodyTracker blobCustodyTracker,
        ISpecProvider specProvider,
        GCKeeper gcKeeper,
        IBlockProcessingQueue processingQueue,
        ILogManager logManager,
        IBlockTree blockTree)
        : this(
            getPayloadHandlerV1,
            getPayloadHandlerV2,
            getPayloadHandlerV3,
            getPayloadHandlerV4,
            getPayloadHandlerV5,
            getPayloadHandlerV6,
            getPayloadHandlerV8,
            newPayloadV1Handler,
            forkchoiceUpdatedV1Handler,
            executionGetPayloadBodiesByHashV1Handler,
            executionGetPayloadBodiesByRangeV1Handler,
            transitionConfigurationHandler,
            capabilitiesHandler,
            getBlobsHandler,
            getBlobsHandlerV2,
            getBlobsHandlerV4,
            getPayloadBodiesByHashV2Handler,
            getPayloadBodiesByRangeV2Handler,
            getPayloadBodiesByHashV3Handler,
            getPayloadBodiesByRangeV3Handler,
            getInclusionListTransactionsHandler,
            inclusionListTxSource,
            inclusionListComplianceEvaluator,
            newPayloadWithWitnessHandlerV4,
            newPayloadWithWitnessHandlerV5,
            newPayloadWithWitnessHandlerV6,
            engineRequestsTracker,
            blobCustodyTracker,
            specProvider,
            gcKeeper,
            processingQueue,
            logManager,
            blockTree,
            null)
    {
    }

    /// <summary>Initializes the module with module-local blob custody tracking.</summary>
    /// <remarks>Use the overload accepting <see cref="IBlobCustodyTracker"/> when custody state must be shared with networking.</remarks>
    public EngineRpcModule(
        IAsyncHandler<byte[], ExecutionPayload?> getPayloadHandlerV1,
        IAsyncHandler<byte[], GetPayloadV2Result?> getPayloadHandlerV2,
        IAsyncHandler<byte[], GetPayloadV3Result?> getPayloadHandlerV3,
        IAsyncHandler<byte[], GetPayloadV4Result?> getPayloadHandlerV4,
        IAsyncHandler<byte[], GetPayloadV5Result?> getPayloadHandlerV5,
        IAsyncHandler<byte[], GetPayloadV6Result?> getPayloadHandlerV6,
        IAsyncHandler<byte[], GetPayloadV8Result?> getPayloadHandlerV8,
        IAsyncHandler<ExecutionPayload, PayloadStatusV1> newPayloadV1Handler,
        IForkchoiceUpdatedHandler forkchoiceUpdatedV1Handler,
        IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV1Result?>> executionGetPayloadBodiesByHashV1Handler,
        IGetPayloadBodiesByRangeV1Handler executionGetPayloadBodiesByRangeV1Handler,
        IHandler<TransitionConfigurationV1, TransitionConfigurationV1> transitionConfigurationHandler,
        IHandler<HashSet<string>, IReadOnlyList<string>> capabilitiesHandler,
        IAsyncHandler<byte[][], IReadOnlyList<BlobAndProofV1?>> getBlobsHandler,
        IAsyncHandler<GetBlobsHandlerV2Request, IReadOnlyList<BlobAndProofV2?>?> getBlobsHandlerV2,
        IAsyncHandler<GetBlobsHandlerV4Request, IReadOnlyList<BlobCellsAndProofs?>?> getBlobsHandlerV4,
        IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV2Result?>> getPayloadBodiesByHashV2Handler,
        IGetPayloadBodiesByRangeV2Handler getPayloadBodiesByRangeV2Handler,
        IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV3Result?>> getPayloadBodiesByHashV3Handler,
        IGetPayloadBodiesByRangeV3Handler getPayloadBodiesByRangeV3Handler,
        IHandler<Hash256?, InclusionListBytes> getInclusionListTransactionsHandler,
        IInclusionListTxSource inclusionListTxSource,
        IInclusionListComplianceEvaluator inclusionListComplianceEvaluator,
        IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV3>, NewPayloadWithWitnessV1Result> newPayloadWithWitnessHandlerV4,
        IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV4>, NewPayloadWithWitnessV1Result> newPayloadWithWitnessHandlerV5,
        IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result> newPayloadWithWitnessHandlerV6,
        IEngineRequestsTracker engineRequestsTracker,
        ISpecProvider specProvider,
        GCKeeper gcKeeper,
        IBlockProcessingQueue processingQueue,
        ILogManager logManager,
        IBlockTree blockTree)
        : this(
            getPayloadHandlerV1,
            getPayloadHandlerV2,
            getPayloadHandlerV3,
            getPayloadHandlerV4,
            getPayloadHandlerV5,
            getPayloadHandlerV6,
            getPayloadHandlerV8,
            newPayloadV1Handler,
            forkchoiceUpdatedV1Handler,
            executionGetPayloadBodiesByHashV1Handler,
            executionGetPayloadBodiesByRangeV1Handler,
            transitionConfigurationHandler,
            capabilitiesHandler,
            getBlobsHandler,
            getBlobsHandlerV2,
            getBlobsHandlerV4,
            getPayloadBodiesByHashV2Handler,
            getPayloadBodiesByRangeV2Handler,
            getPayloadBodiesByHashV3Handler,
            getPayloadBodiesByRangeV3Handler,
            getInclusionListTransactionsHandler,
            inclusionListTxSource,
            inclusionListComplianceEvaluator,
            newPayloadWithWitnessHandlerV4,
            newPayloadWithWitnessHandlerV5,
            newPayloadWithWitnessHandlerV6,
            engineRequestsTracker,
            new BlobCustodyTracker(),
            specProvider,
            gcKeeper,
            processingQueue,
            logManager,
            blockTree)
    {
    }

    private readonly IHandler<HashSet<string>, IReadOnlyList<string>> _capabilitiesHandler = capabilitiesHandler ?? throw new ArgumentNullException(nameof(capabilitiesHandler));
    private readonly IBlobCustodyTracker _blobCustodyTracker = blobCustodyTracker ?? throw new ArgumentNullException(nameof(blobCustodyTracker));
    protected readonly ISpecProvider _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
    protected readonly ILogger _logger = logManager.GetClassLogger<EngineRpcModule>();

    public ResultWrapper<IReadOnlyList<string>> engine_exchangeCapabilities(IEnumerable<string> methods)
        => _capabilitiesHandler.Handle(methods as HashSet<string> ?? [.. methods]);

    // identification.md: a single execution client answers with exactly one entry; only a multiplexer concatenates.
    public ResultWrapper<ClientVersionV1[]> engine_getClientVersionV1(ClientVersionV1 clientVersionV1) =>
        ResultWrapper<ClientVersionV1[]>.Success([new()]);

    /// <summary>Validates a custody-column update carried by a forkchoice call, and applies it
    /// (execution-apis#793).</summary>
    /// <remarks>Shared by every forkchoice version that accepts the field, so the validation and the
    /// tracker update cannot drift apart between them. Applying is best-effort per execution-apis#793 -
    /// a failure is logged and swallowed; only a malformed bitfield is reported back to the caller.</remarks>
    /// <returns><c>null</c> when there is nothing to reject, otherwise the <c>InvalidParams</c> message.</returns>
    private string? ValidateAndApplyCustodyColumns(BitArray? custodyColumns)
    {
        if (custodyColumns is null) return null;
        if (custodyColumns.Length != BlobCellMask.CellCount)
            return $"Custody columns must be exactly {BlobCellMask.FixedByteLength} bytes.";

        try
        {
            _blobCustodyTracker.Update(BlobCellBits.ToMask(custodyColumns));
        }
        catch (Exception ex)
        {
            if (_logger.IsWarn) _logger.Warn($"Failed to update blob custody columns: {ex.Message}");
        }

        return null;
    }
}
