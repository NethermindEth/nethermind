// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Extensions;
using Nethermind.Int256;

namespace Nethermind.Core;

/// <summary>
/// Constants of EIP-8141 frame transactions.
/// https://eips.ethereum.org/EIPS/eip-8141
/// </summary>
public static class Eip8141Constants
{
    public const int MaxFrames = 64;
    public const long IntrinsicGasCost = 9_000;
    public const long PerFrameGasCost = 475;
    public const ulong FloorGasPerByte = 64;
    public const ulong ProofFloorGasPerByte = 48;
    public const ulong Secp256k1VerifierGasCost = 3_000;
    public const ulong LeanSphincsVerifierGasCost = 23_500;
    public const int Secp256k1ProofLength = 65;
    public const int LeanSphincsPublicKeySize = 40;
    public const int LeanSphincsMessageSize = 40;
    public const int LeanSphincsSignatureSize = 6_772;
    public const int ExpiryDataLength = 8;

    /// <summary><c>SET_DELEGATE_SELECTOR</c>: the selector of <c>setDelegate(address)</c>, which the default code of a
    /// <c>SENDER</c> frame to the sender itself answers with the EIP-7851 set-delegate operation.</summary>
    public const uint SetDelegateSelector = 0xca5eb5e1;

    /// <summary><c>SET_DELEGATE_DATA_LENGTH</c>: the selector followed by the raw 20-byte delegate, not ABI-encoded.</summary>
    public const int SetDelegateDataLength = 4 + 20;

    /// <summary><c>SET_KEY_SELECTOR</c>: the first four bytes of <c>keccak256("setKey(address,bytes)")</c>, which the default code
    /// of a <c>SENDER</c> frame to the sender itself answers with the set-key operation.</summary>
    public const uint SetKeySelector = 0x327ef592;

    /// <summary>The shortest set-key <c>frame.data</c>: the selector, the 20-byte verifier and a 32-byte key.</summary>
    public const int SetKeyMinDataLength = 4 + 20 + MinAccountKeyLength;

    /// <summary>The longest set-key <c>frame.data</c>: the selector, the 20-byte verifier and a 64-byte key.</summary>
    public const int SetKeyMaxDataLength = 4 + 20 + MaxAccountKeyLength;

    /// <summary><c>VOUCH_SELECTOR</c>: the first four bytes of <c>keccak256("vouch(bytes32,bytes32)")</c>, which the default code
    /// of a <c>SENDER</c> frame to the sender itself answers with the vouch operation.</summary>
    public const uint VouchSelector = 0x0b35b183;

    /// <summary><c>VOUCH_DATA_LENGTH</c>: the selector followed by the 32-byte key and the 32-byte value.</summary>
    public const int VouchDataLength = 4 + 32 + 32;

    public const int MinAccountKeyLength = 32;
    public const int MaxAccountKeyLength = 64;

    /// <summary>The longest key whose <c>verifier || k || key</c> fits the two words at <see cref="KeySlot"/>; a longer one takes three.</summary>
    public const int MaxTwoWordAccountKeyLength = 43;

    /// <summary>The words a key of <see cref="MaxAccountKeyLength"/> bytes takes from <see cref="KeySlot"/> on.</summary>
    public const int AccountKeyMaxWords = 3;

    /// <summary><c>KEY_SLOT</c>: the ERC-7201 location of the namespace <c>eip8141.key</c>, where a keyed account stores its key.</summary>
    public static readonly UInt256 KeySlot = new(Bytes.FromHexString("0x4cf110af0614b7abfdf5bfd60516d2af6541bc1d8bea938b4179b8d8c495c500"), isBigEndian: true);

    // Shared validation-work floor, not the node's configurable headroom or a block-validity limit.
    public const ulong MaxVerifyGas = 300_000;

    /// <summary>
    /// <c>MAX_PENDING_TXS_USING_NON_CANONICAL_PAYMASTER</c>: the public-mempool cap on the pending frame
    /// transactions one non-canonical paymaster may sponsor.
    /// </summary>
    public const int MaxPendingTxsUsingNonCanonicalPaymaster = 1;

