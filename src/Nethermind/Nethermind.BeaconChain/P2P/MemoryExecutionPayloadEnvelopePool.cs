// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P;

/// <summary>The most recently added verified execution payload envelopes, held in memory only; it serves no range, as it follows no chain.</summary>
/// <param name="config">The most envelopes held.</param>
public sealed class MemoryExecutionPayloadEnvelopePool(IBeaconChainConfig config) : IExecutionPayloadEnvelopePool
{
    private readonly LruCache<Hash256, SignedExecutionPayloadEnvelope> _byRoot = new(config.ExecutionPayloadEnvelopePoolCapacity, "execution payload envelopes");

    /// <inheritdoc/>
    public void Add(Hash256 blockRoot, SignedExecutionPayloadEnvelope envelope)
    {
        _ = BeaconChainStore.GetExecutionPayloadEnvelopeSlot(blockRoot, envelope);
        _byRoot.Set(blockRoot, envelope);
    }

    public bool TryGet(Hash256 blockRoot, out SignedExecutionPayloadEnvelope? envelope) => _byRoot.TryGet(blockRoot, out envelope);

    public IEnumerable<SignedExecutionPayloadEnvelope> GetCanonical(ulong startSlot, ulong count) => [];
}
