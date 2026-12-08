// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using G1Affine = Nethermind.Crypto.Bls.P1Affine;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Verifies a header's proposer signature against the validator key cache.</summary>
/// <remarks>
/// Only the finalized registry prefix identifies the same proposer on every branch. The domain is the fork version scheduled for the
/// header's epoch, which is what <c>get_domain</c> on the head state returns for it.
/// </remarks>
public sealed class PubkeyProposerSignatureCheck(BeaconChainSpec spec, PubkeyCache pubkeys) : IProposerSignatureCheck
{
    public HeaderSignature Verify(BeaconBlockHeader header, Hash256 blockRoot, BlsSignature signature)
    {
        try
        {
            if (header.ProposerIndex >= (ulong)pubkeys.FinalizedCount)
            {
                return HeaderSignature.UnknownProposer;
            }

            Hash256 domain = Domains.ComputeDomain(DomainType.BeaconProposer, spec.VersionForEpoch(spec.GetEpoch(header.Slot)), spec.GenesisValidatorsRoot);
            return pubkeys.TryGetValidPublicKey((int)header.ProposerIndex, out G1Affine key)
                && pubkeys.SignatureVerifier.Verify(key, signature.Bytes, Domains.ComputeSigningRoot(blockRoot, domain).Bytes)
                ? HeaderSignature.Valid
                : HeaderSignature.Invalid;
        }
        catch (ArgumentOutOfRangeException)
        {
            // The import worker replaced the key buffer between the count read and the key read.
            return HeaderSignature.UnknownProposer;
        }
    }
}
