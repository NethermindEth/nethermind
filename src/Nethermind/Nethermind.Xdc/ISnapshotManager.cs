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
    Snapshot? GetSnapshotByGapNumber(ulong gapNumber);
    Snapshot? GetSnapshotByBlockNumber(ulong blockNumber, IXdcReleaseSpec spec);
    /// <summary>Checks for a stored snapshot without trying to recover it from state.</summary>
    bool HasSnapshot(Hash256 headerHash);
    Snapshot CreateInitialSnapshot(ulong number, Hash256 hash, Address[] genesisMasterNodes);
    void StoreSnapshot(Snapshot snapshot);
}
