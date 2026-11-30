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

/// <summary>EIP-8141 <c>SECP256K1_VERIFIER</c>: <c>key || msg || v || r || s</c>, where <c>key</c> is the signer address left-padded to 32 bytes.</summary>
public sealed class Secp256k1VerifierPrecompile : IPrecompile<Secp256k1VerifierPrecompile>
{
    public const int InputLength = 129;

    private Secp256k1VerifierPrecompile() { }

    public static Secp256k1VerifierPrecompile Instance { get; } = new();

    public static Address Address { get; } = PrecompiledAddresses.Secp256k1Verifier;

    public string Name => "SECP256K1_VERIFIER";

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => 3000UL;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) =>
        Verify(inputData.Span) ? VerifiedWord : Errors.Failed;

    public static bool Verify(ReadOnlySpan<byte> input)
    {
        if (input.Length != InputLength) return false;

        byte v = input[64];
        UInt256 r = new(input.Slice(65, 32), isBigEndian: true);
        UInt256 s = new(input.Slice(97, 32), isBigEndian: true);
        if (v > 1 || r.IsZero || r >= SecP256k1Curve.N || s.IsZero || s > SecP256k1Curve.HalfN) return false;

        Span<byte> publicKey = stackalloc byte[65];
        if (!EthereumEcdsa.RecoverAddressRaw(input.Slice(65, 64), v, input.Slice(32, 32), publicKey)) return false;

        Span<byte> signer = stackalloc byte[32];
        ValueKeccak.Compute(publicKey[1..]).Bytes[12..].CopyTo(signer[12..]);
        return input[..32].SequenceEqual(signer);
    }

    private static byte[] VerifiedWord => [.. new byte[31], 1];
}

/// <summary>EIP-8141 <c>P256_VERIFIER</c>: <c>key || msg || r || s || qx || qy</c>, where <c>key</c> is <c>keccak256(qx || qy)[12:]</c> left-padded to 32 bytes.</summary>
public sealed class P256VerifierPrecompile : IPrecompile<P256VerifierPrecompile>
{
    public const int InputLength = 192;

    private P256VerifierPrecompile() { }

    public static P256VerifierPrecompile Instance { get; } = new();

    public static Address Address { get; } = PrecompiledAddresses.P256Verifier;

    public string Name => "P256_VERIFIER";

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => 6900UL;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) =>
        Verify(inputData) ? VerifiedWord : Errors.Failed;

    private static byte[] VerifiedWord => [.. new byte[31], 1];

    public static bool Verify(ReadOnlyMemory<byte> input)
    {
        if (input.Length != InputLength) return false;

        ReadOnlySpan<byte> span = input.Span;
        UInt256 r = new(span.Slice(64, 32), isBigEndian: true);
        UInt256 s = new(span.Slice(96, 32), isBigEndian: true);
        if (r.IsZero || r >= SecP256r1Curve.N || s.IsZero || s > SecP256r1Curve.HalfN) return false;

        Span<byte> keyAddress = stackalloc byte[32];
        ValueKeccak.Compute(span.Slice(128, 64)).Bytes[12..].CopyTo(keyAddress[12..]);
        return span[..32].SequenceEqual(keyAddress) && SecP256r1.VerifySignature(input[32..]);
    }
}

/// <summary>EIP-8141 <c>LEANSPHINCS_VERIFIER</c>: charges its gas and fails every input, since no leanSPHINCS verification is implemented.</summary>
public sealed class LeanSphincsVerifierPrecompile : IPrecompile<LeanSphincsVerifierPrecompile>
{
    public const int InputLength = 7804;

    private LeanSphincsVerifierPrecompile() { }

    public static LeanSphincsVerifierPrecompile Instance { get; } = new();

    public static Address Address { get; } = PrecompiledAddresses.LeanSphincsVerifier;

    public string Name => "LEANSPHINCS_VERIFIER";

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => 13200UL;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => Errors.Failed;
}
