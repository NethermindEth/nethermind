// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Checks a gossiped header's ancestry against the fork-choice snapshot the import worker last published.</summary>
public sealed class SnapshotForkChoiceView(ForkChoiceSnapshotHolder snapshots) : IGossipForkChoiceView
{
    public ForkChoiceSnapshot? Current => snapshots.Current;

    public bool ChecksAncestry => true;
}
