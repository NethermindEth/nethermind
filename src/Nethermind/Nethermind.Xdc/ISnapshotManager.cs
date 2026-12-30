// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;

namespace Nethermind.Xdc;

public interface ISnapshotManager : IDisposable
{
    static bool IsTimeForSnapshot(ulong blockNumber, IXdcReleaseSpec spec)
    {
        if (blockNumber == spec.SwitchBlock)
            return true;
        return blockNumber % spec.EpochLength == spec.EpochLength - spec.Gap;
    }

    /// <summary>Checks that a gap number named by a peer can belong to a message sent near the head.</summary>
    /// <remarks>
    /// The gap number selects the snapshot a message is verified against, before its signatures are checked, so it is
    /// bounded first. A message for a block near the head is backed by a gap block at most two epochs and a gap below
    /// it, which three epochs cover; 0 is the gap of an epoch that starts within the first gap of the chain.
    /// Mirrors XinFinOrg/XDPoSChain#2921 and XinFinOrg/XDPoSChain#3139.
    /// </remarks>
    static bool IsPlausibleGapNumber(ulong gapNumber, ulong headNumber, IXdcReleaseSpec spec)
    {
        ulong distance = gapNumber > headNumber ? gapNumber - headNumber : headNumber - gapNumber;
        return distance <= 3 * spec.EpochLength && (gapNumber == 0 || IsTimeForSnapshot(gapNumber, spec));
    }

    Snapshot? GetSnapshotByGapNumber(ulong gapNumber);
    Snapshot? GetSnapshotByBlockNumber(ulong blockNumber, IXdcReleaseSpec spec);
    /// <summary>Checks for a stored snapshot without trying to recover it from state.</summary>
    bool HasSnapshot(Hash256 headerHash);
    Snapshot CreateInitialSnapshot(ulong number, Hash256 hash, Address[] genesisMasterNodes);
    void StoreSnapshot(Snapshot snapshot);
}
