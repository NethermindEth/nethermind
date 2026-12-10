// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Eez.Prove.V2;

namespace Nethermind.Eez.Attester;

internal sealed class StreamingSessionRegistry : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<ByteString, Entry> _sessions = [];
    private readonly int _maxSessions;
    private readonly WindowLimits _sessionLimits;
    private readonly NativeStreamingProfile? _nativeProfile;
    private long _created;
    private bool _disposed;
    internal StreamingProtocolRules Rules { get; }

    internal StreamingSessionRegistry(int maxSessions, WindowLimits sessionLimits, StreamingProtocolRules rules, NativeStreamingProfile? nativeProfile = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSessions);
        if (rules.HasNativeHistory != (nativeProfile is not null))
            throw new ArgumentException("Native session profile does not match its execution configuration.", nameof(nativeProfile));
        Rules = rules;
        _nativeProfile = nativeProfile;
        _maxSessions = maxSessions;
        _sessionLimits = sessionLimits;
    }

    internal StreamingSession Begin(string authenticatedOwner, Begin begin, int frameBytes = 0)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StreamingSession session = new(authenticatedOwner, begin, _sessionLimits, Rules, frameBytes, _nativeProfile);
            List<ByteString>? released = null;
            foreach (KeyValuePair<ByteString, Entry> pair in _sessions)
                if (pair.Value.Session.CanRelease) (released ??= []).Add(pair.Key);
            if (released is not null) foreach (ByteString id in released) _sessions.Remove(id);
            if (_sessions.Count >= _maxSessions && !EvictDetached())
                throw new RpcException(new Status(StatusCode.ResourceExhausted, "session registry limit exceeded"));
            _sessions.Add(session.Id, new Entry(session, ++_created));
            return session;
        }
    }

    internal (StreamingSession Session, SessionBinding Binding, Task Revoked) ResumeAttachment(string authenticatedOwner, ByteString id, ulong rollupId, Resume? resume = null)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_sessions.TryGetValue(id, out Entry? entry) || entry.Session.RollupId != rollupId)
                throw new RpcException(new Status(StatusCode.NotFound, "session unavailable"));
            (SessionBinding binding, Task revoked) = entry.Session.ResumeAttachment(authenticatedOwner, resume);
            return (entry.Session, binding, revoked);
        }
    }

    internal void Detach(StreamingSession session, SessionBinding binding)
    {
        lock (_lock)
        {
            if (!_disposed && _sessions.TryGetValue(session.Id, out Entry? entry) && ReferenceEquals(entry.Session, session))
                session.Detach(binding);
        }
    }

    private bool EvictDetached()
    {
        Entry? oldest = null;
        foreach (Entry entry in _sessions.Values)
            if (entry.Session.CanEvict && (oldest is null || entry.Created < oldest.Created)) oldest = entry;
        if (oldest is null || !oldest.Session.RetireDetached()) return false;
        _sessions.Remove(oldest.Session.Id);
        return true;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (Entry entry in _sessions.Values) entry.Session.Retire();
            _sessions.Clear();
        }
    }

    private sealed record Entry(StreamingSession Session, long Created);
}
