// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Checks a block header's proposer signature for gossip validation.</summary>
public interface IProposerSignatureCheck
{
    /// <summary>fulu/p2p-interface.md: the header's proposer index is a known validator and its signature verifies under <c>DOMAIN_BEACON_PROPOSER</c>.</summary>
    HeaderSignature Verify(BeaconBlockHeader header, Hash256 blockRoot, BlsSignature signature);
}

/// <summary>The outcome of <see cref="IProposerSignatureCheck.Verify"/>.</summary>
public enum HeaderSignature
{
    Valid,
    Invalid,
    UnknownProposer,

    /// <summary>No signature rule was applied.</summary>
    Unchecked,
}
