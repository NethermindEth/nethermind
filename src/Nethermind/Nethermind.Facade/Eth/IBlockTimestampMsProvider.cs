// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Facade.Eth;

/// <summary>
/// Supplies a block's timestamp in milliseconds for JSON-RPC responses, where blocks and headers report it as
/// <c>timestampMs</c> and included transactions and logs as <c>blockTimestampMs</c>.
/// </summary>
/// <remarks>
/// Chains whose blocks are shorter than a second replace the default <see cref="NullBlockTimestampMsProvider"/> to
/// report the sub-second part. The header may belong to a side-chain, removed, or pending block, so the value must come
/// from that block rather than from whichever block is canonical at its height. It is called from block-tree event
/// handlers and parallel log scans, so implementations must be thread-safe, cheap, and must not throw.
/// </remarks>
public interface IBlockTimestampMsProvider
{
    /// <returns>The timestamp of the block in milliseconds, or <see langword="null"/> to omit the fields.</returns>
    ulong? GetTimestampMs(BlockHeader header);
}

/// <summary>Provides no millisecond timestamps, so responses omit the fields.</summary>
public sealed class NullBlockTimestampMsProvider : IBlockTimestampMsProvider
{
    public static NullBlockTimestampMsProvider Instance { get; } = new();

    private NullBlockTimestampMsProvider() { }

    public ulong? GetTimestampMs(BlockHeader header) => null;
}
