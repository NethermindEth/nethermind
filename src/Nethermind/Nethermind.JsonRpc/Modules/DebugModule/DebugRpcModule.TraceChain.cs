// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Core;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules.Subscribe;

namespace Nethermind.JsonRpc.Modules.DebugModule;

public partial class DebugRpcModule
{
    private ISubscriptionRegistration? TraceChainSubscriptions { get; }
    private Func<Block, TraceChainOptions, GethTraceOptions, CancellationToken, TraceChainTransaction?[]> TraceChainReplay { get; } =
        static (_, _, _, _) => throw new InvalidOperationException("Trace chain replay is not configured.");

    ResultWrapper<string> IDebugSubscriptionRpcModule.debug_subscribe(string subscription, BlockParameter? start, BlockParameter? end, TraceChainOptions? options)
    {
        IJsonRpcDuplexClient? client = JsonRpcContext.Current?.DuplexClient;
        if (client is null || TraceChainSubscriptions is null)
            return ResultWrapper<string>.Fail("notifications not supported", ErrorCodes.InvalidInput);
        if (subscription != "traceChain")
            return ResultWrapper<string>.Fail($"no \"{subscription}\" subscription in debug namespace", ErrorCodes.MethodNotFound);
        if (start is null || end is null)
            return ResultWrapper<string>.Fail("Invalid subscription parameters", ErrorCodes.InvalidParams);
        if (start.Type == BlockParameterType.Pending || end.Type == BlockParameterType.Pending)
            return ResultWrapper<string>.Fail("pending block is not available", ErrorCodes.InvalidInput);
        GethTraceOptions requested = (options ?? new TraceChainOptions()).ToTraceOptions();
        if (RejectNegativeOpcodeStepLimit<string>(requested) is { } limitError) return limitError;
        if (RejectInlineTracer(requested))
            return ResultWrapper<string>.Fail(TracerRuntime.InlineTracerError(options?.Tracer), ErrorCodes.InvalidParams);
        if (start.Type == BlockParameterType.BlockHash || end.Type == BlockParameterType.BlockHash)
            return ResultWrapper<string>.Fail("Invalid subscription parameters", ErrorCodes.InvalidParams);

        SearchResult<BlockHeader> from = blockFinder.SearchForHeaderWithBody(start);
        if (from.IsError) return ResultWrapper<string>.Fail(from);
        if (from.Object is not BlockHeader fromBlock)
            return ResultWrapper<string>.Fail(BlockFinderExtensions.HeaderNotFound, ErrorCodes.ResourceNotFound);
        SearchResult<BlockHeader> to = blockFinder.SearchForHeaderWithBody(end);
        if (to.IsError) return ResultWrapper<string>.Fail(to);
        if (to.Object is not BlockHeader toBlock)
            return ResultWrapper<string>.Fail(BlockFinderExtensions.HeaderNotFound, ErrorCodes.ResourceNotFound);
        ulong first = fromBlock.Number;
        ulong last = toBlock.Number;
        if (first >= last)
            return ResultWrapper<string>.Fail($"end block (#{last}) needs to come after start block (#{first})", ErrorCodes.InvalidInput);

        GethTraceOptions effective = WithOpcodeStepLimit(requested);
        TraceChainSubscription pending = new(client, TraceChainSubscriptions, _logger,
            (sink, token) => TraceChainAsync(sink, first, last, options ?? new TraceChainOptions(), effective, token));
        try
        {
            TraceChainSubscriptions.AddSubscription(pending);
            if (pending.IsDisposed) pending.Abort();
            return new PendingTraceChainResponse(pending) { Data = pending.Id };
        }
        catch (LimitExceededException e)
        {
            pending.Abort();
            return ResultWrapper<string>.Fail(e.Message, ErrorCodes.LimitExceeded, isTemporary: true);
        }
        catch
        {
            pending.Abort();
            throw;
        }
    }

    ResultWrapper<bool> IDebugSubscriptionRpcModule.debug_unsubscribe(string subscriptionId)
    {
        IJsonRpcDuplexClient? client = JsonRpcContext.Current?.DuplexClient;
        return client is not null && TraceChainSubscriptions?.RemoveSubscription(client, subscriptionId) == true
            ? ResultWrapper<bool>.Success(true)
            : ResultWrapper<bool>.Fail(ErrorMessages.SubscriptionNotFound, ErrorCodes.ResourceNotFound, isTemporary: true);
    }

    private async Task TraceChainAsync(TraceChainSubscription sink, ulong first, ulong last, TraceChainOptions options, GethTraceOptions effective, CancellationToken token)
    {
        for (ulong number = first + 1; ; number++)
        {
            token.ThrowIfCancellationRequested();
            // Look up each block when replay reaches it, not when the range is registered.
            Block block = blockFinder.FindBlock(new BlockParameter(number))
                ?? throw new InvalidOperationException($"Cannot find block {number}");
            using (ResultWrapper<string>? stateError = CheckTraceBaseState<string>(block.Header))
                if (stateError is not null) throw new InvalidOperationException(stateError.Result.Error);

            if (block.Transactions.Length != 0)
            {
                if (!await sink.ReplayBlockAsync(block, options, effective, token)) break;
            }
            else if (number == last)
            {
                await sink.SendAsync(new TraceChainBlock(number, block.Hash!, []), token);
            }
            if (number == last) break;
        }
    }

    internal TraceChainBlock TraceChainBlock(Block block, TraceChainOptions options, GethTraceOptions effective, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        TraceChainTransaction?[] traces = TraceChainReplay(block, options, WithBufferedLimit(effective), token);
        return new TraceChainBlock(block.Number, block.Hash!, traces);
    }
}
