// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;

namespace Nethermind.Arkiv.Native;

/// <summary>What a call into the native library came to; mirrors <c>arkiv_ffi::Status</c>.</summary>
public enum ArkivStatus
{
    Ok = 0,
    StateRootMismatch = 1,
    InvalidBlock = 2,
    NotOnHead = 3,
    BadInput = 4,
    Internal = 5,
    Cancelled = 6,
}

/// <summary>What <see cref="ArkivNative.ExecuteBlock"/> does with a block that executes to its header's root; mirrors <c>arkiv_ffi::Apply</c>.</summary>
public enum ArkivApply
{
    DryRun = 0,
    Commit = 1,
    /// <summary>Sealed but not committed, until <see cref="ArkivNative.Adopt"/>: a sibling executes over the same head meanwhile.</summary>
    Hold = 2,
}

/// <summary>A native call that did not succeed, with the native side's message.</summary>
public sealed class ArkivNativeException(ArkivStatus status, string message) : Exception($"{status}: {message}")
{
    public ArkivStatus Status { get; } = status;
    public string NativeMessage { get; } = message;
}

/// <summary>
/// The C ABI of <c>libarkiv_ffi</c> (<c>native/arkiv-ffi</c>): Arkiv's own executor and GolemDB store. Every buffer the
/// library returns is copied out and freed here, so nothing native outlives a call.
/// </summary>
internal static unsafe partial class ArkivNative
{
    private const string Library = "arkiv_ffi";
    private const string LibraryFileName = "libarkiv_ffi.so";

    /// <summary>The <c>arkiv_ffi::ABI_VERSION</c> this plugin is written for: its calls, wire formats and statuses.</summary>
    internal const uint AbiVersion = 4;

    private static readonly Lock ConfigureLock = new();
    private static bool _configured;

    /// <summary>The library this assembly loads; null leaves the search to the runtime's loader.</summary>
    private static string? _libraryPath;

    private static volatile bool _abiChecked;

    /// <summary>Points the loader at <paramref name="path"/>, or, when null, at the library <see cref="ResolveLibraryPath"/> finds.</summary>
    /// <remarks>
    /// The first configuration that succeeds selects the library for this loaded assembly, and a later one does not
    /// change it; each <paramref name="path"/> given, later ones too, must name a file. A relative path, a bare file name
    /// included, is taken against the working directory at that moment and kept as the absolute path of the file found
    /// there, so the loader opens that file rather than searching by name. One with no file is refused, and a configured
    /// library that cannot be loaded fails with its path and the loader's reason: the runtime's own search, which would
    /// load whatever library of that name it finds, is used only when no path is configured.
    /// </remarks>
    public static void Configure(string? path)
    {
        if (path is not null && !File.Exists(path))
        {
            throw new InvalidConfigurationException(
                $"Arkiv.NativeLibrary is set to '{path}', but there is no file there. Set it to a libarkiv_ffi.so built from src/native/arkiv-ffi, or leave it unset to use the library packaged with the plugin.",
                ExitCodes.ConflictingConfigurations);
        }
        lock (ConfigureLock)
        {
            if (_configured) return;
            string? configured = path is null ? null : Path.GetFullPath(path);
            _libraryPath = ResolveLibraryPath(configured, typeof(ArkivNative).Assembly.Location, AppContext.BaseDirectory, Environment.ProcessPath);
            NativeLibrary.SetDllImportResolver(typeof(ArkivNative).Assembly, Resolve);
            _configured = true;
        }
    }

