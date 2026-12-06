// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nethermind.Core.Collections
{
    /// <summary>
    /// <see cref="ICollection{T}"/> of items <see cref="T"/> with ability to store and restore state snapshots.
    /// </summary>
    /// <typeparam name="T">Item type.</typeparam>
    /// <remarks>
    /// Due to snapshots <see cref="Remove"/> is not supported.
    /// The items are kept in insertion order and indexed by a set built per runtime flavour.
    /// </remarks>
    public sealed partial class JournalSet<T> : ICollection<T>, IJournal<int> where T : notnull, IEquatable<T>
    {
        private readonly List<T> _items = [];

        /// <summary>Changes when a previously added item can have left the journal.</summary>
        internal ulong RemovalVersion { get; private set; }

        internal ReadOnlySpan<T> Items => CollectionsMarshal.AsSpan(_items);

        // The list holds what the set does; its count is one field where the set's is two.
        public int TakeSnapshot() => _items.Count - 1;

        [SkipLocalsInit]
        public void Restore(int snapshot)
        {
            if (snapshot == -1)
            {
                Clear();
                return;
            }

            if (snapshot >= Count)
            {
                ThrowInvalidRestore(snapshot);
            }

            if (snapshot == TakeSnapshot()) return;
            RemovalVersion++;
            Truncate(snapshot + 1);
        }

        [DoesNotReturn, StackTraceHidden]
        private void ThrowInvalidRestore(int snapshot)
            => throw new InvalidOperationException($"{nameof(JournalSet<>)} tried to restore snapshot {snapshot} beyond current position {Count}");

        public void Clear()
        {
            if (_items.Count != 0) RemovalVersion++;
            ClearItems();
        }

        private partial void ClearItems();
        /// <summary>Drops the items from position <paramref name="count"/> on, from the set and the list.</summary>
        private partial void Truncate(int count);

        /// <summary>Enumerates the items in the order they were first added, excluding those dropped by <see cref="Restore"/>.</summary>
        public List<T>.Enumerator GetEnumerator() => _items.GetEnumerator();
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public bool Remove(T item) => throw new NotSupportedException("Cannot remove from Journal, use Restore(int snapshot) instead.");
        public bool IsReadOnly => false;
        void ICollection<T>.Add(T item) => Add(in item);
        bool ICollection<T>.Contains(T item) => Contains(in item);
        public void CopyTo(T[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);
    }
}
