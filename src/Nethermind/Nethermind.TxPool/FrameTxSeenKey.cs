// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;

namespace Nethermind.TxPool;

/// <summary>The key the pool remembers an EIP-8141 transaction carrying segregated proofs by until the next block.</summary>
/// <remarks>Its hash does not commit to its segregated proofs, so a copy rejected for a bad proof is remembered by its
/// inline hash, leaving a copy with another proof to be judged on its own.</remarks>
internal static class FrameTxSeenKey
{
    /// <summary>The inline hash of a transaction carrying its segregated proofs, and its hash otherwise.</summary>
    public static ValueHash256 Of(MempoolTransaction tx) =>
        tx.SupportsFrames && FrameTxValidation.HasSegregatedProof(tx.Transaction) && !FrameTxValidation.HasStrippedProof(tx.Transaction)
            ? FrameTxSigHash.ComputeInlineHash(tx.Transaction)
            : tx.Hash!.ValueHash256;

    /// <summary>Whether a transaction remembered by its inline hash is also to be remembered by its id, its segregated
    /// proofs having decided nothing, so every copy of it, whatever its proofs, fares alike.</summary>
    /// <remarks>An allow-list: a rejection before any proof was evaluated, or a deferral, which is no verdict and is
    /// remembered by its id as any other transaction's is. Any outcome after proof evaluation stays under the inline hash.</remarks>
    public static bool IsAlsoRememberedByItsId(Transaction tx, AcceptTxResult accepted, scoped in TxFilteringState state) =>
        state.SeenKey != default
        && state.SeenKey != tx.Hash!.ValueHash256
        && accepted != AcceptTxResult.AlreadyKnown
        && (accepted == AcceptTxResult.FrameSimulationDeferred || !state.FrameValidationRan);
}
