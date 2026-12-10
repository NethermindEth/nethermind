// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Evm.Tracing;

/// <summary>An account an EIP-8141 validation prefix relied on, with the code hash it held then.</summary>
/// <param name="Account">The account whose code could change (EIP-8298), or whose code decides what EIP-8151 ecRecover returns for it.</param>
/// <param name="CodeHash">The code hash the prefix ran against.</param>
/// <param name="InPaymasterFrame">Whether the prefix relied on it only in the pay frame of a paymaster other than tx.sender.</param>
/// <param name="Kind">Whether the prefix relied on the account's code hash or, as an ecRecover signer, only on its code class.</param>
public readonly record struct FrameTxCodeDependency(
    Address Account,
    ValueHash256 CodeHash,
    bool InPaymasterFrame = false,
    FrameTxCodeDependencyKind Kind = FrameTxCodeDependencyKind.CodeHash)
{
    public bool IsSigner => Kind != FrameTxCodeDependencyKind.CodeHash;
}

/// <summary>How an EIP-8141 validation prefix relied on an account's code.</summary>
public enum FrameTxCodeDependencyKind : byte
{
    /// <summary>On its exact code hash: an EIP-8298 target reachable through DELEGATECALL or CALLCODE.</summary>
    CodeHash,

    /// <summary>On its EIP-8151 code class, as the account ecRecover returned for a digest other than the transaction's canonical signature hash.</summary>
    Signer,

    /// <summary>On its EIP-8151 code class, as the account ecRecover returned for the transaction's canonical signature hash.</summary>
    CanonicalSigner,
}
