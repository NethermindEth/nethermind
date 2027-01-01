// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Nethermind.Runner.Test;

/// <summary>Uses up what a runner process needs and crashes it with an exception that nothing handles, on request.</summary>
internal static class CrashHook
{
    public const string RequestFileVariable = "NETHERMIND_TEST_CRASH_REQUEST";
    public const string UseAllDescriptors = "use all descriptors";
    public const string KeepRunning = "keep running";
    /// <summary>With <see cref="UseAllDescriptors"/>, gives them back before the crash, after several checks of the runner.</summary>
    public const string ReturnDescriptors = "return the descriptors";
    public const string BlockStandardError = "block the standard error";
    public const string BlockConsole = "block the console";
    public const string ExceptionMessage = "Crash requested by a test";

    private static readonly List<SafeFileHandle> _descriptors = [];
    private static AnonymousPipeServerStream? _unreadPipe;

    /// <summary>Saves an assembly for <c>DOTNET_STARTUP_HOOKS</c> that calls <see cref="Start"/> in the process it is loaded in.</summary>
    /// <remarks>
    /// The hook loads this assembly into its own context, because the runner scans every Nethermind assembly in the default one.
    /// </remarks>
    public static void SaveStartupHook(string path)
    {
        PersistedAssemblyBuilder assembly = new(new AssemblyName("CrashStartupHook"), typeof(object).Assembly);
        TypeBuilder type = assembly.DefineDynamicModule("CrashStartupHook").DefineType("StartupHook", TypeAttributes.Class);
        ILGenerator il = type.DefineMethod("Initialize", MethodAttributes.Public | MethodAttributes.Static).GetILGenerator();
        // new AssemblyLoadContext("crash", false).LoadFromAssemblyPath(...).GetType(...).GetMethod(...).Invoke(null, null);
        il.Emit(OpCodes.Ldstr, "crash");
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newobj, typeof(AssemblyLoadContext).GetConstructor([typeof(string), typeof(bool)])!);
        il.Emit(OpCodes.Ldstr, typeof(CrashHook).Assembly.Location);
        il.Emit(OpCodes.Callvirt, typeof(AssemblyLoadContext).GetMethod(nameof(AssemblyLoadContext.LoadFromAssemblyPath))!);
        il.Emit(OpCodes.Ldstr, typeof(CrashHook).FullName!);
        il.Emit(OpCodes.Callvirt, typeof(Assembly).GetMethod(nameof(Assembly.GetType), [typeof(string)])!);
        il.Emit(OpCodes.Ldstr, nameof(Start));
        il.Emit(OpCodes.Callvirt, typeof(Type).GetMethod(nameof(Type.GetMethod), [typeof(string)])!);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Callvirt, typeof(MethodBase).GetMethod(nameof(MethodBase.Invoke), [typeof(object), typeof(object[])])!);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
        type.CreateType();
        assembly.Save(path);
    }

    public static void Start()
    {
        string requestFile = Environment.GetEnvironmentVariable(RequestFileVariable)!;
        new Thread(() => Crash(requestFile)) { IsBackground = true }.Start();
    }

    private static void Crash(string requestFile)
    {
        while (!File.Exists(requestFile)) Thread.Sleep(50);

        string request = File.ReadAllText(requestFile);
        if (request.Contains(BlockConsole)) HoldConsoleLock();
        if (request.Contains(BlockStandardError)) FillStandardError();

        if (request.Contains(UseAllDescriptors))
        {
            try
            {
                while (true) _descriptors.Add(File.OpenHandle("/dev/null", FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            }
            catch (IOException)
            {
                // No descriptor is left
            }
        }

        if (request.Contains(KeepRunning)) return;

        if (request.Contains(ReturnDescriptors))
        {
            Thread.Sleep(5000);
            foreach (SafeFileHandle descriptor in _descriptors) descriptor.Dispose();
        }

        throw new InvalidOperationException(ExceptionMessage);
    }

    /// <summary>Does what a thread writing to the console does for as long as nobody reads the standard output.</summary>
    private static void HoldConsoleLock()
    {
        using ManualResetEventSlim held = new();
        new Thread(() =>
        {
            lock (Console.Out)
            {
                held.Set();
                Thread.Sleep(Timeout.Infinite);
            }
        })
        { IsBackground = true }.Start();
        held.Wait();
    }

    /// <summary>Replaces the standard error with a full pipe that nobody reads, so that every write to it blocks.</summary>
    private static void FillStandardError()
    {
        const int standardError = 2;

        _unreadPipe = new AnonymousPipeServerStream(PipeDirection.Out);
        if (Duplicate((int)_unreadPipe.SafePipeHandle.DangerousGetHandle(), standardError) != standardError) throw new IOException("dup2 failed");

        int written = 0;
        new Thread(() =>
        {
            while (true)
            {
                _unreadPipe.WriteByte(0);
                Interlocked.Increment(ref written);
            }
        })
        { IsBackground = true }.Start();

        // Full once the writes stop
        int before;
        do
        {
            before = Volatile.Read(ref written);
            Thread.Sleep(500);
        }
        while (before == 0 || before != Volatile.Read(ref written));
    }

    [DllImport("libc", EntryPoint = "dup2")]
    private static extern int Duplicate(int descriptor, int target);
}
