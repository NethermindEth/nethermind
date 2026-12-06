// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Spec;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Spec;

public class ChainHeadSpecProviderTests
{
    [Test]
    public void Repeat_call_with_same_head_resolves_spec_once_and_returns_it()
    {
        BlockHeader header = Build.A.BlockHeader.WithNumber(42).TestObject;
        (ISpecProvider specProvider, IBlockFinder blockFinder) = SetupForSingleHeader(header, Cancun.Instance);
        ChainHeadSpecProvider provider = new(specProvider, blockFinder);

        for (int i = 0; i < 100; i++)
        {
            Assert.That(provider.GetCurrentHeadSpec(), Is.SameAs(Cancun.Instance));
        }

        specProvider.Received(1).GetSpec(header);
    }

    [Test]
    public void New_head_invalidates_cache_and_re_resolves_spec()
    {
        BlockHeader first = Build.A.BlockHeader.WithNumber(42).TestObject;
        BlockHeader second = Build.A.BlockHeader.WithNumber(43).TestObject;

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(first).Returns(Cancun.Instance);
        specProvider.GetSpec(second).Returns(Prague.Instance);

        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.FindBestSuggestedHeader().Returns(first, second);

        ChainHeadSpecProvider provider = new(specProvider, blockFinder);

        Assert.That(provider.GetCurrentHeadSpec(), Is.SameAs(Cancun.Instance));
        Assert.That(provider.GetCurrentHeadSpec(), Is.SameAs(Prague.Instance));
    }

    [Test]
    public void New_timestamp_at_same_height_invalidates_cache_and_re_resolves_spec()
    {
        BlockHeader first = Build.A.BlockHeader.WithNumber(42).WithTimestamp(100).TestObject;
        BlockHeader second = Build.A.BlockHeader.WithNumber(42).WithTimestamp(200).TestObject;

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(first).Returns(Cancun.Instance);
        specProvider.GetSpec(second).Returns(Prague.Instance);

        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.FindBestSuggestedHeader().Returns(first, second);

        ChainHeadSpecProvider provider = new(specProvider, blockFinder);

        Assert.That(provider.GetCurrentHeadSpec(), Is.SameAs(Cancun.Instance));
        Assert.That(provider.GetCurrentHeadSpec(), Is.SameAs(Prague.Instance));
    }

    [Test]
    public void Null_header_falls_back_to_zero_fork_activation()
    {
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec((ForkActivation)0L).Returns(Cancun.Instance);

        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.FindBestSuggestedHeader().Returns((BlockHeader?)null);

        ChainHeadSpecProvider provider = new(specProvider, blockFinder);

        Assert.That(provider.GetCurrentHeadSpec(), Is.SameAs(Cancun.Instance));
    }

    [Test]
    public void Concurrent_callers_on_stable_head_observe_consistent_spec()
    {
        BlockHeader header = Build.A.BlockHeader.WithNumber(42).TestObject;
        // Plain stubs: NSubstitute records every call, which grows the heap without bound in a hot loop.
        ChainHeadSpecProvider provider = new(new CustomSpecProvider(((ForkActivation)0, Cancun.Instance)), new HeadStub(header));

        const int iterations = 5_000;
        RunOnDedicatedThreads(workers: 8, () =>
        {
            for (int i = 0; i < iterations; i++)
            {
                if (!ReferenceEquals(provider.GetCurrentHeadSpec(), Cancun.Instance)) return "unexpected spec";
            }

            return null;
        });
    }

    [Test]
    public void Concurrent_callers_during_head_rotation_never_observe_torn_pair()
    {
        // Each header maps to a distinct spec instance. The stub remembers, per thread, which header the
        // provider just read, so every call can check that the returned spec belongs to that header.
        // A torn (activation, spec) pair returns another header's spec and fails the check.
        BlockHeader[] headers =
        {
            Build.A.BlockHeader.WithNumber(10).TestObject,
            Build.A.BlockHeader.WithNumber(11).TestObject,
            Build.A.BlockHeader.WithNumber(12).TestObject,
        };
        IReleaseSpec[] specs = { Cancun.Instance, Prague.Instance, Osaka.Instance };

        CustomSpecProvider specProvider = new(
            ((ForkActivation)0, Frontier.Instance),
            ((ForkActivation)10, specs[0]),
            ((ForkActivation)11, specs[1]),
            ((ForkActivation)12, specs[2]));

        HeadStub blockFinder = new(headers[0]);
        ChainHeadSpecProvider provider = new(specProvider, blockFinder);

        // Dedicated threads and fixed iteration counts: the run length does not depend on thread-pool fairness.
        const int iterations = 50_000;
        using CancellationTokenSource stop = new();
        Thread rotator = new(() =>
        {
            for (int round = 1; !stop.IsCancellationRequested; round++)
            {
                blockFinder.SetHead(headers[round % headers.Length]);
            }
        })
        { IsBackground = true };
        rotator.Start();

        try
        {
            RunOnDedicatedThreads(workers: 4, () =>
            {
                for (int i = 0; i < iterations; i++)
                {
                    IReleaseSpec spec = provider.GetCurrentHeadSpec();
                    BlockHeader seen = HeadStub.LastReturned!;
                    if (!ReferenceEquals(spec, specs[Array.IndexOf(headers, seen)]))
                    {
                        return $"torn pair: header {seen.Number} returned {spec?.Name ?? "null"}";
                    }
                }

                return null;
            });
        }
        finally
        {
            stop.Cancel();
            rotator.Join();
        }
    }

