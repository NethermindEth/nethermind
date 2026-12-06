// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[TestFixture]
[NonParallelizable]
public class StackSlabTests : VirtualMachineTestsBase
{
    private static readonly Address RecursiveContract = TestItem.AddressC;
    private static readonly Address DeepWideContract = TestItem.AddressD;

    [Test]
    public void Slab_commits_lazily_tracks_memory_pressure_and_trims_on_release()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        int granularity = StackSlab.DefaultCommitGranularity;
        int retain = granularity * 2;
        int reserved = granularity * 6;

        using StackSlab slab = StackSlab.TryCreate(reserved, granularity, retain)!;
        Assert.That(slab, Is.Not.Null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(slab.BaseAddress, Is.Not.EqualTo(nint.Zero));
            Assert.That((long)slab.BaseAddress & (EvmStack.WordSize - 1), Is.EqualTo(0), "slab base must be 32-byte aligned");
            Assert.That(slab.BaseAddress - slab.ReservationBaseAddress, Is.EqualTo((nint)granularity),
                "reservation must include a leading uncommitted guard chunk below slot 0");
            Assert.That(slab.ReservedBytes, Is.EqualTo(reserved));
            Assert.That(slab.TotalReservedBytes, Is.EqualTo(reserved + granularity));
            Assert.That(slab.CommittedBytes, Is.EqualTo(0), "reservation must not eagerly commit pages");
            Assert.That(slab.ReportedMemoryPressure, Is.EqualTo(0));
        }

