// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Network.P2P.Subprotocols.Snap.Messages;
using Nethermind.State.Snap;

namespace Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages
{
    public class AccountRangeMessage : SnapMessageBase
    {
        public override int PacketType => Snap1MessageCode.AccountRange;

        /// <summary>
        /// List of consecutive accounts from the trie
        /// </summary>
        public IOwnedReadOnlyList<PathWithAccount> PathsWithAccounts { get; set; } = IOwnedReadOnlyList<PathWithAccount>.Empty;

        /// <summary>
        /// List of trie nodes proving the account range
        /// </summary>
        public IByteArrayList Proofs { get; set; } = EmptyByteArrayList.Instance;

        public override void Dispose()
        {
            base.Dispose();
            PathsWithAccounts.Dispose();
            Proofs.Dispose();
        }
    }
}
