// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// A sorted store that buffers writes its range reads see only after they make them readable, which costs more than a
/// probe of a range is worth.
/// </summary>
/// <remarks>
/// A probe, which only asks whether a range holds a key, reports a range as not empty when <see cref="MayBuffer"/> is
/// true, without reading it. That answer is safe for the probes of the snap boundary cleanup: a range wrongly taken as
/// not empty only costs the cleanup a walk that deletes nothing.
/// </remarks>
internal interface IBufferedRangeProbe
{
    /// <summary>Whether a buffered write may hold a key in [<paramref name="firstKey"/>, <paramref name="lastKey"/>).</summary>
    bool MayBuffer(ReadOnlySpan<byte> firstKey, ReadOnlySpan<byte> lastKey);
}
