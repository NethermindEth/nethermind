// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Nethermind.Core.Extensions;
using Nethermind.JsonRpc;

namespace Nethermind.Runner.JsonRpc;

internal sealed class UnsentResponseCounter(ClientAddressResolver clientAddressResolver)
{
    internal const int CallerShareDivisor = 16;
    private const string ForwardedForHeader = "X-Forwarded-For";
    internal static readonly long CountedResponseBytes = 1.MiB;
    internal static readonly TimeSpan WarningInterval = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private readonly Dictionary<CallerKey, (long Bytes, int Responses)> _callers = [];
    private long _bytes;
    private long _nextWarningTimestamp;
    private long _suppressedWarnings;

    public static long CallerLimit(long limit) => Math.Max(1, limit / CallerShareDivisor);

    public static bool IsCounted(long responseBytes) => responseBytes > CountedResponseBytes;

    /// <summary>Finds the caller that the limits per address apply to.</summary>
    public CallerKey ResolveCaller(HttpContext context, out IPAddress? clientAddress, out bool forwarded)
    {
        ConnectionInfo connection = context.Connection;
        if (connection.RemoteIpAddress is not { } peer)
        {
            clientAddress = null;
            forwarded = false;
            return new CallerKey(default, connection.Id ?? string.Empty);
        }

        clientAddress = clientAddressResolver.Resolve(peer, context.Request.Headers[ForwardedForHeader], out forwarded);
        return new CallerKey(ClientAddressResolver.GetAddressKey(clientAddress), null);
    }

    public UnsentResponseLimit TryReserve(CallerKey caller, long responseBytes, long bytes, bool responseCounted, long limit, int maxResponsesPerCaller, long callerAllowance = 0)
    {
        long callerLimit = CallerLimit(limit) + callerAllowance;
        bool countsNow = !responseCounted && IsCounted(responseBytes + bytes);
        lock (_lock)
        {
            if (_bytes + bytes > limit)
            {
                return UnsentResponseLimit.Node;
            }

            _callers.TryGetValue(caller, out (long Bytes, int Responses) state);
            if (state.Bytes > responseBytes && state.Bytes + bytes > callerLimit)
            {
                return UnsentResponseLimit.AddressSize;
            }

            if (countsNow && maxResponsesPerCaller > 0 && state.Responses >= maxResponsesPerCaller)
            {
                return UnsentResponseLimit.AddressResponses;
            }

            _callers[caller] = (state.Bytes + bytes, countsNow ? state.Responses + 1 : state.Responses);
            _bytes += bytes;
            return UnsentResponseLimit.None;
        }
    }

    public void Release(CallerKey caller, long bytes, bool responseCounted)
    {
        lock (_lock)
        {
            if (!_callers.TryGetValue(caller, out (long Bytes, int Responses) state))
            {
                return;
            }

            long released = Math.Min(bytes, state.Bytes);
            (long Bytes, int Responses) next = (state.Bytes - released, responseCounted ? Math.Max(0, state.Responses - 1) : state.Responses);
            if (next is { Bytes: 0, Responses: 0 })
            {
                _callers.Remove(caller);
            }
            else
            {
                _callers[caller] = next;
            }

            _bytes -= released;
        }
    }

    /// <summary>Allows one warning per <see cref="WarningInterval"/>.</summary>
    /// <param name="suppressed">The number of warnings skipped since the last allowed one.</param>
    public bool TryStartWarning(out long suppressed)
    {
        long now = Stopwatch.GetTimestamp();
        long next = Volatile.Read(ref _nextWarningTimestamp);
        if (now < next || Interlocked.CompareExchange(ref _nextWarningTimestamp, now + (long)(WarningInterval.TotalSeconds * Stopwatch.Frequency), next) != next)
        {
            Interlocked.Increment(ref _suppressedWarnings);
            suppressed = 0;
            return false;
        }

        suppressed = Interlocked.Exchange(ref _suppressedWarnings, 0);
        return true;
    }

    internal readonly record struct CallerKey(UInt128 Address, string? ConnectionId);
}

internal enum UnsentResponseLimit
{
    None,
    Node,
    AddressSize,
    AddressResponses
}
