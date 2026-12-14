// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using NUnit.Framework;

namespace Nethermind.Trie.Test;

[TestFixture(INodeStorage.KeyScheme.Hash)]
[TestFixture(INodeStorage.KeyScheme.HalfPath)]
[Parallelizable(ParallelScope.All)]
public class NodeStorageTests(INodeStorage.KeyScheme currentKeyScheme)
{
    [Test]
    public void Batch_delete_removes_only_the_half_path_key([Values] bool storageTrie)
    {
        TestMemDb db = new();
        NodeStorage storage = new(db, currentKeyScheme);
        Hash256? address = storageTrie ? TestItem.KeccakB : null;
        TreePath path = TreePath.FromHexString("123456");
        byte[] pathKey = NodeStorage.GetHalfPathNodeStoragePath(address, path, TestItem.KeccakA);
        db[TestItem.KeccakA.Bytes] = [1];
        db[pathKey] = [2];

        using (INodeStorage.IWriteBatch batch = storage.StartWriteBatch())
        {
            batch.Set(address, path, TestItem.KeccakA, default, WriteFlags.None);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(db[pathKey], Is.Null);
            Assert.That(db[TestItem.KeccakA.Bytes], Is.EqualTo(new byte[] { 1 }));
        }
    }

    [Test]
    public void Should_StoreAndRead()
    {
        TestMemDb testDb = new();
        NodeStorage nodeStorage = new(testDb, currentKeyScheme);

        Assert.That(nodeStorage.KeyExists(null, TreePath.Empty, TestItem.KeccakA), Is.False);
        nodeStorage.Set(null, TreePath.Empty, TestItem.KeccakA, TestItem.KeccakA.BytesToArray());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodeStorage.Get(null, TreePath.Empty, TestItem.KeccakA), Is.EqualTo(TestItem.KeccakA.BytesToArray()));
            Assert.That(TryGetCopy(nodeStorage, null, TestItem.KeccakA), Is.EqualTo(TestItem.KeccakA.BytesToArray()));
            Assert.That(TryGetCopy(nodeStorage, null, Keccak.EmptyTreeHash), Is.EqualTo(Bytes.FromHexString("0x80")));
            Assert.That(nodeStorage.KeyExists(null, TreePath.Empty, TestItem.KeccakA), Is.True);
        }

        if (currentKeyScheme == INodeStorage.KeyScheme.Hash)
        {
            Assert.That(testDb[TestItem.KeccakA.Bytes], Is.Not.Null);
        }
        else if (currentKeyScheme == INodeStorage.KeyScheme.HalfPath)
        {
            Assert.That(testDb[NodeStorage.GetHalfPathNodeStoragePath(null, TreePath.Empty, TestItem.KeccakA)], Is.Not.Null);
        }
    }

    [Test]
    public void Should_StoreAndRead_WithStorage()
    {
        TestMemDb testDb = new();
        NodeStorage nodeStorage = new(testDb, currentKeyScheme);

        Assert.That(nodeStorage.KeyExists(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakA), Is.False);
        nodeStorage.Set(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakA, TestItem.KeccakA.BytesToArray());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodeStorage.Get(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakA), Is.EqualTo(TestItem.KeccakA.BytesToArray()));
            Assert.That(TryGetCopy(nodeStorage, TestItem.KeccakB, TestItem.KeccakA), Is.EqualTo(TestItem.KeccakA.BytesToArray()));
            Assert.That(nodeStorage.KeyExists(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakA), Is.True);
        }

        if (currentKeyScheme == INodeStorage.KeyScheme.Hash)
        {
            Assert.That(testDb[TestItem.KeccakA.Bytes], Is.Not.Null);
        }
        else if (currentKeyScheme == INodeStorage.KeyScheme.HalfPath)
        {
            Assert.That(testDb[NodeStorage.GetHalfPathNodeStoragePath(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakA)], Is.Not.Null);
        }
    }

    [Test]
    public void When_KeyNotExist_Should_TryBothKeyType()
    {
        TestMemDb testDb = new();
        NodeStorage nodeStorage = new(testDb, currentKeyScheme);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodeStorage.Get(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakA), Is.Null);
            Assert.That(TryGetCopy(nodeStorage, TestItem.KeccakB, TestItem.KeccakA), Is.Null);
        }

        testDb.KeyWasRead(TestItem.KeccakA.Bytes.ToArray(), times: 2);
        testDb.KeyWasRead(NodeStorage.GetHalfPathNodeStoragePath(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakA), times: 2);
    }

    [Test]
    public void When_EntryOfDifferentScheme_Should_StillBeAbleToRead()
    {
        TestMemDb testDb = new();
        NodeStorage nodeStorage = new(testDb, currentKeyScheme);

        if (currentKeyScheme == INodeStorage.KeyScheme.Hash)
        {
            testDb[NodeStorage.GetHalfPathNodeStoragePath(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakA)] =
                TestItem.KeccakA.BytesToArray();
        }
        else
        {
            testDb[TestItem.KeccakA.Bytes] = TestItem.KeccakA.BytesToArray();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodeStorage.Get(TestItem.KeccakB, TreePath.Empty, TestItem.KeccakA), Is.EqualTo(TestItem.KeccakA.BytesToArray()));
            Assert.That(TryGetCopy(nodeStorage, TestItem.KeccakB, TestItem.KeccakA), Is.EqualTo(TestItem.KeccakA.BytesToArray()));
        }
    }

    [TestCase(false, 0, "000000000000000000003333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(false, 1, "002000000000000000013333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(false, 4, "002222000000000000043333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(false, 5, "002222200000000000053333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(false, 6, "012222220000000000063333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(false, 10, "0122222222220000000a3333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(false, 32, "012222222222222222203333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(true, 0, "0211111111111111111111111111111111111111111111111111111111111111110000000000000000003333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(true, 1, "0211111111111111111111111111111111111111111111111111111111111111112000000000000000013333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(true, 5, "0211111111111111111111111111111111111111111111111111111111111111112222200000000000053333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(true, 10, "02111111111111111111111111111111111111111111111111111111111111111122222222220000000a3333333333333333333333333333333333333333333333333333333333333333")]
    [TestCase(true, 32, "0211111111111111111111111111111111111111111111111111111111111111112222222222222222203333333333333333333333333333333333333333333333333333333333333333")]
    public void Test_HalfPathEncoding(bool hasAddress, int pathLength, string expectedKey)
    {
        if (currentKeyScheme == INodeStorage.KeyScheme.Hash) return;

        Hash256? address = null;
        if (hasAddress)
        {
            address = new Hash256("1111111111111111111111111111111111111111111111111111111111111111");
        }

        TreePath path = new(new Hash256("2222222222222222222222222222222222222222222222222222222222222222"), 64);
        path.TruncateMut(pathLength);

        Hash256? hash = new("3333333333333333333333333333333333333333333333333333333333333333");

        Assert.That(NodeStorage.GetHalfPathNodeStoragePath(address, path, hash).ToHexString(), Is.EqualTo(expectedKey));
    }

    [TestCase(false, 3, ReadFlags.HintReadAhead)]
    [TestCase(false, 10, ReadFlags.HintReadAhead | ReadFlags.HintReadAhead2)]
    [TestCase(true, 3, ReadFlags.HintReadAhead | ReadFlags.HintReadAhead3)]
    public void Test_WhenReadaheadUseDifferentReadaheadOnDifferentSection(bool hasAddress, int pathLength, ReadFlags expectedReadFlags)
    {
        if (currentKeyScheme == INodeStorage.KeyScheme.Hash) return;

        TestMemDb testDb = new();
        NodeStorage nodeStorage = new(testDb, currentKeyScheme);

        Hash256? address = null;
        if (hasAddress)
        {
            address = new Hash256("1111111111111111111111111111111111111111111111111111111111111111");
        }

        TreePath path = new(new Hash256("2222222222222222222222222222222222222222222222222222222222222222"), 64);
        path.TruncateMut(pathLength);

        nodeStorage.Get(address, path, Keccak.Zero, ReadFlags.HintReadAhead);
        testDb.KeyWasReadWithFlags(NodeStorage.GetHalfPathNodeStoragePath(address, path, Keccak.Zero), expectedReadFlags);
    }

    /// <returns>A copy of the RLP <see cref="INodeStorage.TryGet{TArg}"/> passes, or null when it finds nothing.</returns>
    private static byte[]? TryGetCopy(INodeStorage nodeStorage, Hash256? address, Hash256 keccak)
    {
        byte[]? copy = null;
        nodeStorage.TryGet(address, TreePath.Empty, keccak, ReadFlags.None, static (rlp, result) => result[0] = rlp.ToArray(), new Span<byte[]?>(ref copy));
        return copy;
    }
}
