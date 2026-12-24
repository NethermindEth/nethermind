// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.State.Flat.Migration;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Wraps a block persistence batch of a layout with buckets so it leaves out the storage nodes whose subtrees hold one to
/// bucket-size slots, from the slot code each node's record carries, with no read.
/// </summary>
/// <remarks>
/// A block commit counts the slots under the storage nodes it writes from the counts of the nodes it changed: a node rebuilt
/// from a bucket carries its exact count, and a commit adds the slots it inserts and removes the ones it deletes. A node of
/// unknown count, such as one read as stored, or one written without a code, is stored. A left-out node is deleted without
/// a read, as the node at its path may be stored from before.
/// <para>A range delete or a raw slot write stores every later node as it is.</para>
/// </remarks>
internal sealed class StorageBucketWriteBatch(IPersistence.IWriteBatch inner, BaseTriePersistence.WriteBatch trie, int bucketSlots) : IPersistence.IWriteBatch
{
    private bool _disabled;

    public void SelfDestruct(Address addr) => inner.SelfDestruct(addr);

    public void SetAccount(Address addr, Account? account) => inner.SetAccount(addr, account);

    public void SetSlimAccount(Address addr, scoped ReadOnlySpan<byte> slimRlp) => inner.SetSlimAccount(addr, slimRlp);

    public void SetStorage(Address addr, in UInt256 slot, in UInt256? value) => inner.SetStorage(addr, slot, value);

    public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp) => inner.SetStateTrieNode(path, rlp);

    public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp) => inner.SetStorageTrieNode(address, path, rlp);

    public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp, byte slotCode)
    {
        if (_disabled || rlp.IsEmpty || LeafRlp.IsLeaf(rlp))
        {
            inner.SetStorageTrieNode(address, path, rlp);
            return;
        }

        if (NodeRecordCodec.TryGetSlots(slotCode, out int slots) && slots >= 1 && slots <= bucketSlots)
        {
            trie.DeleteStorageTrieNode(address, path);
            return;
        }

        inner.SetStorageTrieNode(address, path, rlp);
    }

    public void DeleteStateTrieNode(in TreePath path) => inner.DeleteStateTrieNode(path);

    public void DeleteStorageTrieNode(in ValueHash256 address, in TreePath path) => inner.DeleteStorageTrieNode(address, path);

    public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue)
    {
        _disabled = true;
        inner.SetStorageRawEncoded(addrHash, slotHash, rlpValue);
    }

    public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) => inner.SetAccountRaw(addrHash, account);

    public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) => inner.DeleteAccountRange(fromPath, toPath);

    public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath)
    {
        _disabled = true;
        inner.DeleteStorageRange(addressHash, fromPath, toPath);
    }

    public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount)
    {
        _disabled = true;
        inner.SelfDestructRange(fromPath, toPath, keptAccount);
    }

    public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to) => inner.DeleteStateTrieNodeRange(from, to);

    public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to)
    {
        _disabled = true;
        inner.DeleteStorageTrieNodeRange(addressHash, from, to);
    }

    public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to, Action? beforeDelete)
    {
        _disabled = true;
        inner.DeleteStorageTrieNodeRange(addressHash, from, to, beforeDelete);
    }

    public bool IsStorageRangeEmpty(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) => inner.IsStorageRangeEmpty(addressHash, from, to);

    public void SetMigrationCursor(in MigrationCursor? cursor)
    {
        _disabled = true;
        inner.SetMigrationCursor(cursor);
    }

    public void Abort() => inner.Abort();

    public void Dispose() => inner.Dispose();
}
