// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Init.Steps;
using Nethermind.Logging;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Ethereum.Steps;

[Parallelizable(ParallelScope.All)]
public class BuildBlockInfoSkipListTests
{
    // Two full chunks and part of a third: block 8192 ends the second chunk and skips to genesis, so it is built last.
    private const int Length = 2 * 4096 + 5;

    [TestCase(false, ExpectedResult = Length)]
    [TestCase(true, ExpectedResult = 1)]
    public async Task<int> Builds_an_entry_for_every_main_chain_block_only_when_the_database_is_empty(bool hasEntry)
    {
        BlockTreeBuilder builder = Core.Test.Builders.Build.A.BlockTree().OfChainLength(Length + 1);
        BlockTree blockTree = builder.TestObject;
        MemDb db = new();
        if (hasEntry) db.Set(blockTree.Head!.Hash!.Bytes, [1]);

        BlockInfoSkipList blockInfoSkipList = new(db, blockTree, new CumulativeTotalDifficultyStrategy(new SyncConfig()), MainnetSpecProvider.Instance);
        await using BuildBlockInfoSkipList step = new(db, blockTree, builder.HeaderStore, blockInfoSkipList, LimboLogs.Instance);
        await step.Execute(CancellationToken.None);
        await step.Completion;

        return db.Count;
    }
}
