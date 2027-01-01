// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Facade;

/// <summary>The outcome of a simulated bundle of signed transactions.</summary>
/// <param name="CoinbaseDiff">What the block's fee recipient gained over the whole bundle, zero when it lost.</param>
public sealed record BundleSimulation(UInt256 CoinbaseDiff, IReadOnlyList<BundledTransactionResult> Results);

/// <param name="GasPrice">What the fee recipient earns per gas, which excludes the base fee.</param>
/// <param name="CoinbaseDiff">What the block's fee recipient gained in the transaction, zero when it lost.</param>
/// <param name="Error">Why the transaction failed, or <c>null</c> when it succeeded.</param>
public sealed record BundledTransactionResult(Transaction Transaction, ulong GasUsed, UInt256 GasPrice, UInt256 CoinbaseDiff, byte[] Output, string? Error);