    private static void RunOnDedicatedThreads(int workers, Func<string?> body)
    {
        string?[] failures = new string?[workers];
        Thread[] threads = new Thread[workers];
        for (int w = 0; w < workers; w++)
        {
            int index = w;
            // An exception escaping a dedicated thread would kill the testhost, so record it as a failure.
            threads[w] = new Thread(() =>
            {
                try
                {
                    failures[index] = body();
                }
                catch (Exception e)
                {
                    failures[index] = e.ToString();
                }
            })
            { IsBackground = true };
            threads[w].Start();
        }

        foreach (Thread thread in threads) thread.Join();
        Assert.That(failures, Is.All.Null);
    }

    [Test]
    public void Reads_genesis_state_unavailable_from_the_inner_provider(
        [Values(nameof(ChainHeadSpecProvider), nameof(FixedForkActivationChainHeadSpecProvider))] string wrapper,
        [Values] bool unavailable)
    {
        ChainSpec chainSpec = new() { GenesisStateUnavailable = unavailable };
        ISpecProvider provider = Wrap(wrapper, new ChainSpecBasedSpecProvider(chainSpec));

        bool before = provider.GenesisStateUnavailable;
        chainSpec.GenesisStateUnavailable = !unavailable;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.EqualTo(unavailable));
            Assert.That(provider.GenesisStateUnavailable, Is.EqualTo(!unavailable), "read on each call, not captured");
        }
    }

    [Test]
    public void Reads_seal_engine_from_the_inner_provider(
        [Values(nameof(ChainHeadSpecProvider), nameof(FixedForkActivationChainHeadSpecProvider))] string wrapper)
    {
        ChainSpec chainSpec = new() { SealEngineType = SealEngineType.AuRa };
        ISpecProvider provider = Wrap(wrapper, new ChainSpecBasedSpecProvider(chainSpec));

        Assert.That(provider.SealEngine, Is.EqualTo(SealEngineType.AuRa));
    }

    private static ISpecProvider Wrap(string wrapper, ISpecProvider inner) => wrapper switch
    {
        nameof(ChainHeadSpecProvider) => new ChainHeadSpecProvider(inner, Substitute.For<IBlockFinder>()),
        nameof(FixedForkActivationChainHeadSpecProvider) => new FixedForkActivationChainHeadSpecProvider(inner),
        _ => throw new ArgumentOutOfRangeException(nameof(wrapper), wrapper, null)
    };

    private static (ISpecProvider SpecProvider, IBlockFinder BlockFinder) SetupForSingleHeader(BlockHeader header, IReleaseSpec spec)
    {
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(header).Returns(spec);

        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.FindBestSuggestedHeader().Returns(header);

        return (specProvider, blockFinder);
    }

    private sealed class HeadStub(BlockHeader head) : IBlockFinder
    {
        [ThreadStatic] public static BlockHeader? LastReturned;
        private BlockHeader _head = head;

        public void SetHead(BlockHeader header) => Volatile.Write(ref _head, header);

        public BlockHeader FindBestSuggestedHeader() => LastReturned = Volatile.Read(ref _head);

        Hash256 IBlockFinder.HeadHash => throw new NotSupportedException();
        Hash256 IBlockFinder.GenesisHash => throw new NotSupportedException();
        Hash256? IBlockFinder.PendingHash => throw new NotSupportedException();
        Hash256? IBlockFinder.FinalizedHash => throw new NotSupportedException();
        Hash256? IBlockFinder.SafeHash => throw new NotSupportedException();
        Block? IBlockFinder.Head => throw new NotSupportedException();
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => throw new NotSupportedException();
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => throw new NotSupportedException();
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => throw new NotSupportedException();
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => throw new NotSupportedException();
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => throw new NotSupportedException();
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => throw new NotSupportedException();
        public Hash256? FindBlockHash(ulong blockNumber) => throw new NotSupportedException();
        public bool IsMainChain(BlockHeader blockHeader) => throw new NotSupportedException();
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => throw new NotSupportedException();
        public ulong GetLowestBlock() => throw new NotSupportedException();
    }
}
