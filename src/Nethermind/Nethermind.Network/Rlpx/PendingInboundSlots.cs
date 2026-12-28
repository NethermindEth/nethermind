// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.EventArg;

namespace Nethermind.Network.Rlpx;

internal sealed class PendingInboundSlots(int ordinaryLimit, int sourceLimit)
{
    internal const int PrivilegedLimit = 8;
    private readonly Lock _lock = new();
    private readonly Dictionary<NodeFilter.IpSubnetKey, int> _sources = [];
    private readonly Dictionary<NodeFilter.IpSubnetKey, int> _prefixes = [];
    private int _ordinary;
    private int _privileged;

    internal readonly record struct Source(NodeFilter.IpSubnetKey Key, NodeFilter.IpSubnetKey? Prefix)
    {
        internal static Source From(IPAddress address)
        {
            ParsedIPAddress ip = ParsedIPAddress.Parse(address);
            return new(NodeFilter.IpSubnetKey.CreateFromParsed(in ip, 32, 64),
                ip.Family == IpFamily.IPv6 ? NodeFilter.IpSubnetKey.CreateFromParsed(in ip, 32, 56) : null);
        }
    }

    public int Count
    {
        get
        {
            lock (_lock) return _ordinary + _privileged;
        }
    }

    public bool TryReserve(Source source, bool privileged, out bool sourceLimitReached)
    {
        lock (_lock)
        {
            sourceLimitReached = false;
            if (ordinaryLimit == 0) return false;
            if (privileged)
            {
                if (_privileged == PrivilegedLimit) return false;
                _privileged++;
                return true;
            }

            int count = _sources.GetValueOrDefault(source.Key);
            int prefixCount = source.Prefix is { } prefix ? _prefixes.GetValueOrDefault(prefix) : 0;
            sourceLimitReached = count >= sourceLimit || prefixCount >= 4L * sourceLimit;
            if (sourceLimitReached || _ordinary == ordinaryLimit) return false;
            _sources[source.Key] = count + 1;
            if (source.Prefix is { } prefixKey) _prefixes[prefixKey] = prefixCount + 1;
            _ordinary++;
            return true;
        }
    }

    public void Release(Source source, bool privileged)
    {
        lock (_lock)
        {
            if (privileged)
            {
                _privileged--;
                return;
            }
            _ordinary--;
            Decrement(_sources, source.Key);
            if (source.Prefix is { } prefix) Decrement(_prefixes, prefix);
        }
    }

    /// <summary>Returns a slot unless <paramref name="released"/> says it was returned already, and sets it.</summary>
    /// <remarks>
    /// The flag changes under the same lock as the counts, so once this returns the slot is free, even if a concurrent
    /// call returned it.
    /// </remarks>
    /// <returns><see langword="true"/> if this call returned the slot.</returns>
    public bool TryRelease(Source source, bool privileged, ref bool released)
    {
        lock (_lock)
        {
            if (released) return false;
            released = true;
            Release(source, privileged);
            return true;
        }
    }

    private static void Decrement(Dictionary<NodeFilter.IpSubnetKey, int> counts, NodeFilter.IpSubnetKey key)
    {
        int count = counts[key];
        if (count == 1) counts.Remove(key);
        else counts[key] = count - 1;
    }
}

/// <summary>Holds a pending inbound slot until the peer authenticates, the session disconnects or the connection closes.</summary>
internal sealed class PendingInboundAdmission
{
    private readonly PendingInboundSlots _slots;
    private readonly Session _session;
    private readonly bool _privileged;
    private readonly PendingInboundSlots.Source _source;
    private bool _released;

    internal Task ConnectionClosed { get; }

    public PendingInboundAdmission(PendingInboundSlots slots, Session session, Task connectionClosed, bool privileged, PendingInboundSlots.Source source)
    {
        _slots = slots;
        _session = session;
        _privileged = privileged;
        _source = source;
        session.Authenticated += OnAuthenticated;
        session.Disconnected += OnDisconnected;
        ConnectionClosed = connectionClosed.ContinueWith(static (_, state) => ((PendingInboundAdmission)state!).Release(),
            this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void OnAuthenticated(object? sender, EventArgs args) => Release();
    private void OnDisconnected(object? sender, DisconnectEventArgs args) => Release();

    public void Release()
    {
        if (!_slots.TryRelease(_source, _privileged, ref _released)) return;
        _session.Authenticated -= OnAuthenticated;
        _session.Disconnected -= OnDisconnected;
    }
}
