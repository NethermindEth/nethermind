// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nevm.Native;

/// <summary>Points <see cref="AppContext.BaseDirectory"/> at the directory of the shared library.</summary>
/// <remarks>
/// <para>
/// In a NativeAOT shared library the base directory is that of the host executable, which may be anywhere. The
/// precompiles load their native libraries, and the KZG trusted setup, from the base directory, and they are published
/// next to the shared library.
/// </para>
/// <para>
/// The path is that of the file the library was mapped from, with symbolic links resolved, so a link to the library in
/// another directory still finds its neighbours. On Linux it comes from <c>/proc/self/maps</c>, which the kernel keeps
/// absolute and resolved whatever path the library was loaded by. Elsewhere it comes from the loader
/// (<c>dladdr</c>, <c>GetModuleFileNameW</c>), which on Windows is absolute; on macOS dyld keeps the path the library
/// was loaded by, so a relative one resolves against the working directory at the first call.
/// </para>
/// </remarks>
internal static unsafe class LibraryDirectory
{
    private const uint GetModuleHandleExFlagFromAddress = 0x4;
    private const uint GetModuleHandleExFlagUnchangedRefcount = 0x2;
    private const int MaxWindowsPath = 32_767;

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "A NativeAOT shared library has no entry point; the base directory must be set before any export runs.")]
    internal static void Initialize()
    {
        // Only a NativeAOT build is a module of its own; under the JIT the base directory is already right.
        if (RuntimeFeature.IsDynamicCodeSupported)
            return;

        try
        {
            nint self = (nint)(delegate* unmanaged<uint>)&Exports.AbiVersion;
            string? path = OperatingSystem.IsWindows() ? GetWindowsModulePath(self)
                : OperatingSystem.IsLinux() ? GetLinuxMappedPath(self) ?? GetUnixModulePath(self)
                : GetUnixModulePath(self);
            if (string.IsNullOrEmpty(path))
                return;

            path = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path);
            if (!string.IsNullOrEmpty(directory))
                AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", directory + Path.DirectorySeparatorChar);
        }
        catch (Exception exception)
        {
            // An exception here would fail the start of the runtime, and so every export. The base directory stays the
            // host's, and nevm_create reports the native libraries it then cannot find, with this failure.
            Failure = exception;
        }
    }

    /// <summary>Why the directory of the shared library could not be found, if it could not.</summary>
    internal static Exception? Failure { get; private set; }

    /// <returns>The file mapped at <paramref name="address"/>, from lines of the form <c>start-end perms offset dev inode path</c>.</returns>
    private static string? GetLinuxMappedPath(nint address)
    {
        ulong target = (ulong)address;
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            int dash = line.IndexOf('-');
            int space = line.IndexOf(' ');
            if (dash <= 0 || space <= dash
                || !ulong.TryParse(line.AsSpan(0, dash), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong start)
                || !ulong.TryParse(line.AsSpan(dash + 1, space - dash - 1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong end)
                || target < start || target >= end)
                continue;

            // No field before the path holds a '/'.
            int slash = line.IndexOf('/');
            return slash < 0 ? null : line[slash..];
        }

        return null;
    }

    private static string? GetUnixModulePath(nint address)
    {
        // dladdr is in libc from glibc 2.34 and in libdl before it.
        ReadOnlySpan<string> libraries = OperatingSystem.IsMacOS() ? ["/usr/lib/libSystem.B.dylib"] : ["libc.so.6", "libdl.so.2"];
        foreach (string library in libraries)
        {
            if (!NativeLibrary.TryLoad(library, out nint handle) || !NativeLibrary.TryGetExport(handle, "dladdr", out nint dladdr))
                continue;

            // Dl_info: dli_fname, dli_fbase, dli_sname, dli_saddr.
            nint* info = stackalloc nint[4];
            return ((delegate* unmanaged<nint, nint*, int>)dladdr)(address, info) != 0 ? Marshal.PtrToStringUTF8(info[0]) : null;
        }

        return null;
    }

    private static string? GetWindowsModulePath(nint address)
    {
        if (!NativeLibrary.TryLoad("kernel32.dll", out nint kernel32)
            || !NativeLibrary.TryGetExport(kernel32, "GetModuleHandleExW", out nint getModuleHandleEx)
            || !NativeLibrary.TryGetExport(kernel32, "GetModuleFileNameW", out nint getModuleFileName))
            return null;

        nint module;
        if (((delegate* unmanaged<uint, nint, nint*, int>)getModuleHandleEx)(GetModuleHandleExFlagFromAddress | GetModuleHandleExFlagUnchangedRefcount, address, &module) == 0)
            return null;

        char[] buffer = new char[MaxWindowsPath];
        fixed (char* chars = buffer)
        {
            uint length = ((delegate* unmanaged<nint, char*, uint, uint>)getModuleFileName)(module, chars, MaxWindowsPath);
            return length is 0 or >= MaxWindowsPath ? null : new string(chars, 0, (int)length);
        }
    }
}
