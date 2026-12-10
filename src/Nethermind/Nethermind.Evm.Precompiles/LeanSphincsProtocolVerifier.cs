// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 <c>LEANSPHINCS_VERIFIER</c> protocol verifier: succeeds when <c>proof</c> is a leanSPHINCS public
/// key whose Keccak-256 hash is <c>key</c>, followed by its signature of <c>msg || 0x00000000</c>.</summary>
/// <remarks>Input <c>key (32) || msg (32) || public key (36) || signature</c>; any other input fails. A verifier without a verdict throws
/// <see cref="LeanBackendException"/>, a fault of the node rather than of the claim.
/// <inheritdoc cref="FrameTxProofVerifier" path="/remarks"/></remarks>
/// <param name="verifier">Checks the signature; the managed verifier in a node and in the zkEVM guest.</param>
public sealed class LeanSphincsProtocolVerifier(ILeanSphincsVerifier verifier) : IPrecompile<LeanSphincsProtocolVerifier>, IProtocolVerifier
{
    // EIP8141-ISSUE: the spec's 32-byte key and msg predate leanSPHINCS's 36-byte ones: key = keccak256(pk), msg gets four
    // zero bytes, and the gas is that hash plus one verify, 830 permutations x 25.5, rounded up to a multiple of 100.
    private const int ProofLength = Eip8141Constants.LeanSphincsPublicKeySize + Eip8141Constants.LeanSphincsSignatureSize;
    private const int InputLength = TxFrame.ClaimLength + ProofLength;

    private const int VerifiedInputCapacity = 1 << 12;

    public static LeanSphincsProtocolVerifier Instance { get; } = new(ManagedLeanSphincsVerifier.Instance);

    // Per instance, so a verdict is only ever reused with the verifier that reached it.
    private readonly AssociativeKeyCache<ValueHash256>? _verified = ZkEvmFlag.IsActive ? null : new(VerifiedInputCapacity);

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

    public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) =>
        FrameTxProofVerifier.Run(this, inputData.Span, releaseSpec);

    /// <inheritdoc/>
    [SkipLocalsInit]
    public bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof, in ValueHash256 proofDigest, IReleaseSpec spec)
    {
        if (key.Length != Hash256.Size || msg.Length != Hash256.Size || proof.Length != ProofLength) return false;

        ValueHash256 claimKey = default;
        // Tested on the flag, not the null field, so the guest links none of the cache.
        if (!ZkEvmFlag.IsActive)
        {
            claimKey = FrameTxProofVerifier.ClaimKey(default, key, msg, in proofDigest);
            if (_verified!.Get(in claimKey)) return true;
        }

        ReadOnlySpan<byte> publicKey = proof[..Eip8141Constants.LeanSphincsPublicKeySize];
        if (!ValueKeccak.Compute(publicKey).Bytes.SequenceEqual(key)) return false;

        Span<byte> message = stackalloc byte[Eip8141Constants.LeanSphincsMessageSize];
        msg.CopyTo(message);
        message[Hash256.Size..].Clear();
        if (!verifier.Verify(publicKey, message, proof[Eip8141Constants.LeanSphincsPublicKeySize..])) return false;

        if (!ZkEvmFlag.IsActive) _verified!.Set(in claimKey);
        return true;
    }
}