        // First commit grows to one granularity chunk.
        Assert.That(slab.TryEnsureCommitted(StackPool.StackLength), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slab.CommittedBytes, Is.EqualTo(granularity));
            Assert.That(slab.ReportedMemoryPressure, Is.EqualTo(granularity));
        }

        // Write sentinel words into the retained prefix.
        slab.GetWritableSlotSpan(0, EvmStack.WordSize * 2).Fill(0x5A);

        // Grow past retain threshold.
        int deepTarget = granularity * 4;
        Assert.That(slab.TryEnsureCommitted(deepTarget), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slab.CommittedBytes, Is.EqualTo(deepTarget));
            Assert.That(slab.ReportedMemoryPressure, Is.EqualTo(deepTarget));
        }

        // Out-of-reservation requests return false without throwing.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slab.TryEnsureCommitted(reserved + 1), Is.False);
            Assert.That(slab.CommittedBytes, Is.EqualTo(deepTarget));
        }

        // ReleaseTransaction trims back to retain ceiling while preserving retained prefix data.
        slab.ReleaseTransaction();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slab.CommittedBytes, Is.EqualTo(retain));
            Assert.That(slab.ReportedMemoryPressure, Is.EqualTo(retain));
            Assert.That(slab.IsInUse, Is.False);
            Assert.That(slab.GetSlotSpan(0, EvmStack.WordSize * 2).ToArray(), Is.All.EqualTo((byte)0x5A));
        }

        // Re-committing past retain after trim succeeds cleanly.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slab.TryEnsureCommitted(granularity * 3), Is.True);
            Assert.That(slab.CommittedBytes, Is.EqualTo(granularity * 3));
            Assert.That(slab.ReportedMemoryPressure, Is.EqualTo(granularity * 3));
        }

        // Explicit Dispose is idempotent and clears all reported pressure.
        slab.Dispose();
        slab.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slab.BaseAddress, Is.EqualTo(nint.Zero));
            Assert.That(slab.CommittedBytes, Is.EqualTo(0));
            Assert.That(slab.ReportedMemoryPressure, Is.EqualTo(0));
        }
    }

    [Test]
    public void Deep_nested_calls_preserve_parent_stack_words_and_retain_no_pinned_data_stacks([Values] bool traced)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        DeployContract(RecursiveContract, BuildRecursiveCheckContract(RecursiveContract, liveWordsPerFrame: 12));

        const int depth = 64;
        StackRecordingTracer? tracer = traced ? new StackRecordingTracer() : null;
        TransactionSubstate substate = ExecuteContract(RecursiveContract, ((UInt256)depth).ToBigEndian(), tracer ?? (ITxTracer)NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError, Is.False);
            Assert.That(substate.ShouldRevert, Is.False);
            Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(depth, liveWordsPerFrame: 12)));
            foreach (VmState<EthereumGasPolicy>? cached in Machine.FrameCache)
            {
                if (cached is not null)
                {
                    Assert.That(cached.DataStack, Is.Null, "disposed cached frames must not expose DataStack publicly");
                    Assert.That(cached.IsSlabBacked, Is.False, "cached frames must detach from slab on dispose");
                    if (!traced)
                    {
                        Assert.That(cached.CachedDataStack, Is.Null, "slab-backed cached frames must not retain 32 KiB pinned DataStack arrays");
                    }
                }
            }

            if (traced)
            {
                Assert.That(tracer!.ObservedNonEmptyStacks, Is.GreaterThan(0), "stack tracer should read live words during instruction tracing");
                Assert.That(tracer.MaxObservedStackCount, Is.GreaterThanOrEqualTo(12));
            }
            else
            {
                Assert.That(StackSlab.CurrentThreadSlab, Is.Not.Null);
                Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False, "slab must be released after transaction");
            }
        }

        if (traced)
        {
            // A subsequent untraced transaction reclaims cached fallback arrays back to StackPool and runs on the slab.
            TransactionSubstate followUp = ExecuteContract(RecursiveContract, ((UInt256)depth).ToBigEndian(), NullTxTracer.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(followUp.IsError || followUp.ShouldRevert, Is.False);
                Assert.That(new UInt256(followUp.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(depth, liveWordsPerFrame: 12)));
                Assert.That(StackSlab.CurrentThreadSlab, Is.Not.Null);
                Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False);
                Assert.That(StackSlab.CurrentThreadSlab.BaseAddress - StackSlab.CurrentThreadSlab.ReservationBaseAddress,
                    Is.EqualTo((nint)StackSlab.DefaultCommitGranularity),
                    "slot 0 must sit directly above the leading uncommitted guard chunk");
                foreach (VmState<EthereumGasPolicy>? cached in Machine.FrameCache)
                {
                    if (cached is not null)
                    {
                        Assert.That(cached.CachedDataStack, Is.Null, "follow-up untraced tx must reclaim cached fallback arrays onto the slab");
                    }
                }
            }
        }
    }

    [Test]
    public void Deep_wide_stack_commits_above_retain_limit_and_trims_after_transaction()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // 48 frames * 200 live words * 32 B = 307,200 B + 32,832 B child headroom > 256 KiB DefaultRetainCommittedBytes,
        // so hysteresis keeps it warm across active deep txs then trims after DefaultTrimHysteresis shallow txs.
        const int liveWordsPerFrame = 200;
        const int depth = 48;
        DeployContract(DeepWideContract, BuildRecursiveCheckContract(DeepWideContract, liveWordsPerFrame));

        int peakCommittedBytes = 0;
        StackSlab? peakSlab = null;
        nint peakReservationBase = 0;
        int peakTotalReservedBytes = 0;
        bool peakReservationReleased = false;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, _) =>
        {
            StackSlab? slab = StackSlab.CurrentThreadSlab;
            int committed = slab?.CommittedBytes ?? 0;
            if (committed > peakCommittedBytes)
            {
                peakCommittedBytes = committed;
                peakSlab = slab;
                peakReservationBase = slab?.ReservationBaseAddress ?? 0;
                peakTotalReservedBytes = slab?.TotalReservedBytes ?? 0;
            }
        });
        TransactionSubstate substate = ExecuteOnMachine(vm, DeepWideContract, ((UInt256)depth).ToBigEndian(), NullTxTracer.Instance);
        StackSlab? slabAfterFirstDeep = StackSlab.CurrentThreadSlab;
        int committedAfterFirstDeep = slabAfterFirstDeep?.CommittedBytes ?? 0;

        // A consecutive shallow burst of DefaultTrimHysteresis transactions trims (or retires on Linux) the oversized slab.
        StackSlab.ReleaseReservationOverride = (addr, len) =>
        {
            bool released = StackSlab.TryReleaseReservationNative(addr, len);
            if (released && addr == peakReservationBase && len == peakTotalReservedBytes)
            {
                peakReservationReleased = true;
            }

            return released;
        };
        try
        {
            for (int i = 0; i < StackSlab.DefaultTrimHysteresis; i++)
            {
                TransactionSubstate shallow = ExecuteContract(DeepWideContract, ((UInt256)1).ToBigEndian(), NullTxTracer.Instance);
                Assert.That(shallow.IsError || shallow.ShouldRevert, Is.False);
            }
        }
        finally
        {
            StackSlab.ReleaseReservationOverride = null;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError, Is.False);
            Assert.That(substate.ShouldRevert, Is.False);
            Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(depth, liveWordsPerFrame)));
            Assert.That(peakCommittedBytes, Is.GreaterThan(StackSlab.DefaultRetainCommittedBytes),
                "deep wide recursion must commit beyond the retain ceiling");
            Assert.That(slabAfterFirstDeep, Is.Not.Null,
                "oversized slab must stay warm across hysteresis window");
            Assert.That(committedAfterFirstDeep, Is.EqualTo(peakCommittedBytes));
            if (OperatingSystem.IsLinux())
            {
                // On Linux, oversized thread slabs are retired via munmap to release VM_ACCOUNT kernel commit accounting.
                Assert.That(StackSlab.CurrentThreadSlab, Is.Null, "oversized Linux thread slab must retire after hysteresis expires");
                Assert.That(peakSlab, Is.Not.Null);
                Assert.That(peakSlab!.BaseAddress, Is.EqualTo(nint.Zero));
                Assert.That(peakSlab.CommittedBytes, Is.Zero);
                Assert.That(peakSlab.ReportedMemoryPressure, Is.Zero);
                Assert.That(peakReservationReleased, Is.True,
                    "retired Linux slab must release its original virtual reservation via munmap");
            }
            else
            {
                StackSlab? slab = StackSlab.CurrentThreadSlab;
                Assert.That(slab, Is.Not.Null);
                Assert.That(slab!.CommittedBytes, Is.EqualTo(StackSlab.DefaultRetainCommittedBytes),
                    "slab must trim committed pages back to retain ceiling after consecutive shallow transactions");
                Assert.That(slab.ReportedMemoryPressure, Is.EqualTo(StackSlab.DefaultRetainCommittedBytes));
                Assert.That(slab.IsInUse, Is.False);
            }
        }

        // Follow-up shallow transaction executes cleanly (re-allocating a fresh 64 KiB slab on Linux).
        TransactionSubstate followUp = ExecuteContract(DeepWideContract, ((UInt256)1).ToBigEndian(), NullTxTracer.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(followUp.IsError || followUp.ShouldRevert, Is.False);
            Assert.That(new UInt256(followUp.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(1, liveWordsPerFrame)));
            Assert.That(StackSlab.CurrentThreadSlab, Is.Not.Null);
            Assert.That(StackSlab.CurrentThreadSlab!.CommittedBytes, Is.LessThanOrEqualTo(StackSlab.DefaultRetainCommittedBytes));
        }
    }

    [Test]
    public void Reentrant_transaction_on_same_thread_falls_back_cleanly_without_corrupting_outer_stack()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        DeployContract(RecursiveContract, BuildRecursiveCheckContract(RecursiveContract, liveWordsPerFrame: 8));

        // Inner VM triggered re-entrantly on the same thread while outer untraced tx owns the slab.
        EthereumVirtualMachine innerVm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(innerVm);

        UInt256? innerResult = null;
        bool innerSawSlabInUse = false;
        bool triggered = false;
        using HookedVirtualMachine outerVm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (!triggered && state.Env.CallDepth == 1)
            {
                triggered = true;
                innerSawSlabInUse = StackSlab.CurrentThreadSlab?.IsInUse == true;
                TransactionSubstate innerSub = ExecuteOnMachine(innerVm, RecursiveContract, ((UInt256)3).ToBigEndian(), NullTxTracer.Instance);
                Assert.That(innerSub.IsError || innerSub.ShouldRevert, Is.False);
                innerResult = new UInt256(innerSub.Output.Span, isBigEndian: true);
            }
        });

        try
        {
            TransactionSubstate outerSub = ExecuteOnMachine(outerVm, RecursiveContract, ((UInt256)4).ToBigEndian(), NullTxTracer.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(innerSawSlabInUse, Is.True, "outer transaction should own the thread slab during nested callback");
                Assert.That(innerResult, Is.EqualTo(ExpectedRecursiveSum(3, 8)));
                Assert.That(outerSub.IsError, Is.False);
                Assert.That(outerSub.ShouldRevert, Is.False);
                Assert.That(new UInt256(outerSub.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(4, 8)));
                Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False);
            }

            // Inner VM's cached child frames used the fallback StackPool; verify a later normal tx on innerVm
            // releases the cached fallback array back to StackPool and puts cached child frames back on the slab.
            using (Assert.EnterMultipleScope())
            {
                Assert.That(innerVm.FrameCache[1]?.DataStack, Is.Null, "disposed cached child keeps fallback rental private");
                Assert.That(innerVm.FrameCache[1]?.CachedDataStack, Is.Not.Null, "re-entrant inner VM populated cached fallback DataStack");
            }
            TransactionSubstate followUp = ExecuteOnMachine(innerVm, RecursiveContract, ((UInt256)4).ToBigEndian(), NullTxTracer.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(followUp.IsError, Is.False);
                Assert.That(followUp.ShouldRevert, Is.False);
                Assert.That(new UInt256(followUp.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(4, 8)));
                Assert.That(innerVm.FrameCache[1]?.DataStack, Is.Null);
                Assert.That(innerVm.FrameCache[1]?.CachedDataStack, Is.Null,
                    "ordinary follow-up transaction must release cached child's fallback array and return it to the slab");
                Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False);
            }
        }
        finally
        {
            innerVm.Dispose();
        }
    }

    [Test]
    public void Cancelled_transaction_releases_slab_for_subsequent_transactions()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        DeployContract(RecursiveContract, BuildRecursiveCheckContract(RecursiveContract, liveWordsPerFrame: 8));

        using CancellationTokenSource cts = new();
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (state.Env.CallDepth == 1)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
        });
        Assert.Throws<OperationCanceledException>(() =>
            ExecuteOnMachine(vm, RecursiveContract, ((UInt256)4).ToBigEndian(), NullTxTracer.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StackSlab.CurrentThreadSlab, Is.Not.Null);
            Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False, "exceptional unwind must release the thread slab");
        }

        // Subsequent transaction on the same thread reuses the slab cleanly.
        TransactionSubstate next = ExecuteContract(RecursiveContract, ((UInt256)4).ToBigEndian(), NullTxTracer.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.IsError || next.ShouldRevert, Is.False);
            Assert.That(new UInt256(next.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(4, 8)));
        }
    }

    [Test]
    public void Preinitialized_top_level_data_stack_coexists_with_slab_backed_children()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        DeployContract(RecursiveContract, BuildRecursiveCheckContract(RecursiveContract, liveWordsPerFrame: 6));

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(RecursiveContract, false, Spec, out _);
        byte[] input = ((UInt256)4).ToBigEndian();
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(
            codeInfo: codeInfo,
            executingAccount: RecursiveContract,
            caller: TestItem.AddressA,
            codeSource: RecursiveContract,
            callDepth: 0,
            value: 0,
            inputData: input);
        using VmState<EthereumGasPolicy> topLevel = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(10_000_000),
            ExecutionType.TRANSACTION,
            env,
            new StackAccessTracker(),
            TestState.TakeSnapshot());

        // Pre-allocate fallback DataStack before ExecuteTransaction runs.
        topLevel.InitializeStacks(codeInfo.ExecutionCodeSpan, out _);
        byte[]? initialDataStack = topLevel.DataStack;
        Assert.That(initialDataStack, Is.Not.Null);

        // Verify on stock EthereumVirtualMachine that preinitialized topLevel coexists with slab-backed children
        // without retaining pooled DataStacks on child FrameCache entries.
        PrepareMachineContexts(Machine);
        using ExecutionEnvironment envStock = ExecutionEnvironment.Rent(
            codeInfo: codeInfo,
            executingAccount: RecursiveContract,
            caller: TestItem.AddressA,
            codeSource: RecursiveContract,
            callDepth: 0,
            value: 0,
            inputData: input);
        using VmState<EthereumGasPolicy> topStock = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(10_000_000),
            ExecutionType.TRANSACTION,
            envStock,
            new StackAccessTracker(),
            TestState.TakeSnapshot());
        topStock.InitializeStacks(codeInfo.ExecutionCodeSpan, out _);
        byte[] stockInitialDataStack = topStock.DataStack!;
        TransactionSubstate stockSubstate = Machine.ExecuteTransaction<OffFlag>(topStock, TestState, NullTxTracer.Instance);

        bool childObservedOnSlab = false;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (state.Env.CallDepth == 1 && !state.IsContinuation)
            {
                childObservedOnSlab = state.IsSlabBacked && state.DataStack is null;
            }
        });
        PrepareMachineContexts(vm);
        TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(topLevel, TestState, NullTxTracer.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stockSubstate.IsError || stockSubstate.ShouldRevert, Is.False);
            Assert.That(new UInt256(stockSubstate.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(4, 6)));
            Assert.That(topStock.DataStack, Is.SameAs(stockInitialDataStack));
            Assert.That(Machine.FrameCache[1], Is.Not.Null);
            Assert.That(Machine.FrameCache[1]!.CachedDataStack, Is.Null, "slab-backed child frames must not retain pooled DataStacks on stock VMs");
            Assert.That(substate.IsError, Is.False);
            Assert.That(substate.ShouldRevert, Is.False);
            Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(4, 6)));
            Assert.That(topLevel.DataStack, Is.SameAs(initialDataStack));
            Assert.That(topLevel.IsSlabBacked, Is.False);
            Assert.That(childObservedOnSlab, Is.True, "child frames must still execute on the slab while active");
            Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False);
        }
    }

    [Test]
    public void TrimCommitted_failure_preserves_committed_bound_and_usable_pages()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        int granularity = StackSlab.DefaultCommitGranularity;
        int retain = granularity * 2;
        int deepTarget = granularity * 4;
        using StackSlab slab = StackSlab.TryCreate(granularity * 6, granularity, retain)!;

        Assert.That(slab.TryEnsureCommitted(deepTarget), Is.True);
        slab.TrimCommitted(decommitOverride: static (_, _) => false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(slab.CommittedBytes, Is.EqualTo(deepTarget), "failed decommit must keep previous committed bound");
            Assert.That(slab.ReportedMemoryPressure, Is.EqualTo(deepTarget), "failed decommit must keep reported memory pressure");
            Span<byte> tail = slab.GetWritableSlotSpan(retain, deepTarget - retain);
            tail[0] = 0xAB;
            tail[^1] = 0xCD;
            Assert.That(tail[0], Is.EqualTo((byte)0xAB));
            Assert.That(tail[^1], Is.EqualTo((byte)0xCD));
        }
    }

    [Test]
    public void Top_level_stack_words_remain_readable_after_execute_transaction_and_across_subsequent_tx()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address pushThreeA = TestItem.AddressE;
        Address pushThreeB = TestItem.AddressF;
        DeployContract(pushThreeA, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0x2222)
            .PushData((UInt256)0x3333)
            .Op(Instruction.STOP)
            .Done);
        DeployContract(pushThreeB, Prepare.EvmCode
            .PushData((UInt256)0xAAAA)
            .PushData((UInt256)0xBBBB)
            .PushData((UInt256)0xCCCC)
            .Op(Instruction.STOP)
            .Done);

        PrepareMachineContexts(Machine);
        CodeInfo codeA = CodeInfoRepository.GetCachedCodeInfo(pushThreeA, false, Spec, out _);
        CodeInfo codeB = CodeInfoRepository.GetCachedCodeInfo(pushThreeB, false, Spec, out _);

        using ExecutionEnvironment envA = ExecutionEnvironment.Rent(codeA, pushThreeA, TestItem.AddressA, pushThreeA, 0, 0, default);
        using VmState<EthereumGasPolicy> topA = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envA, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate subA = Machine.ExecuteTransaction<OffFlag>(topA, TestState, NullTxTracer.Instance);

        // Keep topA undisposed and run a second transaction on the same thread, overwriting slab offset 0.
        using ExecutionEnvironment envB = ExecutionEnvironment.Rent(codeB, pushThreeB, TestItem.AddressA, pushThreeB, 0, 0, default);
        using VmState<EthereumGasPolicy> topB = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envB, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate subB = Machine.ExecuteTransaction<OffFlag>(topB, TestState, NullTxTracer.Instance);

        Memory<byte> memA = topA.MemoryStacks(topA.DataStackHead);
        Memory<byte> memB = topB.MemoryStacks(topB.DataStackHead);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(subA.IsError || subA.ShouldRevert, Is.False);
            Assert.That(subB.IsError || subB.ShouldRevert, Is.False);
            Assert.That(topA.DataStackHead, Is.EqualTo(3));
            Assert.That(topB.DataStackHead, Is.EqualTo(3));
            Assert.That(ReadSlabWord(memA.Span, 0), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(memA.Span, 1), Is.EqualTo((UInt256)0x2222));
            Assert.That(ReadSlabWord(memA.Span, 2), Is.EqualTo((UInt256)0x3333));
            Assert.That(ReadSlabWord(memB.Span, 0), Is.EqualTo((UInt256)0xAAAA));
            Assert.That(ReadSlabWord(memB.Span, 1), Is.EqualTo((UInt256)0xBBBB));
            Assert.That(ReadSlabWord(memB.Span, 2), Is.EqualTo((UInt256)0xCCCC));
            Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False);
        }
    }

    [Test]
    public void MemoryStacks_invalid_count_throws_without_detaching_active_slab()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        using StackSlab slab = StackSlab.TryCreate(StackSlab.DefaultCommitGranularity * 2, StackSlab.DefaultCommitGranularity, StackSlab.DefaultCommitGranularity)!;
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(CodeInfo.Empty, TestItem.AddressA, TestItem.AddressA, TestItem.AddressA, 0, 0, default);
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        frame.AttachStackSlab(slab, 0);
        frame.InitializeExecutionStacks<OffFlag>(null, default, out EvmStack stack);
        stack.PushUInt32<OffFlag, OnFlag>(0x123456);
        stack.PushUInt32<OffFlag, OnFlag>(0x789ABC);
        frame.DataStackHead = (int)stack.Head;

        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => frame.MemoryStacks(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => frame.MemoryStacks(EvmStack.MaxStackSize + EvmStack.RegisterLength + 1));
            Assert.That(frame.IsSlabBacked, Is.True, "invalid count must not detach the active slab");
            Assert.That(frame.DataStack, Is.Null, "invalid count must not allocate a fallback array");
            Memory<byte> valid = frame.MemoryStacks(2);
            Assert.That(ReadSlabWord(valid.Span, 0), Is.EqualTo((UInt256)0x123456));
            Assert.That(ReadSlabWord(valid.Span, 1), Is.EqualTo((UInt256)0x789ABC));
        }
    }

    [Test]
    public void TryDecommitUnixRange_aborts_before_mprotect_when_madvise_fails()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        int granularity = StackSlab.DefaultCommitGranularity;
        using StackSlab slab = StackSlab.TryCreate(granularity * 4, granularity, granularity)!;
        Assert.That(slab.TryEnsureCommitted(granularity * 3), Is.True);
        int committedBefore = slab.CommittedBytes;
        long pressureBefore = slab.ReportedMemoryPressure;

        bool mprotectCalled = false;
        slab.TrimCommitted((address, length) => StackSlab.TryDecommitUnixRange(
            address,
            (nuint)length,
            madvise: static (_, _, _) => -1,
            mprotect: (_, _, _) =>
            {
                mprotectCalled = true;
                return 0;
            }));

        int committedAfterMadviseFail = slab.CommittedBytes;
        long pressureAfterMadviseFail = slab.ReportedMemoryPressure;

        slab.TrimCommitted((address, length) => StackSlab.TryDecommitUnixRange(
            address,
            (nuint)length,
            madvise: static (_, _, _) => 0,
            mprotect: static (_, _, _) => -1));

        int committedAfterMprotectFail = slab.CommittedBytes;
        long pressureAfterMprotectFail = slab.ReportedMemoryPressure;

        bool succeeded = StackSlab.TryDecommitUnixRange(
            address: (nint)0x10000,
            byteLength: 0x10000,
            madvise: static (_, _, _) => 0,
            mprotect: static (_, _, _) => 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mprotectCalled, Is.False, "mprotect must not run after madvise fails");
            Assert.That(committedAfterMadviseFail, Is.EqualTo(committedBefore));
            Assert.That(pressureAfterMadviseFail, Is.EqualTo(pressureBefore), "failed madvise must not drop GC memory pressure");
            Assert.That(committedAfterMprotectFail, Is.EqualTo(committedBefore));
            Assert.That(pressureAfterMprotectFail, Is.EqualTo(pressureBefore), "failed mprotect must not drop GC memory pressure");
            Assert.That(succeeded, Is.True);
        }
    }

    [Test]
    public void TrimCommitted_partial_unix_mprotect_failure_requires_recommit_when_recovery_fails()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        int granularity = StackSlab.DefaultCommitGranularity;
        int retain = granularity;
        int deepTarget = granularity * 4;
        using StackSlab slab = StackSlab.TryCreate(granularity * 5, granularity, retain)!;
        Assert.That(slab.TryEnsureCommitted(deepTarget), Is.True);

        // Fake three-chunk tail page-state map: partial mprotect flips chunk 0 to inaccessible before failing.
        bool[] tailWritable = [true, true, true];
        slab.TrimCommitted(
            decommitOverride: (addr, len) => StackSlab.TryDecommitUnixRange(
                addr,
                (nuint)len,
                madvise: static (_, _, _) => 0,
                mprotect: (_, _, _) =>
                {
                    tailWritable[0] = false;
                    return -1;
                }),
            recommitOverride: (_, _) => false);

        int committedAfterUnrecoveredFail = slab.CommittedBytes;
        long pressureAfterUnrecoveredFail = slab.ReportedMemoryPressure;

        // Partial recommit through chunk 2 leaves pressure conservatively at deepTarget (4 chunks).
        int partialTarget = granularity * 2;
        Assert.That(slab.TryEnsureCommitted(partialTarget), Is.True);
        int committedAfterPartialRecommit = slab.CommittedBytes;
        long pressureAfterPartialRecommit = slab.ReportedMemoryPressure;

        // Next successful trim must decommit the FULL [retain, deepTarget) high-water range (3 chunks), not just 1 chunk,
        // before reducing pressure back to retain.
        nint recordedDecommitAddr = 0;
        int recordedDecommitLen = 0;
        slab.TrimCommitted(
            decommitOverride: (addr, len) =>
            {
                recordedDecommitAddr = addr;
                recordedDecommitLen = len;
                return true;
            });

        int committedAfterSecondTrim = slab.CommittedBytes;
        long pressureAfterSecondTrim = slab.ReportedMemoryPressure;

        // When recovery confirms the full tail is writable again, CommittedBytes is restored immediately.
        Assert.That(slab.TryEnsureCommitted(deepTarget), Is.True);
        tailWritable[0] = true;
        tailWritable[1] = true;
        tailWritable[2] = true;
        slab.TrimCommitted(
            decommitOverride: (addr, len) => StackSlab.TryDecommitUnixRange(
                addr,
                (nuint)len,
                madvise: static (_, _, _) => 0,
                mprotect: (_, _, _) =>
                {
                    tailWritable[0] = false;
                    return -1;
                }),
            recommitOverride: (_, _) =>
            {
                tailWritable[0] = true;
                tailWritable[1] = true;
                tailWritable[2] = true;
                return true;
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(committedAfterUnrecoveredFail, Is.EqualTo(retain),
                "unrecovered partial mprotect failure must keep CommittedBytes at retain so callers must recommit");
            Assert.That(pressureAfterUnrecoveredFail, Is.EqualTo(deepTarget),
                "unrecovered failure must conservatively keep pressure accounting");
            Assert.That(committedAfterPartialRecommit, Is.EqualTo(partialTarget));
            Assert.That(pressureAfterPartialRecommit, Is.EqualTo(deepTarget),
                "partial recommit within conservatively retained pressure must not double-count GC pressure");
            Assert.That(recordedDecommitAddr, Is.EqualTo(slab.BaseAddress + retain));
            Assert.That(recordedDecommitLen, Is.EqualTo(deepTarget - retain),
                "second trim must decommit through the full reported high-water mark before dropping pressure");
            Assert.That(committedAfterSecondTrim, Is.EqualTo(retain));
            Assert.That(pressureAfterSecondTrim, Is.EqualTo(retain));
            Assert.That(slab.CommittedBytes, Is.EqualTo(deepTarget),
                "confirmed writable recovery restores CommittedBytes");
            Assert.That(tailWritable, Is.All.True);
        }
    }

    [Test]
    public void Retire_oversized_thread_slab_unmaps_and_preserves_state_on_failure()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        bool retiredOnInjectedFailure = true;
        bool currentSlabPreservedAfterFail = false;
        bool needsRetirementAfterFail = false;
        long pressureAfterInjectedFail = -1;
        nint baseAddressAfterInjectedFail = 0;
        bool retiredAfterRetry = false;
        bool nativeReleaseCalledForOldBase = false;
        bool currentSlabNullAfterRetire = false;
        nint oldBaseAddress = 0;
        nint oldReservationBase = 0;
        int oldTotalReservedBytes = 0;
        nint newBaseAddress = 0;
        int oldCommittedAfterRetire = -1;
        long oldPressureAfterRetire = -1;
        Exception? workerError = null;

        Thread worker = new(() =>
        {
            try
            {
                int deepTarget = StackSlab.DefaultRetainCommittedBytes + StackSlab.DefaultCommitGranularity;
                StackSlab slab = StackSlab.TryAcquire() ?? throw new InvalidOperationException("Failed to acquire slab.");
                if (!slab.TryEnsureCommitted(deepTarget))
                {
                    throw new InvalidOperationException("Failed to commit oversized tail.");
                }

                oldBaseAddress = slab.BaseAddress;
                oldReservationBase = slab.ReservationBaseAddress;
                oldTotalReservedBytes = slab.TotalReservedBytes;
                slab.GetWritableSlotSpan(StackSlab.DefaultRetainCommittedBytes, StackSlab.DefaultCommitGranularity)[0] = 0x7E;

                // Inject a single native release failure: ownership, base address, and GC pressure must stay intact.
                retiredOnInjectedFailure = slab.TryRetireThreadSlab(releaseOverride: static (_, _) => false);
                currentSlabPreservedAfterFail = ReferenceEquals(StackSlab.CurrentThreadSlab, slab);
                needsRetirementAfterFail = slab.NeedsRetirement;
                pressureAfterInjectedFail = slab.ReportedMemoryPressure;
                baseAddressAfterInjectedFail = slab.BaseAddress;

                // Retry with real native unmap: succeeds, releases the exact reservation, clears ownership, and removes pressure.
                retiredAfterRetry = slab.TryRetireThreadSlab(releaseOverride: (addr, len) =>
                {
                    bool released = StackSlab.TryReleaseReservationNative(addr, len);
                    if (released && addr == oldReservationBase && len == oldTotalReservedBytes)
                    {
                        nativeReleaseCalledForOldBase = true;
                    }

                    return released;
                });
                currentSlabNullAfterRetire = StackSlab.CurrentThreadSlab is null;
                oldCommittedAfterRetire = slab.CommittedBytes;
                oldPressureAfterRetire = slab.ReportedMemoryPressure;

                StackSlab fresh = StackSlab.TryAcquire() ?? throw new InvalidOperationException("Failed to acquire replacement slab.");
                newBaseAddress = fresh.BaseAddress;
                fresh.ReleaseTransaction();
            }
            catch (Exception ex)
            {
                workerError = ex;
            }
        })
        { IsBackground = true };

        worker.Start();
        worker.Join();

        int expectedDeepTarget = StackSlab.DefaultRetainCommittedBytes + StackSlab.DefaultCommitGranularity;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(workerError, Is.Null);
            Assert.That(retiredOnInjectedFailure, Is.False, "failed native unmap must report failure");
            Assert.That(currentSlabPreservedAfterFail, Is.True, "failed unmap must retain thread ownership for retry");
            Assert.That(needsRetirementAfterFail, Is.True);
            Assert.That(baseAddressAfterInjectedFail, Is.EqualTo(oldBaseAddress));
            Assert.That(pressureAfterInjectedFail, Is.EqualTo(expectedDeepTarget),
                "failed unmap must not subtract GC memory pressure prematurely");
            Assert.That(retiredAfterRetry, Is.True);
            Assert.That(nativeReleaseCalledForOldBase, Is.True, "retry must release the original virtual reservation");
            Assert.That(currentSlabNullAfterRetire, Is.True);
            Assert.That(oldCommittedAfterRetire, Is.Zero);
            Assert.That(oldPressureAfterRetire, Is.Zero);
            Assert.That(newBaseAddress, Is.Not.EqualTo(nint.Zero));
        }
    }

    [Test]
    public void Sequential_two_thread_handoff_preserves_retained_top_level_words_and_detaches_prior_slab([Values] bool holdSecondThreadSlabBusy)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address pushTwo = TestItem.AddressE;
        Address overwrite = TestItem.AddressF;
        DeployContract(pushTwo, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0x2222)
            .Op(Instruction.STOP)
            .Done);
        DeployContract(overwrite, Prepare.EvmCode
            .PushData((UInt256)0xDEAD)
            .PushData((UInt256)0xBEEF)
            .Op(Instruction.STOP)
            .Done);

        CodeInfo codePush = CodeInfoRepository.GetCachedCodeInfo(pushTwo, false, Spec, out _);
        CodeInfo codeOverwrite = CodeInfoRepository.GetCachedCodeInfo(overwrite, false, Spec, out _);

        using ExecutionEnvironment envA = ExecutionEnvironment.Rent(codePush, pushTwo, TestItem.AddressA, pushTwo, 0, 0, default);
        using VmState<EthereumGasPolicy> topLevel = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envA, new StackAccessTracker(), TestState.TakeSnapshot());

        // Thread A executes topLevel; ReleaseStackSlab materializes live words into DataStack and detaches Thread A's slab.
        using ManualResetEventSlim threadADoneFirst = new(false);
        using ManualResetEventSlim allowThreadASecondTx = new(false);
        bool materializedOnThreadA = false;
        Exception? threadAError = null;
        Thread threadA = new(() =>
        {
            try
            {
                using VirtualMachine<EthereumGasPolicy> vmA = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
                PrepareMachineContexts(vmA);
                TransactionSubstate sub1 = vmA.ExecuteTransaction<OffFlag>(topLevel, TestState, NullTxTracer.Instance);
                if (sub1.IsError || sub1.ShouldRevert)
                {
                    throw new InvalidOperationException("Thread A first transaction failed.");
                }

                materializedOnThreadA = !topLevel.IsSlabBacked && topLevel.DataStack is not null;
                threadADoneFirst.Set();

                allowThreadASecondTx.Wait();

                // Thread A now runs a second transaction, overwriting Thread A's slab offset 0.
                using ExecutionEnvironment envOver = ExecutionEnvironment.Rent(codeOverwrite, overwrite, TestItem.AddressA, overwrite, 0, 0, default);
                using VmState<EthereumGasPolicy> other = VmState<EthereumGasPolicy>.RentTopLevel(
                    EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envOver, new StackAccessTracker(), TestState.TakeSnapshot());
                TransactionSubstate sub2 = vmA.ExecuteTransaction<OffFlag>(other, TestState, NullTxTracer.Instance);
                if (sub2.IsError || sub2.ShouldRevert)
                {
                    throw new InvalidOperationException("Thread A second transaction failed.");
                }
            }
            catch (Exception ex)
            {
                threadAError = ex;
                threadADoneFirst.Set();
            }
        })
        { IsBackground = true };

        UInt256 word0OnB = default;
        UInt256 word1OnB = default;
        int headAfterB = -1;
        Exception? threadBError = null;
        Thread threadB = new(() =>
        {
            StackSlab? heldBusy = null;
            try
            {
                if (holdSecondThreadSlabBusy)
                {
                    heldBusy = StackSlab.TryAcquire();
                }

                using VirtualMachine<EthereumGasPolicy> vmB = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
                PrepareMachineContexts(vmB);
                topLevel.ProgramCounter = 0;
                TransactionSubstate subB = vmB.ExecuteTransaction<OffFlag>(topLevel, TestState, NullTxTracer.Instance);
                if (subB.IsError || subB.ShouldRevert)
                {
                    throw new InvalidOperationException("Thread B transaction failed.");
                }

                headAfterB = topLevel.DataStackHead;
                Memory<byte> snapshot = topLevel.MemoryStacks(topLevel.DataStackHead);
                word0OnB = ReadSlabWord(snapshot.Span, 0);
                word1OnB = ReadSlabWord(snapshot.Span, 1);
            }
            catch (Exception ex)
            {
                threadBError = ex;
            }
            finally
            {
                heldBusy?.ReleaseTransaction();
            }
        })
        { IsBackground = true };

        bool threadBStarted = false;
        threadA.Start();
        try
        {
            Assert.That(threadADoneFirst.Wait(TimeSpan.FromSeconds(5)), Is.True);

            // Hand the undisposed topLevel (still carrying DataStackHead == 2) sequentially to Thread B.
            threadB.Start();
            threadBStarted = true;
            threadB.Join();
        }
        finally
        {
            // Always release and join workers before disposing events and topLevel.
            allowThreadASecondTx.Set();
            if (threadBStarted)
            {
                threadB.Join();
            }

            threadA.Join();
        }

        Memory<byte> finalSnapshot = topLevel.MemoryStacks(topLevel.DataStackHead);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(threadAError, Is.Null);
            Assert.That(threadBError, Is.Null);
            Assert.That(materializedOnThreadA, Is.True);
            Assert.That(headAfterB, Is.EqualTo(4), "Thread B must keep Thread A's 2 words and push 2 more");
            Assert.That(word0OnB, Is.EqualTo((UInt256)0x1111));
            Assert.That(word1OnB, Is.EqualTo((UInt256)0x2222));
            Assert.That(ReadSlabWord(finalSnapshot.Span, 0), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(finalSnapshot.Span, 1), Is.EqualTo((UInt256)0x2222));
            Assert.That(ReadSlabWord(finalSnapshot.Span, 2), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(finalSnapshot.Span, 3), Is.EqualTo((UInt256)0x2222));
        }
    }

    [Test]
    public void Empty_top_level_continuation_handoff_resumes_cleanly_on_fresh_and_busy_slabs([Values] bool holdSecondThreadSlabBusy)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Child contract simply stops; parent checks storage slot 0:
        // - Run 1 (slot 0 == 0): SSTORE(0, 1); CALL(child); POP; STOP -> sets IsContinuation = true and ends with DataStackHead == 0.
        // - Run 2 (slot 0 == 1): PUSH2 0xCAFE; STOP -> resumes via RestoreStack and pushes onto the fresh/busy thread's backing.
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, Prepare.EvmCode.Op(Instruction.STOP).Done);

        List<byte> parentCode = [];
        // SLOAD(0)
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.SLOAD);
        // JUMPI to secondRun
        parentCode.Add((byte)Instruction.PUSH2);
        int secondRunPatch = parentCode.Count;
        parentCode.Add(0);
        parentCode.Add(0);
        parentCode.Add((byte)Instruction.JUMPI);

        // Run 1: SSTORE(0, 1)
        PushUint(parentCode, 1);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.SSTORE);
        // CALL(gas=50000, to=childAddr, value=0, inOffset=0, inSize=0, outOffset=0, outSize=0)
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 50_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.POP); // consume call result so DataStackHead == 0
        parentCode.Add((byte)Instruction.STOP);

        int secondRunOffset = parentCode.Count;
        parentCode[secondRunPatch] = (byte)(secondRunOffset >> 8);
        parentCode[secondRunPatch + 1] = (byte)secondRunOffset;
        parentCode.Add((byte)Instruction.JUMPDEST);
        PushUint(parentCode, 0xCAFE);
        parentCode.Add((byte)Instruction.STOP);

        DeployContract(parentAddr, parentCode.ToArray());
        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);

        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> topLevel = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool isContinuationAfterA = false;
        int headAfterA = -1;
        bool detachedAfterA = false;
        Exception? threadAError = null;
        Thread threadA = new(() =>
        {
            try
            {
                using VirtualMachine<EthereumGasPolicy> vmA = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
                PrepareMachineContexts(vmA);
                TransactionSubstate sub1 = vmA.ExecuteTransaction<OffFlag>(topLevel, TestState, NullTxTracer.Instance);
                if (sub1.IsError || sub1.ShouldRevert)
                {
                    throw new InvalidOperationException("Thread A execution failed.");
                }

                isContinuationAfterA = topLevel.IsContinuation;
                headAfterA = topLevel.DataStackHead;
                detachedAfterA = !topLevel.IsSlabBacked && topLevel.DataStack is null;
            }
            catch (Exception ex)
            {
                threadAError = ex;
            }
        })
        { IsBackground = true };

        threadA.Start();
        threadA.Join();

        int headAfterB = -1;
        UInt256 wordAfterB = default;
        Exception? threadBError = null;
        Thread threadB = new(() =>
        {
            StackSlab? heldBusy = null;
            try
            {
                if (holdSecondThreadSlabBusy)
                {
                    heldBusy = StackSlab.TryAcquire();
                }

                using VirtualMachine<EthereumGasPolicy> vmB = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
                PrepareMachineContexts(vmB);
                topLevel.ProgramCounter = 0;
                TransactionSubstate sub2 = vmB.ExecuteTransaction<OffFlag>(topLevel, TestState, NullTxTracer.Instance);
                if (sub2.IsError || sub2.ShouldRevert)
                {
                    throw new InvalidOperationException("Thread B continuation execution failed.");
                }

                headAfterB = topLevel.DataStackHead;
                wordAfterB = ReadSlabWord(topLevel.MemoryStacks(1).Span, 0);
            }
            catch (Exception ex)
            {
                threadBError = ex;
            }
            finally
            {
                heldBusy?.ReleaseTransaction();
            }
        })
        { IsBackground = true };

        threadB.Start();
        threadB.Join();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(threadAError, Is.Null);
            Assert.That(threadBError, Is.Null);
            Assert.That(isContinuationAfterA, Is.True);
            Assert.That(headAfterA, Is.Zero);
            Assert.That(detachedAfterA, Is.True, "empty top-level frame detaches its slab on completion");
            Assert.That(headAfterB, Is.EqualTo(1));
            Assert.That(wordAfterB, Is.EqualTo((UInt256)0xCAFE),
                "reused empty top-level continuation must establish writable backing before RestoreStack");
        }
    }

    [Test]
    public void MemoryStacks_short_backing_array_throws_before_copying()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Dispose a frame carrying a short caller-supplied DataStack without clearing the field:
        // InitializeStacks, RestoreStack, and MemoryStacks must reject it before dispatch/copying, and
        // Dispose must not return caller-supplied arrays into StackPool.
        using (ExecutionEnvironment env = ExecutionEnvironment.Rent(CodeInfo.Empty, TestItem.AddressA, TestItem.AddressA, TestItem.AddressA, 0, 0, default))
        using (VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot()))
        {
            frame.DataStack = new byte[EvmStack.WordSize];
            using (Assert.EnterMultipleScope())
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => frame.MemoryStacks(2));
                Assert.Throws<ArgumentOutOfRangeException>(() => frame.InitializeStacks(default, out _));
                frame.IsContinuation = true;
                Assert.Throws<ArgumentOutOfRangeException>(() => frame.RestoreStack<OffFlag>(null, default, out _));
            }
        }

        // Subsequent retained-frame materialization on the same thread must rent a valid full-size StackPool array
        // and preserve live words without throwing or writing out of bounds.
        Address pushTwo = TestItem.AddressE;
        Address overwrite = TestItem.AddressF;
        DeployContract(pushTwo, Prepare.EvmCode
            .PushData((UInt256)0x1234)
            .PushData((UInt256)0x5678)
            .Op(Instruction.STOP)
            .Done);
        DeployContract(overwrite, Prepare.EvmCode
            .PushData((UInt256)0xABCD)
            .Op(Instruction.STOP)
            .Done);

        PrepareMachineContexts(Machine);
        CodeInfo codePush = CodeInfoRepository.GetCachedCodeInfo(pushTwo, false, Spec, out _);
        CodeInfo codeOverwrite = CodeInfoRepository.GetCachedCodeInfo(overwrite, false, Spec, out _);

        using ExecutionEnvironment env1 = ExecutionEnvironment.Rent(codePush, pushTwo, TestItem.AddressA, pushTwo, 0, 0, default);
        using VmState<EthereumGasPolicy> top1 = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env1, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate sub1 = Machine.ExecuteTransaction<OffFlag>(top1, TestState, NullTxTracer.Instance);

        using ExecutionEnvironment env2 = ExecutionEnvironment.Rent(codeOverwrite, overwrite, TestItem.AddressA, overwrite, 0, 0, default);
        using VmState<EthereumGasPolicy> top2 = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env2, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate sub2 = Machine.ExecuteTransaction<OffFlag>(top2, TestState, NullTxTracer.Instance);

        Memory<byte> materialized = top1.MemoryStacks(2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sub1.IsError || sub1.ShouldRevert, Is.False);
            Assert.That(sub2.IsError || sub2.ShouldRevert, Is.False);
            Assert.That(top1.DataStack, Is.Not.Null);
            Assert.That(top1.DataStack!.Length, Is.GreaterThanOrEqualTo(StackPool.StackLength));
            Assert.That(ReadSlabWord(materialized.Span, 0), Is.EqualTo((UInt256)0x1234));
            Assert.That(ReadSlabWord(materialized.Span, 1), Is.EqualTo((UInt256)0x5678));
        }
    }

    [Test]
    public void MemoryStacks_on_suspended_parent_does_not_leak_child_stack_words()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Parent leaves 1 live word (0x1111) on the slab at offset 0 when calling child; child pushes 0x9999 at
        // offset 32 (parent's NextChildSlabOffset), calls an empty grandchild so an action callback runs while
        // parent (depth 0) and child (depth 1) are both slab-backed and live, then returns its live word 0x9999.
        Address grandchildAddr = new("0x0000000000000000000000000000000000000066");
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(grandchildAddr, Prepare.EvmCode.Op(Instruction.STOP).Done);

        List<byte> childCode = [];
        PushUint(childCode, 0x9999); // stays live at child's stack[0] (offset 32) across grandchild CALL
        PushUint(childCode, 0);
        PushUint(childCode, 0);
        PushUint(childCode, 0);
        PushUint(childCode, 0);
        PushUint(childCode, 0);
        childCode.Add((byte)Instruction.PUSH20);
        childCode.AddRange(grandchildAddr.Bytes);
        PushUint(childCode, 20_000);
        childCode.Add((byte)Instruction.CALL);
        childCode.Add((byte)Instruction.POP); // pop call success, leaving 0x9999 on top
        PushUint(childCode, 0);
        childCode.Add((byte)Instruction.MSTORE);
        PushUint(childCode, 32);
        PushUint(childCode, 0);
        childCode.Add((byte)Instruction.RETURN);
        DeployContract(childAddr, childCode.ToArray());

        List<byte> parentCode = [];
        PushUint(parentCode, 0x1111); // stays on parent stack (DataStackHead == 1 during child execution)
        PushUint(parentCode, 32); // retSize
        PushUint(parentCode, 0);  // retOffset
        PushUint(parentCode, 0);  // argsSize
        PushUint(parentCode, 0);  // argsOffset
        PushUint(parentCode, 0);  // value
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 50_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.POP);
        // Return child's returned 32 bytes from parent memory[0..32]
        PushUint(parentCode, 32);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.RETURN);
        DeployContract(parentAddr, parentCode.ToArray());

        PrepareMachineContexts(Machine);
        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parent = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        // Poison a pooled stack so any unzeroed widened slot during public materialization would stand out.
        byte[] dirtyPool = StackPool.RentStacks();
        dirtyPool.AsSpan().Fill(0xCC);
        StackPool.ReturnStacks(dirtyPool);

        // Capture parent.MemoryStacks(2) AND exercise public parent.InitializeStacks(...) while child has 0x9999 live
        // at offset 32 on the slab, even if caller mutates parent.DataStackHead after suspension.
        Memory<byte> parentSnapshotAfterInit = default;
        UInt256 poppedWidenedWordFromPublicStack = UInt256.MaxValue;
        UInt256 poppedSavedWordFromPublicStack = default;
        // Separately exercise MemoryStacks(2) directly on a still-slab-backed suspended parent with widened DataStackHead.
        using ExecutionEnvironment envMem = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parentMem = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envMem, new StackAccessTracker(), TestState.TakeSnapshot());
        bool memParentWasSlabBacked = false;
        bool memCaptured = false;
        Memory<byte> parentMemoryStacksWhileSlab = default;
        using HookedVirtualMachine vmMem = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (!memCaptured && state.Env.CallDepth == 2)
            {
                memCaptured = true;
                memParentWasSlabBacked = parentMem.IsSlabBacked;
                int savedHead = parentMem.DataStackHead;
                parentMem.DataStackHead = 2;
                parentMemoryStacksWhileSlab = parentMem.MemoryStacks(2).ToArray();
                parentMem.DataStackHead = savedHead;
            }
        });
        PrepareMachineContexts(vmMem);
        TransactionSubstate subMem = vmMem.ExecuteTransaction<OffFlag>(parentMem, TestState, NullTxTracer.Instance);

        // Separately exercise InitializeStacks directly on a still-slab-backed suspended parent with widened DataStackHead.
        bool parentWasSlabBacked = false;
        bool childWasSlabBacked = false;
        bool childStillSlabBackedAfterParentWrite = false;
        bool parentDetachedAfterInit = false;
        bool captured = false;
        using HookedVirtualMachine vm1 = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (vm, state) =>
        {
            if (!captured && state.Env.CallDepth == 2)
            {
                captured = true;
                VmState<EthereumGasPolicy> child = vm.FrameCache[1]!;
                parentWasSlabBacked = parent.IsSlabBacked;
                childWasSlabBacked = child.IsSlabBacked;

                // Mutating the public DataStackHead field while suspended must not widen the frozen physical boundary.
                int savedHead = parent.DataStackHead;
                parent.DataStackHead = 2;

                // Public parent.InitializeStacks while suspended (outside dispatch) materializes parent
                // off-slab clamped to the frozen boundary with unused tail zeroed, without corrupting child's live slab slot.
                parent.InitializeStacks(default, out EvmStack parentWritable);
                parentWritable.PopUInt256(out poppedWidenedWordFromPublicStack);
                parentWritable.PopUInt256(out poppedSavedWordFromPublicStack);
                parentSnapshotAfterInit = parent.MemoryStacks(2).ToArray();
                // Push into both slot 0 AND slot 1 (where child's live word 0x9999 sits on the slab) while child remains slab-backed.
                parentWritable.PushUInt32<OffFlag, OnFlag>(0x7777);
                parentWritable.PushUInt32<OffFlag, OnFlag>(0x8888);
                parent.DataStackHead = savedHead;
                parentDetachedAfterInit = !parent.IsSlabBacked && parent.DataStack is not null;
                childStillSlabBackedAfterParentWrite = child.IsSlabBacked;
            }
        });
        PrepareMachineContexts(vm1);
        TransactionSubstate sub = vm1.ExecuteTransaction<OffFlag>(parent, TestState, NullTxTracer.Instance);

        // Also test a slab-backed suspended parent whose DataStackHead stays widened through RestoreStack:
        // resuming must zero slot 1 rather than adopting the former child's live word (0x9999).
        Address parentWidenedResumeAddr = new("0x0000000000000000000000000000000000000077");
        List<byte> widenedResumeCode = [];
        PushUint(widenedResumeCode, 0x1111); // saved slot 0
        PushUint(widenedResumeCode, 0);
        PushUint(widenedResumeCode, 0);
        PushUint(widenedResumeCode, 0);
        PushUint(widenedResumeCode, 0);
        PushUint(widenedResumeCode, 0);
        widenedResumeCode.Add((byte)Instruction.PUSH20);
        widenedResumeCode.AddRange(childAddr.Bytes);
        PushUint(widenedResumeCode, 50_000);
        widenedResumeCode.Add((byte)Instruction.CALL);
        widenedResumeCode.Add((byte)Instruction.POP); // pop call success, leaving widened slot 1 on top!
        PushUint(widenedResumeCode, 0);
        widenedResumeCode.Add((byte)Instruction.MSTORE);
        PushUint(widenedResumeCode, 32);
        PushUint(widenedResumeCode, 0);
        widenedResumeCode.Add((byte)Instruction.RETURN);
        DeployContract(parentWidenedResumeAddr, widenedResumeCode.ToArray());

        CodeInfo codeWidenedResume = CodeInfoRepository.GetCachedCodeInfo(parentWidenedResumeAddr, false, Spec, out _);
        using ExecutionEnvironment env2 = ExecutionEnvironment.Rent(codeWidenedResume, parentWidenedResumeAddr, TestItem.AddressA, parentWidenedResumeAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parent2 = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env2, new StackAccessTracker(), TestState.TakeSnapshot());

        bool widenedDuringChild = false;
        bool parent2WasSlabBacked = false;
        using HookedVirtualMachine vm2 = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (!widenedDuringChild && state.Env.CallDepth == 2)
            {
                widenedDuringChild = true;
                parent2WasSlabBacked = parent2.IsSlabBacked;
                // Keep parent2 slab-backed and leave DataStackHead widened to 2 when child returns to RestoreStack.
                parent2.DataStackHead = 2;
            }
        });
        PrepareMachineContexts(vm2);
        TransactionSubstate sub2 = vm2.ExecuteTransaction<OffFlag>(parent2, TestState, NullTxTracer.Instance);

        // Also test exceptional unwind while parent3 is suspended with widened DataStackHead == 2:
        // MarkRetainedOnSlab must freeze _suspendedLiveWords (1), not widened DataStackHead (2), so child's 0x9999
        // never leaks either before or after forced materialization.
        using ExecutionEnvironment env3 = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parent3 = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env3, new StackAccessTracker(), TestState.TakeSnapshot());

        using HookedVirtualMachine vm3 = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (state.Env.CallDepth == 2)
            {
                parent3.DataStackHead = 2;
                throw new OperationCanceledException();
            }
        });
        PrepareMachineContexts(vm3);
        Assert.Throws<OperationCanceledException>(() => vm3.ExecuteTransaction<OffFlag>(parent3, TestState, NullTxTracer.Instance));

        Memory<byte> parent3BeforeForce = parent3.MemoryStacks(2);
        // Force parent3 to materialize by running another transaction on the same thread.
        TransactionSubstate forceMat = ExecuteContract(grandchildAddr, [], NullTxTracer.Instance);
        Memory<byte> parent3AfterForce = parent3.MemoryStacks(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(subMem.IsError || subMem.ShouldRevert, Is.False);
            Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
            Assert.That(sub2.IsError || sub2.ShouldRevert, Is.False);
            Assert.That(forceMat.IsError || forceMat.ShouldRevert, Is.False);
            Assert.That(memCaptured, Is.True);
            Assert.That(memParentWasSlabBacked, Is.True, "parentMem must be slab-backed when MemoryStacks is called");
            Assert.That(captured, Is.True);
            Assert.That(parentWasSlabBacked, Is.True, "parent must be slab-backed during suspended inspection");
            Assert.That(childWasSlabBacked, Is.True, "child must be slab-backed at parent's NextChildSlabOffset");
            Assert.That(childStillSlabBackedAfterParentWrite, Is.True,
                "child must stay slab-backed while parent writes into slot 1 so any slab overlap would corrupt child's return value");
            Assert.That(widenedDuringChild, Is.True);
            Assert.That(parent2WasSlabBacked, Is.True);
            Assert.That(ReadSlabWord(parentMemoryStacksWhileSlab.Span, 0), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(parentMemoryStacksWhileSlab.Span, 1), Is.EqualTo(UInt256.Zero),
                "MemoryStacks on a still-slab-backed suspended parent with widened DataStackHead must not leak child words");
            Assert.That(poppedWidenedWordFromPublicStack, Is.EqualTo(UInt256.Zero),
                "public writable stack on widened suspended parent must zero newly admitted slots instead of exposing dirty pool bytes");
            Assert.That(poppedSavedWordFromPublicStack, Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(parentSnapshotAfterInit.Span, 0), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(parentSnapshotAfterInit.Span, 1), Is.EqualTo(UInt256.Zero));
            Assert.That(parentDetachedAfterInit, Is.True,
                "owning-thread InitializeStacks on a suspended parent outside dispatch must materialize off-slab for write-through");
            Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x9999),
                "pushing onto suspended parent's InitializeStacks must not corrupt child's live stack word");
            Assert.That(new UInt256(sub2.Output.Span, isBigEndian: true), Is.EqualTo(UInt256.Zero),
                "resuming a slab-backed parent with widened DataStackHead must zero the newly admitted slot instead of reading the child's word");
            Assert.That(ReadSlabWord(parent3BeforeForce.Span, 0), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(parent3BeforeForce.Span, 1), Is.EqualTo(UInt256.Zero),
                "exceptional unwind while suspended must freeze _suspendedLiveWords instead of widened DataStackHead");
            Assert.That(ReadSlabWord(parent3AfterForce.Span, 0), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(parent3AfterForce.Span, 1), Is.EqualTo(UInt256.Zero),
                "subsequent transaction after suspended unwind must keep widened slot zeroed");
        }
    }

    [Test]
    public void MemoryStacks_matches_live_trace_stack_during_instruction_tracing([Values] bool useSlab)
    {
        if (useSlab && !StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address contractAddr = TestItem.AddressE;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1234)
            .PushData((UInt256)0x5678)
            .Op(Instruction.STOP)
            .Done);

        PrepareMachineContexts(Machine);
        CodeInfo code = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(code, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        StackSlab? heldBusy = useSlab ? null : StackSlab.TryAcquire();
        try
        {
            int observedComparisons = 0;
            bool allMatched = true;
            CallbackStackTracer tracer = new(stack =>
            {
                if (stack.Count > 0)
                {
                    observedComparisons++;
                    Memory<byte> snap = frame.MemoryStacks(stack.Count);
                    for (int i = 0; i < stack.Count; i++)
                    {
                        // TraceStack.PeekUInt256(0) is top of stack (index stack.Count - 1 in MemoryStacks).
                        UInt256 fromTrace = stack.PeekUInt256(stack.Count - 1 - i);
                        UInt256 fromSnapshot = ReadSlabWord(snap.Span, i);
                        if (fromTrace != fromSnapshot)
                        {
                            allMatched = false;
                        }
                    }
                }
            });

            TransactionSubstate sub = Machine.ExecuteTransaction<OnFlag>(frame, TestState, tracer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
                Assert.That(observedComparisons, Is.GreaterThanOrEqualTo(2));
                Assert.That(allMatched, Is.True,
                    "MemoryStacks during active instruction tracing must match TraceStack live words on both backings");
            }
        }
        finally
        {
            heldBusy?.ReleaseTransaction();
        }
    }

    [Test]
    public void Failed_release_handle_transfers_unmap_to_retry_queue_and_removes_pressure_once()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        StackSlab.DrainPendingUnmaps();

        int granularity = StackSlab.DefaultCommitGranularity;
        StackSlab slab = StackSlab.TryCreate(granularity * 2, granularity, granularity)!;
        Assert.That(slab.TryEnsureCommitted(granularity), Is.True);
        nint expectedReservationBase = slab.ReservationBaseAddress;
        int expectedTotalReservedBytes = slab.TotalReservedBytes;

        // Gate retries with plain volatile/interlocked state (no disposable wait handles) so background timer callbacks
        // cannot hit ObjectDisposedException during teardown.
        bool allowRetrySuccess = false;
        int failedAttempts = 0;
        int actualSuccessfulReleases = 0;
        StackSlab.ReleaseReservationOverride = (addr, len) =>
        {
            if (addr != expectedReservationBase || len != expectedTotalReservedBytes)
            {
                return StackSlab.TryReleaseReservationNative(addr, len);
            }

            if (!Volatile.Read(ref allowRetrySuccess))
            {
                Interlocked.Increment(ref failedAttempts);
                return false;
            }

            bool released = StackSlab.TryReleaseReservationNative(addr, len);
            if (released)
            {
                Interlocked.Increment(ref actualSuccessfulReleases);
            }

            return released;
        };

        bool timerFiredWhileGated;
        long pendingPressureWhileGated;
        long pendingPressureAfterForegroundFailure;
        bool autoDrained;
        int releasedAfterAutoDrain;
        try
        {
            // Warm the current thread's slab so surviving workers keep warm slabs while background retry drains the failure.
            StackSlab? warm = StackSlab.TryAcquire();
            warm?.ReleaseTransaction();

            // Dispose enters SlabHandle.ReleaseHandle() (attempt 1 fails -> queues entry and arms retry timer).
            ((IDisposable)slab).Dispose();

            // Wait until the scheduled timer actually fires at least once (attempt >= 2) while gated to fail.
            timerFiredWhileGated = SpinWait.SpinUntil(() => Volatile.Read(ref failedAttempts) >= 2, TimeSpan.FromSeconds(5));
            pendingPressureWhileGated = StackSlab.PendingUnmapPressure;

            // A failing foreground DrainPendingUnmaps must requeue the entry without losing tracked pressure.
            int foregroundResult = StackSlab.DrainPendingUnmaps(releaseOverride: (addr, len) =>
                addr != expectedReservationBase || len != expectedTotalReservedBytes
                    ? StackSlab.TryReleaseReservationNative(addr, len)
                    : false);
            Assert.That(foregroundResult, Is.Zero);
            pendingPressureAfterForegroundFailure = StackSlab.PendingUnmapPressure;

            // Open the gate so the real OS unmap runs on the scheduled background retry and increments actualSuccessfulReleases.
            Volatile.Write(ref allowRetrySuccess, true);
            autoDrained = SpinWait.SpinUntil(
                static () => StackSlab.PendingUnmapCount == 0 && StackSlab.PendingUnmapPressure == 0,
                TimeSpan.FromSeconds(5));
            releasedAfterAutoDrain = StackSlab.DrainPendingUnmaps();
        }
        finally
        {
            Volatile.Write(ref allowRetrySuccess, true);
            StackSlab.ReleaseReservationOverride = null;
            StackSlab.DrainPendingUnmaps();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timerFiredWhileGated, Is.True, "scheduled retry timer must fire while initial failures persist");
            Assert.That(Volatile.Read(ref failedAttempts), Is.GreaterThanOrEqualTo(2));
            Assert.That(pendingPressureWhileGated, Is.GreaterThanOrEqualTo(granularity),
                "failed ReleaseHandle and retries must keep GC pressure accounted until unmap succeeds");
            Assert.That(pendingPressureAfterForegroundFailure, Is.GreaterThanOrEqualTo(granularity),
                "failing foreground drain must requeue entry and keep tracked pressure intact");
            Assert.That(autoDrained, Is.True, "background retry must drain queued unmap even after foreground drain failure");
            Assert.That(Volatile.Read(ref actualSuccessfulReleases), Is.EqualTo(1),
                "native unmap must succeed exactly once on the scheduled background retry");
            Assert.That(releasedAfterAutoDrain, Is.Zero, "retry must remove the reservation and pressure exactly once");
            Assert.That(StackSlab.PendingUnmapCount, Is.Zero);
            Assert.That(StackSlab.PendingUnmapPressure, Is.Zero);
            Assert.That(slab.ReportedMemoryPressure, Is.Zero, "handle must transfer pressure ownership on ReleaseHandle failure");
        }
    }

    [Test]
    public void InitializeStacks_mid_instruction_during_tracing_preserves_parent_arithmetic_across_child_call([Values] bool holdSlabBusy)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Child returns 0x2222; parent pushes 0x1111, calls child, loads child's 0x2222, adds them, and returns sum.
        // Mid-instruction tracer mutates 0x1111 -> 0x5000 through public InitializeStacks: both normal and busy-slab
        // instruction-traced runs must observe the write-through mutation identically (0x5000 + 0x2222 == 0x7222).
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, Prepare.EvmCode
            .PushData((UInt256)0x2222)
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done);

        List<byte> parentCode = [];
        PushUint(parentCode, 0x1111); // live across child CALL
        PushUint(parentCode, 32);     // retSize
        PushUint(parentCode, 0);      // retOffset
        PushUint(parentCode, 0);      // argsSize
        PushUint(parentCode, 0);      // argsOffset
        PushUint(parentCode, 0);      // value
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 50_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.POP);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.MLOAD);
        parentCode.Add((byte)Instruction.ADD); // 0x1111 + 0x2222 == 0x3333 (untraced) or 0x5000 + 0x2222 == 0x7222 (mutated)
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.MSTORE);
        PushUint(parentCode, 32);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.RETURN);
        DeployContract(parentAddr, parentCode.ToArray());

        PrepareMachineContexts(Machine);
        TransactionSubstate untraced = ExecuteContract(parentAddr, [], NullTxTracer.Instance);

        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parent = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        StackSlab? heldBusy = holdSlabBusy ? StackSlab.TryAcquire() : null;
        try
        {
            bool calledMidInstruction = false;
            UInt256 poppedOriginal = default;
            CallbackStackTracer tracer = new(stack =>
            {
                if (!calledMidInstruction && Machine.VmState?.Env.CallDepth == 0 && stack.Count == 1)
                {
                    calledMidInstruction = true;
                    // Mutate slot 0 via public InitializeStacks mid-instruction (pop 0x1111, push 0x5000).
                    parent.DataStackHead = 1;
                    parent.InitializeStacks(default, out EvmStack writable);
                    writable.PopUInt256(out poppedOriginal);
                    writable.PushUInt32<OffFlag, OnFlag>(0x5000);
                }
            });
            TransactionSubstate traced = Machine.ExecuteTransaction<OnFlag>(parent, TestState, tracer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(untraced.IsError || untraced.ShouldRevert, Is.False);
                Assert.That(traced.IsError || traced.ShouldRevert, Is.False);
                Assert.That(calledMidInstruction, Is.True);
                Assert.That(poppedOriginal, Is.EqualTo((UInt256)0x1111));
                Assert.That(new UInt256(untraced.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x3333));
                Assert.That(new UInt256(traced.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x7222),
                    "mid-instruction writes via InitializeStacks during tracing must write through to live dispatch backing");
            }
        }
        finally
        {
            heldBusy?.ReleaseTransaction();
        }
    }

    [Test]
    public void Staged_cached_child_initialized_before_attachment_preserves_backing_identity()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        VmState<EthereumGasPolicy>?[] frameCache = new VmState<EthereumGasPolicy>?[4];
        using StackSlab slab = StackSlab.TryCreate(StackSlab.DefaultCommitGranularity * 2, StackSlab.DefaultCommitGranularity, StackSlab.DefaultCommitGranularity)!;
        ExecutionEnvironment env1 = ExecutionEnvironment.Rent(CodeInfo.Empty, TestItem.AddressA, TestItem.AddressA, TestItem.AddressA, 1, 0, default);

        byte[]? firstActivationArray;
        // First activation populates cached child's pool-owned DataStack and disposes it (keeping rental private in CachedDataStack).
        using (VmState<EthereumGasPolicy> first = VmState<EthereumGasPolicy>.RentFrame(
            frameCache, EthereumGasPolicy.FromULong(1_000_000), 0, 0, ExecutionType.CALL, false, false, env1, new StackAccessTracker(), TestState.TakeSnapshot()))
        {
            first.InitializeStacks(default, out _);
            firstActivationArray = first.DataStack;
            Assert.That(firstActivationArray, Is.Not.Null);
        }

        // Second activation reuses the same cached frame slot (depth 1): prior rental stays hidden from public DataStack until InitializeStacks publishes it.
        ExecutionEnvironment env2 = ExecutionEnvironment.Rent(CodeInfo.Empty, TestItem.AddressA, TestItem.AddressA, TestItem.AddressA, 1, 0, default);
        using VmState<EthereumGasPolicy> staged = VmState<EthereumGasPolicy>.RentFrame(
            frameCache, EthereumGasPolicy.FromULong(1_000_000), 0, 0, ExecutionType.CALL, false, false, env2, new StackAccessTracker(), TestState.TakeSnapshot());
        byte[]? publicBeforeInit = staged.DataStack;
        byte[]? cachedBeforeInit = staged.CachedDataStack;
        staged.InitializeStacks(default, out _);
        byte[]? exposedBeforeAttach = staged.DataStack;

        staged.AttachStackSlab(slab, 0);

        byte[] otherRental = StackPool.RentStacks();
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(publicBeforeInit, Is.Null,
                    "disposed cached child must keep prior activation's rental private so callbacks cannot capture it before attachment");
                Assert.That(cachedBeforeInit, Is.SameAs(firstActivationArray));
                Assert.That(exposedBeforeAttach, Is.SameAs(firstActivationArray),
                    "InitializeStacks on fallback cached child should reuse its private cached rental without pool churn");
                Assert.That(staged.DataStack, Is.SameAs(exposedBeforeAttach),
                    "AttachStackSlab must not return a pool-owned array that was already published during the current activation");
                Assert.That(staged.IsSlabBacked, Is.False);
                Assert.That(otherRental, Is.Not.SameAs(exposedBeforeAttach),
                    "AttachStackSlab must not have returned the published array to StackPool");
            }
        }
        finally
        {
            StackPool.ReturnStacks(otherRental);
            staged.Dispose();
            VmState<EthereumGasPolicy>.ReturnCachedStacks(frameCache);
        }
    }

    [Test]
    public void Concurrent_TryCommitUpTo_serializes_growth_and_pressure_accounting()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        int granularity = StackSlab.DefaultCommitGranularity;
        int smallTarget = granularity * 2;
        int largeTarget = granularity * 4;

        for (int round = 0; round < 8; round++)
        {
            using StackSlab slab = StackSlab.TryCreate(granularity * 6, granularity, granularity * 2)!;
            using Barrier startBarrier = new(2);
            bool smallBarrierOk = false;
            bool largeBarrierOk = false;
            bool smallOk = false;
            bool largeOk = false;
            Exception? errSmall = null;
            Exception? errLarge = null;

            Thread tSmall = new(() =>
            {
                try
                {
                    smallBarrierOk = startBarrier.SignalAndWait(TimeSpan.FromSeconds(5));
                    smallOk = slab.TryEnsureCommitted(smallTarget);
                }
                catch (Exception ex)
                {
                    errSmall = ex;
                }
            })
            { IsBackground = true };

            Thread tLarge = new(() =>
            {
                try
                {
                    largeBarrierOk = startBarrier.SignalAndWait(TimeSpan.FromSeconds(5));
                    largeOk = slab.TryEnsureCommitted(largeTarget);
                }
                catch (Exception ex)
                {
                    errLarge = ex;
                }
            })
            { IsBackground = true };

            tSmall.Start();
            tLarge.Start();
            tSmall.Join();
            tLarge.Join();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(errSmall, Is.Null);
                Assert.That(errLarge, Is.Null);
                Assert.That(smallBarrierOk, Is.True, $"round {round}: small worker must synchronize at start barrier");
                Assert.That(largeBarrierOk, Is.True, $"round {round}: large worker must synchronize at start barrier");
                Assert.That(smallOk, Is.True);
                Assert.That(largeOk, Is.True);
                Assert.That(slab.CommittedBytes, Is.EqualTo(largeTarget),
                    $"round {round}: concurrent commits must never regress CommittedBytes");
                Assert.That(slab.ReportedMemoryPressure, Is.EqualTo(largeTarget),
                    $"round {round}: concurrent commits must never double-count GC memory pressure");
            }
        }
    }

    [Test]
    public void Public_InitializeStacks_does_not_alias_subsequent_transaction_on_slab()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address helperAddr = new("0x00000000000000000000000000000000000000A3");
        Address contractA = TestItem.AddressE;
        Address contractB = TestItem.AddressF;
        DeployContract(helperAddr, Prepare.EvmCode.Op(Instruction.STOP).Done);

        List<byte> codeABytes = [];
        PushUint(codeABytes, 0x1111);
        PushUint(codeABytes, 0x2222);
        PushUint(codeABytes, 0);
        PushUint(codeABytes, 0);
        PushUint(codeABytes, 0);
        PushUint(codeABytes, 0);
        PushUint(codeABytes, 0);
        codeABytes.Add((byte)Instruction.PUSH20);
        codeABytes.AddRange(helperAddr.Bytes);
        PushUint(codeABytes, 20_000);
        codeABytes.Add((byte)Instruction.CALL);
        codeABytes.Add((byte)Instruction.POP);
        codeABytes.Add((byte)Instruction.STOP);
        DeployContract(contractA, codeABytes.ToArray());

        DeployContract(contractB, Prepare.EvmCode
            .PushData((UInt256)0xDEAD)
            .PushData((UInt256)0xBEEF)
            .Op(Instruction.STOP)
            .Done);

        CodeInfo codeA = CodeInfoRepository.GetCachedCodeInfo(contractA, false, Spec, out _);
        CodeInfo codeB = CodeInfoRepository.GetCachedCodeInfo(contractB, false, Spec, out _);

        using ExecutionEnvironment envA = ExecutionEnvironment.Rent(codeA, contractA, TestItem.AddressA, contractA, 0, 0, default);
        using VmState<EthereumGasPolicy> topA = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envA, new StackAccessTracker(), TestState.TakeSnapshot());

        // Obtain a writable public EvmStack during tx 1, then run tx 2 on the same thread and verify no slab aliasing.
        UInt256 poppedFromHeldBeforeTx2 = default;
        bool capturedDuringTx1 = false;
        bool capturedWhileSlabBacked = false;

        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (!capturedDuringTx1 && state.IsTopLevel && state.IsContinuation)
            {
                capturedDuringTx1 = true;
                capturedWhileSlabBacked = topA.IsSlabBacked;
                topA.InitializeStacks(default, out EvmStack heldStack);
                heldStack.PopUInt256(out poppedFromHeldBeforeTx2);
            }
        });
        PrepareMachineContexts(vm);

        TransactionSubstate subA = vm.ExecuteTransaction<OffFlag>(topA, TestState, NullTxTracer.Instance);

        // Hold an EvmStack from topA across tx 2 overwriting slab offset 0.
        topA.InitializeStacks(default, out EvmStack stackAcrossTx2);
        using ExecutionEnvironment envB = ExecutionEnvironment.Rent(codeB, contractB, TestItem.AddressA, contractB, 0, 0, default);
        using VmState<EthereumGasPolicy> topB = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envB, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate subB = vm.ExecuteTransaction<OffFlag>(topB, TestState, NullTxTracer.Instance);

        stackAcrossTx2.PopUInt256(out UInt256 poppedFromHeldAfterTx2);
        stackAcrossTx2.PushUInt32<OffFlag, OnFlag>(0x7777);

        Memory<byte> snapB = topB.MemoryStacks(topB.DataStackHead);
        UInt256 tx2Word0 = ReadSlabWord(snapB.Span, 0);
        UInt256 tx2Word1 = ReadSlabWord(snapB.Span, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(subA.IsError || subA.ShouldRevert, Is.False);
            Assert.That(subB.IsError || subB.ShouldRevert, Is.False);
            Assert.That(capturedDuringTx1, Is.True);
            Assert.That(capturedWhileSlabBacked, Is.True, "topA must be slab-backed at capture time");
            Assert.That(poppedFromHeldBeforeTx2, Is.EqualTo((UInt256)0x2222));
            Assert.That(poppedFromHeldAfterTx2, Is.EqualTo((UInt256)0x2222),
                "held public EvmStack from tx 1 must not be overwritten by tx 2 on the slab");
            Assert.That(tx2Word0, Is.EqualTo((UInt256)0xDEAD),
                "writes to held public EvmStack from tx 1 must not corrupt tx 2's slab words");
            Assert.That(tx2Word1, Is.EqualTo((UInt256)0xBEEF));
        }
    }

    [Test]
    public void Frame_initialization_staging_empty_child_on_fresh_slab_commits_before_parent_restore()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Parent expects the child call's result (1) on top of its stack when resumed after FrameInitialization,
        // stores it at memory[0..32], and returns it.
        Address parentAddr = TestItem.AddressE;
        DeployContract(parentAddr, Prepare.EvmCode
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done);
        CodeInfo parentCode = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);

        UInt256 returnedWord = default;
        int committedAfterTx = 0;
        Exception? workerError = null;

        // Run on a dedicated thread so its ThreadStatic StackSlab starts completely fresh (0 committed bytes).
        Thread worker = new(() =>
        {
            try
            {
                using FrameInitStagingVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
                PrepareMachineContexts(vm);
                using ExecutionEnvironment env = ExecutionEnvironment.Rent(parentCode, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
                using VmState<EthereumGasPolicy> topLevel = VmState<EthereumGasPolicy>.RentTopLevel(
                    EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

                TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(topLevel, TestState, NullTxTracer.Instance);
                if (sub.IsError || sub.ShouldRevert)
                {
                    throw new InvalidOperationException("Parent execution failed after staged empty child.");
                }

                returnedWord = new UInt256(sub.Output.Span, isBigEndian: true);
                committedAfterTx = StackSlab.CurrentThreadSlab?.CommittedBytes ?? 0;
            }
            catch (Exception ex)
            {
                workerError = ex;
            }
        })
        { IsBackground = true };

        worker.Start();
        worker.Join();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(workerError, Is.Null);
            Assert.That(returnedWord, Is.EqualTo(UInt256.One),
                "resumed parent must commit writable slab storage in RestoreStack and receive child result");
            Assert.That(committedAfterTx, Is.GreaterThanOrEqualTo(StackSlab.DefaultCommitGranularity));
        }
    }

    [Test]
    public void Materialized_frame_rerun_on_busy_slab_reports_live_trace_operands()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address contractAddr = TestItem.AddressE;
        Address overwriteAddr = TestItem.AddressF;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1234)
            .PushData((UInt256)0x5678)
            .Op(Instruction.STOP)
            .Done);
        DeployContract(overwriteAddr, Prepare.EvmCode
            .PushData((UInt256)0xABCD)
            .Op(Instruction.STOP)
            .Done);

        PrepareMachineContexts(Machine);
        CodeInfo code = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        CodeInfo codeOverwrite = CodeInfoRepository.GetCachedCodeInfo(overwriteAddr, false, Spec, out _);

        using ExecutionEnvironment env = ExecutionEnvironment.Rent(code, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        // Run 1 leaves frame retained on slab; Run 2 forces materialization (DataStack != null, _stackSlab == null, _isRetainedOnSlab == true).
        TransactionSubstate sub1 = Machine.ExecuteTransaction<OffFlag>(frame, TestState, NullTxTracer.Instance);
        using (ExecutionEnvironment envOver = ExecutionEnvironment.Rent(codeOverwrite, overwriteAddr, TestItem.AddressA, overwriteAddr, 0, 0, default))
        using (VmState<EthereumGasPolicy> other = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envOver, new StackAccessTracker(), TestState.TakeSnapshot()))
        {
            _ = Machine.ExecuteTransaction<OffFlag>(other, TestState, NullTxTracer.Instance);
        }

        // Hold the thread slab busy so Run 3 executes on the fallback path without calling AttachStackSlab.
        StackSlab? heldBusy = StackSlab.TryAcquire();
        try
        {
            frame.ProgramCounter = 0;
            int observedBeyondSavedHead = 0;
            bool allMatched = true;
            CallbackStackTracer tracer = new(stack =>
            {
                if (stack.Count > 2)
                {
                    observedBeyondSavedHead++;
                    Memory<byte> snap = frame.MemoryStacks(stack.Count);
                    for (int i = 0; i < stack.Count; i++)
                    {
                        UInt256 fromTrace = stack.PeekUInt256(stack.Count - 1 - i);
                        UInt256 fromSnap = ReadSlabWord(snap.Span, i);
                        if (fromTrace != fromSnap)
                        {
                            allMatched = false;
                        }
                    }
                }
            });

            TransactionSubstate sub3 = Machine.ExecuteTransaction<OnFlag>(frame, TestState, tracer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sub1.IsError || sub1.ShouldRevert, Is.False);
                Assert.That(sub3.IsError || sub3.ShouldRevert, Is.False);
                Assert.That(observedBeyondSavedHead, Is.GreaterThanOrEqualTo(2));
                Assert.That(allMatched, Is.True,
                    "fallback rerun of materialized frame must clear completed-frame clamping so live pushed words are visible");
            }
        }
        finally
        {
            heldBusy?.ReleaseTransaction();
        }
    }

    [Test]
    public void Handoff_worker_teardown_waits_for_worker_exit_before_disposing_events()
    {
        using ManualResetEventSlim ready = new(false);
        using ManualResetEventSlim release = new(false);
        bool workerExited = false;
        Exception? workerError = null;

        Thread worker = new(() =>
        {
            try
            {
                release.Wait();
                ready.Set();
            }
            catch (Exception ex)
            {
                workerError = ex;
            }
            finally
            {
                Volatile.Write(ref workerExited, true);
            }
        })
        { IsBackground = true };

        bool waitTimedOut;
        worker.Start();
        try
        {
            // Controlled timeout: ready is not signaled until release is set in finally.
            waitTimedOut = !ready.Wait(TimeSpan.FromMilliseconds(20));
        }
        finally
        {
            release.Set();
            worker.Join();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waitTimedOut, Is.True);
            Assert.That(Volatile.Read(ref workerExited), Is.True, "worker must exit before ManualResetEventSlim disposal");
            Assert.That(workerError, Is.Null, "worker must not hit ObjectDisposedException during teardown");
        }
    }

    [Test]
    public void MemoryStacks_writes_through_on_managed_and_idle_slab([Values] bool useSlab)
    {
        if (useSlab && !StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        using StackSlab? slab = useSlab
            ? StackSlab.TryCreate(StackSlab.DefaultCommitGranularity * 2, StackSlab.DefaultCommitGranularity, StackSlab.DefaultCommitGranularity)
            : null;
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(CodeInfo.Empty, TestItem.AddressA, TestItem.AddressA, TestItem.AddressA, 0, 0, default);
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        if (slab is not null)
        {
            frame.AttachStackSlab(slab, 0);
        }

        frame.InitializeExecutionStacks<OffFlag>(null, default, out EvmStack stack);
        stack.PushUInt32<OffFlag, OnFlag>(0x112233);
        stack.PushUInt32<OffFlag, OnFlag>(0x445566);
        frame.DataStackHead = (int)stack.Head;
        frame.EndExecutionOnSlab();

        Memory<byte> first = frame.MemoryStacks(2);
        WriteSlabWord(first.Span, 0, (UInt256)0xAABBCC);
        Memory<byte> second = frame.MemoryStacks(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.IsSlabBacked, Is.False,
                "owning-thread MemoryStacks outside active dispatch must materialize off-slab so edits write through");
            Assert.That(ReadSlabWord(second.Span, 0), Is.EqualTo((UInt256)0xAABBCC),
                "writes through MemoryStacks().Span must update the frame's live stack");
            Assert.That(ReadSlabWord(second.Span, 1), Is.EqualTo((UInt256)0x445566));
        }
    }

    [Test]
    public void Public_memory_view_captured_during_execution_survives_subsequent_transaction()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address helperAddr = new("0x00000000000000000000000000000000000000A4");
        Address pushA = TestItem.AddressE;
        Address pushB = TestItem.AddressF;
        DeployContract(helperAddr, Prepare.EvmCode.Op(Instruction.STOP).Done);

        List<byte> codeABytes = [];
        PushUint(codeABytes, 0x1234);
        PushUint(codeABytes, 0x5678);
        PushUint(codeABytes, 0);
        PushUint(codeABytes, 0);
        PushUint(codeABytes, 0);
        PushUint(codeABytes, 0);
        PushUint(codeABytes, 0);
        codeABytes.Add((byte)Instruction.PUSH20);
        codeABytes.AddRange(helperAddr.Bytes);
        PushUint(codeABytes, 20_000);
        codeABytes.Add((byte)Instruction.CALL);
        codeABytes.Add((byte)Instruction.POP);
        codeABytes.Add((byte)Instruction.STOP);
        DeployContract(pushA, codeABytes.ToArray());

        DeployContract(pushB, Prepare.EvmCode
            .PushData((UInt256)0xDEAD)
            .PushData((UInt256)0xBEEF)
            .Op(Instruction.STOP)
            .Done);

        CodeInfo codeA = CodeInfoRepository.GetCachedCodeInfo(pushA, false, Spec, out _);
        CodeInfo codeB = CodeInfoRepository.GetCachedCodeInfo(pushB, false, Spec, out _);

        using ExecutionEnvironment envA = ExecutionEnvironment.Rent(codeA, pushA, TestItem.AddressA, pushA, 0, 0, default);
        using VmState<EthereumGasPolicy> topA = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envA, new StackAccessTracker(), TestState.TakeSnapshot());

        Memory<byte> capturedView = default;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (state.IsTopLevel && state.IsContinuation)
            {
                capturedView = topA.MemoryStacks(topA.DataStackHead);
            }
        });
        PrepareMachineContexts(vm);
        TransactionSubstate subA = vm.ExecuteTransaction<OffFlag>(topA, TestState, NullTxTracer.Instance);

        // Run a second transaction on the same thread while topA is still alive, overwriting slab offset 0.
        using ExecutionEnvironment envB = ExecutionEnvironment.Rent(codeB, pushB, TestItem.AddressA, pushB, 0, 0, default);
        using VmState<EthereumGasPolicy> topB = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envB, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate subB = vm.ExecuteTransaction<OffFlag>(topB, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(subA.IsError || subA.ShouldRevert, Is.False);
            Assert.That(subB.IsError || subB.ShouldRevert, Is.False);
            Assert.That(capturedView.Length, Is.EqualTo(2 * EvmStack.WordSize));
            Assert.That(ReadSlabWord(capturedView.Span, 0), Is.EqualTo((UInt256)0x1234),
                "public MemoryStacks view captured during execution must not alias the next transaction's slab");
            Assert.That(ReadSlabWord(capturedView.Span, 1), Is.EqualTo((UInt256)0x5678));
        }
    }

    [Test]
    public void Clean_exceptional_unwind_preserves_top_level_saved_stack_words()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        DeployContract(RecursiveContract, BuildRecursiveCheckContract(RecursiveContract, liveWordsPerFrame: 4));
        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(RecursiveContract, false, Spec, out _);
        byte[] input = ((UInt256)2).ToBigEndian();

        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, RecursiveContract, TestItem.AddressA, RecursiveContract, 0, 0, input);
        using VmState<EthereumGasPolicy> topLevel = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(30_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        // Cancel when depth 1 starts (after depth 0 saved its 5 live words: d=2 plus 2001..2004).
        using CancellationTokenSource cts = new();
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (state.Env.CallDepth == 1)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
        });
        PrepareMachineContexts(vm);
        Assert.Throws<OperationCanceledException>(() => vm.ExecuteTransaction<OffFlag>(topLevel, TestState, NullTxTracer.Instance));

        Memory<byte> topWords = topLevel.MemoryStacks(topLevel.DataStackHead);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(topLevel.DataStackHead, Is.EqualTo(5));
            Assert.That(ReadSlabWord(topWords.Span, 0), Is.EqualTo((UInt256)2));
            Assert.That(ReadSlabWord(topWords.Span, 1), Is.EqualTo((UInt256)2001));
            Assert.That(ReadSlabWord(topWords.Span, 4), Is.EqualTo((UInt256)2004));
            Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False);
        }
    }

    [Test]
    public void Throwing_dispose_during_unwind_detaches_surviving_ancestors_and_releases_slab()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        DeployContract(RecursiveContract, BuildRecursiveCheckContract(RecursiveContract, liveWordsPerFrame: 4));

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(RecursiveContract, false, Spec, out _);
        byte[] input = ((UInt256)3).ToBigEndian();
        StackAccessTracker sharedTracker = new();
        // Warm an account before snapshots so disposing sharedTracker causes depth-2's Restore() inside Dispose() to throw.
        sharedTracker.WarmUp(RecursiveContract);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, RecursiveContract, TestItem.AddressA, RecursiveContract, 0, 0, input);
        using VmState<EthereumGasPolicy> topLevel = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(30_000_000), ExecutionType.TRANSACTION, env, in sharedTracker, TestState.TakeSnapshot());

        // At depth 2 (with non-top-level depth-1 parent suspended on _stateStack), dispose the shared access tracker
        // and abort the transaction so depth-2's Dispose throws during UnwindActiveFrames before depth-1 is popped.
        VmState<EthereumGasPolicy>? capturedDepth1 = null;
        VmState<EthereumGasPolicy>? capturedDepth2 = null;
        bool triggered = false;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (m, state) =>
        {
            if (!triggered && state.Env.CallDepth == 2)
            {
                triggered = true;
                capturedDepth1 = m.FrameCache[1];
                capturedDepth2 = m.FrameCache[2];
                sharedTracker.Dispose();
                throw new OperationCanceledException();
            }
        });
        PrepareMachineContexts(vm);

        Assert.Throws<InvalidOperationException>(() => vm.ExecuteTransaction<OffFlag>(topLevel, TestState, NullTxTracer.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capturedDepth1, Is.Not.Null);
            Assert.That(capturedDepth2, Is.Not.Null);
            Assert.That(capturedDepth1!.IsSlabBacked, Is.False, "surviving suspended parent must be detached from slab before inspection");
            Assert.That(capturedDepth1.DataStackHead, Is.EqualTo(5));
            Assert.That(capturedDepth1.DataStack, Is.Not.Null, "surviving suspended parent's live words must be materialized on throwing unwind");
            Assert.That(capturedDepth2!.IsSlabBacked, Is.False, "throwing child frame must be detached from slab");
            Assert.That(topLevel.IsSlabBacked, Is.False, "top-level frame must be detached from slab before inspection");
            Assert.That(topLevel.DataStackHead, Is.EqualTo(5));
            Assert.That(topLevel.DataStack, Is.Not.Null, "top-level saved words must be materialized on throwing unwind");
            Assert.That(vm.FrameCache[1], Is.Null, "orphaned depth-1 frame slot must be cleared on throwing unwind");
            Assert.That(vm.FrameCache[2], Is.Null, "orphaned depth-2 frame slot must be cleared on throwing unwind");
            Assert.That(vm.ReturnData, Is.Null, "staged return data must be cleared on throwing unwind");
            Assert.That(StackSlab.CurrentThreadSlab, Is.Not.Null);
            Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False, "slab must be released even when frame Dispose throws");
        }

        Memory<byte> topWords = topLevel.MemoryStacks(topLevel.DataStackHead);
        Memory<byte> depth1Words = capturedDepth1!.MemoryStacks(capturedDepth1.DataStackHead);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlabWord(depth1Words.Span, 0), Is.EqualTo((UInt256)2), "surviving suspended parent's saved words must survive throwing unwind");
            Assert.That(ReadSlabWord(depth1Words.Span, 1), Is.EqualTo((UInt256)2001));
            Assert.That(ReadSlabWord(depth1Words.Span, 2), Is.EqualTo((UInt256)2002));
            Assert.That(ReadSlabWord(depth1Words.Span, 3), Is.EqualTo((UInt256)2003));
            Assert.That(ReadSlabWord(depth1Words.Span, 4), Is.EqualTo((UInt256)2004));
            Assert.That(ReadSlabWord(topWords.Span, 0), Is.EqualTo((UInt256)3), "top-level saved words must survive throwing unwind");
            Assert.That(ReadSlabWord(topWords.Span, 1), Is.EqualTo((UInt256)3001));
            Assert.That(ReadSlabWord(topWords.Span, 2), Is.EqualTo((UInt256)3002));
            Assert.That(ReadSlabWord(topWords.Span, 3), Is.EqualTo((UInt256)3003));
            Assert.That(ReadSlabWord(topWords.Span, 4), Is.EqualTo((UInt256)3004));
        }

        // Subsequent transaction on the same thread reuses the slab cleanly.
        TransactionSubstate next = ExecuteContract(RecursiveContract, ((UInt256)3).ToBigEndian(), NullTxTracer.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.IsError || next.ShouldRevert, Is.False);
            Assert.That(new UInt256(next.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(3, 4)));
        }
    }

    [Test]
    public void Exiting_thread_releases_its_stack_slab_for_gc_finalization()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        (bool acquired, bool committed, WeakReference? slabWeakRef, Exception? workerError) = RunOnShortLivedThreadAndCaptureSlabRef();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(workerError, Is.Null);
            Assert.That(acquired, Is.True);
            Assert.That(committed, Is.True);
            Assert.That(slabWeakRef, Is.Not.Null);
        }

        for (int attempt = 0; attempt < 10 && slabWeakRef!.IsAlive; attempt++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        Assert.That(slabWeakRef!.IsAlive, Is.False, "retired thread's StackSlab should be collected so SlabHandle releases the virtual reservation");
    }

    [Test]
    public void Action_only_tracer_InitializeStacks_edits_write_through_on_resumed_parent([Values] bool holdSlabBusy)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Parent calls child; on resume, child result (1) is pushed onto parent's stack, then ReportActionRemainingGas
        // runs BEFORE parent stores top-of-stack to memory and returns it. Editing top-of-stack (1 -> 0x4242) via
        // parent.InitializeStacks inside ReportActionRemainingGas must write through identically on normal and busy slabs.
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, Prepare.EvmCode.Op(Instruction.STOP).Done);

        List<byte> parentCode = [];
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 20_000);
        parentCode.Add((byte)Instruction.CALL); // leaves call result (1) on top of stack
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.MSTORE);
        PushUint(parentCode, 32);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.RETURN);
        DeployContract(parentAddr, parentCode.ToArray());

        PrepareMachineContexts(Machine);
        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parent = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        StackSlab? heldBusy = holdSlabBusy ? StackSlab.TryAcquire() : null;
        try
        {
            bool edited = false;
            ActionRemainingGasEditTracer tracer = new(() =>
            {
                if (!edited && parent.IsContinuation && parent.Env.CallDepth == 0)
                {
                    edited = true;
                    parent.DataStackHead = 1;
                    parent.InitializeStacks(default, out EvmStack writable);
                    writable.PopUInt256(out _);
                    writable.PushUInt32<OffFlag, OnFlag>(0x4242);
                }
            });

            TransactionSubstate sub = Machine.ExecuteTransaction<OffFlag>(parent, TestState, tracer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
                Assert.That(edited, Is.True);
                Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x4242),
                    "action-only tracer edits via InitializeStacks during live dispatch must write through");
            }
        }
        finally
        {
            heldBusy?.ReleaseTransaction();
        }
    }

    [Test]
    public void Resuming_managed_suspended_parent_preserves_writes_above_suspension_head()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Parent pre-initializes its own managed DataStack (never slab-backed), pushes 0x1111, and calls child.
        // While child runs, a hook pushes 0x7777 onto parent via InitializeStacks and raises parent.DataStackHead to 2.
        // When parent resumes, RestoreStack must NOT zero slot 1 on this private managed array: parent pops call result
        // and returns slot 1 (0x7777) intact.
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, Prepare.EvmCode.Op(Instruction.STOP).Done);

        List<byte> parentCode = [];
        PushUint(parentCode, 0x1111); // slot 0
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 20_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.POP); // pop call result, leaving slot 1 (0x7777) on top
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.MSTORE);
        PushUint(parentCode, 32);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.RETURN);
        DeployContract(parentAddr, parentCode.ToArray());

        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parent = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        // Pre-initialize parent onto managed backing before ExecuteTransaction starts.
        parent.InitializeStacks(codeParent.ExecutionCodeSpan, out _);

        bool pushedDuringChild = false;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (!pushedDuringChild && state.Env.CallDepth == 1)
            {
                pushedDuringChild = true;
                parent.InitializeStacks(default, out EvmStack managedStack);
                managedStack.PushUInt32<OffFlag, OnFlag>(0x7777);
                parent.DataStackHead = (int)managedStack.Head;
            }
        });
        PrepareMachineContexts(vm);
        TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(parent, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
            Assert.That(pushedDuringChild, Is.True);
            Assert.That(parent.IsSlabBacked, Is.False);
            Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x7777),
                "resuming a managed suspended parent must preserve valid writes above the suspension height");
        }
    }

    [Test]
    public void Frame_initialization_hook_InitializeStacks_edits_write_through_on_owning_thread()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Parent pushes 0x1111, calls child (which returns 0x2222), then adds stack[0] + child's 0x2222 and returns.
        // Inside TryExecuteFrameInitialization on the owning thread when parent resumes (IsContinuation),
        // the hook replaces 0x1111 with 0x5000 via InitializeStacks: parent must return 0x5000 + 0x2222 == 0x7222.
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, Prepare.EvmCode
            .PushData((UInt256)0x2222)
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done);

        List<byte> parentCode = [];
        PushUint(parentCode, 0x1111); // live across child CALL
        PushUint(parentCode, 32);     // retSize
        PushUint(parentCode, 0);      // retOffset
        PushUint(parentCode, 0);      // argsSize
        PushUint(parentCode, 0);      // argsOffset
        PushUint(parentCode, 0);      // value
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 50_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.POP);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.MLOAD);
        parentCode.Add((byte)Instruction.ADD); // 0x5000 + 0x2222 == 0x7222
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.MSTORE);
        PushUint(parentCode, 32);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.RETURN);
        DeployContract(parentAddr, parentCode.ToArray());

        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parent = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool editedInHook = false;
        bool wasSlabBackedBeforeEdit = false;
        UInt256 poppedOriginal = default;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (!editedInHook && state.IsTopLevel && state.IsContinuation)
            {
                editedInHook = true;
                wasSlabBackedBeforeEdit = state.IsSlabBacked;
                state.InitializeStacks(default, out EvmStack writable);
                writable.PopUInt256(out poppedOriginal);
                writable.PushUInt32<OffFlag, OnFlag>(0x5000);
            }
        });
        PrepareMachineContexts(vm);
        TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(parent, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
            Assert.That(editedInHook, Is.True);
            Assert.That(wasSlabBackedBeforeEdit, Is.True, "untraced parent should start slab-backed before hook edit");
            Assert.That(poppedOriginal, Is.EqualTo((UInt256)0x1111));
            Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x7222),
                "owning-thread InitializeStacks edits in TryExecuteFrameInitialization must write through to resumed bytecode");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool Acquired, bool Committed, WeakReference? WeakRef, Exception? Error) RunOnShortLivedThreadAndCaptureSlabRef()
    {
        bool acquired = false;
        bool committed = false;
        WeakReference? weakRef = null;
        Exception? error = null;

        Thread worker = new(() =>
        {
            try
            {
                StackSlab? slab = StackSlab.TryAcquire();
                acquired = slab is not null;
                if (slab is not null)
                {
                    committed = slab.TryEnsureCommitted(StackPool.StackLength);
                    slab.ReleaseTransaction();
                    weakRef = new WeakReference(slab);
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        { IsBackground = true };

        worker.Start();
        worker.Join();
        return (acquired, committed, weakRef, error);
    }

    private static UInt256 ReadSlabWord(ReadOnlySpan<byte> stackBytes, int wordIndex)
    {
        ReadOnlySpan<byte> slot = stackBytes.Slice(wordIndex * EvmStack.WordSize, EvmStack.WordSize);
        return EvmStack.ReadUInt256FromSlot(ref MemoryMarshal.GetReference(slot));
    }

    private static void WriteSlabWord(Span<byte> stackBytes, int wordIndex, UInt256 value)
    {
        Span<byte> slot = stackBytes.Slice(wordIndex * EvmStack.WordSize, EvmStack.WordSize);
        Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(slot), value);
    }

    private void DeployContract(Address address, byte[] code)
    {
        if (!TestState.AccountExists(address))
        {
            TestState.CreateAccount(address, UInt256.Zero);
        }
        TestState.InsertCode(address, code, Spec);
        TestState.Commit(Spec);
    }

    private TransactionSubstate ExecuteContract(Address target, byte[] input, ITxTracer tracer) =>
        ExecuteOnMachine(Machine, target, input, tracer);

    private void PrepareMachineContexts<TGasPolicy>(VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        BlockHeader header = Build.A.BlockHeader.WithNumber(BlockNumber).WithTimestamp(Timestamp).TestObject;
        vm.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        vm.SetTxExecutionContext(new TxExecutionContext(TestItem.AddressA, CodeInfoRepository, null, 0));
    }

    private TransactionSubstate ExecuteOnMachine(VirtualMachine<EthereumGasPolicy> vm, Address target, byte[] input, ITxTracer tracer)
    {
        PrepareMachineContexts(vm);
        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(target, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(
            codeInfo: codeInfo,
            executingAccount: target,
            caller: TestItem.AddressA,
            codeSource: target,
            callDepth: 0,
            value: 0,
            inputData: input);
        using VmState<EthereumGasPolicy> vmState = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(30_000_000),
            ExecutionType.TRANSACTION,
            env,
            new StackAccessTracker(),
            TestState.TakeSnapshot());

        return tracer.IsTracingInstructions
            ? vm.ExecuteTransaction<OnFlag>(vmState, TestState, tracer)
            : vm.ExecuteTransaction<OffFlag>(vmState, TestState, tracer);
    }

    private static void PushUint(List<byte> buf, uint value)
    {
        if (value == 0)
        {
            buf.Add((byte)Instruction.PUSH1);
            buf.Add(0);
        }
        else if (value <= 0xFF)
        {
            buf.Add((byte)Instruction.PUSH1);
            buf.Add((byte)value);
        }
        else if (value <= 0xFFFF)
        {
            buf.Add((byte)Instruction.PUSH2);
            buf.Add((byte)(value >> 8));
            buf.Add((byte)value);
        }
        else
        {
            buf.Add((byte)Instruction.PUSH4);
            buf.Add((byte)(value >> 24));
            buf.Add((byte)(value >> 16));
            buf.Add((byte)(value >> 8));
            buf.Add((byte)value);
        }
    }

    /// <summary>
    /// Builds a recursive contract that reads depth <c>d</c> from calldata[0..32].
    /// At <c>d == 0</c> it returns 0. Otherwise it pushes <paramref name="liveWordsPerFrame"/> unique words
    /// (<c>d * 1000 + i</c>) onto the stack, calls itself with <c>d - 1</c>, then sums the returned value with
    /// every pushed word to prove no child frame overwrote any ancestor's stack words.
    /// </summary>
    private static byte[] BuildRecursiveCheckContract(Address self, int liveWordsPerFrame)
    {
        List<byte> code = [];

        // Load d = calldataload(0)
        PushUint(code, 0);
        code.Add((byte)Instruction.CALLDATALOAD); // [d]
        code.Add((byte)Instruction.DUP1);         // [d, d]
        code.Add((byte)Instruction.ISZERO);       // [d, d == 0]

        // Placeholder PUSH2 <baseCaseOffset> + JUMPI
        code.Add((byte)Instruction.PUSH2);
        int jumpTargetPatch = code.Count;
        code.Add(0);
        code.Add(0);
        code.Add((byte)Instruction.JUMPI);

        // Push liveWordsPerFrame values: (d * 1000) + i for i = 1..liveWordsPerFrame, keeping d at stack[0].
        // Stack starts with [d].
        for (int i = 1; i <= liveWordsPerFrame; i++)
        {
            // Duplicate d from bottom? Simpler: compute d*1000+i from calldataload(0) so stack[0] is also preserved!
            PushUint(code, 0);
            code.Add((byte)Instruction.CALLDATALOAD);
            PushUint(code, 1000);
            code.Add((byte)Instruction.MUL);
            PushUint(code, (uint)i);
            code.Add((byte)Instruction.ADD);
        }

        // Prepare calldata for child: d - 1 at mem[0..32]
        PushUint(code, 1);
        PushUint(code, 0);
        code.Add((byte)Instruction.CALLDATALOAD);
        code.Add((byte)Instruction.SUB);
        PushUint(code, 0);
        code.Add((byte)Instruction.MSTORE);

        // CALL(gas=25_000_000, addr=self, value=0, argsOff=0, argsLen=32, retOff=32, retLen=32)
        PushUint(code, 32); // retLen
        PushUint(code, 32); // retOff
        PushUint(code, 32); // argsLen
        PushUint(code, 0);  // argsOff
        PushUint(code, 0);  // value
        code.Add((byte)Instruction.PUSH20);
        code.AddRange(self.Bytes);
        PushUint(code, 25_000_000);
        code.Add((byte)Instruction.CALL);
        code.Add((byte)Instruction.POP); // pop call success

        // Load child's returned sum from mem[32..64]
        PushUint(code, 32);
        code.Add((byte)Instruction.MLOAD);

        // Sum all liveWordsPerFrame words + original bottom d into the returned accumulator.
        for (int i = 0; i < liveWordsPerFrame + 1; i++)
        {
            code.Add((byte)Instruction.ADD);
        }

        // Return accumulator at mem[0..32]
        PushUint(code, 0);
        code.Add((byte)Instruction.MSTORE);
        PushUint(code, 32);
        PushUint(code, 0);
        code.Add((byte)Instruction.RETURN);

        // Base case: d == 0 -> return 0
        int baseCaseOffset = code.Count;
        code[jumpTargetPatch] = (byte)(baseCaseOffset >> 8);
        code[jumpTargetPatch + 1] = (byte)baseCaseOffset;

        code.Add((byte)Instruction.JUMPDEST);
        code.Add((byte)Instruction.POP);
        PushUint(code, 0);
        PushUint(code, 0);
        code.Add((byte)Instruction.MSTORE);
        PushUint(code, 32);
        PushUint(code, 0);
        code.Add((byte)Instruction.RETURN);

        return code.ToArray();
    }

    private static UInt256 ExpectedRecursiveSum(int depth, int liveWordsPerFrame)
    {
        ulong total = 0;
        for (int d = 1; d <= depth; d++)
        {
            total += (ulong)d; // original bottom d
            for (int i = 1; i <= liveWordsPerFrame; i++)
            {
                total += (ulong)(d * 1000 + i);
            }
        }

        return total;
    }

    private sealed class StackRecordingTracer : TxTracer
    {
        public override bool IsTracingInstructions => true;
        public override bool IsTracingStack => true;

        public int ObservedNonEmptyStacks { get; private set; }
        public int MaxObservedStackCount { get; private set; }

        public override void SetOperationStack(TraceStack stack)
        {
            if (stack.Count > 0)
            {
                ObservedNonEmptyStacks++;
                if (stack.Count > MaxObservedStackCount)
                {
                    MaxObservedStackCount = stack.Count;
                }

                // Read top word to exercise big-endian conversion over slab Memory<byte>.
                _ = stack.PeekUInt256(0);
            }
        }
    }

    private sealed class ActionRemainingGasEditTracer(Action onRemainingGas) : TxTracer
    {
        public override bool IsTracingActions => true;

        public override void ReportActionRemainingGas(ulong gas) => onRemainingGas();
    }

    private sealed class CallbackStackTracer(Action<TraceStack> onStack) : TxTracer
    {
        public override bool IsTracingInstructions => true;
        public override bool IsTracingStack => true;

        public override void SetOperationStack(TraceStack stack) => onStack(stack);
    }

    [Test]
    public void Hysteresis_keeps_oversized_slab_warm_and_trims_after_shallow_burst()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        int granularity = StackSlab.DefaultCommitGranularity;
        int retain = StackSlab.DefaultRetainCommittedBytes;
        int moderatePeak = retain + granularity;
        int deepPeak = (2 * 1024 * 1024) + granularity;
        const int hysteresis = 3;

        using StackSlab slab = StackSlab.TryCreate(deepPeak + granularity, granularity, retain, trimHysteresis: hysteresis)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slab.TryEnsureCommitted(moderatePeak), Is.True);
            slab.ReleaseTransaction();

            // Repeated transactions staying above retain keep the slab warm indefinitely.
            Assert.That(slab.CommittedBytes, Is.EqualTo(moderatePeak));
            for (int i = 0; i < hysteresis + 2; i++)
            {
                Assert.That(slab.TryEnsureCommitted(moderatePeak), Is.True);
                slab.ReleaseTransaction();
                Assert.That(slab.CommittedBytes, Is.EqualTo(moderatePeak),
                    $"active oversized tx #{i} must keep slab warm without trimming");
            }

            // Shallow transactions below hysteresis count keep the slab warm; the hysteresis-th shallow tx trims it.
            for (int i = 1; i < hysteresis; i++)
            {
                Assert.That(slab.TryEnsureCommitted(granularity), Is.True);
                slab.ReleaseTransaction();
                Assert.That(slab.CommittedBytes, Is.EqualTo(moderatePeak),
                    $"shallow tx #{i} before hysteresis limit must not trim yet");
            }

            Assert.That(slab.TryEnsureCommitted(granularity), Is.True);
            slab.ReleaseTransaction();
            Assert.That(slab.CommittedBytes, Is.EqualTo(retain),
                "hysteresis-th consecutive shallow tx must trim back to retain ceiling");

            // Large slabs (> 2 MiB) also follow hysteresis so deep-stack blocks do not thrash commit/decommit per tx.
            Assert.That(slab.TryEnsureCommitted(deepPeak), Is.True);
            slab.ReleaseTransaction();
            Assert.That(slab.CommittedBytes, Is.EqualTo(deepPeak),
                "deep oversized slab must stay warm across consecutive deep transactions");

            for (int i = 1; i < hysteresis; i++)
            {
                Assert.That(slab.TryEnsureCommitted(granularity), Is.True);
                slab.ReleaseTransaction();
                Assert.That(slab.CommittedBytes, Is.EqualTo(deepPeak));
            }

            Assert.That(slab.TryEnsureCommitted(granularity), Is.True);
            slab.ReleaseTransaction();
            Assert.That(slab.CommittedBytes, Is.EqualTo(retain),
                "deep oversized slab must trim back to retain ceiling after hysteresis shallow transactions");
        }
    }

    [Test]
    public void Slab_Dispose_rejects_active_lease_and_unmaps_when_idle()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Exception? workerError = null;
        bool activeDisposeThrew = false;
        bool unmappedWhenIdle = false;

        Thread worker = new(() =>
        {
            try
            {
                StackSlab slab = StackSlab.TryAcquire() ?? throw new InvalidOperationException("Failed to acquire slab.");
                try
                {
                    slab.Dispose();
                }
                catch (InvalidOperationException)
                {
                    activeDisposeThrew = true;
                }

                slab.ReleaseTransaction();
                slab.Dispose();
                unmappedWhenIdle = slab.BaseAddress == 0
                    && slab.CommittedBytes == 0
                    && slab.ReportedMemoryPressure == 0
                    && StackSlab.CurrentThreadSlab is null;
            }
            catch (Exception ex)
            {
                workerError = ex;
            }
        })
        { IsBackground = true };

        worker.Start();
        worker.Join();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(workerError, Is.Null);
            Assert.That(activeDisposeThrew, Is.True, "Dispose must reject an actively leased StackSlab");
            Assert.That(unmappedWhenIdle, Is.True, "Dispose of an idle StackSlab must unmap and detach _threadSlab");
        }
    }

    [Test]
    public void Clearing_DataStack_after_InitializeStacks_reclaims_backing_without_hanging()
    {
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(CodeInfo.Empty, TestItem.AddressA, TestItem.AddressA, TestItem.AddressA, 0, 0, default);
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        frame.InitializeStacks(default, out _);
        byte[]? firstArray = frame.DataStack;
        frame.DataStack = null;

        frame.InitializeStacks(default, out EvmStack stackAfterPublic);
        byte[]? reclaimedByPublic = frame.DataStack;
        frame.DataStack = null;

        frame.InitializeExecutionStacks<OffFlag>(null, default, out EvmStack stackAfterExec);
        byte[]? reclaimedByExec = frame.DataStack;
        stackAfterExec.PushUInt32<OffFlag, OnFlag>(0x778899);
        frame.DataStackHead = (int)stackAfterExec.Head;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstArray, Is.Not.Null);
            Assert.That(reclaimedByPublic, Is.SameAs(firstArray), "clearing DataStack must reclaim the frame's owned rental");
            Assert.That(reclaimedByExec, Is.SameAs(firstArray));
            Assert.That((int)stackAfterPublic.Head, Is.Zero);
            Assert.That(ReadSlabWord(frame.MemoryStacks(1).Span, 0), Is.EqualTo((UInt256)0x778899));
        }
    }

    [Test]
    public void Frame_initialization_hook_assigning_DataStack_overrides_slab_backing()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Contract expects a pre-populated operand on the stack, adds 1, and returns it.
        Address contractAddr = TestItem.AddressB;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)1)
            .Op(Instruction.ADD)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        byte[] hookArray = GC.AllocateUninitializedArray<byte>(StackPool.StackLength + 32, pinned: true);
        unsafe
        {
            fixed (byte* p = hookArray)
            {
                int alignOffset = (int)((-(nint)p) & 31);
                WriteSlabWord(hookArray.AsSpan(alignOffset, EvmStack.WordSize), 0, (UInt256)0x123400);
            }
        }

        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (state.IsTopLevel && !state.IsContinuation)
            {
                // Assign DataStack directly while the slab is still attached (without calling MemoryStacks/InitializeStacks).
                state.DataStack = hookArray;
                state.DataStackHead = 1;
            }
        });
        PrepareMachineContexts(vm);
        TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
            Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x123401),
                "execution must observe operands supplied by a frame-initialization hook assigning DataStack");
        }
    }

    [Test]
    public void Completed_frame_edits_via_InitializeStacks_are_visible_to_MemoryStacks()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address contractAddr = TestItem.AddressC;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .Op(Instruction.STOP)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        PrepareMachineContexts(Machine);
        TransactionSubstate substate = Machine.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);
        Assert.That(substate.IsError || substate.ShouldRevert, Is.False);

        // Materialize retained completed frame, push a second word, update DataStackHead, and verify MemoryStacks sees it.
        top.InitializeStacks(default, out EvmStack stack);
        stack.PushUInt32<OffFlag, OnFlag>(0x2222);
        top.DataStackHead = (int)stack.Head;

        Memory<byte> words = top.MemoryStacks(2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlabWord(words.Span, 0), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(words.Span, 1), Is.EqualTo((UInt256)0x2222),
                "edits pushed onto a materialized completed frame must be visible through MemoryStacks");
        }
    }

    [Test]
    public void Logs_only_tracer_MemoryStacks_edits_write_through_regardless_of_slab_availability([Values] bool holdSlabBusy)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Contract pushes 0x1111, emits LOG0 (where tracer edits stack[0] via MemoryStacks(1) to 0x5555),
        // then stores stack[0] to memory[0..32] and returns it.
        Address contractAddr = TestItem.AddressD;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0)
            .PushData((UInt256)0)
            .Op(Instruction.LOG0)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool logReported = false;
        LogEditTracer tracer = new(() =>
        {
            logReported = true;
            Memory<byte> view = top.MemoryStacks(1);
            WriteSlabWord(view.Span, 0, (UInt256)0x5555);
        });

        StackSlab? heldSlab = holdSlabBusy ? StackSlab.TryAcquire() : null;
        try
        {
            PrepareMachineContexts(Machine);
            TransactionSubstate substate = Machine.ExecuteTransaction<OffFlag>(top, TestState, tracer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
                Assert.That(logReported, Is.True);
                Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x5555),
                    "logs-only tracer edits via MemoryStacks must write through consistently whether or not a slab is free");
            }
        }
        finally
        {
            heldSlab?.ReleaseTransaction();
        }
    }

    [Test]
    public void Untraced_depth_zero_stack_underflows_never_fault_below_slab_offset_zero()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Exercise a broad set of stack-consuming opcodes (including DUP1..16, SWAP1..16, LOG0..4, CALL*, CREATE*)
        // at depth 0 on the thread slab (offset 0), which sits directly above the slab's leading uncommitted
        // PAGE_NOACCESS / PROT_NONE guard chunk so any read below slot 0 deterministically faults.
        List<Instruction> underflowOpcodes =
        [
            Instruction.POP,
            Instruction.ADD,
            Instruction.SUB,
            Instruction.MUL,
            Instruction.MLOAD,
            Instruction.MSTORE,
            Instruction.LOG0,
            Instruction.LOG1,
            Instruction.LOG2,
            Instruction.LOG3,
            Instruction.LOG4,
            Instruction.RETURN,
            Instruction.REVERT,
            Instruction.CALL,
            Instruction.CALLCODE,
            Instruction.DELEGATECALL,
            Instruction.STATICCALL,
            Instruction.CREATE,
            Instruction.CREATE2,
        ];
        for (int n = 0; n < 16; n++)
        {
            underflowOpcodes.Add((Instruction)((byte)Instruction.DUP1 + n));
            underflowOpcodes.Add((Instruction)((byte)Instruction.SWAP1 + n));
        }

        // Run on Osaka so CREATE2 and all modern opcodes execute their real stack-underflow paths (not InvalidInstruction),
        // with ReceiptOnlyTracer (all skipSlab flags false, IsTracing true) so substate.Error carries "StackUnderflow".
        IReleaseSpec modernSpec = Osaka.Instance;
        ReceiptOnlyTracer receiptTracer = new();
        BlockHeader modernHeader = Build.A.BlockHeader.WithNumber(BlockNumber).WithTimestamp(Timestamp).TestObject;
        bool frameWasSlabBacked = false;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            frameWasSlabBacked = state.IsSlabBacked;
        });
        vm.SetBlockExecutionContext(new BlockExecutionContext(modernHeader, modernSpec));
        vm.SetTxExecutionContext(new TxExecutionContext(TestItem.AddressA, CodeInfoRepository, null, 0));

        string expectedUnderflowError = EvmExceptionType.StackUnderflow.FastToString();
        for (int i = 0; i < underflowOpcodes.Count; i++)
        {
            Address addr = new($"0x0000000000000000000000000000000000000D{(i + 1):X2}");
            DeployContract(addr, [(byte)underflowOpcodes[i]]);
            CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(addr, false, modernSpec, out _);
            using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, addr, TestItem.AddressA, addr, 0, 0, default);
            using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
                EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());
            frameWasSlabBacked = false;
            TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(top, TestState, receiptTracer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(frameWasSlabBacked, Is.True, $"opcode {underflowOpcodes[i]} must run on the guarded slab");
                Assert.That(substate.IsError, Is.True, $"opcode {underflowOpcodes[i]} on empty stack must error");
                Assert.That(substate.ShouldRevert, Is.False, $"opcode {underflowOpcodes[i]} must halt with error, not revert");
                Assert.That(substate.Error, Is.EqualTo(expectedUnderflowError),
                    $"opcode {underflowOpcodes[i]} must fail specifically with StackUnderflow");
                Assert.That(StackSlab.CurrentThreadSlab, Is.Not.Null);
                Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False);
                Assert.That(StackSlab.CurrentThreadSlab.BaseAddress - StackSlab.CurrentThreadSlab.ReservationBaseAddress,
                    Is.EqualTo((nint)StackSlab.DefaultCommitGranularity),
                    "slot 0 must sit directly above the leading uncommitted guard chunk");
            }
        }
    }

    [Test]
    public void CanExecutePrecompileCallDirectly_override_MemoryStacks_edits_write_through([Values] bool holdSlabBusy)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Push 0x1111, STATICCALL Identity precompile (0x04) where CanExecutePrecompileCallDirectly edits stack[0]
        // via VmState.MemoryStacks(1) to 0x5555, pop call result, store stack[0] to memory, and RETURN it.
        Address contractAddr = TestItem.AddressD;
        Address identityAddr = IdentityPrecompile.Address;
        List<byte> code = [];
        PushUint(code, 0x1111); // stack[0]
        PushUint(code, 0);      // retLen
        PushUint(code, 0);      // retOffset
        PushUint(code, 0);      // argsLen
        PushUint(code, 0);      // argsOffset
        code.Add((byte)Instruction.PUSH20);
        code.AddRange(identityAddr.Bytes);
        PushUint(code, 10_000);
        code.Add((byte)Instruction.STATICCALL);
        code.Add((byte)Instruction.POP);
        PushUint(code, 0);
        code.Add((byte)Instruction.MSTORE);
        PushUint(code, 32);
        PushUint(code, 0);
        code.Add((byte)Instruction.RETURN);
        DeployContract(contractAddr, code.ToArray());

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool hookInvoked = false;
        using PrecompileCheckVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onPrecompileCheck: self =>
        {
            hookInvoked = true;
            Memory<byte> view = self.VmState.MemoryStacks(1);
            WriteSlabWord(view.Span, 0, (UInt256)0x5555);
        });
        PrepareMachineContexts(vm);

        StackSlab? heldSlab = holdSlabBusy ? StackSlab.TryAcquire() : null;
        try
        {
            TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
                Assert.That(hookInvoked, Is.True);
                Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x5555),
                    "CanExecutePrecompileCallDirectly overrides editing MemoryStacks must write through identically regardless of slab availability");
            }
        }
        finally
        {
            heldSlab?.ReleaseTransaction();
        }
    }

    [Test]
    public void Valid_caller_supplied_DataStack_receives_writes_in_place_and_is_not_pooled()
    {
        byte[] callerArray = GC.AllocateUninitializedArray<byte>(StackPool.StackLength + 32, pinned: true);
        int alignOffset;
        unsafe
        {
            fixed (byte* p = callerArray)
            {
                alignOffset = (int)((-(nint)p) & 31);
            }
        }

        // Hold one rental across disposal so the thread-local StackPool slot is guaranteed to have room if Dispose
        // erroneously tries to return callerArray.
        byte[] reservedLocalSlot = StackPool.RentStacks();
        try
        {
            using ExecutionEnvironment env = ExecutionEnvironment.Rent(CodeInfo.Empty, TestItem.AddressA, TestItem.AddressA, TestItem.AddressA, 0, 0, default);
            using (VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
                EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot()))
            {
                frame.DataStack = callerArray;
                frame.InitializeStacks(default, out EvmStack stack);
                stack.PushUInt32<OffFlag, OnFlag>(0xABCDEF);
                frame.DataStackHead = (int)stack.Head;

                Memory<byte> view = frame.MemoryStacks(1);
                WriteSlabWord(view.Span, 0, (UInt256)0x13579B);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(frame.DataStack, Is.SameAs(callerArray),
                        "valid caller-supplied DataStack must remain the frame's live backing");
                    Assert.That(ReadSlabWord(callerArray.AsSpan(alignOffset, EvmStack.WordSize), 0), Is.EqualTo((UInt256)0x13579B),
                        "writes through InitializeStacks and MemoryStacks must land directly in caller-supplied DataStack");
                }
            }

            byte[] rented = StackPool.RentStacks();
            try
            {
                Assert.That(rented, Is.Not.SameAs(callerArray),
                    "disposing a frame must never return a caller-supplied DataStack to StackPool");
            }
            finally
            {
                StackPool.ReturnStacks(rented);
            }
        }
        finally
        {
            StackPool.ReturnStacks(reservedLocalSlot);
        }
    }

    [Test]
    public void AttachStackSlab_preserves_initialized_owned_operands_after_clearing_DataStack()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address contractAddr = TestItem.AddressB;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)1)
            .Op(Instruction.ADD)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        // Initialize frame, push an operand, then clear the public DataStack field before ExecuteTransaction.
        top.InitializeStacks(codeInfo.ExecutionCodeSpan, out EvmStack stack);
        stack.PushUInt32<OffFlag, OnFlag>(0x4400);
        top.DataStackHead = (int)stack.Head;
        top.DataStack = null;

        PrepareMachineContexts(Machine);
        TransactionSubstate substate = Machine.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
            Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x4401),
                "AttachStackSlab must recover live owned operands instead of overwriting them with an empty slab slot");
        }
    }

    [Test]
    public void Completed_top_level_frame_populates_DataStack_immediately_after_ExecuteTransaction()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address contractAddr = TestItem.AddressC;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0xCAFE)
            .PushData((UInt256)0xBABE)
            .Op(Instruction.STOP)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        PrepareMachineContexts(Machine);
        TransactionSubstate substate = Machine.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
            Assert.That(top.IsSlabBacked, Is.False);
            Assert.That(top.DataStackHead, Is.EqualTo(2));
            Assert.That(top.DataStack, Is.Not.Null,
                "completed top-level frame with live operands must populate DataStack before ExecuteTransaction returns");
            Assert.That(ReadSlabWord(top.MemoryStacks(2).Span, 0), Is.EqualTo((UInt256)0xCAFE));
            Assert.That(ReadSlabWord(top.MemoryStacks(2).Span, 1), Is.EqualTo((UInt256)0xBABE));
        }
    }

    [Test]
    public void FrameCodeRunner_MemoryStacks_edits_write_through([Values] bool holdSlabBusy)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Contract starts with PUSH2 0x1111 (3 bytes). The runner interprets that instruction with matching gas, PC,
        // and opcode accounting, edits stack[0] via VmState.MemoryStacks(1) to 0x7777, and hands back at PC=3.
        Address contractAddr = TestItem.AddressD;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool runnerInvoked = false;
