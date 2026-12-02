// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;

namespace Nethermind.Db.LogIndex;

/// <summary>
/// An ascending <see cref="IEnumerator{T}"/> of <see cref="int"/> values that can seek directly to a target value.
/// </summary>
public interface ISeekableIntEnumerator : IEnumerator<int>
{
    /// <summary>
    /// Advances the enumerator to the first element greater than or equal to <paramref name="target"/>.
    /// </summary>
    /// <param name="target">The minimum value to position at.</param>
    /// <returns>
    /// <see langword="true"/> if positioned at an element greater than or equal to <paramref name="target"/>;
    /// <see langword="false"/> if no such element remains.
    /// </returns>
    /// <remarks>
    /// May be called before the first <see cref="System.Collections.IEnumerator.MoveNext"/> or mid-iteration.
    /// When already positioned on a valid element greater than or equal to <paramref name="target"/>, stays at
    /// that element and returns <see langword="true"/>. Once exhausted or disposed, returns <see langword="false"/>.
    /// </remarks>
    bool SkipTo(int target);
}
