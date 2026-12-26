// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.State.Flat.PersistedSnapshots.Storage;

/// <summary>
/// Persisted-snapshot metadata catalog: the source of truth for which persisted snapshots exist across
/// restarts. <see cref="NullSnapshotCatalog"/> is wired in its place when long finality is disabled.
/// </summary>
public interface ISnapshotCatalog
{
    /// <summary>Persist a catalog entry, keyed by its <c>(To, tier)</c> tuple; replaces any entry at that key.</summary>
    void Add(CatalogEntry entry);

    /// <summary>Remove the entry at <c>(to, tier)</c>. Returns <c>true</c> when one was present.</summary>
    bool Remove(in StateId to, SnapshotTier tier);

    /// <summary>Remove every row by its raw key, without decoding it. Returns the number of rows removed.</summary>
    int Clear();

    /// <summary>Make every change so far survive a power loss; throws when that fails.</summary>
    /// <remarks>
    /// Must be called after a row is removed or replaced and before the space of its snapshot is reclaimed: a row that
    /// comes back after a power loss would otherwise point at zeroed or reused bytes.
    /// </remarks>
    void Sync();

    /// <summary>Stream all catalog entries (unordered); eagerly version-checks and seeds metadata.</summary>
    IEnumerable<CatalogEntry> Load();
}
