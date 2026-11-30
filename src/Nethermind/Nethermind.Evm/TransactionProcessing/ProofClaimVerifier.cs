// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Specs;
using Nethermind.Core;
using Nethermind.Evm.Precompiles;

namespace Nethermind.Evm.TransactionProcessing;

/// <summary>EIP-8141 PROOF frame claims whose verifier is a precompile, which depend on no state.</summary>
public static class ProofClaimVerifier
{
    public static bool TryVerifyPrecompile(IPrecompile precompile, byte[] input, ulong gasLimit, IReleaseSpec spec, out string? error)
    {
        ulong cost = GasCostOf.WarmStateRead + precompile.BaseGasCost(spec) + precompile.DataGasCost(input, spec);
        if (cost > gasLimit)
        {
            error = "PROOF frame verifier out of gas";
            return false;
        }

        if (!precompile.Run(input, spec))
        {
            error = "PROOF frame claim does not hold";
            return false;
        }

        error = null;
        return true;
    }
}
