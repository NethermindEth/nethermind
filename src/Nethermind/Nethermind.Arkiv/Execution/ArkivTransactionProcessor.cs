// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;

namespace Nethermind.Arkiv.Execution;

/// <summary>
/// Arkiv runs no EVM: a user transaction is a transfer, a call to the entity engine at <c>0x44…44</c>, or refused.
/// Inside a block each transaction takes the outcome Arkiv's executor gave it (<see cref="ArkivBlockContext"/>); outside
/// one — <c>eth_call</c>, <c>eth_estimateGas</c> — it is run by the same executor at the store's committed head when
/// the requested header identifies that head, or at the exact canonical child held over it without committing. System
/// calls in consensus processing (EIP-4788, EIP-2935, EIP-7002/7251) still go to the EVM, as they do on <c>arkiv-reth</c>.
/// Anything else outside a block, a replay or a traced execution on a block processor other than Arkiv's, is refused
/// here with <see cref="NotTraceable"/>, transaction by transaction. The <c>debug_*</c> and <c>trace_*</c> modules do not
/// get this far: their block processor refuses a replay or a traced call before any of it runs
/// (<see cref="ArkivTraceBlockProcessor"/>).
/// </summary>
public sealed class ArkivTransactionProcessor(ITransactionProcessor evm, ArkivBlockContext context, ArkivChain chain) : ITransactionProcessor
{
    private BlockHeader? _header;

    public void SetBlockExecutionContext(BlockHeader blockHeader)
    {
        _header = blockHeader;
        evm.SetBlockExecutionContext(blockHeader);
    }

    public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext)
    {
        _header = blockExecutionContext.Header;
        evm.SetBlockExecutionContext(in blockExecutionContext);
    }

    public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions opts)
    {
        bool isRpcCall = (opts.HasFlag(ExecutionOptions.Restore) || opts.HasFlag(ExecutionOptions.BuildUp))
            && context.Build is null
            && context.Current is null
            && !opts.HasFlag(ExecutionOptions.Warmup);
        if (isRpcCall) return Call(transaction, txTracer);
        // Protocol system calls run inside a block being processed or built. Outside one, a system call is no protocol's
        // (a traced call's, a replay's): it takes the path any other transaction takes there.
        if (transaction.IsSystem() && (context.Current is not null || context.Build is not null)) return evm.Process(transaction, txTracer, opts);
        if (context.Build is { } build) return Build(build, transaction, txTracer);
        if (context.Current is not null) return Replay(transaction, txTracer, opts);
        // The prewarmer runs a block's transactions ahead to load trie nodes; Arkiv's state is native, nothing to warm.
        if (opts.HasFlag(ExecutionOptions.Warmup)) return TransactionResult.Ok;
        // What is left runs outside Arkiv's block processing and is no call: a replay (Commit) or a traced execution
        // (Commit | SkipValidation) on a block processor other than Arkiv's; the debug_* and trace_* modules refuse theirs
        // before it starts (ArkivTraceBlockProcessor). An Arkiv transaction is no EVM execution, so it would answer with
        // outcomes it never had; arkiv-reth has no tracing.
        return TransactionResult.WithDetail(TransactionResult.ErrorType.MalformedTransaction, NotTraceable);
    }

    public const string NotTraceable = "Arkiv transactions run no EVM and cannot be traced";

    private TransactionResult Replay(Transaction transaction, ITxTracer txTracer, ExecutionOptions opts)
    {
        (ArkivReceipt receipt, ulong before) = context.TakeNext();
        ulong spent = receipt.CumulativeGasUsed - before;
        if (!opts.HasFlag(ExecutionOptions.SkipValidation) && _header is not null) _header.GasUsed += spent;
        if (!opts.HasFlag(ExecutionOptions.Warmup))
        {
            transaction.SpentGas = spent;
            transaction.BlockGasUsed = spent;
        }

        if (txTracer.IsTracingReceipt)
        {
            Address recipient = transaction.To ?? Address.Zero;
            GasConsumed gas = new(spent, spent);
            if (receipt.Success) txTracer.MarkAsSuccess(recipient, gas, [], receipt.Logs);
            else txTracer.MarkAsFailed(recipient, gas, [], "execution reverted");
        }
        return TransactionResult.Ok;
    }

    /// <summary>Building: Arkiv's executor takes the transaction or refuses it, and a refused one is skipped.</summary>
    private TransactionResult Build(ArkivBuild build, Transaction transaction, ITxTracer txTracer)
    {
        (ArkivReceipt? receipt, ulong spent, string? refused) = build.Apply(transaction);
        if (receipt is null) return TransactionResult.WithDetail(TransactionResult.ErrorType.MalformedTransaction, refused!);
        if (_header is not null) _header.GasUsed += spent;
        transaction.SpentGas = spent;
        transaction.BlockGasUsed = spent;
        if (txTracer.IsTracingReceipt)
        {
            Address recipient = transaction.To ?? Address.Zero;
            GasConsumed gas = new(spent, spent);
            if (receipt.Success) txTracer.MarkAsSuccess(recipient, gas, [], receipt.Logs);
            else txTracer.MarkAsFailed(recipient, gas, [], "execution reverted");
        }
        return TransactionResult.Ok;
    }

    private TransactionResult Call(Transaction transaction, ITxTracer txTracer)
    {
        BlockHeader header = _header ?? throw new InvalidOperationException("Arkiv: a call needs a block context");
        JsonElement response;
        try
        {
            response = chain.Call(header, new
            {
                from = (transaction.SenderAddress ?? Address.Zero).ToString(),
                to = transaction.To?.ToString(),
                data = transaction.Data.ToArray().ToHexString(true),
                value = transaction.Value.ToHexString(false),
                gas = transaction.GasLimit,
                gasPrice = (ulong)Math.Min((decimal)ulong.MaxValue, (decimal)transaction.GasPrice),
                nonce = transaction.Nonce,
                blockNumber = header.Number,
                timestamp = header.Timestamp,
                baseFee = (ulong)header.BaseFeePerGas,
                blockGasLimit = header.GasLimit,
                beneficiary = (header.Beneficiary ?? Address.Zero).ToString(),
            });
        }
        catch (ArkivNativeException e)
        {
            return TransactionResult.WithDetail(TransactionResult.ErrorType.MalformedTransaction, e.NativeMessage);
        }

        ulong gasUsed = response.GetProperty("gasUsed").GetUInt64();
        byte[] output = Bytes.FromHexString(response.GetProperty("output").GetString() ?? "0x");
        string status = response.GetProperty("status").GetString()!;
        if (txTracer.IsTracingReceipt)
        {
            Address recipient = transaction.To ?? Address.Zero;
            GasConsumed gas = new(gasUsed, gasUsed);
            if (status == "success") txTracer.MarkAsSuccess(recipient, gas, output, []);
            // As the EVM path reports a revert: its decoded Error(string) reason, or the bare sentinel.
            else if (status == "revert") txTracer.MarkAsFailed(recipient, gas, output, TransactionSubstate.GetErrorMessage(output) ?? TransactionSubstate.Revert);
            else txTracer.MarkAsFailed(recipient, gas, output, response.GetProperty("error").GetString());
        }
        transaction.SpentGas = gasUsed;
        return status == "revert" ? TransactionResult.EvmException(EvmExceptionType.Revert, "execution reverted") : TransactionResult.Ok;
    }
}
