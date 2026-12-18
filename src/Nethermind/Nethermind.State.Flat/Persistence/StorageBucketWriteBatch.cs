// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.State.Flat.Migration;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Wraps a block persistence batch of a layout with buckets so it leaves out every storage node it writes whose subtree is
/// known to hold one to bucket-size slots, deleting a node stored at its path instead.
/// </summary>
/// <remarks>
/// The count of a node comes from <see cref="StorageBucketCounts"/>, with no read: the counts of its children by hash, which
/// a read that rebuilt their bucket or an earlier decision recorded, and the leaves of its embedded children. The non-leaf
/// storage nodes are held until the batch is disposed and decided in reverse, children before their parents, as a batch
/// writes each account's nodes parents first; each decided count is recorded for the next. A node with a child of unknown
/// count is written, which is always correct. A leaf flat cannot reproduce counts past the bucket size, so it keeps every
/// node above it. A range delete or a raw slot write stops the decisions, and the held nodes are written as they are.
/// </remarks>
internal sealed class StorageBucketWriteBatch(IPersistence.IWriteBatch inner, BaseTriePersistence.WriteBatch trie, int bucketSlots, StorageBucketCounts counts)
    : IPersistence.IWriteBatch
{
    /// <summary>Probe (not for merge): the decisions of the last batch.</summary>
    internal static string LastProbe = "";

    private readonly List<(ValueHash256 Address, TreePath Path, byte[] Rlp)> _nodes = [];
    private bool _disabled;
    private bool _aborted;

    public void SelfDestruct(Address addr) => inner.SelfDestruct(addr);

    public void SetAccount(Address addr, Account? account) => inner.SetAccount(addr, account);

    public void SetSlimAccount(Address addr, scoped ReadOnlySpan<byte> slimRlp) => inner.SetSlimAccount(addr, slimRlp);

    public void SetStorage(Address addr, in UInt256 slot, in UInt256? value) => inner.SetStorage(addr, slot, value);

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

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        long elided = 0, elidedBytes = 0;
        KnownChildren children = new(counts);
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            (ValueHash256 address, TreePath path, byte[] rlp) = _nodes[i];
            int slots = Math.Min(StorageTrieBuckets.CountSlots(rlp, path, bucketSlots, ref children), bucketSlots + 1);
            counts.Record(ValueKeccak.Compute(rlp), slots);
            if (slots >= 1 && slots <= bucketSlots)
            {
                elided++;
                elidedBytes += rlp.Length;
                trie.DeleteStorageTrieNodeIfStored(address, path);
            }
            else inner.SetStorageTrieNode(address, path, rlp);
        }

        LastProbe = $"held={_nodes.Count} elided={elided} elidedBytes={elidedBytes} decideMs={System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0}";
        _nodes.Clear();
    }

    /// <summary>Counts a child by hash from the recorded counts; an unknown one counts past the limit.</summary>
    private readonly struct KnownChildren(StorageBucketCounts counts) : StorageTrieBuckets.IHashedChildSlots
    {
        public int Count(in TreePath childPath, in ChildRef child, int limit) => counts.TryGet(child.Data, out int slots) ? slots : limit + 1;
    }
}
