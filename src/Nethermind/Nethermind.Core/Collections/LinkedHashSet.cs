// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace Nethermind.Core.Collections
{
    public class LinkedHashSet<T> : ISet<T>, IReadOnlySet<T> where T : notnull
    {
        private readonly Dictionary<T, LinkedListNode<T>> _dict;
        private readonly LinkedList<T> _list;

        public LinkedHashSet(int initialCapacity)
        {
            _dict = [with(initialCapacity)];
            _list = new LinkedList<T>();
        }

        public LinkedHashSet()
        {
            _dict = [];
            _list = new LinkedList<T>();
        }

        public LinkedHashSet(IEnumerable<T> enumerable) : this() => UnionWith(enumerable);

        public LinkedHashSet(int initialCapacity, IEnumerable<T> enumerable) : this(initialCapacity) => UnionWith(enumerable);

        public LinkedHashSet(IEqualityComparer<T> equalityComparer)
        {
            _dict = [with(equalityComparer)];
            _list = new LinkedList<T>();
        }

        #region ISet

        public bool Add(T item)
        {
            if (!_dict.ContainsKey(item))
            {
                LinkedListNode<T> node = _list.AddLast(item);
                _dict[item] = node;
                return true;
            }

            return false;
        }

        public void ExceptWith(IEnumerable<T>? other)
        {
            ArgumentNullException.ThrowIfNull(other);

            foreach (T t in other)
            {
                Remove(t);
            }
        }

        public void IntersectWith(IEnumerable<T>? other)
        {
            ArgumentNullException.ThrowIfNull(other);

            HashSet<T> set = other.ToHashSet(_dict.Comparer);
            LinkedListNode<T>? node = _list.First;
            while (node is not null)
            {
                LinkedListNode<T>? next = node.Next;
                if (!set.Contains(node.Value))
                {
                    RemoveNode(node);
                }

                node = next;
            }
        }

        public bool IsProperSubsetOf(IEnumerable<T>? other)
        {
            ArgumentNullException.ThrowIfNull(other);

            HashSet<T> set = other.ToHashSet(_dict.Comparer);
            return Count < set.Count && set.IsSupersetOf(this);
        }

        public bool IsProperSupersetOf(IEnumerable<T>? other)
        {
            ArgumentNullException.ThrowIfNull(other);

            HashSet<T> set = other.ToHashSet(_dict.Comparer);
            return Count > set.Count && IsSupersetOf(set);
        }

        public bool IsSubsetOf(IEnumerable<T>? other)
        {
            ArgumentNullException.ThrowIfNull(other);

            HashSet<T> set = other.ToHashSet(_dict.Comparer);
            return set.IsSupersetOf(this);
        }

        public bool IsSupersetOf(IEnumerable<T>? other)
        {
            ArgumentNullException.ThrowIfNull(other);

            return other.All(Contains);
        }

        public bool Overlaps(IEnumerable<T>? other)
        {
            ArgumentNullException.ThrowIfNull(other);

            return other.Any(Contains);
        }

        public bool SetEquals(IEnumerable<T>? other)
        {
            ArgumentNullException.ThrowIfNull(other);

            HashSet<T> set = other.ToHashSet(_dict.Comparer);
            return Count == set.Count && IsSupersetOf(set);
        }

        public void SymmetricExceptWith(IEnumerable<T> other)
        {
            ArgumentNullException.ThrowIfNull(other);

            // Enumerates other instead of copying a HashSet's entries, so the order of the added elements follows other.
            HashSet<T> set = [with(_dict.Comparer), .. other];
            LinkedListNode<T>? node = _list.First;
            while (node is not null)
            {
                LinkedListNode<T>? next = node.Next;
                if (set.Remove(node.Value))
                {
                    RemoveNode(node);
                }

                node = next;
            }

            foreach (T t in set)
            {
                Add(t);
            }
        }

        public void UnionWith(IEnumerable<T>? other)
        {
            ArgumentNullException.ThrowIfNull(other);

            foreach (T t in other)
            {
                Add(t);
            }
        }

        #endregion

        #region ICollection<T>

        public int Count => _dict.Count;

        public bool IsReadOnly => false;

        void ICollection<T>.Add(T item) => Add(item);

        public void Clear()
        {
            _dict.Clear();
            _list.Clear();
        }

        public bool Contains(T item) => _dict.ContainsKey(item);

        public void CopyTo(T[] array, int arrayIndex) => _list.CopyTo(array, arrayIndex);

        public bool Remove(T item)
        {
            if (_dict.TryGetValue(item, out LinkedListNode<T>? node))
            {
                _dict.Remove(item);
                _list.Remove(node);
                return true;
            }

            return false;
        }

        private void RemoveNode(LinkedListNode<T> node)
        {
            _dict.Remove(node.Value);
            _list.Remove(node);
        }

        #endregion

        #region IEnumerable<T>, IEnumerable

        public IEnumerator<T> GetEnumerator() => _list.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => _list.GetEnumerator();

        #endregion
    }
}
