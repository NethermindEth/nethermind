// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Eez.Follower;

namespace Nethermind.Eez.Sequencer;

/// <summary>
/// Produces the rollup's blocks on its spec's schedule. Implementations build on the common <see cref="ISequencedBlocks"/>,
/// <see cref="SequencerSettlement"/> and streaming attesters.
/// </summary>
public interface IEezSequencer
{
    /// <summary>Does whatever is due now, given the latest L1 block the follower saw.</summary>
    /// <returns>When it next has something to do.</returns>
    Task<DateTimeOffset> Advance(FollowerHeads heads, EezL1Block? latestL1, CancellationToken token);
}
