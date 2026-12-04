// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Consensus.Producers;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>Splits a forkchoice update into an apply step and a payload build step, so that
/// <see cref="EngineRpcModule"/> can decide between them whether the build starts.</summary>
public interface IForkchoiceUpdatedBuildHandler
{
    /// <summary>Whether the engine calls <see cref="StartPayloadBuild"/> with null payload attributes, to build a
    /// simulated payload.</summary>
    bool SimulatesBlockProduction { get; }

    /// <summary>Applies the forkchoice state and never starts a payload build, including a simulated one.</summary>
    /// <returns>The result of <see cref="IForkchoiceUpdatedHandler.Handle"/> for null payload attributes, except that
    /// a <c>VALID</c> result never has a payload id.</returns>
    Task<ResultWrapper<ForkchoiceUpdatedV1Result>> HandleWithoutPayloadBuild(ForkchoiceStateV1 forkchoiceState, int fcuVersion);

    /// <summary>Validates the payload attributes and starts the payload build on the head of
    /// <paramref name="forkchoiceState"/>.</summary>
    /// <remarks>The caller holds the engine lock and passes a state that <see cref="HandleWithoutPayloadBuild"/>
    /// applied and that is still the current one, so its head block is known.</remarks>
    ResultWrapper<ForkchoiceUpdatedV1Result> StartPayloadBuild(ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes, int fcuVersion);
}
