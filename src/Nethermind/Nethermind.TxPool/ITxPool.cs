// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Network.Contract.Messages;

namespace Nethermind.TxPool
{
    /// <summary>Describes the outcome of merging verified blob cells into a pending transaction.</summary>
    public enum BlobCellMergeResult
    {
        /// <summary>The cells were accepted or were already present.</summary>
        Accepted,

        /// <summary>The target transaction is no longer available for merging.</summary>
        TransactionUnavailable,

        /// <summary>The supplied cells or proofs are invalid for the target transaction.</summary>
        InvalidCells,

        /// <summary>The stored proofs could not verify the new cells below the recovery threshold.</summary>
        UnverifiedProofs,

        /// <summary>The incoming cells verified, but recovery of the stored transaction failed.</summary>
        RecoveryFailed,
    }

    public interface ITxPool : IPendingTxsBySender
    {
        int GetPendingTransactionsCount();
        int GetPendingBlobTransactionsCount();
        MempoolTransaction[] GetPendingTransactions();

        public event EventHandler<Block>? TxPoolHeadChanged;

        /// <summary>
        /// Non-blob txs grouped by sender address, sorted by nonce and later tx pool sorting
        /// </summary>
        /// <returns></returns>
        IDictionary<AddressAsKey, MempoolTransaction[]> GetPendingTransactionsBySender(bool filterToReadyTx = false, UInt256 baseFee = default);

        /// <summary>
        /// Non-blob txs grouped by sender address, limited to senders holding a non-frame transaction the next
        /// block could include. Kept buckets come back whole, frame transactions included.
        /// </summary>
        /// <param name="baseFee">Base fee the next block will charge.</param>
        /// <remarks>For a caller that discards EIP-8141 frame transactions anyway: judging a bucket's frames too
        /// costs an EIP-8250 NONCE_MANAGER state read per nonce key they select, and hands back senders holding
        /// nothing such a caller can use.
        /// <para>The default body only approximates that: it falls back to the full readiness filter, so an
        /// implementation that does not override it pays those reads and may return frame-only senders.</para></remarks>
        IDictionary<AddressAsKey, MempoolTransaction[]> GetPendingTransactionsBySenderWithReadyNonFrameTx(UInt256 baseFee) =>
            GetPendingTransactionsBySender(filterToReadyTx: true, baseFee);

        /// <summary>
        /// Blob txs light equivalences grouped by sender address, sorted by nonce and later tx pool sorting
        /// </summary>
        /// <returns></returns>
        IDictionary<AddressAsKey, MempoolTransaction[]> GetPendingLightBlobTransactionsBySender();

        /// <summary>
        /// Blob txs light equivalences grouped by sender, optionally limited to executable sender heads.
        /// </summary>
        IDictionary<AddressAsKey, MempoolTransaction[]> GetPendingLightBlobTransactionsBySender(
            bool filterToReadyTx,
            UInt256 baseFee = default) => GetPendingLightBlobTransactionsBySender();

        MempoolTransaction[] IPendingTxsBySender.GetPendingLightBlobTransactionsBySender(Address address) =>
            GetPendingLightBlobTransactionsBySender().TryGetValue(address, out MempoolTransaction[]? txs) ? txs : [];
        void AddPeer(ITxPoolPeer peer);
        void RemovePeer(PublicKey nodeId);

        /// <summary>Removes the gossip registration owned by this peer connection.</summary>
        void RemovePeer(ITxPoolPeer peer);

        AnnounceResult NotifyAboutTx(in ValueHash256 txhash, IMessageHandler<PooledTransactionRequestMessage> retryHandler);
        /// <summary>Defers a tracked request after local admission refuses to send it.</summary>
        /// <remarks>The default returns false; implementations without retry tracking do not retain unsent requests.</remarks>
        /// <param name="hash">The transaction hash whose request was not sent.</param>
        /// <param name="handler">The actual requesting handler retained for retry.</param>
        /// <returns>Whether the tracked request retains this handler for retry.</returns>
        bool TryDeferTransactionRequest(in ValueHash256 hash, IMessageHandler<PooledTransactionRequestMessage> handler) => false;

        /// <summary>Registers an announced transaction and returns the request-attempt identity used for correlation.</summary>
        /// <remarks>The default keeps existing pool implementations compatible while leaving the attempt untracked.</remarks>
        AnnounceResult NotifyAboutTx(
            in ValueHash256 txhash,
            IMessageHandler<PooledTransactionRequestMessage> retryHandler,
            out long requestGeneration)
        {
            requestGeneration = 0;
            return NotifyAboutTx(in txhash, retryHandler);
        }

