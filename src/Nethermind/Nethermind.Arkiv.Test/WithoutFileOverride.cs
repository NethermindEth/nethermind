// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// Takes from the calling thread, until disposed, the capabilities that let root ignore file modes (CAP_DAC_OVERRIDE,
/// CAP_DAC_READ_SEARCH and CAP_FOWNER), so that a test running as root can make a file it cannot read or a directory
/// it cannot change. Linux keeps capabilities per thread: the code under test must run on the thread that made this.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class WithoutFileOverride : IDisposable
{
    // _LINUX_CAPABILITY_VERSION_3: two 32-bit words per set.
    private const uint Version3 = 0x20080522;
    private const uint FileOverride = (1u << 1) | (1u << 2) | (1u << 3);

    private readonly CapData[] _saved = new CapData[2];

    public WithoutFileOverride()
    {
        CapHeader header = new() { Version = Version3 };
        if (capget(ref header, _saved) != 0) throw new IOException($"capget failed with errno {Marshal.GetLastPInvokeError()}");
        CapData[] reduced = [_saved[0], _saved[1]];
        reduced[0].Effective &= ~FileOverride;
        Set(reduced);
    }

    public void Dispose() => Set(_saved);

    private static void Set(CapData[] data)
    {
        CapHeader header = new() { Version = Version3 };
        if (capset(ref header, data) != 0) throw new IOException($"capset failed with errno {Marshal.GetLastPInvokeError()}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CapHeader
    {
        public uint Version;
        public int Pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CapData
    {
        public uint Effective;
        public uint Permitted;
        public uint Inheritable;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int capget(ref CapHeader header, [In, Out] CapData[] data);

    [DllImport("libc", SetLastError = true)]
    private static extern int capset(ref CapHeader header, CapData[] data);
}
