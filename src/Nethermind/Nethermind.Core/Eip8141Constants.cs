// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;

namespace Nethermind.Core;

/// <summary>
/// Constants of EIP-8141 frame transactions.
/// https://eips.ethereum.org/EIPS/eip-8141
/// </summary>
public static class Eip8141Constants
{
    public const int MaxFrames = 64;
    public const long IntrinsicGasCost = 12_000;
    public const long PerFrameGasCost = 475;
    public const ulong FloorGasPerByte = 64;
    public const ulong Secp256k1VerifierGasCost = 3_000;
    public const ulong P256VerifierGasCost = 6_900;
    public const ulong LeanSphincsVerifierGasCost = 21_200;
    public const int Secp256k1ProofLength = 65;
    public const int P256ProofLength = 128;
    public const int LeanSphincsPublicKeySize = 36;
    public const int LeanSphincsMessageSize = 36;
    public const int LeanSphincsSignatureSize = 5_646;
    public const int ExpiryDataLength = 8;

    /// <summary><c>SET_DELEGATE_SELECTOR</c>: the selector of <c>setDelegate(address)</c>, which the default code of a
    /// <c>SENDER</c> frame to the sender itself answers with the EIP-7851 set-delegate operation.</summary>
    public const uint SetDelegateSelector = 0xca5eb5e1;

    /// <summary><c>SET_DELEGATE_DATA_LENGTH</c>: the selector followed by the 20-byte delegate, not ABI-encoded.</summary>
    public const int SetDelegateDataLength = 4 + 20;

    // Shared validation-work floor, not the node's configurable headroom or a block-validity limit.
    public const ulong MaxVerifyGas = 100_000;

    /// <summary>
    /// <c>MAX_PENDING_TXS_USING_NON_CANONICAL_PAYMASTER</c>: the public-mempool cap on the pending frame
    /// transactions one non-canonical paymaster may sponsor.
    /// </summary>
    public const int MaxPendingTxsUsingNonCanonicalPaymaster = 1;

    public static readonly Address EntryPointAddress = new("0x00000000000000000000000000000000000000aa");
    // EIP8141-ISSUE: the spec leaves the three protocol verifier addresses TBD. These placeholders sit in the
    // EIP-1352 precompile range, outside the active precompiles and the 0x0100-0x01ff range EIP-7587 reserves for RIPs.
    public static readonly Address Secp256k1VerifierAddress = new("0x00000000000000000000000000000000000081a1");
    public static readonly Address P256VerifierAddress = new("0x00000000000000000000000000000000000081a2");
    public static readonly Address LeanSphincsVerifierAddress = new("0x00000000000000000000000000000000000081a3");

    /// <summary>Whether <paramref name="address"/> is one of the EIP-8141 protocol verifiers.</summary>
    /// <remarks>A protocol verifier is claim-only, not a precompile: only a proof frame evaluates it, and any other
    /// message call to it halts.</remarks>
    public static bool IsProtocolVerifier(Address address) =>
        address == Secp256k1VerifierAddress || address == P256VerifierAddress || address == LeanSphincsVerifierAddress;

    public static readonly Address ExpiryVerifierAddress = new("0x81413f0cF12e9b6a49B1D0439E081c577D57FfFf");

    /// <summary>The expiry-verifier runtime code that the EIP-8141 deployment transaction creates at <see cref="ExpiryVerifierAddress"/>.</summary>
    public static readonly byte[] ExpiryVerifierCode = Bytes.FromHexString("0x60083614600a575f5ffd5b5f3560c01c4211601657005b5f5ffd");

    /// <summary>Keccak-256 of <see cref="ExpiryVerifierCode"/>.</summary>
    // 0x073bd5d901c353367a8bd156f5c32573ced30df9143b5060e807ce86809c3698
    public static readonly ValueHash256 ExpiryVerifierCodeHash = new((ReadOnlySpan<byte>)[0x07, 0x3b, 0xd5, 0xd9, 0x01, 0xc3, 0x53, 0x36, 0x7a, 0x8b, 0xd1, 0x56, 0xf5, 0xc3, 0x25, 0x73, 0xce, 0xd3, 0x0d, 0xf9, 0x14, 0x3b, 0x50, 0x60, 0xe8, 0x07, 0xce, 0x86, 0x80, 0x9c, 0x36, 0x98]);

    /// <summary>Execution gas a well-formed expiry frame must budget to run: its predeploy target's cold account
    /// access plus what <see cref="ExpiryVerifierCode"/> itself draws on the path that does not revert.</summary>
    /// <remarks>Fixed because every input is: the code is a predeploy and the calldata length is structural. Cold
    /// access is the worst case, a pre-warmed target only costing less. Whether the deadline has passed is a
    /// separate question, and a reverting expiry frame invalidates the transaction whatever it budgeted.
    /// Pinned by <c>Execute_ExpiryFrameAtItsExactCost_IsTheBoundary</c>.</remarks>
    public const ulong ExpiryFrameExecutionGas = Eip8038Constants.ColdAccountAccess + ExpiryVerifierCodeGas;

    private const ulong ExpiryVerifierCodeGas = 51;
}
