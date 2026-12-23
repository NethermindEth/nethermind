// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nethermind.Evm;

/// <summary>
/// Per-thread lazily committed virtual memory slab backing EVM operand stacks across nested call frames.
/// </summary>
/// <remarks>
/// Reserves enough contiguous virtual address space for the worst-case call depth
/// (<see cref="VirtualMachineStatics.MaxCallDepth"/> + 1 frames of <see cref="StackPool.StackLength"/> bytes each)
/// with no initial commit charge or physical pages. Pages are committed on demand in
/// <see cref="DefaultCommitGranularity"/> increments as call depth and live parent stack height grow, and excess
/// committed pages above <see cref="DefaultRetainCommittedBytes"/> are decommitted (or retired via unmap on Linux)
/// once <see cref="DefaultTrimHysteresis"/> consecutive shallow transactions finish.
/// <para>
/// Each executing thread owns at most one slab via <see cref="ThreadStaticAttribute"/>; re-entrant transactions on
/// the same thread, traced transactions, or environments where virtual reservation fails fall back to
/// <see cref="StackPool"/>. When the owning thread exits, the nested <see cref="SafeHandle"/> releases the virtual
/// mapping and remaining GC memory pressure.
/// </para>
/// </remarks>
internal sealed unsafe partial class StackSlab : IDisposable
{
    private const uint WindowsMemCommit = 0x00001000u;
    private const uint WindowsMemReserve = 0x00002000u;
    private const uint WindowsMemDecommit = 0x00004000u;
    private const uint WindowsMemRelease = 0x00008000u;
    private const uint WindowsPageNoAccess = 0x01u;
    private const uint WindowsPageReadWrite = 0x04u;

    private const int UnixProtNone = 0x0;
    private const int UnixProtReadWrite = 0x1 | 0x2;
    private const int UnixMapPrivate = 0x02;
    private const int LinuxMapAnonymous = 0x20;
    private const int MacOsMapAnonymous = 0x1000;
    private const int LinuxMadvDontNeed = 4;
    private const int MacOsMadvFree = 5;

    private const int BaseCommitGranularity = 64 * 1024;
    private const int BaseRetainCommittedBytes = 256 * 1024;
    internal const int DefaultTrimHysteresis = 16;
    private const int MaxCallFrames = VirtualMachineStatics.MaxCallDepth + 1;

    internal static readonly int DefaultCommitGranularity = Math.Max(BaseCommitGranularity, Environment.SystemPageSize);
    internal static readonly int DefaultRetainCommittedBytes = Math.Max(BaseRetainCommittedBytes, DefaultCommitGranularity * 2);
    internal static readonly int DefaultReservedBytes = AlignUp(MaxCallFrames * StackPool.StackLength, DefaultCommitGranularity);

