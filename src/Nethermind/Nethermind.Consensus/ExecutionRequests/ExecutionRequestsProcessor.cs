// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only


using Nethermind.Abi;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Collections;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using System;
using System.Buffers.Binary;
using Nethermind.Core.Messages;

namespace Nethermind.Consensus.ExecutionRequests;

public partial class ExecutionRequestsProcessor : IExecutionRequestsProcessor, IHasAccessList
{
    public static readonly AbiSignature<(byte[], byte[], byte[], byte[], byte[])> DepositEventAbi = new AbiSignature("DepositEvent").With(AbiType.Bytes, AbiType.Bytes, AbiType.Bytes, AbiType.Bytes, AbiType.Bytes);

    private const ulong GasLimit = Eip8037Constants.SystemCallGasLimit;

    // EIP-7002 WITHDRAWAL_REQUEST_QUEUE_STORAGE_OFFSET: the slots below it hold the excess, count, queue head and
    // queue tail words. The EIP-7251 and EIP-8282 queue contracts keep the same four words in the same slots; the EIP-8483
    // ones keep an inhibitor flag in slot 0, leave slot 1 unused and keep the head, tail and queue in the same slots.
    private const ulong QueueStorageOffset = 4;

    // Canonical ABI layout of the EIP-6110 `DepositEvent(bytes,bytes,bytes,bytes,bytes)` log data: five head
    // words holding the offsets below, each pointing at a length word followed by the right-padded field.
    // These are the values EIP-6110 `is_valid_deposit_event_data` and EELS `extract_deposit_data` require;
    // the bytes between fields are deliberately not checked, as neither reference implementation checks them.
    private const int AbiWordSize = 32;
    private const int DepositEventDataLength = 576;
    private const int DepositEventPubkeyOffset = 160;
    private const int DepositEventWithdrawalCredentialsOffset = 256;
    private const int DepositEventAmountOffset = 320;
    private const int DepositEventSignatureOffset = 384;
    private const int DepositEventIndexOffset = 512;

    private readonly ITransactionProcessor _transactionProcessor;

    private readonly SystemCall _withdrawalTransaction = new()
    {
        Value = 0,
        Data = Array.Empty<byte>(),
        To = Eip7002Constants.WithdrawalRequestPredeployAddress,
        SenderAddress = Address.SystemUser,
        GasLimit = GasLimit,
        GasPrice = 0,
    };

    private readonly SystemCall _consolidationTransaction = new()
    {
        Value = 0,
        Data = Array.Empty<byte>(),
        To = Eip7251Constants.ConsolidationRequestPredeployAddress,
        SenderAddress = Address.SystemUser,
        GasLimit = GasLimit,
        GasPrice = 0,
    };

    private readonly SystemCall _builderDepositTransaction = new()
    {
        Value = 0,
        Data = Array.Empty<byte>(),
        To = Eip8282Constants.BuilderDepositRequestPredeployAddress,
        SenderAddress = Address.SystemUser,
        GasLimit = GasLimit,
        GasPrice = 0,
    };

    private readonly SystemCall _builderExitTransaction = new()
    {
        Value = 0,
        Data = Array.Empty<byte>(),
        To = Eip8282Constants.BuilderExitRequestPredeployAddress,
        SenderAddress = Address.SystemUser,
        GasLimit = GasLimit,
        GasPrice = 0,
    };

    private readonly SystemCall _pqValidatorRegistrationTransaction = new()
    {
        Value = 0,
        Data = Array.Empty<byte>(),
        To = Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress,
        SenderAddress = Address.SystemUser,
        GasLimit = GasLimit,
        GasPrice = 0,
    };

    private readonly SystemCall _pqBuilderRegistrationTransaction = new()
    {
        Value = 0,
        Data = Array.Empty<byte>(),
        To = Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress,
        SenderAddress = Address.SystemUser,
        GasLimit = GasLimit,
        GasPrice = 0,
    };

    public ExecutionRequestsProcessor(ITransactionProcessor transactionProcessor)
    {
        _transactionProcessor = transactionProcessor;
        SetSystemCallHashes();
    }

