// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Contracts;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;

namespace Nethermind.Consensus.AuRa.Validators;

public sealed class ReplayAuRaValidator(
    AuRaChainSpecEngineParameters parameters,
    IValidatorStore validatorStore,
    IAuRaBlockFinalizationManager finalizationManager,
    IWorldState worldState,
    ITransactionProcessor transactionProcessor,
    BlockTreeOverlay? simulationTree = null) : IAuRaValidator
{
    public Address[] Validators => [];

    public void OnBlockProcessingStart(Block block, ProcessingOptions options = ProcessingOptions.None)
    {
        if (block.IsGenesis || options.ContainsFlag(ProcessingOptions.UseBlockAsBase)
            || !TryGetContractValidator(block.Number, block.Header.ParentHash, out AuRaParameters.Validator? validator, out ulong initBlockNumber)
            || !ContractBasedValidator.IsFinalizingChange(validatorStore, initBlockNumber, block.Number))
        {
            return;
        }

        ReplayContract contract = new(transactionProcessor, validator.GetContractAddress(), simulationTree is not null);
        contract.FinalizeChange(block.Header, worldState, block.Number == initBlockNumber);
    }

    private sealed class ReplayContract(ITransactionProcessor processor, Address address, bool simulated) : CallableContract(processor, address)
    {
        public void FinalizeChange(BlockHeader header, IWorldState state, bool initialize)
        {
            if (initialize) EnsureSystemAccount(state);
            // Simulation state overrides can replace the validator code.
            ulong gasLimit = simulated ? Math.Min(header.GasLimit, SystemTransactionGasLimit) : UnlimitedGas;
            TryCall(header, ValidatorContract.FinalizeChangeFunction, Address.SystemUser, gasLimit, default, out _);
        }
    }

    public void OnBlockProcessingEnd(Block block, TxReceipt[] receipts, ProcessingOptions options = ProcessingOptions.None) { }

    private bool TryGetContractValidator(ulong blockNumber, Hash256? parentHash, [NotNullWhen(true)] out AuRaParameters.Validator? validator, out ulong initBlockNumber)
    {
        validator = parameters.Validators;
        initBlockNumber = AuRaValidatorBase.DefaultStartBlockNumber;

        if (validator.ValidatorType == AuRaParameters.ValidatorType.Multi)
        {
            AuRaParameters.Validator? current = null;
            foreach ((ulong transition, AuRaParameters.Validator next) in validator.Validators!)
            {
                if (transition >= blockNumber) continue;

                ulong? appliedAt = current is null || next.ValidatorType.CanChangeImmediately() ? transition : finalizationManager.GetFinalizationLevel(transition, parentHash, simulationTree);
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
}