        /// <summary>Reports an omitted transaction for the specific request attempt that carried it.</summary>
        /// <remarks>The default is a no-op because a pool that does not issue attempt identities cannot correlate it safely.</remarks>
        void NotifyUndelivered(
            in ValueHash256 txhash,
            IMessageHandler<PooledTransactionRequestMessage> requestHandler,
            long requestGeneration)
        {
        }

        /// <summary>Reports omitted transactions together with the request-attempt identity for each transaction.</summary>
        /// <param name="txhashes">A borrowed view used only during this synchronous call; implementations must not retain it.</param>
        /// <param name="requestGenerations">The attempt token corresponding to each hash.</param>
        /// <remarks>The default is a no-op because a pool that does not issue attempt identities cannot correlate it safely.</remarks>
        void NotifyUndelivered(
            ReadOnlyMemory<ValueHash256> txhashes,
            ReadOnlyMemory<long> requestGenerations,
            IMessageHandler<PooledTransactionRequestMessage> requestHandler)
        {
        }

        AcceptTxResult SubmitTx(MempoolTransaction tx, TxHandlingOptions handlingOptions);
        /// <summary>
        /// Validates a sparse blob transaction before sampler cell retrieval without inserting it
        /// or performing KZG cell-proof verification.
        /// </summary>
        AcceptTxResult ValidateTxForBlobSampling(MempoolTransaction tx);
        /// <summary>
        /// Allows a rejected sparse blob transaction to be retried with a different sidecar proof tuple.
        /// </summary>
        void ForgetRejectedBlobTransaction(Hash256 hash);
        /// <summary>
        /// Does nothing. The pool forgets the hash when it rejects a copy for its sidecar.
        /// </summary>
        /// <remarks>Kept so that plugins compiled against an earlier version still load.</remarks>
        /// <returns>Always <c>false</c>.</returns>
        [Obsolete("The pool forgets the hash when it rejects a copy for its sidecar. Submit the corrected copy directly.")]
        bool ForgetInvalidBlobProofs(Hash256 hash) => false;
        bool RemoveTransaction(Hash256? hash);

        /// <summary>
        /// Drops <paramref name="tx"/> as unbuildable, so later blocks stop re-burning its validation prefix.
        /// </summary>
        /// <remarks>
        /// Everything <see cref="RemoveTransaction"/> does, plus: <see cref="EvictedPending"/> is raised after
        /// <see cref="RemovedPending"/>, and the hash leaves the long-term known-hash cache so the same
        /// transaction may be resubmitted. That last part is what makes this a drop rather than a verdict —
        /// the reasons block production evicts for turn on head state and can reverse — so callers must not
        /// use it to blacklist a transaction. For the same reason a frame transaction the pool still holds may
        /// be granted a retry budget of <see cref="ITxPoolConfig.FrameTxEvictionRetryBudget"/> distinct chain
        /// heads: it is kept while it has failed on fewer heads than that, and those calls report
        /// <see langword="false"/> and retain it. The budget is counted per head, so repeated calls against the
        /// same head spend a single unit; a budget of one (the default) drops on the first failed attempt. It is
        /// also counted per pool residency, so a transaction resubmitted after this dropped it starts a fresh one.
        /// Removal is atomic and the rest of the work follows it, so repeated calls are idempotent: only the
        /// call that removes the transaction reports <see langword="true"/>, raises the events and counts the
        /// eviction, and a call for a transaction the pool does not hold changes nothing.
        /// Runs without the pool's head lock, so it may land at any point of a concurrent head update.
        /// Required rather than defaulted, unlike its defaulted neighbours here, and neither candidate default
        /// works: <c>RemoveTransaction(tx.Hash)</c> leaves the hash known, turning the drop into the blacklist this
        /// contract forbids, and it ignores the retry budget and raises no <see cref="EvictedPending"/>, while
        /// <c>false</c> is also the ordinary "retained, budget not yet spent" answer, so an
        /// unimplemented member would read as a deliberate retention while every later block re-burns a prefix that
        /// can never be paid. Declining is said outright, as <see cref="NullTxPool"/> does.
        /// </remarks>
        /// <param name="tx">The transaction to drop. The instance is what the events carry, so it must be the
        /// pooled one rather than a re-decoded copy sharing its hash.</param>
        /// <returns><see langword="true"/> if this call removed the transaction from the pool.</returns>
        bool EvictTransaction(MempoolTransaction tx);
        MempoolTransaction? GetBestTx();
        IEnumerable<MempoolTransaction> GetBestTxOfEachSender();
        bool IsKnown(Hash256 hash);
        /// <summary>Checks whether a transaction hash is already known.</summary>
        bool IsKnown(in ValueHash256 hash);
        bool TryGetPendingTransaction(in ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? transaction);

