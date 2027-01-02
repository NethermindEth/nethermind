// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Facade.Proxy.Models.Simulate;

namespace Nethermind.Facade.Simulate;

/// <param name="maxReturnDataSize">The most bytes of return data, revert data and error messages that the calls of all blocks may keep.</param>
public class SimulateBlockTracer(bool isTracingLogs, ISpecProvider spec, long maxReturnDataSize) : BlockTracerBase<SimulateCallResult, SimulateTxTracer>
{
    public SimulateBlockTracer(bool isTracingLogs, ISpecProvider spec) : this(isTracingLogs, spec, long.MaxValue) { }

    private long _returnDataSize;
    private ulong _txIndex = 0;
    private ulong _logIndex = 0;

    private ulong _blockNumber;
    private ulong _blockTimestamp;
    private bool _isTracingLogs = isTracingLogs;
    private bool _logIndexPerReceipt;

    protected override SimulateTxTracer OnStart(Transaction? tx) =>
        tx?.Hash is not null
            ? new(_isTracingLogs, tx, _blockNumber, Hash256.Zero, _blockTimestamp, _txIndex++, _logIndex)
            : throw new InvalidOperationException($"{nameof(SimulateBlockTracer)} does not support tracing rewards.");

    protected override SimulateCallResult OnEnd(SimulateTxTracer txTracer)
    {
        ChargeReturnData(txTracer.TraceResult);
        // EIP-8116: logIndex counts within the receipt.
        if (!_logIndexPerReceipt) _logIndex += (ulong)(txTracer.TraceResult?.Logs.Count ?? 0);
        return txTracer.TraceResult!;
    }

    /// <exception cref="TraceDataLimitExceededException">The calls so far keep more than the allowed return data.</exception>
    private void ChargeReturnData(SimulateCallResult? result)
    {
        if (result is null) return;

        // A frame transaction's return and revert data are those of its frames.
        long size = 0;
        if (result.FrameResults is { } frames)
        {
            foreach (FrameResult frame in frames) size += frame.ReturnData.Length;
        }
        else
        {
            size = (result.ReturnData?.Length ?? 0) + (result.Error?.Data?.Length ?? 0);
        }

        // The result also keeps the error message, such as a decoded Error(string) reason, as UTF-16 text.
        size += (long)(result.Error?.Message?.Length ?? 0) * sizeof(char);

        _returnDataSize += size;
        if (_returnDataSize > maxReturnDataSize)
            throw new TraceDataLimitExceededException(maxReturnDataSize,
                $"Simulated calls return more than the limit of {maxReturnDataSize} bytes of data.");
    }

    public void ReapplyBlockHash(Hash256 hash)
    {
        foreach (SimulateCallResult simulateCallResult in TxTraces)
        {
            foreach (Log log in simulateCallResult.Logs)
            {
                log.BlockHash = hash;
            }
        }
    }

    public override void StartNewBlockTrace(Block block)
    {
        _txIndex = 0;
        _logIndex = 0;
        _blockNumber = block.Number;
        _blockTimestamp = block.Timestamp;
        IReleaseSpec releaseSpec = spec.GetSpec(block.Header);
        _isTracingLogs &= !releaseSpec.IsEip7708Enabled;
        _logIndexPerReceipt = releaseSpec.IsEip8116Enabled;
        base.StartNewBlockTrace(block);
    }
}