    /// <summary>Stamps the system calls with their transaction hashes.</summary>
    /// <remarks>
    /// Implemented in <c>ExecutionRequestsProcessor.std.cs</c> only. The zkEVM guest leaves the hashes unset, as
    /// the EIP-4788 beacon root system call always does: executing a system call does not read its hash, while
    /// computing one resolves the transaction encoder's generic virtual methods through the NativeAOT type loader.
    /// That is sound while the hashes reach nothing the guest outputs or validates: the calls get no receipt, run only
    /// under the private <c>CallOutputTracer</c> in <c>ReadRequests</c>, and the block access list keys their changes
    /// by block access index rather than by transaction.
    /// </remarks>
    partial void SetSystemCallHashes();

    /// <inheritdoc/>
    /// <remarks>
    /// Hints the prewarmer with the fixed queue words that every enabled dequeue system call reads, at the contract
    /// addresses the spec resolves for this block, which are the same addresses the dequeue calls target.
    /// </remarks>
    AccessList? IHasAccessList.GetAccessList(Block block, IReleaseSpec spec)
    {
        if (!spec.RequestsEnabled || block.IsGenesis) return null;

        AccessList.Builder builder = new();
        bool hasContract = false;
        if (spec.WithdrawalRequestsEnabled)
        {
            AddQueueContract(builder, spec.Eip7002ContractAddress!);
            hasContract = true;
        }

        if (spec.ConsolidationRequestsEnabled)
        {
            AddQueueContract(builder, spec.Eip7251ContractAddress!);
            hasContract = true;
        }

        if (spec.BuilderRequestsEnabled)
        {
            AddQueueContract(builder, _builderDepositTransaction.To!);
            AddQueueContract(builder, _builderExitTransaction.To!);
            hasContract = true;
        }

        if (spec.PqRegistrationRequestsEnabled)
        {
            (Address validatorRegistrations, Address builderRegistrations) = PqRegistrationContracts(spec);
            AddQueueContract(builder, validatorRegistrations);
            AddQueueContract(builder, builderRegistrations);
            hasContract = true;
        }

        return hasContract ? builder.Build() : null;

        static void AddQueueContract(AccessList.Builder builder, Address queueContract)
        {
            builder.AddAddress(queueContract);
            for (ulong slot = 0; slot < QueueStorageOffset; slot++)
            {
                UInt256 index = slot;
                builder.AddStorage(in index);
            }
        }
    }

    public void ProcessExecutionRequests(Block block, IWorldState state, TxReceipt[] receipts, IReleaseSpec spec)
    {
        if (!spec.RequestsEnabled || block.IsGenesis)
            return;

        ArrayPoolListRef<byte[]> requests = new(ExecutionRequestExtensions.MaxRequestsCount);
        try
        {
            ProcessDeposits(block, receipts, spec, ref requests);

            if (spec.WithdrawalRequestsEnabled)
            {
                ReadRequests(block, state, spec.Eip7002ContractAddress!, ref requests, ForContract(_withdrawalTransaction, spec.Eip7002ContractAddress!),
                    ExecutionRequestType.WithdrawalRequest,
                    BlockErrorMessages.WithdrawalsContractEmpty, BlockErrorMessages.WithdrawalsContractFailed);
            }

            if (spec.ConsolidationRequestsEnabled)
            {
                ReadRequests(block, state, spec.Eip7251ContractAddress!, ref requests, ForContract(_consolidationTransaction, spec.Eip7251ContractAddress!),
                    ExecutionRequestType.ConsolidationRequest,
                    BlockErrorMessages.ConsolidationsContractEmpty, BlockErrorMessages.ConsolidationsContractFailed);
            }

            // EIP-8282: dequeued after withdrawal/consolidation so the flat encoding stays in request-type order.
            if (spec.BuilderRequestsEnabled)
            {
                ReadRequests(block, state, Eip8282Constants.BuilderDepositRequestPredeployAddress, ref requests, _builderDepositTransaction,
                    ExecutionRequestType.BuilderDepositRequest,
                    BlockErrorMessages.BuilderDepositsContractEmpty, BlockErrorMessages.BuilderDepositsContractFailed);

                ReadRequests(block, state, Eip8282Constants.BuilderExitRequestPredeployAddress, ref requests, _builderExitTransaction,
                    ExecutionRequestType.BuilderExitRequest,
                    BlockErrorMessages.BuilderExitsContractEmpty, BlockErrorMessages.BuilderExitsContractFailed);
            }

            if (spec.PqRegistrationRequestsEnabled)
            {
                (Address validatorRegistrations, Address builderRegistrations) = PqRegistrationContracts(spec);
                ReadRequests(block, state, validatorRegistrations, ref requests, ForContract(_pqValidatorRegistrationTransaction, validatorRegistrations),
                    ExecutionRequestType.PqValidatorRegistrationRequest,
                    BlockErrorMessages.PqValidatorRegistrationsContractEmpty, BlockErrorMessages.PqValidatorRegistrationsContractFailed);

                ReadRequests(block, state, builderRegistrations, ref requests, ForContract(_pqBuilderRegistrationTransaction, builderRegistrations),
                    ExecutionRequestType.PqBuilderRegistrationRequest,
                    BlockErrorMessages.PqBuilderRegistrationsContractEmpty, BlockErrorMessages.PqBuilderRegistrationsContractFailed);
            }

            block.ExecutionRequests = [.. requests];
            block.Header.RequestsHash =
                ExecutionRequestExtensions.CalculateHashFromFlatEncodedRequests(block.ExecutionRequests);
        }
        finally
        {
            requests.Dispose();
        }
    }

