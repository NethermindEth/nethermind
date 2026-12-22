// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using Nethermind.Blockchain.Historical;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Historical;

public class BlockKeyedDbTests
{
    private static readonly ValueHash256[] Hashes = [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD];

    [TestCase(0UL, 2UL)]
    [TestCase(1UL, 4UL)]
    [TestCase(3UL, 3UL)]
    public void Stores_by_number_and_hash(ulong deleteFrom, ulong deleteTo)
    {
        TestMemDb db = new();
        BlockKeyedDb store = new(db, NullHistoricalBlobStore.Instance);
        for (int i = 0; i < Hashes.Length; i++) Assert.That(store.TryWrite((ulong)i, Hashes[i], [(byte)i, 1], WriteFlags.None), Is.True);
        db.Set(Hashes[0].Bytes, [9]);

        int?[] firstBytes = new int?[Hashes.Length];
        store.GetMany((ReadOnlySpan<(ulong, ValueHash256)>)[(0, Hashes[0]), (1, Hashes[1]), (2, Hashes[3]), (3, Hashes[3])], firstBytes, new FirstByteDecoder());
        List<ulong> viewNumbers = [];
        using (ISortedView view = store.GetViewBetween(1, 3))
        {
            while (view.MoveNext()) viewNumbers.Add(BinaryPrimitives.ReadUInt64BigEndian(view.CurrentKey));
        }

        using (MemoryManager<byte>? value = store.Get(2, Hashes[2]))
        using (Assert.EnterMultipleScope())
        {
            Assert.That(value?.GetSpan().ToArray(), Is.EqualTo(new byte[] { 2, 1 }));
            Assert.That(store.Get(2, Hashes[1]), Is.Null, "another hash at the same number");
            Assert.That(store.Contains(3, Hashes[3]), Is.True);
            Assert.That(firstBytes, Is.EqualTo(new int?[] { 0, 1, null, 3 }));
            Assert.That(viewNumbers, Is.EqualTo(new ulong[] { 1, 2 }));
        }

        store.Delete(3, Hashes[3]);
        store.DeleteRange(deleteFrom, deleteTo);
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < 3; i++)
            {
                bool deleted = (ulong)i >= deleteFrom && (ulong)i < deleteTo;
                Assert.That(store.Contains((ulong)i, Hashes[i]), Is.EqualTo(!deleted), $"block {i}");
            }

            Assert.That(store.Contains(3, Hashes[3]), Is.False);
            Assert.That(db.Get(Hashes[0].Bytes), Is.EqualTo(new byte[] { 9 }), "keys of another form are kept");
        }
    }

    private readonly struct FirstByteDecoder : IValueDecoder<int?>
    {
        public int? Decode(ReadOnlySpan<byte> buffer) => buffer.IsEmpty ? null : buffer[0];
    }
}
