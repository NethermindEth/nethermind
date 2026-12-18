// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Evm.Precompiles.Metrics;

namespace Nethermind.Blockchain.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class PrecompileCachedCodeInfoRepositoryTests
{
    private static readonly Address PrecompileAddress = Address.FromNumber(100);
    private static readonly Address OtherPrecompileAddress = Address.FromNumber(101);

    private const long UnconstrainedMaxBytes = 32 * 1024 * 1024;

    private const string MetricLabel = "TEST_METRIC_LABEL";

    // budget tests below feed 4-byte inputs, and TestPrecompile echoes them
    private const int EntryCost = 4 * 2 + PrecompileCaches.EntryOverheadBytes;

    private static IPrecompileProvider CreateProvider(params (Address Address, IPrecompile Precompile)[] precompiles)
    {
        FrozenDictionary<AddressAsKey, CodeInfo> map = precompiles
            .ToDictionary(p => (AddressAsKey)p.Address, p => new CodeInfo(p.Precompile))
            .ToFrozenDictionary();
        IPrecompileProvider provider = Substitute.For<IPrecompileProvider>();
        provider.GetPrecompiles().Returns(map);
        return provider;
    }

    private static PrecompileCaches CreateCaches(IPrecompileProvider provider, int survivingMaxEntries = 1024, long maxBytes = UnconstrainedMaxBytes) =>
        new(provider, new PreBlockCachesConfig { SurvivingPrecompileCacheMaxEntries = survivingMaxEntries }, maxBytes);

    private static IReleaseSpec CreateSpecWithPrecompiles(params Address[] precompileAddresses)
    {
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.Precompiles.Returns(precompileAddresses.Select(a => (AddressAsKey)a).ToFrozenSet());
        return spec;
    }

    private static PrecompileCachedCodeInfoRepository BuildRepository(PrecompileCaches? caches, IPrecompileProvider provider) =>
        BuildRepository(caches, provider, Substitute.For<IWorldState>());

    private static PrecompileCachedCodeInfoRepository BuildRepository(PrecompileCaches? caches, IPrecompileProvider provider, IWorldState worldState) =>
        new(worldState, provider, Substitute.For<ICodeInfoRepository>(), caches);

    private static IPrecompile Resolve(PrecompileCachedCodeInfoRepository repository, Address address, params Address[] otherPrecompiles) =>
        repository.GetCachedCodeInfo(address, false, CreateSpecWithPrecompiles([address, .. otherPrecompiles]), out _).Precompile!;

    private static (IPrecompile Resolved, PrecompileCaches Caches) ResolveWithCache(
        IPrecompile precompile,
        Address? address = null,
        int survivingMaxEntries = 1024,
        long maxBytes = UnconstrainedMaxBytes)
    {
        address ??= PrecompileAddress;
        IPrecompileProvider provider = CreateProvider((address, precompile));
        PrecompileCaches caches = CreateCaches(provider, survivingMaxEntries, maxBytes);
        return (Resolve(BuildRepository(caches, provider), address), caches);
    }

    private static PrecompileCaches.Partition GetPartition(PrecompileCaches caches, Address? address = null)
    {
        caches.TryGetPartition(address ?? PrecompileAddress, out PrecompileCaches.Partition? partition);
        return partition!;
    }

    /// <summary>Precompile numbers this decorator has to resolve, on and off its index array.</summary>
    /// <remarks>The array stops at 0x100, so 0x101 and Taiko's 0x10001 come back from the map instead, and
    /// at 0x8000_0000 the number no longer fits an <see cref="int"/> and the index reads negative. The
    /// decorator answers before the base repository sees the call, so a number it drops is not resolved
    /// by anything behind it.</remarks>
    private static readonly long[] PrecompileNumbers = [1, 9, 0x100, 0x101, 0x10001, 0x8000_0000];

    [TestCaseSource(nameof(PrecompileNumbers))]
    public void GetCachedCodeInfo_AtAnyPrecompileNumber_ResolvesFromTheCache(long number)
    {
        Address address = Address.FromNumber((UInt256)(ulong)number);
        TestPrecompile precompile = new(supportsCaching: false);
        IPrecompileProvider provider = CreateProvider((address, precompile));
        IWorldState worldState = Substitute.For<IWorldState>();

        Assert.That(Resolve(BuildRepository(null, provider, worldState), address), Is.SameAs(precompile));
        // Off the index array as on it, the lookup records the account as the base repository does.
        worldState.Received(1).AddAccountRead(address);
        worldState.Received(1).RecordAccountAccess(address);
    }

    [Test]
    public void IsCodeOverridable_WhenBaseIsOverridable_PropagatesIt()
    {
        IPrecompileProvider provider = Substitute.For<IPrecompileProvider>();
        provider.GetPrecompiles().Returns(FrozenDictionary<AddressAsKey, CodeInfo>.Empty);
        ICodeInfoRepository baseRepository = Substitute.For<ICodeInfoRepository>();
        baseRepository.IsCodeOverridable.Returns(true);

        PrecompileCachedCodeInfoRepository repository = new(Substitute.For<IWorldState>(), provider, baseRepository, null);

        Assert.That(repository.IsCodeOverridable, Is.True, "the wrapper must not hide the base repository's capability");
    }

