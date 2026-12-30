// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;

namespace Nethermind.Eez.Compose;

/// <summary>
/// Asks the sequencer's composers for each Live and Future block, and builds it from the node's own pool when none gives one,
/// so the chain keeps its cadence.
/// </summary>
/// <remarks>
/// A block given less than <see cref="MinTicketTime"/> by the Sync trigger is built at once, as no composer could answer in that
/// time. A fallback is logged at ERROR once <c>fallbacksLoggedAsError</c> blocks in a row, counted from the first fallback after
/// a composer joined, got none: the blocks a starting sequencer builds while its composers connect stay WARNs.
/// </remarks>
internal sealed class ComposedLiveBlocks(ComposeHub composers, ILiveBlockSource own, uint fallbacksLoggedAsError, ILogManager logManager) : ILiveBlockSource
{
    /// <summary>The least time a ticket is given.</summary>
    public static readonly TimeSpan MinTicketTime = TimeSpan.FromMilliseconds(100);

    private readonly ILogger _logger = logManager.GetClassLogger<ComposedLiveBlocks>();
    private uint _fallbacksInARow;
    private bool _countingSinceJoin;

    public async Task<Block?> Produce(BlockHeader parent, BlockAsk ask, CancellationToken token)
    {
        string kind = ask.Future ? "Future" : "Live";
        if (ask.Within is { } given && given < MinTicketTime)
        {
            Block? built = await own.Produce(parent, ask, token);
            if (built is not null && _logger.IsInfo)
            {
                _logger.Info($"The Sync trigger left the {kind} block {built.ToString(Block.Format.Short)} {given.TotalMilliseconds} ms, too little for a ticket; " +
                    "built it from the pool.");
            }

            return built;
        }

        (Block? composed, string reason) = await composers.Build(parent, ask, token);
        if (composed is not null)
        {
            _fallbacksInARow = 0;
            return composed;
        }

        Block? fallback = await own.Produce(parent, ask, token);
        uint inARow = CountFallback();
        if (fallback is not null)
        {
            string message = $"No {kind} block from a composer: {reason}; built block {fallback.ToString(Block.Format.Short)} from the pool with " +
                $"{fallback.Transactions.Length} transactions, {inARow} in a row.";
            if (inARow >= fallbacksLoggedAsError && _countingSinceJoin)
            {
                if (_logger.IsError) _logger.Error(message);
            }
            else if (_logger.IsWarn) _logger.Warn(message);
        }

        return fallback;
    }

    /// <summary>Counts one more fallback and returns the fallbacks in a row; the first after a composer joined starts the count again.</summary>
    private uint CountFallback()
    {
        if (composers.ComposerHasJoined && !_countingSinceJoin)
        {
            _countingSinceJoin = true;
            _fallbacksInARow = 0;
        }

        return ++_fallbacksInARow;
    }
}
