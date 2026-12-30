// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Consensus.Processing;

/// <remarks>The guest executes transactions sequentially, so no worker precomputes slice validation.</remarks>
public partial class BlockAccessListManager
{
    private partial void PrepareSlicePrecompute(int txCount)
    {
    }

    private partial void PrecomputeSliceValidation(uint balIndex)
    {
    }

    private partial bool TryTakePrecomputedSlice(uint balIndex) => false;
}
