// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Consensus.Producers;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.Merge.Plugin.Handlers;

public interface IForkchoiceUpdatedBuildHandler
{
    bool SimulatesBlockProduction { get; }

    Task<ResultWrapper<ForkchoiceUpdatedV1Result>> HandleWithoutPayloadBuild(ForkchoiceStateV1 forkchoiceState, int fcuVersion);

    ResultWrapper<ForkchoiceUpdatedV1Result> StartPayloadBuild(ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes, int fcuVersion);
}
