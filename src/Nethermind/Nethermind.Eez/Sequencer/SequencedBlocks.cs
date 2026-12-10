// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;

namespace Nethermind.Eez.Sequencer;

/// <summary>Produces the sequencer's blocks and commits them as the head.</summary>
public interface ISequencedBlocks
{
    /// <exception cref="EezSequencerException">The node cannot produce a block on <paramref name="parent"/>.</exception>
    Task<BlockHeader> Live(BlockHeader parent, FollowerHeads heads, CancellationToken token);

    /// <summary>The Sync block <paramref name="sync"/> on <paramref name="parent"/>, executed as followers derive it.</summary>
    Task<BlockHeader> Sync(BlockHeader parent, DerivedBlock sync, FollowerHeads heads);
}

/// <summary>Produces each Live block with the node's block producer and commits every block through <paramref name="committer"/>.</summary>
public sealed class SequencedBlocks(LiveBlockProducer live, SequencedBlockCommitter committer) : ISequencedBlocks
{
    public async Task<BlockHeader> Live(BlockHeader parent, FollowerHeads heads, CancellationToken token)
    {
        Block block = live.Produce(parent, token) ?? throw new EezSequencerException($"The node did not produce a block on {parent.ToString(BlockHeader.Format.Short)}.");
        await committer.Commit(parent, block, heads);
        return block.Header;
    }

    public Task<BlockHeader> Sync(BlockHeader parent, DerivedBlock sync, FollowerHeads heads) => committer.Sync(parent, sync, heads);
}
