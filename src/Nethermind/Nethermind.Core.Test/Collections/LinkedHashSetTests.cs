// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core.Collections;
using NUnit.Framework;

namespace Nethermind.Core.Test.Collections
{
    public class LinkedHashSetTests
    {
        private static readonly int[] _defaultSet = new[] { 1, 2, 3 };
        private static readonly int _unknownElement = 100;
        private readonly int[] _testSet = new[] { 2, _unknownElement };

        [Test]
        public void new_is_empty()
        {
            LinkedHashSet<int> linkedHashSet = [];
            Assert.That(linkedHashSet, Is.EqualTo(Enumerable.Empty<int>()));
            Assert.That(linkedHashSet.Count, Is.EqualTo(0));
        }

        [Test]
        public void initializes_from_enumerable()
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            Assert.That(linkedHashSet, Is.EqualTo(_defaultSet));
            Assert.That(linkedHashSet.Count, Is.EqualTo(_defaultSet.Length));
        }

        [Test]
        public void initializes_with_capacity()
        {
            LinkedHashSet<int> linkedHashSet = [with(2)];
            for (int i = 0; i < _defaultSet.Length; i++)
            {
                linkedHashSet.Add(_defaultSet[i]);
            }
            Assert.That(linkedHashSet, Is.EqualTo(_defaultSet));
            Assert.That(linkedHashSet.Count, Is.EqualTo(_defaultSet.Length));
        }

