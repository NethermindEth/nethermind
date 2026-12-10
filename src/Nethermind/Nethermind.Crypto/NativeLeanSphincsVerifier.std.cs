// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using Ethereum.PostQuantum;
using Nethermind.Core;

namespace Nethermind.Crypto;

/// <summary>Checks leanSPHINCS signatures with leanVM's native backend from the <c>Ethereum.LeanPq</c> package.</summary>
/// <remarks>A missing library, a protocol mismatch or a native fault throws <see cref="NativeLeanBackendException"/> instead of
/// returning a verdict: reporting it as a rejection would mark a valid block invalid.</remarks>
public sealed class NativeLeanSphincsVerifier : ILeanSphincsVerifier
{
    private const uint ExpectedProtocolVersion = 6;

    public static readonly NativeLeanSphincsVerifier Instance = new(ProbeBackend);

    private readonly Func<uint> _protocolVersion;
    private volatile bool _available;
    // A failed load is not cached by the runtime, and probing for the library again costs about a millisecond per call.
    private Exception? _fault;

    /// <param name="protocolVersion">Reads the backend's protocol version, loading its library on first use.</param>
    internal NativeLeanSphincsVerifier(Func<uint> protocolVersion) => _protocolVersion = protocolVersion;

    /// <inheritdoc/>
    public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != Eip8141Constants.LeanSphincsPublicKeySize || message.Length != Eip8141Constants.LeanSphincsMessageSize
            || signature.Length != Eip8141Constants.LeanSphincsSignatureSize) return false;
        EnsureAvailable();
        try
        {
            return LeanPq.SphincsVerify(publicKey, message, signature);
        }
        // An invalid signature is a false verdict; LeanPqException is left for a contained native panic.
        catch (Exception e) when (e is LeanPqException or EntryPointNotFoundException)
        {
            throw new NativeLeanBackendException($"leanVM's leanSPHINCS verifier faulted: {e.Message}", e);
        }
    }

    /// <remarks>leanVM's x64 build requires AVX2 and PCLMULQDQ; without them its native code could fault the process instead of returning.</remarks>
    private static uint ProbeBackend() =>
        CpuLacksBackendFeatures()
            ? throw new PlatformNotSupportedException("leanVM's native backend needs AVX2 and PCLMULQDQ on x64.")
            : LeanPq.ProtocolVersion;

    /// <remarks>Reads CPUID rather than <c>Avx2.IsSupported</c>, which follows the runtime's own intrinsic settings and not
    /// what the native library can execute. With x86 intrinsics disabled the CPU cannot be queried, so the backend is trusted.
    /// OSXSAVE stands in for the OS enabling AVX state, since .NET exposes no XGETBV to read XCR0.</remarks>
    private static bool CpuLacksBackendFeatures()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !X86Base.IsSupported) return false;
        const int PclmulqdqEcxBit = 1 << 1;
        const int OsxsaveEcxBit = 1 << 27;
        const int Avx2EbxBit = 1 << 5;
        // Above the highest basic leaf, CPUID returns that leaf's data, not leaf 7's.
        if (X86Base.CpuId(0, 0).Eax < 7) return true;
        int features = X86Base.CpuId(1, 0).Ecx;
        int extendedFeatures = X86Base.CpuId(7, 0).Ebx;
        return (features & PclmulqdqEcxBit) == 0 || (features & OsxsaveEcxBit) == 0 || (extendedFeatures & Avx2EbxBit) == 0;
    }

    private void EnsureAvailable()
    {
        if (_available) return;
        Exception? fault = Volatile.Read(ref _fault);
        if (fault is null)
        {
            try
            {
                uint version = _protocolVersion();
                if (version == ExpectedProtocolVersion)
                {
                    _available = true;
                    return;
                }

                fault = new NotSupportedException($"leanVM protocol version {version}, expected {ExpectedProtocolVersion}.");
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or PlatformNotSupportedException)
            {
                fault = e;
            }

            Volatile.Write(ref _fault, fault);
        }

        throw new NativeLeanBackendException("leanSPHINCS verification requires leanVM's native backend from the Ethereum.LeanPq package.", fault);
    }
}
