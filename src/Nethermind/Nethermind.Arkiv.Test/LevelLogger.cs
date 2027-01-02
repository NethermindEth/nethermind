// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Linq;
using Nethermind.Logging;

namespace Nethermind.Arkiv.Test;

/// <summary>A log that keeps every message with its level, for tests that pin the level a message is logged at.</summary>
internal sealed class LevelLogger : InterfaceLogger
{
    private readonly ConcurrentQueue<(string Level, string Text)> _entries = new();

    public ILogManager Manager => new OneLoggerLogManager(new ILogger(this));

    /// <summary>The messages containing <paramref name="text"/>, each with its level.</summary>
    public (string Level, string Text)[] Containing(string text) => _entries.Where(e => e.Text.Contains(text, StringComparison.Ordinal)).ToArray();

    /// <summary>The levels of the messages containing <paramref name="text"/>, in the order they were logged.</summary>
    public string[] LevelsOf(string text) => Containing(text).Select(e => e.Level).ToArray();

    public void Info(string text) => _entries.Enqueue((nameof(Info), text));
    public void Warn(string text) => _entries.Enqueue((nameof(Warn), text));
    public void Debug(string text) => _entries.Enqueue((nameof(Debug), text));
    public void Trace(string text) => _entries.Enqueue((nameof(Trace), text));
    public void Error(string text, Exception? ex = null) => _entries.Enqueue((nameof(Error), text));

    public bool IsInfo => true;
    public bool IsWarn => true;
    public bool IsDebug => true;
    public bool IsTrace => true;
    public bool IsError => true;
}
