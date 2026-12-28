// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Logging;

namespace Nethermind.Evm;

/// <summary>
/// Resolves CoreCLR x64 and ARM64 precode stubs in EVM dispatch tables to their verified final-tier native handler
/// addresses so <c>tail. calli</c> dispatches without an extra indirect jump.
/// </summary>
/// <remarks>
/// Under Tiered Compilation + Dynamic PGO, <c>ldftn</c> permanently returns a method's stable precode stub
/// (<c>jmp qword ptr [rip + disp32]</c> on x64; <c>ldr Xt, #imm19; br Xt</c> on ARM64) paired with a data slot at
/// CoreCLR's page stride (<c>max(16 KiB, OS page size)</c>) so function-pointer identity stays invariant across tier
/// promotions. Blindly dereferencing the stub target slot before final compilation would capture the prestub or a
/// call-counting stub and stall tier promotion, so an entry is replaced only once CoreCLR's <c>MethodLoadVerbose_V2</c>
/// JIT event reports that exact target address at a final optimized tier (<c>Optimized</c> / <c>FullOpts</c> or
/// <c>OptimizedTier1</c>). NativeAOT, non-x64/ARM64 architectures, collectible load contexts, hosts that disable
/// <see cref="EventSource"/> (<c>System.Diagnostics.Tracing.EventSource.IsSupported = false</c>), and processes with
/// startup profiling enabled (<c>DOTNET_ENABLE_PROFILING</c> or <c>CORECLR_ENABLE_PROFILING</c>) skip resolution; a
/// profiler dynamically attached after startup that requests ReJIT will not redirect already-resolved table slots.
/// Instruction-traced tables, filtered ones included, are not resolved, and the stubs of action-tracing tables do not keep
/// the listener running. Within a resume cap, the process-wide EventPipe listener pauses while
/// no live tracked dispatch table holds a stub whose target is unverified, resumes when one does, and is permanently disposed once <see cref="OnTransactionPrepared"/> has observed more than the
/// configured transaction limit (across all tracing modes, including instruction-traced chains such as Taiko); see
/// <see cref="ListenerLifetime"/>. Resolution is opt-in through the
/// <c>Nethermind.Evm.ResolvePrecodeStubs</c> runtime switch, which the Runner sets, so test and benchmark processes
/// do not run the listener or perturb JIT tiering unless they enable it. Once any collectible assembly loads, or a
/// listener start throws, the listener stops for good and no further entries are resolved: handlers instantiated over
/// collectible types report under the same names as permanent ones, need no reference from that assembly to this one,
/// and their code can be freed and the addresses reused. Entries resolved before then stay valid, since a collectible
/// handler's address cannot be a permanent stub's target while that handler is alive. After a budget stop,
/// already-verified addresses remain cached for future tables. A handler that reaches its final tier while the listener
/// is not running (paused, stopped, or not yet started because only action traces ran with warmup disabled) stays on its
/// stub; unless the listener has stopped, it then keeps the listener running to the budget for as long as a live tracked
/// table holds it.
/// </remarks>
internal static unsafe class PrecodeStubResolver
{
    private const string DotNetRuntimeEventSourceName = "Microsoft-Windows-DotNETRuntime";
    private const EventKeywords JitKeyword = (EventKeywords)0x10;
    private const string MethodLoadVerboseV2EventName = "MethodLoadVerbose_V2";
    private const string RawCalliHelperNamespacePrefix = "Nethermind.Evm.VirtualMachine`1+RawCalliHelper";
    internal const string ResolutionSwitchName = "Nethermind.Evm.ResolvePrecodeStubs";

    // CoreCLR ClrEtwAll.man MethodFlags encoding:
    //   bit 3 (0x008): Jitted
    //   bits 7..9 ((flags >> 7) & 0x7): NativeCodeVersion::OptimizationTier
    //     2 = Optimized (FullOpts / Tier-0 switched to FullOpts)
    //     4 = OptimizedTier1 (Tier-1)
    private const uint MethodFlagJitted = 0x008;
    private const int OptimizationTierShift = 7;
    private const uint OptimizationTierMask = 0x7;
    private const uint OptimizationTierOptimized = 2;
    private const uint OptimizationTierOptimizedTier1 = 4;

