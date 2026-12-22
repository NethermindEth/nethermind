// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Synchronization.Peers;
using NSubstitute;

namespace Nethermind.Arkiv.Test;

/// <summary>A clock a test moves: <see cref="Advance"/> as time passing does, <see cref="StepWall"/> as a step of the system's clock does.</summary>
internal sealed class ManualClock : TimeProvider
{
    private long _elapsed;
    private long _wall;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_wall);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _elapsed;

    public void Advance(TimeSpan by)
    {
        _elapsed += by.Ticks;
        _wall += by.Ticks;
    }

    public void StepWall(TimeSpan by) => _wall += by.Ticks;
}

/// <summary>Runs a step at each Info message, and at each Warn message.</summary>
internal sealed class HookLogger : InterfaceLogger
{
    public Action<string>? OnInfo { get; set; }
    public Action<string>? OnWarn { get; set; }
    public ILogManager Manager => new OneLoggerLogManager(new ILogger(this));
    public void Info(string text) => OnInfo?.Invoke(text);
    public void Warn(string text) => OnWarn?.Invoke(text);
    public void Debug(string text) { }
    public void Trace(string text) { }
    public void Error(string text, Exception? ex = null) { }
    public bool IsInfo => true;
    public bool IsWarn => true;
    public bool IsDebug => false;
    public bool IsTrace => false;
    public bool IsError => false;
}

/// <summary>Runs a step at each WAL sync, and can fail the next one, after the writes before it have landed.</summary>
internal sealed class WalFaultingDb : MemDb
{
    public bool FailNextWal { get; set; }
    public Action? OnWalSync { get; set; }

    public override void Flush(bool onlyWal = false)
    {
        if (!onlyWal) return;
        OnWalSync?.Invoke();
        if (!FailNextWal) return;
        FailNextWal = false;
        throw new IOException("injected WAL failure");
    }
}

internal static class ArkivPeers
{
    /// <summary>A connected peer that speaks <c>arkiv/1</c> as <paramref name="arkiv"/>.</summary>
    public static PeerInfo Connected(PublicKey key, IArkivSyncPeer arkiv)
    {
        ISyncPeer peer = Substitute.For<ISyncPeer>();
        peer.Id.Returns(key);
        peer.TryGetSatelliteProtocol(ArkivSyncProtocol.Code, out Arg.Any<IArkivSyncPeer>()!).Returns(c =>
        {
            c[1] = arkiv;
            return true;
        });
        return new PeerInfo(peer);
    }
}
