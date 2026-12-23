// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Nethermind.Facade.Filters.Topics;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db.LogIndex;

[assembly: InternalsVisibleTo("Nethermind.Blockchain.Test")]
[assembly: InternalsVisibleTo("Nethermind.Facade.Test")]

namespace Nethermind.Facade.Filters;

/// <summary>
/// Converts <see cref="LogFilter"/> tree and block range into an enumerator of block numbers from <see cref="LogIndexStorage"/>,
/// by building corresponding "tree of enumerators".
/// </summary>
public class LogIndexFilterVisitor(ILogIndexStorage storage, LogFilter filter, int fromBlock, int toBlock) : IEnumerable<int>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SkipTo(IEnumerator<int> enumerator, ISeekableIntEnumerator? seekable, int target)
    {
        if (seekable is not null)
            return seekable.SkipTo(target);

        while (enumerator.MoveNext())
        {
            if (enumerator.Current >= target)
                return true;
        }

        return false;
    }

    internal sealed class IntersectEnumerator(IEnumerator<int> e1, IEnumerator<int> e2) : ISeekableIntEnumerator
    {
        private readonly ISeekableIntEnumerator? _s1 = e1 as ISeekableIntEnumerator;
        private readonly ISeekableIntEnumerator? _s2 = e2 as ISeekableIntEnumerator;
        private bool _started;
        private bool _completed;

        public bool MoveNext()
        {
            if (_completed) return false;
            if (!e1.MoveNext()) return Complete();

            int c1 = e1.Current;
            return LogIndexFilterVisitor.SkipTo(e2, _s2, c1) ? Align(c1, e2.Current) : Complete();
        }

        public bool SkipTo(int target)
        {
            if (_completed) return false;
            if (_started && Current >= target) return true;

            if (!LogIndexFilterVisitor.SkipTo(e1, _s1, target)) return Complete();
            int c1 = e1.Current;
            if (!LogIndexFilterVisitor.SkipTo(e2, _s2, c1)) return Complete();

            return Align(c1, e2.Current);
        }

        private bool Align(int c1, int c2)
        {
            while (c1 != c2)
            {
                if (c1 < c2)
                {
                    if (!LogIndexFilterVisitor.SkipTo(e1, _s1, c2)) return Complete();
                    c1 = e1.Current;
                }
                else
                {
                    if (!LogIndexFilterVisitor.SkipTo(e2, _s2, c1)) return Complete();
                    c2 = e2.Current;
                }
            }

            _started = true;
            Current = c1;
            return true;
        }

        private bool Complete()
        {
            _completed = true;
            return false;
        }

        public void Reset()
        {
            e1.Reset();
            e2.Reset();
            _started = false;
            _completed = false;
            Current = default;
        }

        public int Current { get; private set; }

        object? IEnumerator.Current => Current;

        public void Dispose()
        {
            _completed = true;
            e1.Dispose();
            e2.Dispose();
        }
    }

    internal sealed class UnionEnumerator(IEnumerator<int> e1, IEnumerator<int> e2) : ISeekableIntEnumerator
    {
        private enum StreamState : byte
        {
            NeedsMoveNext,
            Ready,
            Exhausted
        }

        private readonly ISeekableIntEnumerator? _s1 = e1 as ISeekableIntEnumerator;
        private readonly ISeekableIntEnumerator? _s2 = e2 as ISeekableIntEnumerator;
        private StreamState _state1 = StreamState.NeedsMoveNext;
        private StreamState _state2 = StreamState.NeedsMoveNext;
        private bool _started;
        private bool _completed;

        public bool MoveNext()
        {
            if (_completed) return false;

            if (_state1 == StreamState.NeedsMoveNext)
                _state1 = AdvanceOne(e1);
            if (_state2 == StreamState.NeedsMoveNext)
                _state2 = AdvanceOne(e2);

            return EmitMin();
        }

        public bool SkipTo(int target)
        {
            if (_completed) return false;
            if (_started && Current >= target) return true;

            if (_state1 == StreamState.NeedsMoveNext || (_state1 == StreamState.Ready && e1.Current < target))
                _state1 = LogIndexFilterVisitor.SkipTo(e1, _s1, target) ? StreamState.Ready : StreamState.Exhausted;
            if (_state2 == StreamState.NeedsMoveNext || (_state2 == StreamState.Ready && e2.Current < target))
                _state2 = LogIndexFilterVisitor.SkipTo(e2, _s2, target) ? StreamState.Ready : StreamState.Exhausted;

            return EmitMin();
        }

        private StreamState AdvanceOne(IEnumerator<int> enumerator)
        {
            while (enumerator.MoveNext())
            {
                if (!_started || enumerator.Current != Current)
                    return StreamState.Ready;
            }

            return StreamState.Exhausted;
        }

        private bool EmitMin()
        {
            switch (_state1 == StreamState.Ready, _state2 == StreamState.Ready)
            {
                case (true, true):
                    int c1 = e1.Current;
                    int c2 = e2.Current;
                    if (c1 == c2)
                    {
                        Current = c1;
                        _state1 = StreamState.NeedsMoveNext;
                        _state2 = StreamState.NeedsMoveNext;
                    }
                    else if (c1 < c2)
                    {
                        Current = c1;
                        _state1 = StreamState.NeedsMoveNext;
                    }
                    else
                    {
                        Current = c2;
                        _state2 = StreamState.NeedsMoveNext;
                    }
                    _started = true;
                    return true;

                case (true, false):
                    Current = e1.Current;
                    _state1 = StreamState.NeedsMoveNext;
                    _started = true;
                    return true;

                case (false, true):
                    Current = e2.Current;
                    _state2 = StreamState.NeedsMoveNext;
                    _started = true;
                    return true;

                default:
                    _completed = true;
                    return false;
            }
        }

        public void Reset()
        {
            e1.Reset();
            e2.Reset();
            _state1 = StreamState.NeedsMoveNext;
            _state2 = StreamState.NeedsMoveNext;
            _started = false;
            _completed = false;
            Current = default;
        }

        public int Current { get; private set; }

        object? IEnumerator.Current => Current;

        public void Dispose()
        {
            _completed = true;
            e1.Dispose();
            e2.Dispose();
        }
    }

    internal sealed class KWayUnionEnumerator(List<IEnumerator<int>> enumerators) : ISeekableIntEnumerator
    {
        private readonly List<IEnumerator<int>> _pending = [.. enumerators];
        private readonly PriorityQueue<IEnumerator<int>, int> _queue = new(enumerators.Count);
        private bool _started;
        private bool _completed;

        public bool MoveNext()
        {
            if (_completed) return false;

            if (_pending.Count != 0)
            {
                for (int i = 0; i < _pending.Count; i++)
                {
                    IEnumerator<int> enumerator = _pending[i];
                    while (enumerator.MoveNext())
                    {
                        int next = enumerator.Current;
                        if (!_started || next != Current)
                        {
                            _queue.Enqueue(enumerator, next);
                            break;
                        }
                    }
                }
                _pending.Clear();
            }

            return EmitMin();
        }

        public bool SkipTo(int target)
        {
            if (_completed) return false;
            if (_started && Current >= target) return true;

            if (_pending.Count != 0)
            {
                for (int i = 0; i < _pending.Count; i++)
                {
                    IEnumerator<int> enumerator = _pending[i];
                    if (LogIndexFilterVisitor.SkipTo(enumerator, enumerator as ISeekableIntEnumerator, target))
                        _queue.Enqueue(enumerator, enumerator.Current);
                }
                _pending.Clear();
            }

            while (_queue.TryPeek(out IEnumerator<int>? enumerator, out int value) && value < target)
            {
                if (LogIndexFilterVisitor.SkipTo(enumerator, enumerator as ISeekableIntEnumerator, target))
                    _queue.DequeueEnqueue(enumerator, enumerator.Current);
                else
                    _queue.Dequeue();
            }

            return EmitMin();
        }

        private bool EmitMin()
        {
            if (!_queue.TryPeek(out _, out int min))
            {
                _completed = true;
                return false;
            }

            do
            {
                _pending.Add(_queue.Dequeue());
            } while (_queue.TryPeek(out _, out int next) && next == min);

            _started = true;
            Current = min;
            return true;
        }

        public void Reset()
        {
            foreach (IEnumerator<int> enumerator in enumerators)
                enumerator.Reset();

            _queue.Clear();
            _pending.Clear();
            _pending.AddRange(enumerators);
            _started = false;
            _completed = false;
            Current = default;
        }

        public int Current { get; private set; }

        object? IEnumerator.Current => Current;

        public void Dispose()
        {
            _completed = true;
            foreach (IEnumerator<int> enumerator in enumerators)
                enumerator.Dispose();
        }
    }

    private struct UnionBuilder(int capacity)
    {
        private IEnumerator<int>? _first;
        private IEnumerator<int>? _second;
        private List<IEnumerator<int>>? _all;

        public void Add(IEnumerator<int> enumerator)
        {
            if (_first is null)
                _first = enumerator;
            else if (_second is null)
                _second = enumerator;
            else
                (_all ??= [with(capacity), _first, _second]).Add(enumerator);
        }

        public readonly IEnumerator<int>? Build() =>
            _all is not null ? new KWayUnionEnumerator(_all) :
            _second is not null ? new UnionEnumerator(_first!, _second) :
            _first;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public IEnumerator<int> GetEnumerator()
    {
        IEnumerator<int>? addressEnumerator = Visit(filter.AddressFilter);
        IEnumerator<int>? topicEnumerator = Visit(filter.TopicsFilter);

        if (addressEnumerator is not null && topicEnumerator is not null)
            return new IntersectEnumerator(addressEnumerator, topicEnumerator);

        return addressEnumerator ?? topicEnumerator ?? throw new InvalidOperationException("Provided filter covers whole block range.");
    }

    private IEnumerator<int>? Visit(AddressFilter addressFilter)
    {
        UnionBuilder union = new(addressFilter.Addresses.Count);

        if (addressFilter.Addresses.Count > 1 && storage is LogIndexStorage logIndex)
        {
            List<byte[]> keys = [with(addressFilter.Addresses.Count)];
            foreach (AddressAsKey address in addressFilter.Addresses)
                keys.Add(((Address)address).Bytes.ToArray());

            foreach (IEnumerator<int> enumerator in logIndex.GetEnumerators(null, keys, fromBlock, toBlock))
                union.Add(enumerator);
        }
        else
        {
            foreach (AddressAsKey address in addressFilter.Addresses)
                union.Add(Visit(address));
        }

        return union.Build();
    }

    private IEnumerator<int>? Visit(TopicsFilter topicsFilter)
    {
        IEnumerator<int>? result = null;

        int topicIndex = 0;
        foreach (TopicExpression expression in topicsFilter.Expressions)
        {
            if (Visit(topicIndex++, expression) is not { } next)
                continue;

            result = result is null ? next : new IntersectEnumerator(result, next);
        }

        return result;
    }

    private IEnumerator<int>? Visit(int topicIndex, TopicExpression expression) => expression switch
    {
        AnyTopic => null,
        OrExpression orExpression => Visit(topicIndex, orExpression),
        SpecificTopic specificTopic => Visit(topicIndex, specificTopic.Topic),
        _ => throw new ArgumentOutOfRangeException($"Unknown topic expression type: {expression.GetType().Name}.")
    };

    private IEnumerator<int>? Visit(int topicIndex, OrExpression orExpression)
    {
        UnionBuilder union = new(orExpression.SubExpressions.TryGetNonEnumeratedCount(out int count) ? count : 0);
        LogIndexStorage? logIndex = storage as LogIndexStorage;
        List<byte[]>? topics = null;

        foreach (TopicExpression expression in orExpression.SubExpressions)
        {
            if (expression is SpecificTopic specificTopic && logIndex is not null)
                (topics ??= []).Add(specificTopic.Topic.BytesToArray());
            else if (Visit(topicIndex, expression) is { } next)
                union.Add(next);
        }

        if (topics is not null)
        {
            foreach (IEnumerator<int> enumerator in logIndex!.GetEnumerators(topicIndex, topics, fromBlock, toBlock))
                union.Add(enumerator);
        }

        return union.Build();
    }

    private IEnumerator<int> Visit(Address address) =>
        storage.GetEnumerator(address, fromBlock, toBlock);

    private IEnumerator<int> Visit(int topicIndex, Hash256 topic) =>
        storage.GetEnumerator(topicIndex, topic, fromBlock, toBlock);
}

public static class LogIndexFilterVisitorExtensions
{
    public static IEnumerable<long> EnumerateBlockNumbersFor(this ILogIndexStorage storage, LogFilter filter, ulong fromBlock, ulong toBlock)
    {
        if (fromBlock > (ulong)int.MaxValue || fromBlock > toBlock)
        {
            return [];
        }

        int from = (int)fromBlock;
        int to = (int)Math.Min(toBlock, (ulong)int.MaxValue);

        return new LogIndexFilterVisitor(storage, filter, from, to).Select(static i => (long)i);
    }
}
