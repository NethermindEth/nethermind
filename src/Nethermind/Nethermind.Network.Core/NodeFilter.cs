// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core.Caching;
using Nethermind.Core.Extensions;

namespace Nethermind.Network;

/// <summary>
/// Capacity-bounded filter that rejects repeat connection attempts from the same address (or address bucket)
/// for a short timeout window. Use <see cref="AcceptAll"/> when filtering is disabled.
/// </summary>
public sealed class NodeFilter
{
    private static readonly long DefaultTimeoutMs = (long)TimeSpan.FromMinutes(5).TotalMilliseconds;

    /// <summary>
    /// A filter that always accepts every address. Used when filtering is disabled.
    /// </summary>
    public static readonly NodeFilter AcceptAll = new();

    private readonly ClockCache<IpSubnetKey, LastSeen>? _cache;
    private readonly Lock _lock = new();
    private readonly bool _exactMatchOnly;
    private readonly ParsedIPAddress? _parsedCurrentIp;
    private readonly long _timeoutMs;
    // Null in production: entries are timed with Environment.TickCount64. Tests pass a manual clock.
    private readonly TimeProvider? _timeProvider;

    private NodeFilter() { }

    public NodeFilter(int size, bool exactMatchOnly, IPAddress? currentIp)
        : this(size, exactMatchOnly, currentIp, DefaultTimeoutMs) { }

    internal NodeFilter(int size, bool exactMatchOnly, IPAddress? currentIp, long timeoutMs, TimeProvider? timeProvider = null)
    {
        _cache = new(size);
        _exactMatchOnly = exactMatchOnly;
        _parsedCurrentIp = currentIp is not null ? ParsedIPAddress.Parse(currentIp) : null;
        _timeoutMs = timeoutMs;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Creates a <see cref="NodeFilter"/> from common parameters, returning <see cref="AcceptAll"/> when disabled.
    /// </summary>
    public static NodeFilter Create(int maxActivePeers, bool filterEnabled, bool subnetBucketing, IPAddress? currentIp)
        => filterEnabled ? new NodeFilter(Math.Max(4, maxActivePeers * 4), !subnetBucketing, currentIp) : AcceptAll;

    /// <summary>
    /// Creates an exact-match filter with a custom timeout window.
    /// </summary>
    public static NodeFilter CreateExact(int size, TimeSpan timeout)
        => new(size, exactMatchOnly: true, currentIp: null, (long)timeout.TotalMilliseconds);

    /// <summary>
    /// Checks whether <paramref name="ipAddress"/> should be accepted.
    /// Returns <c>true</c> if the address was not seen recently, <c>false</c> if it was.
    /// </summary>
    public bool TryAccept(IPAddress ipAddress, bool exactOnly = false)
    {
        if (_cache is null) return true;

        IpSubnetKey key = GetKey(ipAddress, exactOnly);
        if (WasSeenRecently(key, NowMs())) return false;

        using Lock.Scope scope = _lock.EnterScope();
        // Refresh after waiting for the lock so acceptance starts a full timeout window.
        long now = NowMs();
        if (_cache.TryGet(key, out LastSeen lastSeen))
        {
            if (now - lastSeen.Timestamp < _timeoutMs)
                return false;

            Volatile.Write(ref lastSeen.Timestamp, now);
        }
        else
        {
            _cache.Set(key, new LastSeen(now));
        }
        return true;
    }

    /// <summary>
    /// Checks whether an address would be accepted without recording it.
    /// </summary>
    internal bool WouldAccept(IPAddress ipAddress, bool exactOnly = false)
    {
        if (_cache is null) return true;

        return !WasSeenRecently(GetKey(ipAddress, exactOnly), NowMs());
    }

    public void Touch(IPAddress ipAddress, bool exactOnly = false)
    {
        if (_cache is null)
        {
            return;
        }

        IpSubnetKey key = GetKey(ipAddress, exactOnly);
        using Lock.Scope scope = _lock.EnterScope();
        long now = NowMs();
        if (_cache.TryGet(key, out LastSeen lastSeen))
        {
            Volatile.Write(ref lastSeen.Timestamp, now);
        }
        else
        {
            _cache.Set(key, new LastSeen(now));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long NowMs() => _timeProvider is null ? Environment.TickCount64 : (long)_timeProvider.GetElapsedTime(0).TotalMilliseconds;

    // Mutate the timestamp without replacing ClockCache's dictionary entry on every packet.
    private sealed class LastSeen(long timestamp)
    {
        public long Timestamp = timestamp;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IpSubnetKey GetKey(IPAddress ipAddress, bool exactOnly)
        => _exactMatchOnly || exactOnly
            ? IpSubnetKey.Exact(ipAddress)
            : (_parsedCurrentIp is { } current
                ? IpSubnetKey.CreateNodeFilterKey(ipAddress, in current)
                : IpSubnetKey.DefaultKey(ipAddress));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool WasSeenRecently(IpSubnetKey key, long now)
        => _cache!.TryGet(key, out LastSeen lastSeen) && now - Volatile.Read(ref lastSeen.Timestamp) < _timeoutMs;

}
