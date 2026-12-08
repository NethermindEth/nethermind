// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// Allocation pins measured over windows: a pass of the same reads is measured up to five times, and the fewest bytes
/// the thread allocated in one pass are returned. The runtime can allocate on the test's thread once in a while (a
/// tiered compilation, a timer), which lands in one window; code that allocates on every read allocates in every
/// window, so the fewest bytes still show it.
/// </summary>
internal static class AllocationWindows
{
    /// <summary>
    /// The fewest bytes the current thread allocated in one call of <paramref name="pass"/>, over up to five calls,
    /// stopping at the first call that allocated fewer than <paramref name="below"/> bytes.
    /// </summary>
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
