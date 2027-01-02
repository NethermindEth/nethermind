// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Extensions;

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

    // Shared validation-work floor, not the node's configurable headroom or a block-validity limit.
    public const ulong MaxVerifyGas = 100_000;

    /// <summary>
    /// <c>MAX_PENDING_TXS_USING_NON_CANONICAL_PAYMASTER</c>: the cap on the pending frame transactions one
    /// non-canonical paymaster may sponsor.
    /// </summary>
    /// <remarks>ethereum/EIPs#12991 removed paymasters and this cap from the EIP-8141 public mempool; the pool still
    /// applies it when <c>TxPool.FrameTxPaymastersEnabled</c> admits sponsored frame transactions.</remarks>
    public const int MaxPendingTxsUsingNonCanonicalPaymaster = 1;

    public static readonly Address EntryPointAddress = new("0x00000000000000000000000000000000000000aa");
    public static readonly Address Eip7997FactoryAddress = new("0x4e59b44847b379578588920cA78FbF26c0B4956C");

    /// <summary>The EIP-7997 runtime code a deploy frame requires at <see cref="Eip7997FactoryAddress"/>.</summary>
    public static readonly byte[] Eip7997FactoryCode = Bytes.FromHexString("0x7fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffe03601600081602082378035828234f58015156039578182fd5b8082525050506014600cf3");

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
    public static bool IsProofFloorPriced(TxFrame frame, Address? sender)
    {
        Address? target = frame.Target ?? sender;
        return frame.IsProof && (target == Secp256k1VerifierAddress || target == LeanSphincsVerifierAddress);
    }

    public static readonly Address ExpiryVerifierAddress = new("0x81413f0cF12e9b6a49B1D0439E081c577D57FfFf");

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
