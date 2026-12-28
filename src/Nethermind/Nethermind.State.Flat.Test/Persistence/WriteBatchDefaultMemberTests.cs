// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.Trie;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test.Persistence;

/// <summary>
/// Batches written against the earlier member set, without the range probes and the range delete with a callback,
/// still build and get the conservative behaviour.
/// </summary>
[TestFixture]
public class WriteBatchDefaultMemberTests
{
    private static readonly ValueHash256 Address = Keccak.Compute("address").ValueHash256;
    private static readonly ValueHash256 From = Keccak.Compute("from").ValueHash256;
    private static readonly ValueHash256 To = Keccak.Compute("to").ValueHash256;

    [Test]
    public void Write_batch_range_delete_with_callback_runs_callback_then_deletes()
    {
        List<string> calls = [];
        IPersistence.IWriteBatch batch = new EarlierWriteBatch(calls);

        batch.DeleteStorageTrieNodeRange(Address, From, To, () => calls.Add("before"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(new[] { "before", "delete" }));
            Assert.That(batch.IsStorageRangeEmpty(Address, From, To), Is.False);
        }
    }

    [Test]
    public void Trie_write_batch_defaults_delete_through_earlier_member_and_never_report_empty()
    {
        List<string> calls = [];
        EarlierTrieWriteBatch batch = new(calls);

        DeleteWithCallback(ref batch, () => calls.Add("before"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(new[] { "before", "delete" }));
            Assert.That(IsTrieRangeEmpty(ref batch), Is.False);
            Assert.That(IsFlatRangeEmpty(new EarlierFlatWriteBatch()), Is.False);
            Assert.That(IsHashedFlatRangeEmpty(new EarlierHashedFlatWriteBatch()), Is.False);
        }
    }

    private static void DeleteWithCallback<T>(ref T batch, Action beforeDelete) where T : struct, BasePersistence.ITrieWriteBatch =>
        batch.DeleteStorageTrieNodeRange(Address, From, To, beforeDelete);

    private static bool IsTrieRangeEmpty<T>(ref T batch) where T : struct, BasePersistence.ITrieWriteBatch =>
        batch.IsStorageTrieNodeRangeEmpty(Address, From, To);

    private static bool IsFlatRangeEmpty<T>(T batch) where T : BasePersistence.IFlatWriteBatch =>
        batch.IsStorageRangeEmpty(Address, From, To);

    private static bool IsHashedFlatRangeEmpty<T>(T batch) where T : BasePersistence.IHashedFlatWriteBatch =>
        batch.IsStorageRangeEmpty(Address, From, To);

    private sealed class EarlierWriteBatch(List<string> calls) : IPersistence.IWriteBatch
    {
        public void SelfDestruct(Address addr) { }
        public void SetAccount(Address addr, Account? account) { }
        public void SetStorage(Address addr, in UInt256 slot, in UInt256? value) { }
        public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp) { }
        public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp) { }
        public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue) { }
        public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) { }
        public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) { }
        public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) { }
        public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount) { }
        public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to) { }
        public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) => calls.Add("delete");
        public void SetMigrationCursor(in MigrationCursor? cursor) { }
        public void Dispose() { }
    }

    private struct EarlierTrieWriteBatch(List<string> calls) : BasePersistence.ITrieWriteBatch
    {
        public readonly void SelfDestruct(in ValueHash256 address) { }
        public readonly void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount) { }
        public readonly void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp) { }
        public readonly void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp) { }
        public readonly void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to) { }
        public readonly void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) => calls.Add("delete");
    }

    private struct EarlierFlatWriteBatch : BasePersistence.IFlatWriteBatch
    {
        public readonly void SelfDestruct(Address addr) { }
        public readonly void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount) { }
        public readonly void SetAccount(Address addr, Account? account) { }
        public readonly void SetSlimAccount(Address addr, scoped ReadOnlySpan<byte> slimRlp) { }
        public readonly void SetStorage(Address addr, in UInt256 slot, in UInt256? value) { }
        public readonly void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue) { }
        public readonly void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) { }
        public readonly void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) { }
        public readonly void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) { }
    }

    private struct EarlierHashedFlatWriteBatch : BasePersistence.IHashedFlatWriteBatch
    {
        public readonly void SelfDestruct(in ValueHash256 address) { }
        public readonly void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount) { }
        public readonly void RemoveAccount(in ValueHash256 address) { }
        public readonly void SetAccount(in ValueHash256 address, ReadOnlySpan<byte> value) { }
        public readonly void SetStorage(in ValueHash256 address, in ValueHash256 slotHash, in UInt256? value) { }
        public readonly void SetStorageEncoded(in ValueHash256 address, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue) { }
        public readonly void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) { }
        public readonly void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) { }
    }
}
