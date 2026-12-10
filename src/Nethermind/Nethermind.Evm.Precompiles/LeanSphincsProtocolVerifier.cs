// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 <c>LEANSPHINCS_VERIFIER</c> protocol verifier: succeeds when <c>proof</c> is a public key whose
/// Keccak-256 is <c>key</c>, followed by its leanSPHINCS signature of <c>msg || 0x00000000</c>.</summary>
/// <remarks>Input <c>key (32) || msg (32) || pk (36) || signature (5,646)</c>; any other input fails. The claim key is a
/// word, so it commits to the 36-byte public key by its hash, and the 32-byte message is padded to the scheme's 36. A
/// verifier without a verdict throws <see cref="NativeLeanBackendException"/>, a fault of the node rather than of the
/// claim.
/// <inheritdoc cref="FrameTxProofVerifier" path="/remarks"/></remarks>
/// <param name="verifier">Checks the signature; the managed verifier in a node and in the zkEVM guest.</param>
public sealed class LeanSphincsProtocolVerifier(ILeanSphincsVerifier verifier) : IPrecompile<LeanSphincsProtocolVerifier>
{
    // EIP8141-ISSUE: the spec fixes a 7,740-byte signature of leanVM's draft; this follows ethereum/lean-sphincs.
    private const int InputLength = TxFrame.ClaimLength + Eip8141Constants.LeanSphincsProofSize;

    private const int MessageSize = 36;

    private const int VerifiedInputCapacity = 1 << 12;

    public static LeanSphincsProtocolVerifier Instance { get; } = new(ManagedLeanSphincsVerifier.Instance);

    // Per instance, so a verdict is only ever reused with the verifier that reached it.
    private readonly VerifiedInputCache? _verified = ZkEvmFlag.IsActive ? null : new(VerifiedInputCapacity);

    public static Address Address => Eip8141Constants.LeanSphincsVerifierAddress;

    public string Name => "LEANSPHINCS_VERIFIER";

    /// <inheritdoc/>
    /// <remarks>No spec lists it, so no precompile cache reaches it. Not metered either: pool admission settles its
    /// claims around the meter, so a count would miss them.</remarks>
    public bool SupportsCaching => false;

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => Eip8141Constants.LeanSphincsVerifierGasCost;

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0UL;

    /// <inheritdoc/>
    /// <remarks>Every input of another length fails alike, so all of them share the empty key.</remarks>
    public ReadOnlyMemory<byte> NormalizeInput(ReadOnlyMemory<byte> inputData) =>
        inputData.Length == InputLength ? inputData : ReadOnlyMemory<byte>.Empty;

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
    {
        ReadOnlySpan<byte> input = inputData.Span;
        if (input.Length != InputLength) return Errors.Failed;

        ValueHash256 key = default;
        // Tested on the flag, not the null field, so the guest links none of the cache.
        if (!ZkEvmFlag.IsActive && _verified!.Contains(input, out key)) return Array.Empty<byte>();
        if (!Verify(verifier, input)) return Errors.Failed;

        if (!ZkEvmFlag.IsActive) _verified!.Add(in key);
        return Array.Empty<byte>();
    }

    private static bool Verify(ILeanSphincsVerifier verifier, ReadOnlySpan<byte> input)
    {
        ReadOnlySpan<byte> publicKey = input.Slice(TxFrame.ClaimLength, Eip8141Constants.LeanSphincsPublicKeySize);
        if (!ValueKeccak.Compute(publicKey).Bytes.SequenceEqual(input[..32])) return false;

        Span<byte> message = stackalloc byte[MessageSize];
        message.Clear();
        input[32..64].CopyTo(message);
        return verifier.Verify(publicKey, message, input[(TxFrame.ClaimLength + Eip8141Constants.LeanSphincsPublicKeySize)..]);
    }
}
