// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Crypto;

/// <summary>Checks leanSPHINCS signatures with the pinned native Lean backend from the <c>Nethermind.Crypto.Lean</c> package.</summary>
/// <remarks>A native fault, ABI mismatch or missing library throws <see cref="NativeLeanBackendException"/> instead of returning a verdict: reporting it as a rejection
/// would mark a valid block invalid.</remarks>
// Pinned spans remain valid for each call, and the native side bounds every buffer by the lengths passed.
public sealed unsafe partial class NativeLeanSphincsVerifier : ILeanSphincsVerifier
{
    private const string Library = "nethermind_lean";
    private const uint ExpectedAbiVersion = 24;
    private const int WitnessBytes = ValueHash256.MemorySize + Eip8141Constants.LeanSphincsSignatureSize;

    public static readonly NativeLeanSphincsVerifier Instance = new();

    // A failed load is not cached by the runtime, and probing for the library again costs about a millisecond per call.
    private static Exception? _loadFailure;

    private NativeLeanSphincsVerifier() { }

    /// <inheritdoc/>
    /// <remarks>The native backend takes the public key ahead of the signature as one witness.</remarks>
    public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != Eip8141Constants.LeanSphincsSignatureSize) return false;
        Span<byte> witness = stackalloc byte[WitnessBytes];
        publicKey.Bytes.CopyTo(witness);
        signature.CopyTo(witness[ValueHash256.MemorySize..]);
        if (Volatile.Read(ref _loadFailure) is { } loadFailure) throw Unavailable(loadFailure);
        try
        {
            fixed (byte* d = message.Bytes)
            fixed (byte* v = publicKey.Bytes)
            fixed (byte* w = witness)
                return Verdict(nlean_abi_version() != ExpectedAbiVersion ? -1 : nlean_verify_leansphincs(d, v, w, (nuint)witness.Length));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Volatile.Write(ref _loadFailure, e);
            throw Unavailable(e);
        }
    }

    private static NativeLeanBackendException Unavailable(Exception loadFailure) =>
        new("leanSPHINCS verification requires the native Lean backend from the Nethermind.Crypto.Lean package, for linux-x64 or linux-arm64.", loadFailure);

    private static bool Verdict(int result) => result switch
    {
        1 => true,
        0 => false,
        _ when nlean_abi_version() != ExpectedAbiVersion => throw new NativeLeanBackendException("Native Lean verifier has an incompatible ABI"),
        _ => throw new NativeLeanBackendException($"Native Lean verifier panicked: {LastPanic()}")
    };

    /// <summary>The calling thread's last contained native panic message.</summary>
    private static string LastPanic()
    {
        Span<byte> message = stackalloc byte[512];
        nuint length;
        fixed (byte* p = message)
            length = nlean_last_error(p, (nuint)message.Length);
        return Encoding.UTF8.GetString(message[..(int)Math.Min(length, (nuint)message.Length)]);
    }

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial uint nlean_abi_version();
    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int nlean_verify_leansphincs(byte* dataHash, byte* vk, byte* witness, nuint witnessLen);
    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nuint nlean_last_error(byte* message, nuint messageLen);
}
