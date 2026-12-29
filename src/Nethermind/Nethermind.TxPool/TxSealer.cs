// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Crypto;
using Nethermind.Serialization.Rlp;

namespace Nethermind.TxPool
{
    public class TxSealer(ITxSigner txSigner) : ITxSealer
    {
        private readonly ITxSigner _txSigner = txSigner ?? throw new ArgumentNullException(nameof(txSigner));

        public virtual bool TrySeal(Transaction tx, TxHandlingOptions txHandlingOptions)
        {
            bool allowChangeExistingSignature = (txHandlingOptions & TxHandlingOptions.AllowReplacingSignature) == TxHandlingOptions.AllowReplacingSignature;
            // An EIP-8141 frame tx has no top-level ECDSA signature by design, so signing it would only
            // turn an already-signed eth_sendRawTransaction submission into SignFailed.
            if (!tx.SupportsFrames && (tx.Signature is null || allowChangeExistingSignature))
            {
                if (!_txSigner.TrySign(tx)) return false;
            }

            if (tx.Type == TxType.FrameTx)
            {
                if (FrameTxValidation.ProofClaimError(tx.Frames) is not null) return false;
                FrameTxHash.SetHashes(tx);
            }
            else tx.Hash = tx.CalculateHash();
            return true;
        }
    }
}
