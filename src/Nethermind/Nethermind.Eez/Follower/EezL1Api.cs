// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Data;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Eez.Posting;
using Nethermind.JsonRpc.Client;
using Nethermind.Serialization.Json;

namespace Nethermind.Eez.Follower;

/// <summary>Reads L1 over JSON-RPC.</summary>
/// <remarks>Does not own <paramref name="rpcClient"/>; the plugin manages its lifetime.</remarks>
public sealed class EezL1Api(IJsonRpcClient rpcClient) : IEezL1Api, IEezL1TraceApi
{
    public Task<ulong?> GetChainId(CancellationToken token) => rpcClient.Post<ulong?>("eth_chainId").WaitAsync(token);

    public Task<EezL1Block?> GetBlockByNumber(ulong number, CancellationToken token) =>
        rpcClient.Post<EezL1Block?>("eth_getBlockByNumber", number.ToHexString(true), false).WaitAsync(token);

    public Task<EezL1Block?> GetLatestBlock(CancellationToken token) => rpcClient.Post<EezL1Block?>("eth_getBlockByNumber", "latest", false).WaitAsync(token);

    public Task<EezL1Block?> GetFinalizedBlock(CancellationToken token) => rpcClient.Post<EezL1Block?>("eth_getBlockByNumber", "finalized", false).WaitAsync(token);

    public Task<EezL1Log[]?> GetLogs(Address address, Hash256 topic0, Hash256? topic1, ulong fromBlock, ulong toBlock, CancellationToken token) =>
        rpcClient.Post<EezL1Log[]?>("eth_getLogs", new
        {
            address,
            topics = topic1 is null ? new[] { topic0 } : [topic0, topic1],
            fromBlock = fromBlock.ToHexString(true),
            toBlock = toBlock.ToHexString(true),
        }).WaitAsync(token);

    public Task<EezL1Transaction?> GetTransactionByBlockHashAndIndex(Hash256 blockHash, ulong index, CancellationToken token) =>
        rpcClient.Post<EezL1Transaction?>("eth_getTransactionByBlockHashAndIndex", blockHash, index.ToHexString(true)).WaitAsync(token);

    public Task<byte[]?> Call(Address to, byte[] data, CancellationToken token) =>
        rpcClient.Post<byte[]?>("eth_call", new { to, data }, "latest").WaitAsync(token);

    public Task<byte[]?> Call(Address to, byte[] data, Hash256 block, CancellationToken token) =>
        rpcClient.Post<byte[]?>("eth_call", new { to, data }, new { blockHash = block, requireCanonical = true }).WaitAsync(token);

    public Task<EezL1Block?> GetBlockByHash(Hash256 blockHash, CancellationToken token) =>
        rpcClient.Post<EezL1Block?>("eth_getBlockByHash", blockHash, false).WaitAsync(token);

    public async Task<RpcAnswer<EezL1TransactionTrace[]>> TraceBlockByHash(Hash256 blockHash, CancellationToken token)
    {
        const string method = "debug_traceBlockByHash";
        string response = await rpcClient.Post(method, blockHash, new { tracer = "callTracer", tracerConfig = new { onlyTopCall = false, withLog = true }, timeout = "1m" }).WaitAsync(token)
            ?? throw new DataException($"{method} returned nothing.");
        JsonRpcResponse<EezL1TransactionTrace[]> answer;
        try
        {
            answer = JsonSerializer.Deserialize<JsonRpcResponse<EezL1TransactionTrace[]>>(response, EthereumJsonSerializer.JsonOptions)
                ?? throw new DataException($"{method} returned no JSON-RPC response.");
        }
        catch (JsonException e)
        {
            throw new DataException($"{method} returned what does not decode: {e.Message}", e);
        }

        return answer.Error is { } error ? new RpcAnswer<EezL1TransactionTrace[]>(null, error.Code, error.Message) : new RpcAnswer<EezL1TransactionTrace[]>(answer.Result, null, null);
    }
}
