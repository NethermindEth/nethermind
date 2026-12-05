// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Serialization.Ssz.Merkleization;

namespace Nethermind.Evm.Precompiles;

public partial class Sha256Precompile : IPrecompile<Sha256Precompile>
{
    public static Address Address { get; } = Address.FromNumber(2);

    /// <summary>The longest input hashed without a GC transition: about half a microsecond of hashing.</summary>
    private const int NoTransitionMaxLength = 1024;

    /// <summary><c>blst_sha256(out, msg, len)</c>, which the managed wrapper does not bind; resolved from the library it loads.</summary>
    /// <remarks>
    /// blst hashes with the CPU's SHA instructions and has no per-call setup, where <see cref="SHA256"/> goes through the
    /// platform's crypto library at a fixed cost of a few hundred nanoseconds a call.
    /// </remarks>
    private static readonly unsafe void* BlstSha256 =
        (void*)NativeLibrary.GetExport(NativeLibrary.Load("blst", typeof(Bls).Assembly, null), "blst_sha256");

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
        fixed (byte* source = input)
        fixed (byte* destination = output)
        {
            if (input.Length <= NoTransitionMaxLength)
                ((delegate* unmanaged[SuppressGCTransition]<byte*, byte*, nuint, void>)BlstSha256)(destination, source, (nuint)input.Length);
            else
                ((delegate* unmanaged<byte*, byte*, nuint, void>)BlstSha256)(destination, source, (nuint)input.Length);
        }
    }
}
