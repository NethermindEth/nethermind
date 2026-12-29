// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Repositories;
using NSubstitute;

namespace Nethermind.Core.Test;

public static class TestTieredBlockDataStore
{
    /// <summary>A store that keeps every value in <paramref name="db"/>.</summary>
    public static TieredBlockDataStore DatabaseOnly(IDb db) => Over(db, NullFlatFileStore.Instance, Substitute.For<ISyncPivotStore>());

    /// <summary>A block store that keeps everything in <paramref name="db"/>.</summary>
    public static BlockStore BlockStoreOver(IDb db) => new(db, DatabaseOnly(db));

    /// <summary>A store over <paramref name="db"/> and <paramref name="flatFiles"/>, with the pivot of <paramref name="syncPivotStore"/> and no history cutoff.</summary>
    public static TieredBlockDataStore Over(IDb db, IFlatFileStore flatFiles, ISyncPivotStore syncPivotStore) =>
        new("test", db, bareHashFallback: true, flatFiles, FlatFileValueCopier.Instance, syncPivotStore, new ChainLevelInfoRepository(new MemDb()), NoCutoff.Instance, LimboLogs.Instance);

    private sealed class NoCutoff : IHistoryCutoff
    {
        public static readonly NoCutoff Instance = new();

        public ulong? CutoffBlockNumber => null;
    }
}
