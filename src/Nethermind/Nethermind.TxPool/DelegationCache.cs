// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Nethermind.TxPool;

internal sealed class DelegationCache(ulong chainId)
{
    private readonly ConcurrentDictionary<AddressAsKey, PendingNonces> _pendingNonces = new();
    private readonly Lock _lock = new();

    /// <summary>Returns the authority <paramref name="tuple"/> can delegate on this chain, or <c>null</c> when it cannot.</summary>
    /// <remarks>EIP-7702 skips a tuple whose chain id is neither 0 nor the local one, so such a tuple never delegates its authority.</remarks>
    public Address? GetAuthority(AuthorizationTuple tuple) =>
        tuple.ChainId.IsZero || tuple.ChainId == chainId ? tuple.Authority : null;

    /// <summary>Whether a pooled authorization by <paramref name="authority"/> can still apply at or after <paramref name="accountNonce"/>.</summary>
    /// <remarks>An authorization applies only while its nonce equals the authority's, and account nonces never decrease,
    /// so one below <paramref name="accountNonce"/> can never apply again.</remarks>
    public bool HasPending(AddressAsKey authority, ulong accountNonce)
    {
        if (!_pendingNonces.ContainsKey(authority))
            return false;

        lock (_lock)
        {
            return _pendingNonces.TryGetValue(authority, out PendingNonces? nonces) && nonces.Maximum >= accountNonce;
        }
    }

    public void Add(AuthorizationTuple tuple)
    {
        if (GetAuthority(tuple) is not { } authority)
            return;

        lock (_lock)
        {
            _pendingNonces.GetOrAdd(authority, static _ => new()).Add(tuple.Nonce);
        }
    }

    public void Remove(AuthorizationTuple tuple)
    {
        if (GetAuthority(tuple) is not { } authority)
            return;

        lock (_lock)
        {
            if (_pendingNonces.TryGetValue(authority, out PendingNonces? nonces) && nonces.Remove(tuple.Nonce))
                _pendingNonces.TryRemove(authority, out _);
        }
    }

    private sealed class PendingNonces
    {
        private SortedDictionary<ulong, int>? _counts;
        private int _singleCount;

        public ulong Maximum { get; private set; }

        public void Add(ulong nonce)
        {
            if (_counts is null)
            {
                if (_singleCount == 0 || nonce == Maximum)
                {
                    Maximum = nonce;
                    _singleCount++;
                    return;
                }

                _counts = new SortedDictionary<ulong, int>(DescendingNonceComparer.Instance) { [Maximum] = _singleCount };
            }

            _counts[nonce] = _counts.GetValueOrDefault(nonce) + 1;
            if (nonce > Maximum) Maximum = nonce;
        }

        public bool Remove(ulong nonce)
        {
            if (_counts is null) return nonce == Maximum && --_singleCount == 0;

            if (!_counts.TryGetValue(nonce, out int count)) return false;
            if (count > 1)
            {
                _counts[nonce] = count - 1;
                return false;
            }

            _counts.Remove(nonce);
            if (_counts.Count == 0) return true;
            if (nonce == Maximum)
            {
                foreach ((ulong highest, _) in _counts)
                {
                    Maximum = highest;
                    break;
                }
            }
            return false;
        }
    }

    private sealed class DescendingNonceComparer : IComparer<ulong>
    {
        public static readonly DescendingNonceComparer Instance = new();

        public int Compare(ulong first, ulong second) => second.CompareTo(first);
    }
}
