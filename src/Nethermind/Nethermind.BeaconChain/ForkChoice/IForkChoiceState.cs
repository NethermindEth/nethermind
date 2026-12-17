// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.ForkChoice;

/// <summary>The fork-choice store as work queued on the beacon sync worker sees it. Not thread-safe: use it only on that worker.</summary>
/// <remarks>Its operations are the spec's fork-choice handlers, the same ones block import applies; the rules of a gossip topic belong to the topic's handler.</remarks>
public interface IForkChoiceState
{
    /// <summary>Returns the cached head's held state without computing the head or replaying blocks.</summary>
    /// <exception cref="ForkChoiceException">No head is cached or its state is not held.</exception>
    ForkedBeaconState GetHeldHeadState();

    /// <summary>Returns the justified block's held state without replaying blocks.</summary>
    /// <exception cref="ForkChoiceException">The state is not held.</exception>
    ForkedBeaconState GetHeldJustifiedState();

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