    internal static bool IsSupported { get; } =
        Environment.Is64BitProcess
        && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64
        && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS());

    [ThreadStatic]
    private static StackSlab? _threadSlab;

    [ThreadStatic]
    private static bool _threadReservationFailed;

    private sealed class SlabHandle : SafeHandle
    {
        private readonly int _reservedBytes;
        private long _reportedPressure;

        private SlabHandle(int reservedBytes)
            : base(invalidHandleValue: 0, ownsHandle: true) =>
            _reservedBytes = reservedBytes;

        internal static SlabHandle? TryCreate(int reservedBytes)
        {
            SlabHandle handle = new(reservedBytes);
            nint baseAddress = TryReserve(reservedBytes);
            if (baseAddress == 0)
            {
                handle.SetHandleAsInvalid();
                handle.Dispose();
                return null;
            }

            handle.SetHandle(baseAddress);
            return handle;
        }

        internal int ReservedBytes => _reservedBytes;
        internal long ReportedPressure => Volatile.Read(ref _reportedPressure);
        private Action<nint>? _onReleased;

        internal void SetOnReleased(Action<nint>? onReleased) => Volatile.Write(ref _onReleased, onReleased);

        internal void AddCommittedPressure(int delta)
        {
            Debug.Assert(delta > 0);
            Interlocked.Add(ref _reportedPressure, delta);
            GC.AddMemoryPressure(delta);
        }

        internal void RemoveCommittedPressure(int delta)
        {
            Debug.Assert(delta > 0);
            Interlocked.Add(ref _reportedPressure, -delta);
            GC.RemoveMemoryPressure(delta);
        }

        internal bool TryReleaseExplicit(Func<nint, int, bool>? releaseOverride = null)
        {
            if (IsInvalid || IsClosed)
            {
                return true;
            }

            nint releasedHandle = handle;
            bool released = releaseOverride is not null
                ? releaseOverride(releasedHandle, _reservedBytes)
                : TryReleaseReservationNative(releasedHandle, _reservedBytes);
            if (!released)
            {
                return false;
            }

            SetHandleAsInvalid();
            long remaining = Interlocked.Exchange(ref _reportedPressure, 0);
            if (remaining > 0)
            {
                GC.RemoveMemoryPressure(remaining);
            }

            Interlocked.Exchange(ref _onReleased, null)?.Invoke(releasedHandle);
            Dispose();
            return true;
        }

        public override bool IsInvalid => handle == 0;

        protected override bool ReleaseHandle()
        {
            nint releasedHandle = handle;
            bool released = TryReleaseReservationNative(releasedHandle, _reservedBytes);
            if (released)
            {
                long remaining = Interlocked.Exchange(ref _reportedPressure, 0);
                if (remaining > 0)
                {
                    GC.RemoveMemoryPressure(remaining);
                }

                Interlocked.Exchange(ref _onReleased, null)?.Invoke(releasedHandle);
            }
            else
            {
                Debug.Fail($"Failed to release StackSlab virtual reservation ({_reservedBytes} bytes).");
            }

            return released;
        }
    }

    internal void SetOnReleasedForTest(Action<nint>? onReleased) => _handle.SetOnReleased(onReleased);

    private readonly SlabHandle _handle;
    private readonly Lock _syncLock = new();
    private readonly int _ownerThreadId;
    private nint _baseAddress;
    private readonly int _reservedBytes;
    private readonly int _commitGranularity;
    private readonly int _retainCommittedBytes;
    private readonly int _trimHysteresis;
    private int _committedBytes;
    private int _txPeakBytes;
    private int _consecutiveShallowReleases;
    private bool _inUse;
    private bool _retireOnIdle;
    private bool _hasUnreclaimedTail;

    private StackSlab(
        SlabHandle handle,
        int leadingGuardBytes,
        int reservedBytes,
        int commitGranularity,
        int retainCommittedBytes,
        int trimHysteresis)
    {
        _handle = handle;
        _ownerThreadId = Environment.CurrentManagedThreadId;
        _baseAddress = handle.DangerousGetHandle() + leadingGuardBytes;
        _reservedBytes = reservedBytes;
        _commitGranularity = commitGranularity;
        _retainCommittedBytes = retainCommittedBytes;
        _trimHysteresis = trimHysteresis;
    }

    internal int ReservedBytes => _reservedBytes;
    internal int TotalReservedBytes => _handle.ReservedBytes;
    internal int CommittedBytes => Volatile.Read(ref _committedBytes);
    internal long ReportedMemoryPressure => _handle.ReportedPressure;
    internal nint BaseAddress => Volatile.Read(ref _baseAddress);
    internal nint ReservationBaseAddress => _handle.DangerousGetHandle();
    internal bool IsInUse => Volatile.Read(ref _inUse);
    internal bool IsOwnedByCurrentThread => _ownerThreadId == Environment.CurrentManagedThreadId;
    internal bool NeedsRetirement => Volatile.Read(ref _retireOnIdle);

    internal static StackSlab? CurrentThreadSlab => _threadSlab;

    /// <summary>Installs <paramref name="slab"/> as the calling thread's slab and returns the slab it replaces.</summary>
    internal static StackSlab? ExchangeThreadSlabForTest(StackSlab? slab)
    {
        StackSlab? prior = _threadSlab;
        _threadSlab = slab;
        return prior;
    }

    /// <summary>
    /// Acquires the calling thread's stack slab for a transaction, or returns <see langword="null"/> when
    /// unsupported, already claimed by an enclosing transaction on this thread, or virtual reservation fails.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static StackSlab? TryAcquire()
    {
        StackSlab? slab = _threadSlab;
        if (slab is not null)
        {
            if (slab._inUse)
            {
                return null;
            }

            if (slab._retireOnIdle || slab._baseAddress == 0)
            {
                return TryAcquireRetired(slab);
            }

            slab._inUse = true;
            return slab;
        }

        return TryAcquireSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StackSlab? TryAcquireRetired(StackSlab slab)
    {
        lock (slab._syncLock)
        {
            if (slab._baseAddress == 0 || (slab._retireOnIdle && slab.TryCompletePendingRetirementLocked()))
            {
                if (ReferenceEquals(_threadSlab, slab))
                {
                    _threadSlab = null;
                }

                return TryAcquireSlow();
            }

            slab._inUse = true;
            return slab;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StackSlab? TryAcquireSlow()
    {
        if (!IsSupported || _threadReservationFailed)
        {
            return null;
        }

        StackSlab? slab = TryCreate(
            DefaultReservedBytes,
            DefaultCommitGranularity,
            DefaultRetainCommittedBytes,
            DefaultTrimHysteresis);
        if (slab is null)
        {
            _threadReservationFailed = true;
            return null;
        }

        _threadSlab = slab;
        slab._inUse = true;
        return slab;
    }

    internal static StackSlab? TryCreate(
        int reservedBytes,
        int commitGranularity,
        int retainCommittedBytes,
        int trimHysteresis = 0)
    {
        if (!IsSupported)
        {
            return null;
        }

        int pageSize = Environment.SystemPageSize;
        int granularity = AlignUp(Math.Max(commitGranularity, pageSize), pageSize);
        int reserved = AlignUp(Math.Max(reservedBytes, granularity), granularity);
        int retain = Math.Min(AlignUp(Math.Max(retainCommittedBytes, granularity), granularity), reserved);
        // Reserve one leading uncommitted guard chunk (PAGE_NOACCESS / PROT_NONE) immediately below slot 0 so
        // any depth-0 stack underflow access deterministically faults instead of touching adjacent mappings.
        int totalReserved = checked(reserved + granularity);

        SlabHandle? handle = SlabHandle.TryCreate(totalReserved);
        if (handle is null)
        {
            return null;
        }

        // VirtualAlloc (64 KiB aligned) and mmap (OS page aligned) both guarantee >= 32-byte alignment for SIMD.
        Debug.Assert(((handle.DangerousGetHandle() + granularity) & (EvmStack.WordSize - 1)) == 0, "Reserved virtual memory must be 32-byte aligned.");
        return new StackSlab(handle, granularity, reserved, granularity, retain, Math.Max(trimHysteresis, 0));
    }

    /// <summary>Releases this slab at the end of a transaction, trimming or retiring oversized slabs after hysteresis.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ReleaseTransaction()
    {
        if (_committedBytes > _retainCommittedBytes || _hasUnreclaimedTail || _retireOnIdle)
        {
            ReleaseTransactionSlow();
            return;
        }

        _txPeakBytes = 0;
        _inUse = false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReleaseTransactionSlow()
    {
        int txPeak = _txPeakBytes;
        _txPeakBytes = 0;

        bool needsTrim = _hasUnreclaimedTail || _retireOnIdle;
        if (!needsTrim && _committedBytes > _retainCommittedBytes)
        {
            if (_trimHysteresis <= 0)
            {
                _consecutiveShallowReleases = 0;
                needsTrim = true;
            }
            else if (txPeak > _retainCommittedBytes)
            {
                // Keep oversized slabs warm while consecutive transactions continue using above-retain depth.
                _consecutiveShallowReleases = 0;
            }
            else if (++_consecutiveShallowReleases >= _trimHysteresis)
            {
                _consecutiveShallowReleases = 0;
                needsTrim = true;
            }
        }

        if (needsTrim)
        {
            ReleaseTransactionOversized(forceRetireOnIdle: false);
            return;
        }

        _inUse = false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void ReleaseTransactionOversized(bool forceRetireOnIdle = false)
    {
        _txPeakBytes = 0;
        _consecutiveShallowReleases = 0;

        bool shouldRetire = forceRetireOnIdle
            || _retireOnIdle
            || (OperatingSystem.IsLinux() && ReferenceEquals(_threadSlab, this));
        if (shouldRetire)
        {
            // On Linux, mprotect(PROT_NONE) does not clear VM_ACCOUNT on a previously written private mapping,
            // so retiring an oversized thread slab via munmap releases kernel commit accounting cleanly.
            if (TryRetireThreadSlab())
            {
                return;
            }

            lock (_syncLock)
            {
                TrimCommittedLocked();
                _retireOnIdle = true;
                _inUse = false;
                TryCompletePendingRetirementLocked();
            }

            return;
        }

        lock (_syncLock)
        {
            TrimCommittedLocked();
            _inUse = false;
        }
    }

    /// <summary>Retires this thread-owned slab by unmapping its virtual reservation and detaching <see cref="_threadSlab"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TryRetireThreadSlab(Func<nint, int, bool>? releaseOverride = null)
    {
        lock (_syncLock)
        {
            bool wasInUse = _inUse;
            _retireOnIdle = true;
            _inUse = false;
            if (TryCompletePendingRetirementLocked(releaseOverride))
            {
                return true;
            }

            // Failed native unmap: keep ownership and active lease state intact so a later retry can release it.
            _inUse = wasInUse;
            return false;
        }
    }

    private bool TryCompletePendingRetirementLocked(Func<nint, int, bool>? releaseOverride = null)
    {
        if (!_retireOnIdle || _inUse)
        {
            return false;
        }

        if (!_handle.TryReleaseExplicit(releaseOverride))
        {
            // Native unmap failed: keep ownership and GC memory pressure intact so a retry can release it.
            return false;
        }

        Volatile.Write(ref _baseAddress, 0);
        Volatile.Write(ref _committedBytes, 0);
        _hasUnreclaimedTail = false;
        _retireOnIdle = false;
        if (ReferenceEquals(_threadSlab, this))
        {
            _threadSlab = null;
        }

        return true;
    }

    /// <summary>Ensures at least <paramref name="requiredBytes"/> from the start of the slab are committed RW.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryEnsureCommitted(int requiredBytes)
    {
        if (requiredBytes > _txPeakBytes)
        {
            _txPeakBytes = requiredBytes;
        }

        return (uint)requiredBytes <= (uint)_committedBytes || TryCommitUpTo(requiredBytes);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryCommitUpTo(int requiredBytes)
    {
        lock (_syncLock)
        {
            nint baseAddress = Volatile.Read(ref _baseAddress);
            if (baseAddress == 0 || (uint)requiredBytes > (uint)_reservedBytes)
            {
                return false;
            }

            int target = Math.Min(AlignUp(requiredBytes, _commitGranularity), _reservedBytes);
            int current = Volatile.Read(ref _committedBytes);
            if (target <= current)
            {
                return true;
            }

            int delta = target - current;
            if (!TryCommitRange(baseAddress + current, delta))
            {
                return false;
            }

            Volatile.Write(ref _committedBytes, target);
            long pressureDelta = target - _handle.ReportedPressure;
            if (pressureDelta > 0)
            {
                _handle.AddCommittedPressure((int)pressureDelta);
            }

            return true;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void TrimCommitted(
        Func<nint, int, bool>? decommitOverride = null,
        Func<nint, int, bool>? recommitOverride = null)
    {
        lock (_syncLock)
        {
            TrimCommittedLocked(decommitOverride, recommitOverride);
        }
    }

    private void TrimCommittedLocked(
        Func<nint, int, bool>? decommitOverride = null,
        Func<nint, int, bool>? recommitOverride = null)
    {
        nint baseAddress = Volatile.Read(ref _baseAddress);
        int current = Volatile.Read(ref _committedBytes);
        int highWater = (int)Math.Max(current, _handle.ReportedPressure);
        int retain = _retainCommittedBytes;
        if (baseAddress == 0 || highWater <= retain)
        {
            _hasUnreclaimedTail = false;
            return;
        }

        // Decommit through the full reported high-water mark so any previously unrecovered tail chunks are
        // actually decommitted before pressure is reduced back to retain.
        int delta = highWater - retain;
        Volatile.Write(ref _committedBytes, retain);

        bool decommitted = decommitOverride is not null
            ? decommitOverride(baseAddress + retain, delta)
            : TryDecommitRange(baseAddress + retain, delta);
        if (!decommitted)
        {
            // Restore _committedBytes only after confirming the tail is writable; otherwise keep _committedBytes
            // at retain and leave reported pressure at highWater until a later trim or release succeeds.
            bool tailStillWritable = recommitOverride is not null
                ? recommitOverride(baseAddress + retain, delta)
                : (OperatingSystem.IsWindows() || TryCommitRange(baseAddress + retain, delta));
            if (tailStillWritable)
            {
                Volatile.Write(ref _committedBytes, highWater);
                _hasUnreclaimedTail = false;
            }
            else
            {
                _hasUnreclaimedTail = true;
            }

            return;
        }

        _hasUnreclaimedTail = false;
        long pressureDelta = _handle.ReportedPressure - retain;
        if (pressureDelta > 0)
        {
            _handle.RemoveCommittedPressure((int)pressureDelta);
        }
    }

    /// <summary>Returns a 32-byte-aligned reference to the slot at <paramref name="byteOffset"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref byte GetSlotRef(int byteOffset)
    {
        Debug.Assert(_baseAddress != 0, "Slab has been released.");
        Debug.Assert((uint)byteOffset < (uint)_committedBytes, "Requested slot offset exceeds committed slab range.");
        Debug.Assert((byteOffset & (EvmStack.WordSize - 1)) == 0, "Stack frame offsets must stay 32-byte aligned.");

        // Safety: caller validated TryEnsureCommitted(byteOffset + StackPool.StackLength), so [byteOffset, byteOffset + StackLength)
        // is committed RW memory owned by this slab, which remains rooted on the executing thread for the frame's lifetime.
        return ref Unsafe.AsRef<byte>((byte*)_baseAddress + byteOffset);
    }

    /// <summary>Returns a read-only span over the committed slice starting at <paramref name="byteOffset"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> GetSlotSpan(int byteOffset, int byteLength)
    {
        Debug.Assert(_baseAddress != 0, "Slab has been released.");
        Debug.Assert(byteOffset >= 0 && byteLength >= 0 && (uint)(byteOffset + byteLength) <= (uint)_committedBytes,
            "Requested slot span exceeds committed slab range.");
        return new ReadOnlySpan<byte>((byte*)_baseAddress + byteOffset, byteLength);
    }

    /// <summary>Returns a writable span over the committed slice starting at <paramref name="byteOffset"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<byte> GetWritableSlotSpan(int byteOffset, int byteLength)
    {
        Debug.Assert(_baseAddress != 0, "Slab has been released.");
        Debug.Assert(byteOffset >= 0 && byteLength >= 0 && (uint)(byteOffset + byteLength) <= (uint)_committedBytes,
            "Requested writable slot span exceeds committed slab range.");
        return new Span<byte>((byte*)_baseAddress + byteOffset, byteLength);
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (Volatile.Read(ref _baseAddress) == 0)
            {
                return;
            }

            if (_inUse)
            {
                throw new InvalidOperationException("Cannot dispose a StackSlab while a transaction holds its lease.");
            }

            Volatile.Write(ref _baseAddress, 0);
            Volatile.Write(ref _committedBytes, 0);
            _hasUnreclaimedTail = false;
            _txPeakBytes = 0;
            _consecutiveShallowReleases = 0;
            _retireOnIdle = false;
            if (ReferenceEquals(_threadSlab, this))
            {
                _threadSlab = null;
            }

            _handle.Dispose();
        }
    }

    private static int AlignUp(int value, int alignment)
    {
        Debug.Assert(alignment > 0 && value >= 0);
        int remainder = value % alignment;
        return remainder == 0 ? value : checked(value + (alignment - remainder));
    }

    private static nint TryReserve(int reservedBytes)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return VirtualAlloc(0, (nuint)reservedBytes, WindowsMemReserve, WindowsPageNoAccess);
            }

            int mapFlags = UnixMapPrivate | (OperatingSystem.IsMacOS() ? MacOsMapAnonymous : LinuxMapAnonymous);
            nint ptr = Mmap(0, (nuint)reservedBytes, UnixProtNone, mapFlags, -1, 0);
            return ptr == -1 ? 0 : ptr;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return 0;
        }
    }

    private static bool TryCommitRange(nint address, int byteLength)
    {
        if (OperatingSystem.IsWindows())
        {
            return VirtualAlloc(address, (nuint)byteLength, WindowsMemCommit, WindowsPageReadWrite) != 0;
        }

        return Mprotect(address, (nuint)byteLength, UnixProtReadWrite) == 0;
    }

    private static readonly Func<nint, nuint, int, int> _unixMadvise = Madvise;
    private static readonly Func<nint, nuint, int, int> _unixMprotect = Mprotect;

    private static bool TryDecommitRange(nint address, int byteLength)
    {
        if (OperatingSystem.IsWindows())
        {
            return VirtualFree(address, (nuint)byteLength, WindowsMemDecommit) != 0;
        }

        return TryDecommitUnixRange(address, (nuint)byteLength, _unixMadvise, _unixMprotect);
    }

    internal static bool TryDecommitUnixRange(
        nint address,
        nuint byteLength,
        Func<nint, nuint, int, int> madvise,
        Func<nint, nuint, int, int> mprotect)
    {
        // Drop physical pages before PROT_NONE without unmapping the VMA, and bail if madvise fails so GC
        // pressure is not reduced while pages may remain resident.
        int advice = OperatingSystem.IsMacOS() ? MacOsMadvFree : LinuxMadvDontNeed;
        if (madvise(address, byteLength, advice) != 0)
        {
            return false;
        }

        return mprotect(address, byteLength, UnixProtNone) == 0;
    }

    internal static bool TryReleaseReservationNative(nint baseAddress, int reservedBytes)
    {
        if (OperatingSystem.IsWindows())
        {
            return VirtualFree(baseAddress, 0, WindowsMemRelease) != 0;
        }

        return Munmap(baseAddress, (nuint)reservedBytes) == 0;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint VirtualAlloc(nint lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [LibraryImport("kernel32.dll")]
    private static partial int VirtualFree(nint lpAddress, nuint dwSize, uint dwFreeType);

    [LibraryImport("libc", EntryPoint = "mmap")]
    private static partial nint Mmap(nint addr, nuint length, int prot, int flags, int fd, long offset);

    [LibraryImport("libc", EntryPoint = "mprotect")]
    private static partial int Mprotect(nint addr, nuint len, int prot);

    [LibraryImport("libc", EntryPoint = "madvise")]
    private static partial int Madvise(nint addr, nuint length, int advice);

    [LibraryImport("libc", EntryPoint = "munmap")]
    private static partial int Munmap(nint addr, nuint length);
}
