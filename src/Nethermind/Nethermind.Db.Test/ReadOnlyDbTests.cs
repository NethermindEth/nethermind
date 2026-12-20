// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using NUnit.Framework;

namespace Nethermind.Db.Test;

[Parallelizable(ParallelScope.All)]
public class ReadOnlyDbTests
{
    [Test]
    public void Ordered_full_enumerations_merge_the_in_memory_writes_into_the_wrapped_keys()
    {
        using MemDb wrapped = new();
        foreach (byte key in (byte[])[1, 3, 5]) wrapped.Set([key], [key]);
        using ReadOnlyDb db = new(wrapped, createInMemWriteStore: true);
        db.Set([4], [4]);
        db.Set([0], [0]);
        db.Set([3], [33]);

        byte[][] keys = [[0], [1], [3], [4], [5]];
        byte[][] values = [[0], [1], [33], [4], [5]];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.GetAll(ordered: true).Select(static item => item.Key), Is.EqualTo(keys));
            Assert.That(db.GetAll(ordered: true).Select(static item => item.Value), Is.EqualTo(values));
            Assert.That(db.GetAllKeys(ordered: true), Is.EqualTo(keys));
            Assert.That(db.GetAllValues(ordered: true), Is.EqualTo(values), "an in-memory write overrides the wrapped value, as it does for a read");
        }
    }
}
