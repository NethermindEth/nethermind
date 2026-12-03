// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Consensus;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

public class MergeTotalDifficultyStrategyTests
{
    [TestCase(5UL, 0UL, 100UL, ExpectedResult = 100UL, TestName = "{m}(proof-of-stake block)")]
    [TestCase(5UL, 3UL, 100UL, ExpectedResult = null, TestName = "{m}(proof-of-work block)")]
    [TestCase(0UL, 7UL, 100UL, ExpectedResult = 7UL, TestName = "{m}(genesis)")]
    [TestCase(5UL, 0UL, null, ExpectedResult = null, TestName = "{m}(final total difficulty unknown)")]
    public ulong? Anchors_proof_of_stake_blocks_at_the_final_total_difficulty(ulong number, ulong difficulty, ulong? finalTotalDifficulty)
    {
        IPoSSwitcher poSSwitcher = Substitute.For<IPoSSwitcher>();
        poSSwitcher.FinalTotalDifficulty.Returns((UInt256?)finalTotalDifficulty);
        MergeTotalDifficultyStrategy strategy = new(new CumulativeTotalDifficultyStrategy(new SyncConfig()), new Lazy<IPoSSwitcher>(poSSwitcher));

        return (ulong?)strategy.GetTotalDifficulty(number, TestItem.KeccakA.ValueHash256, difficulty);
    }
}
