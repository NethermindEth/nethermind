// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Follower;

namespace Nethermind.Eez.CrossChain;

/// <summary>Recognizes a call that enters the cross-chain manager: <c>executeCrossChainCall</c> or <c>staticCrossChainCall</c>.</summary>
/// <remarks>rX:crates/eez-composer/src/composer/estimate/classify.rs:16.</remarks>
internal static class CrossChainDispatch
{
    private static readonly byte[] ExecuteSelector = Keccak.Compute("executeCrossChainCall(address,bytes)").Bytes[..4].ToArray();
    private static readonly byte[] StaticSelector = Keccak.Compute("staticCrossChainCall(address,bytes)").Bytes[..4].ToArray();

    public static bool IsDispatch(Address? target, ReadOnlySpan<byte> input, Address manager) =>
        target == manager && input.Length >= 4 && (input[..4].SequenceEqual(ExecuteSelector) || input[..4].SequenceEqual(StaticSelector));

    /// <summary>Whether <paramref name="frame"/> or a frame below it enters <paramref name="manager"/>.</summary>
    /// <remarks>rX:crates/eez-node/src/ingress.rs:784.</remarks>
    public static bool Contains(in EezL1CallFrame frame, Address manager)
    {
        if (IsDispatch(frame.To, frame.Input, manager)) return true;
        if (frame.Calls is not { } calls) return false;
        foreach (EezL1CallFrame call in calls)
        {
            if (Contains(in call, manager)) return true;
        }
        return false;
    }
}
