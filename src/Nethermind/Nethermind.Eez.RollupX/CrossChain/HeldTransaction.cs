// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Eez.CrossChain;

/// <summary>The chain a held transaction was submitted to: L1 for inbound calls into L2, L2 for outbound calls into L1.</summary>
public enum CrossChainDirection
{
    Inbound,
    Outbound,
}

/// <summary>
/// A cross-chain transaction held between submission and Sync-slot composition. Its sender and direction key a nonce
/// chain the pool keeps contiguous; the fees only decide whether a replacement at the same nonce is accepted.
/// </summary>
/// <param name="Raw">The signed EIP-2718 envelope, handed to simulation verbatim.</param>
/// <param name="Hash">The keccak of <paramref name="Raw"/>.</param>
/// <param name="MaxFeePerGas">The declared fee cap; the gas price of a legacy or EIP-2930 transaction.</param>
/// <param name="PriorityFeePerGas">The declared tip; the gas price of a legacy or EIP-2930 transaction.</param>
/// <remarks>rX:crates/eez-composer/src/held_pool.rs:38.</remarks>
internal sealed record HeldTransaction(
    byte[] Raw,
    Hash256 Hash,
    Address Sender,
    ulong Nonce,
    CrossChainDirection Direction,
    UInt256 MaxFeePerGas,
    UInt256 PriorityFeePerGas)
{
    /// <summary>Failed settlement episodes so far.</summary>
    public int Attempts { get; init; }

    /// <summary>Target slots whose block was built without this transaction's bundle, counted apart from <see cref="Attempts"/>.</summary>
    public int ExcludedSlots { get; init; }

    public bool SameChain(Address sender, CrossChainDirection direction) => Sender == sender && Direction == direction;
}
