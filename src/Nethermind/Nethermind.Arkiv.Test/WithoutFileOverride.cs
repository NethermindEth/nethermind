// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// Takes from the calling thread, until disposed, the capabilities that let root ignore file modes (CAP_DAC_OVERRIDE,
/// CAP_DAC_READ_SEARCH and CAP_FOWNER), so that a test running as root can make a file it cannot read or a directory
/// it cannot change. Linux keeps capabilities per thread: the code under test must run on the thread that made this.
/// </summary>
/// <remarks>
/// A thread that holds none of them (a test run by an ordinary user, or with them out of its bounding set) changes
/// nothing. Where the runner refuses <c>capset</c> (a seccomp policy), the rest of the test cannot run as meant, and it
/// is ignored with that reason.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class WithoutFileOverride : IDisposable
{
    // _LINUX_CAPABILITY_VERSION_3: two 32-bit words per set.
    private const uint Version3 = 0x20080522;
    private const uint FileOverride = (1u << 1) | (1u << 2) | (1u << 3);
    private const int PermissionDenied = 1; // EPERM

    private readonly CapData[] _saved = new CapData[2];
    private readonly bool _dropped;

    public WithoutFileOverride()
    {
        CapHeader header = new() { Version = Version3 };
        if (capget(ref header, _saved) != 0) throw new IOException($"capget failed with errno {Marshal.GetLastPInvokeError()}");
        if ((_saved[0].Effective & FileOverride) == 0) return;

        CapData[] reduced = [_saved[0], _saved[1]];
        reduced[0].Effective &= ~FileOverride;
        int error = Set(reduced);
        if (error == PermissionDenied)
        {
            Assert.Ignore("The runner refuses capset, so this root test thread cannot give up the capabilities that override file modes: the permission checks that follow would not hold.");
        }
        if (error != 0) throw new IOException($"capset failed with errno {error}");
        _dropped = true;
    }

    public void Dispose()
    {
        if (!_dropped) return;
        int error = Set(_saved);
        if (error != 0) throw new IOException($"capset failed with errno {error}");
    }

    /// <returns>0, or the errno of a failed <c>capset</c>.</returns>
    private static int Set(CapData[] data)
    {
        CapHeader header = new() { Version = Version3 };
        return capset(ref header, data) == 0 ? 0 : Marshal.GetLastPInvokeError();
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