#pragma warning disable NMEVM0001
        MemoryEditingFrameRunner runner = new(() => runnerInvoked = true);
        using VirtualMachine<EthereumGasPolicy> vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, runner);
#pragma warning restore NMEVM0001
        PrepareMachineContexts(vm);

        StackSlab? heldSlab = holdSlabBusy ? StackSlab.TryAcquire() : null;
        try
        {
            TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
                Assert.That(runnerInvoked, Is.True);
                Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x7777),
                    "FrameCodeRunner edits via VmState.MemoryStacks must write through regardless of slab availability");
            }
        }
        finally
        {
            heldSlab?.ReleaseTransaction();
        }
    }

    [Test]
    public void Retained_MemoryStacks_view_after_clearing_DataStack_keeps_array_owned_until_disposal()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address contractAddr = TestItem.AddressC;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0xCAFE)
            .Op(Instruction.STOP)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        // Hold one rental so the thread-local pool slot is free if AttachStackSlab erroneously returns priorRental early.
        byte[] reservedLocalSlot = StackPool.RentStacks();
        try
        {
            byte[] priorRental;
            byte[]? rentedDuringInit = null;
            bool wasSlabBackedDuringInit = true;
            using (ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default))
            using (VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
                EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot()))
            {
                Memory<byte> retainedView = top.MemoryStacks(1);
                priorRental = top.DataStack!;
                top.DataStack = null;

                using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
                {
                    wasSlabBackedDuringInit = state.IsSlabBacked;
                    byte[] rented = StackPool.RentStacks();
                    rentedDuringInit = rented;
                    StackPool.ReturnStacks(rented);
                });
                PrepareMachineContexts(vm);
                TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
                    Assert.That(wasSlabBackedDuringInit, Is.False,
                        "a non-cached frame whose array was exposed in the current activation must stay owned on that array");
                    Assert.That(rentedDuringInit, Is.Not.SameAs(priorRental),
                        "AttachStackSlab must never return an active frame's exposed array to StackPool before disposal");
                    Assert.That(top.DataStack, Is.SameAs(priorRental));
                    Assert.That(ReadSlabWord(retainedView.Span, 0), Is.EqualTo((UInt256)0xCAFE));
                }
            }

            // Once disposed, the owned rental is cleanly returned to StackPool without being leaked.
            byte[] rentedAfterDispose = StackPool.RentStacks();
            try
            {
                Assert.That(rentedAfterDispose, Is.SameAs(priorRental),
                    "disposing the frame must return its owned array to StackPool");
            }
            finally
            {
                StackPool.ReturnStacks(rentedAfterDispose);
            }
        }
        finally
        {
            StackPool.ReturnStacks(reservedLocalSlot);
        }
    }

    [Test]
    public void Exceptional_unwind_with_zero_live_suspended_words_and_widened_DataStackHead_zeroes_admitted_slot()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, [(byte)Instruction.STOP]);

        // Parent calls child with zero live stack words remaining after CALL consumes its 7 arguments.
        List<byte> parentCode = [];
        PushUint(parentCode, 0); // retSize
        PushUint(parentCode, 0); // retOffset
        PushUint(parentCode, 0); // argsSize
        PushUint(parentCode, 0); // argsOffset
        PushUint(parentCode, 0); // value
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 50_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.STOP);
        DeployContract(parentAddr, parentCode.ToArray());

        // Poison the top pooled stack array so any unzeroed slot after unwind would expose 0xCC bytes.
        byte[] dirtyPool = StackPool.RentStacks();
        dirtyPool.AsSpan().Fill(0xCC);
        StackPool.ReturnStacks(dirtyPool);

        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parent = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool parentWasSlabBacked = false;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (state.Env.CallDepth == 1)
            {
                parentWasSlabBacked = parent.IsSlabBacked;
                parent.DataStackHead = 1;
                throw new OperationCanceledException();
            }
        });
        PrepareMachineContexts(vm);
        Assert.Throws<OperationCanceledException>(() => vm.ExecuteTransaction<OffFlag>(parent, TestState, NullTxTracer.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parentWasSlabBacked, Is.True);
            Assert.That(parent.IsSlabBacked, Is.False);
            Assert.That(parent.DataStack, Is.Not.Null);
            Assert.That(ReadSlabWord(parent.MemoryStacks(1).Span, 0), Is.EqualTo(UInt256.Zero),
                "exceptional unwind with 0 frozen words and widened DataStackHead must zero the newly admitted slot");
        }
    }

    [Test]
    public void FallbackRestoredSlabToManaged_zeroes_widened_slot_when_zero_live_words_suspended()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        int granularity = StackSlab.DefaultCommitGranularity;
        using StackSlab slab = StackSlab.TryCreate(granularity, granularity, granularity)!;
        Assert.That(slab, Is.Not.Null);

        // Poison the top pooled stack array so any unzeroed widened slot during restore fallback exposes 0xCC bytes.
        byte[] dirtyPool = StackPool.RentStacks();
        dirtyPool.AsSpan().Fill(0xCC);
        StackPool.ReturnStacks(dirtyPool);

        using ExecutionEnvironment env = ExecutionEnvironment.Rent(CodeInfo.Empty, TestItem.AddressA, TestItem.AddressA, TestItem.AddressA, 0, 0, default);
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        // Attach at offset == ReservedBytes so TryEnsureCommitted(offset + StackLength) fails deterministically during RestoreStack.
        frame.AttachStackSlab(slab, granularity);
        _ = frame.BeginChildSuspension(); // freezes _suspendedLiveWords == 0
        frame.IsContinuation = true;
        frame.DataStackHead = 1;          // widens head above the frozen 0-word boundary

        frame.RestoreStack<OffFlag>(null, ReadOnlySpan<byte>.Empty, out EvmStack restored);
        bool popped = restored.PopUInt256(out UInt256 word);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.IsSlabBacked, Is.False);
            Assert.That(frame.DataStack, Is.Not.Null);
            Assert.That(popped, Is.True);
            Assert.That(word, Is.EqualTo(UInt256.Zero),
                "restore-time commit failure with 0 frozen suspended words and widened DataStackHead must zero the admitted slot");
        }
    }

    [Test]
    public void OnChildFrameCompleted_override_receives_populated_DataStack_for_live_child_operands([Values] bool holdSlabBusy)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, Prepare.EvmCode
            .PushData((UInt256)0xABCD)
            .Op(Instruction.STOP)
            .Done);

        List<byte> parentCode = [];
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 50_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.STOP);
        DeployContract(parentAddr, parentCode.ToArray());

        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool callbackInvoked = false;
        int observedHead = -1;
        byte[]? observedDataStack = null;
        UInt256 observedWord0 = default;
        using ChildCompletedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onChildCompleted: child =>
        {
            callbackInvoked = true;
            observedHead = child.DataStackHead;
            observedDataStack = child.DataStack;
            if (child.DataStack is not null && child.DataStackHead > 0)
            {
                observedWord0 = ReadSlabWord(child.MemoryStacks(1).Span, 0);
            }
        });
        PrepareMachineContexts(vm);

        StackSlab? heldSlab = holdSlabBusy ? StackSlab.TryAcquire() : null;
        try
        {
            TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
                Assert.That(callbackInvoked, Is.True);
                Assert.That(observedHead, Is.EqualTo(1));
                Assert.That(observedDataStack, Is.Not.Null,
                    "OnChildFrameCompleted overrides must observe populated child DataStack when DataStackHead > 0");
                Assert.That(observedWord0, Is.EqualTo((UInt256)0xABCD));
            }
        }
        finally
        {
            heldSlab?.ReleaseTransaction();
        }
    }

    [Test]
    public void Custom_cancelable_tracer_MemoryStacks_edits_write_through_while_CancellationTxTracer_uses_slab([Values] bool holdSlabBusy)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Push 0x1111, run a short JUMPDEST loop that crosses CancellationPollInterval (1024 opcodes) so IsCancelled
        // is polled mid-dispatch (poll 2, after the entry poll 1) while 0x1111 sits at stack[0], then return stack[0].
        Address contractAddr = TestItem.AddressD;
        List<byte> code = [];
        PushUint(code, 0x1111); // stack[0]
        PushUint(code, 300);    // loop counter at stack[1] (300 * 7 opcodes > 1024 poll interval)
        int loopStart = code.Count;
        code.Add((byte)Instruction.JUMPDEST);
        PushUint(code, 1);
        code.Add((byte)Instruction.SWAP1);
        code.Add((byte)Instruction.SUB);
        code.Add((byte)Instruction.DUP1);
        code.Add((byte)Instruction.PUSH1);
        code.Add((byte)loopStart);
        code.Add((byte)Instruction.JUMPI);
        code.Add((byte)Instruction.POP); // pop 0 counter, leaving stack[0]
        PushUint(code, 0);
        code.Add((byte)Instruction.MSTORE);
        PushUint(code, 32);
        PushUint(code, 0);
        code.Add((byte)Instruction.RETURN);
        DeployContract(contractAddr, code.ToArray());

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment envCustom = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> topCustom = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(5_000_000), ExecutionType.TRANSACTION, envCustom, new StackAccessTracker(), TestState.TakeSnapshot());

        int pollCount = 0;
        bool editedDuringPoll = false;
        CustomCancelableEditTracer customTracer = new(() =>
        {
            if (++pollCount == 2)
            {
                editedDuringPoll = true;
                Memory<byte> view = topCustom.MemoryStacks(1);
                WriteSlabWord(view.Span, 0, (UInt256)0x5555);
            }
        });

        StackSlab? heldSlab = holdSlabBusy ? StackSlab.TryAcquire() : null;
        try
        {
            PrepareMachineContexts(Machine);
            TransactionSubstate customSubstate = Machine.ExecuteTransaction<OffFlag>(topCustom, TestState, customTracer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(customSubstate.IsError || customSubstate.ShouldRevert, Is.False);
                Assert.That(editedDuringPoll, Is.True);
                Assert.That(new UInt256(customSubstate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x5555),
                    "custom cancelable tracer edits during IsCancelled poll must write through identically regardless of slab availability");
            }
        }
        finally
        {
            heldSlab?.ReleaseTransaction();
        }

        // Standard CancellationTxTracer (used by BlockCachePreWarmer / GasEstimator) must still use StackSlab.
        bool cancelWrapperUsedSlab = false;
        using HookedVirtualMachine vmStd = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            cancelWrapperUsedSlab = state.IsSlabBacked;
        });
        PrepareMachineContexts(vmStd);
        using ExecutionEnvironment envStd = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> topStd = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(5_000_000), ExecutionType.TRANSACTION, envStd, new StackAccessTracker(), TestState.TakeSnapshot());
        CancellationTxTracer stdCancelTracer = new(NullTxTracer.Instance, CancellationToken.None);
        TransactionSubstate stdSubstate = vmStd.ExecuteTransaction<OffFlag>(topStd, TestState, stdCancelTracer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stdSubstate.IsError || stdSubstate.ShouldRevert, Is.False);
            Assert.That(cancelWrapperUsedSlab, Is.True,
                "standard CancellationTxTracer must remain eligible for StackSlab");
            Assert.That(new UInt256(stdSubstate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x1111));
        }
    }

    [Test]
    public void Ephemeral_top_level_frame_with_live_operands_skips_StackPool_materialization()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Solidity-style contract that leaves live words on the top-level stack when executing RETURN.
        Address contractAddr = TestItem.AddressC;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x12345678)
            .PushData((UInt256)0xCAFE)
            .PushData((UInt256)0x42)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        // Mark ephemeral for stock VM (as TransactionProcessor does) and verify no StackPool array is rented on completion.
        top.MarkTopLevelStackEphemeral(Machine);
        PrepareMachineContexts(Machine);
        TransactionSubstate substate = Machine.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

        // Non-stock/decorated VM passed to MarkTopLevelStackEphemeral must preserve the completed top-level stack.
        using HookedVirtualMachine customVm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(customVm);
        using ExecutionEnvironment envCustom = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> topCustom = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envCustom, new StackAccessTracker(), TestState.TakeSnapshot());
        topCustom.MarkTopLevelStackEphemeral(customVm);
        TransactionSubstate customSubstate = customVm.ExecuteTransaction<OffFlag>(topCustom, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
            Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x42));
            Assert.That(top.IsSlabBacked, Is.False);
            Assert.That(top.DataStack, Is.Null,
                "ephemeral top-level frames on stock VMs must skip end-of-transaction StackPool materialization even with live stack words");
            Assert.That(top.DataStackHead, Is.Zero);
            Assert.That(customSubstate.IsError || customSubstate.ShouldRevert, Is.False);
            Assert.That(topCustom.DataStack, Is.Not.Null,
                "MarkTopLevelStackEphemeral must preserve top-level DataStack for non-stock/decorated VMs");
            Assert.That(topCustom.DataStackHead, Is.EqualTo(2));
            Assert.That(ReadSlabWord(topCustom.MemoryStacks(2).Span, 0), Is.EqualTo((UInt256)0x12345678));
            Assert.That(ReadSlabWord(topCustom.MemoryStacks(2).Span, 1), Is.EqualTo((UInt256)0xCAFE));
        }
    }

    [Test]
    public void Non_generic_ExecuteTransaction_with_instruction_tracer_populates_DataStack_on_operation_error()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Push 0x4242 then fault with INVALID; non-generic ExecuteTransaction selects OffFlag, so skipSlab must still
        // inspect _tracerFlags.IsTracingInstructions so ReportOperationError sees populated DataStack.
        Address contractAddr = TestItem.AddressE;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x4242)
            .Op(Instruction.INVALID)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool errorReported = false;
        byte[]? observedDataStack = null;
        UInt256 observedWord0 = default;
        InstructionErrorInspectTracer tracer = new(() =>
        {
            errorReported = true;
            observedDataStack = top.DataStack;
            if (top.DataStack is not null)
            {
                observedWord0 = ReadSlabWord(top.MemoryStacks(1).Span, 0);
            }
        });

        PrepareMachineContexts(Machine);
        TransactionSubstate substate = Machine.ExecuteTransaction(top, TestState, tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError, Is.True);
            Assert.That(errorReported, Is.True);
            Assert.That(observedDataStack, Is.Not.Null,
                "ReportOperationError under non-generic ExecuteTransaction with IsTracingInstructions must observe populated DataStack");
            Assert.That(observedWord0, Is.EqualTo((UInt256)0x4242));
        }
    }

    [Test]
    public void MemoryStacks_accepts_bounded_pinned_external_DataStack_smaller_than_full_StackLength()
    {
        // A 64-byte pinned array always has room for one 32-byte aligned word at every possible alignment offset.
        byte[] boundedArray = GC.AllocateUninitializedArray<byte>(64, pinned: true);
        int alignOffset;
        unsafe
        {
            fixed (byte* p = boundedArray)
            {
                alignOffset = (int)((-(nint)p) & 31);
            }
        }

        WriteSlabWord(boundedArray.AsSpan(alignOffset, EvmStack.WordSize), 0, (UInt256)0x987654);

        using ExecutionEnvironment env = ExecutionEnvironment.Rent(CodeInfo.Empty, TestItem.AddressA, TestItem.AddressA, TestItem.AddressA, 0, 0, default);
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());
        frame.DataStack = boundedArray;

        Memory<byte> view = frame.MemoryStacks(1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Length, Is.EqualTo(EvmStack.WordSize));
            Assert.That(ReadSlabWord(view.Span, 0), Is.EqualTo((UInt256)0x987654));
            Assert.Throws<ArgumentOutOfRangeException>(() => frame.InitializeStacks(default, out _),
                "full interpreter stack construction must still reject undersized external DataStack");
        }
    }

    [Test]
    public void TryExecuteFrameInitialization_override_sees_populated_parent_DataStack_during_child_init_and_resume()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, [(byte)Instruction.STOP]);

        // Parent keeps 0x1111 on its stack across CALL, then pops CALL status, stores stack[0] to memory, and returns it.
        List<byte> parentCode = [];
        PushUint(parentCode, 0x1111); // stack[0]
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 50_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.POP);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.MSTORE);
        PushUint(parentCode, 32);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.RETURN);
        DeployContract(parentAddr, parentCode.ToArray());

        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> parent = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool childHookRan = false;
        bool parentDataStackPopulatedDuringChild = false;
        UInt256 parentWordDuringChild = default;
        bool resumeHookRan = false;
        bool parentDataStackPopulatedOnResume = false;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, optInToSlab: false, onFrameInit: (_, state) =>
        {
            if (state.Env.CallDepth == 1)
            {
                childHookRan = true;
                parentDataStackPopulatedDuringChild = parent.DataStack is not null;
                if (parent.DataStack is not null)
                {
                    parentWordDuringChild = ReadSlabWord(parent.MemoryStacks(1).Span, 0);
                    WriteSlabWord(parent.MemoryStacks(1).Span, 0, (UInt256)0x3333);
                }
            }
            else if (state.IsTopLevel && state.IsContinuation)
            {
                resumeHookRan = true;
                parentDataStackPopulatedOnResume = parent.DataStack is not null;
            }
        });
        PrepareMachineContexts(vm);
        TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(parent, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
            Assert.That(childHookRan, Is.True);
            Assert.That(parentDataStackPopulatedDuringChild, Is.True,
                "TryExecuteFrameInitialization overrides must observe populated suspended parent DataStack during child init");
            Assert.That(parentWordDuringChild, Is.EqualTo((UInt256)0x1111));
            Assert.That(resumeHookRan, Is.True);
            Assert.That(parentDataStackPopulatedOnResume, Is.True,
                "TryExecuteFrameInitialization overrides must observe populated parent DataStack on resume");
            Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x3333),
                "edits to parent DataStack during child TryExecuteFrameInitialization must write through to resumed parent");
        }
    }

    [Test]
    public void Non_ephemeral_top_level_exceptional_halt_preserves_fault_time_operands_in_DataStack()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // PUSH2 0x4242 then INVALID: RunByteCode exits via failure branch without updating DataStackHead (stays 0).
        Address contractAddr = TestItem.AddressE;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x4242)
            .Op(Instruction.INVALID)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        PrepareMachineContexts(Machine);

        // Non-ephemeral (direct caller / VM decorator): must materialize fault-time operand 0x4242 into DataStack.
        using ExecutionEnvironment envNonEphemeral = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> topNonEphemeral = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envNonEphemeral, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate subNonEphemeral = Machine.ExecuteTransaction<OffFlag>(topNonEphemeral, TestState, NullTxTracer.Instance);

        // Ephemeral stock VM (TransactionProcessor): still skips StackPool materialization on fault.
        using ExecutionEnvironment envEphemeral = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> topEphemeral = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envEphemeral, new StackAccessTracker(), TestState.TakeSnapshot());
        topEphemeral.MarkTopLevelStackEphemeral(Machine);
        TransactionSubstate subEphemeral = Machine.ExecuteTransaction<OffFlag>(topEphemeral, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(subNonEphemeral.IsError, Is.True);
            Assert.That(topNonEphemeral.IsSlabBacked, Is.False);
            Assert.That(topNonEphemeral.DataStackHead, Is.Zero);
            Assert.That(topNonEphemeral.DataStack, Is.Not.Null,
                "non-ephemeral top-level frame faulting with live operands must materialize them into DataStack");
            Assert.That(ReadSlabWord(topNonEphemeral.MemoryStacks(1).Span, 0), Is.EqualTo((UInt256)0x4242));
            Assert.That(subEphemeral.IsError, Is.True);
            Assert.That(topEphemeral.IsSlabBacked, Is.False);
            Assert.That(topEphemeral.DataStack, Is.Null,
                "ephemeral stock VM frame must skip StackPool materialization even on fault with live operands");
        }
    }

    [Test]
    public void Non_ephemeral_top_level_cancellation_preserves_live_operands_in_DataStack()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Push 0x4242, invoke BLOCKHASH (which deterministically cancels the CancellationTokenSource without
        // suspending the frame, so DataStackHead stays 0), then spin in a tight JUMPDEST loop until RunFrameCode
        // throws OperationCanceledException at the cancellation poll interval.
        Address contractAddr = TestItem.AddressD;
        List<byte> code = [];
        PushUint(code, 0x4242); // stack[0]
        PushUint(code, 0);
        code.Add((byte)Instruction.BLOCKHASH);
        code.Add((byte)Instruction.POP); // pop blockhash result, leaving 0x4242 at stack[0]
        int loopStart = code.Count;
        code.Add((byte)Instruction.JUMPDEST);
        code.Add((byte)Instruction.PUSH1);
        code.Add((byte)loopStart);
        code.Add((byte)Instruction.JUMP);
        DeployContract(contractAddr, code.ToArray());

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);

        // Non-ephemeral frame cancelled mid-dispatch: must materialize live word 0x4242 before releasing slab.
        using CancellationTokenSource ctsNonEphemeral = new();
        using EthereumVirtualMachine vmNonEphemeral = new(new CallbackBlockhashProvider(() => ctsNonEphemeral.Cancel()), SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(vmNonEphemeral);
        using ExecutionEnvironment envNonEphemeral = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> topNonEphemeral = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(50_000_000), ExecutionType.TRANSACTION, envNonEphemeral, new StackAccessTracker(), TestState.TakeSnapshot());
        CancellationTxTracer tracerNonEphemeral = new(NullTxTracer.Instance, ctsNonEphemeral.Token);

        Assert.Throws<OperationCanceledException>(() =>
            vmNonEphemeral.ExecuteTransaction<OffFlag>(topNonEphemeral, TestState, tracerNonEphemeral));

        // Ephemeral stock VM frame cancelled mid-dispatch: still skips StackPool materialization.
        using CancellationTokenSource ctsEphemeral = new();
        using EthereumVirtualMachine vmEphemeral = new(new CallbackBlockhashProvider(() => ctsEphemeral.Cancel()), SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(vmEphemeral);
        using ExecutionEnvironment envEphemeral = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> topEphemeral = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(50_000_000), ExecutionType.TRANSACTION, envEphemeral, new StackAccessTracker(), TestState.TakeSnapshot());
        topEphemeral.MarkTopLevelStackEphemeral(vmEphemeral);
        CancellationTxTracer tracerEphemeral = new(NullTxTracer.Instance, ctsEphemeral.Token);

        Assert.Throws<OperationCanceledException>(() =>
            vmEphemeral.ExecuteTransaction<OffFlag>(topEphemeral, TestState, tracerEphemeral));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(topNonEphemeral.IsSlabBacked, Is.False);
            Assert.That(topNonEphemeral.DataStackHead, Is.Zero);
            Assert.That(topNonEphemeral.DataStack, Is.Not.Null,
                "non-ephemeral top-level frame cancelled mid-dispatch must materialize live operands into DataStack");
            Assert.That(ReadSlabWord(topNonEphemeral.MemoryStacks(1).Span, 0), Is.EqualTo((UInt256)0x4242));
            Assert.That(topEphemeral.IsSlabBacked, Is.False);
            Assert.That(topEphemeral.DataStack, Is.Null,
                "ephemeral stock VM frame cancelled mid-dispatch must skip StackPool materialization");
        }
    }

    [Test]
    public void IsFatalExecutionException_override_observes_populated_DataStack_on_thrown_opcode_exception()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Push 0x5151 then invoke BLOCKHASH whose provider throws OverflowException so RunFrames invokes
        // IsFatalExecutionException while VmState still points at the faulting frame.
        Address contractAddr = TestItem.AddressC;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x5151)
            .PushData((UInt256)0)
            .Op(Instruction.BLOCKHASH)
            .Op(Instruction.STOP)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());

        bool filterInvoked = false;
        byte[]? observedDataStack = null;
        UInt256 observedWord0 = default;
        using FatalFilterVirtualMachine vm = new(
            new CallbackBlockhashProvider(() => throw new OverflowException("injected opcode dependency fault")),
            SpecProvider,
            LimboLogs.Instance,
            onFatalCheck: self =>
            {
                filterInvoked = true;
                observedDataStack = self.VmState.DataStack;
                if (self.VmState.DataStack is not null)
                {
                    observedWord0 = ReadSlabWord(self.VmState.MemoryStacks(1).Span, 0);
                }
            });
        PrepareMachineContexts(vm);
        Assert.Throws<OverflowException>(() => vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(filterInvoked, Is.True);
            Assert.That(observedDataStack, Is.Not.Null,
                "IsFatalExecutionException overrides must observe populated DataStack when inspecting a faulting frame");
            Assert.That(observedWord0, Is.EqualTo((UInt256)0x5151));
        }
    }

    [Test]
    public void Exception_filter_inspecting_cancelled_frame_preserves_live_operands([Values] bool ephemeral)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Push 0x4242, cancel synchronously in BLOCKHASH, then spin until RunFrameCode throws OperationCanceledException.
        Address contractAddr = TestItem.AddressD;
        List<byte> code = [];
        PushUint(code, 0x4242); // stack[0]
        PushUint(code, 0);
        code.Add((byte)Instruction.BLOCKHASH);
        code.Add((byte)Instruction.POP);
        int loopStart = code.Count;
        code.Add((byte)Instruction.JUMPDEST);
        code.Add((byte)Instruction.PUSH1);
        code.Add((byte)loopStart);
        code.Add((byte)Instruction.JUMP);
        DeployContract(contractAddr, code.ToArray());

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        using CancellationTokenSource cts = new();
        using EthereumVirtualMachine vm = new(new CallbackBlockhashProvider(() => cts.Cancel()), SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(vm);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(50_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());
        if (ephemeral)
        {
            top.MarkTopLevelStackEphemeral(vm);
        }

        CancellationTxTracer tracer = new(NullTxTracer.Instance, cts.Token);

        UInt256 wordInFilter = default;
        UInt256 wordInCatch = default;
        bool filterRan = false;
        bool caught = false;

        bool InspectInFilter()
        {
            filterRan = true;
            wordInFilter = ReadSlabWord(top.MemoryStacks(1).Span, 0);
            return true;
        }

        try
        {
            vm.ExecuteTransaction<OffFlag>(top, TestState, tracer);
        }
        catch (OperationCanceledException) when (InspectInFilter())
        {
            caught = true;
            wordInCatch = ReadSlabWord(top.MemoryStacks(1).Span, 0);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(filterRan, Is.True);
            Assert.That(caught, Is.True);
            Assert.That(wordInFilter, Is.EqualTo((UInt256)0x4242),
                "exception filter calling MemoryStacks before unwind cleanup must observe fault-time live operands");
            Assert.That(wordInCatch, Is.EqualTo((UInt256)0x4242),
                "catch block after filter materialization must continue observing fault-time live operands");
            Assert.That(top.IsSlabBacked, Is.False);
            Assert.That(top.DataStack, Is.Not.Null);
        }
    }

    [Test]
    public void Exception_filter_inspecting_cancelled_child_frame_preserves_live_operands()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Child pushes 0x9191, cancels synchronously in BLOCKHASH (without suspending, so child DataStackHead stays 0),
        // then spins until RunFrameCode throws OperationCanceledException.
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        List<byte> childCode = [];
        PushUint(childCode, 0x9191); // child stack[0]
        PushUint(childCode, 0);
        childCode.Add((byte)Instruction.BLOCKHASH);
        childCode.Add((byte)Instruction.POP);
        int loopStart = childCode.Count;
        childCode.Add((byte)Instruction.JUMPDEST);
        childCode.Add((byte)Instruction.PUSH1);
        childCode.Add((byte)loopStart);
        childCode.Add((byte)Instruction.JUMP);
        DeployContract(childAddr, childCode.ToArray());

        List<byte> parentCode = [];
        PushUint(parentCode, 0x1212); // parent stack[0]
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 25_000_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.STOP);
        DeployContract(parentAddr, parentCode.ToArray());

        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);
        using CancellationTokenSource cts = new();
        using EthereumVirtualMachine vm = new(new CallbackBlockhashProvider(() => cts.Cancel()), SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(vm);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeParent, parentAddr, TestItem.AddressA, parentAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(50_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());
        CancellationTxTracer tracer = new(NullTxTracer.Instance, cts.Token);

        UInt256 childWordInFilter = default;
        UInt256 parentWordInFilter = default;
        bool childWasAtDepth1 = false;
        bool filterRan = false;
        bool caught = false;

        bool InspectInFilter()
        {
            filterRan = true;
            childWasAtDepth1 = vm.VmState.Env.CallDepth == 1;
            childWordInFilter = ReadSlabWord(vm.VmState.MemoryStacks(1).Span, 0);
            parentWordInFilter = ReadSlabWord(top.MemoryStacks(1).Span, 0);
            return true;
        }

        try
        {
            vm.ExecuteTransaction<OffFlag>(top, TestState, tracer);
        }
        catch (OperationCanceledException) when (InspectInFilter())
        {
            caught = true;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(filterRan, Is.True);
            Assert.That(caught, Is.True);
            Assert.That(childWasAtDepth1, Is.True);
            Assert.That(childWordInFilter, Is.EqualTo((UInt256)0x9191),
                "exception filter inspecting a cancelled child frame before unwind must observe fault-time child operands");
            Assert.That(parentWordInFilter, Is.EqualTo((UInt256)0x1212),
                "suspended parent operands must stay isolated from cancelled child operands");
        }
    }

    [Test]
    public void Live_dispatch_MemoryStacks_returns_independent_snapshot_without_aliasing_slab()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Push 0x1111, invoke BLOCKHASH where a callback snapshots VmState.MemoryStacks(1), then continue executing
        // and run a second transaction overwriting slab slot 0. The snapshot must contain 0x1111 and never alias the slab.
        Address contractAddr = TestItem.AddressD;
        Address overwriteAddr = TestItem.AddressE;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0)
            .Op(Instruction.BLOCKHASH)
            .Op(Instruction.POP)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);
        DeployContract(overwriteAddr, Prepare.EvmCode
            .PushData((UInt256)0xDEAD)
            .Op(Instruction.STOP)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        CodeInfo overwriteCode = CodeInfoRepository.GetCachedCodeInfo(overwriteAddr, false, Spec, out _);

        bool providerInvoked = false;
        bool wasSlabBackedDuringBlockhash = false;
        Memory<byte> snapshot = default;
        UInt256 initStackWord = default;
        EthereumVirtualMachine? vmRef = null;
        using EthereumVirtualMachine vm = new(new CallbackBlockhashProvider(() =>
        {
            providerInvoked = true;
            wasSlabBackedDuringBlockhash = vmRef!.VmState.IsSlabBacked;
            snapshot = vmRef.VmState.MemoryStacks(1);
            vmRef.VmState.InitializeStacks(default, out EvmStack initStack);
            initStack.Head = 1;
            initStack.PopUInt256(out initStackWord);
            initStack.PushUInt32<OffFlag, OnFlag>(0x9999);
        }), SpecProvider, LimboLogs.Instance);
        vmRef = vm;
        PrepareMachineContexts(vm);

        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

        using ExecutionEnvironment envOver = ExecutionEnvironment.Rent(overwriteCode, overwriteAddr, TestItem.AddressA, overwriteAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> topOver = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, envOver, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate subOver = vm.ExecuteTransaction<OffFlag>(topOver, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
            Assert.That(subOver.IsError || subOver.ShouldRevert, Is.False);
            Assert.That(providerInvoked, Is.True);
            Assert.That(wasSlabBackedDuringBlockhash, Is.True);
            Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(snapshot.Span, 0), Is.EqualTo((UInt256)0x1111),
                "MemoryStacks snapshot taken during active slab dispatch must remain independent across later opcodes and transactions");
            Assert.That(initStackWord, Is.EqualTo((UInt256)0x1111),
                "InitializeStacks during active slab dispatch must copy live committed slab words without aliasing the slab");
        }
    }

    [Test]
    public void Foreign_thread_public_access_while_slab_backed_throws_instead_of_reading_unowned_slab([Values] bool assignExternalDataStack)
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address contractAddr = TestItem.AddressD;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0)
            .Op(Instruction.BLOCKHASH)
            .Op(Instruction.POP)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        Exception? memoryStacksException = null;
        Exception? initializeStacksException = null;
        bool wasSlabBacked = false;
        bool stayedSlabBacked = false;
        EthereumVirtualMachine? vmRef = null;
        using EthereumVirtualMachine vm = new(new CallbackBlockhashProvider(() =>
        {
            VmState<EthereumGasPolicy> liveState = vmRef!.VmState;
            wasSlabBacked = liveState.IsSlabBacked;
            if (assignExternalDataStack)
            {
                liveState.DataStack = GC.AllocateUninitializedArray<byte>(StackPool.StackLength + 32, pinned: true);
            }

            Thread foreign = new(() =>
            {
                try
                {
                    _ = liveState.MemoryStacks(1);
                }
                catch (Exception ex)
                {
                    memoryStacksException = ex;
                }

                try
                {
                    liveState.InitializeStacks(default, out _);
                }
                catch (Exception ex)
                {
                    initializeStacksException = ex;
                }
            });
            foreign.Start();
            foreign.Join();
            stayedSlabBacked = liveState.IsSlabBacked;
        }), SpecProvider, LimboLogs.Instance);
        vmRef = vm;
        PrepareMachineContexts(vm);

        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
            Assert.That(wasSlabBacked, Is.True);
            Assert.That(stayedSlabBacked, Is.True,
                "foreign-thread public access must not detach the active frame from its thread slab");
            Assert.That(memoryStacksException, Is.TypeOf<InvalidOperationException>(),
                "foreign-thread MemoryStacks on a slab-backed VmState must fail fast instead of racing with owner-thread slab lifecycle");
            Assert.That(initializeStacksException, Is.TypeOf<InvalidOperationException>(),
                "foreign-thread InitializeStacks on a slab-backed VmState must fail fast instead of racing with owner-thread slab lifecycle");
            Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x1111));
        }
    }

    [Test]
    public void Non_stock_VM_subclass_without_overrides_bypasses_slab()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        Address contractAddr = TestItem.AddressD;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0)
            .Op(Instruction.BLOCKHASH)
            .Op(Instruction.POP)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        bool callbackRan = false;
        bool wasSlabBacked = true;
        bool hadDataStack = false;
        PlainSubclassVirtualMachine? vmRef = null;
        using PlainSubclassVirtualMachine vm = new(new CallbackBlockhashProvider(() =>
        {
            callbackRan = true;
            wasSlabBacked = vmRef!.VmState.IsSlabBacked;
            hadDataStack = vmRef.VmState.DataStack is not null;
        }), SpecProvider, LimboLogs.Instance);
        vmRef = vm;
        PrepareMachineContexts(vm);

        using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> top = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
            Assert.That(callbackRan, Is.True);
            Assert.That(wasSlabBacked, Is.False, "any non-stock VirtualMachine<EthereumGasPolicy> subclass must fail closed onto managed backing");
            Assert.That(hadDataStack, Is.True);
            Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x1111));
        }
    }

    private sealed class PlainSubclassVirtualMachine(
        IBlockhashProvider? blockHashProvider,
        ISpecProvider? specProvider,
        ILogManager? logManager)
        : VirtualMachine<EthereumGasPolicy>(blockHashProvider, specProvider, logManager);

    [Test]
    public void Toggling_storage_and_blockhash_tracer_flags_use_transaction_entry_snapshot()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // SLOAD contract: push 0x1111, SLOAD slot 1 (triggers LoadOperationStorage), return stack[0].
        Address sloadAddr = TestItem.AddressD;
        DeployContract(sloadAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)1)
            .Op(Instruction.SLOAD)
            .Op(Instruction.POP)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        // BLOCKHASH contract: push 0x1111, BLOCKHASH 0 (triggers ReportBlockHash when entry snapshot is true), return stack[0].
        Address blockHashAddr = TestItem.AddressE;
        DeployContract(blockHashAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0)
            .Op(Instruction.BLOCKHASH)
            .Op(Instruction.POP)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        CodeInfo sloadCode = CodeInfoRepository.GetCachedCodeInfo(sloadAddr, false, Spec, out _);
        CodeInfo blockHashCode = CodeInfoRepository.GetCachedCodeInfo(blockHashAddr, false, Spec, out _);

        bool sloadCallbackRan = false;
        bool sloadWasSlabBacked = true;
        using EthereumVirtualMachine sloadVm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(sloadVm);
        OneShotStorageTracer sloadTracer = new(() =>
        {
            sloadCallbackRan = true;
            sloadWasSlabBacked = sloadVm.VmState.IsSlabBacked;
            WriteSlabWord(sloadVm.VmState.MemoryStacks(1).Span, 0, (UInt256)0x7777);
        });
        using ExecutionEnvironment sloadEnv = ExecutionEnvironment.Rent(sloadCode, sloadAddr, TestItem.AddressA, sloadAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> sloadTop = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, sloadEnv, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate sloadSub = sloadVm.ExecuteTransaction<OffFlag>(sloadTop, TestState, sloadTracer);

        bool blockHashCallbackRan = false;
        bool blockHashWasSlabBacked = true;
        using EthereumVirtualMachine blockHashVm = new(new CallbackBlockhashProvider(() => { }), SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(blockHashVm);
        OneShotBlockHashTracer blockHashTracer = new(initialTrue: true, () =>
        {
            blockHashCallbackRan = true;
            blockHashWasSlabBacked = blockHashVm.VmState.IsSlabBacked;
            WriteSlabWord(blockHashVm.VmState.MemoryStacks(1).Span, 0, (UInt256)0x8888);
        });
        using ExecutionEnvironment bhEnv = ExecutionEnvironment.Rent(blockHashCode, blockHashAddr, TestItem.AddressA, blockHashAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> bhTop = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, bhEnv, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate bhSub = blockHashVm.ExecuteTransaction<OffFlag>(bhTop, TestState, blockHashTracer);

        // Reverse toggle: false on entry snapshot, true afterward -> slab-backed and BLOCKHASH must not call ReportBlockHash.
        bool lateBlockHashCallbackRan = false;
        bool lateWasSlabBacked = false;
        EthereumVirtualMachine? lateVmRef = null;
        using EthereumVirtualMachine lateBlockHashVm = new(new CallbackBlockhashProvider(() =>
        {
            lateWasSlabBacked = lateVmRef!.VmState.IsSlabBacked;
        }), SpecProvider, LimboLogs.Instance);
        lateVmRef = lateBlockHashVm;
        PrepareMachineContexts(lateBlockHashVm);
        OneShotBlockHashTracer lateBlockHashTracer = new(initialTrue: false, () => lateBlockHashCallbackRan = true);
        using ExecutionEnvironment lateEnv = ExecutionEnvironment.Rent(blockHashCode, blockHashAddr, TestItem.AddressA, blockHashAddr, 0, 0, default);
        using VmState<EthereumGasPolicy> lateTop = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, lateEnv, new StackAccessTracker(), TestState.TakeSnapshot());
        TransactionSubstate lateSub = lateBlockHashVm.ExecuteTransaction<OffFlag>(lateTop, TestState, lateBlockHashTracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sloadSub.IsError || sloadSub.ShouldRevert, Is.False);
            Assert.That(sloadCallbackRan, Is.True);
            Assert.That(sloadWasSlabBacked, Is.False,
                "slab eligibility must use the transaction-entry VmTracerFlags.IsTracingOpLevelStorage snapshot");
            Assert.That(new UInt256(sloadSub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x7777),
                "SLOAD LoadOperationStorage edits must write through when entry snapshot enabled op-level storage tracing");

            Assert.That(bhSub.IsError || bhSub.ShouldRevert, Is.False);
            Assert.That(blockHashCallbackRan, Is.True);
            Assert.That(blockHashWasSlabBacked, Is.False,
                "slab eligibility must use the transaction-entry VmTracerFlags.IsTracingBlockHash snapshot");
            Assert.That(new UInt256(bhSub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x8888),
                "BLOCKHASH ReportBlockHash edits must write through when entry snapshot enabled blockhash tracing");

            Assert.That(lateSub.IsError || lateSub.ShouldRevert, Is.False);
            Assert.That(lateWasSlabBacked, Is.True);
            Assert.That(lateBlockHashCallbackRan, Is.False,
                "BLOCKHASH dispatch must use the transaction-entry VmTracerFlags.IsTracingBlockHash snapshot rather than re-reading the tracer");
            Assert.That(new UInt256(lateSub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x1111));
        }
    }

    private sealed class OneShotStorageTracer(Action onLoad) : TxTracer
    {
        private bool _firstRead = true;

        public override bool IsTracingOpLevelStorage
        {
            get
            {
                bool value = _firstRead;
                _firstRead = false;
                return value;
            }
        }

        public override void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value) => onLoad();
    }

    private sealed class OneShotBlockHashTracer(bool initialTrue, Action onBlockHash) : TxTracer
    {
        private bool _firstRead = true;

        public override bool IsTracingBlockHash
        {
            get
            {
                bool value = _firstRead ? initialTrue : !initialTrue;
                _firstRead = false;
                return value;
            }
        }

        public override void ReportBlockHash(Core.Crypto.Hash256 blockHash) => onBlockHash();
    }

    [Test]
    public void Custom_IGasPolicy_ApplyStorageTransitionAccounting_edits_write_through_on_managed_backing()
    {
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }

        // Push 0x1111, execute SSTORE (invoking CustomAccountingGasPolicy.ApplyStorageTransitionAccounting with live VM),
        // then return stack[0]. Because custom IGasPolicy bypasses StackSlab, live edits write through to the active stack.
        Address contractAddr = TestItem.AddressD;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0x2222)
            .PushData((UInt256)1)
            .Op(Instruction.SSTORE)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(contractAddr, false, Spec, out _);
        bool hookInvoked = false;
        bool wasSlabBacked = true;
        bool hadDataStack = false;
        CustomAccountingGasPolicy.OnStorageTransition = vm =>
        {
            hookInvoked = true;
            wasSlabBacked = vm.VmState.IsSlabBacked;
            hadDataStack = vm.VmState.DataStack is not null;
            WriteSlabWord(vm.VmState.MemoryStacks(1).Span, 0, (UInt256)0x7777);
        };

        try
        {
            using VirtualMachine<CustomAccountingGasPolicy> vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
            PrepareMachineContexts(vm);
            using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
            using VmState<CustomAccountingGasPolicy> top = VmState<CustomAccountingGasPolicy>.RentTopLevel(
                CustomAccountingGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, new StackAccessTracker(), TestState.TakeSnapshot());
            TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
                Assert.That(hookInvoked, Is.True);
                Assert.That(wasSlabBacked, Is.False, "custom IGasPolicy must bypass StackSlab");
                Assert.That(hadDataStack, Is.True);
                Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x7777),
                    "live edits from custom IGasPolicy.ApplyStorageTransitionAccounting must write through on managed backing");
            }
        }
        finally
        {
            CustomAccountingGasPolicy.OnStorageTransition = null;
        }
    }

    private struct CustomAccountingGasPolicy : IGasPolicy<CustomAccountingGasPolicy>
    {
        private EthereumGasPolicy _inner;

        [ThreadStatic]
        internal static Action<VirtualMachine<CustomAccountingGasPolicy>>? OnStorageTransition;

        public static CustomAccountingGasPolicy FromULong(ulong value) =>
            new() { _inner = EthereumGasPolicy.FromULong(value) };

        public static ulong GetRemainingGas(in CustomAccountingGasPolicy gas) =>
            EthereumGasPolicy.GetRemainingGas(in gas._inner);

        public static void ClearExecutionGas(ref CustomAccountingGasPolicy gas) =>
            EthereumGasPolicy.ClearExecutionGas(ref gas._inner);

        public static bool TryConsumeSelfDestructGas(ref CustomAccountingGasPolicy gas) =>
            EthereumGasPolicy.TryConsumeSelfDestructGas(ref gas._inner);

        public static void Refund(ref CustomAccountingGasPolicy gas, in CustomAccountingGasPolicy childGas) =>
            EthereumGasPolicy.Refund(ref gas._inner, in childGas._inner);

        public static bool TryConsumeAccountAccessGasWithDelegation(
            ref CustomAccountingGasPolicy gas,
            IReleaseSpec spec,
            ref readonly StackAccessTracker accessTracker,
            Address address,
            Address? delegated) =>
            EthereumGasPolicy.TryConsumeAccountAccessGasWithDelegation(ref gas._inner, spec, in accessTracker, address, delegated);

        public static bool TryConsumeAccountAccessGas(
            ref CustomAccountingGasPolicy gas,
            IReleaseSpec spec,
            ref readonly StackAccessTracker accessTracker,
            Address address,
            AccountAccessKind kind = AccountAccessKind.Default) =>
            EthereumGasPolicy.TryConsumeAccountAccessGas(ref gas._inner, spec, in accessTracker, address, kind);

        public static bool TryConsumeStorageAccessGas(
            ref CustomAccountingGasPolicy gas,
            ref readonly StackAccessTracker accessTracker,
            in StorageCell storageCell,
            StorageAccessType storageAccessType,
            IReleaseSpec spec) =>
            EthereumGasPolicy.TryConsumeStorageAccessGas(ref gas._inner, in accessTracker, in storageCell, storageAccessType, spec);

        public static bool UpdateMemoryCost(ref CustomAccountingGasPolicy gas, in UInt256 position, in UInt256 length, ref EvmPooledMemory memory) =>
            EthereumGasPolicy.UpdateMemoryCost(ref gas._inner, in position, in length, ref memory);

        public static bool UpdateGas(ref CustomAccountingGasPolicy gas, ulong gasCost) =>
            EthereumGasPolicy.UpdateGas(ref gas._inner, gasCost);

        public static bool TryConsumeStateAndExecutionGas(ref CustomAccountingGasPolicy gas, long stateGasCost, ulong executionGasCost) =>
            EthereumGasPolicy.TryConsumeStateAndExecutionGas(ref gas._inner, stateGasCost, executionGasCost);

        public static void UpdateGasUp(ref CustomAccountingGasPolicy gas, ulong refund) =>
            EthereumGasPolicy.UpdateGasUp(ref gas._inner, refund);

        public static bool TryConsumeStorageWrite<TEip8037, TIsSlotCreation>(ref CustomAccountingGasPolicy gas, IReleaseSpec spec)
            where TEip8037 : struct, IFlag
            where TIsSlotCreation : struct, IFlag =>
            EthereumGasPolicy.TryConsumeStorageWrite<TEip8037, TIsSlotCreation>(ref gas._inner, spec);

        public static EvmExceptionType ApplyStorageTransitionAccounting(
            ref CustomAccountingGasPolicy gas,
            VirtualMachine<CustomAccountingGasPolicy> vm,
            in StorageCell cell,
            in UInt256 currentValue,
            in UInt256 newValue)
        {
            OnStorageTransition?.Invoke(vm);
            return EvmExceptionType.None;
        }

        public static bool TryConsumeCallValueTransfer(ref CustomAccountingGasPolicy gas) =>
            EthereumGasPolicy.TryConsumeCallValueTransfer(ref gas._inner);

        public static bool TryConsumeCallValueTransferEip2780(ref CustomAccountingGasPolicy gas) =>
            EthereumGasPolicy.TryConsumeCallValueTransferEip2780(ref gas._inner);

        public static bool TryConsumeNewAccountCreation<TEip8037>(ref CustomAccountingGasPolicy gas)
            where TEip8037 : struct, IFlag =>
            EthereumGasPolicy.TryConsumeNewAccountCreation<TEip8037>(ref gas._inner);

        public static bool TryConsumeLogEmission(ref CustomAccountingGasPolicy gas, ulong topicCount, ulong dataSize) =>
            EthereumGasPolicy.TryConsumeLogEmission(ref gas._inner, topicCount, dataSize);

        public static CustomAccountingGasPolicy Max(in CustomAccountingGasPolicy a, in CustomAccountingGasPolicy b) =>
            new() { _inner = EthereumGasPolicy.Max(in a._inner, in b._inner) };

        public static IntrinsicGas<CustomAccountingGasPolicy> CalculateIntrinsicGas(Transaction tx, IReleaseSpec spec, ulong blockGasLimit)
        {
            IntrinsicGas<EthereumGasPolicy> inner = EthereumGasPolicy.CalculateIntrinsicGas(tx, spec, blockGasLimit);
            return new IntrinsicGas<CustomAccountingGasPolicy>(
                new CustomAccountingGasPolicy { _inner = inner.Standard },
                new CustomAccountingGasPolicy { _inner = inner.FloorGas });
        }

        public static bool TryCreateAvailableFromIntrinsic(
            ulong gasLimit,
            in CustomAccountingGasPolicy intrinsicGas,
            IReleaseSpec spec,
            out CustomAccountingGasPolicy available,
            bool capExecutionGas = true)
        {
            bool ok = EthereumGasPolicy.TryCreateAvailableFromIntrinsic(gasLimit, in intrinsicGas._inner, spec, out EthereumGasPolicy innerAvail, capExecutionGas);
            available = new CustomAccountingGasPolicy { _inner = innerAvail };
            return ok;
        }

        public static bool TryConsumeDataCopyGas(ref CustomAccountingGasPolicy gas, IReleaseSpec spec, bool isExternalCode, ulong words) =>
            EthereumGasPolicy.TryConsumeDataCopyGas(ref gas._inner, spec, isExternalCode, words);
    }

    private sealed class CallbackBlockhashProvider(Action onGetBlockhash) : IBlockhashProvider
    {
        public Core.Crypto.Hash256? GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec)
        {
            onGetBlockhash();
            return Core.Crypto.Hash256.Zero;
        }

        public System.Threading.Tasks.Task Prefetch(BlockHeader currentBlock, CancellationToken token) =>
            System.Threading.Tasks.Task.CompletedTask;
    }

    private sealed class FatalFilterVirtualMachine(
        IBlockhashProvider? blockHashProvider,
        ISpecProvider? specProvider,
        ILogManager? logManager,
        Action<VirtualMachine<EthereumGasPolicy>> onFatalCheck)
        : VirtualMachine<EthereumGasPolicy>(blockHashProvider, specProvider, logManager)
    {
        protected override bool IsFatalExecutionException(Exception exception)
        {
            onFatalCheck(this);
            return true;
        }
    }

    private sealed class InstructionErrorInspectTracer(Action onError) : TxTracer
    {
        public override bool IsTracingInstructions => true;

        public override void ReportOperationError(EvmExceptionType error) => onError();
    }

    private sealed class CustomCancelableEditTracer(Action onPoll) : TxTracer, ITxTracer
    {
        bool ITxTracer.IsCancelable => true;

        bool ITxTracer.IsCancelled
        {
            get
            {
                onPoll();
                return false;
            }
        }
    }

    private sealed class ChildCompletedVirtualMachine(
        IBlockhashProvider? blockHashProvider,
        ISpecProvider? specProvider,
        ILogManager? logManager,
        Action<VmState<EthereumGasPolicy>> onChildCompleted)
        : VirtualMachine<EthereumGasPolicy>(blockHashProvider, specProvider, logManager)
    {
        protected override void OnChildFrameCompleted(
            VmState<EthereumGasPolicy> childState,
            EvmExceptionType exceptionType,
            bool shouldRevert,
            ReadOnlyMemory<byte> output)
        {
            onChildCompleted(childState);
            base.OnChildFrameCompleted(childState, exceptionType, shouldRevert, output);
        }
    }

    private sealed class ReceiptOnlyTracer : TxTracer
    {
        public override bool IsTracingReceipt => true;
    }

