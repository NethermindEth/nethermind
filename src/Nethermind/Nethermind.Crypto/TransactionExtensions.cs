// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Crypto
{
    public static class TransactionExtensions
    {
        private static readonly TxDecoder _txDecoder = TxDecoder.Instance;

        public static Hash256 CalculateHash(this Transaction transaction)
            => transaction.Type == TxType.FrameTx && FrameTxSszHash.IsEnabled
                ? new Hash256(FrameTxSszHash.ComputeTxHash(transaction))
                : _txDecoder.ComputeHash(transaction, RlpBehaviors.SkipTypedWrapping);
    }
}
