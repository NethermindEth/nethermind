// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Evm.State;
using EvmMetrics = Nethermind.Evm.Metrics;

namespace Nethermind.State;

/// <summary>
/// Folds a world-state scope's <see cref="LocalMetrics"/> accumulator into the global
/// <c>Db.Metrics</c> / <see cref="EvmMetrics"/> counters and resets it.
/// </summary>
/// <remarks>
/// The journal does not reference <c>Nethermind.Db</c>, so the trie and storage counters go through
/// <see cref="FlushDbMetrics"/>, which <c>Nethermind.State</c> installs once when it loads; without it they are
/// dropped. Called on the same thread that accumulated, so the global counters' main/other split (keyed off
/// <c>IsBlockProcessingThread</c>) stays correct.
/// </remarks>
internal static class LocalMetricsFlush
{
    /// <summary>Folds the trie and storage counters into <c>Db.Metrics</c>; <see langword="null"/> until installed.</summary>
    internal static Action<LocalMetrics>? FlushDbMetrics;

    internal static void Flush(this LocalMetrics m)
    {
        FlushDbMetrics?.Invoke(m);

        if (m.AccountWrites != 0) EvmMetrics.AddAccountWrites(m.AccountWrites);
        if (m.AccountDeleted != 0) EvmMetrics.AddAccountDeleted(m.AccountDeleted);
        if (m.StorageWrites != 0) EvmMetrics.AddStorageWrites(m.StorageWrites);
        if (m.CodeWrites != 0) EvmMetrics.AddCodeWrites(m.CodeWrites);
        if (m.CodeBytesWritten != 0) EvmMetrics.AddCodeBytesWritten(m.CodeBytesWritten);

        m.Reset();
    }
}
