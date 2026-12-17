// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>An indexed attestation of either fork's container, checked by the rules of the state it is verified against.</summary>
public readonly record struct IndexedVote(ulong[] AttestingIndices, AttestationData Data, BlsSignature Signature)
{
    public IndexedVote(IndexedAttestation attestation) : this(attestation.AttestingIndices!, attestation.Data!, attestation.Signature) { }

    public IndexedVote(IndexedAttestationGloas attestation) : this(attestation.AttestingIndices!, attestation.Data!, attestation.Signature) { }

    /// <summary>The spec's <c>is_valid_indexed_attestation</c> in the fork of <paramref name="state"/>.</summary>
    /// <param name="deferral">Defers the signature to a batch; <c>null</c> verifies it now.</param>
    public bool IsValid(ForkedBeaconState state, PubkeyCache pubkeys, bool verifySignature, BlockSignatureBatch.Deferral? deferral) => state switch
    {
        ForkedBeaconState.OfFulu fulu => BlockProcessing.IsValidIndexedAttestation(
            fulu.State,
            new IndexedAttestation { AttestingIndices = AttestingIndices, Data = Data, Signature = Signature },
            pubkeys,
            verifySignature,
            deferral),
        ForkedBeaconState.OfGloas gloas => GloasBlockProcessing.IsValidIndexedAttestation(
            gloas.State,
            new IndexedAttestationGloas { AttestingIndices = AttestingIndices, Data = Data, Signature = Signature },
            pubkeys,
            verifySignature,
            deferral),
        _ => throw new NotSupportedException($"Unhandled state {state.GetType().Name}"),
    };
}