    public static readonly Address EntryPointAddress = new("0x00000000000000000000000000000000000000aa");
    // EIP8141-ISSUE: the spec marks the two protocol verifier addresses provisional. These placeholders sit in the
    // EIP-1352 precompile range, outside the active precompiles and the 0x0100-0x01ff range EIP-7587 reserves for RIPs.
    public static readonly Address Secp256k1VerifierAddress = new("0x00000000000000000000000000000000000081a1");
    public static readonly Address LeanSphincsVerifierAddress = new("0x00000000000000000000000000000000000081a3");

    /// <summary>The addresses of the EIP-8141 protocol verifiers.</summary>
    /// <remarks>Layers below <c>Nethermind.Evm.Precompiles</c> cannot see its verifier registry, so they recognise a
    /// verifier by this list; a test pins it to the registry's keys.</remarks>
    public static ReadOnlySpan<Address> ProtocolVerifierAddresses => _protocolVerifierAddresses;

    private static readonly Address[] _protocolVerifierAddresses = [Secp256k1VerifierAddress, LeanSphincsVerifierAddress];

    /// <summary>Whether <paramref name="address"/> is one of the EIP-8141 protocol verifiers.</summary>
    /// <remarks>A protocol verifier is claim-only, not a precompile: only a proof frame evaluates it, and any other
    /// message call to it halts.</remarks>
    public static bool IsProtocolVerifier(Address address)
    {
        // Every verifier sits in the precompile range, so the shape test spares the CALL hot path the comparisons.
        if (!address.CouldBePrecompile()) return false;

        foreach (Address verifier in _protocolVerifierAddresses)
        {
            if (verifier == address) return true;
        }
        return false;
    }

    /// <summary>Whether a proof frame's proof is floor-priced at <see cref="ProofFloorGasPerByte"/>: its target is a
    /// protocol verifier EIP-8141 itself defines. An EIP that adds a verifier specifies its own rate.</summary>
    public static bool IsProofFloorPriced(TxFrame frame) =>
        frame.IsProof && (frame.Target == Secp256k1VerifierAddress || frame.Target == LeanSphincsVerifierAddress);

    public static readonly Address ExpiryVerifierAddress = new("0x81413f0cF12e9b6a49B1D0439E081c577D57FfFf");

    /// <summary><c>DEFAULT_ACCOUNT</c>: an account delegated here runs the default code, which has no code of its own.</summary>
    public static readonly Address DefaultAccountAddress = new("0x0000000000000000000000000000000000008141");

    /// <summary>Whether <paramref name="code"/> is a delegation indicator of either form to <see cref="DefaultAccountAddress"/>,
    /// so that a non-proof frame to the account runs the default code.</summary>
    public static bool IsDelegatedToDefaultAccount(ReadOnlySpan<byte> code) =>
        Eip7851Constants.IsAnyDelegatedCode(code)
        && code[Eip7702Constants.DelegationHeaderLength..].SequenceEqual(DefaultAccountAddress.Bytes);

    /// <summary>The expiry-verifier runtime code that the EIP-8141 deployment transaction creates at <see cref="ExpiryVerifierAddress"/>.</summary>
    public static readonly byte[] ExpiryVerifierCode = Bytes.FromHexString("0x60083614600a575f5ffd5b5f3560c01c4211601657005b5f5ffd");

    /// <summary>Execution gas a well-formed expiry frame must budget to run: its predeploy target's cold account
    /// access plus what <see cref="ExpiryVerifierCode"/> itself draws on the path that does not revert.</summary>
    /// <remarks>Fixed because every input is: the code is a predeploy and the calldata length is structural. Cold
    /// access is the worst case, a pre-warmed target only costing less. Whether the deadline has passed is a
    /// separate question, and a reverting expiry frame invalidates the transaction whatever it budgeted.
    /// Pinned by <c>Execute_ExpiryFrameAtItsExactCost_IsTheBoundary</c>.</remarks>
    public const ulong ExpiryFrameExecutionGas = Eip8038Constants.ColdAccountAccess + ExpiryVerifierCodeGas;

    private const ulong ExpiryVerifierCodeGas = 51;
}
