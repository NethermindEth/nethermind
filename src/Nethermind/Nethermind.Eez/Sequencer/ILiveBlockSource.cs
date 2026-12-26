// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;

namespace Nethermind.Eez.Sequencer;

/// <summary>Where the sequencer's Live and Future blocks come from.</summary>
public interface ILiveBlockSource
{
    /// <returns>The processed block on <paramref name="parent"/>, not yet the head, or <see langword="null"/> when none was produced.</returns>
    Task<Block?> Produce(BlockHeader parent, BlockAsk ask, CancellationToken token);
}

/// <summary>The block a slot asks for, and the most time it may wait for it from others.</summary>
/// <param name="Future">Whether the block is ahead of the wall clock, so its slot's proof can start before the next L1 block.</param>
/// <param name="Within">The block's share of the time left before its slot's proof must start; <see langword="null"/> for the usual time.</param>
public readonly record struct BlockAsk(bool Future, TimeSpan? Within)
{
    public static BlockAsk Live => default;
}