#pragma warning disable NMEVM0001
    private sealed class MemoryEditingFrameRunner(Action onRun) : FrameCodeRunner<EthereumGasPolicy>
    {
        protected internal override EvmExceptionType Run(
            VirtualMachine<EthereumGasPolicy> vm,
            CodeInfo codeInfo,
            OpcodeBodySet bodies,
            scoped ref EvmStack stack,
            scoped ref EthereumGasPolicy gas,
            ref nint programCounter,
            ref int opCodesSincePoll,
            FrameRunFlags flags)
        {
            onRun();
            // Execute the leading PUSH2 0x1111 at PC=0 with matching gas, PC, and opcode accounting.
            if (!EthereumGasPolicy.UpdateGas(ref gas, GasCostOf.VeryLow))
            {
                return EvmExceptionType.OutOfGas;
            }

            stack.PushUInt32<OffFlag, OnFlag>(0x1111);
            programCounter += 3;
            opCodesSincePoll++;
            vm.OpCodeCount++;
            vm.VmState.DataStackHead = (int)stack.Head;

            Memory<byte> view = vm.VmState.MemoryStacks(1);
            WriteSlabWord(view.Span, 0, (UInt256)0x7777);
            return Declined;
        }
    }
#pragma warning restore NMEVM0001

    private sealed class PrecompileCheckVirtualMachine(
        IBlockhashProvider? blockHashProvider,
        ISpecProvider? specProvider,
        ILogManager? logManager,
        Action<VirtualMachine<EthereumGasPolicy>> onPrecompileCheck)
        : VirtualMachine<EthereumGasPolicy>(blockHashProvider, specProvider, logManager)
    {
        protected internal override bool CanExecutePrecompileCallDirectly(IPrecompile precompile, Address codeSource)
        {
            onPrecompileCheck(this);
            return base.CanExecutePrecompileCallDirectly(precompile, codeSource);
        }
    }

    private sealed class LogEditTracer(Action onLog) : TxTracer
    {
        public override bool IsTracingLogs => true;

        public override void ReportLog(LogEntry log) => onLog();
    }

    private sealed class HookedVirtualMachine : VirtualMachine<EthereumGasPolicy>
    {
        private readonly Action<VirtualMachine<EthereumGasPolicy>, VmState<EthereumGasPolicy>>? _onFrameInit;

        public HookedVirtualMachine(
            IBlockhashProvider? blockHashProvider,
            ISpecProvider? specProvider,
            ILogManager? logManager,
            Action<VirtualMachine<EthereumGasPolicy>, VmState<EthereumGasPolicy>>? onFrameInit = null,
            bool optInToSlab = true)
            : base(blockHashProvider, specProvider, logManager)
        {
            _onFrameInit = onFrameInit;
            if (optInToSlab)
            {
                EnableStackSlabForTestSubclass();
            }
        }

        protected override bool TryExecuteFrameInitialization(VmState<EthereumGasPolicy> currentState, out CallResult result)
        {
            _onFrameInit?.Invoke(this, currentState);
            result = default;
            return false;
        }
    }

    private sealed class FrameInitStagingVirtualMachine : VirtualMachine<EthereumGasPolicy>
    {
        private bool _staged;

        public FrameInitStagingVirtualMachine(
            IBlockhashProvider? blockHashProvider,
            ISpecProvider? specProvider,
            ILogManager? logManager)
            : base(blockHashProvider, specProvider, logManager) =>
            EnableStackSlabForTestSubclass();

        protected override bool TryExecuteFrameInitialization(VmState<EthereumGasPolicy> currentState, out CallResult result)
        {
            if (!_staged && currentState.IsTopLevel && !currentState.IsContinuation)
            {
                _staged = true;
                ExecutionEnvironment childEnv = ExecutionEnvironment.Rent(
                    CodeInfo.Empty,
                    TestItem.AddressF,
                    currentState.Env.ExecutingAccount,
                    TestItem.AddressF,
                    callDepth: 1,
                    value: 0,
                    inputData: default);
                VmState<EthereumGasPolicy> childState = VmState<EthereumGasPolicy>.RentFrame(
                    EthereumGasPolicy.FromULong(50_000),
                    outputDestination: 0,
                    outputLength: 0,
                    ExecutionType.CALL,
                    isStatic: false,
                    isCreateOnPreExistingAccount: false,
                    childEnv,
                    in currentState.AccessTracker,
                    WorldState.TakeSnapshot());
                result = new CallResult(childState);
                return true;
            }

            result = default;
            return false;
        }
    }
}