        [Test]
        public void ignores_adding_duplicates()
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            for (int i = 0; i < _defaultSet.Length; i++)
            {
                linkedHashSet.Add(_defaultSet[i]);
            }
            Assert.That(linkedHashSet, Is.EqualTo(_defaultSet));
            Assert.That(linkedHashSet.Count, Is.EqualTo(_defaultSet.Length));
        }

        [Test]
        public void can_clear()
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            linkedHashSet.Clear();
            Assert.That(linkedHashSet, Is.EqualTo(Enumerable.Empty<int>()));
            Assert.That(linkedHashSet.Count, Is.EqualTo(0));
        }

        [Test]
        public void can_copy()
        {
            int[] array = new int[4];
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            linkedHashSet.CopyTo(array, 1);
            Assert.That(array.Skip(1), Is.EqualTo(_defaultSet));
        }

        [Test]
        public void contains_added_elements()
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            Assert.That(_defaultSet.Select(i => linkedHashSet.Contains(i)), Is.All.EqualTo(true));
        }

        [Test]
        public void not_contains_not_added_elements()
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            Assert.That(linkedHashSet.Contains(_unknownElement), Is.False);
        }

        [Test]
        public void removes_elements([Values(false, true)] bool reverse)
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            IEnumerable<int> toDelete = reverse ? _defaultSet.Reverse() : _defaultSet;
            int expectedCount = linkedHashSet.Count;
            foreach (int i in toDelete)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(linkedHashSet.Remove(i), Is.True);
                    Assert.That(linkedHashSet.Count, Is.EqualTo(--expectedCount));
                }
            }

            Assert.That(linkedHashSet, Is.EqualTo(Enumerable.Empty<int>()));
        }

        [Test]
        public void not_removes_unknown_elements()
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(linkedHashSet.Remove(_unknownElement), Is.False);
                Assert.That(linkedHashSet, Is.EqualTo(_defaultSet));
                Assert.That(linkedHashSet.Count, Is.EqualTo(_defaultSet.Length));
            }
        }


        [Test]
        public void except_with() => ChangeSetTest(_defaultSet.Except(_testSet), s => s.ExceptWith(_testSet));

        [Test]
        public void intersect_with() => ChangeSetTest(_defaultSet.Intersect(_testSet), s => s.IntersectWith(_testSet));

        [Test]
        public void intersect_with_uses_comparer_and_preserves_order()
        {
            LinkedHashSet<string> linkedHashSet = [with(StringComparer.OrdinalIgnoreCase), "B", "A", "D", "C"];
            linkedHashSet.IntersectWith(["c", "a", "A"]);
            Assert.That(linkedHashSet, Is.EqualTo(new[] { "A", "C" }));
        }

        [Test]
        public void symmetric_except_with() => ChangeSetTest(_defaultSet.Concat(_testSet).Except(_defaultSet.Intersect(_testSet)), s => s.SymmetricExceptWith(_testSet));

        [Test]
        public void symmetric_except_with_uses_comparer_and_preserves_order()
        {
            LinkedHashSet<string> linkedHashSet = [with(StringComparer.OrdinalIgnoreCase), "B", "A", "D", "C"];
            linkedHashSet.SymmetricExceptWith(["a", "C", "x", "X", "y"]);
            Assert.That(linkedHashSet, Is.EqualTo(new[] { "B", "D", "x", "y" }));
        }

        [Test]
        public void symmetric_except_with_adds_in_enumeration_order_of_other()
        {
            LinkedHashSet<string> linkedHashSet = [with(StringComparer.OrdinalIgnoreCase), "A"];
            linkedHashSet.SymmetricExceptWith(new ReversedHashSet(StringComparer.OrdinalIgnoreCase) { "x", "y" });
            Assert.That(linkedHashSet, Is.EqualTo(new[] { "A", "y", "x" }));
        }

        [Test]
        public void intersect_with_itself() => ChangeSetTest(_defaultSet, s => s.IntersectWith(s));

        [Test]
        public void symmetric_except_with_itself() => ChangeSetTest([], s => s.SymmetricExceptWith(s));

        [Test]
        public void union_with() => ChangeSetTest(_defaultSet.Union(_testSet), s => s.UnionWith(_testSet));

        private void ChangeSetTest(IEnumerable<int> expected, Action<LinkedHashSet<int>> action)
        {
            expected = expected as int[] ?? expected.ToArray();
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            action(linkedHashSet);
            Assert.That(linkedHashSet.Count, Is.EqualTo(expected.Count()));
            Assert.That(linkedHashSet, Is.EqualTo(expected));
        }

        [TestCase(new[] { 1, 2, 3 }, ExpectedResult = true)]
        [TestCase(new[] { 1, 3, 4 }, ExpectedResult = false)]
        [TestCase(new[] { 1, 2 }, ExpectedResult = false)]
        public bool set_equals(IEnumerable<int> set)
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            return linkedHashSet.SetEquals(set);
        }

        [TestCase(new[] { 1, 2, 3 }, ExpectedResult = true)]
        [TestCase(new[] { 1, 3, 4 }, ExpectedResult = true)]
        [TestCase(new[] { 1, 2 }, ExpectedResult = true)]
        [TestCase(new[] { 4 }, ExpectedResult = false)]
        public bool overlaps(IEnumerable<int> set)
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            return linkedHashSet.Overlaps(set);
        }

        [TestCase(new[] { 1, 2, 3 }, ExpectedResult = true)]
        [TestCase(new[] { 1, 3, 4 }, ExpectedResult = false)]
        [TestCase(new[] { 1, 2 }, ExpectedResult = false)]
        [TestCase(new[] { 5, 4, 3, 2, 1 }, ExpectedResult = true)]
        public bool is_subset_of(IEnumerable<int> set)
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            return linkedHashSet.IsSubsetOf(set);
        }

        [TestCase(new[] { 1, 2, 3 }, ExpectedResult = true)]
        [TestCase(new[] { 1, 3, 4 }, ExpectedResult = false)]
        [TestCase(new[] { 1, 2 }, ExpectedResult = true)]
        [TestCase(new[] { 5, 4, 3, 2, 1 }, ExpectedResult = false)]
        public bool is_superset_of(IEnumerable<int> set)
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            return linkedHashSet.IsSupersetOf(set);
        }

        [TestCase(new[] { 1, 2, 3 }, ExpectedResult = false)]
        [TestCase(new[] { 1, 3, 4 }, ExpectedResult = false)]
        [TestCase(new[] { 1, 2 }, ExpectedResult = false)]
        [TestCase(new[] { 5, 4, 3, 2, 1 }, ExpectedResult = true)]
        [TestCase(new[] { 1, 1, 2, 4 }, ExpectedResult = false)]
        [TestCase(new[] { 1, 1, 2, 3, 4 }, ExpectedResult = true)]
        [TestCase(new[] { 1, 2, 4, 5 }, ExpectedResult = false)]
        public bool is_proper_subset_of(IEnumerable<int> set)
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            return linkedHashSet.IsProperSubsetOf(set);
        }

        [TestCase(new[] { 1, 2, 3 }, ExpectedResult = false)]
        [TestCase(new[] { 1, 3, 4 }, ExpectedResult = false)]
        [TestCase(new[] { 1, 2 }, ExpectedResult = true)]
        [TestCase(new[] { 5, 4, 3, 2, 1 }, ExpectedResult = false)]
        [TestCase(new[] { 1, 4 }, ExpectedResult = false)]
        public bool is_proper_superset_of(IEnumerable<int> set)
        {
            LinkedHashSet<int> linkedHashSet = [.. _defaultSet];
            return linkedHashSet.IsProperSupersetOf(set);
        }

        [Test]
        public void set_relationships_use_comparer()
        {
            LinkedHashSet<string> linkedHashSet = [with(StringComparer.OrdinalIgnoreCase), "A", "B"];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(linkedHashSet.IsSubsetOf(["a", "b"]), Is.True);
                Assert.That(linkedHashSet.IsProperSubsetOf(["a", "A", "b", "C"]), Is.True);
                Assert.That(linkedHashSet.IsProperSubsetOf(["a", "A", "b"]), Is.False);
                Assert.That(linkedHashSet.IsProperSupersetOf(["a", "A"]), Is.True);
                Assert.That(linkedHashSet.SetEquals(["a", "A", "b"]), Is.True);
            }
        }

        private sealed class ReversedHashSet(IEqualityComparer<string> comparer) : HashSet<string>(comparer), IEnumerable<string>
        {
            IEnumerator<string> IEnumerable<string>.GetEnumerator()
            {
                string[] items = new string[Count];
                CopyTo(items);
                Array.Reverse(items);
                return ((IEnumerable<string>)items).GetEnumerator();
            }
        }
    }
}
