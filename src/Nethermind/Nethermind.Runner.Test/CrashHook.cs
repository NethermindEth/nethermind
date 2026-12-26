// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Nethermind.Runner.Test;

/// <summary>Crashes a runner process on request, with an exception that nothing handles.</summary>
internal static class CrashHook
{
    public const string RequestFileVariable = "NETHERMIND_TEST_CRASH_REQUEST";
    public const string UseAllDescriptors = "use all descriptors";
    public const string BlockConsole = "block the console";
    public const string ExceptionMessage = "Crash requested by a test";

    private static readonly List<SafeFileHandle> _descriptors = [];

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
}
