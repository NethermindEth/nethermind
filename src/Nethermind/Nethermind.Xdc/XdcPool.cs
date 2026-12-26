// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Nethermind.Core.Collections;

namespace Nethermind.Xdc;

public class XdcPool<T> where T : IXdcPoolItem
{
    internal const int MaxKeysPerSignerPerRound = 2;
    private readonly Dictionary<(ulong Round, Hash256 Hash), Dictionary<Address, T>> _items = [];
    private readonly Dictionary<(ulong Round, Address Signer), int> _keysPerSigner = [];
    private readonly McsLock _lock = new();

    public long Add(T item)
    {
        TryAdd(item, out long count);
        return count;
    }

    internal bool TryAdd(T item) => TryAdd(item, out _);

    private bool TryAdd(T item, out long count)
    {
        if (item.Signer is not { } signer)
            throw new ArgumentException($"Signature must be recovered before adding {typeof(T).Name}.");

        using McsLock.Disposable lockRelease = _lock.Acquire();
        {
            (ulong Round, Hash256 hash) key = item.PoolKey();
            _items.TryGetValue(key, out Dictionary<Address, T>? list);
            count = list?.Count ?? 0;
            if (list?.ContainsKey(signer) == true) return true;

            // Retain one conflicting vote for equivocation evidence.
            ref int signerKeys = ref CollectionsMarshal.GetValueRefOrAddDefault(_keysPerSigner, (key.Round, signer), out _);
            if (signerKeys >= MaxKeysPerSignerPerRound) return false;

            if (list is null)
            {
                list = [];
                _items.Add(key, list);
            }
            list.Add(signer, item);
            signerKeys++;
            count = list.Count;
            return true;
        }
    }

    public void EndRound(ulong round)
    {
        using McsLock.Disposable lockRelease = _lock.Acquire();
        {
            foreach ((ulong Round, Hash256 Hash) key in _items.Keys)
            {
                if (key.Round <= round)
                {
                    _items.Remove(key, out Dictionary<Address, T>? _);
                }
            }

            foreach ((ulong Round, Address Signer) key in _keysPerSigner.Keys)
            {
                if (key.Round <= round) _keysPerSigner.Remove(key);
            }
        }
    }

    internal void RemoveRoundsOutsideRetention(ulong latestRound, ulong retainedRoundCount)
    {
        if (latestRound < retainedRoundCount)
            return;

        EndRound(latestRound - retainedRoundCount);
    }

    public IReadOnlyCollection<T> GetItemsByKey(T item)
    {
        using McsLock.Disposable lockRelease = _lock.Acquire();
        {
            (ulong Round, Hash256 hash) key = item.PoolKey();
            if (_items.TryGetValue(key, out Dictionary<Address, T>? list))
            {
                //Allocating a new array since it goes outside the lock
                return list.Values.ToArray();
            }
            return [];
        }
    }

    public long GetCount(T item)
    {
        using McsLock.Disposable lockRelease = _lock.Acquire();
        {
            (ulong Round, Hash256 hash) key = item.PoolKey();
            if (_items.TryGetValue(key, out Dictionary<Address, T>? list))
            {
                return list.Values.Count;
            }
            return 0;
        }
    }

    public ArrayPoolList<IReadOnlyCollection<T>> GetGroupsByRound(ulong round)
    {
        using McsLock.Disposable lockRelease = _lock.Acquire();
        ArrayPoolList<IReadOnlyCollection<T>> result = new(0);
        foreach (KeyValuePair<(ulong Round, Hash256 Hash), Dictionary<Address, T>> pair in _items)
        {
            if (pair.Key.Round == round)
                result.Add(pair.Value.Values.ToArray());
        }
        return result;
    }

    public IDictionary<(ulong Round, Hash256 Hash), Dictionary<Address, T>> GetItems()
    {
        using McsLock.Disposable lockRelease = _lock.Acquire();
        {
            Dictionary<(ulong Round, Hash256 Hash), Dictionary<Address, T>> snapshot = [with(_items.Count)];
            foreach (KeyValuePair<(ulong Round, Hash256 Hash), Dictionary<Address, T>> pair in _items)
            {
                snapshot[pair.Key] = [with(pair.Value)];
            }

            return snapshot;
        }
    }
}

public interface IXdcPoolItem
{
    (ulong Round, Hash256 hash) PoolKey();
    Address? Signer { get; }
}
