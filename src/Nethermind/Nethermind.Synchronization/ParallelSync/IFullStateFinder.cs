// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Synchronization.ParallelSync;

public interface IFullStateFinder
{
    ulong FindBestFullState();

    /// <summary>Records that state sync has written the full state of block <paramref name="blockNumber"/>.</summary>
    /// <remarks>
    /// Verifying the synced state can take long enough for the best header to move further past the pivot than a finder
    /// searches back from it. A finder that reads the persisted state directly does not need this.
    /// </remarks>
    void OnStateSynced(ulong blockNumber) { }
}
