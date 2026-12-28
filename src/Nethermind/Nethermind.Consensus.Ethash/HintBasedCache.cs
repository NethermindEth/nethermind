// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Consensus.Ethash
{
    internal class HintBasedCache(Func<uint, IEthashDataSet> createDataSet, TimeProvider? timeProvider = null)
    {
        private static readonly TimeSpan RecentRetention = TimeSpan.FromSeconds(30);
        private readonly Dictionary<Guid, HashSet<uint>> _epochsPerGuid = [];
        private readonly Dictionary<uint, int> _epochRefs = [];
        private readonly ConcurrentDictionary<uint, Task<IEthashDataSet>> _cachedSets = new();
        private readonly Dictionary<uint, DataSetWithTime> _recent = [];
        private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
        private ITimer? _recentExpiry;

        private readonly record struct DataSetWithTime(long Timestamp, Task<IEthashDataSet> DataSet);

        private int _cachedEpochsCount;

        public int CachedEpochsCount => _cachedEpochsCount;

        private readonly Func<uint, IEthashDataSet> _createDataSet = createDataSet;

        [MethodImpl(MethodImplOptions.Synchronized)]
        public void Hint(Guid guid, ulong start, ulong end)
        {
            // Widened to ulong: a truncating cast to uint would wrap an out-of-range block number down to a
            // small epoch and silently accept it.
            ulong startEpoch = start / Ethash.EpochLength;
            ulong endEpoch = end / Ethash.EpochLength;

            if (endEpoch < startEpoch)
            {
                throw new InvalidOperationException($"Hint range is inverted: {startEpoch} > {endEpoch}");
            }

            if (endEpoch - startEpoch > 10)
            {
                throw new InvalidOperationException("Hint too wide");
            }

            if (endEpoch > Ethash.MaxEpoch)
            {
                throw new InvalidOperationException($"Hint epoch {endEpoch} exceeds the maximum supported epoch {Ethash.MaxEpoch}");
            }

            ref HashSet<uint>? value = ref CollectionsMarshal.GetValueRefOrAddDefault(_epochsPerGuid, guid, out _);
            value ??= [];

            HashSet<uint> epochForGuid = value;
            if (startEpoch == endEpoch && epochForGuid.Count == 1 && epochForGuid.Contains((uint)startEpoch))
                return;

            uint currentMin = uint.MaxValue;
            uint currentMax = 0;
            foreach (uint alreadyCachedEpoch in epochForGuid.ToList())
            {
                if (alreadyCachedEpoch < currentMin)
                {
                    currentMin = alreadyCachedEpoch;
                }

                if (alreadyCachedEpoch > currentMax)
                {
                    currentMax = alreadyCachedEpoch;
                }

                if (alreadyCachedEpoch < startEpoch || alreadyCachedEpoch > endEpoch)
                {
                    epochForGuid.Remove(alreadyCachedEpoch);
                    RemoveEpochRef(alreadyCachedEpoch);
                }
            }

            if (currentMin > startEpoch || currentMax < endEpoch)
            {
                for (ulong i = startEpoch; i <= endEpoch; i++)
                {
                    uint epoch = (uint)i;
                    if (epochForGuid.Add(epoch))
                    {
                        if (!_epochRefs.TryGetValue(epoch, out int epochValue))
                        {
                            epochValue = 0;
                            _epochRefs[epoch] = epochValue;
                        }

                        _epochRefs[epoch] = epochValue + 1;
                        if (_epochRefs[epoch] == 1)
                        {
                            // _logger.Warn($"Building data set for epoch {epoch}");
                            // The expiry timer runs once per retention period, so an entry can outlive the period until the next tick.
                            if (_recent.Remove(epoch, out DataSetWithTime reused) && _timeProvider.GetElapsedTime(reused.Timestamp) < RecentRetention)
                            {
                                _cachedSets[epoch] = reused.DataSet;
                            }
                            else
                            {
                                ExpireRecent();

                                _cachedSets[epoch] = Task<IEthashDataSet>.Run(() => _createDataSet(epoch));
                            }

                            Interlocked.Increment(ref _cachedEpochsCount);
                        }
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.Synchronized)]
        public void Release(Guid guid)
        {
            if (!_epochsPerGuid.Remove(guid, out HashSet<uint>? epochs)) return;

            foreach (uint epoch in epochs) RemoveEpochRef(epoch);
        }

        private void RemoveEpochRef(uint epoch)
        {
            if (!_epochRefs.TryGetValue(epoch, out int references))
                throw new InvalidAsynchronousStateException("Epoch ref missing");
            if (references > 1)
            {
                _epochRefs[epoch] = references - 1;
                return;
            }

            _epochRefs.Remove(epoch);
            if (_cachedSets.TryRemove(epoch, out Task<IEthashDataSet>? removed))
            {
                _recent[epoch] = new DataSetWithTime(_timeProvider.GetTimestamp(), removed);
                _recentExpiry ??= _timeProvider.CreateTimer(
                    static state => ((HintBasedCache)state!).ExpireRecent(), this, RecentRetention, RecentRetention);
            }

            Interlocked.Decrement(ref _cachedEpochsCount);
        }

        [MethodImpl(MethodImplOptions.Synchronized)]
        private void ExpireRecent()
        {
            long now = _timeProvider.GetTimestamp();
            foreach (KeyValuePair<uint, DataSetWithTime> recent in _recent.ToList())
            {
                if (_timeProvider.GetElapsedTime(recent.Value.Timestamp, now) >= RecentRetention)
                    _recent.Remove(recent.Key);
            }

            if (_recent.Count == 0)
            {
                _recentExpiry?.Dispose();
                _recentExpiry = null;
            }
        }

        public IEthashDataSet? Get(uint epoch)
        {
            _cachedSets.TryGetValue(epoch, out Task<IEthashDataSet>? dataSetTask);
            return dataSetTask?.Result;
        }
    }
}
