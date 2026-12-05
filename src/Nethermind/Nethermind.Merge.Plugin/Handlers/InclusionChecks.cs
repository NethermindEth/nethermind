// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Decoders;
using Nethermind.Core;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>The EIP-7805 inclusion check <c>engine_newPayloadV6</c> completes before answering <c>VALID</c>
/// (bogota.md § Inclusion checking).</summary>
public interface IInclusionChecks
{
    /// <param name="executionPayload">A payload whose execution is <c>VALID</c>, with every field newPayload set.</param>
    /// <returns>The verdict, or <c>null</c> when it cannot be decided, its state or execution gas counters being
    /// unavailable, so the payload is never reported as satisfied or excused.</returns>
    Task<bool?> CheckAsync(ExecutionPayload executionPayload, byte[][][] inclusionLists, OmissionClaim[] claims, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IInclusionChecks"/>
public sealed class InclusionChecks(IInclusionListComplianceEvaluator evaluator, ILogManager logManager) : IInclusionChecks
{
    private readonly ILogger _logger = logManager.GetClassLogger<InclusionChecks>();

    public async Task<bool?> CheckAsync(ExecutionPayload executionPayload, byte[][][] inclusionLists, OmissionClaim[] claims, CancellationToken cancellationToken)
    {
        if (claims.Length == 0 && Array.TrueForAll(inclusionLists, list => list.Length == 0)) return true;

        Result<Block> block = executionPayload.TryGetBlock();
        if (block.IsError)
        {
            if (_logger.IsWarn) _logger.Warn($"Inclusion check cannot rebuild block {executionPayload.BlockHash}: {block.Error}");
            return null;
        }

        block.Data.ExecutionRequests = executionPayload.ExecutionRequests;

        bool? verdict;
        try
        {
            verdict = await evaluator.EvaluateAsync(block.Data, InclusionListDecoder.DecodeLists(inclusionLists), claims, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error($"Inclusion check for block {executionPayload.BlockHash} failed.", e);
            return null;
        }

        if (_logger.IsDebug)
            _logger.Debug(verdict is null
                ? $"Inclusion check for block {executionPayload.BlockHash} is undecidable without its state or execution gas counters."
                : $"Inclusion check for block {executionPayload.BlockHash}: inclusionListSatisfied={verdict}.");
        return verdict;
    }
}
