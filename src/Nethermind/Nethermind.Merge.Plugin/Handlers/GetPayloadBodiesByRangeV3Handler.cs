// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Headers;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.State.Repositories;
using static Nethermind.Merge.Plugin.Handlers.PayloadBodiesHandlerHelper;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>Handles <c>engine_getPayloadBodiesByRangeV3</c>, which returns each body with its EIP-8141 dependency proof.</summary>
public sealed class GetPayloadBodiesByRangeV3Handler(
    IBlockTree blockTree,
    IChainLevelInfoRepository chainLevels,
    ILogManager logManager,
    IBlockAccessListStore balStore,
    IBlockStore blockStore,
    IHeaderStore headerStore,
    IDependencyProofStore proofStore)
    : IGetPayloadBodiesByRangeV3Handler
{
    private readonly ILogger _logger = logManager.GetClassLogger(typeof(GetPayloadBodiesByRangeV3Handler));

    public Task<ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV3Result?>>> Handle(ulong start, ulong count)
    {
        if (start < 1 || count < 1)
        {
            const string error = $"'{nameof(start)}' and '{nameof(count)}' must be positive numbers";
            if (_logger.IsError) _logger.Error($"{GetType().Name}: {error}");
            return ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV3Result?>>.Fail(error, ErrorCodes.InvalidParams);
        }

        if (count > MaxCount)
        {
            string error = $"The number of requested bodies must not exceed {MaxCount}";
            if (_logger.IsError) _logger.Error($"{GetType().Name}: {error}");
            return ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV3Result?>>.Fail(error, MergeErrorCodes.TooLargeRequest);
        }

        ulong end = Math.Min(start + count - 1, blockTree.Head?.Number ?? 0);
        PayloadBodiesV3DirectResponse bodies = end < start
            ? new(new PayloadBodiesV2DirectResponse(Array.Empty<PayloadBodiesV2DirectResponse.PayloadBody?>()))
            : CreateResponseV3(balStore, new DependencyProofs(proofStore, headerStore), ReadCanonicalBlocks(chainLevels, blockStore, start, end));
        return ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV3Result?>>.Success(bodies);
    }
}
