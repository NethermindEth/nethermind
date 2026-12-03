// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Core.Test.BlockAccessLists;

public class SlotSetTests
{
    private static readonly UInt256 Low = 1;
    private static readonly UInt256 High = UInt256.MaxValue;
    private static readonly UInt256 Wide = new(0, 0, 0, 1);

    [Test]
    public void Holds_each_slot_once_until_removed()
    {
        SlotSet set = [];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(set.Add(Low), Is.True);
            Assert.That(set.Add(Wide), Is.True);
            Assert.That(set.Add(Low), Is.False, "a slot is added once");
            Assert.That(set.Count, Is.EqualTo(2));
            Assert.That(set.Contains(Low), Is.True);
            Assert.That(set.Contains(High), Is.False);
            Assert.That(set, Is.EquivalentTo(new[] { Low, Wide }));

            Assert.That(set.Remove(Low), Is.True);
            Assert.That(set.Remove(Low), Is.False, "a removed slot is gone");
            Assert.That(set.Contains(Low), Is.False);
            Assert.That(set.Count, Is.EqualTo(1));
        }
    }

    [Test]
    public void Compares_with_other_sets_as_a_hash_set_does()
    {
        SlotSet set = [];
        set.Add(Low);
        set.Add(Wide);
        IReadOnlySet<UInt256> readOnly = set;
        HashSet<UInt256> same = [Low, Wide];
        HashSet<UInt256> larger = [Low, Wide, High];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(readOnly.Contains(Wide), Is.True);
            Assert.That(set.SetEquals(same), Is.True);
            Assert.That(set.IsSubsetOf(larger), Is.True);
            Assert.That(set.IsProperSubsetOf(larger), Is.True);
            Assert.That(set.IsProperSubsetOf(same), Is.False);
            Assert.That(set.IsSupersetOf([Low]), Is.True);
            Assert.That(set.IsProperSupersetOf([Low]), Is.True);
            Assert.That(set.Overlaps([High]), Is.False);
            Assert.That(set.Overlaps([High, Wide]), Is.True);
        }
    }
}
