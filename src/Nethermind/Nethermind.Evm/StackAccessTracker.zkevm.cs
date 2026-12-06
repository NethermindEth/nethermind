// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Evm;

public partial struct StackAccessTracker
{
    internal sealed partial class TrackingState
    {
        private static EvmObjectPool<TrackingState> _trackerPool => field ??= new(localCapacity: 1);

        // Guest storage cells already carry the hash used by the access journal.
        public bool WarmUpAddress(Address address) => AccessedAddresses.Add(address);

        public bool IsCold(in StorageCell cell) => !AccessedStorageCells.Contains(in cell);

        public bool WarmUp(in StorageCell cell) => AccessedStorageCells.Add(in cell);
    }
}
