// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 <c>LEANSPHINCS_VERIFIER</c>: succeeds with the word 1 when <c>proof</c> is a leanSPHINCS signature
/// of <c>msg</c> under the public key <c>key</c>.</summary>
/// <remarks>Input <c>key (32) || msg (32) || signature</c>. Any other input fails, consuming all gas given. A verifier
/// that cannot reach a verdict throws <see cref="NativeLeanBackendException"/>, a fault of the node rather than of the
/// call.</remarks>
/// <param name="verifier">Checks the signature; the native Lean backend in a node.</param>
public sealed class LeanSphincsVerifierPrecompile(ILeanSphincsVerifier verifier) : IPrecompile<LeanSphincsVerifierPrecompile>
{
    // EIP8141-ISSUE: the spec fixes a 7,740-byte signature; the native backend uses leanVM's parameters, which agree.
    private const int InputLength = 2 * 32 + Eip8141Constants.LeanSphincsSignatureSize;

    /// <remarks>The zkEVM guest links no native backend, so there every leanSPHINCS claim is a node fault.</remarks>
    public static LeanSphincsVerifierPrecompile Instance { get; } =
        new(ZkEvmFlag.IsActive ? GuestLeanSphincsVerifier.Instance : NativeLeanSphincsVerifier.Instance);

    public static Address Address => Eip8141Constants.LeanSphincsVerifierAddress;

    public string Name => "LEANSPHINCS_VERIFIER";

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => Eip8141Constants.LeanSphincsVerifierGasCost;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    /// <inheritdoc/>
    /// <remarks>Every input of another length fails alike, so all of them share the empty key.</remarks>
    public ReadOnlyMemory<byte> NormalizeInput(ReadOnlyMemory<byte> inputData) =>
        inputData.Length == InputLength ? inputData : ReadOnlyMemory<byte>.Empty;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
    {
        ReadOnlySpan<byte> input = inputData.Span;
        return input.Length == InputLength && verifier.Verify(new ValueHash256(input[..32]), new ValueHash256(input[32..64]), input[64..])
            ? FrameTxVerifierResult.Success
            : Errors.Failed;
    }

    private sealed class GuestLeanSphincsVerifier : ILeanSphincsVerifier
    {
        public static readonly GuestLeanSphincsVerifier Instance = new();

        public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature) =>
            throw new NativeLeanBackendException("leanSPHINCS verification is not available in the zkEVM guest.");
    }
}
