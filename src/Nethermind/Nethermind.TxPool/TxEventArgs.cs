// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.TxPool
{
    /// <remarks>A struct so raising a pool event per transaction allocates nothing.</remarks>
    public readonly struct TxEventArgs(Transaction transaction, ShardBlobNetworkWrapper? networkWrapper)
    {
        public TxEventArgs(Transaction transaction) : this(transaction, null) { }

        public Transaction Transaction { get; } = transaction;

        /// <summary>True when this admission or eviction only changes the end of a sender's nonce queue.</summary>
        public bool ChangesOnlySenderTail { get; init; }

        /// <summary>The blob sidecar the transaction was admitted with; set only for <see cref="ITxPool.NewPending"/>.</summary>
        public ShardBlobNetworkWrapper? NetworkWrapper { get; } = networkWrapper;
    }
}
