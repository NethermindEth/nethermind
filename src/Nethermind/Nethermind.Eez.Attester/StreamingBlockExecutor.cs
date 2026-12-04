// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Consensus.Stateless;
using Nethermind.Core.Collections;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;
using Block = Nethermind.Core.Block;

namespace Nethermind.Eez.Attester;

internal sealed class StreamingBlockExecutor
{
    private readonly EezStatelessExecutor? _executor;
    private readonly NativeStreamingProfile? _nativeProfile;
    private readonly ILogManager _logs;
    private readonly BlockDecoder _decoder;

    internal StreamingBlockExecutor(ISpecProvider specProvider, EezChainRules rules, ILogManager logManager)
    {
        _executor = new EezStatelessExecutor(specProvider, rules, logManager);
        _logs = logManager;
        _decoder = rules.BlockDecoder;
    }

    internal StreamingBlockExecutor(NativeStreamingProfile nativeProfile, ILogManager logs) => (_nativeProfile, _logs, _decoder) = (nativeProfile, logs, nativeProfile.Genesis.Rules.BlockDecoder);

    internal ExecutedStreamingBlock Execute(SessionOperation operation, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_nativeProfile, operation.NativeProfile))
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "session and execution profiles differ"));
        if (operation.ReusedBlock is { } reused) return reused;
        BlockWitness block = operation.Block ?? throw new InvalidOperationException("not a block operation");
        EezStatelessBlockResult result;
        NativeStreamingEvidence? history = null;
        try
        {
            EezStatelessExecutor executor;
            if (_nativeProfile is not null)
            {
                history = (operation.NativeHistory ?? throw new InvalidOperationException("native L1 checkpoint is missing"))
                    .Stage(operation.NativeHistoryLength, block.Witness, _nativeProfile.Headers);
                executor = history.CreateExecutor(_nativeProfile.Genesis, _logs);
            }
            else executor = _executor!;
            using Witness witness = _nativeProfile is null ? ToWitness(block.Witness) : ToL2Witness(block.Witness);
            result = executor.ExecuteBlock(block.Rlp.Span, witness);
        }
        catch (EezStatelessException e)
        {
            throw new RpcException(new Status(e.Failure == EezStatelessFailure.Rejected ? StatusCode.FailedPrecondition : StatusCode.Internal,
                e.Failure == EezStatelessFailure.Rejected ? "block validation rejected" : "execution backend invariant failed"));
        }
        catch (Exception e) when (e is WitnessValidationException or RlpReaderException or MissingTrieNodeException or EezSettlementException)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "invalid execution witness"));
        }

        cancellation.ThrowIfCancellationRequested();
        if (result.Block.Number != block.Number || !result.Hash.Bytes.SequenceEqual(block.Hash.Span) ||
            !result.Parent.Hash!.Bytes.SequenceEqual(block.ParentHash.Span) ||
            !result.PreStateRoot.Bytes.SequenceEqual(operation.PreStateRoot.Span) ||
            !MatchesEncoding(_decoder, result.Block, block.Rlp.Span))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "executed block differs from admitted block"));
        }

        return new ExecutedStreamingBlock(block.Number, block.Hash, block.ParentHash, operation.PreStateRoot,
            ByteString.CopyFrom(result.PostStateRoot.Bytes), history)
        {
            Timestamp = result.Block.Timestamp,
            NativeBlock = history is null ? null : ValidatedRollupXBlock.Capture(result, block.Rlp.Memory, _nativeProfile!.Genesis.Rules,
                history.Count, history.Count == 0 ? default : history.Endpoint.Hash),
        };
    }

    internal static Witness ToWitness(ExecutionWitness witness)
    {
        RejectL1Evidence(witness);
        return ToL2Witness(witness);
    }

    internal static void RejectL1Evidence(ExecutionWitness witness)
    {
        if (witness.L1HeadersRlp.Count != 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "window: L1 header evidence is not supported by this profile"));
    }

    internal static Witness ToL2Witness(ExecutionWitness witness) => new()
    {
        State = ToList(witness.State),
        Codes = ToList(witness.Codes),
        Keys = ToList(witness.Keys),
        Headers = ToList(witness.Headers),
    };

    private static ArrayPoolList<byte[]> ToList(IReadOnlyList<ByteString> items)
    {
        ArrayPoolList<byte[]> list = [with(items.Count)];
        foreach (ByteString item in items) list.Add(item.ToByteArray());
        return list;
    }

    internal static bool MatchesEncoding(BlockDecoder decoder, Block block, ReadOnlySpan<byte> expected)
    {
        using ArrayPoolSpan<byte> encoded = decoder.EncodeToArrayPoolSpan(block);
        return ((ReadOnlySpan<byte>)encoded).SequenceEqual(expected);
    }
}