    private const byte X64JmpIndirectOpcode = 0xFF;
    private const byte X64JmpRipRelativeModRm = 0x25;
    private const int X64JmpRipRelativeLength = 6;

    // ARM64 FixupPrecode: LDR Xt, #imm19 (0x58000000) followed by BR Xt (0xD61F0000).
    private const uint Arm64LdrLiteralOpcodeMask = 0xFF000000u;
    private const uint Arm64LdrLiteralOpcode = 0x58000000u;
    private const uint Arm64BrOpcodeMask = 0xFFFFFC1Fu;
    private const uint Arm64BrOpcode = 0xD61F0000u;
    private const uint Arm64RegisterMask = 0x1Fu;
    private const uint Arm64ZeroRegister = 31u;

    // CoreCLR 11.0 FixupPrecode uses a 16 KiB stub stride on x64 and Windows ARM64,
    // and max(16 KiB, OS page size) on Unix ARM64.
    private const int BasePrecodePageStride = 16 * 1024;

    internal const int ListenerUninitialized = 0;
    internal const int ListenerActive = 1;
    internal const int ListenerStopped = 2;
    internal const int ListenerPaused = 3;
    internal const int MaxListenerResumes = 8;
    internal const int BackpatchRetryBudget = 2;

    internal sealed class ResolvedSlot(object handlers, int version, int remainingRetries)
    {
        public readonly object Handlers = handlers;
        public readonly int Version = version;
        private int _remainingRetries = remainingRetries;

        internal static bool IsCurrent(ResolvedSlot? slot, int version) =>
            slot is not null && slot.Version == version && Volatile.Read(ref slot._remainingRetries) == 0;

        internal bool TryConsumeRetry()
        {
            while (true)
            {
                int current = Volatile.Read(ref _remainingRetries);
                if (current <= 0)
                    return false;

                if (Interlocked.CompareExchange(ref _remainingRetries, current - 1, current) == current)
                    return true;
            }
        }
    }

    // Initialized before JitMethodListener can be constructed, avoiding EventListener's base-ctor callback race.
    private static readonly ConcurrentDictionary<nint, byte> _verifiedFinalTierAddresses = new();
    private static int _verifiedVersion;
    private static bool _verificationDisabled;
    private static bool _observingAssemblyLoads;
    private static readonly ListenerLifetime _lifetime = new(StartListening, LogListenerFailure);

    internal static int ExpectedPrecodePageStride { get; } =
        OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? BasePrecodePageStride
            : Math.Max(BasePrecodePageStride, Environment.SystemPageSize);

    internal static bool IsSupported { get; } =
        AppContext.TryGetSwitch(ResolutionSwitchName, out bool resolutionEnabled) && resolutionEnabled
        && RuntimeFeature.IsDynamicCodeSupported
        && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64
        && !typeof(PrecodeStubResolver).Assembly.IsCollectible
        && (!AppContext.TryGetSwitch("System.Diagnostics.Tracing.EventSource.IsSupported", out bool isEventSourceSupported) || isEventSourceSupported)
        && !IsStartupProfilerEnabled(Environment.GetEnvironmentVariable);

    internal static int VerifiedVersion => Volatile.Read(ref _verifiedVersion);

    internal static long ObservedTransactions => _lifetime.ObservedTransactions;

    internal static bool IsListenerStopped => _lifetime.IsStopped;

    internal static void EnsureInitialized()
    {
        if (IsSupported)
            _lifetime.EnsureStarted();
    }

    /// <summary>Counts prepared transactions across all tracing modes and disposes the JIT listener past <paramref name="stopAfterTransactions"/>.</summary>
    internal static void OnTransactionPrepared(long stopAfterTransactions) => _lifetime.OnTransactionPrepared(stopAfterTransactions);

    internal static bool TryObserveTransaction(int listenerState, ref long observedTransactions, long stopAfterTransactions) =>
        listenerState is ListenerActive or ListenerPaused && Interlocked.Increment(ref observedTransactions) > stopAfterTransactions;

