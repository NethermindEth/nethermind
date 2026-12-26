// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Nethermind.Arkiv.Test;

/// <summary>The few C library calls the Linux-only tests make that .NET has no API for.</summary>
[SupportedOSPlatform("linux")]
internal static class Libc
{
    /// <summary>Makes a named pipe at <paramref name="path"/>: opening it to read waits for a writer, and reading it waits for data or for the writer to close.</summary>
    public static void MakeFifo(string path)
    {
        if (mkfifo(Encoding.UTF8.GetBytes(path + '\0'), 0x180) != 0) throw new IOException($"mkfifo {path} failed with errno {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>Sets the process's file mode creation mask and returns the previous one.</summary>
    public static uint SetUmask(uint mask) => umask(mask);

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo(byte[] path, uint mode);

    [DllImport("libc")]
    private static extern uint umask(uint mask);
}
