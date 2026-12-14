// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Runtime.CompilerServices;
using Nethermind.Core.Collections;

namespace Nethermind.Network.Discovery.Discv5.Messages;

internal sealed class Distances : IReadOnlyList<int>, IDisposable
{
    internal const int MaxCount = 257;
    private const int InlineCapacity = 3;

    private readonly bool _pooled;
    private int[]? _values;
    private InlineDistances _inline;

    public Distances(ReadOnlySpan<int> distances)
        : this(distances.Length, pooled: false)
    {
        for (int i = 0; i < distances.Length; i++)
        {
            Set(i, distances[i]);
        }
    }

    internal Distances(int count, bool pooled = true)
    {
        if ((uint)count > MaxCount)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, $"Distance count must be between 0 and {MaxCount}.");
        }

        Count = count;
        if (count > InlineCapacity)
        {
            // A WHOAREYOU worker can still be encoding an outbound request after its caller times out.
            _pooled = pooled;
            _values = pooled ? SafeArrayPool<int>.Shared.Rent(count) : new int[count];
        }
    }

    public int Count { get; }

    public int this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count, nameof(index));

            if (_values is not null)
            {
                return _values[index];
            }

            return _inline[index];
        }
    }

    public void Dispose()
    {
        if (_pooled && _values is not null)
        {
            SafeArrayPool<int>.Shared.Return(_values);
            _values = null;
        }
    }

    public IEnumerator<int> GetEnumerator()
    {
        for (int i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal void Set(int index, int value)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count, nameof(index));

        if (_values is not null)
        {
            _values[index] = value;
            return;
        }

        _inline[index] = value;
    }

    [InlineArray(InlineCapacity)]
    private struct InlineDistances
    {
        private int _element0;
    }
}
