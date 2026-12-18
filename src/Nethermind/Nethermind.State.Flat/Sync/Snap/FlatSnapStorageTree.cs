// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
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
public class FlatSnapStorageTree(IPersistence.IPersistenceReader reader, IPersistence.IWriteBatch writeBatch, Hash256 addressHash, bool enableDoubleWriteCheck, bool enableNodeDoubleWriteCheck,
    int bucketSlots = 0) : ISnapTree<PathWithStorageSlot>
{
    private readonly SnapNodeRecordStore _store = new(reader, writeBatch, addressHash, enableNodeDoubleWriteCheck, bucketSlots);
    private IReadOnlyList<PathWithStorageSlot>? _pendingEntries;

    public Hash256 RootHash => _store.RootHash;

    public void SetRootFromProof(IByteArrayList proofs, IReadOnlyList<SnapProofNode> nodes) => _store.SetRootFromProof(proofs, nodes);

    public bool IsPersisted(in TreePath path, in ValueHash256 keccak) => _store.IsPersisted(path, keccak);

    public void BulkSetAndUpdateRootHash(IReadOnlyList<PathWithStorageSlot> entries)
    {
        _pendingEntries = entries;
        _store.BulkSet(entries);
    }

    public bool Commit(ValueHash256 lowerBound, ValueHash256 upperBound)
    {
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

        return _store.Commit(lowerBound, upperBound, skipRoot: false);
    }

    public void Dispose()
    {
        _store.Dispose();
        writeBatch.Dispose();
        reader.Dispose();
    }
}