        /// <summary>Gets the pending transaction of <paramref name="sender"/> that uses its account nonce <paramref name="nonce"/>.</summary>
        /// <remarks>
        /// Finds what <see cref="TryGetPendingTransaction(in ValueHash256, out MempoolTransaction?)"/> finds by hash, including a
        /// transaction that only the persistent broadcast still holds. A keyed EIP-8250 transaction is not matched, as its nonce
        /// is not the account nonce. The default finds nothing.
        /// </remarks>
        bool TryGetPendingTransaction(Address sender, ulong nonce, [NotNullWhen(true)] out MempoolTransaction? transaction)
        {
            transaction = null;
            return false;
        }

        /// <summary>Gets the pending frame transaction that the p2p announcement hash <paramref name="fullHash"/> names (EIPs#12974).</summary>
        bool TryGetPendingTransactionByFullHash(in ValueHash256 fullHash, [NotNullWhen(true)] out MempoolTransaction? transaction)
        {
            transaction = null;
            return false;
        }

        /// <summary>
        /// Gets a pending transaction for metadata-only consumers. Blob and cell payloads are
        /// elided from returned blob transactions while commitments and proofs are preserved.
        /// </summary>
        bool TryGetPendingTransactionWithoutBlobs(in ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? transaction)
        {
            if (TryGetPendingTransaction(hash, out transaction))
            {
                transaction = BlobTransactionPayload.Elide(transaction);
                return true;
            }

            transaction = default;
            return false;
        }

        /// <summary>
        /// Gets the cell availability mask of a pending blob transaction, as <see cref="TryGetPendingBlobCellMask"/> does,
        /// and in the same lookup the network encoding of a type-3 transaction that holds every blob, read from
        /// persistent storage without decoding it.
        /// </summary>
        /// <param name="hash">The transaction hash.</param>
        /// <param name="availableMask">The cell availability mask.</param>
        /// <param name="networkForm">
        /// The encoding that <see cref="TryGetPendingTransaction"/> would give when encoded in the mempool form without
        /// the typed envelope, or <see langword="null"/> when the transaction is not a full type-3 transaction or is held
        /// in memory, so <see cref="TryGetPendingTransaction"/> is the cheaper read. The caller disposes it.
        /// </param>
        /// <returns><see langword="true"/> when the blob pool holds the transaction.</returns>
        bool TryGetPendingBlobCellMaskAndNetworkForm(in ValueHash256 hash, out BlobCellMask availableMask, out IOwnedReadOnlyList<byte>? networkForm)
        {
            networkForm = null;
            return TryGetPendingBlobCellMask(hash, out availableMask);
        }

        bool TryGetPendingBlobTransaction(Hash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTransaction);

        /// <summary>
        /// Takes the pending transactions to build <paramref name="targetBlock"/> from, together with whether
        /// they have already been validated against that block's release specification.
        /// </summary>
        /// <param name="targetBlock">Header of the block being produced.</param>
        /// <param name="filterToReadyTx">Whether to keep only senders whose next transaction can be included now.</param>
        /// <param name="baseFee">Base fee of the block being produced, applied when <paramref name="filterToReadyTx"/> is set.</param>
        /// <remarks>
        /// An implementation that cannot read the transactions and the validation state as one must report
        /// <see cref="PendingTransactionsView.IsRevalidated"/> as <see langword="false"/>, as this default does.
        /// </remarks>
        PendingTransactionsView GetPendingForProduction(BlockHeader targetBlock, bool filterToReadyTx, UInt256 baseFee) =>
            new(filterToReadyTx ? GetPendingTransactionsBySender(true, baseFee) : GetPendingTransactionsBySender(),
                GetPendingLightBlobTransactionsBySender(filterToReadyTx, baseFee),
                isRevalidated: false);

        bool TryGetBlobAndProofV0(byte[] blobVersionedHash,
            [NotNullWhen(true)] out byte[]? blob,
            [NotNullWhen(true)] out byte[]? proof);
        int TryGetBlobsAndProofsV1(byte[][] requestedBlobVersionedHashes,
            Span<byte[]?> blobs, Span<ReadOnlyMemory<byte>> proofs);
        /// <summary>
        /// Gets the cell availability mask of a pending blob transaction without materializing blobs or cells.
        /// </summary>
        /// <returns><c>true</c> when the transaction is present in the blob pool.</returns>
        bool TryGetPendingBlobCellMask(in ValueHash256 hash, out BlobCellMask availableMask);

