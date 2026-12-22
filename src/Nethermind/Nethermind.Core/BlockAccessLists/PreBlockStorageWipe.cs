// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Core.BlockAccessLists;

/// <summary>How a transaction removed the storage of an account that held storage with a zero nonce and no code.</summary>
/// <remarks>
/// A block access list has no field for a storage removal, so execution reports it next to the list. Only an account of
/// that shape can lose storage it held before the block: EIP-6780 limits SELFDESTRUCT to accounts created in the same
/// transaction. EIP-8253 removes the shape.
/// </remarks>
public enum PreBlockStorageWipe : byte
{
    None = 0,

    /// <summary>A zero-value credit touched the account while it was empty, so EIP-161 removes it if it ends the transaction empty.</summary>
    Touched = 1,

    /// <summary>A contract creation landed on the account and cleared its storage.</summary>
    Created = 2,
}
