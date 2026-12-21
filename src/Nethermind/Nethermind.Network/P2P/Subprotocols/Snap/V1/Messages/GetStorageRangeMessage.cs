// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Network.P2P.Subprotocols.Snap.Messages;
using Nethermind.State.Snap;

namespace Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages
{
    public class GetStorageRangeMessage : SnapMessageBase
    {
        public override int PacketType => Snap1MessageCode.GetStorageRanges;

        public StorageRange StorageRange { get; set; } = new();

        /// <summary>
        /// Soft limit at which to stop returning data
        /// </summary>
        public long ResponseBytes { get; set; }

        public override void Dispose()
        {
            base.Dispose();
            StorageRange.Dispose();
        }
    }
}
