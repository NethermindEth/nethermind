// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.ForkChoice;

/// <summary>The fork-choice store as work queued on the beacon sync worker sees it. Not thread-safe: use it only on that worker.</summary>
/// <remarks>Its operations are the spec's fork-choice handlers, the same ones block import applies; the rules of a gossip topic belong to the topic's handler.</remarks>
public interface IForkChoiceState
{
    /// <summary>The slot of the last tick fork choice applied.</summary>
    ulong CurrentSlot { get; }

    /// <summary>Returns the slot of <paramref name="blockRoot"/>, or <c>null</c> when fork choice does not hold the block.</summary>
    ulong? GetBlockSlot(Hash256 blockRoot);

    /// <summary>Whether the finalized checkpoint is <paramref name="blockRoot"/> or an ancestor of it.</summary>
    bool DescendsFromFinalized(Hash256 blockRoot);

    /// <summary>Whether the payload of the Gloas block <paramref name="blockRoot"/> is verified as valid, was invalidated, or is neither yet.</summary>
    ExecutionStatus GetGloasPayloadStatus(Hash256 blockRoot);

    /// <summary>Returns the head last computed, without computing it.</summary>
    /// <exception cref="ForkChoiceException">No head is cached.</exception>
    Hash256 GetCachedHeadRoot();

    /// <summary>Returns the cached head's held state without computing the head or replaying blocks.</summary>
    /// <exception cref="ForkChoiceException">No head is cached or its state is not held.</exception>
    ForkedBeaconState GetHeldHeadState();

    /// <summary>Returns the justified block's held state without replaying blocks.</summary>
    /// <exception cref="ForkChoiceException">The state is not held.</exception>
    ForkedBeaconState GetHeldJustifiedState();

    /// <summary>Returns the post-state of <paramref name="blockRoot"/> without replaying blocks.</summary>
    /// <exception cref="ForkChoiceException">The block is unknown or its state is not held.</exception>
    ForkedBeaconState GetHeldBlockState(Hash256 blockRoot);

    /// <summary>Returns the checkpoint state of the cached head's own chain at the epoch of <paramref name="target"/>, without replaying blocks.</summary>
    /// <param name="hasTargetShuffling">Whether <paramref name="target"/> has the same committees, so the state checks a vote for it as the target's own state does.</param>
    /// <exception cref="ForkChoiceException">No head is cached, the state cannot be built from a held one, or <paramref name="target"/> is an ancestor of the head with another shuffling.</exception>
    ForkedBeaconState GetHeldHeadCheckpointState(CheckpointRef target, out bool hasTargetShuffling);

    /// <summary>Whether <see cref="OnAttestation(Attestation, bool, bool)"/> needs to build no state for a vote with the target <paramref name="checkpoint"/>.</summary>
    bool IsCheckpointStateHeld(CheckpointRef checkpoint);

    /// <summary>The spec's <c>validate_on_attestation</c>, apart from the Gloas payload status rules.</summary>
    /// <param name="isFromBlock">Whether the attestation came in a block body, which skips the wall-clock recency checks.</param>
    /// <exception cref="ForkChoiceException">The attestation violates a rule.</exception>
    void ValidateAttestation(AttestationData data, bool isFromBlock);

    /// <summary>
    /// The spec's <c>on_attestation</c>: validates the attestation against the store, indexes and
    /// verifies it against the target checkpoint state, and records the LMD votes — queueing
    /// current-slot attestations until the next tick.
    /// </summary>
    /// <remarks>
    /// The committees and the signature domain come from the target checkpoint state, whose fork is
    /// that of the target epoch rather than of the container: a Gloas block's body can carry a vote
    /// targeting a Fulu epoch, and a checkpoint rooted in a Fulu block can be a Gloas state.
    /// </remarks>
    /// <param name="isFromBlock">Whether the attestation came in a block body, which skips the wall-clock recency checks.</param>
    /// <param name="verifySignature">Skippable for attestations whose aggregate signature was already verified against a state with the target's committees.</param>
    /// <exception cref="ForkChoiceException">The attestation violates a <c>validate_on_attestation</c> rule or its signature is invalid.</exception>
    /// <exception cref="BeaconStateException">The attestation's bitfields are inconsistent with the target state's committees.</exception>
    void OnAttestation(Attestation attestation, bool isFromBlock, bool verifySignature);

    /// <inheritdoc cref="OnAttestation(Attestation, bool, bool)"/>
    /// <remarks>The Gloas <c>is_valid_indexed_attestation</c> bound on the attesting indices applies before any signature is aggregated, even against a Fulu target state.</remarks>
    void OnAttestation(AttestationGloas attestation, bool isFromBlock, bool verifySignature);

    /// <summary>
    /// The spec's <c>on_attester_slashing</c>: verifies both indexed attestations against the
    /// justified state and their slashability, then discounts the equivocating validators from all
    /// future head computations.
    /// </summary>
    /// <remarks>The justified state is the justified block's own post-state, of that block's fork whichever container carried the slashing.</remarks>
    /// <param name="verifySignatures">Skippable for slashings whose signatures were already verified by the state transition.</param>
    /// <exception cref="ForkChoiceException">The slashing violates an <c>on_attester_slashing</c> assertion.</exception>
    void OnAttesterSlashing(AttesterSlashing slashing, bool verifySignatures);

    /// <inheritdoc cref="OnAttesterSlashing(AttesterSlashing, bool)"/>
    /// <remarks>
    /// The Gloas <c>is_valid_indexed_attestation</c> bound on the attesting indices, which the container's
    /// progressive list no longer carries, is enforced for both attestations before any signature is
    /// aggregated, whichever fork the justified state is; the signature domain stays that state's own.
    /// </remarks>
    void OnAttesterSlashing(AttesterSlashingGloas slashing, bool verifySignatures);
}
