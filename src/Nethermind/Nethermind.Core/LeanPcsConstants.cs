// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Core;

/// <summary>
/// Constants of the leanPCS draft, whose frame data is <c>k || m || piop || piop_key || msg || statement || transcript</c>.
/// https://github.com/leanEthereum/leanPCS/blob/main/eip-draft_leanPCS.md
/// </summary>
public static class LeanPcsConstants
{
    /// <summary><c>LEANPCS_VERIFIER</c>. PLACEHOLDER: the draft still marks the address TBD.</summary>
    public static readonly Address VerifierAddress = new("0x00000000000000000000000000000000000081a4");

    /// <summary>The length of a statement, the hash of the PCS claims the block's aggregate has to prove.</summary>
    public const int StatementLength = 40;
}