    private void ProcessDeposits(Block block, TxReceipt[] receipts, IReleaseSpec spec, ref ArrayPoolListRef<byte[]> requests)
    {
        if (!spec.DepositsEnabled)
            return;

        ArrayPoolListRef<byte> depositRequests = new(0);
        Span<byte> depositRequestBuffer = stackalloc byte[ExecutionRequestExtensions.DepositRequestsBytesSize];
        try
        {
            for (int i = 0; i < receipts.Length; i++)
            {
                LogEntry[]? logEntries = receipts[i].Logs;
                if (logEntries is not null)
                {
                    for (int j = 0; j < logEntries.Length; j++)
                    {
                        LogEntry log = logEntries[j];
                        if (log.Address == spec.DepositContractAddress && log.Topics.Length >= 1 && log.Topics[0] == DepositEventAbi.Hash)
                        {
                            DecodeDepositRequest(block, log, depositRequestBuffer);
                            if (depositRequests.Count == 0)
                            {
                                depositRequests = new(receipts.Length * 2 + 1);
                                depositRequests.Add((byte)ExecutionRequestType.Deposit);
                            }
                            depositRequests.AddRange(depositRequestBuffer);
                        }
                    }
                }
            }

            if (depositRequests.Count > 1)
                requests.Add(depositRequests.ToArray());
        }
        finally
        {
            depositRequests.Dispose();
        }
    }

    private static void DecodeDepositRequest(Block block, LogEntry log, Span<byte> buffer)
    {
        ValidateDepositEventLayout(block, log.Data);
        int offset = 0;

        CopyDepositEventField(log.Data, DepositEventPubkeyOffset, ExecutionRequestExtensions.PublicKeySize, buffer, ref offset);
        CopyDepositEventField(log.Data, DepositEventWithdrawalCredentialsOffset, ExecutionRequestExtensions.WithdrawalCredentialsSize, buffer, ref offset);
        CopyDepositEventField(log.Data, DepositEventAmountOffset, ExecutionRequestExtensions.AmountSize, buffer, ref offset);
        CopyDepositEventField(log.Data, DepositEventSignatureOffset, ExecutionRequestExtensions.SignatureSize, buffer, ref offset);
        CopyDepositEventField(log.Data, DepositEventIndexOffset, ExecutionRequestExtensions.IndexSize, buffer, ref offset);
    }

