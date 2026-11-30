// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Evm.Precompiles;

/// <summary>EIP-8141 direct evaluation of the proof frames whose verifier is a verifier precompile.</summary>
/// <remarks>Precompiles are pure, so such a claim depends on no state and evaluating the precompile is equivalent to
/// executing the frame: the frame pays its verifier's warm access and the precompile's gas from its limit, and the claim
/// holds if and only if both fit and the precompile succeeds.</remarks>
public static class FrameTxProofVerifier
{
    /// <summary>The verifier precompile at <paramref name="verifier"/>, or <see langword="null"/> when it names none.</summary>
    public static IPrecompile? GetVerifierPrecompile(Address verifier) =>
        verifier == Eip8141Constants.Secp256k1VerifierAddress ? Secp256k1VerifierPrecompile.Instance
        : verifier == Eip8141Constants.P256VerifierAddress ? P256VerifierPrecompile.Instance
        : verifier == Eip8141Constants.LeanSphincsVerifierAddress ? LeanSphincsVerifierPrecompile.Instance
        : null;

    /// <summary>Evaluates, in frame order, the claims of <paramref name="tx"/>'s proof frames whose verifier is a verifier
    /// precompile active at <paramref name="spec"/>, stopping at the first that does not hold.</summary>
    /// <remarks>Assumes <paramref name="tx"/> is well-formed. Other proof frames are left to execution.</remarks>
    /// <param name="preempt">Polled before every evaluation but the first, so a caller yielding to other work holds the
    /// CPU for at most one more verification.</param>
    /// <param name="preempted">Set when evaluation stopped early. No verdict was reached then, so the result is
    /// <see langword="false"/> and <paramref name="error"/> is <see langword="null"/>.</param>
    /// <param name="verifierPrecompiles">Resolves a verifier precompile; <see cref="GetVerifierPrecompile"/> by default.</param>
    /// <exception cref="Crypto.NativeLeanBackendException">The leanSPHINCS verifier could not reach a verdict.</exception>
    public static bool VerifyPrecompileClaims(Transaction tx, IReleaseSpec spec, Func<bool>? preempt, out bool preempted, out string? error,
        Func<Address, IPrecompile?>? verifierPrecompiles = null)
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
            if (!spec.IsPrecompile(verifier) || (verifierPrecompiles ?? GetVerifierPrecompile)(verifier) is not { } precompile) continue;

            if (evaluated++ > 0 && preempt?.Invoke() == true)
            {
                preempted = true;
                return false;
            }

            if (!Holds(frame, precompile, spec, ref sigHash, tx))
            {
                error = FrameTxValidation.ProofClaimDoesNotHold;
                return false;
            }
        }

        return true;
    }

    private static bool Holds(TxFrame frame, IPrecompile precompile, IReleaseSpec spec, ref ValueHash256? sigHash, Transaction tx)
    {
        ReadOnlyMemory<byte> input = frame.Data;
        if (frame.ProvesSigHash)
        {
            byte[] resolved = frame.Data.ToArray();
            (sigHash ??= FrameTxSigHash.ComputeValue(tx)).Bytes.CopyTo(resolved.AsSpan(Hash256.Size));
            input = resolved;
        }

        ulong access = spec.UseHotAndColdStorage ? Eip8038Constants.WarmAccess : 0;
        ulong gas = access + precompile.BaseGasCost(spec) + precompile.DataGasCost(input, spec);
        return gas <= frame.ExecutionGasLimit && precompile.Run(input, spec);
    }
}
