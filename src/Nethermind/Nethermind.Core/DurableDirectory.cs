// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using System.Runtime.InteropServices;

namespace Nethermind.Core;

/// <summary>Makes directory entries durable, so a file created in a directory survives a crash along with its fsynced content.</summary>
public static partial class DurableDirectory
{
    private const int O_RDONLY = 0; // enough to fsync a directory; O_DIRECTORY's value differs between architectures

    /// <summary>
    /// Creates <paramref name="path"/> and its missing parents, making each new directory's entry durable in its
    /// parent, so a file confirmed in it is not lost with a directory a crash dropped.
    /// </summary>
    public static void Create(string path, IFileSystem fileSystem)
    {
        string fullPath = fileSystem.Path.GetFullPath(path);
        if (fileSystem.Directory.Exists(fullPath)) return;
        string parent = fileSystem.Path.GetDirectoryName(fullPath)!;
        Create(parent, fileSystem);
        fileSystem.Directory.CreateDirectory(fullPath);
        Fsync(parent);
    }

    /// <summary>
    /// <c>fsync(2)</c> on a directory, so a file created in it survives a crash along with its fsynced content;
    /// .NET cannot open a directory handle. No-op outside Linux, the production target.
    /// </summary>
    public static void Fsync(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        int fd = Open(path, O_RDONLY);
        if (fd < 0) throw new IOException($"open failed for directory {path}: errno {Marshal.GetLastPInvokeError()}");
        try
        {
            if (FsyncSyscall(fd) != 0) throw new IOException($"fsync failed for directory {path}: errno {Marshal.GetLastPInvokeError()}");
        }
        finally
        {
            Close(fd);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true)]
    private static partial int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FsyncSyscall(int fd);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);
}
