// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Text.Json;
using Nethermind.Core;

namespace Nethermind.Facade.Eth;

/// <summary>
/// Supplies chain-specific JSON-RPC fields that a block derives from its header, such as a sub-second timestamp.
/// </summary>
/// <remarks>
/// Core writes the fields as given and knows nothing of their names or meaning; a chain plugin replaces the default
/// <see cref="NullRpcBlockFieldsProvider"/> to add them. The header may belong to a side-chain, removed, or pending block, so
/// the fields must come from that block rather than from whichever block is canonical at its height. It is called from
/// block-tree event handlers and parallel log scans, so implementations must be thread-safe, cheap, and must not throw.
/// </remarks>
public interface IRpcBlockFieldsProvider
{
    /// <returns>The fields to add for the block, or <see langword="null"/> to add none.</returns>
    RpcBlockFields? GetFields(BlockHeader header);
}

/// <summary>The extra JSON-RPC fields of one block, shared by every response object built for it.</summary>
/// <param name="Block">Fields written on the block and its header.</param>
/// <param name="Contents">Fields written on the block's transactions and logs.</param>
/// <remarks>Responses share the dictionaries, so they must not change once the provider returns them.</remarks>
public sealed record RpcBlockFields(IDictionary<string, JsonElement>? Block, IDictionary<string, JsonElement>? Contents);

/// <summary>Provides no extra fields.</summary>
public sealed class NullRpcBlockFieldsProvider : IRpcBlockFieldsProvider
{
    public static NullRpcBlockFieldsProvider Instance { get; } = new();

    private NullRpcBlockFieldsProvider() { }

    public RpcBlockFields? GetFields(BlockHeader header) => null;
}
