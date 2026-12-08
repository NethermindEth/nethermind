// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Consensus.Stateless;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Facade.Simulate;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Core.Collections;
using Nethermind.State.Repositories;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[TestFixture]
[NonParallelizable]
public class StackSlabTests : VirtualMachineTestsBase
{
    private static readonly Address RecursiveContract = TestItem.AddressC;
    private static readonly Address DeepWideContract = TestItem.AddressD;

    [SetUp]
    public override void Setup()
    {
        base.Setup();
        if (!StackSlab.IsSupported)
        {
            Assert.Ignore("StackSlab requires 64-bit Windows, Linux, or macOS on x64/ARM64.");
        }
    }

    [Test]
    public void Slab_commits_lazily_tracks_memory_pressure_and_trims_on_release()
    {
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
        DeployContract(RecursiveContract, BuildRecursiveCheckContract(RecursiveContract, liveWordsPerFrame: 12));
        // A slab still committed by an earlier deep transaction on this thread would hide how much of it this recursion used.
        Assert.That(StackSlab.CurrentThreadSlab?.TryRetireThreadSlab() ?? true, Is.True);

        const int depth = 64;
        StackRecordingTracer? tracer = traced ? new StackRecordingTracer() : null;
        TopLevelOutcome substate = ExecuteContract(RecursiveContract, ((UInt256)depth).ToBigEndian(), tracer ?? (ITxTracer)NullTxTracer.Instance);
        StackSlab? slab = StackSlab.CurrentThreadSlab;
        if (!traced)
        {
            Assert.That(slab, Is.Not.Null);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError, Is.False);
            Assert.That(substate.ShouldRevert, Is.False);
            Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(depth, liveWordsPerFrame: 12)));
            foreach (VmState<EthereumGasPolicy>? cached in Machine.FrameCache)
            {
                if (cached is not null)
                {
                    Assert.That(cached.IsSlabBacked, Is.False, "cached frames must detach from slab on dispose");
                    if (!traced)
                    {
                        Assert.That(cached.DataStack, Is.Null, "slab-backed cached frames must not retain 32 KiB pinned DataStack arrays");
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
                Assert.That(slab!.IsInUse, Is.False, "slab must be released after transaction");
                // Each child starts right above its parent's 13 live words, so the deepest frame ends at 59,456 B.
                Assert.That(slab.CommittedBytes, Is.LessThanOrEqualTo(StackSlab.DefaultCommitGranularity),
                    "child frames must pack above the parent's live words, not a whole stack window apart");
            }
        }

        if (traced)
        {
            // A subsequent untraced transaction reclaims cached fallback arrays back to StackPool and runs on the slab.
            TopLevelOutcome followUp = ExecuteContract(RecursiveContract, ((UInt256)depth).ToBigEndian(), NullTxTracer.Instance);
            StackSlab? followUpSlab = StackSlab.CurrentThreadSlab;
            Assert.That(followUpSlab, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(followUp.IsError || followUp.ShouldRevert, Is.False);
                Assert.That(new UInt256(followUp.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(depth, liveWordsPerFrame: 12)));
                Assert.That(followUpSlab!.IsInUse, Is.False);
                Assert.That(followUpSlab.BaseAddress - followUpSlab.ReservationBaseAddress,
                    Is.EqualTo((nint)StackSlab.DefaultCommitGranularity),
                    "slot 0 must sit directly above the leading uncommitted guard chunk");
                foreach (VmState<EthereumGasPolicy>? cached in Machine.FrameCache)
                {
                    if (cached is not null)
                    {
                        Assert.That(cached.DataStack, Is.Null, "follow-up untraced tx must reclaim cached fallback arrays onto the slab");
                    }
                }
            }
        }
    }

    [Test]
    public void Deep_wide_stack_commits_above_retain_limit_and_trims_after_transaction()
    {
        // 48 frames * 200 live words * 32 B = 307,200 B + 32,832 B child headroom > 256 KiB DefaultRetainCommittedBytes,
        // so hysteresis keeps it warm across active deep txs then trims after DefaultTrimHysteresis shallow txs.
        const int liveWordsPerFrame = 200;
        const int depth = 48;
        DeployContract(DeepWideContract, BuildRecursiveCheckContract(DeepWideContract, liveWordsPerFrame));

        int peakCommittedBytes = 0;
        StackSlab? peakSlab = null;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, _) =>
        {
            StackSlab? slab = StackSlab.CurrentThreadSlab;
            int committed = slab?.CommittedBytes ?? 0;
            if (committed > peakCommittedBytes)
            {
                peakCommittedBytes = committed;
                peakSlab = slab;
            }
        });
        TopLevelOutcome substate = ExecuteOnMachine(vm, DeepWideContract, ((UInt256)depth).ToBigEndian(), NullTxTracer.Instance);
        StackSlab? slabAfterFirstDeep = StackSlab.CurrentThreadSlab;
        int committedAfterFirstDeep = slabAfterFirstDeep?.CommittedBytes ?? 0;

        // A consecutive shallow burst of DefaultTrimHysteresis transactions trims (or retires on Linux) the oversized slab.
        for (int i = 0; i < StackSlab.DefaultTrimHysteresis; i++)
        {
            TopLevelOutcome shallow = ExecuteContract(DeepWideContract, ((UInt256)1).ToBigEndian(), NullTxTracer.Instance);
            Assert.That(shallow.IsError || shallow.ShouldRevert, Is.False);
        }

        StackSlab? slabAfterTrim = StackSlab.CurrentThreadSlab;
        Assert.That(OperatingSystem.IsLinux() ? peakSlab : slabAfterTrim, Is.Not.Null);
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
                Assert.That(slabAfterTrim, Is.Null, "oversized Linux thread slab must retire after hysteresis expires");
                Assert.That(peakSlab!.BaseAddress, Is.EqualTo(nint.Zero));
                Assert.That(peakSlab.CommittedBytes, Is.Zero);
                Assert.That(peakSlab.ReportedMemoryPressure, Is.Zero);
            }
            else
            {
                Assert.That(slabAfterTrim!.CommittedBytes, Is.EqualTo(StackSlab.DefaultRetainCommittedBytes),
                    "slab must trim committed pages back to retain ceiling after consecutive shallow transactions");
                Assert.That(slabAfterTrim.ReportedMemoryPressure, Is.EqualTo(StackSlab.DefaultRetainCommittedBytes));
                Assert.That(slabAfterTrim.IsInUse, Is.False);
            }
        }

        // Follow-up shallow transaction executes cleanly (re-allocating a fresh 64 KiB slab on Linux).
        TopLevelOutcome followUp = ExecuteContract(DeepWideContract, ((UInt256)1).ToBigEndian(), NullTxTracer.Instance);
        StackSlab? followUpSlab = StackSlab.CurrentThreadSlab;
        Assert.That(followUpSlab, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(followUp.IsError || followUp.ShouldRevert, Is.False);
            Assert.That(new UInt256(followUp.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(1, liveWordsPerFrame)));
            Assert.That(followUpSlab!.CommittedBytes, Is.LessThanOrEqualTo(StackSlab.DefaultRetainCommittedBytes));
        }
    }

    [Test]
    public void Reentrant_transaction_on_same_thread_falls_back_cleanly_without_corrupting_outer_stack()
    {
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
                TopLevelOutcome innerSub = ExecuteOnMachine(innerVm, RecursiveContract, ((UInt256)3).ToBigEndian(), NullTxTracer.Instance);
                Assert.That(innerSub.IsError || innerSub.ShouldRevert, Is.False);
                innerResult = new UInt256(innerSub.Output.Span, isBigEndian: true);
            }
        });

        try
        {
            TopLevelOutcome outerSub = ExecuteOnMachine(outerVm, RecursiveContract, ((UInt256)4).ToBigEndian(), NullTxTracer.Instance);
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
            Assert.That(innerVm.FrameCache[1]?.DataStack, Is.Not.Null, "re-entrant inner VM populated cached fallback DataStack");
            TopLevelOutcome followUp = ExecuteOnMachine(innerVm, RecursiveContract, ((UInt256)4).ToBigEndian(), NullTxTracer.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(followUp.IsError, Is.False);
                Assert.That(followUp.ShouldRevert, Is.False);
                Assert.That(new UInt256(followUp.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(4, 8)));
                Assert.That(innerVm.FrameCache[1]?.DataStack, Is.Null,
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

        Assert.That(StackSlab.CurrentThreadSlab, Is.Not.Null);
        Assert.That(StackSlab.CurrentThreadSlab!.IsInUse, Is.False, "exceptional unwind must release the thread slab");

        // Subsequent transaction on the same thread reuses the slab cleanly.
        TopLevelOutcome next = ExecuteContract(RecursiveContract, ((UInt256)4).ToBigEndian(), NullTxTracer.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.IsError || next.ShouldRevert, Is.False);
            Assert.That(new UInt256(next.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(4, 8)));
        }
    }

    [Test]
    public void Preinitialized_top_level_data_stack_coexists_with_slab_backed_children()
    {
        DeployContract(RecursiveContract, BuildRecursiveCheckContract(RecursiveContract, liveWordsPerFrame: 6));

        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(RecursiveContract, false, Spec, out _);
        byte[] input = ((UInt256)4).ToBigEndian();
        using TopLevelScope<EthereumGasPolicy> topLevelScope = RentTopLevel(codeInfo, RecursiveContract, gas: 10_000_000, input: input);
        VmState<EthereumGasPolicy> topLevel = topLevelScope.State;

        // Pre-allocate fallback DataStack before ExecuteTransaction runs.
        topLevel.InitializeStacks(codeInfo.ExecutionCodeSpan, out _);
        byte[]? initialDataStack = topLevel.DataStack;
        Assert.That(initialDataStack, Is.Not.Null);

        // Verify on stock EthereumVirtualMachine that preinitialized topLevel coexists with slab-backed children
        // without retaining pooled DataStacks on child FrameCache entries.
        PrepareMachineContexts(Machine);
        using TopLevelScope<EthereumGasPolicy> topStockScope = RentTopLevel(codeInfo, RecursiveContract, gas: 10_000_000, input: input);
        VmState<EthereumGasPolicy> topStock = topStockScope.State;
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
            Assert.That(Machine.FrameCache[1], Is.Not.Null);
            Assert.That(StackSlab.CurrentThreadSlab, Is.Not.Null);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stockSubstate.IsError || stockSubstate.ShouldRevert, Is.False);
            Assert.That(new UInt256(stockSubstate.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(4, 6)));
            Assert.That(topStock.DataStack, Is.SameAs(stockInitialDataStack));
            Assert.That(Machine.FrameCache[1]!.DataStack, Is.Null, "slab-backed child frames must not retain pooled DataStacks on stock VMs");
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
        using TopLevelScope<EthereumGasPolicy> scopeA = RentTopLevel(pushThreeA);
        VmState<EthereumGasPolicy> topA = scopeA.State;
        TransactionSubstate subA = Machine.ExecuteTransaction<OffFlag>(topA, TestState, NullTxTracer.Instance);

        // Keep topA undisposed and run a second transaction on the same thread, overwriting slab offset 0.
        using TopLevelScope<EthereumGasPolicy> scopeB = RentTopLevel(pushThreeB);
        VmState<EthereumGasPolicy> topB = scopeB.State;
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
        using StackSlab slab = StackSlab.TryCreate(StackSlab.DefaultCommitGranularity * 2, StackSlab.DefaultCommitGranularity, StackSlab.DefaultCommitGranularity)!;
        using TopLevelScope<EthereumGasPolicy> scope = RentTopLevel(CodeInfo.Empty, TestItem.AddressA);
        VmState<EthereumGasPolicy> frame = scope.State;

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

        using TopLevelScope<EthereumGasPolicy> topLevelScope = RentTopLevel(codePush, pushTwo);
        VmState<EthereumGasPolicy> topLevel = topLevelScope.State;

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
                using TopLevelScope<EthereumGasPolicy> otherScope = RentTopLevel(codeOverwrite, overwrite);
                TransactionSubstate sub2 = vmA.ExecuteTransaction<OffFlag>(otherScope.State, TestState, NullTxTracer.Instance);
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

        using TopLevelScope<EthereumGasPolicy> topLevelScope = RentTopLevel(parentAddr);
        VmState<EthereumGasPolicy> topLevel = topLevelScope.State;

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
    public void MemoryStacks_on_suspended_parent_does_not_leak_child_stack_words()
    {
        // Parent leaves 1 live word (0x1111) on the slab at offset 0 when calling child; child pushes 0x9999 at
        // offset 32 (parent's next child offset) and calls an empty grandchild so hooks run while both frames are live.
        Address grandchildAddr = new("0x0000000000000000000000000000000000000066");
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(grandchildAddr, Prepare.EvmCode.Op(Instruction.STOP).Done);

        List<byte> childCode = [];
        PushUint(childCode, 0x9999);
        PushUint(childCode, 0);
        PushUint(childCode, 0);
        PushUint(childCode, 0);
        PushUint(childCode, 0);
        PushUint(childCode, 0);
        childCode.Add((byte)Instruction.PUSH20);
        childCode.AddRange(grandchildAddr.Bytes);
        PushUint(childCode, 20_000);
        childCode.Add((byte)Instruction.CALL);
        childCode.Add((byte)Instruction.POP);
        PushUint(childCode, 0);
        childCode.Add((byte)Instruction.MSTORE);
        PushUint(childCode, 32);
        PushUint(childCode, 0);
        childCode.Add((byte)Instruction.RETURN);
        DeployContract(childAddr, childCode.ToArray());

        List<byte> parentCode = [];
        PushUint(parentCode, 0x1111);
        PushUint(parentCode, 32);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.PUSH20);
        parentCode.AddRange(childAddr.Bytes);
        PushUint(parentCode, 50_000);
        parentCode.Add((byte)Instruction.CALL);
        parentCode.Add((byte)Instruction.POP);
        PushUint(parentCode, 32);
        PushUint(parentCode, 0);
        parentCode.Add((byte)Instruction.RETURN);
        DeployContract(parentAddr, parentCode.ToArray());

        PrepareMachineContexts(Machine);
        CodeInfo codeParent = CodeInfoRepository.GetCachedCodeInfo(parentAddr, false, Spec, out _);

        // Poison a pooled stack so any unzeroed tail slot during suspended materialization would stand out.
        byte[] dirtyPool = StackPool.RentStacks();
        dirtyPool.AsSpan().Fill(0xCC);
        StackPool.ReturnStacks(dirtyPool);

        // 1. Direct MemoryStacks(2) on a suspended slab-backed parent must materialize only live slot 0 and zero slot 1.
        using TopLevelScope<EthereumGasPolicy> parentMemScope = RentTopLevel(codeParent, parentAddr);
        VmState<EthereumGasPolicy> parentMem = parentMemScope.State;
        bool memParentWasSlabBacked = false;
        bool memCaptured = false;
        Memory<byte> parentMemoryStacksWhileSlab = default;
        using HookedVirtualMachine vmMem = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            if (!memCaptured && state.Env.CallDepth == 2)
            {
                memCaptured = true;
                memParentWasSlabBacked = parentMem.IsSlabBacked;
                parentMemoryStacksWhileSlab = parentMem.MemoryStacks(2).ToArray();
            }
        });
        PrepareMachineContexts(vmMem);
        TransactionSubstate subMem = vmMem.ExecuteTransaction<OffFlag>(parentMem, TestState, NullTxTracer.Instance);

        // 2. Public InitializeStacks on a suspended slab-backed parent must detach parent off-slab without corrupting child's live 0x9999.
        using TopLevelScope<EthereumGasPolicy> parentScope = RentTopLevel(codeParent, parentAddr);
        VmState<EthereumGasPolicy> parent = parentScope.State;
        bool parentWasSlabBacked = false;
        bool childWasSlabBacked = false;
        bool childStillSlabBackedAfterParentWrite = false;
        bool parentDetachedAfterInit = false;
        bool captured = false;
        UInt256 poppedSavedWordFromPublicStack = default;
        Memory<byte> parentSnapshotAfterInit = default;
        using HookedVirtualMachine vm1 = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (vm, state) =>
        {
            if (!captured && state.Env.CallDepth == 2)
            {
                captured = true;
                VmState<EthereumGasPolicy> child = vm.FrameCache[1]!;
                parentWasSlabBacked = parent.IsSlabBacked;
                childWasSlabBacked = child.IsSlabBacked;

                parent.InitializeStacks(default, out EvmStack parentWritable);
                parentWritable.PopUInt256(out poppedSavedWordFromPublicStack);
                parentSnapshotAfterInit = parent.MemoryStacks(2).ToArray();
                parentWritable.PushUInt32<OffFlag, OnFlag>(0x7777);
                parentWritable.PushUInt32<OffFlag, OnFlag>(0x8888);
                parentDetachedAfterInit = !parent.IsSlabBacked && parent.DataStack is not null;
                childStillSlabBackedAfterParentWrite = child.IsSlabBacked;
            }
        });
        PrepareMachineContexts(vm1);
        TransactionSubstate sub = vm1.ExecuteTransaction<OffFlag>(parent, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(subMem.IsError || subMem.ShouldRevert, Is.False);
            Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
            Assert.That(memCaptured, Is.True);
            Assert.That(memParentWasSlabBacked, Is.True);
            Assert.That(captured, Is.True);
            Assert.That(parentWasSlabBacked, Is.True);
            Assert.That(childWasSlabBacked, Is.True);
            Assert.That(childStillSlabBackedAfterParentWrite, Is.True);
            Assert.That(ReadSlabWord(parentMemoryStacksWhileSlab.Span, 0), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(parentMemoryStacksWhileSlab.Span, 1), Is.EqualTo(UInt256.Zero),
                "MemoryStacks on a suspended slab-backed parent must not leak child words");
            Assert.That(poppedSavedWordFromPublicStack, Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(parentSnapshotAfterInit.Span, 0), Is.EqualTo((UInt256)0x1111));
            Assert.That(ReadSlabWord(parentSnapshotAfterInit.Span, 1), Is.EqualTo(UInt256.Zero));
            Assert.That(parentDetachedAfterInit, Is.True);
            Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x9999),
                "pushing onto suspended parent's InitializeStacks must not corrupt child's live stack word");
        }
    }

    [Test]
    public void MemoryStacks_matches_live_trace_stack_during_instruction_tracing()
    {
        Address contractAddr = TestItem.AddressE;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1234)
            .PushData((UInt256)0x5678)
            .Op(Instruction.STOP)
            .Done);

        PrepareMachineContexts(Machine);
        using TopLevelScope<EthereumGasPolicy> scope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> frame = scope.State;

        int observedComparisons = 0;
        bool everSlabBacked = false;
        bool allMatched = true;
        CallbackStackTracer tracer = new(stack =>
        {
            if (frame.IsSlabBacked)
            {
                everSlabBacked = true;
            }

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
            Assert.That(everSlabBacked, Is.False,
                "instruction-traced execution must bypass StackSlab onto managed backing");
            Assert.That(allMatched, Is.True,
                "MemoryStacks during active instruction tracing must match TraceStack live words");
        }
    }

    [Test]
    public void InitializeStacks_mid_instruction_during_tracing_preserves_parent_arithmetic_across_child_call([Values] bool holdSlabBusy)
    {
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
        TopLevelOutcome untraced = ExecuteContract(parentAddr, [], NullTxTracer.Instance);

        using TopLevelScope<EthereumGasPolicy> parentScope = RentTopLevel(parentAddr);
        VmState<EthereumGasPolicy> parent = parentScope.State;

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
    public void Child_refused_slab_commit_after_attachment_matches_managed_execution()
    {
        // A child frame attached past the reservation must run on StackPool backing, and its own child must still start
        // above the parent's live words, which stay on the slab across both calls.
        int pageSize = Environment.SystemPageSize;
        using StackSlab slab = StackSlab.TryCreate(StackPool.StackLength, pageSize, pageSize)
            ?? throw new InvalidOperationException("Could not reserve a test slab.");
        int parentWords = (slab.ReservedBytes - StackPool.StackLength) / EvmStack.WordSize + 1;
        // The stack overflows once it would reach MaxStackSize words, and 64 KiB pages leave too little room below that.
        Assume.That(parentWords + 7, Is.LessThan(EvmStack.MaxStackSize), "the parent's live words and CALL arguments must fit on its stack");

        Address grandchildAddr = new("0x00000000000000000000000000000000000000A4");
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        List<byte> grandchildCode = [];
        for (int i = 0; i < 16; i++)
        {
            grandchildCode.Add((byte)Instruction.PUSH32);
            grandchildCode.AddRange(Enumerable.Repeat((byte)0xFF, 32));
        }
        grandchildCode.Add((byte)Instruction.STOP);
        DeployContract(grandchildAddr, grandchildCode.ToArray());

        List<byte> childCode = [];
        AppendEmptyCall(childCode, grandchildAddr);
        childCode.Add((byte)Instruction.POP);
        childCode.Add((byte)Instruction.STOP);
        DeployContract(childAddr, childCode.ToArray());

        List<byte> parentCode = [];
        for (uint i = 1; i <= parentWords; i++)
        {
            PushUint(parentCode, i);
        }
        AppendEmptyCall(parentCode, childAddr);
        parentCode.Add((byte)Instruction.POP);
        parentCode.AddRange(Enumerable.Repeat((byte)Instruction.ADD, parentWords - 1));
        AppendReturnTopWord(parentCode);
        DeployContract(parentAddr, parentCode.ToArray());
        PrepareMachineContexts(Machine);

        // Holding the thread's slab keeps the reference run on StackPool backing throughout.
        StackSlab? held = StackSlab.TryAcquire();
        TopLevelOutcome managed;
        try
        {
            managed = ExecuteContract(parentAddr, [], NullTxTracer.Instance);
        }
        finally
        {
            held?.ReleaseTransaction();
        }

        using TopLevelScope<EthereumGasPolicy> parentScope = RentTopLevel(parentAddr, gas: 30_000_000);
        VmState<EthereumGasPolicy> parent = parentScope.State;
        bool grandchildStarted = false;
        bool parentOnSlab = false;
        bool? childOnSlab = null;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (m, state) =>
        {
            if (state.Env.CallDepth == 2)
            {
                grandchildStarted = true;
                parentOnSlab = parent.IsSlabBacked;
                childOnSlab = m.FrameCache[1]?.IsSlabBacked;
            }
        });
        PrepareMachineContexts(vm);

        StackSlab? prior = StackSlab.ExchangeThreadSlabForTest(slab);
        TransactionSubstate substate;
        try
        {
            substate = vm.ExecuteTransaction<OffFlag>(parent, TestState, NullTxTracer.Instance);
        }
        finally
        {
            StackSlab.ExchangeThreadSlabForTest(prior);
        }

        UInt256 expectedSum = (UInt256)(ulong)(parentWords * (parentWords + 1L) / 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(managed.IsError || managed.ShouldRevert, Is.False);
            Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
            Assert.That(grandchildStarted, Is.True);
            Assert.That(parentOnSlab, Is.True, "the parent must keep its live words on the slab");
            Assert.That(childOnSlab, Is.False, "the child's commit past the reservation must be refused");
            Assert.That(new UInt256(managed.Output.Span, isBigEndian: true), Is.EqualTo(expectedSum));
            Assert.That(substate.Output.ToArray(), Is.EqualTo(managed.Output.ToArray()),
                "the parent's live words must match managed execution after the refused child and its grandchild return");
        }
    }

    [Test]
    public void Concurrent_TryCommitUpTo_serializes_growth_and_pressure_accounting()
    {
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

        using TopLevelScope<EthereumGasPolicy> topAScope = RentTopLevel(contractA);
        VmState<EthereumGasPolicy> topA = topAScope.State;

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
        using TopLevelScope<EthereumGasPolicy> topBScope = RentTopLevel(contractB);
        VmState<EthereumGasPolicy> topB = topBScope.State;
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
                using TopLevelScope<EthereumGasPolicy> topLevelScope = RentTopLevel(parentCode, parentAddr);

                TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(topLevelScope.State, TestState, NullTxTracer.Instance);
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
        using TopLevelScope<EthereumGasPolicy> frameScope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> frame = frameScope.State;

        // Run 1 leaves frame retained on slab; Run 2 forces materialization (DataStack != null, _stackSlab == null, _isRetainedOnSlab == true).
        TransactionSubstate sub1 = Machine.ExecuteTransaction<OffFlag>(frame, TestState, NullTxTracer.Instance);
        using (TopLevelScope<EthereumGasPolicy> otherScope = RentTopLevel(overwriteAddr))
        {
            _ = Machine.ExecuteTransaction<OffFlag>(otherScope.State, TestState, NullTxTracer.Instance);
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
    public void MemoryStacks_writes_through_on_managed_and_idle_slab([Values] bool useSlab)
    {
        using StackSlab? slab = useSlab
            ? StackSlab.TryCreate(StackSlab.DefaultCommitGranularity * 2, StackSlab.DefaultCommitGranularity, StackSlab.DefaultCommitGranularity)
            : null;
        using TopLevelScope<EthereumGasPolicy> scope = RentTopLevel(CodeInfo.Empty, TestItem.AddressA);
        VmState<EthereumGasPolicy> frame = scope.State;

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

        using TopLevelScope<EthereumGasPolicy> topAScope = RentTopLevel(pushA);
        VmState<EthereumGasPolicy> topA = topAScope.State;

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
        using TopLevelScope<EthereumGasPolicy> topBScope = RentTopLevel(pushB);
        TransactionSubstate subB = vm.ExecuteTransaction<OffFlag>(topBScope.State, TestState, NullTxTracer.Instance);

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
        DeployContract(RecursiveContract, BuildRecursiveCheckContract(RecursiveContract, liveWordsPerFrame: 4));
        byte[] input = ((UInt256)2).ToBigEndian();

        using TopLevelScope<EthereumGasPolicy> topLevelScope = RentTopLevel(RecursiveContract, gas: 30_000_000, input: input);
        VmState<EthereumGasPolicy> topLevel = topLevelScope.State;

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
            Assert.That(StackSlab.CurrentThreadSlab, Is.Not.Null);
        }

        using (Assert.EnterMultipleScope())
        {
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
        TopLevelOutcome next = ExecuteContract(RecursiveContract, ((UInt256)3).ToBigEndian(), NullTxTracer.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.IsError || next.ShouldRevert, Is.False);
            Assert.That(new UInt256(next.Output.Span, isBigEndian: true), Is.EqualTo(ExpectedRecursiveSum(3, 4)));
        }
    }

    [Test]
    public void Exiting_thread_releases_its_stack_slab_for_gc_finalization()
    {
        nint releasedReservation = 0;
        int releaseCount = 0;
        (bool acquired, bool committed, nint expectedReservation, WeakReference? slabWeakRef, Exception? workerError) =
            RunOnShortLivedThreadAndCaptureSlabRef(releasedHandle =>
            {
                Volatile.Write(ref releasedReservation, releasedHandle);
                Interlocked.Increment(ref releaseCount);
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(workerError, Is.Null);
            Assert.That(acquired, Is.True);
            Assert.That(committed, Is.True);
            Assert.That(expectedReservation, Is.Not.EqualTo((nint)0));
            Assert.That(slabWeakRef, Is.Not.Null);
        }

        for (int attempt = 0; attempt < 10 && (slabWeakRef!.IsAlive || Volatile.Read(ref releaseCount) == 0); attempt++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(slabWeakRef!.IsAlive, Is.False,
                "retired thread's StackSlab should be collected so SlabHandle releases the virtual reservation");
            Assert.That(Volatile.Read(ref releaseCount), Is.EqualTo(1),
                "SlabHandle.ReleaseHandle must unmap the retired thread's reservation exactly once");
            Assert.That(Volatile.Read(ref releasedReservation), Is.EqualTo(expectedReservation),
                "SlabHandle.ReleaseHandle must release the specific reservation owned by the exited thread");
        }
    }

    [Test]
    public void Action_only_tracer_InitializeStacks_edits_write_through_on_resumed_parent([Values] bool holdSlabBusy)
    {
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
        using TopLevelScope<EthereumGasPolicy> parentScope = RentTopLevel(parentAddr);
        VmState<EthereumGasPolicy> parent = parentScope.State;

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
        using TopLevelScope<EthereumGasPolicy> parentScope = RentTopLevel(codeParent, parentAddr);
        VmState<EthereumGasPolicy> parent = parentScope.State;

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
        using TopLevelScope<EthereumGasPolicy> parentScope = RentTopLevel(codeParent, parentAddr);
        VmState<EthereumGasPolicy> parent = parentScope.State;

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
    private static (bool Acquired, bool Committed, nint ReservationBase, WeakReference? WeakRef, Exception? Error) RunOnShortLivedThreadAndCaptureSlabRef(
        Action<nint> onReleased)
    {
        bool acquired = false;
        bool committed = false;
        nint reservationBase = 0;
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
                    reservationBase = slab.ReservationBaseAddress;
                    slab.SetOnReleasedForTest(onReleased);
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
        return (acquired, committed, reservationBase, weakRef, error);
    }

    private struct TopLevelScope<TGasPolicy>(
        VmState<TGasPolicy> state,
        ExecutionEnvironment env,
        StackAccessTracker accessTracker) : IDisposable
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        private StackAccessTracker _accessTracker = accessTracker;

        public VmState<TGasPolicy> State { get; } = state;

        public void Dispose()
        {
            State.Dispose();
            env.Dispose();
            _accessTracker.Dispose();
        }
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

    private void DeployConstantReturn(Address address) =>
        DeployContract(address, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

    private void DeployContract(Address address, byte[] code)
    {
        if (!TestState.AccountExists(address))
        {
            TestState.CreateAccount(address, UInt256.Zero);
        }
        TestState.InsertCode(address, code, Spec);
        TestState.Commit(Spec);
    }

    private TopLevelOutcome ExecuteContract(Address target, byte[] input, ITxTracer tracer) =>
        ExecuteOnMachine(Machine, target, input, tracer);

    private void PrepareMachineContexts<TGasPolicy>(VirtualMachine<TGasPolicy> vm, BlockHeader? header = null)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        header ??= Build.A.BlockHeader.WithNumber(BlockNumber).WithTimestamp(Timestamp).TestObject;
        vm.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        vm.SetTxExecutionContext(new TxExecutionContext(TestItem.AddressA, CodeInfoRepository, null, 0));
    }

    private readonly record struct TopLevelOutcome(bool IsError, bool ShouldRevert, ReadOnlyMemory<byte> Output);

    private TopLevelOutcome ExecuteOnMachine(VirtualMachine<EthereumGasPolicy> vm, Address target, byte[] input, ITxTracer tracer)
    {
        PrepareMachineContexts(vm);
        using TopLevelScope<EthereumGasPolicy> scope = RentTopLevel(target, gas: 30_000_000, input: input);

        TransactionSubstate substate = tracer.IsTracingInstructions
            ? vm.ExecuteTransaction<OnFlag>(scope.State, TestState, tracer)
            : vm.ExecuteTransaction<OffFlag>(scope.State, TestState, tracer);
        // Disposing the scope recycles the journals behind the substate's logs and destroy list.
        return new TopLevelOutcome(substate.IsError, substate.ShouldRevert, substate.Output.ToArray());
    }

    private TopLevelScope<EthereumGasPolicy> RentTopLevel(
        Address target,
        ulong gas = 1_000_000,
        ReadOnlyMemory<byte> input = default,
        IReleaseSpec? spec = null)
    {
        CodeInfo codeInfo = CodeInfoRepository.GetCachedCodeInfo(target, false, spec ?? Spec, out _);
        return RentTopLevel(codeInfo, target, gas, input);
    }

    private TopLevelScope<EthereumGasPolicy> RentTopLevel(
        CodeInfo codeInfo,
        Address target,
        ulong gas = 1_000_000,
        ReadOnlyMemory<byte> input = default)
    {
        StackAccessTracker accessTracker = new();
        ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, target, TestItem.AddressA, target, 0, 0, input);
        VmState<EthereumGasPolicy> state = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(gas), ExecutionType.TRANSACTION, env, in accessTracker, TestState.TakeSnapshot());
        return new TopLevelScope<EthereumGasPolicy>(state, env, accessTracker);
    }

    private static void AppendEmptyCall(List<byte> code, Address target)
    {
        // retSize, retOffset, argsSize, argsOffset and value are all zero.
        for (int i = 0; i < 5; i++)
        {
            PushUint(code, 0);
        }
        code.Add((byte)Instruction.PUSH20);
        code.AddRange(target.Bytes);
        PushUint(code, 50_000);
        code.Add((byte)Instruction.CALL);
    }

    private static void AppendReturnTopWord(List<byte> code)
    {
        PushUint(code, 0);
        code.Add((byte)Instruction.MSTORE);
        PushUint(code, 32);
        PushUint(code, 0);
        code.Add((byte)Instruction.RETURN);
    }

    private static byte[] BuildCancelSpinCode(uint word)
    {
        List<byte> code = [];
        PushUint(code, word);
        PushUint(code, 0);
        code.Add((byte)Instruction.BLOCKHASH);
        code.Add((byte)Instruction.POP);
        int loopStart = code.Count;
        code.Add((byte)Instruction.JUMPDEST);
        code.Add((byte)Instruction.PUSH1);
        code.Add((byte)loopStart);
        code.Add((byte)Instruction.JUMP);
        return code.ToArray();
    }

    private static byte[] BuildCallChildCode(Address childAddr, uint? parentWord = null, uint callGas = 50_000, bool returnParentWord = false)
    {
        List<byte> code = [];
        if (parentWord.HasValue)
        {
            PushUint(code, parentWord.Value);
        }
        PushUint(code, 0);
        PushUint(code, 0);
        PushUint(code, 0);
        PushUint(code, 0);
        PushUint(code, 0);
        code.Add((byte)Instruction.PUSH20);
        code.AddRange(childAddr.Bytes);
        PushUint(code, callGas);
        code.Add((byte)Instruction.CALL);
        if (returnParentWord)
        {
            code.Add((byte)Instruction.POP);
            AppendReturnTopWord(code);
        }
        else
        {
            code.Add((byte)Instruction.STOP);
        }
        return code.ToArray();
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
    public void Completed_frame_edits_via_InitializeStacks_are_visible_to_MemoryStacks()
    {
        Address contractAddr = TestItem.AddressC;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .Op(Instruction.STOP)
            .Done);

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> top = topScope.State;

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

    public enum ManagedFallbackHook
    {
        LogsOnlyTracer,
        PrecompileDirectCheckOverride,
        FrameCodeRunner,
        CustomCancelableTracer,
        CompositeWithCustomPollChild,
        CancellationSubclassWithCustomPoll,
        OneShotOpLevelStorageTracer,
        UnmarkedBlockhashProvider,
        StackDependentBlockhashProvider,
        OverrideDecoratorOverUnmarkedBlockhashProvider,
        CustomBlockhashCache,
        CustomUnresolvedBlockhashPolicy,
        CustomHeaderFinder,
        CustomChainLevelRepository,
    }

    [Test]
    public void Managed_fallback_hooks_write_through_MemoryStacks_edits([Values] ManagedFallbackHook hook, [Values] bool holdSlabBusy)
    {
        // Every hook pushes 0x1111, triggers a managed-fallback callback that rewrites stack[0] via MemoryStacks(1)
        // to 0x5555 (or 0x7777 for FrameCodeRunner), and returns stack[0] — verifying identical write-through
        // whether or not a thread slab is free.
        Address contractAddr = TestItem.AddressD;
        UInt256 expectedOutput = (UInt256)0x5555;
        bool hookInvoked = false;
        bool observedSlabBacked = false;
        VirtualMachine<EthereumGasPolicy> vm = Machine;
        VirtualMachine<EthereumGasPolicy>? ownedVm = null;
        ITxTracer tracer = NullTxTracer.Instance;
        ulong gas = 1_000_000;
        VmState<EthereumGasPolicy>? topRef = null;
        BlockHeader? callHeader = null;

        switch (hook)
        {
            case ManagedFallbackHook.LogsOnlyTracer:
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
                tracer = new LogEditTracer(() =>
                {
                    hookInvoked = true;
                    observedSlabBacked = topRef!.IsSlabBacked;
                    WriteSlabWord(topRef.MemoryStacks(1).Span, 0, expectedOutput);
                });
                break;

            case ManagedFallbackHook.PrecompileDirectCheckOverride:
                {
                    List<byte> code = [];
                    PushUint(code, 0x1111);
                    PushUint(code, 0);
                    PushUint(code, 0);
                    PushUint(code, 0);
                    PushUint(code, 0);
                    code.Add((byte)Instruction.PUSH20);
                    code.AddRange(IdentityPrecompile.Address.Bytes);
                    PushUint(code, 10_000);
                    code.Add((byte)Instruction.STATICCALL);
                    code.Add((byte)Instruction.POP);
                    AppendReturnTopWord(code);
                    DeployContract(contractAddr, code.ToArray());
                    ownedVm = new PrecompileCheckVirtualMachine(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, self =>
                    {
                        hookInvoked = true;
                        observedSlabBacked = self.VmState.IsSlabBacked;
                        WriteSlabWord(self.VmState.MemoryStacks(1).Span, 0, expectedOutput);
                    });
                    vm = ownedVm;
                    break;
                }

            case ManagedFallbackHook.FrameCodeRunner:
                expectedOutput = (UInt256)0x7777;
                DeployContract(contractAddr, Prepare.EvmCode
                    .PushData((UInt256)0x1111)
                    .PushData((UInt256)0)
                    .Op(Instruction.MSTORE)
                    .PushData((UInt256)32)
                    .PushData((UInt256)0)
                    .Op(Instruction.RETURN)
                    .Done);
#pragma warning disable NMEVM0001
                ownedVm = new VirtualMachine<EthereumGasPolicy>(
                    Machine.BlockHashProvider,
                    SpecProvider,
                    LimboLogs.Instance,
                    new MemoryEditingFrameRunner(self =>
                    {
                        hookInvoked = true;
                        observedSlabBacked = self.VmState.IsSlabBacked;
                    }));
#pragma warning restore NMEVM0001
                vm = ownedVm;
                break;

            case ManagedFallbackHook.CustomCancelableTracer:
            case ManagedFallbackHook.CompositeWithCustomPollChild:
            case ManagedFallbackHook.CancellationSubclassWithCustomPoll:
                {
                    // Loop > CancellationPollInterval (1024 opcodes) so IsCancelled is polled mid-dispatch.
                    gas = 5_000_000;
                    List<byte> code = [];
                    PushUint(code, 0x1111);
                    PushUint(code, 300);
                    int loopStart = code.Count;
                    code.Add((byte)Instruction.JUMPDEST);
                    PushUint(code, 1);
                    code.Add((byte)Instruction.SWAP1);
                    code.Add((byte)Instruction.SUB);
                    code.Add((byte)Instruction.DUP1);
                    code.Add((byte)Instruction.PUSH1);
                    code.Add((byte)loopStart);
                    code.Add((byte)Instruction.JUMPI);
                    code.Add((byte)Instruction.POP);
                    AppendReturnTopWord(code);
                    DeployContract(contractAddr, code.ToArray());
                    int pollCount = 0;
                    void OnPoll()
                    {
                        if (++pollCount == 2)
                        {
                            hookInvoked = true;
                            observedSlabBacked = topRef!.IsSlabBacked;
                            WriteSlabWord(topRef.MemoryStacks(1).Span, 0, expectedOutput);
                        }
                    }

                    switch (hook)
                    {
                        case ManagedFallbackHook.CustomCancelableTracer:
                            // A non-cancelable instance of the same type is admitted first; its verdict must not admit the cancelable one.
                            Assert.That(ExecuteContract(contractAddr, [], new CustomPollEditTracer(FailOnPoll, isCancelable: false)).IsError, Is.False);
                            tracer = new CustomPollEditTracer(OnPoll, isCancelable: true);
                            break;
                        case ManagedFallbackHook.CompositeWithCustomPollChild:
                            // A cancelable composite polls every child, including one that is not cancelable itself.
                            tracer = new CompositeTxTracer(new CancellationTxTracer(NullTxTracer.Instance), new CustomPollEditTracer(OnPoll, isCancelable: false));
                            break;
                        default:
                            // Admitted first as an inner wrapper, where its poll is never used; that verdict must not admit it alone.
                            Assert.That(ExecuteContract(contractAddr, [], new CancellationTxTracer(new CustomPollCancellationTracer(FailOnPoll))).IsError, Is.False);
                            tracer = new CustomPollCancellationTracer(OnPoll);
                            break;
                    }

                    break;
                }

            case ManagedFallbackHook.OneShotOpLevelStorageTracer:
                DeployContract(contractAddr, Prepare.EvmCode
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
                tracer = new OneShotStorageTracer(() =>
                {
                    hookInvoked = true;
                    observedSlabBacked = vm.VmState.IsSlabBacked;
                    WriteSlabWord(vm.VmState.MemoryStacks(1).Span, 0, expectedOutput);
                });
                break;

            case ManagedFallbackHook.UnmarkedBlockhashProvider:
            case ManagedFallbackHook.StackDependentBlockhashProvider:
            case ManagedFallbackHook.OverrideDecoratorOverUnmarkedBlockhashProvider:
                {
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
                    void OnGetBlockhash()
                    {
                        hookInvoked = true;
                        observedSlabBacked = topRef!.IsSlabBacked;
                        WriteSlabWord(topRef.MemoryStacks(1).Span, 0, expectedOutput);
                    }

                    IBlockhashProvider provider = hook == ManagedFallbackHook.StackDependentBlockhashProvider
                        ? new CallbackBlockhashProvider(OnGetBlockhash, isStackIndependent: false)
                        : new UnmarkedCallbackBlockhashProvider(OnGetBlockhash);
                    if (hook == ManagedFallbackHook.OverrideDecoratorOverUnmarkedBlockhashProvider)
                    {
                        provider = new BlockNumberOverrideBlockhashProvider(provider, Substitute.For<IBlockFinder>());
                    }

                    ownedVm = new EthereumVirtualMachine(provider, SpecProvider, LimboLogs.Instance);
                    vm = ownedVm;
                    break;
                }

            case ManagedFallbackHook.CustomBlockhashCache:
            case ManagedFallbackHook.CustomUnresolvedBlockhashPolicy:
            case ManagedFallbackHook.CustomHeaderFinder:
                {
                    // Two blocks back with nothing prefetched, the stock provider asks its cache, which reads its header finder, and then its policy.
                    DeployContract(contractAddr, Prepare.EvmCode
                        .PushData((UInt256)0x1111)
                        .PushData((UInt256)(BlockNumber - 2))
                        .Op(Instruction.BLOCKHASH)
                        .Op(Instruction.POP)
                        .PushData((UInt256)0)
                        .Op(Instruction.MSTORE)
                        .PushData((UInt256)32)
                        .PushData((UInt256)0)
                        .Op(Instruction.RETURN)
                        .Done);
                    void OnLookup()
                    {
                        hookInvoked = true;
                        observedSlabBacked = topRef!.IsSlabBacked;
                        WriteSlabWord(topRef.MemoryStacks(1).Span, 0, expectedOutput);
                    }

                    BlockhashProvider provider = hook switch
                    {
                        ManagedFallbackHook.CustomBlockhashCache => new BlockhashProvider(new CallbackBlockhashCache(OnLookup), LimboLogs.Instance),
                        ManagedFallbackHook.CustomHeaderFinder => new BlockhashProvider(
                            new BlockhashCache(new CallbackHeaderFinder(OnLookup), LimboLogs.Instance), LimboLogs.Instance, new NullUnresolvedBlockhashPolicy()),
                        _ => new BlockhashProvider(new StatelessBlockTree([]), LimboLogs.Instance, new CallbackUnresolvedBlockhashPolicy(OnLookup)),
                    };
                    ownedVm = new EthereumVirtualMachine(provider, SpecProvider, LimboLogs.Instance);
                    vm = ownedVm;
                    break;
                }

            case ManagedFallbackHook.CustomChainLevelRepository:
                {
                    // An override below the head anchors on the head's ancestry, which asks the tree's chain-level repository whether the head is canonical.
                    DeployContract(contractAddr, Prepare.EvmCode
                        .PushData((UInt256)0x1111)
                        .PushData((UInt256)1)
                        .Op(Instruction.BLOCKHASH)
                        .Op(Instruction.POP)
                        .PushData((UInt256)0)
                        .Op(Instruction.MSTORE)
                        .PushData((UInt256)32)
                        .PushData((UInt256)0)
                        .Op(Instruction.RETURN)
                        .Done);
                    CallbackChainLevelInfoRepository levels = new(new ChainLevelInfoRepository(new MemDb()));
                    BlockTreeBuilder builder = Build.A.BlockTree().WithChainLevelInfoRepository(levels).OfChainLength(4);
                    BlockTree blockTree = builder.TestObject;
                    callHeader = blockTree.Head!.Header.Clone();
                    callHeader.Number = 2;
                    levels.OnLoad = () =>
                    {
                        hookInvoked = true;
                        observedSlabBacked = topRef!.IsSlabBacked;
                        WriteSlabWord(topRef.MemoryStacks(1).Span, 0, expectedOutput);
                    };
                    IBlockhashProvider stock = new BlockhashProvider(new BlockhashCache(builder.HeaderStore, LimboLogs.Instance), LimboLogs.Instance, new NullUnresolvedBlockhashPolicy());
                    ownedVm = new EthereumVirtualMachine(new BlockNumberOverrideBlockhashProvider(stock, blockTree), SpecProvider, LimboLogs.Instance);
                    vm = ownedVm;
                    break;
                }
        }

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr, gas);
        VmState<EthereumGasPolicy> top = topScope.State;
        topRef = top;

        StackSlab? heldSlab = holdSlabBusy ? StackSlab.TryAcquire() : null;
        try
        {
            PrepareMachineContexts(vm, callHeader);
            TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(top, TestState, tracer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
                Assert.That(hookInvoked, Is.True);
                Assert.That(observedSlabBacked, Is.False, $"{hook} must bypass StackSlab onto managed backing");
                Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo(expectedOutput),
                    $"{hook} edits via MemoryStacks must write through regardless of slab availability");
            }
        }
        finally
        {
            heldSlab?.ReleaseTransaction();
            ownedVm?.Dispose();
        }
    }

    public enum StockSlabTracerKind
    {
        CancellationTxTracer,
        CancellationTxTracerSubclass,
        CancelableTxTracer,
        BlockReceiptsTracer,
        BlockReceiptsTracerWithCancellation,
        CallOutputTracer,
        CompositeTxTracer,
        CancelableCompositeTxTracer,
        NonCancelableCustomPollTxTracer,
        CancellationTxTracerOverCustomPoll,
    }

    [Test]
    public void Stock_untraced_tracers_remain_eligible_for_StackSlab([Values] StockSlabTracerKind kind)
    {
        Address contractAddr = TestItem.AddressD;
        DeployConstantReturn(contractAddr);

        ITxTracer tracer = kind switch
        {
            StockSlabTracerKind.CancellationTxTracer => new CancellationTxTracer(NullTxTracer.Instance, CancellationToken.None),
            StockSlabTracerKind.CancellationTxTracerSubclass => new PreWarmCancellationSubclassTracer(NullTxTracer.Instance, CancellationToken.None),
            StockSlabTracerKind.CancelableTxTracer => new PreWarmCancelableTxTracer(),
            StockSlabTracerKind.BlockReceiptsTracer => CreateBlockReceiptsTracer(NullBlockTracer.Instance),
            StockSlabTracerKind.BlockReceiptsTracerWithCancellation =>
                CreateBlockReceiptsTracer(new CancellationBlockTracer(NullBlockTracer.Instance, CancellationToken.None)),
            StockSlabTracerKind.CallOutputTracer => new CallOutputTracer(),
            StockSlabTracerKind.CompositeTxTracer => new CompositeTxTracer(new FeesTracer(), new CallOutputTracer()),
            StockSlabTracerKind.CancelableCompositeTxTracer =>
                new CompositeTxTracer(new CancellationTxTracer(NullTxTracer.Instance, CancellationToken.None), new CallOutputTracer()),
            StockSlabTracerKind.NonCancelableCustomPollTxTracer => new CustomPollEditTracer(FailOnPoll, isCancelable: false),
            StockSlabTracerKind.CancellationTxTracerOverCustomPoll =>
                new CancellationTxTracer(new CustomPollEditTracer(FailOnPoll, isCancelable: true), CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        bool usedSlab = false;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            usedSlab = state.IsSlabBacked;
        });
        PrepareMachineContexts(vm);
        // Repeats the transaction so kinds the machine memoizes are also checked on a memo hit.
        for (int run = 0; run < 2; run++)
        {
            usedSlab = false;
            using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr);
            TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(topScope.State, TestState, tracer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
                Assert.That(usedSlab, Is.True, $"{kind} must remain eligible for StackSlab on run {run}");
                Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x1111));
            }
        }
    }

    [Test]
    public void Collectible_tracer_type_is_not_retained_after_slab_classification([Values(typeof(TxTracer), typeof(CancellationTxTracer))] Type baseType)
    {
        Address contractAddr = TestItem.AddressD;
        DeployConstantReturn(contractAddr);

        WeakReference tracerType = ExecuteWithCollectibleTracer(contractAddr, baseType);
        // The next transaction replaces the VM's reference to the previous tracer.
        Assert.That(ExecuteContract(contractAddr, [], NullTxTracer.Instance).IsError, Is.False);

        for (int i = 0; i < 10 && tracerType.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.That(tracerType.IsAlive, Is.False, "slab tracer classification must not keep a collectible tracer type alive");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference ExecuteWithCollectibleTracer(Address contractAddr, Type baseType)
    {
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("CollectibleSlabTracer"), AssemblyBuilderAccess.RunAndCollect);
        TypeBuilder typeBuilder = assembly.DefineDynamicModule("CollectibleSlabTracer")
            .DefineType("CollectibleTxTracer", TypeAttributes.Public | TypeAttributes.Sealed, baseType);
        if (baseType == typeof(CancellationTxTracer))
        {
            // base(NullTxTracer.Instance, default)
            ILGenerator il = typeBuilder.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes).GetILGenerator();
            LocalBuilder token = il.DeclareLocal(typeof(CancellationToken));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(NullTxTracer).GetProperty(nameof(NullTxTracer.Instance))?.GetMethod
                ?? throw new InvalidOperationException("NullTxTracer.Instance has no getter."));
            il.Emit(OpCodes.Ldloca_S, token);
            il.Emit(OpCodes.Initobj, typeof(CancellationToken));
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Call, typeof(CancellationTxTracer).GetConstructor([typeof(ITxTracer), typeof(CancellationToken)])
                ?? throw new InvalidOperationException("CancellationTxTracer has no (ITxTracer, CancellationToken) constructor."));
            il.Emit(OpCodes.Ret);
        }
        else
        {
            typeBuilder.DefineDefaultConstructor(MethodAttributes.Public);
        }

        Type type = typeBuilder.CreateType();
        using ITxTracer tracer = (ITxTracer)Activator.CreateInstance(type)!;

        TopLevelOutcome outcome = ExecuteContract(contractAddr, [], tracer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(type.IsCollectible, Is.True);
            Assert.That(outcome.IsError || outcome.ShouldRevert, Is.False);
            Assert.That(new UInt256(outcome.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x1111));
        }

        return new WeakReference(type);
    }

    public enum LateBlockHashMode
    {
        TxTracerProtectedSetter,
        TxTracerComputedGetter,
        TxTracerGetterOnlyOverride,
        TxTracerInterfaceReimplementation,
        CancellationSubclassReimplementation,
        WrappedInBlockReceiptsTracer,
        DirectITxTracer,
        ComputedGetterAfterCompositeChildAdmission,
        CancellationSubclassAfterCompositeChildAdmission,
        MemoizedCancellationSubclassOverComputedGetter,
    }

    [Test]
    public void Late_enabled_IsTracingBlockHash_tracer_keeps_managed_backing_and_reads_MemoryStacks([Values] LateBlockHashMode mode)
    {
        // Push 0x1111, execute BLOCKHASH #1 (where CallbackBlockhashProvider enables block-hash tracing on
        // setter-backed tracers), execute BLOCKHASH #2 (which observes IsTracingBlockHash == true and invokes
        // ReportBlockHash), then return stack[0]. The callback reads 0x1111 via MemoryStacks(1) and writes 0x5555.
        Address contractAddr = TestItem.AddressD;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x1111)
            .PushData((UInt256)0)
            .Op(Instruction.BLOCKHASH)
            .Op(Instruction.POP)
            .PushData((UInt256)0)
            .Op(Instruction.BLOCKHASH)
            .Op(Instruction.POP)
            .PushData((UInt256)0)
            .Op(Instruction.MSTORE)
            .PushData((UInt256)32)
            .PushData((UInt256)0)
            .Op(Instruction.RETURN)
            .Done);

        bool callbackInvoked = false;
        int callbackCount = 0;
        bool wasSlabBackedInCallback = true;
        UInt256 observedWord0 = default;
        EthereumVirtualMachine? vmRef = null;
        Action? enableAfterEntry = null;
        ITxTracer? earlierTracer = null;

        void OnInspectStack()
        {
            callbackCount++;
            if (callbackInvoked)
            {
                return;
            }

            callbackInvoked = true;
            VmState<EthereumGasPolicy> live = vmRef!.VmState;
            wasSlabBackedInCallback = live.IsSlabBacked;
            Memory<byte> view = live.MemoryStacks(1);
            observedWord0 = ReadSlabWord(view.Span, 0);
            WriteSlabWord(view.Span, 0, (UInt256)0x5555);
        }

        ITxTracer tracer;
        switch (mode)
        {
            case LateBlockHashMode.TxTracerProtectedSetter:
                {
                    LateBlockHashTxTracer inner = new(OnInspectStack);
                    enableAfterEntry = inner.EnableBlockHash;
                    tracer = inner;
                    break;
                }

            case LateBlockHashMode.TxTracerComputedGetter:
                tracer = new ComputedBlockHashTxTracer(OnInspectStack);
                break;

            case LateBlockHashMode.TxTracerGetterOnlyOverride:
                tracer = new GetterOnlyBlockHashTxTracer(OnInspectStack);
                break;

            case LateBlockHashMode.TxTracerInterfaceReimplementation:
                tracer = new ReimplementedBlockHashTxTracer(OnInspectStack);
                break;

            case LateBlockHashMode.CancellationSubclassReimplementation:
                tracer = new ReimplementedBlockHashCancelTracer(OnInspectStack);
                break;

            case LateBlockHashMode.WrappedInBlockReceiptsTracer:
                {
                    LateBlockHashTxTracer inner = new(OnInspectStack);
                    enableAfterEntry = inner.EnableBlockHash;
                    tracer = CreateBlockReceiptsTracer(new SingleTxBlockTracer(inner));
                    break;
                }

            case LateBlockHashMode.DirectITxTracer:
                {
                    bool enabled = false;
                    ITxTracer direct = Substitute.For<ITxTracer>();
                    direct.IsTracingBlockHash.Returns(_ => enabled);
                    direct.When(t => t.ReportBlockHash(Arg.Any<Hash256>())).Do(_ => OnInspectStack());
                    enableAfterEntry = () => enabled = true;
                    tracer = direct;
                    break;
                }

            case LateBlockHashMode.ComputedGetterAfterCompositeChildAdmission:
                // A cancelable composite checks only its children's polls, so admitting this type there must not admit it alone.
                earlierTracer = new CompositeTxTracer(new CancellationTxTracer(NullTxTracer.Instance), new ComputedBlockHashTxTracer(FailOnPoll));
                tracer = new ComputedBlockHashTxTracer(OnInspectStack);
                break;

            case LateBlockHashMode.CancellationSubclassAfterCompositeChildAdmission:
                earlierTracer = new CompositeTxTracer(new CancellationTxTracer(NullTxTracer.Instance), new ReimplementedBlockHashCancelTracer(FailOnPoll));
                tracer = new ReimplementedBlockHashCancelTracer(OnInspectStack);
                break;

            case LateBlockHashMode.MemoizedCancellationSubclassOverComputedGetter:
                // A memoized wrapper type must still have the tracer it wraps checked.
                earlierTracer = new PreWarmCancellationSubclassTracer(NullTxTracer.Instance, CancellationToken.None);
                tracer = new PreWarmCancellationSubclassTracer(new ComputedBlockHashTxTracer(OnInspectStack), CancellationToken.None);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }

        using EthereumVirtualMachine vm = new(new CallbackBlockhashProvider(() => enableAfterEntry?.Invoke()), SpecProvider, LimboLogs.Instance);
        vmRef = vm;
        PrepareMachineContexts(vm);
        if (earlierTracer is not null)
        {
            using TopLevelScope<EthereumGasPolicy> earlierScope = RentTopLevel(contractAddr);
            Assert.That(vm.ExecuteTransaction<OffFlag>(earlierScope.State, TestState, earlierTracer).IsError, Is.False);
        }

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr);
        TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(topScope.State, TestState, tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(substate.IsError || substate.ShouldRevert, Is.False);
            Assert.That(callbackInvoked, Is.True, $"{mode} must invoke its dynamic block-hash callback");
            // Each BLOCKHASH and the closing IsTracing check read the flag once; the getter-only tracer calls back from its second read on.
            Assert.That(callbackCount, Is.EqualTo(mode == LateBlockHashMode.TxTracerGetterOnlyOverride ? 2 : 1),
                $"{mode} must observe no block-hash flag reads beyond the VM's own");
            Assert.That(wasSlabBackedInCallback, Is.False, $"{mode} must stay on managed StackPool backing");
            Assert.That(observedWord0, Is.EqualTo((UInt256)0x1111));
            Assert.That(new UInt256(substate.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x5555),
                $"{mode} MemoryStacks edits during dynamic block-hash check/report must write through");
        }
    }

    private static BlockReceiptsTracer CreateBlockReceiptsTracer(IBlockTracer otherTracer)
    {
        BlockReceiptsTracer tracer = new();
        tracer.SetOtherTracer(otherTracer);
        tracer.StartNewTxTrace(null);
        return tracer;
    }

    private static IEnumerable<TestCaseData> ForksFromOsaka()
    {
        foreach (IReleaseSpec spec in (IReleaseSpec[])[Osaka.Instance, Amsterdam.Instance, Bogota.Instance, BogotaDevnet2.Instance, Eip8141Prototype.Instance])
        {
            yield return new TestCaseData(spec).SetArgDisplayNames(spec.GetType().Name);
        }

        // EIP-7979 and EIP-5920 are active only where a chain spec opts in.
        ReleaseSpec optIns = ((ReleaseSpec)Bogota.Instance).Clone();
        optIns.IsEip7979Enabled = true;
        optIns.IsEip5920Enabled = true;
        yield return new TestCaseData(optIns).SetArgDisplayNames("Bogota with EIP-7979 and EIP-5920");
    }

    [TestCaseSource(nameof(ForksFromOsaka))]
    public void Untraced_depth_zero_stack_underflows_never_fault_below_slab_offset_zero(IReleaseSpec spec)
    {
        // Every byte runs at depth 0 on the thread slab (offset 0) after 0, 1 and 2 pushed words. Slot 0 sits directly
        // above the slab's leading uncommitted PAGE_NOACCESS / PROT_NONE guard chunk, so any read below it faults the process.
        HashSet<Instruction> underflowOpcodes =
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

        if (spec.IsEip7979Enabled) underflowOpcodes.Add(Instruction.CALLSUB);
        if (spec.IsEip5920Enabled) underflowOpcodes.Add(Instruction.PAY);

        // Frame-transaction opcodes halt with BadInstruction before reading operands unless a frame transaction runs,
        // and the EIP-7906 assertion opcodes also need an ASSERT frame with a transaction diff.
        List<(FrameTxContext? Context, HashSet<Instruction> Underflows)> frameRuns = [(null, underflowOpcodes)];
        if (spec.IsEip8141Enabled)
        {
            frameRuns = [(FrameRun(FrameMode.Default), [.. underflowOpcodes, Instruction.APPROVE])];
            if (spec.IsEip7906Enabled)
            {
                FrameTxContext assertFrame = FrameRun(FrameMode.Assert);
                assertFrame.AssertFrameDiffView = TransactionDiffView.Build(new BlockAccessListAtIndex(), []);
                frameRuns.Add((assertFrame, [.. underflowOpcodes, Instruction.APPROVE, Instruction.TXTRACE, Instruction.EVENTDATACOPY]));
            }
        }

        // ReceiptOnlyTracer keeps every slab gate open while IsTracing stays true, so substate.Error carries "StackUnderflow".
        ReceiptOnlyTracer receiptTracer = new();
        BlockHeader header = Build.A.BlockHeader.WithNumber(BlockNumber).WithTimestamp(Timestamp).TestObject;
        bool frameWasSlabBacked = false;
        using HookedVirtualMachine vm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance, onFrameInit: (_, state) =>
        {
            frameWasSlabBacked = state.IsSlabBacked;
        });
        vm.SetBlockExecutionContext(new BlockExecutionContext(header, spec));

        string expectedUnderflowError = EvmExceptionType.StackUnderflow.FastToString();
        foreach ((FrameTxContext? frameContext, HashSet<Instruction> underflows) in frameRuns)
        {
            vm.SetTxExecutionContext(new TxExecutionContext(TestItem.AddressA, CodeInfoRepository, null, 0, frameContext));
            for (int pushed = 0; pushed <= 2; pushed++)
            {
                for (int opcode = 0; opcode <= byte.MaxValue; opcode++)
                {
                    Address addr = new($"0x{0xD0000 + (pushed << 8) + opcode:X40}");
                    byte[] code = new byte[pushed + 1];
                    code.AsSpan(0, pushed).Fill((byte)Instruction.PUSH0);
                    code[pushed] = (byte)opcode;
                    DeployContract(addr, code);
                    using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(addr, spec: spec);
                    frameWasSlabBacked = false;
                    TransactionSubstate substate = vm.ExecuteTransaction<OffFlag>(topScope.State, TestState, receiptTracer);
                    StackSlab? slab = StackSlab.CurrentThreadSlab;
                    string label = $"opcode 0x{opcode:X2} after {pushed} pushed words in a {frameContext?.CurrentFrame.Mode.ToString() ?? "plain"} transaction";
                    Assert.That(slab, Is.Not.Null);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(frameWasSlabBacked, Is.True, $"{label} must run on the guarded slab");
                        if (pushed == 0 && underflows.Contains((Instruction)opcode))
                        {
                            Assert.That(substate.IsError, Is.True, $"{label} must error");
                            Assert.That(substate.ShouldRevert, Is.False, $"{label} must halt with error, not revert");
                            Assert.That(substate.Error, Is.EqualTo(expectedUnderflowError), $"{label} must fail specifically with StackUnderflow");
                        }

                        Assert.That(slab!.IsInUse, Is.False);
                        Assert.That(slab.BaseAddress - slab.ReservationBaseAddress,
                            Is.EqualTo((nint)StackSlab.DefaultCommitGranularity),
                            "slot 0 must sit directly above the leading uncommitted guard chunk");
                    }
                }
            }
        }

        static FrameTxContext FrameRun(FrameMode mode) => new(TestItem.AddressA, 0, [new TxFrame(mode, default, null, 1_000_000, UInt256.Zero, default)], [],
            Build.A.Transaction.TestObject, default, default, default, default);
    }

    [Test]
    public void Completed_top_level_frame_populates_DataStack_immediately_after_ExecuteTransaction()
    {
        Address contractAddr = TestItem.AddressC;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0xCAFE)
            .PushData((UInt256)0xBABE)
            .Op(Instruction.STOP)
            .Done);

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> top = topScope.State;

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
    public void OnChildFrameCompleted_override_receives_populated_DataStack_for_live_child_operands([Values] bool holdSlabBusy)
    {
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, Prepare.EvmCode
            .PushData((UInt256)0xABCD)
            .Op(Instruction.STOP)
            .Done);
        DeployContract(parentAddr, BuildCallChildCode(childAddr));

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(parentAddr);
        VmState<EthereumGasPolicy> top = topScope.State;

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
    public void Ephemeral_top_level_frame_with_live_operands_skips_StackPool_materialization()
    {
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

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> top = topScope.State;

        // Mark ephemeral for stock VM (as TransactionProcessor does) and verify no StackPool array is rented on completion.
        top.MarkTopLevelStackEphemeral(Machine);
        PrepareMachineContexts(Machine);
        TransactionSubstate substate = Machine.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

        // Non-stock/decorated VM passed to MarkTopLevelStackEphemeral must preserve the completed top-level stack.
        using HookedVirtualMachine customVm = new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(customVm);
        using TopLevelScope<EthereumGasPolicy> topCustomScope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> topCustom = topCustomScope.State;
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
        // Push 0x4242 then fault with INVALID; non-generic ExecuteTransaction selects OffFlag, so skipSlab must still
        // inspect _tracerFlags.IsTracingInstructions so ReportOperationError sees populated DataStack.
        Address contractAddr = TestItem.AddressE;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x4242)
            .Op(Instruction.INVALID)
            .Done);

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> top = topScope.State;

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
    public void TryExecuteFrameInitialization_override_sees_populated_parent_DataStack_during_child_init_and_resume()
    {
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, [(byte)Instruction.STOP]);
        DeployContract(parentAddr, BuildCallChildCode(childAddr, parentWord: 0x1111, returnParentWord: true));

        using TopLevelScope<EthereumGasPolicy> parentScope = RentTopLevel(parentAddr);
        VmState<EthereumGasPolicy> parent = parentScope.State;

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
    public void Top_level_halt_or_cancellation_materializes_DataStack_only_when_non_ephemeral([Values] bool cancel, [Values] bool ephemeral)
    {
        // Both paths exit mid-dispatch with 0x4242 live on the slab while DataStackHead stays 0:
        // non-ephemeral callers must see DataStack materialized; ephemeral stock VMs must skip StackPool allocation.
        Address contractAddr = TestItem.AddressE;
        DeployContract(contractAddr, cancel
            ? BuildCancelSpinCode(0x4242)
            : Prepare.EvmCode.PushData((UInt256)0x4242).Op(Instruction.INVALID).Done);

        using CancellationTokenSource cts = new();
        using EthereumVirtualMachine vm = cancel
            ? new(new CallbackBlockhashProvider(() => cts.Cancel()), SpecProvider, LimboLogs.Instance)
            : new(Machine.BlockHashProvider, SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(vm);

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr, gas: cancel ? 50_000_000UL : 1_000_000UL);
        VmState<EthereumGasPolicy> top = topScope.State;
        if (ephemeral)
        {
            top.MarkTopLevelStackEphemeral(vm);
        }

        if (cancel)
        {
            CancellationTxTracer tracer = new(NullTxTracer.Instance, cts.Token);
            Assert.Throws<OperationCanceledException>(() => vm.ExecuteTransaction<OffFlag>(top, TestState, tracer));
        }
        else
        {
            TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);
            Assert.That(sub.IsError, Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(top.IsSlabBacked, Is.False);
            Assert.That(top.DataStackHead, Is.Zero);
            if (ephemeral)
            {
                Assert.That(top.DataStack, Is.Null,
                    "ephemeral stock VM frame must skip StackPool materialization even with live fault-time operands");
            }
            else
            {
                Assert.That(top.DataStack, Is.Not.Null,
                    "non-ephemeral top-level frame must materialize fault-time live operands into DataStack");
                Assert.That(ReadSlabWord(top.MemoryStacks(1).Span, 0), Is.EqualTo((UInt256)0x4242));
            }
        }
    }

    [Test]
    public void IsFatalExecutionException_override_observes_populated_DataStack_on_thrown_opcode_exception()
    {
        // Push 0x5151 then invoke BLOCKHASH whose provider throws OverflowException so RunFrames invokes
        // IsFatalExecutionException while VmState still points at the faulting frame.
        Address contractAddr = TestItem.AddressC;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x5151)
            .PushData((UInt256)0)
            .Op(Instruction.BLOCKHASH)
            .Op(Instruction.STOP)
            .Done);

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> top = topScope.State;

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
    public void Exception_filter_inspecting_frame_whose_checked_body_threw_preserves_live_operands()
    {
        // SELFBALANCE runs as a checked body under carried gas, and its balance read throws before the chain leaves.
        Address contractAddr = TestItem.AddressD;
        DeployContract(contractAddr, Prepare.EvmCode
            .PushData((UInt256)0x5151)
            .Op(Instruction.SELFBALANCE)
            .Op(Instruction.STOP)
            .Done);

        // SELFBALANCE needs Istanbul; the fixture's default fork predates it.
        IReleaseSpec spec = Istanbul.Instance;
        using EthereumVirtualMachine vm = new(new CallbackBlockhashProvider(static () => { }), SpecProvider, LimboLogs.Instance);
        vm.SetBlockExecutionContext(new BlockExecutionContext(Build.A.BlockHeader.WithNumber(BlockNumber).WithTimestamp(Timestamp).TestObject, spec));
        vm.SetTxExecutionContext(new TxExecutionContext(TestItem.AddressA, CodeInfoRepository, null, 0));
        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr, spec: spec);
        VmState<EthereumGasPolicy> top = topScope.State;
        ThrowingBalanceWorldState worldState = new(TestState);

        UInt256 wordInFilter = default;
        bool filterRan = false;

        bool InspectInFilter()
        {
            filterRan = true;
            wordInFilter = ReadSlabWord(top.MemoryStacks(1).Span, 0);
            return true;
        }

        try
        {
            vm.ExecuteTransaction<OffFlag>(top, worldState, NullTxTracer.Instance);
        }
        catch (InvalidOperationException) when (InspectInFilter())
        {
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(filterRan, Is.True);
            Assert.That(wordInFilter, Is.EqualTo((UInt256)0x5151),
                "a checked body that throws must leave the frame's stack head current for the exception filter");
        }
    }

    [Test]
    public void Exception_filter_inspecting_cancelled_frame_preserves_live_operands([Values] bool ephemeral)
    {
        Address contractAddr = TestItem.AddressD;
        DeployContract(contractAddr, BuildCancelSpinCode(0x4242));

        using CancellationTokenSource cts = new();
        using EthereumVirtualMachine vm = new(new CallbackBlockhashProvider(() => cts.Cancel()), SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(vm);
        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr, gas: 50_000_000);
        VmState<EthereumGasPolicy> top = topScope.State;
        if (ephemeral)
        {
            top.MarkTopLevelStackEphemeral(vm);
        }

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
            vm.ExecuteTransaction<OffFlag>(top, TestState, new CancellationTxTracer(NullTxTracer.Instance, cts.Token));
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
        Address childAddr = TestItem.AddressE;
        Address parentAddr = TestItem.AddressF;
        DeployContract(childAddr, BuildCancelSpinCode(0x9191));
        DeployContract(parentAddr, BuildCallChildCode(childAddr, parentWord: 0x1212, callGas: 25_000_000));

        using CancellationTokenSource cts = new();
        using EthereumVirtualMachine vm = new(new CallbackBlockhashProvider(() => cts.Cancel()), SpecProvider, LimboLogs.Instance);
        PrepareMachineContexts(vm);
        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(parentAddr, gas: 50_000_000);
        VmState<EthereumGasPolicy> top = topScope.State;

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
            vm.ExecuteTransaction<OffFlag>(top, TestState, new CancellationTxTracer(NullTxTracer.Instance, cts.Token));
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
    public void Active_slab_public_access_throws_without_detaching([Values] bool fromForeignThread)
    {
        // Calling public MemoryStacks/InitializeStacks on a slab-backed frame during active untraced dispatch (on either
        // the owning thread or a foreign thread) must fail fast with InvalidOperationException without detaching the frame.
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

        bool providerInvoked = false;
        bool wasSlabBacked = false;
        bool stayedSlabBacked = false;
        Exception? memoryStacksException = null;
        Exception? initializeStacksException = null;
        EthereumVirtualMachine? vmRef = null;
        using EthereumVirtualMachine vm = new(new CallbackBlockhashProvider(() =>
        {
            providerInvoked = true;
            VmState<EthereumGasPolicy> liveState = vmRef!.VmState;
            wasSlabBacked = liveState.IsSlabBacked;

            void Probe()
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
            }

            if (fromForeignThread)
            {
                Thread foreign = new(Probe);
                foreign.Start();
                foreign.Join();
            }
            else
            {
                Probe();
            }

            stayedSlabBacked = liveState.IsSlabBacked;
        }), SpecProvider, LimboLogs.Instance);
        vmRef = vm;
        PrepareMachineContexts(vm);

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> top = topScope.State;
        TransactionSubstate sub = vm.ExecuteTransaction<OffFlag>(top, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sub.IsError || sub.ShouldRevert, Is.False);
            Assert.That(providerInvoked, Is.True);
            Assert.That(wasSlabBacked, Is.True);
            Assert.That(stayedSlabBacked, Is.True, "failed active-dispatch inspection must not detach the live slab frame");
            Assert.That(memoryStacksException, Is.TypeOf<InvalidOperationException>());
            Assert.That(initializeStacksException, Is.TypeOf<InvalidOperationException>());
            Assert.That(new UInt256(sub.Output.Span, isBigEndian: true), Is.EqualTo((UInt256)0x1111));
        }
    }

    [Test]
    public void Block_hash_lookups_declare_stack_independence_only_over_stock_dependencies()
    {
        BlockTree blockTree = Build.A.BlockTree().TestObject;
        HeaderStore headerStore = new(Substitute.For<IDb>(), Substitute.For<IDb>());
        using BlockhashCache cache = new(headerStore, LimboLogs.Instance);
        using BlockhashCacheSubclass cacheSubclass = new();
        IBlockhashProvider stock = new BlockhashProvider(cache, LimboLogs.Instance);
        IBlockhashProvider unmarked = new UnmarkedCallbackBlockhashProvider(static () => { });
        IBlockhashProvider stackDependent = new CallbackBlockhashProvider(static () => { }, isStackIndependent: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Declares(stock), Is.True);
            Assert.That(Declares(new BlockhashProvider(cache, LimboLogs.Instance, new NullUnresolvedBlockhashPolicy())), Is.True);
            Assert.That(Declares(new BlockhashProvider(new StatelessBlockTree([]), LimboLogs.Instance)), Is.True);
            Assert.That(Declares(new BlockhashProvider(new CallbackBlockhashCache(static () => { }), LimboLogs.Instance)), Is.False,
                "a custom cache runs inside the lookup");
            Assert.That(Declares(new BlockhashProvider(cache, LimboLogs.Instance, new CallbackUnresolvedBlockhashPolicy(static () => { }))), Is.False,
                "a custom policy runs inside the lookup");
            Assert.That(Declares(new BlockhashProviderSubclass(cache)), Is.False,
                "a subclass can re-implement IBlockhashProvider, so it does not inherit the verdict");
            Assert.That(Declares(new BlockhashProvider(cacheSubclass, LimboLogs.Instance)), Is.False,
                "a cache subclass can re-implement IBlockhashCache, so it does not inherit the verdict");
            Assert.That(Declares(new BlockhashProvider(new StatelessBlockTreeSubclass(), LimboLogs.Instance)), Is.False,
                "a cache subclass can re-implement IBlockhashCache, so it does not inherit the verdict");
            Assert.That(Declares(new Core.Test.TestBlockhashProvider(SpecProvider)), Is.True);

            Assert.That(DeclaresOverFinder(new WitnessCapturingHeaderFinder(headerStore, new WitnessHeaderRecorder())), Is.True);
            Assert.That(DeclaresOverFinder(new SimulateDictionaryHeaderStore(headerStore)), Is.True);
            Assert.That(DeclaresOverFinder(Substitute.For<IHeaderFinder>()), Is.False, "a custom header finder runs when the cache misses");
            Assert.That(DeclaresOverFinder(new WitnessCapturingHeaderFinder(Substitute.For<IHeaderFinder>(), new WitnessHeaderRecorder())), Is.False);
            Assert.That(DeclaresOverFinder(new SimulateDictionaryHeaderStore(Substitute.For<IHeaderStore>())), Is.False);
            Assert.That(DeclaresOverFinder(new HeaderStoreSubclass()), Is.False,
                "a header store subclass can re-implement IHeaderFinder, so it does not inherit the verdict");
            Assert.That(DeclaresOverFinder(new SimulateDictionaryHeaderStoreSubclass(headerStore)), Is.False,
                "a header store subclass can re-implement IHeaderFinder, so it does not inherit the verdict");

            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stock, blockTree)), Is.True);
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stock, new ReadOnlyBlockTree(blockTree))), Is.True);
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(unmarked, blockTree)), Is.False);
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stackDependent, blockTree)), Is.False);
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stock, Substitute.For<IBlockFinder>())), Is.False,
                "a custom block finder runs when the override anchors the call");
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stock, new ReadOnlyBlockTree(Substitute.For<IBlockTree>()))), Is.False);
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stock, new BlockTreeSubclass(Build.A.BlockTree()))), Is.False,
                "a block tree subclass can re-implement IBlockFinder, so it does not inherit the verdict");
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stock, new ReadOnlyBlockTreeSubclass(blockTree))), Is.False,
                "a block tree subclass can re-implement IBlockFinder, so it does not inherit the verdict");
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stock, Build.A.BlockTree().WithHeaderStore(new HeaderStoreSubclass()).TestObject)), Is.False,
                "a block tree reads headers through its header store");
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stock, Build.A.BlockTree().WithChainLevelInfoRepository(new CallbackChainLevelInfoRepository(new ChainLevelInfoRepository(new MemDb()))).TestObject)), Is.False,
                "a block tree reads canonical levels through its chain-level repository");
            Assert.That(Declares(new BlockNumberOverrideBlockhashProvider(stock, Build.A.BlockTree().WithChainLevelInfoRepository(new ChainLevelInfoRepositorySubclass()).TestObject)), Is.False,
                "a chain-level repository subclass can re-implement its lookups");

            BlockTreeOverlay overlay = new(new ReadOnlyBlockTree(blockTree), blockTree);
            Assert.That(Declares(new SimulateBlockhashProvider(stock, overlay)), Is.True);
            Assert.That(Declares(new SimulateBlockhashProvider(unmarked, overlay)), Is.False);
            Assert.That(Declares(new SimulateBlockhashProvider(stackDependent, overlay)), Is.False);
            Assert.That(Declares(new SimulateBlockhashProvider(stock, Substitute.For<IBlockTree>())), Is.False,
                "a custom block tree runs when the simulated chain is ahead of the lookup");
            Assert.That(Declares(new SimulateBlockhashProvider(stock, new BlockTreeOverlay(Substitute.For<IReadOnlyBlockTree>(), blockTree))), Is.False);
            Assert.That(Declares(new SimulateBlockhashProvider(stock, new BlockTreeOverlay(new ReadOnlyBlockTree(blockTree), Substitute.For<IBlockTree>()))), Is.False);
            Assert.That(Declares(new SimulateBlockhashProvider(stock, new BlockTreeOverlaySubclass(new ReadOnlyBlockTree(blockTree), blockTree))), Is.False,
                "a block tree subclass can re-implement IBlockTree, so it does not inherit the verdict");
        }

        static bool DeclaresOverFinder(IHeaderFinder finder)
        {
            using BlockhashCache cache = new(finder, LimboLogs.Instance);
            return Declares(new BlockhashProvider(cache, LimboLogs.Instance));
        }

        static bool Declares(IBlockhashProvider provider) => IStackIndependentBlockhashLookup.Declares(provider);
    }

    [Test]
    public void Production_block_hash_lookups_declare_stack_independence()
    {
        // An undeclared provider, cache, policy, header finder or block finder silently moves every VM built on it off the slab.
        Type[] lookups = [typeof(IBlockhashProvider), typeof(IBlockhashCache), typeof(IUnresolvedBlockhashPolicy), typeof(IHeaderFinder), typeof(IBlockFinder)];
        IEnumerable<Type> undeclared = new[]
            {
                typeof(VirtualMachine).Assembly, typeof(BlockhashProvider).Assembly,
                typeof(SimulateBlockhashProvider).Assembly, typeof(StatelessBlockTree).Assembly
            }
            .SelectMany(static assembly => assembly.GetTypes())
            .Where(type => type is { IsAbstract: false, IsInterface: false }
                && lookups.Any(lookup => lookup.IsAssignableFrom(type))
                && !typeof(IStackIndependentBlockhashLookup).IsAssignableFrom(type));
        Assert.That(undeclared, Is.Empty);
    }

    [Test]
    public void Non_stock_VM_subclass_without_overrides_bypasses_slab()
    {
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

        using TopLevelScope<EthereumGasPolicy> topScope = RentTopLevel(contractAddr);
        VmState<EthereumGasPolicy> top = topScope.State;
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

    [Test]
    public void Custom_IGasPolicy_ApplyStorageTransitionAccounting_edits_write_through_on_managed_backing()
    {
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
            using StackAccessTracker accessTracker = new();
            using ExecutionEnvironment env = ExecutionEnvironment.Rent(codeInfo, contractAddr, TestItem.AddressA, contractAddr, 0, 0, default);
            using VmState<CustomAccountingGasPolicy> top = VmState<CustomAccountingGasPolicy>.RentTopLevel(
                CustomAccountingGasPolicy.FromULong(1_000_000), ExecutionType.TRANSACTION, env, in accessTracker, TestState.TakeSnapshot());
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

    /// <param name="isStackIndependent">The declared verdict; a declared provider that reads the stack anyway exercises the fail-fast path.</param>
    private sealed class CallbackBlockhashProvider(Action onGetBlockhash, bool isStackIndependent = true)
        : UnmarkedCallbackBlockhashProvider(onGetBlockhash), IStackIndependentBlockhashLookup
    {
        bool IStackIndependentBlockhashLookup.IsStackIndependent => isStackIndependent;
    }

    private class UnmarkedCallbackBlockhashProvider(Action onGetBlockhash) : IBlockhashProvider
    {
        public Core.Crypto.Hash256? GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec)
        {
            onGetBlockhash();
            return Core.Crypto.Hash256.Zero;
        }

        public System.Threading.Tasks.Task Prefetch(BlockHeader currentBlock, CancellationToken token) =>
            System.Threading.Tasks.Task.CompletedTask;
    }

    private sealed class CallbackBlockhashCache(Action onGetHash) : IBlockhashCache
    {
        public Core.Crypto.Hash256? GetHash(BlockHeader headBlock, ulong depth)
        {
            onGetHash();
            return Core.Crypto.Hash256.Zero;
        }

        public System.Threading.Tasks.Task<Core.Crypto.Hash256[]?> Prefetch(BlockHeader blockHeader, CancellationToken cancellationToken) =>
            System.Threading.Tasks.Task.FromResult<Core.Crypto.Hash256[]?>(null);

        public void Clear() { }
    }

    private sealed class CallbackUnresolvedBlockhashPolicy(Action onResolve) : IUnresolvedBlockhashPolicy
    {
        public Core.Crypto.Hash256? Resolve(BlockHeader currentBlock, ulong number)
        {
            onResolve();
            return null;
        }
    }

    private sealed class BlockhashProviderSubclass(IBlockhashCache cache) : BlockhashProvider(cache, LimboLogs.Instance);

    private sealed class BlockhashCacheSubclass() : BlockhashCache(new HeaderStore(Substitute.For<IDb>(), Substitute.For<IDb>()), LimboLogs.Instance);

    private sealed class CallbackChainLevelInfoRepository(IChainLevelInfoRepository inner) : IChainLevelInfoRepository
    {
        public Action? OnLoad { get; set; }

        public void Delete(ulong number, BatchWrite? batch = null) => inner.Delete(number, batch);

        public void PersistLevel(ulong number, ChainLevelInfo level, BatchWrite? batch = null) => inner.PersistLevel(number, level, batch);

        public BatchWrite StartBatch() => inner.StartBatch();

        public ChainLevelInfo? LoadLevel(ulong number)
        {
            OnLoad?.Invoke();
            return inner.LoadLevel(number);
        }

        public ChainLevelInfo? LoadLevelWithoutCaching(ulong number)
        {
            OnLoad?.Invoke();
            return inner.LoadLevelWithoutCaching(number);
        }

        public bool TryGetMainChainBlockWithoutCaching(ulong number, out ValueHash256 blockHash, out UInt256 totalDifficulty)
        {
            OnLoad?.Invoke();
            return inner.TryGetMainChainBlockWithoutCaching(number, out blockHash, out totalDifficulty);
        }

        public void GetMainChainBlocksWithoutCaching(ReadOnlyMemory<ulong> blockNumbers, Memory<(ValueHash256 BlockHash, UInt256 TotalDifficulty)> blocks)
        {
            OnLoad?.Invoke();
            inner.GetMainChainBlocksWithoutCaching(blockNumbers, blocks);
        }

        public void GetMainChainBlockHashesWithoutCaching(ReadOnlySpan<ulong> blockNumbers, Span<ValueHash256?> blockHashes)
        {
            OnLoad?.Invoke();
            inner.GetMainChainBlockHashesWithoutCaching(blockNumbers, blockHashes);
        }

        public IOwnedReadOnlyList<ChainLevelInfo?> MultiLoadLevel(in ArrayPoolListRef<ulong> blockNumbers)
        {
            OnLoad?.Invoke();
            return inner.MultiLoadLevel(blockNumbers);
        }
    }

    private sealed class ChainLevelInfoRepositorySubclass() : ChainLevelInfoRepository(new MemDb());

    private sealed class CallbackHeaderFinder(Action onGet) : IHeaderFinder
    {
        public BlockHeader? Get(Hash256 blockHash, ulong? blockNumber = null)
        {
            onGet();
            return null;
        }
    }

    private sealed class HeaderStoreSubclass() : HeaderStore(Substitute.For<IDb>(), Substitute.For<IDb>());

    private sealed class SimulateDictionaryHeaderStoreSubclass(IHeaderStore baseStore) : SimulateDictionaryHeaderStore(baseStore);

    private sealed class BlockTreeSubclass(BlockTreeBuilder builder) : BlockTree(
        builder.BlockStore,
        builder.HeaderStore,
        builder.BlockInfoDb,
        builder.MetadataDb,
        builder.BadBlockStore,
        builder.BlockAccessListStore,
        builder.ChainLevelInfoRepository,
        Specs.MainnetSpecProvider.Instance,
        builder.SyncConfig,
        builder.StateBoundary,
        LimboLogs.Instance,
        new BlockTreeMutationLock());

    private sealed class ReadOnlyBlockTreeSubclass(IBlockTree wrapped) : ReadOnlyBlockTree(wrapped);

    private sealed class BlockTreeOverlaySubclass(IReadOnlyBlockTree baseTree, IBlockTree overlayTree) : BlockTreeOverlay(baseTree, overlayTree);

    private sealed class StatelessBlockTreeSubclass() : StatelessBlockTree([]);

    private sealed class ThrowingBalanceWorldState(IWorldState state) : WorldStateDecorator(state)
    {
        public override ref readonly UInt256 GetBalance(Address address) =>
            throw new InvalidOperationException("injected balance read fault");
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

    private static void FailOnPoll() => Assert.Fail("a tracer that is never polled was polled");

    private sealed class CustomPollCancellationTracer(Action onPoll)
        : CancellationTxTracer(NullTxTracer.Instance, CancellationToken.None), ITxTracer
    {
        bool ITxTracer.IsCancelled
        {
            get
            {
                onPoll();
                return false;
            }
        }
    }

    private sealed class CustomPollEditTracer(Action onPoll, bool isCancelable) : TxTracer, ITxTracer
    {
        bool ITxTracer.IsCancelable => isCancelable;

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
    private sealed class MemoryEditingFrameRunner(Action<VirtualMachine<EthereumGasPolicy>> onRun) : FrameCodeRunner<EthereumGasPolicy>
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
            onRun(vm);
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

    private sealed class LateBlockHashTxTracer(Action onReport) : TxTracer
    {
        public void EnableBlockHash() => IsTracingBlockHash = true;

        public override void ReportBlockHash(Hash256 blockHash) => onReport();
    }

    private sealed class ComputedBlockHashTxTracer(Action onReport) : TxTracer
    {
        private int _reads;

        public override bool IsTracingBlockHash => ++_reads > 1;

        public override void ReportBlockHash(Hash256 blockHash) => onReport();
    }

    private sealed class GetterOnlyBlockHashTxTracer(Action onSecondRead) : TxTracer
    {
        private int _reads;

        public override bool IsTracingBlockHash
        {
            get
            {
                if (++_reads > 1)
                {
                    onSecondRead();
                }

                return false;
            }
        }
    }

    private sealed class PreWarmCancellationSubclassTracer(ITxTracer inner, CancellationToken token)
        : CancellationTxTracer(inner, token), ITxTracer, IStackIndependentCancellationPoll
    {
        bool ITxTracer.IsCancelled => base.IsCancelled;
    }

    private sealed class PreWarmCancelableTxTracer : TxTracer, ITxTracer, IStackIndependentCancellationPoll
    {
        public PreWarmCancelableTxTracer() => IsTracingReceipt = true;

        public bool IsCancelable => true;

        public bool IsCancelled => false;
    }

    private sealed class ReimplementedBlockHashTxTracer(Action onReport) : TxTracer, ITxTracer
    {
        private int _reads;

        public new bool IsTracingBlockHash => ++_reads > 1;

        public new void ReportBlockHash(Hash256 blockHash) => onReport();
    }

    private sealed class ReimplementedBlockHashCancelTracer(Action onReport)
        : CancellationTxTracer(NullTxTracer.Instance, CancellationToken.None), ITxTracer
    {
        private int _reads;

        bool ITxTracer.IsTracingBlockHash => ++_reads > 1;

        void ITxTracer.ReportBlockHash(Hash256 blockHash) => onReport();
    }

    private sealed class SingleTxBlockTracer(ITxTracer inner) : IBlockTracer
    {
        public bool IsTracingRewards => false;
        public void ReportReward(Address author, string rewardType, UInt256 rewardValue) { }
        public void StartNewBlockTrace(Block block) { }
        public ITxTracer StartNewTxTrace(Transaction? tx) => inner;
        public void EndTxTrace() { }
        public void EndBlockTrace() { }
    }
}
