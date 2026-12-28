// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[Parallelizable(ParallelScope.Self)]
public class PrecodeStubResolverTests : VirtualMachineTestsBase
{
    private const string ValidRawCalliHelperNamespace =
        "Nethermind.Evm.VirtualMachine`1+RawCalliHelper[Nethermind.Evm.GasPolicy.EthereumGasPolicy]";

    private static readonly ReadOnlyCollection<string> StandardPayloadNames = new(
    [
        "MethodID", "ModuleID", "MethodStartAddress", "MethodSize", "MethodToken",
        "MethodFlags", "MethodNamespace", "MethodName", "MethodSignature", "ClrInstanceID", "ReJITID"
    ]);

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.OsakaBlockTimestamp;

    [TestCase(0u, false, false, TestName = "Unknown tier")]
    [TestCase(1u, false, false, TestName = "MinOptJitted tier")]
    [TestCase(2u, true, false, TestName = "Optimized (FullOpts) tier")]
    [TestCase(3u, false, false, TestName = "QuickJitted (Tier0) tier")]
    [TestCase(4u, true, true, TestName = "OptimizedTier1 (Tier1) tier")]
    [TestCase(5u, false, false, TestName = "OptimizedTier1OSR tier")]
    [TestCase(6u, false, false, TestName = "InstrumentedTier")]
    [TestCase(7u, false, false, TestName = "InstrumentedTierOptimized")]
    public void IsFinalOptimizedJitMethod_accepts_only_jitted_final_optimized_tiers(
        uint tier, bool expectedVersionZero, bool expectedVersionNonZero)
    {
        const uint jittedFlag = 0x008u;
        const uint genericFlag = 0x002u;

        uint jittedFlags = (tier << 7) | jittedFlag;
        uint genericJittedFlags = jittedFlags | genericFlag;
        uint nonJittedFlags = tier << 7;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PrecodeStubResolver.IsFinalOptimizedJitMethod(jittedFlags, versionId: 0), Is.EqualTo(expectedVersionZero));
            Assert.That(PrecodeStubResolver.IsFinalOptimizedJitMethod(genericJittedFlags, versionId: 0), Is.EqualTo(expectedVersionZero));
            Assert.That(PrecodeStubResolver.IsFinalOptimizedJitMethod(jittedFlags, versionId: 1), Is.EqualTo(expectedVersionNonZero));
            Assert.That(PrecodeStubResolver.IsFinalOptimizedJitMethod(nonJittedFlags, versionId: 0), Is.False);
            Assert.That(PrecodeStubResolver.IsFinalOptimizedJitMethod(nonJittedFlags, versionId: 1), Is.False);
        }
    }

    [Test]
    public void IsValidPrecodePageStride_accepts_only_coreclr_supported_strides()
    {
        int expectedHostStride = OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? 16 * 1024
            : Math.Max(16 * 1024, Environment.SystemPageSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PrecodeStubResolver.ExpectedPrecodePageStride, Is.EqualTo(expectedHostStride));
            Assert.That(PrecodeStubResolver.IsValidPrecodePageStride(16 * 1024), Is.True);
            Assert.That(PrecodeStubResolver.IsValidPrecodePageStride(64 * 1024), Is.True);
            Assert.That(PrecodeStubResolver.IsValidPrecodePageStride(0), Is.False);
            Assert.That(PrecodeStubResolver.IsValidPrecodePageStride(-16 * 1024), Is.False);
            Assert.That(PrecodeStubResolver.IsValidPrecodePageStride(4 * 1024), Is.False);
            Assert.That(PrecodeStubResolver.IsValidPrecodePageStride(8 * 1024), Is.False);
            Assert.That(PrecodeStubResolver.IsValidPrecodePageStride(12 * 1024), Is.False);
            Assert.That(PrecodeStubResolver.IsValidPrecodePageStride(32 * 1024), Is.False);
            Assert.That(PrecodeStubResolver.IsValidPrecodePageStride(128 * 1024), Is.False);
        }
    }

    [Test]
    public unsafe void TryDecodeX64PrecodeStub_decodes_valid_coreclr_page_strides([Values(16384, 65536)] int pageStride)
    {
        byte[] buffer = GC.AllocateArray<byte>(pageStride + 64, pinned: true);
        fixed (byte* basePtr = buffer)
        {
            nint stubAddr = ((nint)basePtr + 16) & ~(nint)(nint.Size - 1);
            nint slotAddr = stubAddr + pageStride;
            nint expectedTarget = 0x1234_5678;
            *(nint*)slotAddr = expectedTarget;

            WriteSyntheticPrecodeStub(stubAddr, pageStride, Architecture.X64);

            bool decoded = PrecodeStubResolver.TryDecodeX64PrecodeStub(stubAddr, pageStride, out nint actualTarget);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded, Is.True);
                Assert.That(actualTarget, Is.EqualTo(expectedTarget));
            }
        }
    }

    [Test]
    public unsafe void TryDecodeX64PrecodeStub_rejects_invalid_strides_and_unaligned_stubs()
    {
        const int expectedStride = 16384;
        byte[] buffer = GC.AllocateArray<byte>(expectedStride + 128, pinned: true);
        fixed (byte* basePtr = buffer)
        {
            nint alignedAddr = ((nint)basePtr + 64) & ~(nint)(nint.Size - 1);
            byte* stub = (byte*)alignedAddr;

            // Non-stub prologue bytes (push rbx; sub rsp, ...)
            stub[0] = 0x53;
            stub[1] = 0x48;
            bool nonStub = PrecodeStubResolver.TryDecodeX64PrecodeStub(alignedAddr, expectedStride, out nint nonStubTarget);

            // Invalid or mismatched strides must be rejected before touching slotAddress
            stub[0] = 0xFF;
            stub[1] = 0x25;
            int[] rejectedStrides = [32, -32, 4096, 8192, 12288, 32768, 65536, 131072];
            bool[] strideResults = new bool[rejectedStrides.Length];
            for (int i = 0; i < rejectedStrides.Length; i++)
            {
                Unsafe.WriteUnaligned(stub + 2, rejectedStrides[i] - 6);
                strideResults[i] = PrecodeStubResolver.TryDecodeX64PrecodeStub(alignedAddr, expectedStride, out _);
            }

            // Invalid expectedStride arguments are rejected even when disp32 matches
            Unsafe.WriteUnaligned(stub + 2, 8192 - 6);
            bool invalidExpected8K = PrecodeStubResolver.TryDecodeX64PrecodeStub(alignedAddr, 8192, out _);
            Unsafe.WriteUnaligned(stub + 2, 4096 - 6);
            bool invalidExpected4K = PrecodeStubResolver.TryDecodeX64PrecodeStub(alignedAddr, 4096, out _);
            Unsafe.WriteUnaligned(stub + 2, 32768 - 6);
            bool invalidExpected32K = PrecodeStubResolver.TryDecodeX64PrecodeStub(alignedAddr, 32768, out _);

            // Misaligned stub address (+1 makes the page-strided slot misaligned too)
            byte* misalignedStub = (byte*)(alignedAddr + 1);
            misalignedStub[0] = 0xFF;
            misalignedStub[1] = 0x25;
            Unsafe.WriteUnaligned(misalignedStub + 2, expectedStride - 6);
            bool misaligned = PrecodeStubResolver.TryDecodeX64PrecodeStub(alignedAddr + 1, expectedStride, out _);

            // Aligned valid stride holding zero target
            nint slotAddr = alignedAddr + expectedStride;
            *(nint*)slotAddr = 0;
            stub[0] = 0xFF;
            stub[1] = 0x25;
            Unsafe.WriteUnaligned(stub + 2, expectedStride - 6);
            bool zeroTarget = PrecodeStubResolver.TryDecodeX64PrecodeStub(alignedAddr, expectedStride, out nint zeroTargetValue);

            bool zeroAddr = PrecodeStubResolver.TryDecodeX64PrecodeStub(0, expectedStride, out nint zeroAddrTarget);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(nonStub, Is.False);
                Assert.That(nonStubTarget, Is.EqualTo((nint)0));
                for (int i = 0; i < rejectedStrides.Length; i++)
                    Assert.That(strideResults[i], Is.False, $"stride {rejectedStrides[i]} must be rejected");
                Assert.That(invalidExpected8K, Is.False);
                Assert.That(invalidExpected4K, Is.False);
                Assert.That(invalidExpected32K, Is.False);
                Assert.That(misaligned, Is.False);
                Assert.That(zeroTarget, Is.False);
                Assert.That(zeroTargetValue, Is.EqualTo((nint)0));
                Assert.That(zeroAddr, Is.False);
                Assert.That(zeroAddrTarget, Is.EqualTo((nint)0));
            }
        }
    }

    [Test]
    public unsafe void TryDecodeArm64PrecodeStub_decodes_valid_coreclr_page_strides([Values(16384, 65536)] int pageStride)
    {
        byte[] buffer = GC.AllocateArray<byte>(pageStride + 64, pinned: true);
        fixed (byte* basePtr = buffer)
        {
            nint stubAddr = ((nint)basePtr + 16) & ~(nint)(nint.Size - 1);
            nint slotAddr = stubAddr + pageStride;
            nint expectedTarget = 0x1234_5678;
            *(nint*)slotAddr = expectedTarget;

            WriteSyntheticPrecodeStub(stubAddr, pageStride, Architecture.Arm64);

            bool decoded = PrecodeStubResolver.TryDecodeArm64PrecodeStub(stubAddr, pageStride, out nint actualTarget);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded, Is.True);
                Assert.That(actualTarget, Is.EqualTo(expectedTarget));
            }
        }
    }

    [Test]
    public unsafe void TryDecodeArm64PrecodeStub_rejects_invalid_strides_mismatched_registers_xzr_and_unaligned_addresses()
    {
        const int expectedStride = 16384;
        byte[] buffer = GC.AllocateArray<byte>(expectedStride + 128, pinned: true);
        fixed (byte* basePtr = buffer)
        {
            nint alignedAddr = ((nint)basePtr + 64) & ~(nint)(nint.Size - 1);
            *(nint*)(alignedAddr + expectedStride) = 0x1234_5678;
            uint* words = (uint*)alignedAddr;
            uint validImm19 = (uint)(expectedStride >> 2);

            // Invalid or mismatched strides must be rejected before touching slotAddress
            words[1] = 0xD61F0000u | (11u << 5);
            int[] rejectedStrides = [32, -32, 4096, 8192, 12288, 32768, 65536, 131072];
            bool[] strideResults = new bool[rejectedStrides.Length];
            for (int i = 0; i < rejectedStrides.Length; i++)
            {
                words[0] = 0x58000000u | ((uint)((rejectedStrides[i] >> 2) & 0x7FFFF) << 5) | 11u;
                strideResults[i] = PrecodeStubResolver.TryDecodeArm64PrecodeStub(alignedAddr, expectedStride, out _);
            }

            // Invalid expectedStride arguments are rejected even when imm19 matches
            words[0] = 0x58000000u | ((8192u >> 2) << 5) | 11u;
            bool invalidExpected8K = PrecodeStubResolver.TryDecodeArm64PrecodeStub(alignedAddr, 8192, out _);
            words[0] = 0x58000000u | ((4096u >> 2) << 5) | 11u;
            bool invalidExpected4K = PrecodeStubResolver.TryDecodeArm64PrecodeStub(alignedAddr, 4096, out _);
            words[0] = 0x58000000u | ((32768u >> 2) << 5) | 11u;
            bool invalidExpected32K = PrecodeStubResolver.TryDecodeArm64PrecodeStub(alignedAddr, 32768, out _);

            // Mismatched registers: ldr x11, #expectedStride; br x12
            words[0] = 0x58000000u | (validImm19 << 5) | 11u;
            words[1] = 0xD61F0000u | (12u << 5);
            bool mismatchedReg = PrecodeStubResolver.TryDecodeArm64PrecodeStub(alignedAddr, expectedStride, out _);

            // Zero register (xzr = 31)
            words[0] = 0x58000000u | (validImm19 << 5) | 31u;
            words[1] = 0xD61F0000u | (31u << 5);
            bool zeroReg = PrecodeStubResolver.TryDecodeArm64PrecodeStub(alignedAddr, expectedStride, out _);

            // Valid 4-byte-aligned stub at +4 makes the page-strided slot only 4-byte aligned (not 8-byte aligned)
            uint* fourByteAligned = (uint*)(alignedAddr + 4);
            fourByteAligned[0] = 0x58000000u | (validImm19 << 5) | 11u;
            fourByteAligned[1] = 0xD61F0000u | (11u << 5);
            bool misalignedSlot = PrecodeStubResolver.TryDecodeArm64PrecodeStub(alignedAddr + 4, expectedStride, out _);

            // Unaligned stub address (+2)
            bool unalignedStub = PrecodeStubResolver.TryDecodeArm64PrecodeStub(alignedAddr + 2, expectedStride, out _);

            // Zero target in aligned slot
            *(nint*)(alignedAddr + expectedStride) = 0;
            words[0] = 0x58000000u | (validImm19 << 5) | 11u;
            words[1] = 0xD61F0000u | (11u << 5);
            bool zeroTarget = PrecodeStubResolver.TryDecodeArm64PrecodeStub(alignedAddr, expectedStride, out _);

            bool zeroAddr = PrecodeStubResolver.TryDecodeArm64PrecodeStub(0, expectedStride, out _);

            using (Assert.EnterMultipleScope())
            {
                for (int i = 0; i < rejectedStrides.Length; i++)
                    Assert.That(strideResults[i], Is.False, $"stride {rejectedStrides[i]} must be rejected");
                Assert.That(invalidExpected8K, Is.False);
                Assert.That(invalidExpected4K, Is.False);
                Assert.That(invalidExpected32K, Is.False);
                Assert.That(mismatchedReg, Is.False);
                Assert.That(zeroReg, Is.False);
                Assert.That(misalignedSlot, Is.False);
                Assert.That(unalignedStub, Is.False);
                Assert.That(zeroTarget, Is.False);
                Assert.That(zeroAddr, Is.False);
            }
        }
    }

    [Test]
    public unsafe void ResolveEntry_replaces_only_verified_final_tier_targets_and_reports_pending_stubs([Values(Architecture.X64, Architecture.Arm64)] Architecture arch)
    {
        const int pageStride = 16384;
        byte[] buffer = GC.AllocateArray<byte>(pageStride + 64, pinned: true);
        fixed (byte* basePtr = buffer)
        {
            nint stubAddr = ((nint)basePtr + 16) & ~(nint)(nint.Size - 1);
            nint slotAddr = stubAddr + pageStride;
            nint targetAddr = 0x7777_8888;
            *(nint*)slotAddr = targetAddr;

            WriteSyntheticPrecodeStub(stubAddr, pageStride, arch);

            nint verifiedTarget = PrecodeStubResolver.ResolveEntry(stubAddr, arch, pageStride, addr => addr == targetAddr);
            nint unverifiedTarget = PrecodeStubResolver.ResolveEntry(stubAddr, arch, pageStride, static _ => false);
            nint alreadyVerified = PrecodeStubResolver.ResolveEntry(stubAddr, arch, pageStride, addr => addr == stubAddr);
            nint unsupportedArch = PrecodeStubResolver.ResolveEntry(stubAddr, Architecture.Wasm, pageStride, addr => addr == targetAddr);
            bool stubPending = PrecodeStubResolver.IsPendingStub(stubAddr, arch, pageStride, static _ => false);
            bool resolvableStubPending = PrecodeStubResolver.IsPendingStub(stubAddr, arch, pageStride, addr => addr == targetAddr);
            bool resolvedEntryPending = PrecodeStubResolver.IsPendingStub(targetAddr, arch, pageStride, addr => addr == targetAddr);
            bool nonStubPending = PrecodeStubResolver.IsPendingStub(stubAddr + 32, arch, pageStride, static _ => false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(verifiedTarget, Is.EqualTo(targetAddr));
                Assert.That(unverifiedTarget, Is.EqualTo(stubAddr), "unverified or Tier-0 targets must remain on the stub");
                Assert.That(alreadyVerified, Is.EqualTo(stubAddr), "already-verified direct entries must not be decoded again");
                Assert.That(unsupportedArch, Is.EqualTo(stubAddr));
                Assert.That(stubPending, Is.True, "a stub whose target is not verified keeps the listener needed");
                Assert.That(resolvableStubPending, Is.False, "a stub whose target is verified needs no JIT event, since a scan resolves it from the cache");
                Assert.That(resolvedEntryPending, Is.False, "a resolved entry no longer needs the listener");
                Assert.That(nonStubPending, Is.False, "code that is not a precode stub can never resolve, so it must not hold the listener");
            }
        }
    }

    [Test]
    public unsafe void HasPendingStubs_reports_a_table_holding_a_stub_with_an_unverified_target()
    {
        Architecture arch = RuntimeInformation.ProcessArchitecture;
        if (arch is not (Architecture.X64 or Architecture.Arm64))
            Assert.Ignore("Precode stubs are decoded on x64 and ARM64 only.");

        int pageStride = PrecodeStubResolver.ExpectedPrecodePageStride;
        byte[] buffer = GC.AllocateArray<byte>(pageStride + 64, pinned: true);
        fixed (byte* basePtr = buffer)
        {
            nint stubAddr = ((nint)basePtr + 16) & ~(nint)(nint.Size - 1);
            *(nint*)(stubAddr + pageStride) = 0x7777_8888;
            WriteSyntheticPrecodeStub(stubAddr, pageStride, arch);
            delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] withStub = [null, (delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>)stubAddr];
            delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] withoutStub = [null, (delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>)(stubAddr + 32)];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(PrecodeStubResolver.HasPendingStubs<EthereumGasPolicy>(withStub), Is.True, "an unverified stub target keeps the listener needed");
                Assert.That(PrecodeStubResolver.HasPendingStubs<EthereumGasPolicy>(withoutStub), Is.False, "empty and direct entries need no JIT event");
            }
        }
    }

    [Test]
    public void Only_untraced_tables_keep_the_listener_running_and_instruction_traced_tables_keep_their_stubs()
    {
        Type vmType = typeof(VirtualMachine<EthereumGasPolicy>);
        Type Flag(string name) => vmType.GetNestedType(name, BindingFlags.NonPublic)!.MakeGenericType(typeof(EthereumGasPolicy));
        bool Resolves(Type flag) => (bool)vmType.GetMethod("ResolvesPrecodeStubs", BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(flag).Invoke(null, null)!;
        bool Tracks(Type flag) => (bool)vmType.GetMethod("TracksPrecodeStubs", BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(flag).Invoke(null, null)!;
        Type actions = Flag("ActionTracingFlag");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Resolves(typeof(OffFlag)) && Tracks(typeof(OffFlag)), Is.True, "warmup runs the untraced handlers, so their tables can resolve fully");
            Assert.That(Resolves(actions), Is.True, "action tables share most handlers with the warmed untraced ones");
            Assert.That(Tracks(actions), Is.False, "dedicated action handlers may never run, so they must not keep the listener running");
            Assert.That(Resolves(typeof(OnFlag)) || Tracks(typeof(OnFlag)), Is.False, "the tracer call dwarfs the stub jump");
            Assert.That(Resolves(Flag("SilentInstructionFlag")) || Tracks(Flag("SilentInstructionFlag")), Is.False, "filtered tables copy silent entries when built, so resolving the source would not reach them");
        }
    }

    [Test]
    public void Untracked_scans_pause_the_listener_after_its_tracked_tables_are_collected()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        PrecodeStubResolver.ResolvedSlot? actionsSlot = null;
        lifetime.EnsureStarted();

        WeakReference collected = TrackPendingTable(lifetime);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(collected.IsAlive, Is.False, "the lifetime must hold tracked tables weakly");

        ScanUntracked(lifetime, ref actionsSlot, new object(), 2);

        Assert.That(lifetime.IsPaused, Is.True, "a collected table holds no stub, so action-only traffic must still pause the listener");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TrackPendingTable(PrecodeStubResolver.ListenerLifetime lifetime)
    {
        object table = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;
        PrecodeStubResolver.ResolveIfNeeded(ref slot, table, 1, static _ => false, static _ => true, lifetime);
        return new WeakReference(table);
    }

    [Test]
    public void Lookups_after_an_unrelated_promotion_stop_rescanning_an_unchanged_table_after_the_retry_budget()
    {
        object handlers = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;
        int scans = 0;
        bool ScanTable(object _)
        {
            scans++;
            return false;
        }

        PrecodeStubResolver.ResolveIfNeeded(ref slot, handlers, 1, ScanTable);
        Assert.That(PrecodeStubResolver.ResolvedSlot.IsCurrent(slot, 1), Is.False);
        // A promotion in another table advances the version without changing these entries.
        for (int i = 0; i < 10; i++)
            PrecodeStubResolver.ResolveIfNeeded(ref slot, handlers, 2, ScanTable);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scans, Is.EqualTo(2 + PrecodeStubResolver.BackpatchRetryBudget), "the scan at the newer version must be recorded, or every later lookup rescans");
            Assert.That(PrecodeStubResolver.ResolvedSlot.IsCurrent(slot, 2), Is.True);
            Assert.That(PrecodeStubResolver.ResolvedSlot.IsCurrent(slot, 3), Is.False);
        }
    }

    [Test]
    public unsafe void ResolveIfNeeded_retries_bounded_times_when_stub_target_is_backpatched_after_first_scan(
        [Values(Architecture.X64, Architecture.Arm64)] Architecture arch)
    {
        const int pageStride = 16384;
        const int constantVersion = 1;
        nint unverifiedTarget = 0x1111_0000;
        nint verifiedTarget = 0x2222_0000;

        byte[] buffer = GC.AllocateArray<byte>(pageStride + 64, pinned: true);
        fixed (byte* basePtr = buffer)
        {
            nint stubAddr = ((nint)basePtr + 16) & ~(nint)(nint.Size - 1);
            nint slotAddr = stubAddr + pageStride;
            *(nint*)slotAddr = unverifiedTarget;

            WriteSyntheticPrecodeStub(stubAddr, pageStride, arch);

            nint[] table = [stubAddr];
            PrecodeStubResolver.ResolvedSlot? slot = null;
            int scans = 0;

            bool ScanTable(nint[] entries)
            {
                scans++;
                nint resolved = PrecodeStubResolver.ResolveEntry(entries[0], arch, pageStride, addr => addr == verifiedTarget);
                if (resolved == entries[0])
                    return false;

                entries[0] = resolved;
                return true;
            }

            // First scan sees the unverified pre-backpatch target while VerifiedVersion is already constantVersion.
            PrecodeStubResolver.ResolveIfNeeded(ref slot, table, constantVersion, ScanTable);
            PrecodeStubResolver.ResolvedSlot? slotAfterFirstScan = slot;
            nint entryAfterFirstScan = table[0];

            // CoreCLR backpatches the precode data slot AFTER emitting the JIT event (VerifiedVersion stays constant).
            *(nint*)slotAddr = verifiedTarget;
            PrecodeStubResolver.ResolveIfNeeded(ref slot, table, constantVersion, ScanTable);
            PrecodeStubResolver.ResolvedSlot? slotAfterBackpatch = slot;
            nint entryAfterBackpatch = table[0];

            // Further calls at the same version perform at most BackpatchRetryBudget no-op retries and never replace the slot.
            for (int i = 0; i < 10; i++)
                PrecodeStubResolver.ResolveIfNeeded(ref slot, table, constantVersion, ScanTable);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(entryAfterFirstScan, Is.EqualTo(stubAddr));
                Assert.That(slotAfterFirstScan, Is.Not.Null);
                Assert.That(entryAfterBackpatch, Is.EqualTo(verifiedTarget), "bounded retry must pick up a target backpatched after the first scan");
                Assert.That(slotAfterBackpatch, Is.Not.Null);
                Assert.That(slot, Is.SameAs(slotAfterBackpatch), "no-op retries must not replace the slot");
                Assert.That(scans, Is.EqualTo(2 + PrecodeStubResolver.BackpatchRetryBudget), "retries must stop after BackpatchRetryBudget no-op scans");
            }
        }
    }

    [TestCase(null, null, false, TestName = "No profiler env vars")]
    [TestCase("", "", false, TestName = "Empty profiler env vars")]
    [TestCase("0", null, false, TestName = "DOTNET_ENABLE_PROFILING=0")]
    [TestCase("00", null, false, TestName = "DOTNET_ENABLE_PROFILING=00")]
    [TestCase("0x0", null, false, TestName = "DOTNET_ENABLE_PROFILING=0x0")]
    [TestCase("0", "1", false, TestName = "DOTNET_ENABLE_PROFILING=0 overrides CORECLR_ENABLE_PROFILING=1")]
    [TestCase("1", null, true, TestName = "DOTNET_ENABLE_PROFILING=1")]
    [TestCase("1", "0", true, TestName = "DOTNET_ENABLE_PROFILING=1 overrides CORECLR_ENABLE_PROFILING=0")]
    [TestCase("2", null, true, TestName = "DOTNET_ENABLE_PROFILING=2")]
    [TestCase("0x1", null, true, TestName = "DOTNET_ENABLE_PROFILING=0x1")]
    [TestCase("01", null, true, TestName = "DOTNET_ENABLE_PROFILING=01")]
    [TestCase("true", null, true, TestName = "Non-numeric DOTNET_ENABLE_PROFILING conservatively disables resolution")]
    [TestCase(null, "1", true, TestName = "CORECLR_ENABLE_PROFILING=1")]
    [TestCase("", "1", true, TestName = "Empty DOTNET falls back to CORECLR_ENABLE_PROFILING=1")]
    [TestCase(null, "2", true, TestName = "CORECLR_ENABLE_PROFILING=2")]
    [TestCase(null, "0", false, TestName = "CORECLR_ENABLE_PROFILING=0")]
    [TestCase(null, "0x0", false, TestName = "CORECLR_ENABLE_PROFILING=0x0")]
    public void IsStartupProfilerEnabled_matches_coreclr_precedence_and_conservatively_handles_non_numeric_values(
        string? dotnetEnableProfiling, string? coreclrEnableProfiling, bool expected)
    {
        bool actual = PrecodeStubResolver.IsStartupProfilerEnabled(name => name switch
        {
            "DOTNET_ENABLE_PROFILING" => dotnetEnableProfiling,
            "CORECLR_ENABLE_PROFILING" => coreclrEnableProfiling,
            _ => null
        });

        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void Resolution_switch_is_enabled_for_these_tests_and_set_by_the_runner()
    {
        using Stream template = typeof(PrecodeStubResolverTests).Assembly.GetManifestResourceStream("Runner.runtimeconfig.template.json")!;
        using JsonDocument runnerConfig = JsonDocument.Parse(template);
        bool runnerEnables = runnerConfig.RootElement.GetProperty("configProperties")
            .TryGetProperty(PrecodeStubResolver.ResolutionSwitchName, out JsonElement value) && value.ValueKind == JsonValueKind.True;

        using (Assert.EnterMultipleScope())
        {
            // Without the switch every live resolver test in this file skips instead of failing.
            Assert.That(AppContext.TryGetSwitch(PrecodeStubResolver.ResolutionSwitchName, out bool enabled) && enabled, Is.True);
            Assert.That(runnerEnables, Is.True);
        }
    }

    [Test]
    public void TryObserveTransaction_bounds_listener_lifetime_while_active_or_paused()
    {
        const long limit = 3;
        long observed = 0;

        bool uninitialized = PrecodeStubResolver.TryObserveTransaction(PrecodeStubResolver.ListenerUninitialized, ref observed, limit);
        bool stopped = PrecodeStubResolver.TryObserveTransaction(PrecodeStubResolver.ListenerStopped, ref observed, limit);
        long afterInactive = observed;

        bool tx1 = PrecodeStubResolver.TryObserveTransaction(PrecodeStubResolver.ListenerActive, ref observed, limit);
        bool tx2 = PrecodeStubResolver.TryObserveTransaction(PrecodeStubResolver.ListenerActive, ref observed, limit);
        bool tx3 = PrecodeStubResolver.TryObserveTransaction(PrecodeStubResolver.ListenerActive, ref observed, limit);
        bool tx4 = PrecodeStubResolver.TryObserveTransaction(PrecodeStubResolver.ListenerActive, ref observed, limit);
        bool pausedTx = PrecodeStubResolver.TryObserveTransaction(PrecodeStubResolver.ListenerPaused, ref observed, limit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(uninitialized, Is.False);
            Assert.That(stopped, Is.False);
            Assert.That(afterInactive, Is.EqualTo(0L));
            Assert.That(tx1, Is.False);
            Assert.That(tx2, Is.False);
            Assert.That(tx3, Is.False);
            Assert.That(tx4, Is.True);
            Assert.That(pausedTx, Is.True, "a paused listener still spends its budget");
            Assert.That(observed, Is.EqualTo(limit + 2));
        }
    }

    [Test]
    public void Listener_lifetime_disposes_past_the_transaction_limit_and_stays_stopped()
    {
        const long limit = 2;
        int starts = 0;
        Reactive.AnonymousDisposable? listener = null;
        PrecodeStubResolver.ListenerLifetime lifetime = new(() =>
        {
            starts++;
            return listener = new Reactive.AnonymousDisposable(static () => { });
        });

        lifetime.OnTransactionPrepared(limit);
        lifetime.EnsureStarted();
        for (int i = 0; i < limit; i++)
            lifetime.OnTransactionPrepared(limit);
        bool activeAtLimit = lifetime.IsActive;
        bool disposedAtLimit = listener!.IsDisposed;

        lifetime.OnTransactionPrepared(limit);
        bool activePastLimit = lifetime.IsActive;
        bool disposedPastLimit = listener.IsDisposed;

        lifetime.OnTransactionPrepared(limit);
        lifetime.EnsureStarted();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activeAtLimit, Is.True, "the listener must survive up to the limit");
            Assert.That(disposedAtLimit, Is.False);
            Assert.That(activePastLimit, Is.False, "the listener must stop on the first transaction past the limit");
            Assert.That(disposedPastLimit, Is.True, "the listener must be disposed when it stops");
            Assert.That(lifetime.IsActive, Is.False, "a stopped listener must not restart");
            Assert.That(starts, Is.EqualTo(1));
            Assert.That(lifetime.ObservedTransactions, Is.EqualTo(limit + 1), "transactions before the start or after the stop do not count");
        }
    }

    [Test]
    public void Listener_pauses_once_no_live_table_has_pending_stubs_and_resumes_for_a_new_one()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        HashSet<object> pending = [];
        object noTrace = new(), cancelable = new(), forkTable = new();
        PrecodeStubResolver.ResolvedSlot? noTraceSlot = null, cancelableSlot = null, forkSlot = null;
        lifetime.EnsureStarted();
        pending.UnionWith([noTrace, cancelable]);
        Scan(lifetime, pending, ref noTraceSlot, noTrace, 1);
        Scan(lifetime, pending, ref cancelableSlot, cancelable, 1);

        pending.Remove(noTrace);
        Scan(lifetime, pending, ref noTraceSlot, noTrace, 2);
        bool activeWhileOneTablePending = lifetime.IsActive;

        // The cancelable table resolves without another scan of its own.
        pending.Remove(cancelable);
        Scan(lifetime, pending, ref noTraceSlot, noTrace, 3);
        bool pausedOnceNoTablePending = lifetime.IsPaused;
        bool firstListenerDisposed = listeners[0].IsDisposed;

        pending.Add(forkTable);
        Scan(lifetime, pending, ref forkSlot, forkTable, 3);
        bool resumedForNewPendingTable = lifetime.IsActive;

        pending.Remove(forkTable);
        Scan(lifetime, pending, ref forkSlot, forkTable, 4);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activeWhileOneTablePending, Is.True, "one pending table keeps the listener running");
            Assert.That(pausedOnceNoTablePending, Is.True, "the listener pauses once no live table has a pending stub");
            Assert.That(firstListenerDisposed, Is.True, "pausing disposes the listener");
            Assert.That(resumedForNewPendingTable, Is.True, "a later table with pending stubs, such as a new fork, resumes the listener");
            Assert.That(listeners, Has.Count.EqualTo(2));
            Assert.That(lifetime.IsPaused, Is.True);
            Assert.That(listeners[1].IsDisposed, Is.True);
        }
    }

    [Test]
    public void Listener_stays_running_for_a_table_built_before_any_handler_was_verified()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        HashSet<object> pending = [];
        object early = new(), later = new();
        PrecodeStubResolver.ResolvedSlot? earlySlot = null, laterSlot = null;
        lifetime.EnsureStarted();
        pending.Add(early);
        Scan(lifetime, pending, ref earlySlot, early, 0);
        Scan(lifetime, pending, ref laterSlot, later, 1);
        bool activeWhileEarlyTablePending = lifetime.IsActive;

        pending.Remove(early);
        Scan(lifetime, pending, ref laterSlot, later, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activeWhileEarlyTablePending, Is.True, "a table built at version 0 must still hold the listener");
            Assert.That(lifetime.IsPaused, Is.True);
        }
    }

    [Test]
    public void Listener_stays_running_while_a_new_table_with_pending_stubs_is_being_scanned()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        HashSet<object> pending = [];
        object resolvedTable = new(), newTable = new();
        PrecodeStubResolver.ResolvedSlot? resolvedSlot = null, newSlot = null;
        lifetime.EnsureStarted();
        pending.Add(resolvedTable);
        Scan(lifetime, pending, ref resolvedSlot, resolvedTable, 1);
        pending.Remove(resolvedTable);
        pending.Add(newTable);
        bool activeDuringScan = false;

        // Another thread rescans a resolved table while this one is still scanning a new table that holds pending stubs.
        PrecodeStubResolver.ResolveIfNeeded(ref newSlot, newTable, 1, _ =>
        {
            PrecodeStubResolver.ResolvedSlot? concurrentSlot = resolvedSlot;
            Scan(lifetime, pending, ref concurrentSlot, resolvedTable, 2);
            activeDuringScan = lifetime.IsActive;
            return false;
        }, pending.Contains, lifetime);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activeDuringScan, Is.True, "a JIT event that arrives during the scan of a pending table must not be lost");
            Assert.That(listeners, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void Lookups_at_an_unchanged_version_stop_evaluating_tables_after_the_retry_budget()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        object table = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;
        int evaluations = 0;
        lifetime.EnsureStarted();
        for (int i = 0; i < 1 + PrecodeStubResolver.BackpatchRetryBudget; i++)
            PrecodeStubResolver.ResolveIfNeeded(ref slot, table, 1, static _ => false, _ => ++evaluations > 0, lifetime);

        int evaluationsWhileScanning = evaluations;
        for (int i = 0; i < 10; i++)
            PrecodeStubResolver.ResolveIfNeeded(ref slot, table, 1, static _ => false, _ => ++evaluations > 0, lifetime);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(evaluationsWhileScanning, Is.GreaterThan(0));
            Assert.That(evaluations, Is.EqualTo(evaluationsWhileScanning), "transaction preparation must not re-check live tables once the retries are spent");
        }
    }

    [Test]
    public void Paused_listener_resumes_before_a_new_table_with_pending_stubs_is_scanned()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        HashSet<object> pending = [];
        object resolvedTable = new(), newTable = new();
        PrecodeStubResolver.ResolvedSlot? resolvedSlot = null, newSlot = null;
        lifetime.EnsureStarted();
        Scan(lifetime, pending, ref resolvedSlot, resolvedTable, 1);
        bool pausedBeforeScan = lifetime.IsPaused;
        pending.Add(newTable);
        bool activeDuringScan = false;

        PrecodeStubResolver.ResolveIfNeeded(ref newSlot, newTable, 1, _ =>
        {
            activeDuringScan = lifetime.IsActive;
            return false;
        }, pending.Contains, lifetime);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pausedBeforeScan, Is.True);
            Assert.That(activeDuringScan, Is.True, "JIT events that arrive while the new table is scanned must not be lost");
        }
    }

    [Test]
    public void Listener_budget_counts_while_paused_and_stops_for_good()
    {
        const long limit = 2;
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        HashSet<object> pending = [];
        object table = new(), forkTable = new();
        PrecodeStubResolver.ResolvedSlot? slot = null, forkSlot = null;
        lifetime.EnsureStarted();
        Scan(lifetime, pending, ref slot, table, 1);
        for (int i = 0; i < limit; i++)
            lifetime.OnTransactionPrepared(limit);
        bool pausedAtLimit = lifetime.IsPaused;

        lifetime.OnTransactionPrepared(limit);
        bool stoppedPastLimit = lifetime.IsStopped;
        pending.Add(forkTable);
        Scan(lifetime, pending, ref forkSlot, forkTable, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pausedAtLimit, Is.True);
            Assert.That(stoppedPastLimit, Is.True, "a paused listener still stops at the budget");
            Assert.That(lifetime.IsStopped, Is.True, "a pending table must not resume a stopped listener");
            Assert.That(listeners, Has.Count.EqualTo(1));
            Assert.That(lifetime.ObservedTransactions, Is.EqualTo(limit + 1));
        }
    }

    [Test]
    public void Listener_stops_pausing_after_the_resume_cap()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        HashSet<object> pending = [];
        object table = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;
        lifetime.EnsureStarted();
        for (int version = 1; version <= 2 * (PrecodeStubResolver.MaxListenerResumes + 1); version++)
        {
            if (!pending.Add(table))
                pending.Remove(table);
            Scan(lifetime, pending, ref slot, table, version);
        }

        // An action scan after the cap must not pause it either, though no tracked table is pending.
        pending.Clear();
        PrecodeStubResolver.ResolvedSlot? actionsSlot = null;
        ScanUntracked(lifetime, ref actionsSlot, new object(), 2 * (PrecodeStubResolver.MaxListenerResumes + 1) + 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(listeners, Has.Count.EqualTo(1 + PrecodeStubResolver.MaxListenerResumes));
            Assert.That(lifetime.IsActive, Is.True, "after the cap the listener runs to the budget instead of restarting EventPipe again");
        }
    }

    [Test]
    public void Listener_that_fails_to_resume_stops_without_failing_the_scan()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        List<Exception> failures = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners, maxStarts: 1, reportFailure: failures.Add);
        HashSet<object> pending = [];
        object table = new(), forkTable = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;
        lifetime.EnsureStarted();
        Scan(lifetime, pending, ref slot, table, 1);
        pending.Add(forkTable);

        Assert.DoesNotThrow(() =>
        {
            PrecodeStubResolver.ResolvedSlot? forkSlot = null;
            Scan(lifetime, pending, ref forkSlot, forkTable, 1);
        });
        Assert.That(lifetime.IsStopped, Is.True);
        AssertFailureReported(failures, "EventPipe session unavailable");
    }

    [Test]
    public void Listener_that_fails_to_pause_stops_without_failing_the_scan()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        List<Exception> failures = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners, throwOnDispose: true, reportFailure: failures.Add);
        HashSet<object> pending = [];
        object table = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;
        lifetime.EnsureStarted();

        Assert.DoesNotThrow(() => Scan(lifetime, pending, ref slot, table, 1));
        Assert.That(lifetime.IsStopped, Is.True, "a listener whose disposal failed must not be restarted");
        AssertFailureReported(failures, "EventPipe session stuck");
    }

    [Test]
    public void Listener_failure_is_reported_only_after_the_stop_is_final([Values] bool failsToStart)
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners, maxStarts: failsToStart ? 0 : 1, throwOnDispose: !failsToStart,
            reportFailure: static _ => throw new InvalidOperationException("logger failed"));
        HashSet<object> pending = [];
        object table = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;

        if (failsToStart)
            Assert.That(lifetime.EnsureStarted, Throws.InvalidOperationException.With.Message.EqualTo("logger failed"));
        else
        {
            lifetime.EnsureStarted();
            Assert.That(() => Scan(lifetime, pending, ref slot, table, 1), Throws.InvalidOperationException.With.Message.EqualTo("logger failed"));
        }

        pending.Add(table);
        lifetime.EnsureStarted();
        Scan(lifetime, pending, ref slot, table, 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lifetime.IsStopped, Is.True, "a reporter that throws must not leave the listener restartable");
            Assert.That(listeners, Has.Count.EqualTo(failsToStart ? 0 : 1));
        }
    }

    [Test]
    public void Dispose_failure_during_a_planned_stop_is_not_reported()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        List<Exception> failures = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners, throwOnDispose: true, reportFailure: failures.Add);
        lifetime.EnsureStarted();

        lifetime.OnTransactionPrepared(0);

        Assert.That(lifetime.IsStopped, Is.True);
        AssertFailureReported(failures, null);
    }

    // Dispatch falls back to stubs silently, so the report is an operator's only reason for the slower path.
    private static void AssertFailureReported(List<Exception> failures, string? expectedMessage) =>
        Assert.That(failures.Select(static failure => failure.Message),
            expectedMessage is null ? Is.Empty : Is.EqualTo(new[] { expectedMessage }));

    private static PrecodeStubResolver.ListenerLifetime CreateLifetime(
        List<Reactive.AnonymousDisposable> listeners, int maxStarts = int.MaxValue, bool throwOnDispose = false, Action<Exception>? reportFailure = null) =>
        new(() =>
        {
            if (listeners.Count >= maxStarts)
                throw new InvalidOperationException("EventPipe session unavailable");

            Reactive.AnonymousDisposable listener = new(throwOnDispose ? static () => throw new InvalidOperationException("EventPipe session stuck") : static () => { });
            listeners.Add(listener);
            return listener;
        }, reportFailure);

    private static void Scan(
        PrecodeStubResolver.ListenerLifetime lifetime, HashSet<object> pending, ref PrecodeStubResolver.ResolvedSlot? slot, object table, int version) =>
        PrecodeStubResolver.ResolveIfNeeded(ref slot, table, version, static _ => false, pending.Contains, lifetime);

    private static void ScanUntracked(PrecodeStubResolver.ListenerLifetime lifetime, ref PrecodeStubResolver.ResolvedSlot? slot, object table, int version) =>
        PrecodeStubResolver.ResolveIfNeeded(ref slot, table, version, static _ => false, null, lifetime);

    [Test]
    public void Untracked_scans_pause_the_listener_once_tracked_tables_resolve_but_never_resume_it()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        HashSet<object> pending = [];
        object noTrace = new(), actions = new(), laterActions = new();
        PrecodeStubResolver.ResolvedSlot? noTraceSlot = null, actionsSlot = null, laterActionsSlot = null;
        lifetime.EnsureStarted();

        ScanUntracked(lifetime, ref actionsSlot, actions, 1);
        bool activeBeforeAnyTableIsTracked = lifetime.IsActive;

        pending.Add(noTrace);
        Scan(lifetime, pending, ref noTraceSlot, noTrace, 1);
        ScanUntracked(lifetime, ref actionsSlot, actions, 2);
        bool activeWhileTrackedTablePending = lifetime.IsActive;

        pending.Remove(noTrace);
        ScanUntracked(lifetime, ref actionsSlot, actions, 3);
        bool pausedByUntrackedScan = lifetime.IsPaused;

        ScanUntracked(lifetime, ref laterActionsSlot, laterActions, 4);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activeBeforeAnyTableIsTracked, Is.True, "the first untraced table may still be building, and a pause would miss its handlers");
            Assert.That(activeWhileTrackedTablePending, Is.True, "a pending untraced table keeps the listener running");
            Assert.That(pausedByUntrackedScan, Is.True, "action-only traffic must still pause the listener once the untraced tables resolve");
            Assert.That(lifetime.IsPaused, Is.True, "untracked tables never resume the listener");
            Assert.That(listeners, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void ProcessMethodEvent_filters_namespace_tiers_rejit_collectible_loads_and_reordered_payloads()
    {
        ConcurrentDictionary<nint, byte> verified = new();
        int version = 0;

        // Valid Optimized (FullOpts, tier=2, Jitted=0x8, ReJITID=null)
        bool addedOptimized = PrecodeStubResolver.ProcessMethodEvent(
            "MethodLoadVerbose_V2",
            StandardPayloadNames,
            BuildStandardPayload(0x1000UL, (2u << 7) | 0x8u, ValidRawCalliHelperNamespace, reJitId: null),
            verified,
            ref version);

        // Duplicate load of same address does not increment version again
        bool addedDuplicate = PrecodeStubResolver.ProcessMethodEvent(
            "MethodLoadVerbose_V2",
            StandardPayloadNames,
            BuildStandardPayload(0x1000UL, (2u << 7) | 0x8u, ValidRawCalliHelperNamespace, reJitId: null),
            verified,
            ref version);

        // Optimized (tier=2) with non-zero ReJITID is rejected (profiler ReJIT of an Optimized body)
        bool rejectedOptimizedReJit = PrecodeStubResolver.ProcessMethodEvent(
            "MethodLoadVerbose_V2",
            StandardPayloadNames,
            BuildStandardPayload(0x2000UL, (2u << 7) | 0x8u, ValidRawCalliHelperNamespace, reJitId: 1UL),
            verified,
            ref version);

        // Ordinary OptimizedTier1 (tier=4) promotion carries non-zero NativeCodeVersionId in ReJITID and is accepted
        bool addedTier1Promotion = PrecodeStubResolver.ProcessMethodEvent(
            "MethodLoadVerbose_V2",
            StandardPayloadNames,
            BuildStandardPayload(0x3000UL, (4u << 7) | 0x8u, ValidRawCalliHelperNamespace, reJitId: 2UL),
            verified,
            ref version);

        // Wrong namespace is rejected
        bool rejectedNamespace = PrecodeStubResolver.ProcessMethodEvent(
            "MethodLoadVerbose_V2",
            StandardPayloadNames,
            BuildStandardPayload(0x4000UL, (2u << 7) | 0x8u, "Nethermind.Evm.VirtualMachine`1", reJitId: null),
            verified,
            ref version);

        // Non-final tier (QuickJitted = 3) is rejected
        bool rejectedTier0 = PrecodeStubResolver.ProcessMethodEvent(
            "MethodLoadVerbose_V2",
            StandardPayloadNames,
            BuildStandardPayload(0x5000UL, (3u << 7) | 0x8u, ValidRawCalliHelperNamespace, reJitId: null),
            verified,
            ref version);

        // Reordered field names fall back to name scan and succeed
        ReadOnlyCollection<string> reorderedNames = new(["MethodFlags", "MethodNamespace", "MethodStartAddress"]);
        ReadOnlyCollection<object?> reorderedPayload = new([(2u << 7) | 0x8u, ValidRawCalliHelperNamespace, 0x6000UL]);
        bool addedReordered = PrecodeStubResolver.ProcessMethodEvent(
            "MethodLoadVerbose_V2",
            reorderedNames,
            reorderedPayload,
            verified,
            ref version);

        // Handlers instantiated over collectible types report under the same names, so no event can be attributed to permanent code
        bool rejectedAfterCollectibleLoad = PrecodeStubResolver.ProcessMethodEvent(
            "MethodLoadVerbose_V2",
            StandardPayloadNames,
            BuildStandardPayload(0x8000UL, (4u << 7) | 0x8u, ValidRawCalliHelperNamespace, reJitId: 1UL),
            verified,
            ref version,
            verificationDisabled: true);

        // Malformed / mismatched / unknown events are safely ignored
        bool ignoredMismatch = PrecodeStubResolver.ProcessMethodEvent(
            "MethodLoadVerbose_V2",
            reorderedNames,
            new ReadOnlyCollection<object?>([(2u << 7) | 0x8u]),
            verified,
            ref version);
        bool ignoredEvent = PrecodeStubResolver.ProcessMethodEvent(
            "MethodJittingStarted",
            StandardPayloadNames,
            BuildStandardPayload(0x7000UL, (2u << 7) | 0x8u, ValidRawCalliHelperNamespace, reJitId: null),
            verified,
            ref version);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(addedOptimized, Is.True);
            Assert.That(addedDuplicate, Is.False);
            Assert.That(rejectedOptimizedReJit, Is.False);
            Assert.That(addedTier1Promotion, Is.True);
            Assert.That(rejectedNamespace, Is.False);
            Assert.That(rejectedTier0, Is.False);
            Assert.That(addedReordered, Is.True);
            Assert.That(rejectedAfterCollectibleLoad, Is.False);
            Assert.That(ignoredMismatch, Is.False);
            Assert.That(ignoredEvent, Is.False);
            Assert.That(version, Is.EqualTo(3));
            Assert.That(verified.ContainsKey((nint)0x1000), Is.True);
            Assert.That(verified.ContainsKey((nint)0x2000), Is.False);
            Assert.That(verified.ContainsKey((nint)0x3000), Is.True);
            Assert.That(verified.ContainsKey((nint)0x6000), Is.True);
            Assert.That(verified.ContainsKey((nint)0x8000), Is.False);
        }
    }

    [Test]
    public void Collectible_assembly_load_disables_verification_and_stops_the_listener_for_good([Values] bool paused)
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime lifetime = CreateLifetime(listeners);
        HashSet<object> pending = [];
        object table = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;
        bool verificationDisabled = false;
        lifetime.EnsureStarted();
        if (paused)
            Scan(lifetime, pending, ref slot, table, 1);
        bool pausedBeforeLoad = lifetime.IsPaused;

        bool flaggedBeforeStop = false;
        void Stop()
        {
            flaggedBeforeStop = verificationDisabled;
            lifetime.Stop();
        }

        bool disabledByPermanentLoad = PrecodeStubResolver.ObserveAssemblyLoad(new StubAssembly(collectible: false), ref verificationDisabled, Stop);
        bool flaggedByPermanentLoad = verificationDisabled;
        bool stoppedByPermanentLoad = lifetime.IsStopped;
        bool disabledByCollectibleLoad = PrecodeStubResolver.ObserveAssemblyLoad(new StubAssembly(collectible: true), ref verificationDisabled, Stop);
        pending.Add(table);
        Scan(lifetime, pending, ref slot, table, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pausedBeforeLoad, Is.EqualTo(paused));
            Assert.That(disabledByPermanentLoad || flaggedByPermanentLoad || stoppedByPermanentLoad, Is.False, "a permanent assembly cannot free handler code");
            Assert.That(disabledByCollectibleLoad, Is.True);
            Assert.That(verificationDisabled, Is.True, "no address can be verified once handlers may be instantiated over collectible types");
            Assert.That(flaggedBeforeStop, Is.True, "until the deferred stop runs, the flag is what discards events and declines starts");
            Assert.That(lifetime.IsStopped, Is.True);
            Assert.That(listeners, Has.Count.EqualTo(1), "a pending table must not restart the listener");
            Assert.That(listeners[0].IsDisposed, Is.True);
        }
    }

    [Test]
    public void Listener_whose_first_start_fails_or_is_declined_stops_for_good([Values] bool throws)
    {
        int starts = 0;
        List<Exception> failures = [];
        PrecodeStubResolver.ListenerLifetime lifetime = new(() =>
        {
            starts++;
            return throws ? throw new InvalidOperationException("EventPipe session unavailable") : (IDisposable?)null;
        }, failures.Add);
        object table = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;

        Assert.DoesNotThrow(lifetime.EnsureStarted, "a table build must not fail because the listener could not start");
        lifetime.EnsureStarted();
        Scan(lifetime, [table], ref slot, table, 1);
        lifetime.OnTransactionPrepared(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lifetime.IsStopped, Is.True);
            Assert.That(starts, Is.EqualTo(1), "later builds and scans must not retry the start");
            Assert.That(lifetime.ObservedTransactions, Is.Zero);
        }

        AssertFailureReported(failures, throws ? "EventPipe session unavailable" : null);
    }

    [Test]
    public void Start_while_the_listener_starts_keeps_one_listener()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        PrecodeStubResolver.ListenerLifetime? lifetime = null;
        int calls = 0;
        lifetime = new(() =>
        {
            if (calls++ == 0)
                lifetime!.EnsureStarted();

            Reactive.AnonymousDisposable listener = new(static () => { });
            listeners.Add(listener);
            return listener;
        });

        lifetime.EnsureStarted();
        lifetime.OnTransactionPrepared(0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(listeners, Has.Count.EqualTo(1), "the lock is reentrant, so a table built inside the factory can start the listener again");
            Assert.That(listeners[0].IsDisposed, Is.True, "a budget stop must dispose the only listener");
        }
    }

    [Test]
    public void Scan_while_the_listener_resumes_spends_no_resume()
    {
        List<Reactive.AnonymousDisposable> listeners = [];
        HashSet<object> pending = [];
        object table = new(), nested = new();
        PrecodeStubResolver.ResolvedSlot? slot = null;
        bool nestedPending = false;
        PrecodeStubResolver.ListenerLifetime? lifetime = null;
        lifetime = new(() =>
        {
            if (listeners.Count > 0 && !nestedPending)
            {
                nestedPending = true;
                lifetime!.OnTableScanned(nested, _ => nestedPending);
                nestedPending = false;
            }

            Reactive.AnonymousDisposable listener = new(static () => { });
            listeners.Add(listener);
            return listener;
        });

        lifetime.EnsureStarted();
        for (int i = 0; i < 2 * PrecodeStubResolver.MaxListenerResumes; i++)
        {
            pending.Clear();
            Scan(lifetime, pending, ref slot, table, 2 * i + 1);
            pending.Add(table);
            Scan(lifetime, pending, ref slot, table, 2 * i + 2);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(listeners, Has.Count.EqualTo(1 + PrecodeStubResolver.MaxListenerResumes), "a scan nested in a resume must neither start a listener nor spend a resume");
            Assert.That(listeners.Take(PrecodeStubResolver.MaxListenerResumes).All(static l => l.IsDisposed), Is.True, "every listener but the last must be disposed when it pauses");
            Assert.That(lifetime.IsActive, Is.True, "past the cap the last listener runs to the budget");
            Assert.That(listeners[^1].IsDisposed, Is.False);
        }
    }

    [Test]
    public void Stop_while_the_listener_starts_is_final()
    {
        Reactive.AnonymousDisposable listener = new(static () => { });
        PrecodeStubResolver.ListenerLifetime? lifetime = null;
        lifetime = new(() =>
        {
            lifetime!.Stop();
            return listener;
        });

        lifetime.EnsureStarted();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lifetime.IsStopped, Is.True, "the lock is reentrant, so a stop can run inside the factory");
            Assert.That(listener.IsDisposed, Is.True);
        }
    }

    private sealed class StubAssembly(bool collectible) : Assembly
    {
        public override bool IsCollectible => collectible;
    }

    [Test]
    public Task Live_dispatch_table_resolves_executed_opcodes_to_verified_native_handlers() =>
        RunInFreshProcess<PrecodeStubResolverTests>(nameof(ResolveLiveDispatchTable));

    internal unsafe void ResolveLiveDispatchTable()
    {
        AssumeOptimizedLiveResolution();

        Instruction[] opcodes = [Instruction.PUSH1, Instruction.ADD, Instruction.MSTORE, Instruction.MLOAD, Instruction.SSTORE, Instruction.RETURN];
        byte[] code = Prepare.EvmCode
            .PushData(3)
            .PushData(4)
            .Op(Instruction.ADD)
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(0)
            .Op(Instruction.MLOAD)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        // First run with NullTxTracer compiles the untraced NoTrace (OffFlag, OffFlag) handlers.
        Execute(NullTxTracer.Instance, code);

        IReleaseSpec spec = SpecProvider.GetSpec(Activation);
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] raw =
            VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OffFlag, OffFlag>(spec);
        VirtualMachine<EthereumGasPolicy> vm = (VirtualMachine<EthereumGasPolicy>)Machine;
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] table =
            vm.GetOpcodeHandlers<OffFlag, OffFlag>();

        // EventPipe delivers MethodLoadVerbose_V2 asynchronously on a background dispatcher thread;
        // poll with a bounded timeout until all executed handlers resolve before running the verified table.
        Stopwatch deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            table = vm.GetOpcodeHandlers<OffFlag, OffFlag>();
            bool allResolved = true;
            foreach (Instruction opcode in opcodes)
            {
                nint resolved = (nint)table[(int)opcode];
                if (resolved == (nint)raw[(int)opcode] || !PrecodeStubResolver.IsVerifiedFinalTier(resolved))
                {
                    allResolved = false;
                    break;
                }
            }

            if (allResolved)
                break;

            Thread.Sleep(5);
        }

        AssertListenerNotStopped();

        // Execute again AFTER resolution so the test exercises the resolved direct native handlers end to end.
        TestState.Set(new StorageCell(Recipient, UInt256.Zero), UInt256.Zero);
        Execute(NullTxTracer.Instance, code);
        AssertStorage((UInt256)0, (UInt256)7);

        using (Assert.EnterMultipleScope())
        {
            foreach (Instruction opcode in opcodes)
            {
                nint resolved = (nint)table[(int)opcode];
                Assert.That(resolved, Is.Not.EqualTo((nint)raw[(int)opcode]), $"{opcode} should bypass its precode stub after compilation");
                Assert.That(PrecodeStubResolver.IsVerifiedFinalTier(resolved), Is.True, $"{opcode} must point to a verified final-tier handler");
            }

            delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] singleVerified =
                [raw[(int)Instruction.ADD]];
            Assert.That(PrecodeStubResolver.ResolveTable(singleVerified), Is.True, "ResolveTable must return true when resolving a verified stub");
            Assert.That(PrecodeStubResolver.ResolveTable(singleVerified), Is.False, "ResolveTable must return false when no entries change");
        }
    }

    internal const string LiveResolutionChildArgument = "--nethermind-precode-live-resolution";
    private const int IgnoredExitCode = 77;
    // A crash can end the child with any exit code, so an ignore also needs this line from the child's own handler.
    private const string IgnoredMarker = "Live resolution test ignored: ";

    /// <summary>Runs a live-resolution test body of <typeparamref name="TFixture"/> in a fresh child process.</summary>
    /// <remarks>
    /// Resolution is process-wide, and a collectible assembly loaded by any other test disables it for good. In a fresh
    /// process a stopped listener can only mean a listener failure, so the body can still fail on one.
    /// </remarks>
    internal static async Task RunInFreshProcess<TFixture>(string body, params string[] arguments)
        where TFixture : VirtualMachineTestsBase
    {
        (int exitCode, string output) = await PrecompileFaultTests.RunInChildProcess(
            typeof(TFixture).Assembly, [LiveResolutionChildArgument, typeof(TFixture).FullName!, body, .. arguments]);

        if (exitCode == IgnoredExitCode && output.Contains(IgnoredMarker, StringComparison.Ordinal))
            Assert.Ignore(output);

        Assert.That(exitCode, Is.Zero, output);
    }

    /// <summary>Runs one live-resolution test body in this process; started by the test assembly's entry point.</summary>
    /// <returns>0 when the body passes, <see cref="IgnoredExitCode"/> when it is ignored or inconclusive, and 1 otherwise.</returns>
    internal static int RunLiveResolutionChild(string fixtureName, string body, string[] arguments)
    {
        Type fixtureType = typeof(PrecodeStubResolverTests).Assembly.GetType(fixtureName, throwOnError: true)!;
        MethodInfo method = fixtureType.GetMethod(body, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        ParameterInfo[] parameters = method.GetParameters();
        object[] values = new object[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
            values[i] = Convert.ChangeType(arguments[i], parameters[i].ParameterType, CultureInfo.InvariantCulture);

        VirtualMachineTestsBase fixture = (VirtualMachineTestsBase)Activator.CreateInstance(fixtureType)!;
        try
        {
            fixture.Setup();
            method.Invoke(fixture, values);
            return 0;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is IgnoreException or InconclusiveException)
        {
            Console.Error.WriteLine(IgnoredMarker + exception.InnerException.Message);
            return IgnoredExitCode;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            fixture.TearDown();
        }
    }

    /// <summary>Skips a test when handlers cannot reach a final optimized tier, and fails it when the live listener has stopped.</summary>
    /// <remarks>
    /// Without JIT optimizations handlers compile at MinOpts, which the resolver never accepts; the deterministic
    /// <see cref="PrecodeStubResolver.IsFinalOptimizedJitMethod"/> cases cover that rejection.
    /// </remarks>
    internal static void AssumeOptimizedLiveResolution()
    {
        if (!PrecodeStubResolver.IsSupported)
            Assert.Ignore("Precode stub resolution is off: the opt-in switch is unset or the architecture/runtime is unsupported.");

        if (typeof(VirtualMachine<EthereumGasPolicy>).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled == true)
            Assert.Ignore("JIT optimizations are disabled, so no handler reaches a final optimized tier.");

        AssertListenerNotStopped();
    }

    /// <summary>Fails a test when the live listener has stopped for good.</summary>
    /// <remarks>A live body runs in a fresh process, far below the listener's transaction budget, so any stop is a failure.</remarks>
    internal static void AssertListenerNotStopped()
    {
        PrecodeStubResolver.EnsureInitialized();
        // A collectible load disables verification at once and stops the listener later, on the thread pool.
        bool verificationDisabled = (bool)typeof(PrecodeStubResolver).GetField("_verificationDisabled", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        if (PrecodeStubResolver.IsListenerStopped || verificationDisabled)
            Assert.Fail("Precode stub resolver listener stopped: a collectible assembly loaded, a start threw, or a dispose failed.");
    }

    private static unsafe void WriteSyntheticPrecodeStub(nint stubAddr, int pageStride, Architecture arch)
    {
        if (arch == Architecture.X64)
        {
            byte* stub = (byte*)stubAddr;
            stub[0] = 0xFF;
            stub[1] = 0x25;
            Unsafe.WriteUnaligned(stub + 2, pageStride - 6);
        }
        else
        {
            uint* words = (uint*)stubAddr;
            words[0] = 0x58000000u | ((uint)(pageStride >> 2) << 5) | 11u;
            words[1] = 0xD61F0000u | (11u << 5);
        }
    }

    private static ReadOnlyCollection<object?> BuildStandardPayload(
        ulong startAddress, uint methodFlags, string methodNamespace, object? reJitId) =>
        new([0UL, 0UL, startAddress, 64u, 0x06000001u, methodFlags, methodNamespace, "OpAdd", "void ()", (ushort)1, reJitId]);
}

[NonParallelizable]
public class PrecodeStubResolverIsolationTests : VirtualMachineTestsBase
{
    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.OsakaBlockTimestamp;

    private sealed class ActionOnlyTracer : TestAllTracerWithOutput
    {
        public override bool IsTracingActions => true;
        public override bool IsTracingInstructions => false;
    }

    private sealed class FilteredInstructionTracer(UInt256 mask) : TestAllTracerWithOutput, IInstructionTracingFilter
    {
        public UInt256 InstructionMask { get; } = mask;

        public List<Instruction> TracedOpcodes { get; } = [];

        public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env) => TracedOpcodes.Add(opcode);
    }

    [Test]
    public Task Traced_and_action_only_transactions_advance_listener_transaction_budget([Values] bool instructionTraced) =>
        PrecodeStubResolverTests.RunInFreshProcess<PrecodeStubResolverIsolationTests>(
            nameof(AdvanceBudgetWithTracedTransaction), instructionTraced.ToString(CultureInfo.InvariantCulture));

    internal void AdvanceBudgetWithTracedTransaction(bool instructionTraced)
    {
        if (!PrecodeStubResolver.IsSupported)
            Assert.Ignore("Precode stub resolution is off: the opt-in switch is unset or the architecture/runtime is unsupported.");

        PrecodeStubResolverTests.AssertListenerNotStopped();

        long before = PrecodeStubResolver.ObservedTransactions;
        byte[] code = Prepare.EvmCode.PushData(1).Op(Instruction.POP).Op(Instruction.STOP).Done;
        ITxTracer tracer = instructionTraced ? new TestAllTracerWithOutput() : new ActionOnlyTracer();

        Execute(tracer, code);

        Assert.That(PrecodeStubResolver.ObservedTransactions, Is.EqualTo(before + 1));
    }

    [Test]
    public Task Filtered_tracing_keeps_the_stubs_of_its_silent_and_traced_tables() =>
        PrecodeStubResolverTests.RunInFreshProcess<PrecodeStubResolverIsolationTests>(nameof(KeepFilteredTablesOnStubs));

    internal unsafe void KeepFilteredTablesOnStubs()
    {
        PrecodeStubResolverTests.AssumeOptimizedLiveResolution();

        UInt256 mask = UInt256.One << (int)Instruction.ADDMOD;
        byte[] code = Prepare.EvmCode
            .PushData(5)
            .PushData(4)
            .PushData(3)
            .Op(Instruction.ADDMOD)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Op(Instruction.STOP)
            .Done;

        VirtualMachine<EthereumGasPolicy> vm = (VirtualMachine<EthereumGasPolicy>)Machine;
        FilteredInstructionTracer tracer = new(mask);
        IReleaseSpec spec = SpecProvider.GetSpec(Activation);
        Type vmType = typeof(VirtualMachine<EthereumGasPolicy>);
        Type silentFlag = vmType.GetNestedType("SilentInstructionFlag", BindingFlags.NonPublic)!.MakeGenericType(typeof(EthereumGasPolicy));
        MethodInfo generate = vmType.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(static m => m.Name == "GenerateOpcodeHandlers" && m.GetParameters().Length == 2);
        nint rawSilentPush1 = Unsafe.As<nint[]>(generate.MakeGenericMethod(silentFlag, typeof(OffFlag)).Invoke(null, [spec, false])!)[(int)Instruction.PUSH1];
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] rawTraced = VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OnFlag, OffFlag>(spec);
        nint rawAddMod = (nint)rawTraced[(int)Instruction.ADDMOD];

        // Run until both handlers reach a verified final tier, so either entry resolves if its table is resolved again.
        static bool Resolvable(nint raw) => PrecodeStubResolver.ResolveEntry(raw) is var target && target != raw && PrecodeStubResolver.IsVerifiedFinalTier(target);
        bool SourcesVerified() => Resolvable(rawSilentPush1) && Resolvable(rawAddMod);
        Stopwatch deadline = Stopwatch.StartNew();
        do
        {
            Execute(tracer, code);
            Thread.Sleep(5);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(5) && !SourcesVerified());

        // A paused listener misses those events, so a handler left unverified is inconclusive rather than a failure.
        PrecodeStubResolverTests.AssertListenerNotStopped();
        Assume.That(SourcesVerified(), Is.True, "silent PUSH1 or traced ADDMOD did not reach a verified final tier");

        TestState.Set(new StorageCell(Recipient, UInt256.Zero), UInt256.Zero);
        Execute(tracer, code);
        AssertStorage((UInt256)0, (UInt256)2);

        // The filtered table copies its sources when it is built, so check both the sources and the copy.
        object opcodeTable = vmType.GetMethod("GetOpcodeTable", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, null)!;
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] traced = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[])opcodeTable.GetType().GetField("Traced")!.GetValue(opcodeTable)!;
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] silent = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[])opcodeTable.GetType().GetField("Silent")!.GetValue(opcodeTable)!;
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] filtered = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[])vmType.GetField("_filteredOpcodeHandlers", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((nint)traced[(int)Instruction.ADDMOD], Is.EqualTo(rawAddMod), "traced entries keep their stubs, since the tracer call dwarfs the jump");
            Assert.That((nint)silent[(int)Instruction.PUSH1], Is.EqualTo(rawSilentPush1), "filtered tables copy silent entries when built, so resolving the source would not reach them");
            Assert.That((nint)filtered[(int)Instruction.ADDMOD], Is.EqualTo(rawAddMod));
            Assert.That((nint)filtered[(int)Instruction.PUSH1], Is.EqualTo(rawSilentPush1));
        }
    }

    [Test]
    public unsafe void Filtered_tracing_reuses_its_table_while_the_mask_and_sources_are_unchanged()
    {
        byte[] code = Prepare.EvmCode.PushData(5).PushData(4).PushData(3).Op(Instruction.ADDMOD).Op(Instruction.POP).Op(Instruction.STOP).Done;
        FilteredInstructionTracer tracer = new(UInt256.One << (int)Instruction.ADDMOD);
        VirtualMachine<EthereumGasPolicy> vm = (VirtualMachine<EthereumGasPolicy>)Machine;
        FieldInfo filteredField = typeof(VirtualMachine<EthereumGasPolicy>).GetField("_filteredOpcodeHandlers", BindingFlags.NonPublic | BindingFlags.Instance)!;
        FieldInfo opcodeHandlersField = typeof(VirtualMachine<EthereumGasPolicy>).GetField("_opcodeHandlers", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Execute(tracer, code);
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] filtered = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[])filteredField.GetValue(vm)!;

        // The code never runs MULMOD, so a callable sentinel there shows whether the next run rebuilds the table.
        nint sentinel = (nint)VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OnFlag, OffFlag>(SpecProvider.GetSpec(Activation))[(int)Instruction.MULMOD];
        Assert.That((nint)filtered[(int)Instruction.MULMOD], Is.Not.EqualTo(sentinel), "masked-out MULMOD must start on its silent handler");
        filtered[(int)Instruction.MULMOD] = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>)sentinel;
        tracer.TracedOpcodes.Clear();
        Execute(tracer, code);
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] reused = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[])filteredField.GetValue(vm)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That((delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[])opcodeHandlersField.GetValue(vm)! == filtered, Is.True, "the second run must dispatch through the filtered array");
            Assert.That((nint)reused[(int)Instruction.MULMOD], Is.EqualTo(sentinel), "unchanged sources and mask must not rebuild the filtered table");
            Assert.That(tracer.TracedOpcodes, Is.EqualTo(new[] { Instruction.ADDMOD }), "the second run must dispatch through the filtered table");
        }
    }

    [Test]
    public Task Action_tracing_table_resolves_shared_handlers_without_keeping_the_listener_running() =>
        PrecodeStubResolverTests.RunInFreshProcess<PrecodeStubResolverIsolationTests>(nameof(ResolveSharedActionHandlers));

    internal unsafe void ResolveSharedActionHandlers()
    {
        PrecodeStubResolverTests.AssumeOptimizedLiveResolution();

        byte[] code = Prepare.EvmCode.PushData(1).Op(Instruction.POP).Op(Instruction.STOP).Done;
        VirtualMachine<EthereumGasPolicy> vm = (VirtualMachine<EthereumGasPolicy>)Machine;
        nint rawPush1 = (nint)VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OffFlag, OffFlag>(SpecProvider.GetSpec(Activation))[(int)Instruction.PUSH1];

        // The untraced PUSH1 handler is the one the action-tracing table shares.
        bool Push1Resolvable() => PrecodeStubResolver.ResolveEntry(rawPush1) is var target && target != rawPush1 && PrecodeStubResolver.IsVerifiedFinalTier(target);
        Stopwatch deadline = Stopwatch.StartNew();
        do
        {
            Execute(NullTxTracer.Instance, code);
            Thread.Sleep(5);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(5) && !Push1Resolvable());

        PrecodeStubResolverTests.AssertListenerNotStopped();
        Assume.That(Push1Resolvable(), Is.True, "untraced PUSH1 did not reach a verified final tier");

        Execute(new ActionOnlyTracer(), code);

        Type vmType = typeof(VirtualMachine<EthereumGasPolicy>);
        object opcodeTable = vmType.GetMethod("GetOpcodeTable", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, null)!;
        object noTrace = opcodeTable.GetType().GetField("NoTrace")!.GetValue(opcodeTable)!;
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] actions = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[])opcodeTable.GetType().GetField("Actions")!.GetValue(opcodeTable)!;
        object lifetime = typeof(PrecodeStubResolver).GetField("_lifetime", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        ConditionalWeakTable<object, Func<object, bool>> tracked =
            (ConditionalWeakTable<object, Func<object, bool>>)lifetime.GetType().GetField("_tables", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(lifetime)!;

        // Tables are tracked only below the resume cap; the action table holds a pending stub, so it would block a pause if it were tracked.
        PrecodeStubResolverTests.AssertListenerNotStopped();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)lifetime.GetType().GetProperty("CanChangeState", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(lifetime)!, Is.True, "a fresh process must stay below the resume cap and budget");
            Assert.That(PrecodeStubResolver.HasPendingStubs<EthereumGasPolicy>(actions), Is.True, "dedicated action handlers that never ran must still be stubs");
            Assert.That((nint)actions[(int)Instruction.PUSH1], Is.EqualTo(PrecodeStubResolver.ResolveEntry(rawPush1)), "entries shared with the warmed untraced table resolve");
            Assert.That(tracked.TryGetValue(noTrace, out Func<object, bool>? noTracePending) && noTracePending(actions), Is.True, "untraced tables keep the listener running while they hold a pending stub");
            Assert.That(tracked.TryGetValue(actions, out _), Is.False, "dedicated action handlers may never run, so the table must not keep the listener running");
        }
    }
}
