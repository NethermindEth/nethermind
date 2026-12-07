// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The fork-choice view a gossiped header's parent and finalized ancestry are checked against.</summary>
public interface IGossipForkChoiceView
{
    /// <summary>The latest published snapshot, or <c>null</c> before one is.</summary>
    ForkChoiceSnapshot? Current { get; }

    /// <summary>Whether a header's parent and finalized ancestry are checked against <see cref="Current"/>; when not, both rules pass unchecked.</summary>
    bool ChecksAncestry { get; }
}
