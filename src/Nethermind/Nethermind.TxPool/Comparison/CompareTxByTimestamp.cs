// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;

namespace Nethermind.TxPool.Comparison
{
    /// <summary>
    /// Default ordering by <see cref="MempoolTransaction.Timestamp"/> asc
    /// </summary>
    public class CompareTxByTimestamp : IComparer<MempoolTransaction?>
    {
        public static readonly CompareTxByTimestamp Instance = new();

        private CompareTxByTimestamp() { }

        public int Compare(MempoolTransaction? newTx, MempoolTransaction? oldTx)
        {
            if (ReferenceEquals(newTx, oldTx)) return TxComparisonResult.NotDecided;
            if (oldTx is null) return TxComparisonResult.KeepOld;
            if (newTx is null) return TxComparisonResult.TakeNew;

            return newTx.Timestamp.CompareTo(oldTx.Timestamp);
        }
    }
}
