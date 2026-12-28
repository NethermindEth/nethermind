// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

internal static partial class JavaScriptTracerWorkerLimit
{
    internal const int MemoryBytes = 384 * 1024 * 1024;
    internal const string CgroupEnvironmentVariable = "NETHERMIND_JAVASCRIPT_TRACER_CGROUP";

    internal static void WatchLinuxParent(int parentProcessId)
    {
        if (GetParentProcessId() != parentProcessId)
            throw new InvalidOperationException("The JavaScript tracer worker lost its parent.");

        Thread watcher = new(static state =>
        {
            int parent = (int)state!;
            while (GetParentProcessId() == parent) Thread.Sleep(100);
            Environment.Exit(1);
        })
        { IsBackground = true };
        watcher.Start(parentProcessId);
    }

    [LibraryImport("libc", EntryPoint = "getppid")]
    private static partial int GetParentProcessId();

    internal static LinuxCgroup? PrepareLinuxCgroup()
    {
        if (!OperatingSystem.IsLinux()) return null;
        string? directory = Environment.GetEnvironmentVariable(CgroupEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(directory))
            throw new NotSupportedException($"JavaScript tracing on Linux requires a delegated cgroup v2 directory in {CgroupEnvironmentVariable}.");
        return LinuxCgroup.Create(directory);
    }

    internal sealed class LinuxCgroup(string directory) : IDisposable
    {
        internal static LinuxCgroup Create(string delegatedGroup)
        {
            if (!Path.IsPathFullyQualified(delegatedGroup))
                throw new InvalidOperationException("The JavaScript tracer cgroup v2 directory must be an absolute path.");
            string name = $"nethermind-js-{Guid.NewGuid():N}";
            string directory = Path.Combine(delegatedGroup, name);
            Directory.CreateDirectory(directory);
            try
            {
                WriteControl(directory, "memory.max", MemoryBytes.ToString(CultureInfo.InvariantCulture));
                WriteControl(directory, "memory.swap.max", "0");
                return new LinuxCgroup(directory);
            }
            catch
            {
                TryDelete(directory);
                throw;
            }
        }

        internal void Assign(int pid)
        {
            WriteControl(directory, "cgroup.procs", pid.ToString(CultureInfo.InvariantCulture));
            string suffix = '/' + Path.GetFileName(directory);
            foreach (string line in File.ReadLines($"/proc/{pid}/cgroup"))
            {
                if (line.StartsWith("0::", StringComparison.Ordinal) && line.EndsWith(suffix, StringComparison.Ordinal)) return;
            }
            throw new InvalidOperationException("The JavaScript tracer worker did not join its memory cgroup.");
        }

        private static void WriteControl(string directory, string fileName, string value)
        {
            using FileStream control = File.Open(Path.Combine(directory, fileName), FileMode.Open, FileAccess.Write);
            using StreamWriter writer = new(control);
            writer.Write(value);
        }

        private static void TryDelete(string directory)
        {
            try
            {
                Directory.Delete(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The kernel may still be releasing the cgroup's resources.
                JavaScriptTracerWorker.LogTeardown("Failed to delete the JavaScript tracer worker cgroup", exception);
            }
        }

        public void Dispose() => TryDelete(directory);
    }

    internal static SafeFileHandle AttachWindowsJob(Process process)
    {
        const uint killOnClose = 0x2000;
        const uint jobMemory = 0x0200;
        SafeFileHandle job = CreateJobObject(IntPtr.Zero, null);
        try
        {
            if (job.IsInvalid) throw new Win32Exception();
            JobLimits limits = new()
            {
                Basic = new BasicJobLimits { Flags = killOnClose | jobMemory },
                JobMemoryLimit = MemoryBytes
            };
            const int extendedLimits = 9;
            if (!SetInformationJobObject(job, extendedLimits, in limits, (uint)Marshal.SizeOf<JobLimits>()) ||
                !AssignProcessToJobObject(job, process.SafeHandle))
            {
                throw new Win32Exception();
            }
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicJobLimits
    {
        public long PerProcessUserTime;
        public long PerJobUserTime;
        public uint Flags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicJobLimits Basic;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int informationClass, in JobLimits information, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
