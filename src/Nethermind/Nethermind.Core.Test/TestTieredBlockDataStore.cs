// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Historical;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Repositories;
using NSubstitute;

namespace Nethermind.Core.Test;

public static class TestTieredBlockDataStore
{
    /// <summary>A store that keeps every value in <paramref name="db"/>.</summary>
    public static TieredBlockDataStore DatabaseOnly(IDb db) => Over(db, NullHistoricalBlobStore.Instance, Substitute.For<ISyncPivotStore>());

    /// <summary>A block store that keeps everything in <paramref name="db"/>.</summary>
    public static BlockStore BlockStoreOver(IDb db) => new(db, DatabaseOnly(db));

    /// <summary>A store over <paramref name="db"/> and <paramref name="historical"/>, split at the pivot of <paramref name="syncPivotStore"/>, with no history cutoff.</summary>
    public static TieredBlockDataStore Over(IDb db, IHistoricalBlobStore historical, ISyncPivotStore syncPivotStore) =>
        new(db, bareHashFallback: true, historical, HistoricalValueCopier.Instance, syncPivotStore, new ChainLevelInfoRepository(new MemDb()), NoCutoff.Instance, LimboLogs.Instance);

    private sealed class NoCutoff : IHistoryCutoff
    {
        public static readonly NoCutoff Instance = new();

        public ulong? CutoffBlockNumber => null;
    }
}
