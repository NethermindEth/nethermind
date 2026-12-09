// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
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
    public static ReadOnlySpan<KeyValuePair<AddressAsKey, IPrecompile>> ProtocolVerifiers => _protocolVerifiers;

    private static readonly KeyValuePair<AddressAsKey, IPrecompile>[] _protocolVerifiers =
    [
        new(Secp256k1ProtocolVerifier.Address, Secp256k1ProtocolVerifier.Instance),
        new(P256ProtocolVerifier.Address, P256ProtocolVerifier.Instance),
        new(LeanSphincsProtocolVerifier.Address, LeanSphincsProtocolVerifier.Instance),
    ];

    /// <summary>The protocol verifier at <paramref name="verifier"/>, or <see langword="null"/> when it names none.</summary>
    public static IPrecompile? GetProtocolVerifier(Address verifier)
    {
        foreach (KeyValuePair<AddressAsKey, IPrecompile> protocolVerifier in _protocolVerifiers)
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
    /// <param name="heldClaims">Accepted proofs keyed by verifier and resolved input; gas is still checked every time.</param>
    /// <exception cref="Crypto.NativeLeanBackendException">The leanSPHINCS verifier could not reach a verdict.</exception>
    public static bool VerifyProtocolVerifierClaims(Transaction tx, IReleaseSpec spec, Func<bool>? preempt, out bool preempted, out string? error,
        Func<Address, IPrecompile?>? protocolVerifiers = null, LruKeyCache<ValueHash256>? heldClaims = null)
    {
        preempted = false;
        error = null;
        TxFrame[] frames = tx.Frames ?? [];
        ValueHash256? sigHash = null;
        int evaluated = 0;
        for (int i = 0; i < frames.Length && frames[i].IsProof; i++)
        {
            TxFrame frame = frames[i];
            // EIP-8288: only a verified aggregate proves a stripped frame, whose proof bytes are gone.
            if (!ZkEvmFlag.IsActive && frame.IsProofStripped)
            {
                if (frame.IsProofAggregated) continue;
                error = FrameTxValidation.ProofClaimDoesNotHold;
                return false;
            }

            Address verifier = frame.Target ?? tx.SenderAddress!;
            if ((protocolVerifiers ?? GetProtocolVerifier)(verifier) is not { } protocolVerifier) continue;

            // verifier || resolved input: the held-claim key's preimage, its tail the verifier's input.
            using ArrayPoolSpan<byte> preimage = ResolveClaim(frame, verifier, ref sigHash, tx);
            ReadOnlyMemory<byte> input = preimage.AsReadOnlyMemory()[Address.Size..];
            ValueHash256 claimKey = default;
            if (heldClaims is not null && CoversGas(frame, protocolVerifier, spec, input) && heldClaims.Get(claimKey = ValueKeccak.Compute(preimage))) continue;

            if (evaluated++ > 0 && preempt?.Invoke() == true)
            {
                preempted = true;
                return false;
            }

            if (!Holds(frame, protocolVerifier, spec, input))
            {
                error = FrameTxValidation.ProofClaimDoesNotHold;
                return false;
            }

            heldClaims?.Set(claimKey);
        }

        return true;
    }

    private static ArrayPoolSpan<byte> ResolveClaim(TxFrame frame, Address verifier, ref ValueHash256? sigHash, Transaction tx)
    {
        ArrayPoolSpan<byte> preimage = new(Address.Size + frame.Data.Length);
        Span<byte> span = preimage;
        verifier.Bytes.CopyTo(span);
        frame.Data.Span.CopyTo(span[Address.Size..]);
        if (frame.ProvesSigHash) (sigHash ??= FrameTxSigHash.ComputeValue(tx)).Bytes.CopyTo(span[(Address.Size + Hash256.Size)..]);
        return preimage;
    }

    private static bool Holds(TxFrame frame, IPrecompile protocolVerifier, IReleaseSpec spec, ReadOnlyMemory<byte> input) =>
        CoversGas(frame, protocolVerifier, spec, input) && protocolVerifier.Run(input, spec);

    private static bool CoversGas(TxFrame frame, IPrecompile protocolVerifier, IReleaseSpec spec, ReadOnlyMemory<byte> input)
    {
        ulong access = spec.UseHotAndColdStorage ? Eip8038Constants.WarmAccess : 0;
        return access + protocolVerifier.BaseGasCost(spec) + protocolVerifier.DataGasCost(input, spec) <= frame.ExecutionGasLimit;
    }
}
