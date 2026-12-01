// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Consensus.Processing;

/// <summary>A background sender recovery that sizes itself to the block processing it runs ahead of.</summary>
internal interface ISenderRecoveryPacing
{
    /// <summary>
    /// Hands half of the recovery's workers to warming and execution, and keeps the rest ahead of
    /// <paramref name="processing"/>: when execution catches up, the recovery takes every core again.
    /// </summary>
    void Follow(IBlockProcessingProgress processing);
}
