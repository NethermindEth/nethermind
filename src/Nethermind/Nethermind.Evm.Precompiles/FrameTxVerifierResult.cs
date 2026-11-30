// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm.Precompiles;

/// <summary>The output of an EIP-8141 verifier precompile that accepts its proof.</summary>
internal static class FrameTxVerifierResult
{
    /// <summary>The word 1, which tells a successful verification from a call to an account without code.</summary>
    /// <remarks>A fresh array per call: a precompile result must not share a buffer a caller may write.</remarks>
    public static byte[] Success
    {
        get
        {
            byte[] word = new byte[32];
            word[31] = 1;
            return word;
        }
    }
}
