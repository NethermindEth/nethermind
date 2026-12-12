// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Blockchain.Contracts;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;

namespace Nethermind.Consensus.AuRa.Validators;

public sealed class ReplayAuRaValidator(
    AuRaChainSpecEngineParameters parameters,
    IValidatorStore validatorStore,
    IAuRaBlockFinalizationManager finalizationManager,
    IWorldState worldState,
    ITransactionProcessor transactionProcessor) : IAuRaValidator
{
    private readonly Dictionary<ulong, ulong> _finalizationLevels = [];

    public Address[] Validators => [];

    public void OnBlockProcessingStart(Block block, ProcessingOptions options = ProcessingOptions.None)
    {
        if (block.IsGenesis || options.ContainsFlag(ProcessingOptions.UseBlockAsBase)
            || !TryGetContractValidator(block.Number, out AuRaParameters.Validator? validator, out ulong initBlockNumber)
            || !ContractBasedValidator.IsFinalizingChange(validatorStore, initBlockNumber, block.Number))
        {
            return;
        }

        ReplayContract contract = new(transactionProcessor, validator.GetContractAddress());
        contract.FinalizeChange(block.Header, worldState, block.Number == initBlockNumber);
    }

    private sealed class ReplayContract(ITransactionProcessor processor, Address address) : CallableContract(processor, address)
    {
        public void FinalizeChange(BlockHeader header, IWorldState state, bool initialize)
        {
            if (initialize) EnsureSystemAccount(state);
            TryCall(header, ValidatorContract.FinalizeChangeFunction, Address.SystemUser, UnlimitedGas, default, out _);
        }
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
