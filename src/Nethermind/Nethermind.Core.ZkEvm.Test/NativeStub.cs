// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Nethermind.Zkvm.Abstractions;
using NUnit.Framework;

namespace Nethermind.Core.ZkEvm.Test;

/// <summary>Builds a native library from C source, to stand in for the zkVM imports the test host cannot bind.</summary>
internal static class NativeStub
{
    private static nint _bound;

    /// <summary>Compiles <paramref name="source"/> with GCC into <paramref name="directory"/>, loads the library and binds
    /// the <see cref="Accelerators"/> imports to it.</summary>
    /// <returns>The handle of the loaded library.</returns>
    /// <remarks>Ignores the calling test where GCC is missing. A process binds the imports once, so a test assembly has one
    /// stub: a second call throws, and the symbols its fixtures need go in that one stub.</remarks>
    /// <exception cref="InvalidOperationException">A stub is already bound in this process.</exception>
    public static nint Bind(string directory, string source)
    {
        if (_bound != 0)
            throw new InvalidOperationException("A native stub is already bound in this test assembly; add the symbols to it.");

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

        _bound = NativeLibrary.Load(library);
        NativeLibrary.SetDllImportResolver(typeof(Accelerators).Assembly, static (name, _, _) => name == "__Internal" ? _bound : 0);
        return _bound;
    }
}
