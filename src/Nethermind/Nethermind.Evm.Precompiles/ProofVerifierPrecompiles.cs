// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Int256;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 <c>SECP256K1_VERIFIER</c>: <c>msg || v || r || s</c> to the signer address left-padded to 32 bytes.</summary>
public sealed class Secp256k1VerifierPrecompile : IPrecompile<Secp256k1VerifierPrecompile>
{
    public const int InputLength = 97;

    private Secp256k1VerifierPrecompile() { }

    public static Secp256k1VerifierPrecompile Instance { get; } = new();

    public static Address Address { get; } = PrecompiledAddresses.Secp256k1Verifier;

    public string Name => "SECP256K1_VERIFIER";

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => 2800UL;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => Verify(inputData.Span);

    public static byte[] Verify(ReadOnlySpan<byte> input)
    {
        if (input.Length != InputLength) return [];

        byte v = input[32];
        UInt256 r = new(input.Slice(33, 32), isBigEndian: true);
        UInt256 s = new(input.Slice(65, 32), isBigEndian: true);
        if (v > 1 || r.IsZero || r >= SecP256k1Curve.N || s.IsZero || s > SecP256k1Curve.HalfN) return [];

        Span<byte> publicKey = stackalloc byte[65];
        if (!EthereumEcdsa.RecoverAddressRaw(input.Slice(33, 64), v, input[..32], publicKey)) return [];

        byte[] result = new byte[32];
        ValueHash256 hash = ValueKeccak.Compute(publicKey[1..]);
        hash.Bytes[12..].CopyTo(result.AsSpan(12));
        return result;
    }
}

/// <summary>EIP-8141 <c>P256_VERIFIER</c>: <c>msg || r || s || qx || qy</c> to <c>keccak256(qx || qy)[12:]</c> left-padded to 32 bytes.</summary>
public sealed class P256VerifierPrecompile : IPrecompile<P256VerifierPrecompile>
{
    public const int InputLength = 160;

    private P256VerifierPrecompile() { }

    public static P256VerifierPrecompile Instance { get; } = new();

    public static Address Address { get; } = PrecompiledAddresses.P256Verifier;

    public string Name => "P256_VERIFIER";

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => 6700UL;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => Verify(inputData);

    public static byte[] Verify(ReadOnlyMemory<byte> input)
    {
        if (input.Length != InputLength) return [];

        ReadOnlySpan<byte> span = input.Span;
        UInt256 r = new(span.Slice(32, 32), isBigEndian: true);
        UInt256 s = new(span.Slice(64, 32), isBigEndian: true);
        if (r.IsZero || r >= SecP256r1Curve.N || s.IsZero || s > SecP256r1Curve.HalfN) return [];
        if (!SecP256r1.VerifySignature(input)) return [];

        byte[] result = new byte[32];
        ValueHash256 hash = ValueKeccak.Compute(span.Slice(96, 64));
        hash.Bytes[12..].CopyTo(result.AsSpan(12));
        return result;
    }
}

/// <summary>EIP-8141 <c>LEANSPHINCS_VERIFIER</c>, prototype stub: charges its gas and returns empty output for every input.</summary>
public sealed class LeanSphincsVerifierPrecompile : IPrecompile<LeanSphincsVerifierPrecompile>
{
    public const int InputLength = 7804;

    private LeanSphincsVerifierPrecompile() { }

    public static LeanSphincsVerifierPrecompile Instance { get; } = new();

    public static Address Address { get; } = PrecompiledAddresses.LeanSphincsVerifier;

    public string Name => "LEANSPHINCS_VERIFIER";

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => 12600UL;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => Array.Empty<byte>();
}
