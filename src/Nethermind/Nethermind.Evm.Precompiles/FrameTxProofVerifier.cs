// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 direct evaluation of the proof frames whose verifier is a protocol verifier.</summary>
/// <remarks>A protocol verifier is claim-only, not a precompile: it implements <see cref="IPrecompile"/> only to be evaluated
/// natively by a proof frame, and any message call to its address halts. It is pure, so a claim holds iff the frame's gas
/// limit covers the warm access plus the verifier's gas and the verifier succeeds.</remarks>
public static class FrameTxProofVerifier
{
    /// <summary>The EIP-8141 protocol verifiers by address: the one list the node and its precompile provider build on.</summary>
    /// <remarks>A plain array scanned linearly, as it keeps the zkVM guest images small.</remarks>
    public static ReadOnlySpan<KeyValuePair<AddressAsKey, IProtocolVerifier>> ProtocolVerifiers => _protocolVerifiers;

    private static readonly KeyValuePair<AddressAsKey, IProtocolVerifier>[] _protocolVerifiers =
    [
        new(Secp256k1ProtocolVerifier.Address, Secp256k1ProtocolVerifier.Instance),
        new(LeanSphincsProtocolVerifier.Address, LeanSphincsProtocolVerifier.Instance),
    ];

    /// <summary>The protocol verifier at <paramref name="verifier"/>, or <see langword="null"/> when it names none.</summary>
    public static IProtocolVerifier? GetProtocolVerifier(Address verifier)
    {
        foreach (KeyValuePair<AddressAsKey, IProtocolVerifier> protocolVerifier in _protocolVerifiers)
        {
            if (protocolVerifier.Key.Value == verifier) return protocolVerifier.Value;
        }
        return null;
    }

    /// <summary>Evaluates, in frame order, the claims of <paramref name="tx"/>'s proof frames whose verifier is a protocol
    /// verifier, stopping at the first that does not hold.</summary>
    /// <remarks>Assumes <paramref name="tx"/> is well-formed. Other proof frames are left to execution.</remarks>
    /// <param name="preempt">Polled before every evaluation but the first.</param>
    /// <param name="preempted">Set when evaluation stopped early. No verdict was reached then, so the result is
    /// <see langword="false"/> and <paramref name="error"/> is <see langword="null"/>.</param>
    /// <param name="protocolVerifiers">Resolves a protocol verifier; <see cref="GetProtocolVerifier"/> by default.</param>
    /// <param name="heldClaims">Accepted claims keyed by <see cref="ClaimKey"/> with their verifier; gas is still checked every time.</param>
    /// <exception cref="Crypto.LeanBackendException">The leanSPHINCS verifier could not reach a verdict.</exception>
    public static bool VerifyProtocolVerifierClaims(Transaction tx, IReleaseSpec spec, Func<bool>? preempt, out bool preempted, out string? error,
        Func<Address, IProtocolVerifier?>? protocolVerifiers = null, LruKeyCache<ValueHash256>? heldClaims = null)
    {
        preempted = false;
        error = null;
        TxFrame[] frames = tx.Frames ?? [];
        Span<byte> sigHash = stackalloc byte[FrameTxSigHash.WideLength];
        int sigHashLength = 0;
        Span<byte> resolved = stackalloc byte[TxFrame.MaxClaimLength];
        int evaluated = 0;
        for (int i = 0; i < frames.Length && frames[i].IsProof; i++)
        {
            TxFrame frame = frames[i];
            Address verifier = frame.Target ?? tx.SenderAddress!;
            if ((protocolVerifiers ?? GetProtocolVerifier)(verifier) is not { } protocolVerifier) continue;

            ReadOnlySpan<byte> claim = frame.GetClaim();
            int keyEnd = TxFrame.ClaimHeaderLength + claim[0];
            if (frame.ProvesSigHash && sigHashLength < claim[1])
            {
                if (claim[1] == Hash256.Size)
                {
                    ValueHash256 hash = FrameTxSigHash.GetValue(tx);
                    hash.Bytes.CopyTo(sigHash);
                }
                else
                {
                    FrameTxSigHash.Compute(tx, sigHash);
                }

                sigHashLength = claim[1];
            }

            TxFrame.ResolveClaim(claim, sigHash, resolved);
            ReadOnlySpan<byte> key = resolved[TxFrame.ClaimHeaderLength..keyEnd];
            ReadOnlySpan<byte> msg = resolved[keyEnd..claim.Length];
            ref readonly ValueHash256 proofDigest = ref frame.ProofDigest.ValueHash256;
            bool coversGas = frame.ExecutionGasLimit >= RequiredGas(frame, protocolVerifier, spec);
            ValueHash256 claimKey = default;
            if (heldClaims is not null && coversGas && heldClaims.Get(claimKey = ClaimKey(verifier.Bytes, key, msg, in proofDigest))) continue;

            if (evaluated++ > 0 && preempt?.Invoke() == true)
            {
                preempted = true;
                return false;
            }

            if (!coversGas || !protocolVerifier.Verify(key, msg, frame.Proof.Span, in proofDigest, spec))
            {
                error = FrameTxValidation.ProofClaimDoesNotHold;
                return false;
            }

            heldClaims?.Set(claimKey);
        }

        return true;
    }