    private static void ValidateDepositEventLayout(Block block, byte[] data)
    {
        if (data.Length != DepositEventDataLength)
        {
            throw new InvalidBlockException(block, BlockErrorMessages.InvalidDepositEventLayout($"Deposit event data length does not match, expected {DepositEventDataLength}, got {data.Length}."));
        }

        ValidateDepositEventWord(block, data, 0 * AbiWordSize, DepositEventPubkeyOffset, "pubkey offset");
        ValidateDepositEventWord(block, data, 1 * AbiWordSize, DepositEventWithdrawalCredentialsOffset, "withdrawal credentials offset");
        ValidateDepositEventWord(block, data, 2 * AbiWordSize, DepositEventAmountOffset, "amount offset");
        ValidateDepositEventWord(block, data, 3 * AbiWordSize, DepositEventSignatureOffset, "signature offset");
        ValidateDepositEventWord(block, data, 4 * AbiWordSize, DepositEventIndexOffset, "index offset");

        ValidateDepositEventWord(block, data, DepositEventPubkeyOffset, ExecutionRequestExtensions.PublicKeySize, "pubkey size");
        ValidateDepositEventWord(block, data, DepositEventWithdrawalCredentialsOffset, ExecutionRequestExtensions.WithdrawalCredentialsSize, "withdrawal credentials size");
        ValidateDepositEventWord(block, data, DepositEventAmountOffset, ExecutionRequestExtensions.AmountSize, "amount size");
        ValidateDepositEventWord(block, data, DepositEventSignatureOffset, ExecutionRequestExtensions.SignatureSize, "signature size");
        ValidateDepositEventWord(block, data, DepositEventIndexOffset, ExecutionRequestExtensions.IndexSize, "index size");
    }

    private static void ValidateDepositEventWord(Block block, byte[] data, int dataOffset, int expectedValue, string name)
    {
        ReadOnlySpan<byte> word = data.AsSpan(dataOffset, AbiWordSize);
        if (!word.Slice(0, AbiWordSize - sizeof(uint)).IsZero()
            || BinaryPrimitives.ReadUInt32BigEndian(word.Slice(AbiWordSize - sizeof(uint), sizeof(uint))) != (uint)expectedValue)
        {
            throw new InvalidBlockException(block, BlockErrorMessages.InvalidDepositEventLayout($"Deposit event {name} does not match, expected {expectedValue}, got {new UInt256(word, isBigEndian: true)}."));
        }
    }

    private static void CopyDepositEventField(byte[] data, int dataOffset, int length, Span<byte> buffer, ref int bufferOffset)
    {
        data.AsSpan(dataOffset + AbiWordSize, length).CopyTo(buffer.Slice(bufferOffset, length));
        bufferOffset += length;
    }

    /// <summary>The EIP-8483 registration contracts of a spec that enables EIP-8483; the chainspec and genesis loaders set both whenever they enable it.</summary>
    private static (Address Validators, Address Builders) PqRegistrationContracts(IReleaseSpec spec) =>
        (spec.Eip8483ValidatorContractAddress ?? throw new InvalidOperationException("EIP-8483 is enabled without a validator registration contract address."),
            spec.Eip8483BuilderContractAddress ?? throw new InvalidOperationException("EIP-8483 is enabled without a builder registration contract address."));

    /// <summary>Returns the dequeue call for <paramref name="contractAddress"/>, reusing the prehashed template when the chain uses the predeploy.</summary>
    private static SystemCall ForContract(SystemCall template, Address contractAddress) =>
        template.To == contractAddress
            ? template
            : new SystemCall
            {
                Value = 0,
                Data = Array.Empty<byte>(),
                To = contractAddress,
                SenderAddress = Address.SystemUser,
                GasLimit = GasLimit,
                GasPrice = 0,
            };

    private void ReadRequests(Block block, IWorldState state, Address contractAddress, ref ArrayPoolListRef<byte[]> requests,
        Transaction systemTx, ExecutionRequestType type, string contractEmptyError, string contractFailedError)
    {
        if (!state.HasCode(contractAddress))
        {
            throw new InvalidBlockException(block, contractEmptyError);
        }

        CallOutputTracer tracer = new();

        _transactionProcessor.Execute(systemTx, tracer);

        if (tracer.StatusCode == StatusCode.Failure)
        {
            throw new InvalidBlockException(block, contractFailedError);
        }

        if (tracer.ReturnValue is null || tracer.ReturnValue.Length == 0)
        {
            return;
        }

        byte[] buffer = new byte[tracer.ReturnValue.Length + 1];
        buffer[0] = (byte)type;
        tracer.ReturnValue.AsSpan().CopyTo(buffer.AsSpan(1));
        requests.Add(buffer);
    }
}
