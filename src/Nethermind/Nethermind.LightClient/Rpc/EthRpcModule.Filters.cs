// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using RpcTransport = Nethermind.JsonRpc.Modules.RpcEndpoint;

namespace Nethermind.LightClient.Rpc;

internal sealed partial class EthRpcModule
{
    private const int LogQueryLimit = 8;
    private static readonly SemaphoreSlim ActiveLogQueries = new(LogQueryLimit, LogQueryLimit);

    public Task<ResultWrapper<UInt256>> eth_newFilter(JsonElement filter) =>
        Execute((rpc, _) => Task.FromResult(rpc.Filters.Install(RpcBackend.ParseLogQuery(filter))));

    public Task<ResultWrapper<UInt256>> eth_newBlockFilter() =>
        Execute(static (rpc, _) => Task.FromResult(rpc.Filters.Install()));

    public Task<ResultWrapper<UInt256>> eth_newPendingTransactionFilter() =>
        Execute(static (rpc, _) => Task.FromResult(rpc.Filters.Install(pending: true)));

    public Task<ResultWrapper<SerializedJson>> eth_getFilterChanges(UInt256 filterId)
    {
        bool webSocket = JsonRpcContext.Current?.RpcEndpoint == RpcTransport.Ws;
        return Execute((rpc, token) => rpc.Filters.PollAsync(filterId, rpc, token, webSocket), static response => response);
    }

    public Task<ResultWrapper<SerializedJson>> eth_getFilterLogs(UInt256 filterId) =>
        ExecuteLogQuery((rpc, token) => rpc.GetLogsAsync(rpc.Filters.GetLogQuery(filterId), token));

    public Task<ResultWrapper<bool>> eth_uninstallFilter(UInt256 filterId) =>
        Execute((rpc, _) => Task.FromResult(rpc.Filters.Uninstall(filterId)));

    private Task<ResultWrapper<SerializedJson>> ExecuteLogQuery(Func<RpcBackend, CancellationToken, Task<SerializedJson>> invoke) =>
        Execute(async (rpc, token) =>
        {
            if (!ActiveLogQueries.Wait(0, token))
                throw new RpcException(ErrorCodes.LimitExceeded, $"The verified log query limit is {LogQueryLimit}.");
            try
            {
                ResultWrapper<SerializedJson> response = ResultWrapper<SerializedJson>.Success(await invoke(rpc, token));
                // A completed query can retain a large result until the processor writes or discards it.
                response.AddDisposable(static () => ActiveLogQueries.Release());
                return response;
            }
            catch
            {
                ActiveLogQueries.Release();
                throw;
            }
        }, static response => response);
}
