// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using System.Collections.Generic;

namespace Nethermind.Xdc;

/// <summary>Decides whether a verified vote or timeout from a peer is forwarded to the other peers.</summary>
/// <remarks>
/// A signer can produce any number of valid signatures over the same message, each with its own hash, so deduplicating
/// by hash alone does not bound what one signer gets forwarded. Mirrors <c>relaySeen</c> of XinFinOrg/XDPoSChain, but
/// also covers recent past rounds, whose votes are still forwarded here to help lagging peers.
/// </remarks>
internal sealed class RelayFilter
{
    /// <summary>How far a message's round may be from the current round, in either direction, to be forwarded.</summary>
    internal const ulong MaxRoundDistance = 10;

    private readonly Dictionary<(ulong Round, Address Signer, ulong Scope), ValueHash256> _forwarded = [];
    private readonly McsLock _lock = new();
    private ulong _oldestRound;

    /// <summary>Admits the first message of a signer for a round and scope, and that same message again.</summary>
    /// <param name="currentRound">The round this node is in.</param>
    /// <param name="round">The round of the message.</param>
    /// <param name="signer">The recovered signer of the message.</param>
    /// <param name="scope">Separates messages a signer may legitimately send in one round, such as timeouts for different gap numbers.</param>
    /// <param name="hash">The hash of the message, including its signature.</param>
    public bool TryAdmit(ulong currentRound, ulong round, Address signer, ulong scope, in ValueHash256 hash)
    {
        using McsLock.Disposable lockRelease = _lock.Acquire();

        ForgetRoundsBefore(currentRound.SaturatingSub(MaxRoundDistance));
        if (round < _oldestRound || round.SaturatingSub(currentRound) > MaxRoundDistance)
            return false;

        return _forwarded.TryAdd((round, signer, scope), hash) || _forwarded[(round, signer, scope)] == hash;
    }

    private void ForgetRoundsBefore(ulong oldestRound)
    {
        if (oldestRound <= _oldestRound)
            return;

        _oldestRound = oldestRound;
        foreach ((ulong Round, Address Signer, ulong Scope) key in _forwarded.Keys)
        {
            if (key.Round < oldestRound) _forwarded.Remove(key);
        }
    }
}
