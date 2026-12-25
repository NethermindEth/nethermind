// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Preimage;

/// <summary>Collects KECCAK256 preimages keyed by their hash, including hashes from reverted calls.</summary>
public sealed class NativeKeccakPreimageTracer : GethLikeNativeTxTracer, IInstructionTracingFilter
{
    /// <summary>The Geth tracer name accepted by debug tracing methods.</summary>
    public const string KeccakPreimageTracer = "keccak256PreimageTracer";

    internal const int PreimageEntryRetainedBytes = 96;
    private static readonly UInt256 CaptureMask = UInt256.One << (int)Instruction.KECCAK256;

    private readonly Transaction _transaction;
    private readonly TraceDataBudget? _dataBudget;
    private readonly Dictionary<ValueHash256, byte[]> _preimages = [];
    private TraceMemory _memory;
    private bool _isKeccak;

    /// <summary>Creates a collector for one transaction execution.</summary>
    public NativeKeccakPreimageTracer(Transaction transaction, GethTraceOptions options) : base(options)
    {
        _transaction = transaction;
        // Charged per transaction, so a streamed response can give the charges back once it has written the trace.
        _dataBudget = options.NativeTraceDataBudget?.CreateChild();
        IsTracingMemory = true;
        IsTracingStack = true;
        IsTracingOpLevelStorage = false;
        IsTracingReturnData = false;
    }

    /// <inheritdoc/>
    public UInt256 InstructionMask => CaptureMask;

    /// <inheritdoc/>
    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env) =>
        _isKeccak = opcode == Instruction.KECCAK256;

    /// <inheritdoc/>
    public override void SetOperationMemory(TraceMemory memoryTrace) => _memory = memoryTrace;

    /// <inheritdoc/>
    public override void SetOperationStack(TraceStack stack)
    {
        if (!_isKeccak || stack.Count < 2) return;

        ulong offset = stack.PeekUInt256(0).u0;
        ulong length = stack.PeekUInt256(1).u0;
        if (offset > long.MaxValue || length > long.MaxValue) return;
        // Geth's signed offset-plus-length wrap selects an empty memory copy.
        if (offset + length > long.MaxValue)
        {
            SetPreimage(ValueKeccak.OfAnEmptyString, []);
            return;
        }
        if (offset > int.MaxValue || length > int.MaxValue) return;

        ulong end = offset + length;
        // Geth bounds padding against logical EVM memory, not the lazily allocated backing storage.
        if (end > int.MaxValue || (end > _memory.Size && end - _memory.Size > MemorySizes.MiB)) return;

        if (_dataBudget is { } budget && length > (ulong)budget.Limit)
            throw budget.CreateLimitException();

        ReadOnlySpan<byte> preimage = _memory.Slice((int)offset, (int)length, limit: false);
        ValueHash256 hash = preimage.IsEmpty ? ValueKeccak.OfAnEmptyString : ValueKeccak.Compute(preimage);
        SetPreimage(hash, preimage);
    }

    private void SetPreimage(ValueHash256 hash, ReadOnlySpan<byte> preimage)
    {
        if (_preimages.TryGetValue(hash, out byte[]? previous) && preimage.SequenceEqual(previous))
            return;

        if (previous is null) _dataBudget?.Add(PreimageEntryRetainedBytes);
        int change = preimage.Length - (previous?.Length ?? 0);
        if (change > 0) _dataBudget?.Add(change);
        _preimages[hash] = preimage.ToArray();
        if (change < 0) _dataBudget?.Release(-change);
    }

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        _dataBudget?.Add(output.Length);
        base.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
    }

    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        _dataBudget?.Add(output?.Length ?? 0);
        base.MarkAsFailed(recipient, gasSpent, output!, error, stateRoot);
    }

    /// <inheritdoc/>
    public override GethLikeTxTrace BuildResult()
    {
        GethLikeTxTrace result = base.BuildResult();
        result.RetainedData = _dataBudget;
        result.TxHash = _transaction.Hash;
        result.CustomTracerResult = new GethLikeCustomTrace { Value = _preimages };
        return result;
    }
}
