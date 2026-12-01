// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Headers;
using Nethermind.Core.Crypto;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using static Nethermind.Merge.Plugin.Handlers.PayloadBodiesHandlerHelper;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>Handles <c>engine_getPayloadBodiesByHashV3</c>, which returns each body with its EIP-8141 dependency proof.</summary>
public sealed class GetPayloadBodiesByHashV3Handler(
    IHeaderStore headerStore, ILogManager logManager, IBlockAccessListStore balStore, IBlockStore blockStore, IDependencyProofStore proofStore)
    : IHandler<IReadOnlyList<Hash256>, IReadOnlyList<ExecutionPayloadBodyV3Result?>>
{
    private readonly ILogger _logger = logManager.GetClassLogger(typeof(GetPayloadBodiesByHashV3Handler));

    public ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV3Result?>> Handle(IReadOnlyList<Hash256> blockHashes)
    {
        if (blockHashes.Count > MaxCount)
        {
            string error = $"The number of requested bodies must not exceed {MaxCount}";
            if (_logger.IsError) _logger.Error($"{GetType().Name}: {error}");
            return ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV3Result?>>.Fail(error, MergeErrorCodes.TooLargeRequest);
        }

        return ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV3Result?>>.Success(
            CreateResponseV3(balStore, new DependencyProofs(proofStore, headerStore), ReadBlocks(headerStore, blockStore, blockHashes)));
    }
}
