// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;

namespace Nethermind.Evm.Precompiles;

/// <summary>An EIP-8141 protocol verifier, which a proof frame evaluates natively on its claim.</summary>
/// <remarks><see cref="IPrecompile.Run"/> takes the claim as one input, <c>key || msg || proof</c>, and reaches the verdict
/// <see cref="Verify"/> does on its parts.</remarks>
public interface IProtocolVerifier : IPrecompile
{
    /// <summary>Whether <paramref name="proof"/> proves the claim <c>(key, msg)</c>.</summary>
    /// <remarks>Parts of the wrong length fail the claim.</remarks>
    /// <param name="key">The claim's <c>key</c>.</param>
    /// <param name="msg">The claim's resolved <c>msg</c>: the canonical signature hash in place of a zero one.</param>
    /// <param name="proof">The proof frame's <c>proof</c>.</param>
    /// <param name="proofDigest">The Keccak-256 hash of <paramref name="proof"/>, so a verdict cache need not hash it again.</param>
    /// <param name="spec">The release spec the claim is evaluated under.</param>
    bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof, in ValueHash256 proofDigest, IReleaseSpec spec);
}
