// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Snap;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Sync.Snap;

/// <summary>
/// ISnapTree adapter for flat snap sync (storage).
/// Owns reader (for IsPersisted) and writeBatch (for commits), disposing them on Dispose.
/// </summary>
/// <param name="bucketSlots">The most slots of a node the persisted layout rebuilds from flat storage instead of storing; 0 for none.</param>
public class FlatSnapStorageTree(
    IPersistence.IPersistenceReader reader,
    IPersistence.IAtomicPersistenceBatch writeBatch,
    Hash256 addressHash,
    bool enableDoubleWriteCheck,
    bool enableNodeDoubleWriteCheck,
    ILogManager logManager,
    int bucketSlots = 0)
    : ISnapTree<PathWithStorageSlot>, SnapNodeRecordStore.IBoundaryCleanup, SnapBoundaryCleaner.IRangeDeleter
{
    private readonly ILogger _logger = logManager.GetClassLogger<FlatSnapStorageTree>();
    private readonly SnapNodeRecordStore _store = new(reader, writeBatch, addressHash, enableNodeDoubleWriteCheck, bucketSlots);
    private bool _disposed;
    private IReadOnlyList<PathWithStorageSlot>? _pendingEntries;
    private (ValueHash256 Start, ValueHash256 End, bool Empty)? _cleanupRangeProbe;
    internal Action? BeforeCleanup { get; set; }

    public Hash256 RootHash => _store.RootHash;

    public void SetRootFromProof(IByteArrayList proofs, IReadOnlyList<SnapProofNode> nodes) => _store.SetRootFromProof(proofs, nodes);

    public bool IsPersisted(in TreePath path, in ValueHash256 keccak) => _store.IsPersisted(path, keccak);

    public void BulkSetAndUpdateRootHash(IReadOnlyList<PathWithStorageSlot> entries)
    {
        _pendingEntries = entries;
        _store.BulkSet(entries);
    }

    /// <remarks>
    /// The nodes, with the boundary cleanup, go to the batch before the entries, so the cleanup's probe of the batch is
    /// its first call; see <see cref="IsCleanupRangeEmpty"/>. The batch is then published as a whole.
    /// </remarks>
    public bool Commit(ValueHash256 lowerBound, ValueHash256 upperBound)
    {
        bool isRootPersisted = _store.Commit(lowerBound, upperBound, skipRoot: false);

        if (_pendingEntries is not null)
        {
            for (int i = 0; i < _pendingEntries.Count; i++)
            {
                PathWithStorageSlot slot = _pendingEntries[i];
                if (slot.Path <= upperBound)
                {
                    if (enableDoubleWriteCheck)
                    {
                        UInt256 existing = default;
                        if (reader.TryGetStorageRaw(addressHash, slot.Path, ref existing))
                            throw new Exception($"Double storage flat write. address:{addressHash} slot:{slot.Path} firstEntry:{_pendingEntries[0].Path} lastEntry:{_pendingEntries[_pendingEntries.Count - 1].Path} upperBound:{upperBound}");
                    }
                    // slot.SlotRlpValue is already RLP(stripped) — the on-disk format when wrapping is on,
                    // so this avoids a decode + re-encode round-trip.
                    writeBatch.SetStorageRawEncoded(addressHash, slot.Path, slot.SlotRlpValue);
                }
            }
        }

        writeBatch.Commit();
        return isRootPersisted;
    }

    /// <inheritdoc/>
    public void SetCleanupBounds(in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd) => _store.SetCleanupBounds(this, cleanupStart, cleanupEnd);

    /// <inheritdoc cref="SnapBoundaryCleaner.DeleteOutsideChildren"/>
    public void DeleteOutsideChildren(in TreePath path, TrieNode node, in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd)
    {
        if (!IsCleanupRangeEmpty(cleanupStart, cleanupEnd) && MayHoldData(path, cleanupStart, cleanupEnd))
            SnapBoundaryCleaner.DeleteOutsideChildren(path, node, this, cleanupStart, cleanupEnd);
    }

    bool SnapNodeRecordStore.IBoundaryCleanup.MayDelete(in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd) =>
        !IsCleanupRangeEmpty(cleanupStart, cleanupEnd);

    void SnapNodeRecordStore.IBoundaryCleanup.DeleteOutsideCompleteTree(in TreePath path, TrieNode node, in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd)
    {
        if (!IsCleanupRangeEmpty(cleanupStart, cleanupEnd))
            SnapBoundaryCleaner.DeleteOutsideCompleteTree(path, node, this, cleanupStart, cleanupEnd);
    }

    /// <summary>
    /// Whether the batch holds no slot and no trie node of this account in <c>[cleanupStart, cleanupEnd]</c>, so cleanup
    /// within those bounds, under any node, could delete nothing.
    /// </summary>
    /// <remarks>
    /// Every range the cleaner deletes, and every single node it deletes, lies within the subtree of the node it cleans
    /// clipped to the cleanup bounds. When the batch's range deletes would find nothing there, the walk could only write
    /// tombstones over keys that do not exist and would never invalidate the checkpoint, so it is skipped. That is every
    /// commit for an account with nothing stored yet, which on a fresh sync is nearly all of them; the walk otherwise
    /// costs a few range scans and dozens of tombstones per slot.
    /// <para>
    /// The probe sees the batch's snapshot, so keys another batch writes after it are not seen. The range deletes miss
    /// them too; only the walk's blind single-node tombstones would have removed one, and only when that other batch
    /// committed first. The snapshot is also why the answer, asked once per commit, holds for every boundary node.
    /// </para>
    /// </remarks>
    private bool IsCleanupRangeEmpty(in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd)
    {
        if (_cleanupRangeProbe is not { } probe || probe.Start != cleanupStart || probe.End != cleanupEnd)
        {
            probe = (cleanupStart, cleanupEnd,
                cleanupStart > cleanupEnd || writeBatch.IsStorageRangeEmpty(addressHash.ValueHash256, cleanupStart, cleanupEnd));
            _cleanupRangeProbe = probe;
        }

        return probe.Empty;
    }

    /// <summary>
    /// Whether the batch holds a slot or a trie node of this account that cleanup under <paramref name="path"/> could
    /// delete; see <see cref="IsCleanupRangeEmpty"/>.
    /// </summary>
    private bool MayHoldData(in TreePath path, in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd)
    {
        ValueHash256 from = path.ToLowerBoundPath();
        ValueHash256 to = path.ToUpperBoundPath();
        if (from < cleanupStart) from = cleanupStart;
        if (to > cleanupEnd) to = cleanupEnd;
        return from <= to && !writeBatch.IsStorageRangeEmpty(addressHash.ValueHash256, from, to);
    }

    void SnapBoundaryCleaner.IRangeDeleter.DeleteNode(in TreePath path)
    {
        if (BeforeCleanup is not null && reader.TryLoadStorageRlp(addressHash, path, ReadFlags.None, static (_, _) => { }, 0))
            InvalidateCheckpoint();
        writeBatch.DeleteStorageTrieNode(addressHash, path);
    }

    byte[]? SnapBoundaryCleaner.IRangeDeleter.LoadNode(in TreePath path)
    {
        if (_store.LoadCommittedChild(path) is { } committed) return committed;

        byte[]? rlp = null;
        reader.TryLoadStorageRlp(addressHash, path, ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp));
        return rlp;
    }

    void SnapBoundaryCleaner.IRangeDeleter.DeleteRange(in ValueHash256 from, in ValueHash256 to)
    {
        ValueHash256 address = addressHash.ValueHash256;
        if (BeforeCleanup is not null)
        {
            using IPersistence.IFlatIterator slots = reader.CreateStorageIterator(address, from, to);
            if (slots.MoveNext()) InvalidateCheckpoint();
        }
        writeBatch.DeleteStorageRange(address, from, to);
        writeBatch.DeleteStorageTrieNodeRange(address, from, to, BeforeCleanup);
    }

    private void InvalidateCheckpoint()
    {
        BeforeCleanup?.Invoke();
        BeforeCleanup = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _store.Dispose();
        try
        {
            writeBatch.Dispose();
        }
        catch (Exception exception)
        {
            if (_logger.IsError) _logger.Error("Failed to release the storage transaction.", exception);
        }
        try
        {
            reader.Dispose();
        }
        catch (Exception exception)
        {
            if (_logger.IsError) _logger.Error("Failed to release the storage reader.", exception);
        }
    }
}
