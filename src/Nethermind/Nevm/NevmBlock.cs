// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nevm;

/// <summary>The block environment that <see cref="NevmEngine"/> executes transactions in.</summary>
public sealed record NevmBlock
{
    /// <summary>The block number returned by <c>NUMBER</c>; defaults to 1.</summary>
    public ulong Number { get; init; } = 1;

    /// <summary>The block timestamp in seconds since the Unix epoch, returned by <c>TIMESTAMP</c>; defaults to 1.</summary>
    public ulong Timestamp { get; init; } = 1;

    /// <summary>The block gas limit returned by <c>GASLIMIT</c>, which caps a transaction's gas limit; defaults to 60,000,000.</summary>
    public ulong GasLimit { get; init; } = 60_000_000;

    /// <summary>The EIP-1559 base fee per gas in wei, returned by <c>BASEFEE</c>; defaults to zero.</summary>
    public UInt256 BaseFee { get; init; }

    /// <summary>The value returned by <c>PREVRANDAO</c> (<c>DIFFICULTY</c> before the merge); defaults to zero.</summary>
    public Hash256 PrevRandao { get; init; } = Keccak.Zero;

    /// <summary>The fee recipient returned by <c>COINBASE</c>; defaults to the zero address.</summary>
    public Address Coinbase { get; init; } = Address.Zero;

    /// <summary>The EIP-4844 base fee per blob gas in wei, returned by <c>BLOBBASEFEE</c> and charged to blob transactions; defaults to 1.</summary>
    public UInt256 BlobBaseFee { get; init; } = UInt256.One;

    /// <summary>The beacon chain slot returned by <c>SLOTNUM</c> under EIP-7843; defaults to zero.</summary>
    public ulong SlotNumber { get; init; }
}
