// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using NUnit.Framework;

namespace Nethermind.PQ.Test;

/// <summary>What a test run covers, set by an environment variable.</summary>
internal static class TestOptions
{
    /// <summary>Skips the checks that take more than a few seconds, unless NETHERMIND_PQ_FULL_TESTS is 1.</summary>
    internal static bool Quick { get; } = Environment.GetEnvironmentVariable("NETHERMIND_PQ_FULL_TESTS") != "1";

    internal static void RequireFullRun()
    {
        if (Quick) Assert.Ignore("Takes long. Set NETHERMIND_PQ_FULL_TESTS=1 to run it.");
    }
}
