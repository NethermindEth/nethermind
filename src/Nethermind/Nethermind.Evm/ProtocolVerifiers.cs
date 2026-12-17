// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm;

/// <summary>EIP-8141 protocol verifiers are claim-only: any message call to one halts exceptionally.</summary>
/// <remarks>A call to an account that delegates to one is not a call to it, and executes nothing, as for a precompile.</remarks>
internal static class ProtocolVerifiers
{
    /// <summary>Code that halts exceptionally on entry, run in place of whatever a called protocol verifier's account holds.</summary>
    public static readonly CodeInfo HaltingCode = new(new[] { (byte)Instruction.INVALID });

    /// <summary>Whether <paramref name="address"/> is a protocol verifier at <paramref name="spec"/>.</summary>
    public static bool IsActive(Address address, IReleaseSpec spec) =>
        // The spec test precedes the lookup so a non-8141 call never initialises Eip8141Constants (its static hash needs Keccak).
        address.CouldBePrecompile() && spec.IsEip8141Enabled && Eip8141Constants.IsProtocolVerifier(address);
}
