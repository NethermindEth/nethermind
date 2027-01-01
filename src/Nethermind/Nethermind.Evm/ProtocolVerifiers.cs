// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.State;

namespace Nethermind.Evm;

/// <summary>EIP-8141 protocol verifiers are claim-only: any message call to one halts exceptionally.</summary>
/// <remarks>A call to an account that delegates to one is not a call to it, and executes nothing, as for a precompile.</remarks>
internal static class ProtocolVerifiers
{
    /// <summary>Code that halts exceptionally on entry, run in place of whatever a called protocol verifier's account holds.</summary>
    private static readonly CodeInfo HaltingCode = new(new[] { (byte)Instruction.INVALID });

    /// <summary>Whether <paramref name="address"/> is a protocol verifier at <paramref name="spec"/>.</summary>
    public static bool IsActive(Address address, IReleaseSpec spec) =>
        address.CouldBePrecompile() && spec.IsEip8141Enabled && (Eip8141Constants.IsProtocolVerifier(address) || IsLeanPcs(address, spec));

    /// <summary>Whether <paramref name="address"/> is the leanPCS draft's <c>LEANPCS_VERIFIER</c> at <paramref name="spec"/>.</summary>
    /// <remarks>Kept out of <see cref="Eip8141Constants.ProtocolVerifierAddresses"/>: the pool skips the proof frames of those as
    /// already evaluated, and it does not evaluate this one.</remarks>
    public static bool IsLeanPcs(Address address, IReleaseSpec spec) =>
        spec.IsLeanPcsEnabled && address == LeanPcsConstants.VerifierAddress;

    /// <summary>The PIOP contract a leanPCS proof frame's key names; <c>false</c> for a key that no proof can satisfy.</summary>
    /// <remarks>The key is <c>piop || piop_key</c>, with a <c>piop_key</c> of 12, 32 or 40 bytes, and a precompile or a protocol
    /// verifier is no PIOP.</remarks>
    public static bool TryGetPiop(TxFrame frame, IReleaseSpec spec, [NotNullWhen(true)] out Address? piop)
    {
        ReadOnlySpan<byte> key = frame.GetProofKey();
        piop = key.Length is Address.Size + 12 or Address.Size + 32 or Address.Size + 40 ? new Address(key[..Address.Size]) : null;
        return piop is not null && !spec.IsPrecompile(piop) && !IsActive(piop, spec);
    }

    /// <summary>A direct call accesses the verifier account but never resolves its code or an EIP-7702 designation.</summary>
    public static CodeInfo GetHaltingCode(Address address, IWorldState worldState, out Address? delegation)
    {
        worldState.AddAccountRead(address);
        worldState.RecordAccountAccess(address);
        delegation = null;
        return HaltingCode;
    }
}
