// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using System.Threading;

namespace Nethermind.JsonRpc.Modules.Eth.Query;

/// <summary>Block-aligned, paginated history queries (MIP-16).</summary>
/// <remarks>
/// Each response covers the blocks from <c>fromBlock</c> through <c>cursorBlock</c> in traversal order and holds every
/// matching object of those blocks; the next page starts after <c>cursorBlock</c>.
/// </remarks>
[RpcModule(ModuleType.Eth)]
public interface IQueryRpcModule : IRpcModule
{
    [JsonRpcMethod(Description = "Returns the block headers of a block range, one block-aligned page at a time.", IsImplemented = true, IsSharable = false)]
    ResultWrapper<QueryResponse> eth_queryBlocks(JsonElement request, CancellationToken cancellationToken = default);

    [JsonRpcMethod(Description = "Returns the transactions of a block range merged with their receipts, one block-aligned page at a time.", IsImplemented = true, IsSharable = false)]
    ResultWrapper<QueryResponse> eth_queryTransactions(JsonElement request, CancellationToken cancellationToken = default);

    [JsonRpcMethod(Description = "Returns the logs of a block range matching an eth_getLogs filter, one block-aligned page at a time.", IsImplemented = true, IsSharable = false)]
    ResultWrapper<QueryResponse> eth_queryLogs(JsonElement request, CancellationToken cancellationToken = default);

    [JsonRpcMethod(Description = "Returns the stored call frames of a block range, one block-aligned page at a time.", IsImplemented = true, IsSharable = false)]
    ResultWrapper<QueryResponse> eth_queryTraces(JsonElement request, CancellationToken cancellationToken = default);

    [JsonRpcMethod(Description = "Returns the stored call frames that move native value, one block-aligned page at a time.", IsImplemented = true, IsSharable = false)]
    ResultWrapper<QueryResponse> eth_queryTransfers(JsonElement request, CancellationToken cancellationToken = default);
}
