// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Nethermind.Core;
using Nethermind.Logging.NLog;

namespace Nethermind.Runner;

/// <summary>Reports an unhandled exception before the runtime aborts the process.</summary>
/// <remarks>
/// The report runs on its own thread, and the crashing thread waits for it for a bounded time. Logging takes locks that may
/// never be released: the console's is held for as long as whatever reads the standard output has stopped reading.
/// The crashing thread keeps its own locks meanwhile, so a crash inside a lock that logging needs may miss the log.
/// Create it at the start of the process, as a thread cannot be started once no file descriptor is left.
/// <para>
/// The report of a crash for want of descriptors is often lost. The runtime prepares each method that is called for the first
/// time for recompilation, on a thread that it ends when idle. If it cannot start the thread again, the call throws an
/// <see cref="OutOfMemoryException"/>, which the runtime ignores in the handler of an unhandled exception. So another thread
/// also warns while the process still runs. It has its own thread because its write can block forever, and it never ends
/// the process: a failed check or write is retried, and the first failed check is reported.
/// </para>
/// </remarks>
internal sealed class CrashReporter
{
    private const int StandardError = 2;

    // Errno values, the same on Linux and macOS
    private const int TooManyOpenFilesInSystem = 23;
    private const int TooManyOpenFiles = 24;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _checkInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _warningInterval = TimeSpan.FromMinutes(5);

    private readonly ManualResetEventSlim _crashed = new();
    private readonly ManualResetEventSlim _reported = new();
    private Action<string?>? _log;

    public CrashReporter()
    {
        // Loads the native library, which takes a file descriptor
        if (!OperatingSystem.IsWindows()) Write(StandardError, [], 0);

        new Thread(ReportCrash) { IsBackground = true, Name = "Crash reporter" }.Start();
        if (!OperatingSystem.IsWindows()) new Thread(WarnOfDescriptorExhaustion) { IsBackground = true, Name = "Descriptors" }.Start();
    }

    /// <summary>Logs the first unhandled exception and waits, for a bounded time, until the log is written.</summary>
    /// <param name="log">Logs the exception, with the reason passed to it if the process has run out of file descriptors.</param>
    public void Report(Action<string?> log)
    {
        if (Interlocked.CompareExchange(ref _log, log, null) is null) _crashed.Set();

        // Returning lets the runtime abort the process, so a later crash waits for the first report too
        _reported.Wait(_timeout);
    }

    private void ReportCrash()
    {
        _crashed.Wait();

        try
        {
            string? reason = FindDescriptorExhaustion();
            // Written directly, as the log can need a new thread or file, which takes file descriptors
            if (reason is not null) WriteLine(reason);

            _log?.Invoke(reason);
            NLogManager.Flush(_timeout);
        }
        catch (Exception e)
        {
            // The runtime still prints the original exception
            WriteLine($"Failed to log the unhandled exception: {e.GetType().Name}");
        }

        _reported.Set();
    }

    /// <summary>Warns while no descriptor is left, at most once per <see cref="_warningInterval"/>.</summary>
    private static void WarnOfDescriptorExhaustion()
    {
        TimeSpan pause = _checkInterval;
        bool failureReported = false;

        while (true)
        {
            try
            {
                Thread.Sleep(pause);
                pause = _checkInterval;

                if (FindDescriptorExhaustion() is not { } reason) continue;

                // A full non-blocking standard error takes nothing, so only a written warning starts the long pause
                if (WriteLine($"The process can crash at any time. {reason}")) pause = _warningInterval;
            }
            catch (Exception e)
            {
                // Without descriptors, loading or preparing code can fail, for example with an OutOfMemoryException when the
                // runtime cannot start a thread. Such failures are retried at the next check, which gets further
                try
                {
                    failureReported = failureReported || WriteLine($"Failed to check the file descriptors: {e.GetType().Name}");
                }
                catch (Exception)
                {
                    failureReported = false; // Reporting fails the same way, so the next failed check tries again
                }
            }
        }
    }

    /// <remarks>
    /// Except on Windows, avoids the console stream: it takes the lock that a stalled standard output holds.
    /// </remarks>
    /// <returns>Whether the whole line was written.</returns>
    private static bool WriteLine(string text)
    {
        byte[] line = Encoding.UTF8.GetBytes(text + Environment.NewLine);

        if (!OperatingSystem.IsWindows()) return Write(StandardError, line, line.Length) == line.Length;

        using Stream standardError = Console.OpenStandardError();
        standardError.Write(line);
        return true;
    }

    /// <summary>Checks whether the process can still open the two file descriptors that starting a thread takes.</summary>
    /// <returns>The reason if it has run out of them; otherwise, <see langword="null"/>.</returns>
    private static string? FindDescriptorExhaustion()
    {
        if (OperatingSystem.IsWindows()) return null;

        try
        {
            using SafeFileHandle first = OpenNullDevice();
            using SafeFileHandle second = OpenNullDevice();
            return null;
        }
        catch (Exception e)
        {
            // Any other error says nothing about the crash. The limit is read again, as it can change while the process runs
            return e.HResult switch
            {
                TooManyOpenFiles => $"Too many open files: the process could not open two file descriptors under its {DescribeLimit()}. Starting a thread can fail. Raise the limit (nofile).",
                TooManyOpenFilesInSystem => "Too many open files in system: the system limit prevented opening two file descriptors. Starting a thread can fail.",
                _ => null
            };
        }

        static SafeFileHandle OpenNullDevice() => File.OpenHandle("/dev/null", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        static string DescribeLimit() =>
            OperatingSystem.IsLinux() && new HardwareInfo().MaxOpenFilesLimit is { } limit ? $"limit of {limit} open files" : "open files limit";
    }

    [DllImport("libc", EntryPoint = "write")]
    private static extern nint Write(int fileDescriptor, byte[] buffer, nint count);
}
