// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// Allocation pins measured over several passes: the runtime allocates on the test's thread once in a while (a tiered
/// compilation, a timer), while code that allocates on every read does so in every pass.
/// </summary>
internal static class AllocationWindows
{
    /// <summary>The fewest bytes one call of <paramref name="pass"/> allocated on this thread, over up to five calls, stopping at the first below <paramref name="below"/>.</summary>
    public static long Fewest(Action pass, long below = 1)
    {
        long fewest = long.MaxValue;
        for (int window = 0; window < 5 && fewest >= below; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            pass();
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return fewest;
    }
}