    // Runs under the lifetime lock, so the one-time subscription needs no further synchronization. Returns null, which
    // stops the listener for good, once verification is disabled.
    private static JitMethodListener? StartListening()
    {
        JitMethodListener? listener = null;
        try
        {
            if (!_observingAssemblyLoads)
            {
                // Subscribe before scanning so an assembly loaded between the two steps is not missed. The subscription stays
                // until verification is disabled, so a collectible assembly that loads while the listener is paused or after
                // its budget still disables resolution.
                _observingAssemblyLoads = true;
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly.IsCollectible)
                        Volatile.Write(ref _verificationDisabled, true);
                }
            }

            if (!Volatile.Read(ref _verificationDisabled))
            {
                listener = new JitMethodListener();
                listener.Enable();
                // A collectible assembly can load while the listener is being built.
                if (!Volatile.Read(ref _verificationDisabled))
                    return listener;
            }
        }
        catch (Exception startFailure)
        {
            // Assembly loads go unobserved from here, so addresses verified until now must not be used either.
            Volatile.Write(ref _verificationDisabled, true);
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
            try
            {
                listener?.Dispose();
            }
            catch (Exception disposeFailure)
            {
                // Kept together so the report still names why the start failed.
                throw new AggregateException(startFailure, disposeFailure);
            }

            throw;
        }

        AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
        try
        {
            listener?.Dispose();
        }
        catch (Exception)
        {
            // A collectible load already ended resolution, so this is not the failure that stopped it and is not reported.
            return null;
        }

        return null;
    }

    /// <summary>
    /// Runs a listener while any live tracked table still holds a stub whose target is unverified, and disposes it for
    /// good after a transaction budget.
    /// </summary>
    /// <remarks>
    /// Decisions run under one lock: an active listener pauses only when no tracked table has a pending stub, and a paused
    /// one resumes when the table being checked has one. A new tracked table is checked before and after its first scan,
    /// so concurrent scans cannot pause the listener early; tables are held weakly and drop out once collected. Scans of a
    /// table whose stubs are not tracked can pause the listener once some table has been tracked, but never resume it.
    /// Decisions run only when some table is scanned, so a stub backpatched after the last scan can keep the listener
    /// running until a later scan or the budget. A table that later shows pending stubs (such as an untraced table for a
    /// new fork) resumes the listener, at most <see cref="MaxListenerResumes"/> times; after that it no longer pauses and
    /// runs to the budget. A start or restart that throws, or whose factory returns null, stops the listener for good
    /// rather than failing the table build or scan. The first start, restart or pause that throws is reported once the stop is final.
    /// </remarks>
    internal sealed class ListenerLifetime(Func<IDisposable?> startListener, Action<Exception>? reportFailure = null)
    {
        private readonly Lock _lock = new();
        private readonly ConditionalWeakTable<object, Func<object, bool>> _tables = [];
        private bool _anyTableTracked;
        private bool _starting;
        private int _state;
        private int _resumes;
        private long _observedTransactions;
        private IDisposable? _listener;

        public bool IsActive => Volatile.Read(ref _state) == ListenerActive;

        public bool IsPaused => Volatile.Read(ref _state) == ListenerPaused;

        public bool IsStopped => Volatile.Read(ref _state) == ListenerStopped;

        public long ObservedTransactions => Volatile.Read(ref _observedTransactions);

        public void EnsureStarted()
        {
            if (Volatile.Read(ref _state) != ListenerUninitialized)
                return;

            // Serialize first-time attachment so concurrent builders wait until the listener is subscribed before JITting.
            lock (_lock)
            {
                if (Volatile.Read(ref _state) != ListenerUninitialized)
                    return;

                Start();
            }
        }

        public void OnTransactionPrepared(long stopAfterTransactions)
        {
            if (TryObserveTransaction(Volatile.Read(ref _state), ref _observedTransactions, stopAfterTransactions))
                Stop();
        }

        /// <summary>Tracks <paramref name="table"/>, then pauses or resumes the listener from the state of every live table.</summary>
        public void OnTableScanned(object table, Func<object, bool> hasPendingStubs)
        {
            if (!CanChangeState)
                return;

            lock (_lock)
            {
                if (!CanChangeState)
                    return;

                _tables.AddOrUpdate(table, hasPendingStubs);
                _anyTableTracked = true;
                int state = Volatile.Read(ref _state);
                if (state == ListenerUninitialized)
                    return;

                // While paused every other tracked table had no pending stub and nothing new was verified, so only this one can resume.
                bool pending = state == ListenerPaused ? hasPendingStubs(table) : AnyTablePending();
                if (pending && state == ListenerPaused)
                    Resume();
                else if (!pending && state == ListenerActive)
                    Release(ListenerPaused);
            }
        }

        /// <summary>Pauses an active listener once some table has been tracked and no live tracked table has a pending stub.</summary>
        public void OnUntrackedTableScanned()
        {
            if (Volatile.Read(ref _state) != ListenerActive || !CanChangeState)
                return;

            lock (_lock)
            {
                // With no table tracked yet, the first untraced table may still be building and pausing would miss its handlers.
                if (Volatile.Read(ref _state) == ListenerActive && CanChangeState && _anyTableTracked && !AnyTablePending())
                    Release(ListenerPaused);
            }
        }

        // False once stopped or past the resume cap, when no table can pause or resume the listener again; callers
        // re-check it under the lock.
        private bool CanChangeState => Volatile.Read(ref _state) switch
        {
            ListenerUninitialized or ListenerPaused => true,
            ListenerActive => _resumes < MaxListenerResumes,
            _ => false,
        };

        private bool AnyTablePending()
        {
            foreach (KeyValuePair<object, Func<object, bool>> table in _tables)
            {
                if (table.Value(table.Key))
                    return true;
            }

            return false;
        }

        private void Resume() => Start(resuming: true);

        private void Start(bool resuming = false)
        {
            // The lock is reentrant, so a table built by a callback while the factory runs must not start a second listener.
            if (_starting)
                return;

            if (resuming)
                _resumes++;

            _starting = true;
            Exception? failure = null;
            try
            {
                _listener = startListener();
            }
            catch (Exception exception)
            {
                // Resolution is an optimization; a transaction must not fail because a start did.
                failure = exception;
                _listener = null;
            }
            finally
            {
                _starting = false;
            }

            // A stop that ran while the factory did (the lock is reentrant) is final.
            if (_listener is null || Volatile.Read(ref _state) == ListenerStopped)
            {
                Release(ListenerStopped);
                if (failure is not null)
                    reportFailure?.Invoke(failure);
                return;
            }

            Volatile.Write(ref _state, ListenerActive);
            if (!CanChangeState)
                _tables.Clear();
        }

        // Disposing under the lock orders it before any restart, so a late dispose cannot reset the new session.
        private void Release(int state)
        {
            Volatile.Write(ref _state, state);
            if (state == ListenerStopped)
                _tables.Clear();

            IDisposable? listener = _listener;
            _listener = null;
            try
            {
                listener?.Dispose();
            }
            catch (Exception exception)
            {
                // As with a failed start, a transaction must not fail because the listener did; it is not restarted.
                Volatile.Write(ref _state, ListenerStopped);
                _tables.Clear();
                // A stop that was already intended loses nothing to the failure.
                if (state != ListenerStopped)
                    reportFailure?.Invoke(exception);
            }
        }

        public void Stop()
        {
            if (Volatile.Read(ref _state) == ListenerStopped)
                return;

            lock (_lock)
            {
                if (Volatile.Read(ref _state) != ListenerStopped)
                    Release(ListenerStopped);
            }
        }
    }

    // Dispatch keeps working through stubs after such a failure, so this line is an operator's only sign of it. The process
    // logger is read at failure time: a VM's own logger can be a warmup sink that drops warnings.
    private static void LogListenerFailure(Exception failure)
    {
        ILogger logger = Static.LogManager.GetClassLogger(typeof(PrecodeStubResolver));
        if (logger.IsWarn)
            logger.Warn($"The JIT event listener for EVM precode stub resolution failed and will not restart. Dispatch stays correct but is slower wherever a table entry remains on its precode stub. {failure}");
    }

    private static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        if (ObserveAssemblyLoad(args.LoadedAssembly, ref _verificationDisabled, StopListenerFromThreadPool))
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
    }

    // The loading thread can hold runtime locks that a listener start under the lifetime lock waits for. Until the stop
    // runs, the flag discards events and makes a start return null.
    private static void StopListenerFromThreadPool() => ThreadPool.UnsafeQueueUserWorkItem(static _ => _lifetime.Stop(), null);

    /// <summary>Disables verification and calls <paramref name="stopListener"/> when <paramref name="assembly"/> is collectible.</summary>
    /// <returns>Whether <paramref name="assembly"/> is collectible, so assembly loads no longer need observing.</returns>
    internal static bool ObserveAssemblyLoad(Assembly assembly, ref bool verificationDisabled, Action stopListener)
    {
        if (!assembly.IsCollectible)
            return false;

        Volatile.Write(ref verificationDisabled, true);
        stopListener();
        return true;
    }

    internal static void ResolveIfNeeded<TGasPolicy>(
        ref ResolvedSlot? slot,
        delegate*<ref EvmStack, ref TGasPolicy, ref VirtualMachine<TGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] handlers,
        bool tracksPendingStubs)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy> =>
        ResolveIfNeeded(ref slot, handlers, VerifiedVersion, static table => ResolveTable(table),
            tracksPendingStubs ? HasPendingStubs<TGasPolicy> : null, IsSupported ? _lifetime : null);

    internal static void ResolveIfNeeded(ref ResolvedSlot? slot, BasicBlockProgram program) =>
        ResolveIfNeeded(ref slot, program, VerifiedVersion, static p => ResolveProgram(p));

    internal static void ResolveIfNeeded<THandlers>(
        ref ResolvedSlot? slot,
        THandlers handlers,
        int currentVersion,
        Func<THandlers, bool> resolveTable,
        Func<object, bool>? hasPendingStubs = null,
        ListenerLifetime? lifetime = null)
        where THandlers : class
    {
        if (currentVersion == 0)
        {
            // Track a table built before any handler is verified, so the listener cannot pause while it is pending.
            if (lifetime is not null && hasPendingStubs is not null && !ReferenceEquals(Volatile.Read(ref slot)?.Handlers, handlers))
            {
                lifetime.OnTableScanned(handlers, hasPendingStubs);
                Volatile.Write(ref slot, new ResolvedSlot(handlers, 0, BackpatchRetryBudget));
            }

            return;
        }

        ResolvedSlot? resolved = Volatile.Read(ref slot);
        // Track a new table before scanning it, so the listener runs during the scan and a concurrent scan cannot pause it.
        if (lifetime is not null && hasPendingStubs is not null && !ReferenceEquals(resolved?.Handlers, handlers))
            lifetime.OnTableScanned(handlers, hasPendingStubs);

        if (resolved is not null && ReferenceEquals(resolved.Handlers, handlers) && resolved.Version == currentVersion)
        {
            // CoreCLR can emit MethodLoadVerbose_V2 before updating the precode slot; retry a bounded number of times
            // at the same version and reset the retry budget only if a backpatched target is actually written.
            if (!resolved.TryConsumeRetry())
                return;

            if (resolveTable(handlers))
                Volatile.Write(ref slot, new ResolvedSlot(handlers, currentVersion, BackpatchRetryBudget));
        }
        else
        {
            // Update slots atomically in place so cached table identity stays stable between refresh intervals.
            resolveTable(handlers);
            Volatile.Write(ref slot, new ResolvedSlot(handlers, currentVersion, BackpatchRetryBudget));
        }

        if (lifetime is not null && hasPendingStubs is not null)
            lifetime.OnTableScanned(handlers, hasPendingStubs);
        else
            lifetime?.OnUntrackedTableScanned();
    }

    private static bool ResolveProgram(BasicBlockProgram program)
    {
        if (!CanResolveHandlers()) return false;
        bool updated = false;
        foreach (ref readonly BasicBlockProgram.Entry entry in program.Entries.AsSpan(1))
        {
            // The PC or selector count following a fused handler is data, never an executable address.
            updated |= ResolveHandlers(program.Handlers.AsSpan(entry.Offset, entry.HandlerCount));
        }

        return updated;
    }

    internal static bool ResolveTable<TGasPolicy>(
        delegate*<ref EvmStack, ref TGasPolicy, ref VirtualMachine<TGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] handlers)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        if (!CanResolveHandlers()) return false;
        ref nint entries = ref Unsafe.As<byte, nint>(ref MemoryMarshal.GetArrayDataReference(handlers));
        return ResolveHandlers(MemoryMarshal.CreateSpan(ref entries, handlers.Length));
    }

    private static bool CanResolveHandlers()
    {
        // An address verified just before a collectible load was noticed may belong to collectible code.
        if (!IsSupported || Volatile.Read(ref _verificationDisabled))
            return false;

        EnsureInitialized();
        return !_verifiedFinalTierAddresses.IsEmpty;
    }

    private static bool ResolveHandlers(Span<nint> handlers)
    {
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        bool updated = false;
        foreach (ref nint slot in handlers)
        {
            nint entry = Volatile.Read(ref slot);
            nint resolved = ResolveEntry(entry, architecture, static addr => _verifiedFinalTierAddresses.ContainsKey(addr));
            if (resolved != entry)
            {
                if (Volatile.Read(ref _verificationDisabled))
                    return updated;

                Volatile.Write(ref slot, resolved);
                updated = true;
            }
        }

        return updated;
    }

    /// <summary>Whether any entry is a precode stub whose target is not yet verified, so resolving it still needs JIT events.</summary>
    internal static bool HasPendingStubs<TGasPolicy>(object table)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        delegate*<ref EvmStack, ref TGasPolicy, ref VirtualMachine<TGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] handlers =
            (delegate*<ref EvmStack, ref TGasPolicy, ref VirtualMachine<TGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[])table;
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        for (int i = 0; i < handlers.Length; i++)
        {
            if (IsPendingStub((nint)handlers[i], architecture, ExpectedPrecodePageStride, static addr => _verifiedFinalTierAddresses.ContainsKey(addr)))
                return true;
        }

        return false;
    }

    internal static bool IsPendingStub(nint entry, Architecture architecture, int expectedStride, Func<nint, bool> isVerifiedFinalTier) =>
        entry != 0 && !isVerifiedFinalTier(entry) && TryDecodePrecodeStub(entry, architecture, expectedStride, out nint target)
        && !isVerifiedFinalTier(target);

    internal static bool IsVerifiedFinalTier(nint address) =>
        address != 0 && _verifiedFinalTierAddresses.ContainsKey(address);

    internal static nint ResolveEntry(nint entry) =>
        ResolveEntry(entry, RuntimeInformation.ProcessArchitecture, static addr => _verifiedFinalTierAddresses.ContainsKey(addr));

    internal static nint ResolveEntry(nint entry, Architecture architecture, Func<nint, bool> isVerifiedFinalTier) =>
        ResolveEntry(entry, architecture, ExpectedPrecodePageStride, isVerifiedFinalTier);

    internal static nint ResolveEntry(
        nint entry,
        Architecture architecture,
        int expectedStride,
        Func<nint, bool> isVerifiedFinalTier)
    {
        if (entry == 0 || isVerifiedFinalTier(entry))
            return entry;

        return TryDecodePrecodeStub(entry, architecture, expectedStride, out nint target) && isVerifiedFinalTier(target) ? target : entry;
    }

    private static bool TryDecodePrecodeStub(nint entry, Architecture architecture, int expectedStride, out nint target)
    {
        target = 0;
        return architecture switch
        {
            Architecture.X64 => TryDecodeX64PrecodeStub(entry, expectedStride, out target),
            Architecture.Arm64 => TryDecodeArm64PrecodeStub(entry, expectedStride, out target),
            _ => false
        };
    }

    internal static bool TryDecodeX64PrecodeStub(nint stubAddress, int expectedStride, out nint targetAddress)
    {
        if (stubAddress == 0 || !IsValidPrecodePageStride(expectedStride))
        {
            targetAddress = 0;
            return false;
        }

        // Safety: stubAddress is an executable dispatch entry; once validated as `jmp qword ptr [rip + expectedStride]`,
        // slotAddress is the pointer-aligned word the CPU itself loads when executing that jump.
        byte* ptr = (byte*)stubAddress;
        if (ptr[0] != X64JmpIndirectOpcode || ptr[1] != X64JmpRipRelativeModRm)
        {
            targetAddress = 0;
            return false;
        }

        int displacement = Unsafe.ReadUnaligned<int>(ptr + 2);
        long stride = (long)X64JmpRipRelativeLength + displacement;
        if (stride != expectedStride)
        {
            targetAddress = 0;
            return false;
        }

        nint slotAddress = stubAddress + (nint)stride;
        if ((slotAddress & (nint.Size - 1)) != 0)
        {
            targetAddress = 0;
            return false;
        }

        targetAddress = Volatile.Read(ref *(nint*)slotAddress);
        return targetAddress != 0;
    }

    internal static bool TryDecodeArm64PrecodeStub(nint stubAddress, int expectedStride, out nint targetAddress)
    {
        if (stubAddress == 0 || (stubAddress & 3) != 0 || !IsValidPrecodePageStride(expectedStride))
        {
            targetAddress = 0;
            return false;
        }

        // Safety: stubAddress is a 4-byte-aligned executable entry; word 0 is validated as `ldr Xt, #expectedStride`
        // before reading word 1 (`br Xt`), and slotAddress is the pointer-aligned word word 0 loads.
        uint* words = (uint*)stubAddress;
        uint ldr = words[0];
        if ((ldr & Arm64LdrLiteralOpcodeMask) != Arm64LdrLiteralOpcode)
        {
            targetAddress = 0;
            return false;
        }

        uint rt = ldr & Arm64RegisterMask;
        if (rt == Arm64ZeroRegister)
        {
            targetAddress = 0;
            return false;
        }

        // Sign-extend 19-bit word offset in bits [23:5] and scale by 4 bytes before touching the next word.
        int byteOffset = ((int)(ldr >> 5) << 13) >> 11;
        if (byteOffset != expectedStride)
        {
            targetAddress = 0;
            return false;
        }

        uint br = words[1];
        if ((br & Arm64BrOpcodeMask) != Arm64BrOpcode || ((br >> 5) & Arm64RegisterMask) != rt)
        {
            targetAddress = 0;
            return false;
        }

        nint slotAddress = stubAddress + byteOffset;
        if ((slotAddress & (nint.Size - 1)) != 0)
        {
            targetAddress = 0;
            return false;
        }

        targetAddress = Volatile.Read(ref *(nint*)slotAddress);
        return targetAddress != 0;
    }

    internal static bool IsValidPrecodePageStride(long stride) =>
        stride is BasePrecodePageStride or (64 * 1024);

    internal static bool IsFinalOptimizedJitMethod(uint methodFlags, ulong versionId = 0)
    {
        if ((methodFlags & MethodFlagJitted) == 0)
            return false;

        uint optimizationTier = (methodFlags >> OptimizationTierShift) & OptimizationTierMask;
        // CoreCLR writes NativeCodeVersion.GetVersionId() into the ReJITID payload field:
        // original Optimized (FullOpts) bodies have versionId == 0, while ordinary OptimizedTier1
        // promotions allocate a new native version with versionId >= 1.
        return optimizationTier switch
        {
            OptimizationTierOptimized => versionId == 0,
            OptimizationTierOptimizedTier1 => true,
            _ => false
        };
    }

    internal static bool IsStartupProfilerEnabled(Func<string, string?> getEnvironmentVariable)
    {
        // Match CoreCLR CLRConfig precedence (DOTNET_ENABLE_PROFILING overrides CORECLR_ENABLE_PROFILING) and
        // conservatively treat unparseable non-empty values as enabled (CoreCLR's hex parser defaults them to 0).
        string? effective = getEnvironmentVariable("DOTNET_ENABLE_PROFILING");
        if (string.IsNullOrEmpty(effective))
            effective = getEnvironmentVariable("CORECLR_ENABLE_PROFILING");

        if (string.IsNullOrWhiteSpace(effective))
            return false;

        ReadOnlySpan<char> trimmed = effective.AsSpan().Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return !ulong.TryParse(trimmed[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong hexValue) || hexValue != 0;

        return !ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong intValue) || intValue != 0;
    }

    internal static bool ProcessMethodEvent(
        string? eventName,
        ReadOnlyCollection<string>? names,
        ReadOnlyCollection<object?>? payload,
        ConcurrentDictionary<nint, byte> verifiedAddresses,
        ref int verifiedVersion,
        bool verificationDisabled = false)
    {
        if (verificationDisabled || eventName != MethodLoadVerboseV2EventName)
            return false;

        if (payload is null || names is null || payload.Count != names.Count)
            return false;

        if (!TryGetPayloadValue(payload, names, JitMethodListener.MethodNamespaceIndex, "MethodNamespace", out object? rawNamespace)
            || rawNamespace is not string methodNamespace
            || !methodNamespace.StartsWith(RawCalliHelperNamespacePrefix, StringComparison.Ordinal))
            return false;

        if (!TryGetPayloadValue(payload, names, JitMethodListener.StartAddressIndex, "MethodStartAddress", out object? rawStartAddress)
            || !TryReadUInt64(rawStartAddress, out ulong startAddress)
            || startAddress == 0)
            return false;

        if (!TryGetPayloadValue(payload, names, JitMethodListener.MethodFlagsIndex, "MethodFlags", out object? rawFlags)
            || !TryReadUInt32(rawFlags, out uint methodFlags))
            return false;

        ulong versionId = 0;
        if (TryGetPayloadValue(payload, names, JitMethodListener.ReJitIdIndex, "ReJITID", out object? rawReJitId)
            && rawReJitId is not null)
        {
            if (!TryReadVersionId(rawReJitId, out versionId))
                return false;
        }

        if (IsFinalOptimizedJitMethod(methodFlags, versionId) && verifiedAddresses.TryAdd((nint)startAddress, 0))
        {
            Interlocked.Increment(ref verifiedVersion);
            return true;
        }

        return false;
    }

    private static bool TryGetPayloadValue(
        ReadOnlyCollection<object?> payload,
        ReadOnlyCollection<string> names,
        int expectedIndex,
        string fieldName,
        out object? value)
    {
        if (expectedIndex < names.Count && names[expectedIndex] == fieldName)
        {
            value = payload[expectedIndex];
            return true;
        }

        for (int i = 0; i < names.Count; i++)
        {
            if (names[i] == fieldName)
            {
                value = payload[i];
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool TryReadUInt64(object? raw, out ulong value)
    {
        if (raw is ulong u64)
        {
            value = u64;
            return true;
        }

        if (raw is long i64)
        {
            value = (ulong)i64;
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryReadUInt32(object? raw, out uint value)
    {
        if (raw is uint u32)
        {
            value = u32;
            return true;
        }

        if (raw is int i32)
        {
            value = (uint)i32;
            return true;
        }

        if (raw is ushort u16)
        {
            value = u16;
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryReadVersionId(object raw, out ulong value)
    {
        if (TryReadUInt64(raw, out value))
            return true;

        if (TryReadUInt32(raw, out uint u32))
        {
            value = u32;
            return true;
        }

        value = 0;
        return false;
    }

    private sealed class JitMethodListener : EventListener
    {
        internal const int StartAddressIndex = 2;
        internal const int MethodFlagsIndex = 5;
        internal const int MethodNamespaceIndex = 6;
        internal const int ReJitIdIndex = 10;

        private EventSource? _runtimeSource;
        private int _enabled;

        /// <summary>Enables JIT events after construction, so a failure leaves a listener the caller can dispose.</summary>
        public void Enable()
        {
            // Full fences on both sides, so a runtime source created concurrently is enabled by at least one of the two.
            Interlocked.Exchange(ref _enabled, 1);
            if (Volatile.Read(ref _runtimeSource) is { } source)
                EnableJitEvents(source);
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name != DotNetRuntimeEventSourceName)
                return;

            Interlocked.Exchange(ref _runtimeSource, eventSource);
            if (Volatile.Read(ref _enabled) != 0)
                EnableJitEvents(eventSource);
        }

        // MethodLoadVerbose_V2 (which carries MethodNamespace) requires EventLevel.Verbose.
        private void EnableJitEvents(EventSource source) => EnableEvents(source, EventLevel.Verbose, JitKeyword);

        protected override void OnEventWritten(EventWrittenEventArgs eventData) =>
            ProcessMethodEvent(
                eventData.EventName,
                eventData.PayloadNames,
                eventData.Payload,
                _verifiedFinalTierAddresses,
                ref _verifiedVersion,
                Volatile.Read(ref _verificationDisabled));
    }
}
