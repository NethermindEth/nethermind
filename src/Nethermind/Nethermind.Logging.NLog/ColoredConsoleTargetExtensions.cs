// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using NLog.Targets;

namespace Nethermind.Logging.NLog;

public static class ColoredConsoleTargetExtensions
{
    /// <summary>
    /// Colors the rows of <paramref name="target"/> by log level as NLog 5 did by default.
    /// </summary>
    /// <remarks>
    /// NLog 6 changed the default row colors: errors turned red, warnings yellow and trace lines gray.
    /// These are NLog 5's defaults for output without ANSI escape codes, the mode a target uses unless
    /// <see cref="ColoredConsoleTarget.EnableAnsiOutput"/> is set.
    /// </remarks>
    public static void UseNLog5RowColors(this ColoredConsoleTarget target)
    {
        target.UseDefaultRowHighlightingRules = false;
        target.RowHighlightingRules.Add(new("level == LogLevel.Fatal", ConsoleOutputColor.Red, ConsoleOutputColor.NoChange));
        target.RowHighlightingRules.Add(new("level == LogLevel.Error", ConsoleOutputColor.Yellow, ConsoleOutputColor.NoChange));
        target.RowHighlightingRules.Add(new("level == LogLevel.Warn", ConsoleOutputColor.Magenta, ConsoleOutputColor.NoChange));
        target.RowHighlightingRules.Add(new("level == LogLevel.Info", ConsoleOutputColor.White, ConsoleOutputColor.NoChange));
        target.RowHighlightingRules.Add(new("level == LogLevel.Debug", ConsoleOutputColor.Gray, ConsoleOutputColor.NoChange));
        target.RowHighlightingRules.Add(new("level == LogLevel.Trace", ConsoleOutputColor.DarkGray, ConsoleOutputColor.NoChange));
    }
}
