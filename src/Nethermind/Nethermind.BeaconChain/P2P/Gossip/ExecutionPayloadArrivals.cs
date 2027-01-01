// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>When the first valid execution payload envelope of each recent block reached this node, which a payload attestation votes on.</summary>
/// <remarks>
/// An envelope is received on the network thread but verified later by the import worker, so its receipt is kept with the envelope and
/// counts only once <see cref="RecordVerified"/> is called: a forged envelope makes no payload present, and a busy worker makes none late.
/// Thread safety: every member may be called from any thread; <see cref="RecordVerified"/> from one at a time.
/// </remarks>
public sealed class ExecutionPayloadArrivals(SlotClock slotClock)
{
    private const int MaxBlocks = 128;

    private readonly ConditionalWeakTable<SignedExecutionPayloadEnvelope, StrongBox<long>> _received = [];
    private readonly LruCache<Hash256, long> _verified = new(MaxBlocks, "beacon execution payload arrivals");

    /// <summary>Records that <paramref name="envelope"/> reached this node now, before it is verified.</summary>
    public void RecordReceived(SignedExecutionPayloadEnvelope envelope) => _received.AddOrUpdate(envelope, new StrongBox<long>(slotClock.UnixMilliseconds));

    /// <summary>Records that <paramref name="envelope"/> passed its gossip checks, its signature included; one never recorded as received counts from now.</summary>
    public void RecordVerified(SignedExecutionPayloadEnvelope envelope)
    {
        Hash256 blockRoot = envelope.Message!.BeaconBlockRoot!;
        long arrivedAt = _received.TryGetValue(envelope, out StrongBox<long>? received) ? received.Value : slotClock.UnixMilliseconds;
        if (!_verified.TryGet(blockRoot, out long earliest) || arrivedAt < earliest) _verified.Set(blockRoot, arrivedAt);
    }

    /// <summary>Whether a valid envelope for <paramref name="blockRoot"/> arrived before <paramref name="unixMilliseconds"/>.</summary>
    public bool ArrivedBefore(Hash256 blockRoot, long unixMilliseconds) => _verified.TryGet(blockRoot, out long arrivedAt) && arrivedAt < unixMilliseconds;
}
