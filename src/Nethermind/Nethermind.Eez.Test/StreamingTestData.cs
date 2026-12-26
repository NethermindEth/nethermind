// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Prove.V2;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

internal static class StreamingTestData
{
    internal static ByteString Hash(byte value)
    {
        byte[] bytes = new byte[32];
        bytes.AsSpan().Fill(value);
        return ByteString.CopyFrom(bytes);
    }

    internal static Begin Anchor() => new() { RollupId = 1, AnchorNumber = 10, AnchorHash = Hash(1), AnchorStateRoot = Hash(2) };

    internal static BlockWitness BlockData(ulong number, ByteString parent, ExecutionWitness? witness = null) => new()
    {
        Number = number,
        Hash = Hash((byte)number),
        ParentHash = parent,
        Rlp = Hash((byte)number),
        Witness = witness ?? new ExecutionWitness(),
    };

    internal static Finalize FinalizeRange(ulong from, ulong to, byte calldata) => new()
    {
        FromBlock = from,
        ToBlock = to,
        TerminalHash = Hash((byte)to),
        Settlement = new SettlementInput { AbiCalldata = Hash(calldata) },
    };

    internal static ClientFrame Frame(ServerFrame binding, ulong requestId, object? operation = null) =>
        With(new ClientFrame { SessionId = binding.SessionId, Epoch = binding.Epoch, RequestId = requestId }, operation);

    internal static ClientFrame With(ClientFrame frame, object? operation)
    {
        switch (operation)
        {
            case BlockWitness data: frame.Block = new Block { Data = data }; break;
            case Block block: frame.Block = block; break;
            case Finalize finalize: frame.Finalize = finalize; break;
            case Rewind rewind: frame.Rewind = rewind; break;
            case Cancel cancel: frame.Cancel = cancel; break;
            case Resume resume: frame.Resume = resume; break;
            case Begin begin: frame.Begin = begin; break;
        }
        return frame;
    }

    internal static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static void AssertCode(Action action, StatusCode code) =>
        Assert.That(Assert.Throws<RpcException>(action)!.StatusCode, Is.EqualTo(code));
}
