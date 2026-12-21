// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Network.P2P.Subprotocols.Snap.Messages;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;

namespace Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages
{
    public class StorageRangeMessage : SnapMessageBase
    {
        public override int PacketType => Snap1MessageCode.StorageRanges;

        /// <summary>
        /// List of list of consecutive slots from the trie (one list per account)
        /// </summary>
        public IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> Slots { get; set; } = IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>>.Empty;

        /// <summary>
        /// List of trie nodes proving the slot range
        /// </summary>
        public IByteArrayList Proofs { get; set; } = EmptyByteArrayList.Instance;

        public override void Dispose()
        {
            base.Dispose();
            // Disposing the ranges releases all slot lists without making a list object for each account.
            if (Slots is EncodedStorageRanges ranges) ranges.Dispose();
            else Slots.DisposeRecursive();
            Proofs.Dispose();
        }
    }
}
