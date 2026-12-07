// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Consensus.Stateless;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;

namespace Nethermind.Arkiv.Rpc;

/// <summary>
/// An Arkiv node builds no execution witness. A witness proves a block's reads against its parent header's state root,
/// which on an Arkiv chain is GolemDB's commitment, not the root of the local account trie the node executes against: the
/// witness walk finds no trie node there, and no witness of that commitment is defined.
/// </summary>
/// <remarks>
/// <para>
/// Every way to a witness is refused with <see cref="Message"/> and <see cref="ErrorCodes.MethodNotFound"/>: the Engine
/// API's <c>engine_newPayloadWithWitness</c> methods before the payload is processed, and the witness builder that
/// <c>debug_executionWitness</c>, <c>proof_call</c> and the Engine API's SSZ witness endpoints use
/// (<see cref="IWitnessGeneratingBlockProcessingEnvFactory"/>), as an <see cref="RpcErrorException"/>, which the JSON-RPC
/// service answers with that code and message. <see cref="ArkivEngineCapabilities"/> stops advertising the witness
/// methods, which also keeps the block processor from capturing witnesses.
/// </para>
/// <para>
/// Plain <c>engine_newPayload</c> is not affected: a block is processed and its state root checked as before.
/// </para>
/// </remarks>
public sealed class ArkivWitnessRefusal :
    IWitnessGeneratingBlockProcessingEnvFactory,
    IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV3>, NewPayloadWithWitnessV1Result>,
    IAsyncHandler<ExecutionPayloadParams<ExecutionPayloadV4>, NewPayloadWithWitnessV1Result>,
    IAsyncHandler<InclusionListExecutionPayloadParams, NewPayloadWithWitnessV1Result>
{
    public const string Message = "Execution witnesses are not supported for Arkiv blocks: a block's state root is GolemDB's commitment, which no account-trie witness proves";

    public static ArkivWitnessRefusal Instance { get; } = new();

    /// <exception cref="RpcErrorException">Always: see <see cref="Message"/>.</exception>
    public IWitnessGeneratingBlockProcessingEnvScope CreateScope() => throw new RpcErrorException(ErrorCodes.MethodNotFound, Message);

    public Task<ResultWrapper<NewPayloadWithWitnessV1Result>> HandleAsync(ExecutionPayloadParams<ExecutionPayloadV3> request) => Refused();

    public Task<ResultWrapper<NewPayloadWithWitnessV1Result>> HandleAsync(ExecutionPayloadParams<ExecutionPayloadV4> request) => Refused();

    public Task<ResultWrapper<NewPayloadWithWitnessV1Result>> HandleAsync(InclusionListExecutionPayloadParams request) => Refused();

    private static Task<ResultWrapper<NewPayloadWithWitnessV1Result>> Refused() =>
        Task.FromResult(ResultWrapper<NewPayloadWithWitnessV1Result>.Fail(Message, ErrorCodes.MethodNotFound));
}
