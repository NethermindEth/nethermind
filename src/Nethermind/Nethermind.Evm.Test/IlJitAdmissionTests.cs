// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Db;
using Nethermind.Db;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.CodeAnalysis.IL;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// What the IL JIT compiles and keeps, and for whom: frames of machines that do not process blocks run compiled code
/// but never heat or compile any; heat is the work frames run, compiled or not, and ages; the cache keeps code within
/// its bound, comes to code it kept last, evicts code only for code hotter per byte that pays for it with its own heat,
/// at most the room asked for bar one code the offer could not fit without, keeps the heat of code it evicts, and never
/// induces a collection.
/// </summary>
/// <remarks>Works on the JIT's process-wide cache, which it empties before and after each test, so not in parallel.</remarks>
[TestFixture]
[NonParallelizable]
public class IlJitAdmissionTests
{
    private static readonly ISpecProvider SpecProvider = MainnetSpecProvider.Instance;
    private static readonly Address Sender = TestItem.AddressA;
    private static readonly Address Contract = new("0x00000000000000000000000000000000c0de7a01");
    private static readonly OpcodeBodySet OsakaBodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Osaka.Instance);

    [SetUp]
    public void SetUp() => EmptyCache();

    [TearDown]
    public void TearDown() => EmptyCache();

    [Test]
    public void Code_kept_last_is_the_last_the_hand_comes_to()
    {
        IlJitCode first = Fake(IlJitLimits.MaxLiveBytes / 2);
        IlJitCode second = Fake(IlJitLimits.MaxLiveBytes / 2);
        Keep(first, IlJitLimits.MinEntries);
        Keep(second, IlJitLimits.MinEntries);

        bool fits = IlJitCache.MakeRoom(1, int.MaxValue);
        bool fitsOther = IlJitCache.MakeRoom(1, 0);
        bool secondKept = !second.IsEvicted;
        long released = IlJitCache.ReleasedBytes;
        FullGc();
        IlJitCode third = Fake(IlJitLimits.MaxLiveBytes / 2);
        Keep(third, IlJitLimits.MinEntries);
        IlJitCache.MakeRoom(1, int.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.IsEvicted, Is.True, "the code kept first is the first the hand comes to");
            Assert.That(secondKept, Is.True, "no more is evicted than the room asked for");
            Assert.That(fits, Is.True, "the room evicted for an offer is the offer's at once");
            Assert.That(fitsOther, Is.False, "evicted code stays counted until collected for any other offer");
            Assert.That(released, Is.EqualTo(first.Size), "evicted code stays counted until collected");
            Assert.That(second.IsEvicted, Is.True, "code kept before is evicted before the code kept last");
            Assert.That(third.IsEvicted, Is.False, "code kept last is the last the hand comes to");
        }
    }

    [Test]
    public void Code_is_kept_only_within_the_bound()
    {
        for (int i = 0; i < 4; i++)
            Keep(Fake(IlJitLimits.MaxLiveBytes / 4), 1000);

        IlJitState state = new();
        IlJitCode over = Fake(IlJitLimits.MaxLiveBytes / 4);
        bool kept = IlJitCache.TryAdd(state, over, 1000);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(kept, Is.False, "code no hotter per byte than the code kept evicts none of it");
            Assert.That(IlJitCache.LiveBytes, Is.EqualTo(IlJitLimits.MaxLiveBytes), "nothing is kept past the bound");
            Assert.That(state.Code, Is.Null, "code turned down is not published");
            Assert.That(IlJitCache.ReleasedBytes, Is.EqualTo(over.Size), "code turned down holds memory until collected");
        }
    }

    [Test]
    public void Code_is_evicted_only_for_code_hotter_per_byte_that_pays_for_it()
    {
        const int Heat = 1000;
        int c = IlJitLimits.EvictedHeatPerHeat;
        IlJitCode small = Fake(IlJitLimits.MaxLiveBytes / 4);
        Keep(Fake(IlJitLimits.MaxLiveBytes - small.Size), int.MaxValue);
        Keep(small, Heat);

        IlJitCache.MakeRoom(small.Size, Heat);
        bool keptForAsHot = !small.IsEvicted;
        IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes / 2, 3 * Heat / 2);
        bool keptForHotterInAll = !small.IsEvicted;
        // Hotter per byte, but bringing less than the share of the code's heat an offer pays for it with.
        IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes / 64, (Heat - 1) / c);
        bool keptForUnpaid = !small.IsEvicted;
        IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes / 64, (Heat + c - 1) / c);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(keptForAsHot, Is.True, "code as hot per byte as kept code cannot evict it");
            Assert.That(keptForHotterInAll, Is.True, "larger code hotter in all but not per byte cannot evict smaller code");
            Assert.That(keptForUnpaid, Is.True, "smaller code hotter per byte cannot evict code it cannot pay for");
            Assert.That(small.IsEvicted, Is.True, "smaller code hotter per byte evicts code it pays for");
        }
    }

    [Test]
    public void Eviction_heat_budget_is_shared_by_admission_and_publication()
    {
        const int Heat = 1000;
        long size = IlJitLimits.MaxLiveBytes / 4;
        IlJitCode first = Fake(size);
        Keep(first, Heat * IlJitLimits.EvictedHeatPerHeat);
        IlJitCode[] remaining = [Fake(size), Fake(size), Fake(size)];
        foreach (IlJitCode code in remaining)
            Keep(code, Heat / 4);

        IlJitCache.Evicted evicted = default;
        bool fitsEstimate = IlJitCache.MakeRoom(size / 16, Heat, ref evicted);
        bool kept = IlJitCache.TryAdd(new IlJitState(), Fake(2 * size), Heat, ref evicted);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fitsEstimate, Is.True, "the first eviction admits the estimated size");
            Assert.That(first.IsEvicted, Is.True);
            Assert.That(kept, Is.False, "a larger emitted size cannot spend the heat budget again");
            Assert.That(remaining.All(static code => !code.IsEvicted), Is.True);
            Assert.That(evicted.Heat, Is.EqualTo((long)Heat * IlJitLimits.EvictedHeatPerHeat));
            Assert.That(evicted.Bytes, Is.EqualTo(size));
        }
    }

    [Test]
    public void Eviction_byte_budget_is_shared_by_admission_and_publication()
    {
        long size = IlJitLimits.MaxLiveBytes / 4;
        IlJitCode[] codes = [Fake(size), Fake(size), Fake(size), Fake(size)];
        foreach (IlJitCode code in codes)
            Keep(code, 1000);

        IlJitCache.Evicted evicted = default;
        bool fits = IlJitCache.MakeRoom(size, 1001, ref evicted);
        bool kept = IlJitCache.TryAdd(new IlJitState(), Fake(size), 1001, ref evicted);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fits, Is.True);
            Assert.That(kept, Is.True);
            Assert.That(codes.Count(static code => code.IsEvicted), Is.EqualTo(1), "publication does not repeat admission's eviction");
            Assert.That(evicted.Bytes, Is.EqualTo(size));
            Assert.That(IlJitCache.LiveBytes, Is.EqualTo(IlJitLimits.MaxLiveBytes));
        }
    }

    [Test]
    public void Eviction_walk_is_bounded_and_resumes_at_the_next_code()
    {
        long size = IlJitLimits.MaxLiveBytes / (IlJitLimits.MaxEvictionSteps + 1);
        for (int i = 0; i < IlJitLimits.MaxEvictionSteps; i++)
            Keep(Fake(size), 1000);
        IlJitCode cold = Fake(size);
        Keep(cold, 1);

        bool firstFits = IlJitCache.MakeRoom(size, 2);
        bool firstEvicted = cold.IsEvicted;
        bool nextFits = IlJitCache.MakeRoom(size, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstFits, Is.False, "the first walk stops before the cold code");
            Assert.That(firstEvicted, Is.False);
            Assert.That(nextFits, Is.True, "the next walk resumes where the first stopped");
            Assert.That(cold.IsEvicted, Is.True);
            Assert.That(IlJitCache.ReleasedBytes, Is.EqualTo(size));
        }
    }

    [Test]
    public void Code_offered_evicts_at_most_about_the_room_it_takes()
    {
        const int Codes = 64;
        for (int i = 0; i < Codes; i++)
            Keep(Fake(IlJitLimits.MaxLiveBytes / Codes), IlJitLimits.MinEntries);

        IlJitCache.MakeRoom(1, int.MaxValue);
        long releasedByOne = IlJitCache.ReleasedBytes;
        IlJitCache.MakeRoom(3 * IlJitLimits.MaxLiveBytes / Codes, int.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(releasedByOne, Is.EqualTo(IlJitLimits.MaxLiveBytes / Codes), "a small offer that does not fit evicts a single code, not the headroom");
            Assert.That(IlJitCache.ReleasedBytes - releasedByOne, Is.EqualTo(3 * IlJitLimits.MaxLiveBytes / Codes), "an offer evicts as much as it takes");
        }
    }

    [Test]
    public void Code_offered_that_fits_evicts_no_code_larger_than_the_room_it_takes()
    {
        IlJitCode large = Fake(IlJitLimits.MaxLiveBytes / 2);
        Keep(large, IlJitLimits.MinEntries);
        for (int i = 0; i < 7; i++)
            Keep(Fake(IlJitLimits.MaxLiveBytes / 16), IlJitLimits.MinEntries);

        // Fits, but would leave less than the headroom free: the hand comes to the large code first.
        bool fits = IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes / 16, int.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fits, Is.True, "precondition: the offer fits");
            Assert.That(large.IsEvicted, Is.False, "an offer that fits skips code larger than the room it takes");
            Assert.That(IlJitCache.ReleasedBytes, Is.EqualTo(IlJitLimits.MaxLiveBytes / 16), "it evicts code that fits in the room it takes");
        }
    }

    [TestCase(0, 0, 1000)]
    [TestCase(2, 200, 450)]
    [TestCase(0, int.MaxValue, int.MaxValue)]
    public void Code_evicted_keeps_its_heat(int age, int pendingHeat, int expectedHeat)
    {
        IlJitState state = new();
        IlJitCode first = Fake(IlJitLimits.MaxLiveBytes);
        Assert.That(IlJitCache.TryAdd(state, first, 1000), Is.True, "precondition: room");
        first.HeatEpoch -= age;
        state.Heat = pendingHeat;
        IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes, 1001);
        int heatEvicted = state.HeatAt(IlJitHeat.Epoch);
        FullGc();
        IlJitCode again = Fake(IlJitLimits.MaxLiveBytes);
        bool kept = IlJitCache.TryAdd(state, again, IlJitLimits.MinEntries);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.IsEvicted, Is.True, "precondition: evicted");
            Assert.That(heatEvicted, Is.EqualTo(expectedHeat), "eviction ages and accumulates heat without overflowing");
            Assert.That(kept, Is.True, "precondition: room once collected");
            Assert.That(again.Heat, Is.EqualTo(expectedHeat), "code kept again takes over the heat it had");
        }
    }

    [Test]
    public void Code_offered_evicts_for_itself_while_code_evicted_before_is_not_yet_collected()
    {
        for (int i = 0; i < 4; i++)
            Keep(Fake(IlJitLimits.MaxLiveBytes / 4), IlJitLimits.MinEntries);
        IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes / 4, int.MaxValue);
        long releasedBefore = IlJitCache.ReleasedBytes;

        bool fits = IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes / 64, int.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(releasedBefore, Is.EqualTo(IlJitLimits.MaxLiveBytes / 4), "precondition: evicted code not yet collected fills the room");
            Assert.That(fits, Is.True, "code hotter per byte than code kept gets room without waiting on the collector");
            Assert.That(IlJitCache.ReleasedBytes - releasedBefore, Is.EqualTo(IlJitLimits.MaxLiveBytes / 4), "it evicts colder code for itself");
        }
    }

    [Test]
    public void Evicting_code_induces_no_collection_and_counts_it_until_collected()
    {
        IlJitCode idle = Fake(IlJitLimits.MaxLiveBytes);
        Keep(idle, IlJitLimits.MinEntries);
        FullGc();

        // As the node holds the collector off while it processes a payload; starting the region may collect.
        Assert.That(GC.TryStartNoGCRegion(16 * 1024 * 1024), Is.True, "precondition: a no-GC region");
        int collections = GC.CollectionCount(0);
        bool fits;
        GCLatencyMode during;
        try
        {
            IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes, int.MaxValue);
            fits = IlJitCache.MakeRoom(1, 0);
            during = GCSettings.LatencyMode;
        }
        finally
        {
            if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
                GC.EndNoGCRegion();
        }

        int collectionsDuring = GC.CollectionCount(0) - collections;
        long released = IlJitCache.ReleasedBytes;
        FullGc();
        bool fitsOnceCollected = IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(idle.IsEvicted, Is.True, "precondition: evicted");
            Assert.That(during, Is.EqualTo(GCLatencyMode.NoGCRegion), "eviction leaves the node's no-GC region alone");
            Assert.That(collectionsDuring, Is.Zero, "eviction induces no collection");
            Assert.That(released, Is.EqualTo(idle.Size), "evicted code stays counted until collected");
            Assert.That(fits, Is.False, "evicted code stays counted until collected for any other offer");
            Assert.That(fitsOnceCollected, Is.True, "collections free the room evicted code held");
            Assert.That(IlJitCache.ReleasedBytes, Is.Zero, "collections free the room evicted code held");
        }
    }

    [Test]
    public void Heat_is_work_and_halves_with_each_epoch_of_it()
    {
        const int Steps = 16, Chunk = 1 << (IlJitLimits.HeatHalfLifeLog2 - 4);
        int epoch = IlJitHeat.Epoch;
        IlJitState stale = new() { Heat = 1000, HeatEpoch = epoch };
        IlJitState interpreted = new() { HeatEpoch = epoch };
        IlJitCode compiled = Fake(1);
        compiled.HeatEpoch = epoch;
        for (int i = 0; i < 3 * Steps; i++)
        {
            IlJitHeat.Count(interpreted, Chunk);
            IlJitHeat.Count(compiled, Chunk);
        }

        int now = IlJitHeat.Epoch;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(now - epoch, Is.GreaterThanOrEqualTo(6), "an epoch per half-life of work");
            Assert.That(stale.HeatAt(now), Is.EqualTo(1000 >> (now - epoch)), "heat halves with each epoch since it was counted");
            Assert.That(interpreted.HeatAt(now), Is.GreaterThan(stale.HeatAt(now)), "code run now outranks code run before");
            Assert.That(compiled.HeatAt(now), Is.EqualTo(interpreted.HeatAt(now)).Within(Chunk), "compiled code heats as interpreted code does, bar which was counted first at an epoch");
            Assert.That(interpreted.HeatAt(now), Is.LessThan(2 << IlJitLimits.HeatHalfLifeLog2), "no code gets hotter than twice the half-life, however long it ran");
        }
    }

    [Test]
    public void Code_turned_down_is_offered_again_once_twice_as_hot_or_a_bounded_step_hotter()
    {
        IlJitState cold = new() { HeatEpoch = IlJitHeat.Epoch };
        IlJitState hot = new() { HeatEpoch = IlJitHeat.Epoch };
        IlJitState hottest = new() { HeatEpoch = IlJitHeat.Epoch };
        cold.TurnDown(1000);
        hot.TurnDown(1 << 24);
        hottest.TurnDown(int.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cold.RetryHeat, Is.EqualTo(2000), "cold code has to double its heat");
            Assert.That(hot.RetryHeat, Is.EqualTo((1 << 24) + IlJitLimits.RetryHeatStep), "hot code is offered again within a bounded step");
            Assert.That(hottest.RetryHeat, Is.EqualTo(int.MaxValue), "the retry bar saturates");
        }
    }

    [Test]
    public void Frames_of_block_processing_heat_code_with_the_opcodes_they_run()
    {
        Assume.That(IlJitOptions.Synchronous, Is.False, "compiling synchronously, for tests, compiles at once");
        Runner runner = new();
        using World chain = new(runner, processesBlocks: true);
        chain.Deploy(CountedLoop(0x03));
        chain.Call(MainnetSpecProvider.OsakaActivation);
        CodeInfo codeInfo = Single(runner.Codes);
        IlJitState state = (IlJitState)codeInfo.FrameCodeRunnerState!;
        int interpretedHeat = state.Heat;
        int entries = state.Entries;

        IlJitCode compiled = IlJitCompiler.Compile(codeInfo, OsakaBodies, long.MaxValue)!;
        Assert.That(IlJitCache.TryAdd(state, compiled, state.Heat), Is.True, "precondition: room");
        compiled.Prepare(long.MaxValue, yields: false);
        int keptHeat = compiled.Heat, keptEpoch = compiled.HeatEpoch;
        chain.Call(MainnetSpecProvider.OsakaActivation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runner.CompiledOps, Is.GreaterThan(0), "precondition: the frame ran compiled");
            Assert.That(interpretedHeat, Is.EqualTo(runner.CompiledOps), "the opcodes the interpreter ran heat the code");
            Assert.That(entries, Is.EqualTo(1), "entries are counted apart");
            Assert.That(keptHeat, Is.EqualTo(interpretedHeat), "kept code takes over the heat");
            Assert.That(state.Heat, Is.Zero, "kept code takes over the heat");
            Assert.That(compiled.Heat, Is.EqualTo(IlJitHeat.Age(keptHeat, compiled.HeatEpoch - keptEpoch) + runner.CompiledOps), "the opcodes compiled code ran heat it");
        }
    }

    [Test]
    public void Frames_that_do_not_process_blocks_run_compiled_code_but_never_heat_or_compile_it()
    {
        Assume.That(IlJitOptions.Synchronous, Is.False, "compiling synchronously, for tests, compiles in every machine");
        byte[] code = CountedLoop(0x01);
        Runner runner = new();
        using World query = new(runner, processesBlocks: false);
        query.Deploy(code);
        long compiles = IlJitFrameCodeRunner.Compiles;
        for (int i = 0; i < 50; i++)
            query.Call(MainnetSpecProvider.OsakaActivation);

        CodeInfo codeInfo = Single(runner.Codes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(codeInfo.FrameCodeRunnerState, Is.Null, "no frame heated the code");
            Assert.That(IlJitFrameCodeRunner.Compiles, Is.EqualTo(compiles), "no frame had code compiled");
            Assert.That(runner.CompiledOps, Is.Zero, "precondition: nothing compiled");
        }

        // What block processing had compiled.
        IlJitState state = new();
        IlJitCode compiled = IlJitCompiler.Compile(codeInfo, OsakaBodies, long.MaxValue)!;
        Assert.That(IlJitCache.TryAdd(state, compiled, IlJitLimits.MinEntries), Is.True, "precondition: room");
        compiled.Prepare(long.MaxValue, yields: false);
        codeInfo.FrameCodeRunnerState = state;
        int keptHeat = compiled.Heat;
        for (int i = 0; i < 50; i++)
            query.Call(MainnetSpecProvider.OsakaActivation);
        long queryCompiledOps = runner.CompiledOps;
        int heatAfterQueries = compiled.Heat;

        using World chain = new(runner, processesBlocks: true);
        chain.Deploy(code);
        chain.Call(MainnetSpecProvider.OsakaActivation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(queryCompiledOps, Is.GreaterThan(0), "frames that do not process blocks run compiled code");
            Assert.That(heatAfterQueries, Is.EqualTo(keptHeat), "frames that do not process blocks do not heat code");
            Assert.That(Single(runner.Codes), Is.SameAs(codeInfo), "precondition: both machines run the same code");
            Assert.That(compiled.Heat, Is.GreaterThan(keptHeat), "frames that process blocks heat the code they run compiled");
            Assert.That(state.Heat, Is.Zero, "frames that find code compiled heat it rather than what it was compiled for");
            Assert.That(IlJitFrameCodeRunner.Compiles, Is.EqualTo(compiles), "no frame had code compiled");
        }
    }

    [Test]
    public void Frames_on_other_forks_that_do_not_process_blocks_leave_the_compiled_code_alone()
    {
        Assume.That(IlJitOptions.Synchronous, Is.False, "compiling synchronously, for tests, compiles in every machine");
        byte[] code = CountedLoop(0x02);
        Runner runner = new();
        using World query = new(runner, processesBlocks: false);
        query.Deploy(code);
        query.Call(MainnetSpecProvider.OsakaActivation);
        CodeInfo codeInfo = Single(runner.Codes);
        IlJitState state = new();
        IlJitCode compiled = IlJitCompiler.Compile(codeInfo, OsakaBodies, long.MaxValue)!;
        Assert.That(IlJitCache.TryAdd(state, compiled, IlJitLimits.MinEntries), Is.True, "precondition: room");
        compiled.Prepare(long.MaxValue, yields: false);
        codeInfo.FrameCodeRunnerState = state;
        long compiles = IlJitFrameCodeRunner.Compiles;

        // Calls with a block override select an older fork's opcodes on the head's state.
        for (int i = 0; i < 50; i++)
        {
            query.Call(MainnetSpecProvider.CancunActivation);
            query.Call(MainnetSpecProvider.ShanghaiActivation);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.Code, Is.SameAs(compiled), "the code compiled for block processing stays");
            Assert.That(compiled.IsEvicted, Is.False, "the code compiled for block processing stays");
            Assert.That(state.Previous, Is.Null, "nothing is compiled for the other forks");
            Assert.That(state.Wanted, Is.Null, "no other fork is wanted");
            Assert.That(state.Heat, Is.Zero, "no frame heated the code");
            Assert.That(IlJitFrameCodeRunner.Compiles, Is.EqualTo(compiles), "no frame had code compiled");
        }
    }

    /// <summary>Evicts all the cache keeps, all of it aged cold, and collects until none of it is counted.</summary>
    private static void EmptyCache()
    {
        IlJitHeat.Count(new IlJitState(), 31L << IlJitLimits.HeatHalfLifeLog2);
        // Each offer passes a bounded number of codes; tests run before may have left many.
        for (int i = 0; i < 1 << 12 && IlJitCache.LiveBytes > 0; i++)
            IlJitCache.MakeRoom(IlJitLimits.MaxLiveBytes, 1);
        FullGc();
        IlJitCache.MakeRoom(0, 0);
        Assert.That((IlJitCache.LiveBytes, IlJitCache.ReleasedBytes), Is.EqualTo((0L, 0L)), "precondition: the cache counts nothing");
    }

    private static void FullGc()
    {
        for (int i = 0; i <= IlJitLimits.CollectionsToFree; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>Code the cache counts at <paramref name="size"/> bytes, never run.</summary>
    private static IlJitCode Fake(long size) => new(OsakaBodies, [], []) { Size = size };

    private static void Keep(IlJitCode code, int heat) =>
        Assert.That(IlJitCache.TryAdd(new IlJitState(), code, heat), Is.True, "precondition: room");

    [Test]
    public void Reoffering_a_long_loop_preserves_opcodes_and_sender_balance([Values] bool cancelable)
    {
        byte[] code = Bytes.FromHexString("6110005b6001900380610003575000");
        ITxTracer tracer = cancelable ? new CancellationTxTracer(NullTxTracer.Instance) : NullTxTracer.Instance;
        SamplingRunner reference = new(false), sampled = new(true);
        using World baseline = new(reference, processesBlocks: true);
        using World candidate = new(sampled, processesBlocks: true);
        baseline.Deploy(code);
        candidate.Deploy(code);
        baseline.Call(MainnetSpecProvider.OsakaActivation, tracer);
        candidate.Call(MainnetSpecProvider.OsakaActivation, tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sampled.Offers, Is.GreaterThan(1));
            Assert.That(sampled.Opcodes, Is.EqualTo(reference.Opcodes));
            Assert.That(candidate.SenderBalance, Is.EqualTo(baseline.SenderBalance));
        }
    }

    private sealed class SamplingRunner(bool samples) : FrameCodeRunner<EthereumGasPolicy>
    {
        public int Offers;
        public int Opcodes;

        protected internal override EvmExceptionType Run(VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
            scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas, ref nint programCounter, ref int opCodesSincePoll, FrameRunFlags flags)
        {
            Offers++;
            return samples ? SampleInterpretedLoop : DeclinedReportingOpcodes;
        }

        protected internal override void OnInterpreted(CodeInfo codeInfo, int opCodes) => Opcodes += opCodes;
    }

    /// <summary>A counted loop, then STOP; <paramref name="tag"/> keeps it a code no other test runs.</summary>
    private static byte[] CountedLoop(byte tag) => Bytes.FromHexString("6103e85b60019003806100035750" + "00" + tag.ToString("x2"));

    private static CodeInfo Single(HashSet<CodeInfo> codes)
    {
        Assert.That(codes, Has.Count.EqualTo(1), "precondition: one code ran");
        return codes.First();
    }

    /// <summary>Forwards to the JIT, recording the codes offered and the opcodes compiled code ran.</summary>
    private sealed class Runner : FrameCodeRunner<EthereumGasPolicy>
    {
        public readonly HashSet<CodeInfo> Codes = [with(ReferenceEqualityComparer.Instance)];
        public long CompiledOps;

        protected internal override EvmExceptionType Run(VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
            scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas, ref nint programCounter, ref int opCodesSincePoll, FrameRunFlags flags)
        {
            Codes.Add(codeInfo);
            int before = vm.OpCodeCount;
            EvmExceptionType result = IlJitFrameCodeRunner.Instance.Run(vm, codeInfo, bodies, ref stack, ref gas, ref programCounter, ref opCodesSincePoll, flags);
            CompiledOps += vm.OpCodeCount - before;
            return result;
        }

        protected internal override void OnInterpreted(CodeInfo codeInfo, int opCodes) => IlJitFrameCodeRunner.Instance.OnInterpreted(codeInfo, opCodes);
    }

    private sealed class World : IDisposable
    {
        private readonly IDbProvider _db;
        private readonly IDisposable _scope;
        private readonly IWorldState _state;
        private readonly EthereumVirtualMachine _machine;
        private readonly EthereumTransactionProcessor _processor;

        public World(FrameCodeRunner<EthereumGasPolicy> runner, bool processesBlocks)
        {
            _db = TestMemDbProvider.Init();
            _state = TestWorldStateFactory.CreateForTest(_db, LimboLogs.Instance);
            _scope = _state.BeginScope(IWorldState.PreGenesis);
            _machine = new EthereumVirtualMachine(new TestBlockhashProvider(SpecProvider), SpecProvider, LimboLogs.Instance, runner) { ProcessesBlocks = processesBlocks };
            _processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, SpecProvider, _state, _machine, new EthereumCodeInfoRepository(_state), LimboLogs.Instance);
        }

        public void Deploy(byte[] code)
        {
            _state.CreateAccount(Sender, 1_000_000_000.Ether);
            _state.CreateAccount(Contract, 0);
            _state.InsertCode(Contract, code, Osaka.Instance);
            _state.Commit(Osaka.Instance);
        }

        public UInt256 SenderBalance => _state.GetBalance(Sender);

        public void Call(ForkActivation fork, ITxTracer? tracer = null)
        {
            IReleaseSpec spec = SpecProvider.GetSpec(fork);
            BlockHeader header = Build.A.BlockHeader.WithNumber(fork.BlockNumber).WithTimestamp(fork.Timestamp ?? 0).WithGasLimit(60_000_000)
                .WithBaseFee(1).WithBlobGasUsed(0).WithExcessBlobGas(0).WithParentBeaconBlockRoot(TestItem.KeccakG).TestObject;
            Transaction call = Build.A.Transaction.WithGasLimit(1_000_000).WithGasPrice(2).To(Contract)
                .WithNonce(_state.GetNonce(Sender)).WithSenderAddress(Sender).TestObject;
            TransactionResult result = _processor.Execute(call, new BlockExecutionContext(header, spec), tracer ?? NullTxTracer.Instance);
            Assert.That(result.TransactionExecuted, Is.True, result.ToString());
            _state.Commit(spec);
        }

        public void Dispose()
        {
            _scope.Dispose();
            _db.Dispose();
            _machine.Dispose();
        }
    }
}
