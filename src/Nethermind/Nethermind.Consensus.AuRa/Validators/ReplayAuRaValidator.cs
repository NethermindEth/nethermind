// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Blockchain;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;

namespace Nethermind.Consensus.AuRa.Validators;

public sealed class ReplayAuRaValidator(
    AuRaChainSpecEngineParameters parameters,
    IValidatorStore validatorStore,
    IAuRaBlockFinalizationManager finalizationManager,
    IWorldState worldState,
    ITransactionProcessor transactionProcessor,
    IReadOnlyTxProcessingEnvFactory readOnlyTxProcessingEnvFactory,
    ISigner signer) : IAuRaValidator
{
    private readonly Dictionary<ulong, ulong> _finalizationLevels = [];

    public Address[] Validators => [];

    public void OnBlockProcessingStart(Block block, ProcessingOptions options = ProcessingOptions.None)
    {
        if (block.IsGenesis
            || !TryGetContractValidator(block.Number, out AuRaParameters.Validator? validator, out ulong initBlockNumber)
            || !ContractBasedValidator.IsFinalizingChange(validatorStore, initBlockNumber, block.Number)
            || !BlockValidator.ValidateTxRootMatchesTxs(block.Header, block.Body, out _))
        {
            return;
        }

        using IReadOnlyTxProcessorSource readOnlyTxProcessorSource = readOnlyTxProcessingEnvFactory.Create();
        ValidatorContract validatorContract = new(transactionProcessor, validator.GetContractAddress(), worldState, readOnlyTxProcessorSource, signer);
        if (block.Number == initBlockNumber)
        {
            validatorContract.EnsureSystemAccount();
        }

        validatorContract.FinalizeChange(block.Header);
    }

    public void OnBlockProcessingEnd(Block block, TxReceipt[] receipts, ProcessingOptions options = ProcessingOptions.None) { }

    private bool TryGetContractValidator(ulong blockNumber, [NotNullWhen(true)] out AuRaParameters.Validator? validator, out ulong initBlockNumber)
    {
        validator = parameters.Validators;
        initBlockNumber = AuRaValidatorBase.DefaultStartBlockNumber;

        if (validator.ValidatorType == AuRaParameters.ValidatorType.Multi)
        {
            AuRaParameters.Validator? current = null;
            foreach ((ulong transition, AuRaParameters.Validator next) in validator.Validators!)
            {
                if (transition >= blockNumber) continue;

                ulong? appliedAt = current is null || next.ValidatorType.CanChangeImmediately() ? transition : GetFinalizationLevel(transition);
                if (appliedAt < blockNumber)
                {
                    current = next;
                    initBlockNumber = appliedAt.Value + 1;
                }
            }

            validator = current;
        }

        return validator?.ValidatorType.CanChangeImmediately() == false;
    }

    private ulong? GetFinalizationLevel(ulong transition)
    {
        if (_finalizationLevels.TryGetValue(transition, out ulong finalizationLevel)) return finalizationLevel;

        ulong? level = finalizationManager.GetFinalizationLevel(transition);
        if (level is not null) _finalizationLevels[transition] = level.Value;
        return level;
    }
}
