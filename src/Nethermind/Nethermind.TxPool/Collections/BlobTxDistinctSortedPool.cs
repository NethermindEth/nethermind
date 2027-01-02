// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.TxPool.Collections;

public class BlobTxDistinctSortedPool : TxDistinctSortedPool
{
    internal const int MaxExtendedCellsCacheCapacity = 256;

    // Mirrors KzgPolynomialCommitments.PeerParallelOptions (internal to avoid exposing mutable ParallelOptions):
    // half the logical cores so peer/RPC-triggered KZG work does not starve block processing.
    internal static bool CanParallelizePeerKzg => Core.Cpu.RuntimeInformation.ProcessorCount >= 4;
    internal static ParallelOptions PeerKzgParallelOptions =>
        field ??= new() { MaxDegreeOfParallelism = Math.Max(1, Core.Cpu.RuntimeInformation.ProcessorCount / 2) };

    public BlobTxDistinctSortedPool(int capacity, IComparer<MempoolTransaction> comparer, ILogManager logManager)
        : this(capacity, comparer, logManager, Math.Clamp(capacity, 1, MaxExtendedCellsCacheCapacity))
    {
    }

    protected BlobTxDistinctSortedPool(int capacity, IComparer<MempoolTransaction> comparer, ILogManager logManager, int extendedCellsCacheCapacity)
        : base(capacity, comparer, logManager) =>
        ExtendedCellsCache = new(Math.Clamp(extendedCellsCacheCapacity, 1, MaxExtendedCellsCacheCapacity), 0, "extended blob cells cache");

    protected override string ShortPoolName => "BlobPool";

    internal readonly Dictionary<byte[], List<Hash256>> BlobIndex = [with(Bytes.EqualityComparer)];

    // The sorted pool holds light records; the full transactions they stand for are kept here.
    private readonly Dictionary<ValueHash256, MempoolTransaction> _mempoolTransactions = [];

    /// <summary>Lazily caches extended cells (<c>64..127</c>) keyed by blob versioned hash.</summary>
    /// <remarks>
    /// Each entry stores two 64 KiB arrays (cells <c>64..95</c> and <c>96..127</c>) to stay below the 85 KB LOH
    /// threshold. Capacity is bounded by pool / <see cref="ITxPoolConfig.BlobCacheSize"/> up to
    /// <see cref="MaxExtendedCellsCacheCapacity"/> entries (at most 32 MiB in the worst case).
    /// </remarks>
    internal readonly LruCache<ValueHash256, ExtendedBlobCells> ExtendedCellsCache;

    internal static bool HasExtendedCells(BlobCellMask mask) => (mask.Value >> BlobCellsHelper.RequiredCellsForRecovery) != 0;

    /// <summary>
    /// Attempts to flush retained deletes before publishing a spec-change validation marker.
    /// </summary>
    /// <returns><see langword="false"/> when a retained delete cannot yet be flushed and the marker must remain unpublished.</returns>
    internal virtual bool TryFlushPendingRevalidationDeletes() => true;

    protected override IComparer<MempoolTransaction> GetReplacementComparer(IComparer<MempoolTransaction> comparer)
        => comparer.GetBlobReplacementComparer();

    public bool TryGetBlobAndProofV0(
       byte[] requestedBlobVersionedHash,
       [NotNullWhen(true)] out byte[]? blob,
       [NotNullWhen(true)] out byte[]? proof)
    {
        using McsLock.Disposable lockRelease = Lock.Acquire();

        if (BlobIndex.TryGetValue(requestedBlobVersionedHash, out List<Hash256>? txHashes))
        {
            foreach (Hash256 hash in CollectionsMarshal.AsSpan(txHashes))
            {
                if (TryGetMempoolTransactionNonLocked(hash, out MempoolTransaction? blobTx) && blobTx.BlobVersionedHashes?.Length > 0)
                {
                    for (int indexOfBlob = 0; indexOfBlob < blobTx.BlobVersionedHashes.Length; indexOfBlob++)
                    {
                        if (Bytes.AreEqual(blobTx.BlobVersionedHashes[indexOfBlob], requestedBlobVersionedHash)
                            && blobTx.NetworkWrapper is ShardBlobNetworkWrapper wrapper)
                        {
                            if (wrapper.Version != ProofVersion.V0 || !wrapper.HasFullBlobs())
                            {
                                continue;
                            }
                            blob = wrapper.Blobs[indexOfBlob];
                            proof = wrapper.Proofs.AsSpan(indexOfBlob * Ckzg.BytesPerProof, Ckzg.BytesPerProof).ToArray();
                            return true;
                        }
                    }
                }
            }
        }

        blob = default;
        proof = default;
        return false;
    }

    /// <summary>Loads the full form of the best pending blob transactions, the likeliest to be requested next.</summary>
    /// <param name="maxBlobs">How many blobs to warm, counted in pool order.</param>
    /// <returns>The number of transactions loaded from storage.</returns>
    /// <remarks>Full forms are kept in memory here, so there is nothing to load.</remarks>
    public virtual int WarmBestBlobs(int maxBlobs) => 0;

    internal virtual int WarmBestBlobs(int maxBlobs, CancellationToken cancellationToken) => WarmBestBlobs(maxBlobs);