    /// <summary>The key a verdict on the claim <c>(key, msg)</c>, proved by the proof whose hash is
    /// <paramref name="proofDigest"/>, is cached under: <c>keccak256(verifier || k || m || key || msg || proofDigest)</c>.</summary>
    /// <remarks>Hashes the proof's digest rather than the proof, so a large proof is not hashed again per lookup. A cache
    /// private to one verifier passes an empty <paramref name="verifier"/>.</remarks>
    [SkipLocalsInit]
    internal static ValueHash256 ClaimKey(ReadOnlySpan<byte> verifier, ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, in ValueHash256 proofDigest)
    {
        Span<byte> preimage = stackalloc byte[Address.Size + TxFrame.MaxClaimLength + Hash256.Size];
        verifier.CopyTo(preimage);
        int length = verifier.Length;
        preimage[length++] = (byte)key.Length;
        preimage[length++] = (byte)msg.Length;
        key.CopyTo(preimage[length..]);
        length += key.Length;
        msg.CopyTo(preimage[length..]);
        length += msg.Length;
        proofDigest.Bytes.CopyTo(preimage[length..]);
        return ValueKeccak.Compute(preimage[..(length + Hash256.Size)]);
    }

    /// <summary>Runs <paramref name="verifier"/> on <c>k || m || key || msg || proof</c> as one input, the form
    /// <see cref="IPrecompile.Run"/> takes.</summary>
    internal static Result<byte[]> Run(IProtocolVerifier verifier, ReadOnlySpan<byte> input, IReleaseSpec spec)
    {
        if (!TxFrame.TryGetClaimLength(input, out int claimEnd)) return Errors.Failed;
        int keyEnd = TxFrame.ClaimHeaderLength + input[0];
        ReadOnlySpan<byte> proof = input[claimEnd..];
        ValueHash256 proofDigest = ValueKeccak.Compute(proof);
        return verifier.Verify(input[TxFrame.ClaimHeaderLength..keyEnd], input[keyEnd..claimEnd], proof, in proofDigest, spec) ? Array.Empty<byte>() : Errors.Failed;
    }

    /// <summary>The exact execution gas a protocol proof needs, including access to the verifier.</summary>
    public static ulong RequiredGas(TxFrame frame, IProtocolVerifier protocolVerifier, IReleaseSpec spec)
    {
        // Its gas does not depend on msg, so the unresolved data prices it.
        ulong access = spec.UseHotAndColdStorage ? Eip8038Constants.WarmAccess : 0;
        return access + protocolVerifier.BaseGasCost(spec) + protocolVerifier.DataGasCost(frame.Data, spec);
    }
}
