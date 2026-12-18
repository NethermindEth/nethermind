// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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
/// Wraps a block persistence batch of a layout with buckets so it leaves out every storage node it writes whose subtree holds
/// one to bucket-size slots in the batch's post-state, deleting a node stored at its path instead.
/// </summary>
/// <remarks>
/// The non-leaf storage nodes are held until the batch is disposed and decided in reverse, children before their parents, as a
/// batch writes each account's nodes parents first. A node's count comes first from <see cref="StorageBucketCounts"/>, with no
/// read: the counts of its children by hash, recorded by the reads that rebuilt their buckets and by earlier decisions, and the
/// leaves of its embedded children. Only a node with a child of unknown count whose known slots are within the bucket size is
/// read: rebuilt from its post-state slots, the pre-batch flat slots under its path merged with the slots the batch writes,
/// and left out only when the rebuild is the node written, byte for byte. Each decided count is recorded. A leaf flat cannot
/// reproduce counts past the bucket size, so it keeps every node above it. A range delete or a raw slot write stops the
/// decisions, and the held nodes are written as they are.
/// </remarks>
internal sealed class StorageBucketWriteBatch(IPersistence.IWriteBatch inner, BaseFlatPersistence.Reader preState, BaseTriePersistence.WriteBatch trie,
    int bucketSlots, StorageBucketCounts counts) : IPersistence.IWriteBatch
{
    private readonly Dictionary<ValueHash256, AccountChanges> _changes = [];
    private readonly List<(ValueHash256 Address, TreePath Path, byte[] Rlp)> _nodes = [];
    private bool _disabled;
    private bool _aborted;

    /// <summary>The slots this batch writes to one account, and whether it clears the account's storage first.</summary>
    private sealed class AccountChanges
    {
        public readonly Dictionary<ValueHash256, StorageTrieBuckets.Slot> Slots = [];
        public bool Cleared;
        public StorageTrieBuckets.Slot[] Sorted = [];

        public void Sort()
        {
            Sorted = new StorageTrieBuckets.Slot[Slots.Count];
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

        _nodes.Add((address, path, rlp.ToArray()));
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
        inner.Dispose();
    }

    /// <summary>Writes the held nodes as they are and decides no more.</summary>
    private void Disable()
    {
        if (_disabled) return;
        _disabled = true;
        foreach ((ValueHash256 address, TreePath path, byte[] rlp) in _nodes) inner.SetStorageTrieNode(address, path, rlp);
        _nodes.Clear();
    }

    private void Decide()
    {
        if (_disabled || _nodes.Count == 0) return;

        foreach (AccountChanges changes in _changes.Values) changes.Sort();
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            (ValueHash256 address, TreePath path, byte[] rlp) = _nodes[i];
            KnownChildren children = new(counts);
            int slots = Math.Min(StorageTrieBuckets.CountSlots(rlp, path, bucketSlots, ref children), bucketSlots + 1);
            bool read = children.AnyUnknown && slots <= bucketSlots;
            if (read) slots = CountByRebuild(address, path, rlp);

            counts.Record(ValueKeccak.Compute(rlp), slots);
            if (slots >= 1 && slots <= bucketSlots)
            {
                System.Threading.Interlocked.Increment(ref read ? ref Metrics._bucketElidedByRead : ref Metrics._bucketElidedFromCounts);
                trie.DeleteStorageTrieNodeIfStored(address, path);
            }
            else
            {
                System.Threading.Interlocked.Increment(ref read ? ref Metrics._bucketStoredByRead : ref Metrics._bucketStoredFromCounts);
                inner.SetStorageTrieNode(address, path, rlp);
            }
        }

        _nodes.Clear();
    }

    /// <summary>Counts a child by hash from the recorded counts, noting when one is unknown.</summary>
    private struct KnownChildren(StorageBucketCounts counts) : StorageTrieBuckets.IHashedChildSlots
    {
        public bool AnyUnknown;

        public int Count(in TreePath childPath, in ChildRef child, int limit)
        {
            if (counts.TryGet(child.Data, out int slots)) return slots;
            AnyUnknown = true;
            return 0;
        }
    }

    /// <summary>The slots of the node <paramref name="rlp"/> at <paramref name="path"/> when it is rebuilt exactly from its post-state slots.</summary>
    /// <returns>The count, one to the bucket size; or one past it when there are more slots or the rebuild differs.</returns>
    private int CountByRebuild(in ValueHash256 address, in TreePath path, byte[] rlp)
    {
        Span<StorageTrieBuckets.Slot> slots = stackalloc StorageTrieBuckets.Slot[bucketSlots + 1];
        int count = CollectPostState(address, path, slots);
        if (count == 0 || count > bucketSlots) return bucketSlots + 1;

        Span<byte> rebuilt = stackalloc byte[StorageTrieBuckets.MaxNodeLength];
        int length = StorageTrieBuckets.WriteNode(slots[..count], path.Length, rebuilt);
        return rebuilt[..length].SequenceEqual(rlp) ? count : bucketSlots + 1;
    }

    /// <summary>Merges the pre-batch flat slots under <paramref name="path"/> with the slots this batch writes, in key order.</summary>
    /// <returns>The non-zero slots, up to the length of <paramref name="slots"/>.</returns>
    private int CollectPostState(in ValueHash256 address, in TreePath path, Span<StorageTrieBuckets.Slot> slots)
    {
        ValueHash256 lower = path.ToLowerBoundPath();
        ValueHash256 upper = path.ToUpperBoundPath();
        _changes.TryGetValue(address, out AccountChanges? changes);
        StorageTrieBuckets.Slot[] written = changes?.Sorted ?? [];
        int next = changes?.LowerBound(lower) ?? 0;
        int count = 0;

        if (changes is not { Cleared: true })
        {
            using IPersistence.IFlatIterator iterator = preState.CreateStorageIterator(address, lower, upper);
            while (iterator.MoveNext())
            {
                ValueHash256 key = iterator.CurrentKey;
                for (; next < written.Length && written[next].Key.CompareTo(key) < 0; next++)
                {
                    if (!Add(written[next], slots, ref count)) return count;
                }

                if (next < written.Length && written[next].Key == key)
                {
                    if (!Add(written[next++], slots, ref count)) return count;
                    continue;
                }

                ReadOnlySpan<byte> value = iterator.CurrentValue.WithoutLeadingZeros();
                if (value.IsEmpty) continue;
                if (value.Length > ValueHash256.MemorySize) return slots.Length;
                StorageTrieBuckets.Slot slot = new() { Key = key, Length = (byte)value.Length };
                value.CopyTo(slot.Value.BytesAsSpan);
                if (!Add(slot, slots, ref count)) return count;
            }
        }

        for (; next < written.Length && written[next].Key.CompareTo(upper) <= 0; next++)
        {
            if (!Add(written[next], slots, ref count)) return count;
        }

        return count;
    }

    /// <returns>False once the slots are full, past the bucket size.</returns>
    private static bool Add(in StorageTrieBuckets.Slot slot, Span<StorageTrieBuckets.Slot> slots, ref int count)
    {
        if (slot.Length == 0) return true;
        slots[count++] = slot;
        return count < slots.Length;
    }
}
