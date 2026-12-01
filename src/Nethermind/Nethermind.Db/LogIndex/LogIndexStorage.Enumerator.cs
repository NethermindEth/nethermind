// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections;
using System.Runtime.CompilerServices;
using Nethermind.Core;

namespace Nethermind.Db.LogIndex;

public partial class LogIndexStorage
{
    // TODO: pre-fetch next value?
    /// <summary>
    /// Enumerates block numbers from <see cref="LogIndexStorage"/> for the given <c>key</c>,
    /// within the specified <c>from</c>/<c>to</c> range.
    /// </summary>
    public sealed class LogIndexEnumerator : ISeekableIntEnumerator
    {
        private const int CompletedIndex = int.MinValue;

        private readonly CompressionAlgorithm _compressionAlgorithm;
        private readonly byte[] _key;
        private readonly int _from;
        private readonly int _to;
        private readonly ISortedView _view;

        private int[]? _value;
        private int _count;
        private int _index;

        public LogIndexEnumerator(ISortedKeyValueStore db, CompressionAlgorithm compressionAlgorithm, byte[] key, int from, int to)
        {
            if (from < 0) from = 0;
            if (to < from) throw new ArgumentException("To must be greater or equal to from.", nameof(to));

            _key = key;
            (_from, _to) = (from, to);
            _compressionAlgorithm = compressionAlgorithm;

            ReadOnlySpan<byte> fromKey = CreateDbKey(_key, Postfix.BackwardMerge, stackalloc byte[MaxDbKeyLength]);
            ReadOnlySpan<byte> toKey = CreateDbKey(_key, Postfix.UpperBound, stackalloc byte[MaxDbKeyLength]);
            _view = db.GetViewBetween(fromKey, toKey);
        }

        private bool IsWithinRange()
        {
            int current = Current;
            return current >= _from && current <= _to;
        }

        private bool Complete()
        {
            _index = CompletedIndex;
            return false;
        }

        public bool MoveNext() => _index != CompletedIndex && (_value is null ? TryStart(_from) : TryMove());

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool SkipTo(int target)
        {
            int[]? value = _value;
            int index = _index;
            if (value is not null && (uint)index < (uint)_count && (uint)index < (uint)value.Length)
            {
                if (value[index] >= target)
                    return true;

                int nextIndex = index + 1;
                if ((uint)nextIndex < (uint)_count && (uint)nextIndex < (uint)value.Length && value[nextIndex] >= target)
                {
                    if (value[nextIndex] > _to)
                        return Complete();

                    _index = nextIndex;
                    return true;
                }
            }

            return SkipToSlow(target);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool SkipToSlow(int target)
        {
            if (_index == CompletedIndex) return false;
            if (target > _to) return Complete();

            if (_value is null)
                return TryStart(Math.Max(target, _from));

            if (_value[_index] >= target)
                return true;

            if (target <= _value[_count - 1])
            {
                int nextIndex = _index + 1;
                _index = _value[nextIndex] >= target
                    ? nextIndex
                    : nextIndex + 1 + BinarySearch(_value.AsSpan(nextIndex + 1, _count - nextIndex - 1), target);
                return _value[_index] <= _to || Complete();
            }

            // Try one sequential step before seeking: avoids an LSM seek when target is in the next chunk,
            // and detects exhaustion when already on the last chunk (including ForwardMerge).
            if (!_view.MoveNext())
                return Complete();

            if (TryFindInCurrentChunk(target, out bool found))
                return found;

            // ForwardMerge sorts last; if target is past it, nothing remains.
            if (_view.CurrentKey.EndsWith(Postfix.ForwardMerge))
                return Complete();

            if (_view is IBackwardSeekableSortedView seekable)
            {
                uint skippedPostfix = ReadKeyPostfix(_view.CurrentKey);
                ReadOnlySpan<byte> targetKey = CreateDbKey(_key, target, stackalloc byte[MaxDbKeyLength]);

                if (!seekable.SeekBefore(targetKey))
                {
                    if (!seekable.SeekTo(targetKey))
                        return Complete();
                }
                else if (ReadKeyPostfix(_view.CurrentKey) <= skippedPostfix)
                {
                    // SeekBefore landed back on the chunk just exhausted; advance past it without re-decoding.
                    if (!_view.MoveNext())
                        return Complete();
                }

                if (TryFindInCurrentChunk(target, out found))
                    return found;
            }

            while (_view.MoveNext())
            {
                if (TryFindInCurrentChunk(target, out found))
                    return found;
            }

            return Complete();
        }

        private bool TryStart(int startFrom)
        {
            ReadOnlySpan<byte> startKey = CreateDbKey(_key, startFrom, stackalloc byte[MaxDbKeyLength]);

            // Start at or before startKey so a chunk beginning earlier can still contain startFrom,
            // or at the first key after it otherwise.
            bool positioned = _view is IBackwardSeekableSortedView seekable
                ? seekable.SeekBefore(startKey) || seekable.SeekTo(startKey)
                : _view.StartBefore(startKey) || _view.MoveNext();

            if (!positioned)
                return Complete();

            do
            {
                if (TryFindInCurrentChunk(startFrom, out bool found))
                    return found;
            }
            while (_view.MoveNext());

            return Complete();
        }

        private bool TryMove()
        {
            _index++;

            // Shift the view until we can continue
            while (_index >= _count && _view.MoveNext())
            {
                SetValue();
                _index = 0;
            }

            // Check if the end of the range is reached
            if (!IsWithinRange())
                return Complete();

            return true;
        }

        private bool TryFindInCurrentChunk(int target, out bool found)
        {
            SetValue();
            if (_count == 0 || _value![_count - 1] < target)
            {
                found = false;
                return false;
            }

            _index = _value[0] >= target
                ? 0
                : 1 + BinarySearch(_value.AsSpan(1, _count - 1), target);
            found = _value[_index] <= _to || Complete();
            return true;
        }

        private void SetValue() => _count = ReadDbValue(_compressionAlgorithm, _view.CurrentValue, ref _value);

        private static uint ReadKeyPostfix(ReadOnlySpan<byte> dbKey) =>
            BinaryPrimitives.ReadUInt32BigEndian(dbKey[^BlockNumberSize..]);

        public void Reset() => throw new NotSupportedException($"{nameof(LogIndexEnumerator)} can not be reset.");

        public int Current => _value is not null && _index >= 0 && _index < _count ? _value[_index] : -1;
        object? IEnumerator.Current => Current;

        public void Dispose()
        {
            _view.Dispose();
            _index = CompletedIndex;
            ReturnDbValueBuffer(_value);
            _value = null;
        }
    }
}
