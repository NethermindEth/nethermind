// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace Nethermind.Core.ZkEvm.Test;

/// <summary>Builds a native library from C source, to stand in for a zkVM import the test host cannot bind.</summary>
internal static class NativeStub
{
    /// <summary>Compiles <paramref name="source"/> with GCC into <paramref name="directory"/> and loads the library.</summary>
    /// <returns>The handle of the loaded library.</returns>
    /// <remarks>Ignores the calling test where GCC is missing.</remarks>
    public static nint Load(string directory, string source)
    {
        string sourcePath = Path.Combine(directory, "stub.c");
        string library = Path.Combine(directory, "stub.so");
        File.WriteAllText(sourcePath, source);

        try
        {
            using Process gcc = Process.Start(new ProcessStartInfo("gcc", ["-shared", "-fPIC", sourcePath, "-o", library]) { RedirectStandardError = true })!;
            string errors = gcc.StandardError.ReadToEnd();
            gcc.WaitForExit();
            Assert.That(gcc.ExitCode, Is.Zero, errors);
        }
        catch (Win32Exception)
        {
            Assert.Ignore("GCC is required to build the native stub.");
        }

        return NativeLibrary.Load(library);
    }
}
