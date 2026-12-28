// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Network.P2P.Subprotocols.Snap.Messages;
using Nethermind.State.Snap;

namespace Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages
{
    public class GetTrieNodesMessage : SnapMessageBase
    {
        public override int PacketType => Snap1MessageCode.GetTrieNodes;

        /// <summary>
        /// Root hash of the account trie to serve
        /// </summary>
        public Hash256 RootHash { get => field ?? throw new InvalidOperationException($"{nameof(RootHash)} is not set."); set; }

        /// <summary>
        /// Trie paths to retrieve the nodes for, grouped by account
        /// </summary>
        public IOwnedReadOnlyList<PathGroup> Paths { get; set; } = IOwnedReadOnlyList<PathGroup>.Empty;

        /// <summary>
        /// Soft limit at which to stop returning data
        /// </summary>
        public long Bytes { get; set; }

        public override void Dispose()
        {
            base.Dispose();
            Paths.Dispose();
        }
    }
}
