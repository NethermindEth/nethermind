// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Core
{
    public partial class Transaction
    {
        /// <inheritdoc cref="CalculateHashSynchronized"/>
        /// <remarks>Two threads can race to hash the same transaction, so the memoization is guarded.</remarks>
        private partial Hash256 CalculateHashSynchronized()
        {
            lock (this)
            {
                return ComputeAndMemoizeHash();
            }
        }

        private partial bool TryGetUnownedPreHashSynchronized(ref byte[]? sharedSource, out ArraySegment<byte> preHash, out Hash256? hash)
        {
            lock (this)
            {
                return TryGetUnownedPreHashCore(ref sharedSource, out preHash, out hash);
            }
        }
    }
}
