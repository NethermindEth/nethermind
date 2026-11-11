// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.TxPool;

namespace Nethermind.LightClient.Rpc;

internal sealed partial class EvmExecutor
{
    internal async Task ValidateFrameAdmissionAsync(VerifiedHead head, MempoolTransaction mempoolTransaction, BlockHeader contextHeader,
        IReleaseSpec spec, CancellationToken cancellationToken, bool requireReady = false)
    {
        Transaction transaction = mempoolTransaction.Transaction;
        if (FrameTxValidation.ValidationWorkGas(transaction) > TxPoolConfig.DefaultFrameTxMaxVerifyGas
            || FrameTxValidation.ValidationWorkStateGas(transaction) > 500_000)
            throw new RpcException(-32003, "Frame validation prefix exceeds the bounded public-mempool work limit.");
        bool trace = _logger.IsDebug;
        using Activity? diagnostic = trace
            ? new Activity("LightClientCall").SetIdFormat(ActivityIdFormat.W3C).Start() : null;
        if (trace)
            _logger.Debug($"LC call id={diagnostic?.Id} parent={diagnostic?.ParentId} operation=frame-admission block={head.BlockHash} number={head.Number} stateRoot={head.StateRoot}");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60), _clock);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        CancellationToken token = deadline.Token;
        long admissionStart = trace ? Stopwatch.GetTimestamp() : 0;
        bool returned = false;
        try
        {
            BlockHeader header = await GetHeaderAsync(head, trace, token);
            // A validation prefix can deposit code that is rolled back, so its code cache must not escape admission.
            StaticCodeCache codeCache = new(CodeCacheCapacity);
            for (int attempt = 0; attempt < 128; attempt++)
            {
                token.ThrowIfCancellationRequested();
                MissingCallState missingState;
                await EnterExecutionAsync(trace, token);
                try
                {
                    using ILifetimeScope environment = CreateExecutionScope(head, codeCache);
                    IWorldState state = environment.Resolve<IWorldState>();
                    if (!state.TryBeginScope(header, out IDisposable? scope)) throw new RpcException(-32000, "Verified state is unavailable.");
                    using (scope)
                    {
                        long executionStart = trace ? Stopwatch.GetTimestamp() : 0;
                        bool filling = false;
                        bool completed = false;
                        try
                        {
                            if (transaction.NonceKeys is { } keys)
                            {
                                foreach (UInt256 key in keys)
                                    ExecutionData.ValidateRelayNonce(transaction.Nonce, KeyedNonceManager.CurrentNonceSeq(state, transaction.SenderAddress!, key), requireReady);
                            }
                            else
                            {
                                Address sender = transaction.SenderAddress!;
                                ulong expected = state.GetNonce(sender);
                                if (requireReady)
                                    expected = execution.GetPendingAccount(sender, new Account(expected, state.GetBalance(sender)), transaction.Nonce).Nonce;
                                ExecutionData.ValidateRelayNonce(transaction.Nonce, expected, requireReady);
                            }
                            ITransactionProcessor processor = environment.Resolve<ITransactionProcessor>();
                            BlockExecutionContext context = new(contextHeader, spec);
                            processor.SetBlockExecutionContext(in context);
                            using FrameTxValidationTracer tracer = new(transaction.SenderAddress!, Eip8141Constants.ExpiryVerifierAddress,
                                state, spec, token: token, maxVerifyGas: TxPoolConfig.DefaultFrameTxMaxVerifyGas);
                            TransactionResult result;
                            try
                            {
                                result = processor.Process(transaction, tracer,
                                    ExecutionOptions.Restore | ExecutionOptions.FrameValidationPrefixOnly);
                            }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested && tracer.Violated)
                            {
                                throw new RpcException(-32003, tracer.ViolationReason!);
                            }
                            if (!result || tracer.Violated || tracer.Payer is null)
                                throw new RpcException(-32003, tracer.ViolationReason ?? result.GetErrorMessage(null) ?? "Frame validation prefix failed.");
                            mempoolTransaction.PayerAddress = tracer.Payer;
                            completed = true;
                            returned = true;
                            return;
                        }
                        catch (MissingCallState missing)
                        {
                            filling = true;
                            if (trace)
                                _logger.Debug($"LC call id={Activity.Current?.Id} phase=execution attempt={attempt + 1} outcome=missing kind={missing.Kind} elapsedMs={Stopwatch.GetElapsedTime(executionStart).TotalMilliseconds:F3}");
                            missingState = missing;
                        }
                        finally
                        {
                            if (trace && !filling)
                                _logger.Debug($"LC call id={Activity.Current?.Id} phase=execution attempt={attempt + 1} outcome={(completed ? "completed" : "failed")} elapsedMs={Stopwatch.GetElapsedTime(executionStart).TotalMilliseconds:F3}");
                        }
                    }
                }
                finally { _slots.Release(); }
                await FillAsync(head, missingState, trace, token);
            }
            throw new RpcException(-32000, "Frame validation accessed too many distinct authenticated state items.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RpcException(-32002, "Execution request timed out.");
        }
        finally
        {
            if (trace)
                _logger.Debug($"LC call id={diagnostic?.Id} phase=completion outcome={(returned ? "completed" : "failed")} elapsedMs={Stopwatch.GetElapsedTime(admissionStart).TotalMilliseconds:F3}");
        }
    }
}
