// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Specs;

namespace Nethermind.Core;

public static class Eip7928Constants
{
    // Max buffer lengths for RLP decoding

    // max number of slots changed / read in one account
    public const int MaxSlots = 1_000_000;

    // max number of accounts accessed per block
    public const int MaxAccounts = 1_000_000;

    // max code size in bytes
    public const int MaxCodeSize = 1_000_000;

    /// <summary>
    /// Gas cost per BAL item for size limit. bal_items <= block_gas_limit / ItemCost.
    /// </summary>
    public const ulong ItemCost = 2000;

    /// <summary>
    /// The block access list item limit: <paramref name="gasLimit"/> / <see cref="ItemCost"/>, plus
    /// <see cref="Eip8483Constants.BalSystemItems"/> once EIP-8483 is active.
    /// </summary>
    public static ulong MaxItems(ulong gasLimit, IReleaseSpec spec) => MaxItems(gasLimit, spec.IsEip8483Enabled);

    /// <summary>
    /// The block access list item limit: <paramref name="gasLimit"/> / <see cref="ItemCost"/>, plus
    /// <see cref="Eip8483Constants.BalSystemItems"/> when <paramref name="systemItemAllowance"/> is set.
    /// </summary>
    public static ulong MaxItems(ulong gasLimit, bool systemItemAllowance) =>
        gasLimit / ItemCost + (systemItemAllowance ? Eip8483Constants.BalSystemItems : 0);

    /// <summary>Whether <paramref name="itemCount"/> exceeds <paramref name="maxItems"/>.</summary>
    public static bool ExceedsMaxItems(long itemCount, ulong maxItems) =>
        itemCount > 0 && (ulong)itemCount > maxItems;
}