    public virtual int TryGetBlobsAndProofsV1(
        byte[][] requestedBlobVersionedHashes,
        Span<byte[]?> blobs,
        Span<ReadOnlyMemory<byte>> proofs)
    {
        using McsLock.Disposable lockRelease = Lock.Acquire();
        int found = 0;

        for (int i = 0; i < requestedBlobVersionedHashes.Length; i++)
        {
            byte[] requestedBlobVersionedHash = requestedBlobVersionedHashes[i];
            if (!BlobIndex.TryGetValue(requestedBlobVersionedHash, out List<Hash256>? txHashes))
                continue;

            foreach (Hash256 hash in CollectionsMarshal.AsSpan(txHashes))
            {
                if (!TryGetMempoolTransactionNonLocked(hash, out MempoolTransaction? blobTx)
                    || blobTx.Transaction.BlobVersionedHashes is not { Length: > 0 } blobVersionedHashes)
                    continue;

                bool matched = false;
                for (int indexOfBlob = 0; indexOfBlob < blobVersionedHashes.Length; indexOfBlob++)
                {
                    if (Bytes.AreEqual(blobVersionedHashes[indexOfBlob], requestedBlobVersionedHash)
                        && blobTx.NetworkWrapper is ShardBlobNetworkWrapper { Version: ProofVersion.V1 } wrapper)
                    {
                        if (!wrapper.HasFullBlobs())
                        {
                            continue;
                        }

                        blobs[i] = wrapper.Blobs[indexOfBlob];
                        proofs[i] = wrapper.GetProofs(Ckzg.CellsPerExtBlob * indexOfBlob, Ckzg.CellsPerExtBlob);
                        found++;
                        matched = true;
                        break;
                    }
                }
                if (matched) break;
            }
        }
        return found;
    }

