// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.Precompiles;
using Nethermind.Specs;
using Nethermind.Specs.Forks;

namespace Nevm;

/// <summary>The chain configuration of a <see cref="NevmEngine"/>, fixed when it is created.</summary>
public sealed record NevmOptions
{
    /// <summary>The chain id returned by <c>CHAINID</c>; defaults to 1 (Ethereum mainnet).</summary>
    public ulong ChainId { get; init; } = 1;

    /// <summary>The fork whose rules apply; defaults to the latest fork active on Ethereum mainnet.</summary>
    /// <remarks>Use a fork from <c>Nethermind.Specs.Forks</c>, such as <c>Cancun.Instance</c>, or <see cref="GetFork"/>.</remarks>
    public IReleaseSpec Spec { get; init; } = Fork.GetLatest();

    /// <summary>The number of analysed contracts the engine keeps, keyed by code hash; defaults to 1,024.</summary>
    public int CodeCacheSize { get; init; } = 1_024;

    /// <summary>Returns the hash of a block by number for <c>BLOCKHASH</c>, or <c>null</c> when it is unknown.</summary>
    /// <remarks>
    /// Called only for the 256 blocks before <see cref="NevmBlock.Number"/>; other numbers, and every number when this
    /// is <c>null</c>, read as zero. Forks with EIP-7709 serve <c>BLOCKHASH</c> from the EIP-2935 history contract
    /// in the state instead.
    /// </remarks>
    public Func<ulong, Hash256?>? BlockhashCallback { get; init; }

    /// <summary>Precompiles to add to those of <see cref="Spec"/>, replacing any at the same address.</summary>
    /// <remarks>An address must have its first 16 bytes zero, as every Ethereum precompile does.</remarks>
    public IReadOnlyDictionary<Address, IPrecompile>? ExtraPrecompiles { get; init; }

    /// <summary>Whether <see cref="NevmEngine.Transact"/> rejects a transaction that a node would reject as malformed; defaults to <c>true</c>.</summary>
    /// <remarks>
    /// The node's stateless transaction rules run before execution: chain id, signature form, fee fields, blob fields, the
    /// EIP-7825 gas limit cap, intrinsic gas and the like. An unsigned transaction skips the signature rule, and one
    /// without a chain id is taken to be for <see cref="ChainId"/>. <see cref="NevmEngine.Call"/> never runs them.
    /// </remarks>
    public bool ValidateTransactions { get; init; } = true;

    /// <summary>Gets a fork by its name, such as <c>Cancun</c> or <c>Prague</c>.</summary>
    /// <exception cref="NotSupportedException">The name is not a known fork.</exception>
    public static IReleaseSpec GetFork(string name) => SpecNameParser.Parse(name);
}
