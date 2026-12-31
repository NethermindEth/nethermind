// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using static Nethermind.Core.Caching.SeqlockHeader;

namespace Nethermind.Core.Caching;

public sealed partial class AssociativeKeyCache<TKey>
{
    /// <remarks>
    /// Compares all eight contiguous tickers in the set against <paramref name="ticker"/>. Skipping a refresh avoids
    /// both the clock read and dirtying the shared ticker cache line, and preserves access order within a single tick.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static partial void CheckNewestInSet(ref long setTickers, int way, long ticker, ref bool newest)
        => newest = IsNewestInSet(ref setTickers, way, ticker);
}
