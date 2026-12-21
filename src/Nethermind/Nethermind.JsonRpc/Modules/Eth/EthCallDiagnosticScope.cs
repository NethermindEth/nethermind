// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nethermind.JsonRpc.Modules.Eth;

/// <summary>Captures per-call diagnostics for the synchronous <c>eth_call</c> path on Linux x64.</summary>
internal readonly partial struct EthCallDiagnosticScope : IDisposable
{
    private const int ClockThreadCpuTime = 3;
    private const int SysGetTidX64 = 186;
    private const string MarkerPrefix = "NM_CALL_V1";

    private readonly long _tid;
    private readonly long _startMonotonicNanoseconds;
    private readonly long _startThreadCpuNanoseconds;
    private readonly long _startAllocatedBytes;
    private readonly bool _enabled;

    private EthCallDiagnosticScope(long tid, long startMonotonicNanoseconds, long startThreadCpuNanoseconds, long startAllocatedBytes)
    {
        _tid = tid;
        _startMonotonicNanoseconds = startMonotonicNanoseconds;
        _startThreadCpuNanoseconds = startThreadCpuNanoseconds;
        _startAllocatedBytes = startAllocatedBytes;
        _enabled = true;
    }

    internal static EthCallDiagnosticScope Start()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return default;

        try
        {
            long tid = NativeMethods.GetTid();
            if (tid <= 0 || !TryReadThreadCpuNanoseconds(out long threadCpuNanoseconds))
                return default;

            return new EthCallDiagnosticScope(tid, ToNanoseconds(Stopwatch.GetTimestamp()), threadCpuNanoseconds,
                GC.GetAllocatedBytesForCurrentThread());
        }
        catch (Exception)
        {
            return default;
        }
    }

    public void Dispose()
    {
        if (!_enabled)
            return;

        try
        {
            long endMonotonicNanoseconds = ToNanoseconds(Stopwatch.GetTimestamp());
            if (!TryReadThreadCpuNanoseconds(out long endThreadCpuNanoseconds))
                return;

            long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - _startAllocatedBytes;
            long threadCpuElapsedNanoseconds = endThreadCpuNanoseconds - _startThreadCpuNanoseconds;
            if (endMonotonicNanoseconds <= _startMonotonicNanoseconds || threadCpuElapsedNanoseconds < 0 || allocatedBytes < 0)
                return;

            Console.Out.WriteLine(FormatMarker(_tid, _startMonotonicNanoseconds, endMonotonicNanoseconds,
                threadCpuElapsedNanoseconds, allocatedBytes));
        }
        catch (Exception exception)
        {
            _ = exception;
        }
    }

    internal static string FormatMarker(long tid, long startMonotonicNanoseconds, long endMonotonicNanoseconds,
        long threadCpuElapsedNanoseconds, long allocatedBytes) =>
        FormattableString.Invariant($"{MarkerPrefix} {tid} {startMonotonicNanoseconds} {endMonotonicNanoseconds} {threadCpuElapsedNanoseconds} {allocatedBytes}");

    private static bool TryReadThreadCpuNanoseconds(out long nanoseconds)
    {
        nanoseconds = 0;
        if (NativeMethods.ClockGetTime(ClockThreadCpuTime, out Timespec timespec) != 0 || timespec.Seconds < 0 || timespec.Nanoseconds < 0 || timespec.Nanoseconds >= 1_000_000_000)
            return false;

        nanoseconds = checked(timespec.Seconds * 1_000_000_000L + timespec.Nanoseconds);
        return true;
    }

    private static long ToNanoseconds(long timestamp)
    {
        long seconds = Math.DivRem(timestamp, Stopwatch.Frequency, out long remainder);
        return checked(seconds * 1_000_000_000L + remainder * 1_000_000_000L / Stopwatch.Frequency);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Timespec
    {
        public readonly long Seconds;
        public readonly long Nanoseconds;
    }

    private static partial class NativeMethods
    {
        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern long Syscall(long number);

        [DllImport("libc", EntryPoint = "clock_gettime", SetLastError = true)]
        internal static extern int ClockGetTime(int clockId, out Timespec timespec);

        internal static long GetTid() => Syscall(SysGetTidX64);
    }
}