    protected override bool InsertCore(ValueHash256 key, MempoolTransaction value, AddressAsKey groupKey)
    {
        if (base.InsertCore(key, value, groupKey))
        {
            AddToBlobIndex(value.Transaction);
            if (value.Transaction is LightTransaction { PendingInsert: { } blobTx } lightTx)
            {
                lightTx.PendingInsert = null;
                _mempoolTransactions[key] = blobTx;
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets the full pooled blob transaction, sidecar included.
    /// </summary>
    /// <returns><c>true</c> when the transaction is present in the blob pool and its body is available.</returns>
    public virtual bool TryGetMempoolTransaction(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
    {
        using McsLock.Disposable lockRelease = Lock.Acquire();
        return TryGetMempoolTransactionNonLocked(hash, out blobTx);
    }

    /// <remarks>Must be called under the pool lock.</remarks>
    protected virtual bool TryGetMempoolTransactionNonLocked(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
        => _mempoolTransactions.TryGetValue(hash, out blobTx);

    private void AddToBlobIndex(Transaction blobTx)
    {
        if (blobTx.BlobVersionedHashes?.Length > 0)
        {
            foreach (byte[]? blobVersionedHash in blobTx.BlobVersionedHashes)
            {
                if (blobVersionedHash?.Length == Eip4844Constants.BytesPerBlobVersionedHash)
                {
                    ref List<Hash256>? list = ref CollectionsMarshal.GetValueRefOrAddDefault(BlobIndex, blobVersionedHash, out _);
                    list ??= [];
                    list.Add(blobTx.Hash!);
                }
            }
        }
    }

    protected override bool Remove(ValueHash256 hash, out MempoolTransaction? tx)
    {
        if (base.Remove(hash, out tx))
        {
            if (tx is not null)
            {
                RemoveFromBlobIndex(tx.Transaction);
            }
            _mempoolTransactions.Remove(hash);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets a pooled blob transaction for metadata-only consumers with blob and cell payloads
    /// elided while preserving commitments and proofs.
    /// </summary>
    /// <returns><c>true</c> when the transaction is present in the blob pool.</returns>
    internal virtual bool TryGetValueWithoutBlobs(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
    {
        using McsLock.Disposable lockRelease = Lock.Acquire();
        if (TryGetMempoolTransactionNonLocked(hash, out blobTx))
        {
            blobTx = BlobTransactionPayload.Elide(blobTx);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets the cell availability mask of a pooled blob transaction and, for a full type-3 transaction that only
    /// persistent storage holds, its network form, without decoding it.
    /// </summary>
    /// <param name="networkForm">
    /// The encoding <see cref="IBlobTxNetworkFormStorage.TryGetNetworkForm"/> writes, or <see langword="null"/> when the
    /// transaction is not a full type-3 transaction or is held in memory. The caller disposes it.
    /// </param>
    /// <returns><see langword="true"/> when the transaction is present in the blob pool.</returns>
    internal virtual bool TryGetAvailableCellMask(ValueHash256 hash, out BlobCellMask availableMask, out IOwnedReadOnlyList<byte>? networkForm)
    {
        networkForm = null;
        return TryGetAvailableCellMask(hash, out availableMask);
    }

    /// <summary>
    /// Gets the cell availability mask of a pooled blob transaction without touching blob payloads,
    /// the blob cache, or persistent storage.
    /// </summary>
    /// <returns><c>true</c> when the transaction is present in the blob pool.</returns>
    public bool TryGetAvailableCellMask(ValueHash256 hash, out BlobCellMask availableMask)
        => TryGetAvailableCellMetadata(hash, out availableMask, out _, out _);

    public bool TryGetAvailableCellMetadata(
        ValueHash256 hash,
        out BlobCellMask availableMask,
        out int blobCount,
        out int materializationWork)
    {
        using McsLock.Disposable lockRelease = Lock.Acquire();
        if (!base.TryGetValueNonLocked(hash, out MempoolTransaction? blobTx))
        {
            availableMask = default;
            blobCount = 0;
            materializationWork = 0;
            return false;
        }

        availableMask = GetAvailableCellMask(blobTx);
        blobCount = blobTx.BlobVersionedHashes?.Length ?? 0;
        materializationWork = checked(blobCount * availableMask.Count);
        return true;
    }

    private protected static BlobCellMask GetAvailableCellMask(MempoolTransaction blobTx) =>
        (blobTx.Transaction as LightTransaction)?.BlobCellMask ?? default;

    /// <remarks>Cells are served only to peers (eth/72 GetCells), so a transaction <see cref="FrameTxSponsoredGossipPolicy"/>
    /// keeps local has none.</remarks>
    public virtual bool TryGetCells(ValueHash256 hash, BlobCellMask requestedMask, out BlobCellMask availableMask, out byte[][]? cells)
    {
        ShardBlobNetworkWrapper? wrapper = null;
        byte[]?[]? blobVersionedHashes = null;
        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            if (TryGetMempoolTransactionNonLocked(hash, out MempoolTransaction? blobTx)
                && blobTx.NetworkWrapper is ShardBlobNetworkWrapper currentWrapper
                && FrameTxSponsoredGossipPolicy.Instance.ShouldGossipTransaction(blobTx.Transaction))
            {
                wrapper = currentWrapper;
                blobVersionedHashes = blobTx.BlobVersionedHashes;
            }
        }

        if (wrapper is not null
            && TryGetFlattenedCellsFromValidatedBlobs(wrapper, blobVersionedHashes, requestedMask, out byte[][] flattenedCells))
        {
            availableMask = wrapper.GetAvailableCellMask() & requestedMask;
            cells = flattenedCells;
            return true;
        }

        availableMask = default;
        cells = default;
        return false;
    }

    public virtual bool TryGetBlobCellsAndProofsV1(
        byte[] requestedBlobVersionedHash,
        BlobCellMask requestedMask,
        out BlobCellMask availableMask,
        out byte[][]? cells,
        out byte[][]? proofs)
    {
        ArrayPoolList<BlobCellsCandidate>? candidates;

        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            candidates = FindBlobCellsCandidatesNonLocked(requestedBlobVersionedHash, requestedMask);
        }

        using ArrayPoolList<BlobCellsCandidate>? ownedCandidates = candidates;
        return TryBuildBlobCellsAndProofsResponse(
            candidates,
            requestedBlobVersionedHash,
            requestedMask,
            ExtendedCellsCache,
            out availableMask,
            out cells,
            out proofs);
    }

    internal virtual int TryGetBlobCellsAndProofsV1(
        byte[][] requestedBlobVersionedHashes,
        BlobCellMask requestedMask,
        BlobCellMask[] availableMasks,
        byte[][]?[] cells,
        byte[][]?[] proofs)
    {
        int count = requestedBlobVersionedHashes.Length;
        if (count == 0)
        {
            return 0;
        }

        if (count == 1)
        {
            return TryGetBlobCellsAndProofsV1(requestedBlobVersionedHashes[0], requestedMask, out availableMasks[0], out cells[0], out proofs[0])
                ? 1
                : 0;
        }

        ArrayPoolList<BlobCellsCandidate>?[] allCandidates = new ArrayPoolList<BlobCellsCandidate>?[count];
        int matched = 0;
        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            for (int i = 0; i < count; i++)
            {
                ArrayPoolList<BlobCellsCandidate>? candidates = FindBlobCellsCandidatesNonLocked(requestedBlobVersionedHashes[i], requestedMask);
                if (candidates is { Count: > 0 })
                {
                    allCandidates[i] = candidates;
                    matched++;
                }
                else
                {
                    candidates?.Dispose();
                    availableMasks[i] = default;
                    cells[i] = default;
                    proofs[i] = default;
                }
            }
        }

        if (matched == 0)
        {
            return 0;
        }

        try
        {
            return BuildBlobCellsAndProofsResponses(allCandidates, requestedBlobVersionedHashes, requestedMask, availableMasks, cells, proofs, matched);
        }
        finally
        {
            DisposeCandidates(allCandidates);
        }
    }

    protected static void DisposeCandidates(ArrayPoolList<BlobCellsCandidate>?[] allCandidates)
    {
        foreach (ArrayPoolList<BlobCellsCandidate>? candidates in allCandidates) candidates?.Dispose();
    }

    protected int BuildBlobCellsAndProofsResponses(
        ArrayPoolList<BlobCellsCandidate>?[] allCandidates,
        byte[][] requestedBlobVersionedHashes,
        BlobCellMask requestedMask,
        BlobCellMask[] availableMasks,
        byte[][]?[] cells,
        byte[][]?[] proofs,
        int candidateEntries)
    {
        int count = allCandidates.Length;
        if (candidateEntries <= 1 || !HasExtendedCells(requestedMask) || !CanParallelizePeerKzg)
        {
            int found = 0;
            for (int i = 0; i < count; i++)
            {
                if (allCandidates[i] is { } candidates
                    && TryBuildBlobCellsAndProofsResponse(
                        candidates,
                        requestedBlobVersionedHashes[i],
                        requestedMask,
                        ExtendedCellsCache,
                        out availableMasks[i],
                        out cells[i],
                        out proofs[i]))
                {
                    found++;
                }
            }

            return found;
        }

        int parallelFound = 0;
        ParallelUnbalancedWork.For(0, count, PeerKzgParallelOptions, i =>
        {
            if (allCandidates[i] is { } candidates
                && TryBuildBlobCellsAndProofsResponse(
                    candidates,
                    requestedBlobVersionedHashes[i],
                    requestedMask,
                    ExtendedCellsCache,
                    out availableMasks[i],
                    out cells[i],
                    out proofs[i]))
            {
                Interlocked.Increment(ref parallelFound);
            }
        });

        return parallelFound;
    }

    private ArrayPoolList<BlobCellsCandidate>? FindBlobCellsCandidatesNonLocked(byte[] requestedBlobVersionedHash, BlobCellMask requestedMask)
    {
        if (!BlobIndex.TryGetValue(requestedBlobVersionedHash, out List<Hash256>? txHashes))
        {
            return null;
        }

        ArrayPoolList<BlobCellsCandidate> candidates = [with(Math.Min(txHashes.Count, requestedMask.Count + 1))];
        BlobCellMask capturedMask = BlobCellMask.Empty;
        foreach (Hash256 hash in CollectionsMarshal.AsSpan(txHashes))
        {
            if (!TryGetMempoolTransactionNonLocked(hash, out MempoolTransaction? blobTx)
                || blobTx.NetworkWrapper is not ShardBlobNetworkWrapper { Version: ProofVersion.V1 } currentWrapper
                || !TryFindBlobIndex(blobTx.Transaction, requestedBlobVersionedHash, out int blobIndex))
            {
                continue;
            }

            BlobCellMask candidateMask = currentWrapper.GetAvailableCellMask() & requestedMask;
            if (candidates.Count != 0 && candidateMask.Except(capturedMask).IsEmpty)
            {
                continue;
            }

            candidates.Add(new BlobCellsCandidate(currentWrapper, blobIndex));
            capturedMask |= candidateMask;
            if (requestedMask.IsEmpty || capturedMask == requestedMask)
            {
                break;
            }
        }

        return candidates;
    }

    public BlobCellMergeResult MergeCells(ValueHash256 hash, BlobCellMask cellMask, byte[][] cells) =>
        MergeCells(hash, cellMask, cells, out _, out _);

    /// <param name="addedMask">The cells this call added to the pooled transaction.</param>
    /// <param name="recovered">The transaction whose blobs this call recovered, if any.</param>
    /// <param name="independentProofs">Cell proofs served with <paramref name="cells"/>, checked when the stored proofs do not match them.</param>
    internal BlobCellMergeResult MergeCells(ValueHash256 hash, BlobCellMask cellMask, byte[][] cells, out BlobCellMask addedMask,
        out Transaction? recovered, byte[]? independentProofs = null)
    {
        addedMask = BlobCellMask.Empty;
        recovered = null;
        if (!TryGetValueForCellMerge(hash, out MempoolTransaction? blobTx)
            || blobTx.NetworkWrapper is not ShardBlobNetworkWrapper wrapper
            || wrapper.Version is not ProofVersion.V1)
        {
            return BlobCellMergeResult.TransactionUnavailable;
        }

        int blobCount = wrapper.Commitments.Length;
        if (cellMask.IsEmpty || cells.Length != blobCount * cellMask.Count)
        {
            return BlobCellMergeResult.InvalidCells;
        }

        if (wrapper.HasFullBlobs())
        {
            return BlobCellMergeResult.Accepted;
        }

        BlobCellMask verifiedMask = cellMask.Except(wrapper.CellMask);
        if (verifiedMask.IsEmpty)
        {
            return BlobCellMergeResult.Accepted;
        }

        byte[][] verifiedCells = verifiedMask == cellMask
            ? cells
            : BlobCellsHelper.SelectFlattenedCells(cells, cellMask, verifiedMask, blobCount);
        ShardBlobNetworkWrapper verificationWrapper = wrapper with { CellMask = verifiedMask, Cells = verifiedCells };
        bool cellsMatchStoredProofs = BlobCellsHelper.ValidateCells(verificationWrapper);
        bool cellsMatchIndependentProofs = !cellsMatchStoredProofs
            && independentProofs is not null
            && BlobCellsHelper.ValidateCells(verificationWrapper with { Proofs = independentProofs });

        ShardBlobNetworkWrapper? recoveredWrapper = null;
        while (true)
        {
            BlobCellMask maskToAdd = verifiedMask.Except(wrapper.CellMask);
            if (maskToAdd.IsEmpty)
            {
                return BlobCellMergeResult.Accepted;
            }

            byte[][] cellsToAdd = maskToAdd == verifiedMask
                ? verifiedCells
                : BlobCellsHelper.SelectFlattenedCells(verifiedCells, verifiedMask, maskToAdd, blobCount);
            BlobCellMask mergedMask = wrapper.CellMask | maskToAdd;
            if (!cellsMatchStoredProofs && !cellsMatchIndependentProofs && mergedMask.Count < BlobCellsHelper.RequiredCellsForRecovery)
            {
                return BlobCellMergeResult.UnverifiedProofs;
            }

            byte[][] mergedCells = BlobCellsHelper.MergeFlattenedCells(
                wrapper.Cells,
                wrapper.CellMask,
                cellsToAdd,
                maskToAdd,
                blobCount);
            ShardBlobNetworkWrapper mergedWrapper = wrapper with { CellMask = mergedMask, Cells = mergedCells };

            if (mergedMask.Count >= BlobCellsHelper.RequiredCellsForRecovery)
            {
                if (recoveredWrapper is null)
                {
                    // Stored proofs are reused only when they verified the new cells; otherwise every proof is recomputed.
                    bool recoveredBlobs = cellsMatchStoredProofs
                        ? BlobCellsHelper.TryRecoverBlobsFromVerifiedCells(mergedWrapper, out ShardBlobNetworkWrapper recoveredCells)
                        : BlobCellsHelper.TryRecoverBlobsFromUnverifiedCells(mergedWrapper, out recoveredCells);
                    if (!recoveredBlobs)
                    {
                        // Verified cells that still fail recovery are not the sender's fault; unverified ones may be.
                        return cellsMatchStoredProofs || cellsMatchIndependentProofs
                            ? BlobCellMergeResult.RecoveryFailed
                            : BlobCellMergeResult.InvalidCells;
                    }

                    recoveredWrapper = recoveredCells;
                }

                mergedWrapper = recoveredWrapper;
            }
            else if (cellsMatchIndependentProofs)
            {
                byte[] proofs = wrapper.Proofs.AsSpan().ToArray();
                for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
                {
                    foreach (int cellIndex in maskToAdd.EnumerateSetBits())
                    {
                        int offset = (blobIndex * Ckzg.CellsPerExtBlob + cellIndex) * Ckzg.BytesPerProof;
                        independentProofs!.AsSpan(offset, Ckzg.BytesPerProof).CopyTo(proofs.AsSpan(offset, Ckzg.BytesPerProof));
                    }
                }

                mergedWrapper = mergedWrapper with { Proofs = proofs };
            }

            UInt256 timestamp;
            using (McsLock.Disposable lockRelease = Lock.Acquire())
            {
                if (!TryGetValueForCellMergeNonLocked(hash, out blobTx)
                    || blobTx.NetworkWrapper is not ShardBlobNetworkWrapper currentWrapper)
                {
                    return BlobCellMergeResult.TransactionUnavailable;
                }

                if (!ReferenceEquals(currentWrapper, wrapper))
                {
                    if (currentWrapper.HasFullBlobs())
                    {
                        return BlobCellMergeResult.Accepted;
                    }

                    if (!HasSameProofMaterial(currentWrapper, wrapper))
                    {
                        return BlobCellMergeResult.TransactionUnavailable;
                    }

                    wrapper = currentWrapper;
                    recoveredWrapper = null;
                    continue;
                }

                blobTx = blobTx with { NetworkWrapper = mergedWrapper };
                addedMask = maskToAdd;
                OnBlobTransactionUpdatedNonLocked(blobTx);
                timestamp = blobTx.Timestamp;
            }

            OnBlobTransactionUpdated(hash, timestamp);
            if (recoveredWrapper is not null) recovered = blobTx.Transaction;
            return BlobCellMergeResult.Accepted;
        }
    }

    private static bool HasSameProofMaterial(ShardBlobNetworkWrapper current, ShardBlobNetworkWrapper validated)
    {
        if (current.Version != validated.Version
            || current.Commitments.Length != validated.Commitments.Length
            || !current.Proofs.AsSpan().SequenceEqual(validated.Proofs))
        {
            return false;
        }

        for (int i = 0; i < current.Commitments.Length; i++)
        {
            if (!Bytes.AreEqual(current.Commitments[i], validated.Commitments[i]))
            {
                return false;
            }
        }

        return true;
    }

    protected virtual bool TryGetValueForCellMerge(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
    {
        using McsLock.Disposable lockRelease = Lock.Acquire();
        return TryGetValueForCellMergeNonLocked(hash, out blobTx);
    }

    protected virtual bool TryGetValueForCellMergeNonLocked(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
        => TryGetMempoolTransactionNonLocked(hash, out blobTx);

    /// <summary>Stores <paramref name="blobTx"/> in place of the pooled transaction it updates.</summary>
    /// <remarks>Must be called under the pool lock.</remarks>
    protected virtual void OnBlobTransactionUpdatedNonLocked(MempoolTransaction blobTx)
    {
        ValueHash256 hash = blobTx.Hash!.ValueHash256;
        _mempoolTransactions[hash] = blobTx;
        UpdateLightMetadataNonLocked(hash, blobTx);
    }

    /// <summary>Keeps the light record's metadata in sync, so announcements reflect merged cells.</summary>
    protected void UpdateLightMetadataNonLocked(ValueHash256 hash, MempoolTransaction blobTx)
    {
        if (base.TryGetValueNonLocked(hash, out MempoolTransaction? lightTx) && lightTx.Transaction is LightTransaction light)
        {
            light.UpdateBlobPoolMetadata(blobTx);
        }
    }

    protected virtual void OnBlobTransactionUpdated(ValueHash256 hash, in UInt256 timestamp) { }

    private void RemoveFromBlobIndex(Transaction blobTx)
    {
        if (blobTx.BlobVersionedHashes?.Length > 0)
        {
            foreach (byte[]? blobVersionedHash in blobTx.BlobVersionedHashes)
            {
                if (blobVersionedHash is not null && BlobIndex.TryGetValue(blobVersionedHash, out List<Hash256>? txHashes))
                {
                    if (txHashes.Count < 2)
                    {
                        BlobIndex.Remove(blobVersionedHash, out _);
                    }
                    else
                    {
                        txHashes.Remove(blobTx.Hash!);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Gets the in-memory (light) pool entry without touching the blob cache or persistent storage.
    /// </summary>
    /// <remarks>Must be called under the pool lock.</remarks>
    internal void TryGetBlobTxSortingEquivalent(Hash256 hash, out MempoolTransaction? lightBlobTx)
        => base.TryGetValueNonLocked(hash, out lightBlobTx);

    protected static bool TryFindBlobIndex(Transaction blobTx, byte[] requestedBlobVersionedHash, out int blobIndex)
    {
        if (blobTx.BlobVersionedHashes is { Length: > 0 } blobVersionedHashes)
        {
            for (int i = 0; i < blobVersionedHashes.Length; i++)
            {
                if (Bytes.AreEqual(blobVersionedHashes[i], requestedBlobVersionedHash))
                {
                    blobIndex = i;
                    return true;
                }
            }
        }

        blobIndex = -1;
        return false;
    }

    internal static bool TryBuildBlobCellsAndProofsResponse(
        IReadOnlyList<BlobCellsCandidate>? candidates,
        byte[]? blobVersionedHash,
        BlobCellMask requestedMask,
        LruCache<ValueHash256, ExtendedBlobCells>? extendedCellsCache,
        out BlobCellMask availableMask,
        out byte[][]? cells,
        out byte[][]? proofs)
    {
        if (candidates is null)
        {
            availableMask = default;
            cells = default;
            proofs = default;
            return false;
        }

        if (candidates.Count == 0)
        {
            availableMask = default;
            cells = default;
            proofs = default;
            return false;
        }

        BlobCellMask aggregateMask = BlobCellMask.Empty;
        int bestCandidateIndex = -1;
        int bestCandidateCellCount = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            BlobCellMask candidateMask = candidates[i].Wrapper.GetAvailableCellMask() & requestedMask;
            aggregateMask |= candidateMask;
            if (candidateMask.Count > bestCandidateCellCount)
            {
                bestCandidateCellCount = candidateMask.Count;
                bestCandidateIndex = i;
            }
        }

        if (aggregateMask.IsEmpty)
        {
            availableMask = BlobCellMask.Empty;
            cells = [];
            proofs = [];
            return true;
        }

        cells = new byte[aggregateMask.Count][];
        proofs = new byte[aggregateMask.Count][];
        BlobCellMask remainingMask = aggregateMask;

        for (int pass = -1; pass < candidates.Count; pass++)
        {
            int candidateIndex = pass < 0 ? bestCandidateIndex : pass;
            if (candidateIndex < 0 || (pass >= 0 && candidateIndex == bestCandidateIndex))
            {
                continue;
            }

            BlobCellsCandidate candidate = candidates[candidateIndex];
            BlobCellMask selectedMask = candidate.Wrapper.GetAvailableCellMask() & remainingMask;
            if (selectedMask.IsEmpty)
            {
                continue;
            }

            byte[][] selectedProofs = BlobCellsHelper.SelectProofs(candidate.Wrapper, candidate.BlobIndex, selectedMask);
            if (selectedProofs.Length != selectedMask.Count
                || !TryGetFlattenedCellsForBlob(
                    candidate.Wrapper,
                    candidate.BlobIndex,
                    selectedMask,
                    blobVersionedHash,
                    extendedCellsCache,
                    out byte[][]? selectedCells))
            {
                availableMask = default;
                cells = default;
                proofs = default;
                return false;
            }

            int selectedPosition = 0;
            int targetPosition = 0;
            foreach (int cellIndex in aggregateMask.EnumerateSetBits())
            {
                if (selectedMask.Contains(cellIndex))
                {
                    cells[targetPosition] = selectedCells[selectedPosition];
                    proofs[targetPosition] = selectedProofs[selectedPosition++];
                }

                targetPosition++;
            }

            remainingMask = remainingMask.Except(selectedMask);
        }

        Debug.Assert(remainingMask.IsEmpty);
        availableMask = aggregateMask;
        return true;
    }

    private static bool TryGetFlattenedCellsForBlob(
        ShardBlobNetworkWrapper wrapper,
        int blobIndex,
        BlobCellMask requestedMask,
        byte[]? blobVersionedHash,
        LruCache<ValueHash256, ExtendedBlobCells>? extendedCellsCache,
        [NotNullWhen(true)] out byte[][]? cells)
    {
        if ((uint)blobIndex >= (uint)wrapper.Commitments.Length)
        {
            cells = default;
            return false;
        }

        BlobCellMask availableMask = wrapper.GetAvailableCellMask() & requestedMask;
        if (availableMask.IsEmpty)
        {
            cells = default;
            return false;
        }

        int cellsPerBlob = availableMask.Count;

        if (wrapper.HasFullBlobs())
        {
            if (wrapper.Blobs.Length != wrapper.Commitments.Length
                || wrapper.Blobs[blobIndex] is not { Length: Ckzg.BytesPerBlob } blob)
            {
                cells = default;
                return false;
            }

            return TryGetCellsForValidatedBlob(blob, blobVersionedHash, availableMask, extendedCellsCache, out cells);
        }

        int sourceCellsPerBlob = wrapper.CellMask.Count;
        if (wrapper.Cells is not { } sourceCells
            || sourceCellsPerBlob == 0
            || wrapper.Commitments.Length > int.MaxValue / sourceCellsPerBlob
            || sourceCells.Length != wrapper.Commitments.Length * sourceCellsPerBlob)
        {
            cells = default;
            return false;
        }

        cells = new byte[cellsPerBlob][];
        int sourceOffset = blobIndex * sourceCellsPerBlob;
        int sourcePosition = 0;
        int targetPosition = 0;
        foreach (int cellIndex in wrapper.CellMask.EnumerateSetBits())
        {
            if (availableMask.Contains(cellIndex))
            {
                if (sourceCells[sourceOffset + sourcePosition] is not { Length: Ckzg.BytesPerCell } cell)
                {
                    cells = default;
                    return false;
                }

                cells[targetPosition++] = cell;
            }

            sourcePosition++;
        }

        return true;
    }

    protected bool TryGetFlattenedCellsFromValidatedBlobs(
        ShardBlobNetworkWrapper wrapper,
        byte[]?[]? blobVersionedHashes,
        BlobCellMask requestedMask,
        out byte[][] cells)
    {
        int blobCount = wrapper.Commitments.Length;
        BlobCellMask availableMask = wrapper.GetAvailableCellMask() & requestedMask;
        int cellsPerBlob = availableMask.Count;

        if (cellsPerBlob == 0)
        {
            cells = [];
            return false;
        }

        if (!wrapper.HasFullBlobs())
        {
            if (wrapper.Cells is null)
            {
                cells = [];
                return false;
            }

            cells = BlobCellsHelper.SelectFlattenedCells(wrapper.Cells, wrapper.CellMask, availableMask, blobCount);
            return true;
        }

        if (wrapper.Blobs.Length != blobCount)
        {
            cells = [];
            return false;
        }

        for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
        {
            if (wrapper.Blobs[blobIndex] is not { Length: Ckzg.BytesPerBlob })
            {
                cells = [];
                return false;
            }
        }

        byte[][] result = new byte[blobCount * cellsPerBlob][];
        if (!HasExtendedCells(availableMask))
        {
            for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
            {
                CopySystematicCells(wrapper.Blobs[blobIndex], availableMask, result, blobIndex * cellsPerBlob);
            }

            cells = result;
            return true;
        }

        using ArrayPoolListRef<int> missedBlobs = new(blobCount);
        for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
        {
            byte[]? blobVersionedHash = GetBlobVersionedHash(blobVersionedHashes, blobIndex);
            if (TryGetCachedExtendedCells(blobVersionedHash, ExtendedCellsCache, out ExtendedBlobCells extendedCells))
            {
                CopyCellsFromBlobAndExtended(wrapper.Blobs[blobIndex], extendedCells, availableMask, result, blobIndex * cellsPerBlob);
            }
            else
            {
                missedBlobs.Add(blobIndex);
            }
        }

        if (missedBlobs.Count == 1 || !CanParallelizePeerKzg)
        {
            for (int i = 0; i < missedBlobs.Count; i++)
            {
                int blobIndex = missedBlobs[i];
                if (!TryComputeAndCopyCells(wrapper.Blobs[blobIndex], GetBlobVersionedHash(blobVersionedHashes, blobIndex), availableMask, ExtendedCellsCache, result, blobIndex * cellsPerBlob))
                {
                    cells = [];
                    return false;
                }
            }
        }
        else if (missedBlobs.Count > 1)
        {
            int[] misses = missedBlobs.UnsafeGetInternalArray();
            int missCount = missedBlobs.Count;
            int failed = 0;
            ParallelUnbalancedWork.For(0, missCount, PeerKzgParallelOptions, i =>
            {
                if (Volatile.Read(ref failed) != 0)
                {
                    return;
                }

                int blobIndex = misses[i];
                if (!TryComputeAndCopyCells(wrapper.Blobs[blobIndex], GetBlobVersionedHash(blobVersionedHashes, blobIndex), availableMask, ExtendedCellsCache, result, blobIndex * cellsPerBlob))
                {
                    Volatile.Write(ref failed, 1);
                }
            });

            if (Volatile.Read(ref failed) != 0)
            {
                cells = [];
                return false;
            }
        }

        cells = result;
        return true;
    }

    private static bool TryGetCellsForValidatedBlob(
        byte[] blob,
        byte[]? blobVersionedHash,
        BlobCellMask availableMask,
        LruCache<ValueHash256, ExtendedBlobCells>? extendedCellsCache,
        [NotNullWhen(true)] out byte[][]? cells)
    {
        byte[][] result = new byte[availableMask.Count][];
        if (!HasExtendedCells(availableMask))
        {
            CopySystematicCells(blob, availableMask, result, 0);
            cells = result;
            return true;
        }

        if (TryGetCachedExtendedCells(blobVersionedHash, extendedCellsCache, out ExtendedBlobCells extendedCells))
        {
            CopyCellsFromBlobAndExtended(blob, extendedCells, availableMask, result, 0);
            cells = result;
            return true;
        }

        if (!TryComputeAndCopyCells(blob, blobVersionedHash, availableMask, extendedCellsCache, result, 0))
        {
            cells = default;
            return false;
        }

        cells = result;
        return true;
    }

    private static byte[]? GetBlobVersionedHash(byte[]?[]? blobVersionedHashes, int blobIndex) =>
        blobVersionedHashes is not null && (uint)blobIndex < (uint)blobVersionedHashes.Length
            ? blobVersionedHashes[blobIndex]
            : null;

    private static bool TryGetCachedExtendedCells(
        byte[]? blobVersionedHash,
        LruCache<ValueHash256, ExtendedBlobCells>? extendedCellsCache,
        out ExtendedBlobCells extendedCells)
    {
        if (extendedCellsCache is not null
            && blobVersionedHash is { Length: Eip4844Constants.BytesPerBlobVersionedHash }
            && extendedCellsCache.TryGet(new ValueHash256(blobVersionedHash), out extendedCells)
            && extendedCells.LowHalf is not null)
        {
            return true;
        }

        extendedCells = default;
        return false;
    }

    private static bool TryComputeAndCopyCells(
        byte[] blob,
        byte[]? blobVersionedHash,
        BlobCellMask availableMask,
        LruCache<ValueHash256, ExtendedBlobCells>? extendedCellsCache,
        byte[][] destination,
        int destinationOffset)
    {
        using ArrayPoolSpan<byte> allCells = new(Ckzg.BytesPerCell * Ckzg.CellsPerExtBlob);
        try
        {
            KzgPolynomialCommitments.ComputeCells(blob, allCells);
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return false;
        }

        if (extendedCellsCache is not null && blobVersionedHash is { Length: Eip4844Constants.BytesPerBlobVersionedHash })
        {
            extendedCellsCache.Set(new ValueHash256(blobVersionedHash), ExtendedBlobCells.FromAllCells(allCells));
        }

        int outIndex = destinationOffset;
        foreach (int cellIndex in availableMask.EnumerateSetBits())
        {
            destination[outIndex++] = allCells.Slice(cellIndex * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray();
        }

        return true;
    }

    private static void CopySystematicCells(byte[] blob, BlobCellMask availableMask, byte[][] destination, int destinationOffset)
    {
        int outIndex = destinationOffset;
        foreach (int cellIndex in availableMask.EnumerateSetBits())
        {
            destination[outIndex++] = blob.AsSpan(cellIndex * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray();
        }
    }

    private static void CopyCellsFromBlobAndExtended(
        byte[] blob,
        in ExtendedBlobCells extendedCells,
        BlobCellMask availableMask,
        byte[][] destination,
        int destinationOffset)
    {
        int outIndex = destinationOffset;
        foreach (int cellIndex in availableMask.EnumerateSetBits())
        {
            destination[outIndex++] = cellIndex < BlobCellsHelper.RequiredCellsForRecovery
                ? blob.AsSpan(cellIndex * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray()
                : extendedCells.GetCell(cellIndex).ToArray();
        }
    }

    internal readonly record struct ExtendedBlobCells(byte[] LowHalf, byte[] HighHalf)
    {
        // Two 64 KiB halves stay below the 85 KB LOH threshold to avoid Gen2 churn on cache misses.
        internal const int HalfCellCount = BlobCellsHelper.RequiredCellsForRecovery / 2;
        internal const int HalfByteLength = HalfCellCount * Ckzg.BytesPerCell;

        internal static ExtendedBlobCells FromAllCells(ReadOnlySpan<byte> allCells) => new(
            allCells.Slice(Ckzg.BytesPerBlob, HalfByteLength).ToArray(),
            allCells.Slice(Ckzg.BytesPerBlob + HalfByteLength, HalfByteLength).ToArray());

        internal ReadOnlySpan<byte> GetCell(int cellIndex)
        {
            int extendedIndex = cellIndex - BlobCellsHelper.RequiredCellsForRecovery;
            return extendedIndex < HalfCellCount
                ? LowHalf.AsSpan(extendedIndex * Ckzg.BytesPerCell, Ckzg.BytesPerCell)
                : HighHalf.AsSpan((extendedIndex - HalfCellCount) * Ckzg.BytesPerCell, Ckzg.BytesPerCell);
        }
    }

    protected internal readonly record struct BlobCellsCandidate(ShardBlobNetworkWrapper Wrapper, int BlobIndex);
}
