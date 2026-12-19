// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.State.Flat.Migration;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Wraps a block persistence batch of a layout with buckets so it leaves out the storage nodes it writes whose subtrees hold
/// one to bucket-size slots in the batch's post-state, deleting a node stored at its path instead, with no range read.
/// </summary>
/// <remarks>
/// The non-leaf storage nodes are held until the batch is disposed and decided in reverse, children before their parents, as a
/// batch writes each account's nodes parents first. A node's count comes from <see cref="StorageBucketCounts"/>: the counts of
/// its children by hash, recorded by the reads that rebuilt their buckets and by earlier decisions, and the leaves of its
/// embedded children. Each count is recorded. A leaf flat cannot reproduce counts past the bucket size, so it keeps every node
/// above it.
/// <para>
/// A node with a child of unknown count is stored when its slots, counting that child as one, are past the bucket size. Else it
/// is decided from the pre-batch trie and the slots the batch writes under its path. A node stored before the batch had more
/// slots than a bucket, or a leaf flat cannot reproduce, so with no slot deleted it is stored. A node not stored before was in a bucket, as one that did not exist needs a
/// slot inserted, so with no slot inserted it is left out. Any other node is stored, and once the batch commits it is queued for
/// <see cref="StorageBucketCleanup"/>, which deletes it later when it is a bucket.
/// </para>
/// A range delete or a raw slot write stops the decisions, and the held nodes are written as they are.
/// </remarks>
internal sealed class StorageBucketWriteBatch(IPersistence.IWriteBatch inner, BaseFlatPersistence.Reader preState, BaseTriePersistence.WriteBatch trie,
    int bucketSlots, StorageBucketCounts counts, StorageBucketCleanup? cleanup) : IPersistence.IWriteBatch
{
    private enum Unknown { Store, LeaveOut, StoreAndQueue }

    private readonly Dictionary<ValueHash256, AccountChanges> _changes = [];
    // The held nodes' RLP, back to back in one pooled buffer.
    private readonly List<(ValueHash256 Address, TreePath Path, int Offset, int Length)> _nodes = [];
    private byte[] _held = ArrayPool<byte>.Shared.Rent(1 << 16);
    private int _heldLength;
    private readonly List<StorageBucketCleanup.Entry> _queued = [];
    private bool _disabled;
    private bool _aborted;

    /// <summary>The slots this batch writes to one account, and whether it clears the account's storage first.</summary>
    private sealed class AccountChanges
    {
        public readonly Dictionary<ValueHash256, StorageTrieBuckets.Slot> Slots = [];
        public bool Cleared;
        public StorageTrieBuckets.Slot[] Sorted = [];

        /// <summary>By sorted slot: 0 not looked up yet, 1 a slot the pre-batch flat storage lacks, 2 one it holds.</summary>
        public byte[] Inserted = [];

        public void Sort()
        {
            Sorted = new StorageTrieBuckets.Slot[Slots.Count];
            Inserted = new byte[Slots.Count];
            Slots.Values.CopyTo(Sorted, 0);
            Array.Sort(Sorted, static (a, b) => a.Key.CompareTo(b.Key));
        }

        /// <summary>The index of the first written slot at or above <paramref name="key"/>.</summary>
        public int LowerBound(in ValueHash256 key)
        {
            int lo = 0, hi = Sorted.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (Sorted[mid].Key.CompareTo(key) < 0) lo = mid + 1;
                else hi = mid;
            }

            return lo;
        }
    }

    private AccountChanges Changes(in ValueHash256 address)
    {
        if (!_changes.TryGetValue(address, out AccountChanges? changes)) _changes[address] = changes = new AccountChanges();
        return changes;
    }

    public void SelfDestruct(Address addr)
    {
        inner.SelfDestruct(addr);
        AccountChanges changes = Changes(addr.ToAccountPath);
        changes.Slots.Clear();
        changes.Cleared = true;
    }

    public void SetAccount(Address addr, Account? account) => inner.SetAccount(addr, account);

    public void SetSlimAccount(Address addr, scoped ReadOnlySpan<byte> slimRlp) => inner.SetSlimAccount(addr, slimRlp);

    public void SetStorage(Address addr, in UInt256 slot, in UInt256? value)
    {
        inner.SetStorage(addr, slot, value);
        ValueHash256 key = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(slot, ref key);
        StorageTrieBuckets.Slot written = new() { Key = key };
        if (value is { IsZero: false } word)
        {
            EvmWord bytes = default;
            ReadOnlySpan<byte> minimal = word.ToMinimalBigEndian(ref bytes);
            minimal.CopyTo(written.Value.BytesAsSpan);
            written.Length = (byte)minimal.Length;
        }

        Changes(addr.ToAccountPath).Slots[key] = written;
    }

    public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp) => inner.SetStateTrieNode(path, rlp);

    public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp)
    {
        if (_disabled || rlp.IsEmpty)
        {
            inner.SetStorageTrieNode(address, path, rlp);
            return;
        }

        if (LeafRlp.IsLeaf(rlp))
        {
            counts.Record(ValueKeccak.Compute(rlp), LeafRlp.IsRebuildableStorageLeaf(rlp) ? 1 : bucketSlots + 1);
            inner.SetStorageTrieNode(address, path, rlp);
            return;
        }

        if (_heldLength + rlp.Length > _held.Length)
        {
            byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(_held.Length * 2, _heldLength + rlp.Length));
            _held.AsSpan(0, _heldLength).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_held);
            _held = larger;
        }

        rlp.CopyTo(_held.AsSpan(_heldLength));
        _nodes.Add((address, path, _heldLength, rlp.Length));
        _heldLength += rlp.Length;
    }

    public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue)
    {
        Disable();
        inner.SetStorageRawEncoded(addrHash, slotHash, rlpValue);
    }

    public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) => inner.SetAccountRaw(addrHash, account);

    public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) => inner.DeleteAccountRange(fromPath, toPath);

    public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath)
    {
        Disable();
        inner.DeleteStorageRange(addressHash, fromPath, toPath);
    }

    public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount)
    {
        Disable();
        inner.SelfDestructRange(fromPath, toPath, keptAccount);
    }

    public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to) => inner.DeleteStateTrieNodeRange(from, to);

    public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to)
    {
        Disable();
        inner.DeleteStorageTrieNodeRange(addressHash, from, to);
    }

    public void SetMigrationCursor(in MigrationCursor? cursor)
    {
        Disable();
        inner.SetMigrationCursor(cursor);
    }

    public void Abort()
    {
        _aborted = true;
        inner.Abort();
    }

    public void Dispose()
    {
        if (!_aborted) Decide();
        ArrayPool<byte>.Shared.Return(_held);
        _held = [];
        inner.Dispose();
        if (_aborted || cleanup is null) return;
        foreach (StorageBucketCleanup.Entry entry in _queued) cleanup.Enqueue(entry);
    }

    /// <summary>Writes the held nodes as they are and decides no more.</summary>
    private void Disable()
    {
        if (_disabled) return;
        _disabled = true;
        foreach ((ValueHash256 address, TreePath path, int offset, int length) in _nodes) inner.SetStorageTrieNode(address, path, _held.AsSpan(offset, length));
        _nodes.Clear();
    }

    private void Decide()
    {
        if (_disabled || _nodes.Count == 0) return;

        foreach (AccountChanges changes in _changes.Values) changes.Sort();
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            (ValueHash256 address, TreePath path, int offset, int length) = _nodes[i];
            ReadOnlySpan<byte> rlp = _held.AsSpan(offset, length);
            KnownChildren children = new(counts);
            int slots = Math.Min(StorageTrieBuckets.CountSlots(rlp, path, bucketSlots, ref children), bucketSlots + 1);
            if (!children.AnyUnknown || slots > bucketSlots)
            {
                counts.Record(ValueKeccak.Compute(rlp), slots);
                if (slots >= 1 && slots <= bucketSlots) trie.DeleteStorageTrieNodeIfStored(address, path);
                else inner.SetStorageTrieNode(address, path, rlp);
                continue;
            }

            switch (DecideUnknown(address, path))
            {
                case Unknown.LeaveOut:
                    break;
                case Unknown.Store:
                    counts.Record(ValueKeccak.Compute(rlp), bucketSlots + 1);
                    inner.SetStorageTrieNode(address, path, rlp);
                    break;
                default:
                    inner.SetStorageTrieNode(address, path, rlp);
                    _queued.Add(new StorageBucketCleanup.Entry(address, path, rlp.ToArray()));
                    break;
            }
        }

        _nodes.Clear();
    }

    /// <summary>Decides a node of unknown count from whether it was stored before the batch and the slots the batch writes under it.</summary>
    private Unknown DecideUnknown(in ValueHash256 address, in TreePath path)
    {
        _changes.TryGetValue(address, out AccountChanges? changes);
        if (changes is { Cleared: true }) return Unknown.StoreAndQueue;

        ValueHash256 lower = path.ToLowerBoundPath();
        ValueHash256 upper = path.ToUpperBoundPath();
        StorageTrieBuckets.Slot[] written = changes?.Sorted ?? [];
        int first = changes?.LowerBound(lower) ?? 0;
        if (trie.IsStorageTrieNodeStored(address, path))
        {
            for (int i = first; i < written.Length && written[i].Key.CompareTo(upper) <= 0; i++)
            {
                if (written[i].Length == 0) return Unknown.StoreAndQueue;
            }

            return Unknown.Store;
        }

        for (int i = first; i < written.Length && written[i].Key.CompareTo(upper) <= 0; i++)
        {
            if (written[i].Length != 0 && IsInsert(address, changes!, i)) return Unknown.StoreAndQueue;
        }

        return Unknown.LeaveOut;
    }

    /// <summary>Whether the written slot at <paramref name="index"/> is absent from the pre-batch flat storage, looked up once per batch.</summary>
    private bool IsInsert(in ValueHash256 address, AccountChanges changes, int index)
    {
        if (changes.Inserted[index] == 0)
        {
            UInt256 value = default;
            changes.Inserted[index] = !preState.TryGetStorage(address, changes.Sorted[index].Key, ref value) || value.IsZero ? (byte)1 : (byte)2;
        }

        return changes.Inserted[index] == 1;
    }

    /// <summary>Counts a child by hash from the recorded counts, noting when one is unknown.</summary>
    /// <remarks>An unknown child counts as one slot, the fewest a node referenced by hash holds, so the total is a lower bound.</remarks>
    private struct KnownChildren(StorageBucketCounts counts) : StorageTrieBuckets.IHashedChildSlots
    {
        public bool AnyUnknown;

        public int Count(in TreePath childPath, in ChildRef child, int limit)
        {
            if (counts.TryGet(child.Data, out int slots)) return slots;
            AnyUnknown = true;
            return 1;
        }
    }
}
