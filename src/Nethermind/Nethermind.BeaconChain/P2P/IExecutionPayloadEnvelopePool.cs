// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Verified Gloas execution payload envelopes, serving <c>ExecutionPayloadEnvelopesByRange</c>/<c>ByRoot</c>.</summary>
/// <remarks>Only envelopes that passed every check, their signature included, may be added: both protocols serve what it holds.</remarks>
public interface IExecutionPayloadEnvelopePool
{
    /// <exception cref="ArgumentException">The envelope has no payload or names a beacon block other than <paramref name="blockRoot"/>.</exception>
    void Add(Hash256 blockRoot, SignedExecutionPayloadEnvelope envelope);

    bool TryGet(Hash256 blockRoot, out SignedExecutionPayloadEnvelope? envelope);

    /// <summary>The held envelopes of the chain ending at the current head whose block slot is in <c>[startSlot, startSlot + count)</c>, in slot order.</summary>
    IEnumerable<SignedExecutionPayloadEnvelope> GetCanonical(ulong startSlot, ulong count);
}
