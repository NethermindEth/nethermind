// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Db;
using Nethermind.Logging;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// A clock that stands still until a test moves it on, its timestamps in ticks: <see cref="Advance"/> moves its
/// time and its timestamps alike, as time passing does; <see cref="StepWall"/> moves its time alone, as a step of
/// the system's clock does.
/// </summary>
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

/// <summary>A log that runs a step at each Info message, and at each Warn message.</summary>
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

/// <summary>
/// A database whose batches write each change at once, as MemDb's do, that runs a step at each WAL sync, and whose
/// next WAL sync fails when asked, after the writes before it have landed.
/// </summary>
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
