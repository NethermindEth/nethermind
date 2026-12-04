// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Evm.State;
using DbMetrics = Nethermind.Db.Metrics;

namespace Nethermind.State;

/// <summary>
/// Folds the trie and storage counters of a <see cref="LocalMetrics"/> into <see cref="DbMetrics"/>.
/// </summary>
/// <remarks>
/// Installed as <see cref="LocalMetricsFlush.FlushDbMetrics"/> when this assembly loads, so the per-access counting stays
/// in <see cref="LocalMetrics"/> and the fold costs one delegate call per flush. Every node-side world state reaches
/// this assembly (its scope providers and managers live here) before it commits.
/// </remarks>
internal static class LocalMetricsDbFlush
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Installs the Db.Metrics fold before any world state of this assembly commits.")]
    internal static void Install() => LocalMetricsFlush.FlushDbMetrics = Flush;

    private static void Flush(LocalMetrics m)
    {
        if (m.StateTreeCacheHits != 0) DbMetrics.AddStateTreeCacheHits(m.StateTreeCacheHits);
        if (m.StateTreeReads != 0) DbMetrics.AddStateTreeReads(m.StateTreeReads);
        if (m.StateTreeWrites != 0) DbMetrics.IncrementStateTreeWrites(m.StateTreeWrites);
        if (m.StateSkippedWrites != 0) DbMetrics.IncrementStateSkippedWrites(m.StateSkippedWrites);
        if (m.StorageTreeCache != 0) DbMetrics.AddStorageTreeCache(m.StorageTreeCache);
        if (m.StorageTreeReads != 0) DbMetrics.AddStorageTreeReads(m.StorageTreeReads);
        if (m.PreBlockAccountHits != 0) DbMetrics.AddPreBlockAccountHits(m.PreBlockAccountHits);
        if (m.PreBlockAccountMisses != 0) DbMetrics.AddPreBlockAccountMisses(m.PreBlockAccountMisses);
        if (m.PreBlockStorageHits != 0) DbMetrics.AddPreBlockStorageHits(m.PreBlockStorageHits);
        if (m.PreBlockStorageMisses != 0) DbMetrics.AddPreBlockStorageMisses(m.PreBlockStorageMisses);
        if (m.StorageTreeWrites != 0) DbMetrics.IncrementStorageTreeWrites(m.StorageTreeWrites);
        if (m.StorageSkippedWrites != 0) DbMetrics.IncrementStorageSkippedWrites(m.StorageSkippedWrites);
        if (m.StorageCleared != 0) DbMetrics.IncrementStorageCleared(m.StorageCleared);
    }
}