        /// <summary>
        /// Gets blob-cell serving metadata without materializing blob payloads or touching persistent storage.
        /// </summary>
        /// <param name="materializationWork">Cell-equivalent work needed to load or derive the stored cells.</param>
        bool TryGetPendingBlobCellMetadata(
            Hash256 hash,
            out BlobCellMask availableMask,
            out int blobCount,
            out int materializationWork);

        /// <summary>
        /// Gets locally available cells for a pending blob transaction.
        /// </summary>
        /// <returns><c>true</c> when the transaction exists and at least one requested cell is available.</returns>
        bool TryGetBlobCells(
            Hash256 hash,
            BlobCellMask requestedMask,
            out BlobCellMask availableMask,
            [NotNullWhen(true)] out byte[][]? cells);

        /// <summary>
        /// Gets locally available cells and V1 proofs for a blob versioned hash.
        /// </summary>
        /// <returns><c>true</c> when the blob hash is known, including when none of the requested cells are available.</returns>
        bool TryGetBlobCellsAndProofsV1(
            byte[] blobVersionedHash,
            BlobCellMask requestedMask,
            out BlobCellMask availableMask,
            [NotNullWhen(true)] out byte[][]? cells,
            [NotNullWhen(true)] out byte[][]? proofs);

        /// <summary>
        /// Gets locally available cells and V1 proofs for each of <paramref name="requestedBlobVersionedHashes"/>.
        /// </summary>
        /// <remarks>
        /// The output arrays are indexed as <paramref name="requestedBlobVersionedHashes"/>, and the entry of an unknown blob hash
        /// is set to <see langword="null"/> in <paramref name="cells"/> and <paramref name="proofs"/>. Implementations can share
        /// work between blobs of the same transaction; this default looks each hash up on its own.
        /// </remarks>
        /// <returns>The number of known blob hashes, including those for which none of the requested cells are available.</returns>
        int TryGetBlobCellsAndProofsV1(
            byte[][] requestedBlobVersionedHashes,
            BlobCellMask requestedMask,
            BlobCellMask[] availableMasks,
            byte[][]?[] cells,
            byte[][]?[] proofs)
        {
            int found = 0;
            for (int i = 0; i < requestedBlobVersionedHashes.Length; i++)
            {
                if (TryGetBlobCellsAndProofsV1(requestedBlobVersionedHashes[i], requestedMask, out availableMasks[i], out cells[i], out proofs[i]))
                {
                    found++;
                }
            }

            return found;
        }

        /// <summary>
        /// Verifies and merges newly received cells and reports why the merge was rejected.
        /// </summary>
        /// <returns>The outcome of the merge attempt.</returns>
        BlobCellMergeResult MergeBlobCells(Hash256 hash, BlobCellMask cellMask, byte[][] cells);
        /// <summary>Verifies and merges cells, reporting the cells newly retained by this call.</summary>
        /// <remarks>Decorators must forward this overload and its added mask to preserve useful-cell credit. The default reports no newly retained cells.</remarks>
        BlobCellMergeResult MergeBlobCells(Hash256 hash, BlobCellMask cellMask, byte[][] cells, out BlobCellMask addedMask)
        {
            addedMask = BlobCellMask.Empty;
            return MergeBlobCells(hash, cellMask, cells);
        }

        /// <summary>Verifies new cells against independent proofs using the retained blob commitments.</summary>
        BlobCellMergeResult MergeBlobCellsWithProofs(Hash256 hash, BlobCellMask cellMask, byte[][] cells, byte[] proofs, out BlobCellMask addedMask)
        {
            addedMask = BlobCellMask.Empty;
            return BlobCellMergeResult.UnverifiedProofs;
        }

        ulong GetLatestPendingNonce(Address address);
        event EventHandler<TxEventArgs> NewPending;
        /// <summary>Raised when a pending sparse transaction acquires its full blob sidecar.</summary>
        event EventHandler<TxEventArgs> BlobDataReady { add { } remove { } }
        event EventHandler<TxEventArgs> RemovedPending;
        event EventHandler<TxEventArgs> EvictedPending;
        bool SupportsBlobs { get; }

        /// <summary>Total pending transaction admissions over the lifetime of this pool instance.</summary>
        long PendingTransactionsAdded { get; }

        /// <summary>
        /// Resets txpool state by clearing all caches (hash cache, account cache) 
        /// and removing all pending transactions. Used for integration testing after chain reorgs.
        /// </summary>
        void ResetTxPoolState();
    }

}
