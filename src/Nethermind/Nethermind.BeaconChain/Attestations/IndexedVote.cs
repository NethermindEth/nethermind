// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>An indexed attestation of either fork's container, checked by the rules of the state it is verified against.</summary>
public readonly record struct IndexedVote(ulong[] AttestingIndices, AttestationData Data, BlsSignature Signature)
{
    public IndexedVote(IndexedAttestation attestation) : this(attestation.AttestingIndices!, attestation.Data!, attestation.Signature) { }

    public IndexedVote(IndexedAttestationGloas attestation) : this(attestation.AttestingIndices!, attestation.Data!, attestation.Signature) { }

    /// <summary>The spec's <c>get_indexed_attestation</c> in the fork of <paramref name="state"/>.</summary>
    /// <param name="committees">The committees of the attestation's epoch in <paramref name="state"/>.</param>
    /// <exception cref="BeaconStateException">The bitfields are inconsistent with <paramref name="committees"/>.</exception>
    public static IndexedVote FromCommittees(ForkedBeaconState state, CommitteeCache committees, AttestationData data, BitArray aggregationBits, BitArray committeeBits, BlsSignature signature) => new(
        state switch
        {
            ForkedBeaconState.OfFulu fulu => fulu.State.GetAttestingIndices(
                new Attestation { AggregationBits = aggregationBits, Data = data, Signature = signature, CommitteeBits = committeeBits }, committees),
            ForkedBeaconState.OfGloas gloas => gloas.State.GetAttestingIndices(
                new AttestationGloas { AggregationBits = aggregationBits, Data = data, Signature = signature, CommitteeBits = committeeBits }, committees),
            _ => throw new NotSupportedException($"Unhandled state {state.GetType().Name}"),
        },
        data,
        signature);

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
