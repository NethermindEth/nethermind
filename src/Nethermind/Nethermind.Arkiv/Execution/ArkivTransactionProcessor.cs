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

/// <summary>Gives a block's transactions the outcomes Arkiv's executor had for them, runs calls natively at the store's head, and refuses the rest.</summary>
/// <remarks>Arkiv runs no EVM: only the system calls of block processing (EIP-4788, EIP-2935, EIP-7002/7251) go there, as on <c>arkiv-reth</c>.</remarks>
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
        // Only inside a block is a system call the protocol's; elsewhere it is a traced or replayed transaction.
        if (transaction.IsSystem() && (context.Current is not null || context.Build is not null)) return evm.Process(transaction, txTracer, opts);
        if (context.Build is { } build) return Build(build, transaction, txTracer);
        if (context.Current is not null) return Replay(transaction, txTracer, opts);
        // The prewarmer runs a block's transactions ahead to load trie nodes; Arkiv's state is native, nothing to warm.
        if (opts.HasFlag(ExecutionOptions.Warmup)) return TransactionResult.Ok;
        // A replay or a traced execution on a block processor other than Arkiv's; arkiv-reth has no tracing either.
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
