// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Trace;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Replays requested OTS traces from archive state without persisting them.</summary>
internal sealed class OtsArchiveTraceReader(IRpcModuleFactory<ITraceRpcModule> factory, IBlockFinder blocks)
{
    private readonly Lazy<ITraceRpcModule> _tracer = new(factory.Create);

    internal SearchResult<List<ParityLikeTxTrace>> Read(BlockHeader header, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Block? block = blocks.FindBlock(header.Hash!);
        if (block is null || block.Hash != header.Hash)
            return new($"Block {header.Number} is unavailable for archive tracing.", ErrorCodes.ResourceUnavailable);

        using ResultWrapper<IEnumerable<ParityTxTraceFromReplay>> result = _tracer.Value.trace_replayBlockTransactions(
            new BlockParameter(header.Hash!, requireCanonical: true), ["Trace"]);
        if (result.Result.ResultType != ResultType.Success)
            return new(result.Result.Error ?? "Archive state is unavailable for OTS tracing.", result.ErrorCode);

        List<ParityLikeTxTrace> traces = [with(block.Transactions.Length)];
        foreach (ParityTxTraceFromReplay trace in result.Data)
        {
            ct.ThrowIfCancellationRequested();
            int position = traces.Count;
            if ((uint)position >= (uint)block.Transactions.Length || trace.Action is null
                || trace.TransactionHash != block.Transactions[position].Hash)
                return new("Archive replay returned inconsistent transaction traces.", ErrorCodes.ResourceUnavailable);
            traces.Add(new()
            {
                BlockHash = header.Hash,
                BlockNumber = header.Number,
                TransactionPosition = position,
                TransactionHash = trace.TransactionHash,
                Action = trace.Action,
                Output = trace.Output
            });
        }
        if (traces.Count != block.Transactions.Length || !blocks.IsMainChain(header))
            return new("Archive replay is incomplete or its canonical block changed.", ErrorCodes.ResourceUnavailable);
        return new(traces);
    }
}