    /// <summary>
    /// The library to load: <paramref name="path"/> when configured; otherwise the first <c>libarkiv_ffi.so</c> beside
    /// the plugin's assembly, in the application's base directory, or beside the executable (a single-file release can
    /// extract its assemblies elsewhere, as its bundle says, and then the first two are the extraction directory); null
    /// when none has one, which leaves the search to the runtime's loader.
    /// </summary>
    internal static string? ResolveLibraryPath(string? path, string? assemblyLocation, string applicationBaseDirectory, string? executablePath)
    {
        if (path is not null) return path;

        foreach (string? directory in (ReadOnlySpan<string?>)[DirectoryOf(assemblyLocation), applicationBaseDirectory, DirectoryOf(executablePath)])
        {
            if (string.IsNullOrEmpty(directory)) continue;
            string candidate = Path.Combine(directory, LibraryFileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;

        static string? DirectoryOf(string? file) => string.IsNullOrEmpty(file) ? null : Path.GetDirectoryName(file);
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath) =>
        name == Library && _libraryPath is { } path ? NativeLibrary.Load(path) : IntPtr.Zero;

    [LibraryImport(Library)]
    private static partial uint arkiv_abi_version();

    [LibraryImport(Library)]
    private static partial int arkiv_open(byte* genesis, nuint genesisLen, byte* dir, nuint dirLen, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    internal static partial void arkiv_close(ulong handle);

    [LibraryImport(Library)]
    private static partial void arkiv_free(byte* ptr, nuint len);

    [LibraryImport(Library)]
    private static partial int arkiv_head(ulong handle, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_execute_block(ulong handle, byte* block, nuint blockLen, byte* senders, nuint sendersLen, int apply, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_adopt(ulong handle, byte* hash, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_account(ulong handle, ulong commit, byte* address, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_call(ulong handle, ulong commit, byte* request, nuint requestLen, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_rpc(ulong handle, ulong commit, byte* method, nuint methodLen, byte* parameters, nuint parametersLen, ulong headNumber, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_purge_keys(ulong handle, ulong block, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_begin(ulong handle, byte* header, nuint headerLen, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_apply(ulong session, byte* tx, nuint txLen, byte* sender, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_build_finish(ulong session, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    internal static partial void arkiv_build_abort(ulong session);

    [LibraryImport(Library)]
    private static partial int arkiv_export_state(byte* dir, nuint dirLen, byte* file, nuint fileLen, long* control, out byte* outPtr, out nuint outLen);

    [LibraryImport(Library)]
    private static partial int arkiv_import_state(byte* genesis, nuint genesisLen, byte* file, nuint fileLen, byte* dir, nuint dirLen, byte* hash, byte* stateRoot, long* control, out byte* outPtr, out nuint outLen);

    private static readonly Action<IntPtr, nuint> Free = static (ptr, len) => arkiv_free((byte*)ptr, len);

    /// <summary>Copies the returned buffer out, frees it, and throws for any status but <see cref="ArkivStatus.Ok"/>.</summary>
    private static byte[] Take(int status, byte* ptr, nuint len) => Take(status, (IntPtr)ptr, len, Free);

    /// <summary>
    /// Copies the returned buffer out and throws for any status but <see cref="ArkivStatus.Ok"/>; <paramref name="free"/>
    /// gets the buffer back once, with the length the library gave, whether or not it could be copied.
    /// </summary>
    internal static byte[] Take(int status, IntPtr ptr, nuint len, Action<IntPtr, nuint> free)
    {
        byte[] bytes;
        try
        {
            bytes = len == 0 ? []
                : len <= (nuint)Array.MaxLength ? new ReadOnlySpan<byte>((void*)ptr, (int)len).ToArray()
                : throw new FormatException($"Arkiv's native library returned {len} bytes, more than an array holds");
        }
        finally
        {
            free(ptr, len);
        }
        return status == (int)ArkivStatus.Ok ? bytes : throw new ArkivNativeException((ArkivStatus)status, Encoding.UTF8.GetString(bytes));
    }

    public static byte[] Open(string genesisJson, string? directory)
    {
        byte[] genesis = Encoding.UTF8.GetBytes(genesisJson);
        byte[] dir = Encoding.UTF8.GetBytes(directory ?? string.Empty);
        fixed (byte* g = genesis)
        fixed (byte* d = dir)
        {
            try
            {
                CheckAbi();
                int status = arkiv_open(g, (nuint)genesis.Length, d, (nuint)dir.Length, out byte* ptr, out nuint len);
                return Take(status, ptr, len);
            }
            catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                string library = _libraryPath is { } path ? $"'{path}'" : $"the loader's search for {LibraryFileName}";
                throw new InvalidConfigurationException(
                    $"Arkiv is enabled, but its native library could not be loaded from {library}: {LoaderReason(exception)} Build src/native/arkiv-ffi first (for example with -p:BuildArkivNative=true), or set Arkiv.NativeLibrary to a usable library path.",
                    ExitCodes.ConflictingConfigurations);
            }
        }
    }

    /// <summary>The loader's account of why the library did not load.</summary>
    /// <remarks>
    /// On Linux the runtime leaves the loader's reason (<c>dlerror</c>) out of the first failed load in a process, which
    /// on a node is usually this one. For a <see cref="DllNotFoundException"/> over a resolved library the loader is
    /// asked once more, directly, and gives its reason; any other failure, or one of the runtime's own search, is
    /// reported as it came.
    /// </remarks>
    private static string LoaderReason(Exception exception)
    {
        if (exception is DllNotFoundException && _libraryPath is { } path)
        {
            try
            {
                NativeLibrary.Free(NativeLibrary.Load(path));
            }
            catch (DllNotFoundException again)
            {
                return again.Message.TrimEnd();
            }
        }
        return exception.Message.TrimEnd();
    }

    /// <summary>
    /// Refuses a loaded library that is not of <see cref="AbiVersion"/>. After the first successful check the loaded
    /// assembly does not check again.
    /// </summary>
    private static void CheckAbi()
    {
        if (_abiChecked) return;
        uint? actual;
        try
        {
            actual = arkiv_abi_version();
        }
        catch (EntryPointNotFoundException)
        {
            actual = null;
        }
        EnsureAbi(actual, _libraryPath ?? Library);
        _abiChecked = true;
    }

    /// <summary>
    /// Throws unless <paramref name="actual"/>, the version <paramref name="library"/> reports (null when it has no
    /// <c>arkiv_abi_version</c>, as libraries before versioning do not), is <see cref="AbiVersion"/>.
    /// </summary>
    internal static void EnsureAbi(uint? actual, string library)
    {
        if (actual == AbiVersion) return;
        string found = actual is { } version ? $"is of ABI version {version}" : "has no arkiv_abi_version export (it predates versioning)";
        throw new InvalidConfigurationException(
            $"Arkiv's native library '{library}' {found}, but this Nethermind needs ABI version {AbiVersion}. Build src/native/arkiv-ffi from this Nethermind's source (for example with -p:BuildArkivNative=true), or set Arkiv.NativeLibrary to a library built from it.",
            ExitCodes.ConflictingConfigurations);
    }

    public static byte[] Head(ulong handle)
    {
        int status = arkiv_head(handle, out byte* ptr, out nuint len);
        return Take(status, ptr, len);
    }

    public static byte[] ExecuteBlock(ulong handle, ReadOnlySpan<byte> blockRlp, ReadOnlySpan<byte> senders, ArkivApply apply)
    {
        fixed (byte* b = blockRlp)
        fixed (byte* s = senders)
        {
            int status = arkiv_execute_block(handle, b, (nuint)blockRlp.Length, s, (nuint)senders.Length, (int)apply, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>Commits a block held by <see cref="ExecuteBlock"/>; <see cref="ArkivStatus.NotOnHead"/> when it is not held over the head.</summary>
    public static void Adopt(ulong handle, ReadOnlySpan<byte> blockHash)
    {
        fixed (byte* h = blockHash)
        {
            int status = arkiv_adopt(handle, h, out byte* ptr, out nuint len);
            Take(status, ptr, len);
        }
    }

    /// <summary>An account at <paramref name="commit"/>, the store's head as the caller saw it.</summary>
    /// <remarks>
    /// This, <see cref="Call"/> and <see cref="Rpc"/> may run beside each other and beside an execution, an adoption or a
    /// build. They answer from exactly that commit or throw with <see cref="ArkivStatus.NotOnHead"/>.
    /// </remarks>
    public static byte[] Account(ulong handle, ulong commit, ReadOnlySpan<byte> address)
    {
        fixed (byte* a = address)
        {
            int status = arkiv_account(handle, commit, a, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <inheritdoc cref="Account" path="/remarks"/>
    public static byte[] Call(ulong handle, ulong commit, ReadOnlySpan<byte> requestJson)
    {
        fixed (byte* r = requestJson)
        {
            int status = arkiv_call(handle, commit, r, (nuint)requestJson.Length, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <inheritdoc cref="Account" path="/remarks"/>
    public static byte[] Rpc(ulong handle, ulong commit, string method, string parametersJson, ulong headNumber)
    {
        byte[] m = Encoding.UTF8.GetBytes(method);
        byte[] p = Encoding.UTF8.GetBytes(parametersJson);
        fixed (byte* mp = m)
        fixed (byte* pp = p)
        {
            int status = arkiv_rpc(handle, commit, mp, (nuint)m.Length, pp, (nuint)p.Length, headNumber, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Writes the state of the closed store in <paramref name="directory"/> to the new <paramref name="file"/>. Returns
    /// <c>commit (8 LE) | state root (32) | rows (8 LE) | bytes (8 LE)</c>.
    /// </summary>
    /// <param name="directory">Holds a copy of <c>mdbx.dat</c> that nothing else has open.</param>
    /// <param name="file">Must not exist.</param>
    /// <param name="control">
    /// Null, or two values that stay in place during the call, both accessed atomically: the caller sets the first to
    /// stop the work (<see cref="ArkivStatus.Cancelled"/>), and reads the rows done so far from the second.
    /// </param>
    public static byte[] ExportState(string directory, string file, long* control)
    {
        byte[] dir = Encoding.UTF8.GetBytes(directory);
        byte[] target = Encoding.UTF8.GetBytes(file);
        fixed (byte* d = dir)
        fixed (byte* f = target)
        {
            int status = arkiv_export_state(d, (nuint)dir.Length, f, (nuint)target.Length, control, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    /// <summary>
    /// Creates in <paramref name="directory"/>, missing or empty, the store of <paramref name="genesisJson"/> with the
    /// state in <paramref name="file"/>, accepted only when its computed root is <paramref name="stateRoot"/>. Returns
    /// <c>commit (8 LE)</c>, then every account: <c>address (20) | balance (32 BE) | nonce (8 LE)</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="ArkivStatus.BadInput"/> means the file is not that state. After any failure the directory does not open
    /// as a store, and the caller deletes it.
    /// </remarks>
    /// <param name="blockHash">The block that left the state; the store opens at it.</param>
    /// <param name="control"><inheritdoc cref="ExportState" path="/param[@name='control']"/></param>
    public static byte[] ImportState(string genesisJson, string file, string directory, ReadOnlySpan<byte> blockHash, ReadOnlySpan<byte> stateRoot, long* control)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(blockHash.Length, Hash256.Size);
        ArgumentOutOfRangeException.ThrowIfNotEqual(stateRoot.Length, Hash256.Size);
        byte[] genesis = Encoding.UTF8.GetBytes(genesisJson);
        byte[] source = Encoding.UTF8.GetBytes(file);
        byte[] dir = Encoding.UTF8.GetBytes(directory);
        fixed (byte* g = genesis)
        fixed (byte* f = source)
        fixed (byte* d = dir)
        fixed (byte* h = blockHash)
        fixed (byte* r = stateRoot)
        {
            int status = arkiv_import_state(g, (nuint)genesis.Length, f, (nuint)source.Length, d, (nuint)dir.Length, h, r, control, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    public static byte[] PurgeKeys(ulong handle, ulong block)
    {
        int status = arkiv_purge_keys(handle, block, out byte* ptr, out nuint len);
        return Take(status, ptr, len);
    }

    public static ulong BuildBegin(ulong handle, ReadOnlySpan<byte> headerRlp)
    {
        fixed (byte* h = headerRlp)
        {
            int status = arkiv_build_begin(handle, h, (nuint)headerRlp.Length, out byte* ptr, out nuint len);
            byte[] session = Take(status, ptr, len);
            return session.Length == sizeof(ulong)
                ? BinaryPrimitives.ReadUInt64LittleEndian(session)
                : throw new FormatException($"Arkiv's native library returned a build session of {session.Length} bytes, not {sizeof(ulong)}");
        }
    }

    /// <summary>
    /// Applies <paramref name="tx"/> from <paramref name="sender"/>, an address's 20 bytes: the native side reads
    /// exactly that many at the pointer, so any other length throws <see cref="ArgumentException"/> before the session
    /// is reached.
    /// </summary>
    public static byte[] BuildApply(ulong session, ReadOnlySpan<byte> tx, ReadOnlySpan<byte> sender)
    {
        if (sender.Length != Address.Size)
        {
            throw new ArgumentException($"A transaction sender is an address of {Address.Size} bytes, not {sender.Length}", nameof(sender));
        }
        fixed (byte* t = tx)
        fixed (byte* s = sender)
        {
            int status = arkiv_build_apply(session, t, (nuint)tx.Length, s, out byte* ptr, out nuint len);
            return Take(status, ptr, len);
        }
    }

    public static byte[] BuildFinish(ulong session)
    {
        int status = arkiv_build_finish(session, out byte* ptr, out nuint len);
        return Take(status, ptr, len);
    }
}
