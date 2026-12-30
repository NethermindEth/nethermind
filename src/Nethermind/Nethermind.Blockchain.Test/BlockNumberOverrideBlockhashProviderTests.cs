// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

[Parallelizable(ParallelScope.All)]
public class BlockNumberOverrideBlockhashProviderTests
{
    private const ulong ChainLength = 600;
    private const ulong BaseNumber = 400;

    [Test]
    public async Task Resolves_from_the_base_block_ancestry([Values(-5, 0, 1, 10)] int offset, [Values] bool warmCache, [Values] bool overriddenInPlace, [Values] bool servesBaseToSuccessor)
    {
        BlockTreeBuilder builder = Build.A.BlockTree(Build.A.Block.Genesis.TestObject).OfHeadersOnly.OfChainLength(ChainLength);
        BlockTree tree = builder.TestObject;
        BlockhashProvider inner = new(new BlockhashCache(builder.HeaderStore, LimboLogs.Instance), LimboLogs.Instance);
        BlockNumberOverrideBlockhashProvider provider = new(inner, tree, servesBaseToSuccessor);
        BlockHeader @base = tree.FindHeader(BaseNumber, BlockTreeLookupOptions.None)!;
        BlockHeader call = @base.Clone();
        // As for debug_traceCall at a transaction index, where the header serves the preceding transactions first.
        if (overriddenInPlace) provider.GetBlockhash(call, BaseNumber - 1, Frontier.Instance);
        call.Number = (ulong)((long)BaseNumber + offset);
        if (warmCache) await provider.Prefetch(call, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            for (ulong number = call.Number - BlockhashProvider.MaxDepth - 2; number < call.Number + 2; number++)
            {
                Assert.That(provider.GetBlockhash(call, number, Frontier.Instance), Is.EqualTo(Expected(tree, call.Number, number, servesBaseToSuccessor)), $"BLOCKHASH({number})");
            }
        }
    }

    [Test]
    public void Cancelled_noncanonical_walk_does_not_cache_a_partial_anchor([Values] bool prefetch)
    {
        using CancellationTokenSource cancellation = new();
        IBlockFinder finder = Substitute.For<IBlockFinder>();
        IBlockhashProvider inner = Substitute.For<IBlockhashProvider>();
        BlockHeader basis = Build.A.BlockHeader.WithNumber(4).WithHash(TestItem.KeccakA).WithParentHash(TestItem.KeccakB).TestObject;
        BlockHeader parent = Build.A.BlockHeader.WithNumber(3).WithHash(TestItem.KeccakB).WithParentHash(TestItem.KeccakC).TestObject;
        BlockHeader ancestor = Build.A.BlockHeader.WithNumber(2).WithHash(TestItem.KeccakC).TestObject;
        BlockHeader call = basis.Clone();
        call.Number = 2;
        const BlockTreeLookupOptions lookup = BlockTreeLookupOptions.TotalDifficultyNotNeeded;
        finder.FindHeader(TestItem.KeccakA, lookup).Returns(basis);
        finder.FindHeader(TestItem.KeccakB, lookup, 3).Returns(_ =>
        {
            cancellation.Cancel();
            return parent;
        });
        finder.FindHeader(TestItem.KeccakC, lookup, 2).Returns(ancestor);
        inner.GetBlockhash(ancestor, 1, Frontier.Instance).Returns(TestItem.KeccakD);
        CancellationToken traceToken = prefetch ? default : cancellation.Token;
        BlockNumberOverrideBlockhashProvider provider = new(inner, finder, () => traceToken);

        if (prefetch)
            Assert.Throws<OperationCanceledException>(() => _ = provider.Prefetch(call, cancellation.Token));
        else
            Assert.Throws<OperationCanceledException>(() => provider.GetBlockhash(call, 1, Frontier.Instance));
        finder.DidNotReceive().FindHeader(TestItem.KeccakC, lookup, 2);

        traceToken = default;
        Assert.That(provider.GetBlockhash(call, 1, Frontier.Instance), Is.EqualTo(TestItem.KeccakD));
        finder.Received(1).FindHeader(TestItem.KeccakC, lookup, 2);
    }

    /// <summary>Geth's <c>GetHashFn</c> anchored on the base block, as <c>debug_traceCall</c> sets it up with <paramref name="servesBaseToSuccessor"/> and <c>eth_call</c> without.</summary>
    private static Hash256? Expected(BlockTree tree, ulong callNumber, ulong number, bool servesBaseToSuccessor) =>
        number >= callNumber || callNumber - number > BlockhashProvider.MaxDepth ? null
        : number < BaseNumber || servesBaseToSuccessor && number == BaseNumber && callNumber == BaseNumber + 1 ? tree.FindHeader(number, BlockTreeLookupOptions.None)!.Hash
        : null;
}
