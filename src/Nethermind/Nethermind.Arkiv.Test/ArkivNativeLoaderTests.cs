// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Nethermind.Arkiv.Native;
using Nethermind.Config;
using Nethermind.Core.Exceptions;
using Nethermind.Db;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// The plugin refuses, before it opens a store, a native library whose ABI is not the one it was built for — one that
/// predates versioning (no <c>arkiv_abi_version</c>) or reports another version — and says which it found. It refuses a
/// configured library path with no file there too.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivNativeLoaderTests
{
    private static string BuiltLibrary => Path.Combine(AppContext.BaseDirectory, "libarkiv_ffi.so");

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersion();

    [Test]
    public void The_built_library_reports_the_version_the_plugin_needs()
    {
        if (!File.Exists(BuiltLibrary)) Assert.Ignore("libarkiv_ffi.so was not built");
        IntPtr library = NativeLibrary.Load(BuiltLibrary);
        try
        {
            AbiVersion version = Marshal.GetDelegateForFunctionPointer<AbiVersion>(NativeLibrary.GetExport(library, "arkiv_abi_version"));
            Assert.That(version(), Is.EqualTo(ArkivNative.AbiVersion));
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    [Test]
    public void The_built_library_opens_a_chain()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}");
        try
        {
            using ArkivChain chain = RabdiFixture.OpenChain(directory, new MemDb(), RabdiFixture.BlockTreeOver([]));
            Assert.That(chain.Head.Hash, Is.EqualTo(RabdiFixture.GenesisHash));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(1u, "is of ABI version 1")]
    [TestCase(2u, "is of ABI version 2")]
    [TestCase(4u, "is of ABI version 4")]
    [TestCase(0u, "is of ABI version 0")]
    [TestCase(null, "has no arkiv_abi_version export (it predates versioning)")]
    public void Refuses_a_library_of_another_version(uint? actual, string found)
    {
        InvalidConfigurationException e = Assert.Throws<InvalidConfigurationException>(() => ArkivNative.EnsureAbi(actual, "/x/libarkiv_ffi.so"))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(e.Message, Does.Contain($"'/x/libarkiv_ffi.so' {found}"));
            Assert.That(e.Message, Does.Contain($"needs ABI version {ArkivNative.AbiVersion}"));
            Assert.That(e.ExitCode, Is.EqualTo(ExitCodes.ConflictingConfigurations));
        }
    }

    [Test]
    public void Accepts_the_library_of_its_version() => Assert.DoesNotThrow(() => ArkivNative.EnsureAbi(ArkivNative.AbiVersion, "/x/libarkiv_ffi.so"));

    /// <summary>
    /// A configured path with no file there is refused when the plugin is configured, before any store opens, and the
    /// path is not kept: the runtime's own search would otherwise load another library of that name. Run in a load
    /// context of its own so that this process's loader stays unconfigured.
    /// </summary>
    [Test]
    public void Refuses_a_configured_library_path_with_no_file()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}", "libarkiv_ffi.so");
        AssemblyLoadContext context = new($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            Assembly plugin = context.LoadFromAssemblyPath(typeof(ArkivChain).Assembly.Location);
            Type native = plugin.GetType(typeof(ArkivNative).FullName!, throwOnError: true)!;
            MethodInfo configure = native.GetMethod(nameof(ArkivNative.Configure))!;

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => configure.Invoke(null, [missing]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.TypeOf<InvalidConfigurationException>());
                Assert.That(e.InnerException!.Message, Does.Contain($"Arkiv.NativeLibrary is set to '{missing}', but there is no file there"));
                // The code the exception carries. The process's exit status is the runner's to set: it sees the
                // container's exception wrapping this one, so no particular status follows from this code.
                Assert.That(((InvalidConfigurationException)e.InnerException).ExitCode, Is.EqualTo(ExitCodes.ConflictingConfigurations));
                Assert.That(native.GetField("_libraryPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null), Is.Null, "the path is not kept");
            }
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// A configured library the loader cannot load fails with its path and the loader's reason before a store opens, and
    /// the runtime's own search is not tried in its place, though it would find a compatible copy (the one beside this
    /// test binary): a file that is no library, and one gone after the plugin was configured. The reason is there also
    /// for the first failed load in the process, from which the runtime leaves it out (on a node that one is the only one):
    /// run alone or first, the first case is such a load.
    /// </summary>
    [TestCase(false, "file too short")]
    [TestCase(true, "No such file or directory")]
    public void Fails_with_the_loader_cause_when_the_configured_library_cannot_load(bool gone, string cause)
    {
        string genesis = File.ReadAllText(RabdiFixture.GenesisFile);
        string root = Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}");
        string library = Path.Combine(root, "libarkiv_ffi.so");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(library, []);
        AssemblyLoadContext context = new($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            Type native = Plugin(context, typeof(ArkivChain).Assembly.Location);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [library]);
            if (gone) File.Delete(library);
            string store = Path.Combine(root, "store");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [genesis, store]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.TypeOf<InvalidConfigurationException>());
                Assert.That(e.InnerException!.Message, Does.Contain($"could not be loaded from '{library}'"));
                Assert.That(e.InnerException!.Message, Does.Contain(cause));
                Assert.That(Directory.Exists(store), Is.False, "no store was opened");
            }
        }
        finally
        {
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// With no path configured and no library beside the plugin's assembly or in the application's base directory (as in
    /// a single-file release, whose assemblies are extracted elsewhere), the library beside the executable is the one
    /// loaded, and it opens a store.
    /// </summary>
    [Test]
    public void Loads_the_library_beside_the_executable_when_the_plugin_and_base_directories_have_none()
    {
        string beside = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "libarkiv_ffi.so");
        if (!File.Exists(beside)) Assert.Ignore($"no library at {beside}");

        string genesis = File.ReadAllText(RabdiFixture.GenesisFile);
        const string BaseDirectoryKey = "APP_CONTEXT_BASE_DIRECTORY";
        object? baseDirectory = AppContext.GetData(BaseDirectoryKey);
        string root = Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}");
        string pluginDirectory = Directory.CreateDirectory(Path.Combine(root, "plugins")).FullName;
        string applicationDirectory = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        string pluginAssembly = Path.Combine(pluginDirectory, Path.GetFileName(typeof(ArkivChain).Assembly.Location));
        File.Copy(typeof(ArkivChain).Assembly.Location, pluginAssembly);
        AssemblyLoadContext context = new($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            AppContext.SetData(BaseDirectoryKey, applicationDirectory + Path.DirectorySeparatorChar);
            Type native = Plugin(context, pluginAssembly);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [null]);
            Assert.That(native.GetField("_libraryPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null), Is.EqualTo(beside));

            byte[] opened = (byte[])native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [genesis, Path.Combine(root, "store")])!;
            native.GetMethod(nameof(ArkivNative.arkiv_close), BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [BitConverter.ToUInt64(opened)]);
        }
        finally
        {
            AppContext.SetData(BaseDirectoryKey, baseDirectory);
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A configured path relative to the working directory, here a bare file name, names the file found there when the
    /// plugin is configured, and is kept as that file's absolute path: the library loaded later is that file, though the
    /// working directory has changed since and the loader would look for a bare name elsewhere.
    /// </summary>
    [Test]
    public void Keeps_a_relative_configured_library_path_as_the_file_it_named()
    {
        if (!File.Exists(BuiltLibrary)) Assert.Ignore("libarkiv_ffi.so was not built");
        const string Name = "libarkiv-relative.so";
        string genesis = File.ReadAllText(RabdiFixture.GenesisFile);
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}")).FullName;
        File.CreateSymbolicLink(Path.Combine(root, Name), BuiltLibrary);
        string workingDirectory = Environment.CurrentDirectory;
        AssemblyLoadContext context = new($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            Type native = Plugin(context, typeof(ArkivChain).Assembly.Location);
            Environment.CurrentDirectory = root;
            string named = Path.Combine(Environment.CurrentDirectory, Name);
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [Name]);
            Environment.CurrentDirectory = workingDirectory;

            Assert.That(native.GetField("_libraryPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null), Is.EqualTo(named));
            byte[] opened = (byte[])native.GetMethod(nameof(ArkivNative.Open))!.Invoke(null, [genesis, Path.Combine(root, "store")])!;
            native.GetMethod(nameof(ArkivNative.arkiv_close), BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [BitConverter.ToUInt64(opened)]);
        }
        finally
        {
            Environment.CurrentDirectory = workingDirectory;
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The plugin's assembly loaded from <paramref name="location"/> into <paramref name="context"/>: its native interop type.</summary>
    private static Type Plugin(AssemblyLoadContext context, string location) =>
        context.LoadFromAssemblyPath(location).GetType(typeof(ArkivNative).FullName!, throwOnError: true)!;

    /// <summary>
    /// A library without the export, loaded as the plugin loads one: the plugin's assembly in a load context of its own
    /// (the library binds once per assembly instance, as once per process on a node), pointed at the library, then
    /// asked to open a chain. Any library lacking the export stands in for one built before versioning; the runtime's
    /// own <c>libSystem.Native</c> does unless <c>ARKIV_LEGACY_LIBRARY</c> names another (such as a shim built from an
    /// earlier source).
    /// </summary>
    [Test]
    public void Refuses_a_library_without_the_version_export_before_opening_a_store()
    {
        string library = Environment.GetEnvironmentVariable("ARKIV_LEGACY_LIBRARY")
            ?? Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "libSystem.Native.so");
        if (!File.Exists(library)) Assert.Ignore($"no library at {library}");

        AssemblyLoadContext context = new($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            Assembly plugin = context.LoadFromAssemblyPath(typeof(ArkivChain).Assembly.Location);
            Type native = plugin.GetType(typeof(ArkivNative).FullName!, throwOnError: true)!;
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [library]);
            MethodInfo open = native.GetMethod(nameof(ArkivNative.Open))!;
            string directory = Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => open.Invoke(null, [File.ReadAllText(RabdiFixture.GenesisFile), directory]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.TypeOf<InvalidConfigurationException>());
                Assert.That(e.InnerException!.Message, Does.Contain($"'{library}' has no arkiv_abi_version export"));
                Assert.That(Directory.Exists(directory), Is.False, "no store was opened");
            }
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// A library of the previous ABI, whose builds cannot report the accounts their block wrote, is refused with the
    /// version it reports before a store opens. <c>ARKIV_PREVIOUS_LIBRARY</c> names one, such as a shim built from the
    /// source before the version went up; without it there is none to load and the test is skipped.
    /// </summary>
    [Test]
    public void Refuses_a_library_of_the_previous_version_before_opening_a_store()
    {
        string? library = Environment.GetEnvironmentVariable("ARKIV_PREVIOUS_LIBRARY");
        if (library is null || !File.Exists(library)) Assert.Ignore("ARKIV_PREVIOUS_LIBRARY names no library of the previous ABI");

        AssemblyLoadContext context = new($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            Assembly plugin = context.LoadFromAssemblyPath(typeof(ArkivChain).Assembly.Location);
            Type native = plugin.GetType(typeof(ArkivNative).FullName!, throwOnError: true)!;
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [library]);
            MethodInfo open = native.GetMethod(nameof(ArkivNative.Open))!;
            string directory = Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => open.Invoke(null, [File.ReadAllText(RabdiFixture.GenesisFile), directory]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.TypeOf<InvalidConfigurationException>());
                Assert.That(e.InnerException!.Message, Does.Contain($"'{library}' is of ABI version {ArkivNative.AbiVersion - 1}, but this Nethermind needs ABI version {ArkivNative.AbiVersion}"));
                Assert.That(Directory.Exists(directory), Is.False, "no store was opened");
            }
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// The same check when no path is configured and the plugin has no library beside it, so the loader falls back to
    /// the one beside the application: a library there without the export is refused before a store opens too.
    /// </summary>
    [Test]
    public void Refuses_a_library_beside_the_application_without_the_version_export()
    {
        string library = Environment.GetEnvironmentVariable("ARKIV_LEGACY_LIBRARY")
            ?? Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "libSystem.Native.so");
        if (!File.Exists(library)) Assert.Ignore($"no library at {library}");

        // Read while the base directory is still the test's own: the fixture's genesis path is relative to it.
        string genesis = File.ReadAllText(RabdiFixture.GenesisFile);
        const string BaseDirectoryKey = "APP_CONTEXT_BASE_DIRECTORY";
        object? baseDirectory = AppContext.GetData(BaseDirectoryKey);
        string root = Path.Combine(Path.GetTempPath(), $"arkiv-loader-{Guid.NewGuid():N}");
        string pluginDirectory = Path.Combine(root, "plugins");
        string applicationDirectory = Path.Combine(root, "app");
        Directory.CreateDirectory(pluginDirectory);
        Directory.CreateDirectory(applicationDirectory);
        string pluginAssembly = Path.Combine(pluginDirectory, Path.GetFileName(typeof(ArkivChain).Assembly.Location));
        File.Copy(typeof(ArkivChain).Assembly.Location, pluginAssembly);
        string fallback = Path.Combine(applicationDirectory, "libarkiv_ffi.so");
        File.CreateSymbolicLink(fallback, library);
        AssemblyLoadContext context = new($"arkiv-loader-{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            AppContext.SetData(BaseDirectoryKey, applicationDirectory + Path.DirectorySeparatorChar);
            Assembly plugin = context.LoadFromAssemblyPath(pluginAssembly);
            Type native = plugin.GetType(typeof(ArkivNative).FullName!, throwOnError: true)!;
            native.GetMethod(nameof(ArkivNative.Configure))!.Invoke(null, [null]);
            MethodInfo open = native.GetMethod(nameof(ArkivNative.Open))!;
            string directory = Path.Combine(root, "store");

            TargetInvocationException e = Assert.Throws<TargetInvocationException>(() => open.Invoke(null, [genesis, directory]))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.InnerException, Is.TypeOf<InvalidConfigurationException>());
                Assert.That(e.InnerException!.Message, Does.Contain($"'{fallback}' has no arkiv_abi_version export"));
                Assert.That(Directory.Exists(directory), Is.False, "no store was opened");
            }
        }
        finally
        {
            AppContext.SetData(BaseDirectoryKey, baseDirectory);
            context.Unload();
            Directory.Delete(root, recursive: true);
        }
    }
}
