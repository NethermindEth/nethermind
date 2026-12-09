// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Serialization.Ssz.Merkleization;

namespace Nethermind.Evm.Precompiles;

public partial class Sha256Precompile : IPrecompile<Sha256Precompile>
{
    public static Address Address { get; } = Address.FromNumber(2);

    /// <summary>The longest input hashed without a GC transition: about half a microsecond of hashing with SHA instructions.</summary>
    private const int NoTransitionMaxLength = 1024;

    /// <summary>Whether blst hashes with the CPU's SHA instructions, which bounds the time of a call without a GC transition.</summary>
    /// <remarks>On x64 this reads the CPUID bit (leaf 7, EBX bit 29) that blst reads to pick its SHA-NI code, and only when the CPU has leaf 7, as blst checks.</remarks>
    private static readonly bool HasShaInstructions =
        System.Runtime.Intrinsics.Arm.Sha256.IsSupported
        || (X86Base.IsSupported && X86Base.CpuId(0, 0).Eax >= 7 && (X86Base.CpuId(7, 0).Ebx & (1 << 29)) != 0);

    public partial Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec _)
    {
        byte[] output = new byte[SHA256.HashSizeInBytes];
        ReadOnlySpan<byte> input = inputData.Span;
        if (!ThreadSha256.TryHashDataArm(input, output))
            HashWithBlst(input, output);

        return output;
    }

    private static unsafe void HashWithBlst(ReadOnlySpan<byte> input, byte[] output)
    {
        // blst_sha256 reads input.Length bytes from source and writes SHA256.HashSizeInBytes bytes to destination.
        fixed (byte* source = input)
        fixed (byte* destination = output)
        {
            if (HasShaInstructions && input.Length <= NoTransitionMaxLength)
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, nuint, void>)Blst.Sha256)(destination, source, (nuint)input.Length);
            else
                ((delegate* unmanaged<byte*, byte*, nuint, void>)Blst.Sha256)(destination, source, (nuint)input.Length);
        }
    }

    /// <remarks>
    /// A nested class, so blst loads on the first hash, where a load failure ends the process with a message, and not
    /// when <see cref="Sha256Precompile"/> is first referenced.
    /// </remarks>
    private static class Blst
    {
        /// <summary><c>blst_sha256(out, msg, len)</c>, which the managed wrapper does not bind; resolved from the library it loads.</summary>
        /// <remarks>
        /// blst hashes with the CPU's SHA instructions and has no per-call setup, where <see cref="SHA256"/> goes through the
        /// platform's crypto library at a fixed cost of a few hundred nanoseconds a call.
        /// </remarks>
        public static readonly unsafe void* Sha256 =
            (void*)NativeLibrary.GetExport(NativeLibrary.Load("blst", typeof(Bls).Assembly, null), "blst_sha256");
    }
}
