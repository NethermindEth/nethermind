// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.InteropServices;

namespace Nethermind.Init.Snapshot.Test;

/// <summary>
/// Linux FIFOs for tests, made through libc so that the path is passed whole.
/// </summary>
internal static class Fifo
{
    private const uint OwnerReadWrite = 0x180; // 0600

    public static void Make(string path)
    {
        if (mkfifo(path, OwnerReadWrite) != 0)
            throw new IOException($"mkfifo failed for '{path}' with errno {Marshal.GetLastPInvokeError()}.");
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
}
