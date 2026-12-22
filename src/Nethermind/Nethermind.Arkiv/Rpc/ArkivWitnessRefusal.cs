// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Consensus.Stateless;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;

namespace Nethermind.Arkiv.Rpc;

/// <summary>Refuses every way to an execution witness: the Engine API methods and the builder <c>debug_executionWitness</c> and <c>proof_call</c> use.</summary>
/// <remarks>
/// A witness proves a block's reads against its parent's state root, which is GolemDB's commitment here, not the root of the
/// account trie the node executes against: no witness of that commitment is defined.
/// </remarks>
public sealed class ArkivWitnessRefusal :
    IWitnessGeneratingBlockProcessingEnvFactory,
    IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV3>, NewPayloadWithWitnessV1Result>,
    IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV4>, NewPayloadWithWitnessV1Result>,
    IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result>
{
    public const string Message = "Execution witnesses are not supported for Arkiv blocks: a block's state root is GolemDB's commitment, which no account-trie witness proves";

    public static ArkivWitnessRefusal Instance { get; } = new();

    public IWitnessGeneratingBlockProcessingEnvScope CreateScope() => throw new RpcErrorException(ErrorCodes.MethodNotFound, Message);

    public Task<ResultWrapper<NewPayloadWithWitnessV1Result>> HandleAsync(ExecutionPayloadParams<ExecutionPayloadV3> request) => Refused();

    public Task<ResultWrapper<NewPayloadWithWitnessV1Result>> HandleAsync(ExecutionPayloadParams<ExecutionPayloadV4> request) => Refused();

    public Task<ResultWrapper<NewPayloadWithWitnessV1Result>> HandleAsync(InclusionListExecutionPayloadParams request) => Refused();

    private static Task<ResultWrapper<NewPayloadWithWitnessV1Result>> Refused() =>
        Task.FromResult(ResultWrapper<NewPayloadWithWitnessV1Result>.Fail(Message, ErrorCodes.MethodNotFound));
}