    [TestCase(true, true, true, TestName = "GetCachedCodeInfo_CachingPrecompileWithCaches_IsWrapped")]
    [TestCase(false, true, false, TestName = "GetCachedCodeInfo_NonCachingPrecompileWithCaches_IsNotWrapped")]
    [TestCase(true, false, false, TestName = "GetCachedCodeInfo_CachingPrecompileWithoutCaches_IsNotWrapped")]
    public void GetCachedCodeInfo_AtGivenCachingSupport_WrapsOnlyCacheablePrecompiles(bool supportsCaching, bool withCaches, bool expectWrapped)
    {
        TestPrecompile precompile = new(supportsCaching);
        IPrecompileProvider provider = CreateProvider((PrecompileAddress, precompile));

        IPrecompile resolved = Resolve(BuildRepository(withCaches ? CreateCaches(provider) : null, provider), PrecompileAddress);

        if (expectWrapped)
        {
            Assert.That(resolved, Is.Not.SameAs(precompile), "a cacheable precompile must be wrapped when caches are supplied");
            Assert.That(resolved.GetType().Name, Does.Contain("CachedPrecompile"));
        }
        else
        {
            Assert.That(resolved, Is.SameAs(precompile), "the original precompile must be served unwrapped");
        }
    }

    [Test]
    public void GetCachedCodeInfo_WithCachingDisabled_DoesNotWrap()
    {
        TestPrecompile precompile = new(supportsCaching: true);
        IPrecompileProvider provider = CreateProvider((PrecompileAddress, precompile));
        PrecompileCaches caches = CreateCaches(provider, maxBytes: -1);

        IPrecompile resolved = Resolve(BuildRepository(caches, provider), PrecompileAddress);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caches.TryGetPartition(PrecompileAddress, out _), Is.False, "a disabled budget must create no partitions");
            Assert.That(resolved, Is.SameAs(precompile), "a disabled budget must leave the precompile unwrapped");
        }
    }

    /// <summary>The EIP-8141 protocol verifiers are never dispatched through the cache, so they take no share of it.</summary>
    [Test]
    public void Caches_EthereumProtocolVerifiers_TakeNoPartition()
    {
        FrozenDictionary<AddressAsKey, CodeInfo> all = new EthereumPrecompileProvider().GetPrecompiles();
        FrozenDictionary<AddressAsKey, CodeInfo> withoutVerifiers = all
            .Where(static precompile => !Eip8141Constants.IsProtocolVerifier(precompile.Key))
            .ToFrozenDictionary();
        IPrecompileProvider withoutProvider = Substitute.For<IPrecompileProvider>();
        withoutProvider.GetPrecompiles().Returns(withoutVerifiers);

        PrecompileCaches with = CreateCaches(new EthereumPrecompileProvider());
        PrecompileCaches without = CreateCaches(withoutProvider);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(all.Count - withoutVerifiers.Count, Is.EqualTo(2), "the provider registers both verifiers");
            foreach (AddressAsKey precompile in all.Keys)
            {
                if (Eip8141Constants.IsProtocolVerifier(precompile))
                    Assert.That(with.TryGetPartition(precompile, out _), Is.False, precompile.Value.ToString());
            }
            foreach (AddressAsKey precompile in withoutVerifiers.Keys)
            {
                Assert.That(with.TryGetPartition(precompile, out PrecompileCaches.Partition? partition), Is.EqualTo(without.TryGetPartition(precompile, out PrecompileCaches.Partition? expected)));
                Assert.That(partition?.MaxBytes, Is.EqualTo(expected?.MaxBytes), precompile.Value.ToString());
            }
        }
    }

    [Test]
    public void GetCachedCodeInfo_WithMixedRealPrecompiles_WrapsOnlyCachingOnes()
    {
        IPrecompileProvider provider = CreateProvider(
            (Sha256Precompile.Address, Sha256Precompile.Instance),
            (IdentityPrecompile.Address, IdentityPrecompile.Instance));
        PrecompileCachedCodeInfoRepository repository = BuildRepository(CreateCaches(provider), provider);
        IReleaseSpec spec = CreateSpecWithPrecompiles(Sha256Precompile.Address, IdentityPrecompile.Address);

        IPrecompile sha256 = repository.GetCachedCodeInfo(Sha256Precompile.Address, false, spec, out _).Precompile!;
        IPrecompile identity = repository.GetCachedCodeInfo(IdentityPrecompile.Address, false, spec, out _).Precompile!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sha256, Is.Not.SameAs(Sha256Precompile.Instance), "sha256 supports caching and must be wrapped");
            Assert.That(identity, Is.SameAs(IdentityPrecompile.Instance), "identity does not support caching and must stay unwrapped");
        }
    }

    [Test]
    public void GetPrecompile_ForPrecompileAddress_SharesCachedInstanceWithoutRecordingAccountRead()
    {
        IWorldState worldState = Substitute.For<IWorldState>();
        IPrecompileProvider provider = CreateProvider((PrecompileAddress, new TestPrecompile(supportsCaching: true)));
        PrecompileCachedCodeInfoRepository repository = BuildRepository(CreateCaches(provider), provider, worldState);
        IReleaseSpec spec = CreateSpecWithPrecompiles(PrecompileAddress);

        IPrecompile? resolved = repository.GetPrecompile(PrecompileAddress, spec);

        worldState.DidNotReceive().AddAccountRead(Arg.Any<Address>());
        worldState.DidNotReceive().RecordAccountAccess(Arg.Any<Address>());
        Assert.That(resolved, Is.SameAs(repository.GetCachedCodeInfo(PrecompileAddress, false, spec, out _).Precompile),
            "frame-tx signature validation must share the block-cache-decorated instance with EVM calls");

        // A code lookup records the account as the base repository does: in the block access list and in the witness.
        worldState.Received(1).AddAccountRead(PrecompileAddress);
        worldState.Received(1).RecordAccountAccess(PrecompileAddress);
        worldState.DidNotReceive().RecordBytecodeAccess(Arg.Any<Address>());
    }

    [Test]
    public void GetCachedCodeInfo_ForNonPrecompileAddress_LeavesRecordingToTheBaseRepository()
    {
        IWorldState worldState = Substitute.For<IWorldState>();
        IPrecompileProvider provider = CreateProvider((PrecompileAddress, new TestPrecompile(supportsCaching: true)));
        ICodeInfoRepository baseRepository = Substitute.For<ICodeInfoRepository>();
        PrecompileCachedCodeInfoRepository repository = new(worldState, provider, baseRepository, CreateCaches(provider));
        IReleaseSpec spec = CreateSpecWithPrecompiles(PrecompileAddress);
        Address account = Address.FromNumber(0x1000);

        repository.GetCachedCodeInfo(account, false, spec, out _);

        baseRepository.Received(1).GetCachedCodeInfo(account, false, spec, out _);
        Assert.That(worldState.ReceivedCalls(), Is.Empty, "the base repository records what it reads");
    }

    [TestCase(true, 1, 1, TestName = "Run_ForRepeatedInputWhenCaching_ComputesOnce")]
    [TestCase(false, 2, 0, TestName = "Run_ForRepeatedInputWhenNotCaching_ComputesEveryTime")]
    public void Run_AtGivenCachingSupport_ComputesOncePerUniqueInput(bool supportsCaching, int expectedRuns, int expectedEntries)
    {
        int runCount = 0;
        byte[] fixedOutput = [10, 20, 30];
        TestPrecompile precompile = new(supportsCaching, onRun: () => runCount++, fixedOutput: fixedOutput);
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(precompile);

        byte[] input = [1, 2, 3];
        Result<byte[]> first = resolved.Run(input, Prague.Instance);
        Result<byte[]> second = resolved.Run(input, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(expectedRuns), "a cacheable repeated input must compute exactly once");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(expectedEntries), "only cacheable results may enter the per-block tier");
            Assert.That(first.Data, Is.EqualTo(fixedOutput), "the computed result must be served");
            Assert.That(second.Data, Is.EqualTo(fixedOutput), "a hit must be indistinguishable from a computation");
        }
    }

    [Test]
    public void Run_ForDifferentInputs_CreatesSeparateEntries()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new TestPrecompile(supportsCaching: true, onRun: () => runCount++));

        resolved.Run(new byte[] { 1, 2, 3 }, Prague.Instance);
        resolved.Run(new byte[] { 4, 5, 6 }, Prague.Instance);
        resolved.Run(new byte[] { 1, 2, 3 }, Prague.Instance);
        resolved.Run(new byte[] { 4, 5, 6 }, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(2), "each unique input must compute exactly once");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(2), "each unique input must have its own entry");
        }
    }

    [Test]
    public void Run_WithRealSha256_ServesTheComputedDigestFromTheCache()
    {
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(Sha256Precompile.Instance, Sha256Precompile.Address);

        byte[] input = [1, 2, 3, 4, 5];
        Result<byte[]> first = resolved.Run(input, Prague.Instance);
        Result<byte[]> second = resolved.Run(input, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)first, Is.True, "precondition: the real digest computation succeeds");
            Assert.That(second.Data, Is.EqualTo(first.Data), "the cached digest must match the computed one");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(1), "the digest must be cached");
        }
    }

    [Test]
    public void Run_WithNormalizedOversizedInputs_DeduplicatesToOneEntry()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new TruncatingTestPrecompile(effectiveLength: 4, onRun: () => runCount++));

        Result<byte[]> first = resolved.Run(new byte[] { 1, 2, 3, 4, 0xAA, 0xBB }, Prague.Instance);
        Result<byte[]> second = resolved.Run(new byte[] { 1, 2, 3, 4, 0xCC, 0xDD, 0xEE }, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(1), "inputs equal after normalization must map to the same cache key");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(1));
            Assert.That(second.Data, Is.EqualTo(first.Data));
        }
    }

    [Test]
    public void Run_ForInvalidLengthResults_DoesNotCache()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new FixedLengthTestPrecompile(validLength: 4, onRun: () => runCount++));

        Result<byte[]> first = resolved.Run(new byte[] { 1, 2, 3 }, Prague.Instance);
        Result<byte[]> repeat = resolved.Run(new byte[] { 1, 2, 3 }, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)first, Is.False, "precondition: an invalid-length input must fail");
            Assert.That((bool)repeat, Is.False);
            Assert.That(runCount, Is.EqualTo(2), "invalid-length results must re-run instead of being cached");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(0), "the block tier must remain empty for invalid-length results");
        }
    }

    [Test]
    public async Task Producer_factory_shares_precompile_results_only_with_mempool_warming(
        [Values(PreWarmMode.Block, PreWarmMode.BlockAndMempool)] PreWarmMode mode)
    {
        ICodeInfoRepository? producerRepository = null;
        await using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .Intercept<IBlocksConfig>(config => config.PreWarming = mode)
            .AddDecorator<IBlockProducerEnv>((ctx, env) =>
            {
                producerRepository = ctx.Resolve<ICodeInfoRepository>();
                return env;
            })
            .Build();

        await using ScopedBlockProducerEnv env = container.Resolve<IBlockProducerEnvFactory>().CreateTransient();
        Assert.That(producerRepository, mode == PreWarmMode.BlockAndMempool
            ? Is.TypeOf<PrecompileCachedCodeInfoRepository>() : Is.TypeOf<CacheCodeInfoRepository>());
    }

    [Test]
    public void Producer_uses_the_precompile_map_captured_by_the_repository()
    {
        IPrecompileProvider provider = CreateProvider((PrecompileAddress, new TestPrecompile(true)));
        FrozenDictionary<AddressAsKey, CodeInfo> original = provider.GetPrecompiles();
        CacheCodeInfoRepository repository = new(Substitute.For<IWorldState>(), provider, Substitute.For<ICodeCache>());
        FrozenDictionary<AddressAsKey, CodeInfo> moved = CreateProvider((Address.FromNumber(42), new TestPrecompile(true))).GetPrecompiles();
        provider.GetPrecompiles().Returns(moved);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.PrecompileProvider, Is.SameAs(provider));
            Assert.That(repository.Precompiles, Is.SameAs(original));
        }
    }

    [Test]
    public void Producer_reads_only_surviving_entries_for_its_spec()
    {
        int executions = 0;
        IPrecompileProvider provider = CreateProvider((PrecompileAddress, new TestPrecompile(true, onRun: () => executions++)));
        PrecompileCaches caches = CreateCaches(provider);
        IPrecompile producer = Resolve(new PrecompileCachedCodeInfoRepository(Substitute.For<IWorldState>(),
            provider.GetPrecompiles(), Substitute.For<ICodeInfoRepository>(), caches, survivingOnly: true), PrecompileAddress);
        IPrecompile canonical = Resolve(BuildRepository(caches, provider), PrecompileAddress);

        byte[] input = [1, 2, 3];
        producer.Run(input, Prague.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(caches.BlockCacheCount, Is.Zero);
            Assert.That(caches.SurvivingCacheCount, Is.Zero);
        }

        canonical.Run(input, Prague.Instance);
        caches.ClearBlockCache();
        producer.Run(input, Prague.Instance);
        Assert.That(executions, Is.EqualTo(2));
        producer.Run(input, Osaka.Instance);
        Assert.That(executions, Is.EqualTo(3));
    }

    [Test]
    public void Run_ForDifferentSpecs_CreatesSeparateCacheEntries()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new TestPrecompile(supportsCaching: true, onRun: () => runCount++));

        byte[] input = [1, 2, 3];
        resolved.Run(input, Prague.Instance);
        resolved.Run(input, Osaka.Instance);
        resolved.Run(input, Prague.Instance);
        resolved.Run(input, Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(2), "an entry cached under one spec must not be served under another");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(2), "each spec must have its own entry for the same input");
        }
    }

    [Test]
    public void Run_AfterPerBlockClear_ServesFromSurvivingTierWithoutRepopulating()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new TestPrecompile(supportsCaching: true, onRun: () => runCount++));

        byte[] input = [1, 2, 3];
        resolved.Run(input, Prague.Instance);
        caches.ClearBlockCache();
        Assert.That(caches.BlockCacheCount, Is.EqualTo(0), "precondition: the per-block tier is cleared");

        resolved.Run(input, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(1), "the surviving tier must serve the result across the per-block clear");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(0), "a surviving-tier hit serves directly and does not repopulate the per-block tier");
        }
    }

    [Test]
    public void Run_AtSurvivingTierCapacity_EvictsInsteadOfGrowing()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(
            new TestPrecompile(supportsCaching: true, onRun: () => runCount++), survivingMaxEntries: 1);

        byte[] firstInput = [1, 2, 3];
        byte[] secondInput = [4, 5, 6];
        resolved.Run(firstInput, Prague.Instance);
        caches.ClearBlockCache();
        resolved.Run(secondInput, Prague.Instance);
        caches.ClearBlockCache();
        Result<byte[]> firstResult = resolved.Run(firstInput, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(3), "a colliding key must not serve another input's result");
            Assert.That(firstResult.Data, Is.EqualTo(firstInput));
            Assert.That(caches.SurvivingCacheCount, Is.EqualTo(1), "the surviving tier must evict at capacity instead of growing");
        }
    }

    [Test]
    public void Run_WithArbitrarySurvivingCapacity_StaysBounded([Values(0, 1, 3, 5)] int survivingMaxEntries)
    {
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(
            new TestPrecompile(supportsCaching: true), survivingMaxEntries: survivingMaxEntries);

        for (int i = 0; i < 32; i++)
            resolved.Run(new byte[] { (byte)i }, Prague.Instance);

        Assert.That(caches.SurvivingCacheCount, Is.LessThanOrEqualTo(survivingMaxEntries));
    }

    [Test]
    public void Run_WithZeroSurvivingCapacity_RecomputesAfterTheBlockClears()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(
            new TestPrecompile(supportsCaching: true, onRun: () => runCount++), survivingMaxEntries: 0);

        byte[] input = [1, 2, 3];
        resolved.Run(input, Prague.Instance);
        caches.ClearBlockCache();
        resolved.Run(input, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(2));
            Assert.That(caches.SurvivingCacheCount, Is.Zero);
        }
    }

    [Test]
    public void SurvivingCache_WhenCollidingKeysArePublishedConcurrently_NeverServesAWrongResult()
    {
        PrecompileCaches caches = CreateCaches(
            CreateProvider((PrecompileAddress, new TestPrecompile(supportsCaching: true))), survivingMaxEntries: 1);
        PrecompileCaches.Partition partition = GetPartition(caches);
        byte[] firstInput = [1, 2, 3];
        byte[] secondInput = [4, 5, 6];
        PrecompileCaches.Key firstKey = new(PrecompileAddress, firstInput, Prague.Instance);
        PrecompileCaches.Key secondKey = new(PrecompileAddress, secondInput, Prague.Instance);

        int successfulResults = 0;
        int wrongResults = 0;
        Parallel.For(0, 10_000, i =>
        {
            PrecompileCaches.Key key = (i & 1) == 0 ? firstKey : secondKey;
            byte[] expected = (i & 1) == 0 ? firstInput : secondInput;
            partition.TryAdd(key, expected);
            if (partition.TryGetSurviving(key, out Result<byte[]> result))
            {
                Interlocked.Increment(ref successfulResults);
                if (result.Data is null || !result.Data.AsSpan().SequenceEqual(expected))
                    Interlocked.Increment(ref wrongResults);
            }
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(successfulResults, Is.GreaterThan(0));
            Assert.That(wrongResults, Is.Zero);
            Assert.That(caches.SurvivingCacheCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Run_AfterSourceInputMutation_PreservesTheSurvivingKeyCopy()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(
            new TestPrecompile(supportsCaching: true, onRun: () => runCount++));

        byte[] input = [1, 2, 3];
        resolved.Run(input, Prague.Instance);
        caches.ClearBlockCache();
        input[0] = 9;
        Result<byte[]> result = resolved.Run(new byte[] { 1, 2, 3 }, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(1), "the surviving tier must own its key data");
            Assert.That(result.Data, Is.EqualTo(new byte[] { 1, 2, 3 }));
        }
    }

    [Test]
    public void Run_WhenSurvivingKeysHaveDifferentSpecs_DoesNotShareResults()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(
            new TestPrecompile(supportsCaching: true, onRun: () => runCount++), survivingMaxEntries: 1);

        byte[] input = [1, 2, 3];
        resolved.Run(input, Prague.Instance);
        caches.ClearBlockCache();
        resolved.Run(input, Osaka.Instance);
        caches.ClearBlockCache();
        resolved.Run(input, Prague.Instance);

        Assert.That(runCount, Is.EqualTo(3), "a surviving result must not cross a release-spec boundary");
    }

    [Test]
    public void Run_WhenSurvivingKeysHaveDifferentAddresses_DoesNotShareResults()
    {
        int firstRunCount = 0;
        int secondRunCount = 0;
        TestPrecompile firstPrecompile = new(supportsCaching: true, onRun: () => firstRunCount++);
        TestPrecompile secondPrecompile = new(supportsCaching: true, onRun: () => secondRunCount++);
        IPrecompileProvider provider = CreateProvider(
            (PrecompileAddress, firstPrecompile),
            (OtherPrecompileAddress, secondPrecompile));
        PrecompileCaches caches = CreateCaches(provider, survivingMaxEntries: 1);
        PrecompileCachedCodeInfoRepository repository = BuildRepository(caches, provider);
        IPrecompile first = Resolve(repository, PrecompileAddress, OtherPrecompileAddress);
        IPrecompile second = Resolve(repository, OtherPrecompileAddress, PrecompileAddress);

        byte[] input = [1, 2, 3];
        first.Run(input, Prague.Instance);
        caches.ClearBlockCache();
        second.Run(input, Prague.Instance);
        caches.ClearBlockCache();
        first.Run(input, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstRunCount, Is.EqualTo(2), "a surviving result must not cross a precompile boundary");
            Assert.That(secondRunCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Run_WithOversizedEntry_DoesNotSurviveTheBlock()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new TestPrecompile(supportsCaching: true, onRun: () => runCount++));

        byte[] oversizedInput = new byte[4096];
        resolved.Run(oversizedInput, Prague.Instance);
        resolved.Run(oversizedInput, Prague.Instance);
        Assert.That(runCount, Is.EqualTo(1), "precondition: within the block the oversized entry is served by the per-block tier");

        caches.ClearBlockCache();
        resolved.Run(oversizedInput, Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(2), "oversized entries must recompute after the per-block clear");
            Assert.That(caches.SurvivingCacheCount, Is.EqualTo(0), "entries above the byte cap must not enter the surviving tier");
        }
    }

    // TestPrecompile echoes its input, so an N-byte input costs 2N bytes
    [TestCase(PrecompileCaches.MaxSurvivingEntryBytes / 2, 1, TestName = "Run_ForAnEntryAtTheSurvivingCap_Survives")]
    [TestCase(PrecompileCaches.MaxSurvivingEntryBytes / 2 + 1, 0, TestName = "Run_ForAnEntryJustOverTheSurvivingCap_DoesNotSurvive")]
    public void Run_AtTheSurvivingEntryCap_AdmitsUpToTheCapInclusive(int inputLength, int expectedSurviving)
    {
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new TestPrecompile(supportsCaching: true));

        resolved.Run(new byte[inputLength], Prague.Instance);

        Assert.That(caches.SurvivingCacheCount, Is.EqualTo(expectedSurviving),
            "the cap counts key plus output bytes and is inclusive");
    }

    [Test]
    public void Run_AtPartitionByteBudget_StopsAdmitting()
    {
        const int admittedEntries = 5;

        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(
            new TestPrecompile(supportsCaching: true, onRun: () => runCount++),
            maxBytes: EntryCost * admittedEntries);

        for (int i = 0; i <= admittedEntries; i++)
            resolved.Run(new byte[] { (byte)i, 1, 2, 3 }, Prague.Instance);

        PrecompileCaches.Partition partition = GetPartition(caches);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(admittedEntries + 1), "precondition: every input is distinct and computes");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(admittedEntries), "the per-block tier must stop admitting at its byte budget");
            Assert.That(partition.UsedBytes, Is.EqualTo(EntryCost * admittedEntries), "a refused entry must not leave its reservation behind");
        }
    }

    [Test]
    public void Run_AtPartitionByteBudget_StillAddsToSurvivingTier()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(
            new TestPrecompile(supportsCaching: true, onRun: () => runCount++),
            maxBytes: EntryCost);

        byte[] refused = [2, 1, 2, 3];
        resolved.Run(new byte[] { 1, 1, 2, 3 }, Prague.Instance);
        resolved.Run(refused, Prague.Instance);

        caches.ClearBlockCache();
        resolved.Run(refused, Prague.Instance);

        Assert.That(runCount, Is.EqualTo(2), "an entry the full partition refused must still be served from the surviving tier");
    }

    [Test]
    public void Run_WhenPartitionIsFullAndEntryIsOversized_CachesInNeitherTier()
    {
        int runCount = 0;
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(
            new TestPrecompile(supportsCaching: true, onRun: () => runCount++),
            maxBytes: EntryCost);

        resolved.Run(new byte[] { 1, 1, 2, 3 }, Prague.Instance);
        byte[] oversized = new byte[PrecompileCaches.MaxSurvivingEntryBytes];
        resolved.Run(oversized, Prague.Instance);
        resolved.Run(oversized, Prague.Instance);

        PrecompileCaches.Partition partition = GetPartition(caches);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runCount, Is.EqualTo(3), "an entry both tiers refuse must recompute on every call");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(1), "the full partition must not admit the oversized entry");
            Assert.That(caches.SurvivingCacheCount, Is.EqualTo(1), "the oversized entry must not enter the surviving tier either");
            Assert.That(partition.UsedBytes, Is.EqualTo(EntryCost), "an entry both tiers refuse must not keep its reservation");
        }
    }

    [Test]
    public void TryAdd_ForAKeyAlreadyPresent_RollsBackTheReservation()
    {
        PrecompileCaches caches = CreateCaches(CreateProvider((PrecompileAddress, new TestPrecompile(supportsCaching: true))));
        PrecompileCaches.Partition partition = GetPartition(caches);
        byte[] data = [1, 2, 3, 4];
        PrecompileCaches.Key key = new(PrecompileAddress, data, Prague.Instance);

        bool first = partition.TryAdd(key, data);
        bool duplicate = partition.TryAdd(key, data);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.True, "precondition: the first add is admitted");
            Assert.That(duplicate, Is.False, "a key a concurrent add already stored must not be admitted twice");
            Assert.That(partition.UsedBytes, Is.EqualTo(EntryCost), "the refused duplicate must not keep its reservation");
            Assert.That(caches.BlockCacheCount, Is.EqualTo(1));
            Assert.That(caches.SurvivingCacheCount, Is.EqualTo(1), "a duplicate must overwrite, not duplicate, the surviving entry");
        }
    }

    [Test]
    public void Run_WhenOnePartitionIsFull_LeavesAnotherPrecompileItsOwnBudget()
    {
        const int entriesPerPartition = 2;

        IPrecompileProvider provider = CreateProvider(
            (PrecompileAddress, new TestPrecompile(supportsCaching: true)),
            (OtherPrecompileAddress, new TestPrecompile(supportsCaching: true)));

        PrecompileCaches caches = CreateCaches(provider, maxBytes: EntryCost * entriesPerPartition * 2);
        PrecompileCachedCodeInfoRepository repository = BuildRepository(caches, provider);
        IPrecompile precompile1 = Resolve(repository, PrecompileAddress, OtherPrecompileAddress);
        IPrecompile precompile2 = Resolve(repository, OtherPrecompileAddress, PrecompileAddress);

        for (int i = 0; i < entriesPerPartition + 2; i++)
            precompile1.Run(new byte[] { (byte)i, 1, 2, 3 }, Prague.Instance);

        precompile2.Run(new byte[] { 9, 1, 2, 3 }, Prague.Instance);
        PrecompileCaches.Partition partition2 = GetPartition(caches, OtherPrecompileAddress);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caches.BlockCacheCount, Is.EqualTo(entriesPerPartition + 1), "a full partition must not consume another precompile's share");
            Assert.That(partition2.UsedBytes, Is.EqualTo(EntryCost), "the second precompile must still cache after the first one is full");
        }
    }

    [Test]
    public void Run_FromManyThreads_KeepsThePartitionAccountingExact()
    {
        const int admittedEntries = 64;

        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(
            new TestPrecompile(supportsCaching: true),
            maxBytes: EntryCost * admittedEntries);

        PrecompileCaches.Partition partition = GetPartition(caches);

        Parallel.For(0, admittedEntries * 8, i =>
            resolved.Run(new byte[] { (byte)i, (byte)(i >> 8), 2, 3 }, Prague.Instance)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caches.BlockCacheCount, Is.GreaterThan(0), "precondition: concurrent admission still caches");
            Assert.That(partition.UsedBytes, Is.LessThanOrEqualTo(partition.MaxBytes), "admission must never exceed the budget");
            Assert.That(partition.UsedBytes, Is.EqualTo(caches.BlockCacheCount * (long)EntryCost), "every reserved byte must belong to an admitted entry");
        }

        caches.ClearBlockCache();
        Assert.That(partition.UsedBytes, Is.Zero, "a rollback must not drift the counter across the block clear");
    }

    [Test]
    public void Run_AfterBlockClear_ReclaimsThePartitionBudget()
    {
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new TestPrecompile(supportsCaching: true), maxBytes: EntryCost);

        resolved.Run(new byte[] { 1, 1, 2, 3 }, Prague.Instance);
        resolved.Run(new byte[] { 2, 1, 2, 3 }, Prague.Instance);

        caches.ClearBlockCache();
        Assert.That(caches.BlockCacheCount, Is.Zero, "the clear must return the budget");

        resolved.Run(new byte[] { 3, 1, 2, 3 }, Prague.Instance);

        Assert.That(caches.BlockCacheCount, Is.EqualTo(1), "the reclaimed budget must admit a new entry");
    }

    [Test]
    public void Key_FromEqualDataInDifferentBuffers_IsEqualAndHashEqualIncludingCopies()
    {
        Address address = new("0x0000000000000000000000000000000000000002");
        byte[] buffer = [9, 1, 2, 3, 9];
        PrecompileCaches.Key key = new(address, new byte[] { 1, 2, 3 }, Prague.Instance);
        PrecompileCaches.Key sliced = new(address, buffer.AsMemory(1, 3), Prague.Instance);
        PrecompileCaches.Key copied = sliced.WithCopiedData();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sliced, Is.EqualTo(key), "keys over equal bytes must be equal whatever buffer holds them");
            Assert.That(sliced.GetHashCode(), Is.EqualTo(key.GetHashCode()), "keys over equal bytes must hash equal");
            Assert.That(copied, Is.EqualTo(key), "a copy must stay equal to the key it was built from");
            Assert.That(copied.GetHashCode(), Is.EqualTo(key.GetHashCode()), "a copy must carry the hash of the key it was built from");
        }

        buffer[2] = 7;
        Assert.That(copied, Is.EqualTo(key), "a copy must own its data, not follow later writes to the source buffer");
    }

    private const int MaxUnpaidKeyLength = 1024;

    private static IEnumerable<TestCaseData> CachedFlatFeePrecompiles()
    {
        byte[] oversized = new byte[1024 * 1024];
        oversized.AsSpan().Fill(1);

        foreach (KeyValuePair<AddressAsKey, CodeInfo> entry in new EthereumPrecompileProvider().GetPrecompiles())
        {
            IPrecompile precompile = entry.Value.Precompile!;
            if (precompile.SupportsCaching && precompile.DataGasCost(oversized, Osaka.Instance) == 0)
                yield return new TestCaseData(precompile, oversized).SetArgDisplayNames(precompile.Name);
        }
    }

    /// <remarks>
    /// The cache hashes the normalized input before the precompile runs, so a precompile charging nothing per
    /// input byte must not let the key grow with the input, or the caller gets that hashing unpaid.
    /// </remarks>
    [TestCaseSource(nameof(CachedFlatFeePrecompiles))]
    public void NormalizeInput_OfFlatFeePrecompile_BoundsTheKeyAndKeepsTheResult(IPrecompile precompile, byte[] oversized)
    {
        ReadOnlyMemory<byte> normalized = precompile.NormalizeInput(oversized);
        Result<byte[]> expected = precompile.Run(oversized, Osaka.Instance);
        Result<byte[]> actual = precompile.Run(normalized, Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(normalized.Length, Is.LessThanOrEqualTo(MaxUnpaidKeyLength));
            Assert.That(actual.Error, Is.EqualTo(expected.Error));
            Assert.That(actual.Data, Is.EqualTo(expected.Data));
        }
    }

    [Test]
    public void Run_ThroughEveryCacheOutcome_ReportsMetrics()
    {
        bool detailedMetrics = DetailedMetricsEnabled;
        DetailedMetricsEnabled = true; // probes are a detailed metric
        try
        {
            const int inputLength = 3;
            const int entryCost = inputLength * 2 + PrecompileCaches.EntryOverheadBytes;

            (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new TestPrecompile(supportsCaching: true, name: MetricLabel), maxBytes: entryCost);

            resolved.Run(new byte[] { 1, 2, 3 }, Prague.Instance); // miss, admitted to both tiers
            resolved.Run(new byte[] { 1, 2, 3 }, Prague.Instance); // per-block hit
            resolved.Run(new byte[] { 4, 5, 6 }, Prague.Instance); // miss, budget full, so only the surviving tier takes it

            caches.ClearBlockCache();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ProbeMetric("miss"), Is.EqualTo(2));
                Assert.That(ProbeMetric("block_hit"), Is.EqualTo(1));
                Assert.That(RejectedFullMetric(), Is.EqualTo(1), "the exhausted byte budget must be visible");
                Assert.That(UsedBytesMetric(), Is.EqualTo(entryCost), "the gauge must report the block's high point");
                Assert.That(EntriesMetric(), Is.EqualTo(1), "the refused entry must not be counted");
            }

            resolved.Run(new byte[] { 1, 2, 3 }, Prague.Instance); // surviving tier outlives the block
            caches.ClearBlockCache();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ProbeMetric("surviving_hit"), Is.EqualTo(1));
                Assert.That(UsedBytesMetric(), Is.Zero, "a block that only hit the surviving tier holds no budget");
                Assert.That(EntriesMetric(), Is.Zero, "a block that only hit the surviving tier holds no entries");
            }
        }
        finally
        {
            DetailedMetricsEnabled = detailedMetrics;
        }
    }

    [Test]
    public void PrepareFor_AfterBlockEnd_KeepsTheLastBlockMetrics()
    {
        const string label = "TEST_RESET_METRIC_LABEL";
        (IPrecompile resolved, PrecompileCaches caches) = ResolveWithCache(new TestPrecompile(supportsCaching: true, name: label));
        PreBlockCaches preBlockCaches = new(new PreBlockCachesConfig(), caches);

        resolved.Run(new byte[] { 1, 2, 3, 4 }, Prague.Instance);
        preBlockCaches.ClearPrecompileCache();
        preBlockCaches.PrepareFor(stateRoot: null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caches.BlockCacheCount, Is.Zero, "precondition: the reset still empties the cache");
            Assert.That(PrecompileCacheUsedBytes[label], Is.EqualTo(EntryCost), "a reset must not overwrite the last block's occupancy");
            Assert.That(PrecompileCacheEntries[label], Is.EqualTo(1), "a reset must not overwrite the last block's entry count");
        }
    }

    private static long ProbeMetric(string result) => PrecompileCacheProbes.TryGetValue((MetricLabel, result), out long count) ? count : 0;
    private static long RejectedFullMetric() => PrecompileCacheRejectedFull.TryGetValue(MetricLabel, out long count) ? count : 0;
    private static long UsedBytesMetric() => PrecompileCacheUsedBytes.TryGetValue(MetricLabel, out long bytes) ? bytes : 0;
    private static long EntriesMetric() => PrecompileCacheEntries.TryGetValue(MetricLabel, out long entries) ? entries : 0;

    private class TestPrecompile(bool supportsCaching, Action? onRun = null, byte[]? fixedOutput = null, string? name = null) : IPrecompile
    {
        public string Name => name ?? nameof(TestPrecompile);

        public bool SupportsCaching => supportsCaching;

        public ulong BaseGasCost(IReleaseSpec releaseSpec) => 0UL;

        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
        {
            onRun?.Invoke();
            return fixedOutput ?? inputData.ToArray();
        }
    }

    private class TruncatingTestPrecompile(int effectiveLength, Action? onRun = null) : IPrecompile
    {
        public bool SupportsCaching => true;

        public ReadOnlyMemory<byte> NormalizeInput(ReadOnlyMemory<byte> inputData) =>
            inputData.Length > effectiveLength ? inputData[..effectiveLength] : inputData;

        public ulong BaseGasCost(IReleaseSpec releaseSpec) => 0UL;

        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
        {
            onRun?.Invoke();
            return inputData.Length > effectiveLength
                ? inputData[..effectiveLength].ToArray()
                : inputData.ToArray();
        }
    }

    private class FixedLengthTestPrecompile(int validLength, Action? onRun = null) : IPrecompile
    {
        public bool SupportsCaching => true;

        public ulong BaseGasCost(IReleaseSpec releaseSpec) => 0UL;

        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
        {
            onRun?.Invoke();
            if (inputData.Length != validLength)
                return Errors.InvalidInputLength;
            return inputData.ToArray();
        }
    }
}
