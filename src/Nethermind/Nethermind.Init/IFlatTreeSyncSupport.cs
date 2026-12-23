// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Init;

/// <summary>Whether the flat backend may run a trie node state sync: <c>Sync.FastSync</c> without <c>Sync.SnapSync</c>.</summary>
/// <remarks>
/// A trie node sync written straight into flat leaves holes after a restart and stale storage when the pivot moves, so
/// <see cref="FlatStateActivationPolicy"/> refuses one at startup. A plugin whose tree sync store avoids both registers an
/// implementation that allows it.
/// </remarks>
public interface IFlatTreeSyncSupport
{
    bool AllowsTreeSync { get; }

    /// <summary>The setting that keeps an otherwise supported tree sync from running and how to change it, or null when there is none.</summary>
    string? ConfigConflict { get; }
}

/// <summary>Refuses a trie node state sync on the flat backend.</summary>
public sealed class NoFlatTreeSyncSupport : IFlatTreeSyncSupport
{
    public static NoFlatTreeSyncSupport Instance { get; } = new();

    public bool AllowsTreeSync => false;

    public string? ConfigConflict => null;
}
