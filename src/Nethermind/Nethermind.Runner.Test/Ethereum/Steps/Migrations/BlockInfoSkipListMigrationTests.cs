// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Init.Steps.Migrations;
using Nethermind.Logging;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Ethereum.Steps.Migrations;

[Parallelizable(ParallelScope.All)]
public class BlockInfoSkipListMigrationTests
{
    // Two full chunks and part of a third: block 8192 ends the second chunk and skips to genesis, so it is built last.
    private const int Length = 2 * 4096 + 5;

    // An entry stored meanwhile, as by a lookup, does not stop the build; only the marker of a completed one does.
    // The build stores its marker only after flushing the entries, which it writes without the WAL.
    [TestCase(false, ExpectedResult = Length + 1)]
    [TestCase(true, ExpectedResult = 2)]
    public async Task<int> Builds_an_entry_for_every_main_chain_block_unless_built_before(bool builtBefore)
    {
        BlockTreeBuilder builder = Core.Test.Builders.Build.A.BlockTree().OfChainLength(Length + 1);
        BlockTree blockTree = builder.TestObject;
        FlushRecordingDb db = new();
        byte[] headKey = new byte[40];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockTree.Head!.Number, blockTree.Head.Hash!.ValueHash256, headKey);
        db.Set(headKey, [1]);
        if (builtBefore) db.Set(BlockInfoSkipListMigration.GeneratedKey.Bytes, [1]);

        BlockInfoSkipList blockInfoSkipList = new(db, builder.HeaderStore, builder.ChainLevelInfoRepository, new CumulativeTotalDifficultyStrategy(new SyncConfig()), MainnetSpecProvider.Instance);
        await using BlockInfoSkipListMigration migration = new(db, blockTree, builder.HeaderStore, blockInfoSkipList, LimboLogs.Instance);
        await migration.Run(CancellationToken.None);
        await migration.Completion;

        // Disposed again at the end of the test, as the container may dispose it twice.
        await migration.DisposeAsync();
        Assert.That(db.MarkerStoredAfterFlush, Is.EqualTo(!builtBefore));
        return db.Count;
    }

    private sealed class FlushRecordingDb : MemDb
    {
        private bool _flushed;

        public bool MarkerStoredAfterFlush { get; private set; }

        public override void Flush(bool onlyWal = false) => _flushed |= !onlyWal;

        public override void Set(ReadOnlySpan<byte> key, byte[] value, WriteFlags flags = WriteFlags.None)
        {
            if (key.SequenceEqual(BlockInfoSkipListMigration.GeneratedKey.Bytes)) MarkerStoredAfterFlush = _flushed;
            base.Set(key, value, flags);
        }
    }
}
