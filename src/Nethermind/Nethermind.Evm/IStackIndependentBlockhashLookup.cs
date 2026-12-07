// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm;

/// <summary>
/// Declares whether a <see cref="IBlockhashProvider"/>, or a dependency it calls during a lookup, leaves the executing
/// frame's operand stack unread.
/// </summary>
/// <remarks>
/// Untraced frames run on the native stack slab only when the machine's provider declares this; other providers keep
/// managed stack backing, so a lookup that inspects <see cref="VmState{TGasPolicy}"/> stack words stays valid.
/// A lookup must return the verdict of every provider, cache, policy, header finder or block tree it calls, and a type that can be subclassed
/// must return <see langword="true"/> only for its exact type, because a subclass can re-implement the lookup.
/// </remarks>
internal interface IStackIndependentBlockhashLookup
{
    /// <summary>Whether this lookup, including every dependency it calls, never reads the executing frame's operand stack.</summary>
    bool IsStackIndependent { get; }

    /// <summary>Whether <paramref name="lookup"/> declares that it leaves the operand stack unread.</summary>
    static bool Declares(object? lookup) => lookup is IStackIndependentBlockhashLookup { IsStackIndependent: true };
}
