// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm;

/// <summary>Declares whether an <see cref="IBlockhashProvider"/> lookup leaves the executing frame's operand stack unread.</summary>
/// <remarks>
/// Untraced frames run on the native stack slab only when the machine's provider declares this; other providers keep
/// managed stack backing, so a lookup that inspects <see cref="VmState{TGasPolicy}"/> stack words stays valid.
/// A decorator must return the verdict of the provider it wraps, and a type that can be subclassed must return
/// <see langword="true"/> only for its exact type, because a subclass can re-implement <see cref="IBlockhashProvider"/>.
/// </remarks>
internal interface IStackIndependentBlockhashProvider
{
    /// <summary>Whether lookups, including those of any wrapped provider, never read the executing frame's operand stack.</summary>
    bool IsStackIndependent { get; }
}
