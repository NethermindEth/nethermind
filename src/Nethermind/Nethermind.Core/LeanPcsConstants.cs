// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Core;

/// <summary>
/// Constants and frame layout of the leanPCS draft.
/// https://github.com/leanEthereum/leanPCS/blob/main/eip-draft_leanPCS.md
/// </summary>
public static class LeanPcsConstants
{
    /// <summary><c>LEANPCS_VERIFIER</c>. PLACEHOLDER: the draft still marks the address TBD.</summary>
    public static readonly Address VerifierAddress = new("0x00000000000000000000000000000000000081a4");

    /// <summary>The length of a statement, the hash of the PCS claims the block's aggregate has to prove.</summary>
    public const int StatementLength = 40;

    /// <summary>Whether <paramref name="frame"/>'s claim key is <c>piop || piop_key</c>, with a <c>piop_key</c> of 12, 32 or 40 bytes.</summary>
    public static bool HasWellFormedKey(TxFrame frame) =>
        frame.GetProofKey().Length is Address.Size + 12 or Address.Size + 32 or Address.Size + 40;

    /// <summary>Whether <paramref name="frame"/>'s data is <c>k || m || piop || piop_key || msg || statement || transcript</c>.</summary>
    public static bool IsWellFormed(TxFrame frame) => HasWellFormedKey(frame) && frame.Proof.Length >= StatementLength;

    /// <summary>The PIOP contract a well-formed frame's key starts with.</summary>
    public static Address GetPiop(TxFrame frame) => new(frame.GetProofKey()[..Address.Size]);
}
