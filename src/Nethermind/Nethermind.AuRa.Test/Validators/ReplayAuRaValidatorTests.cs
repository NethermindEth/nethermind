// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Abi;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.AuRa;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Consensus.AuRa.Validators;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.AuRa.Test.Validators;

public sealed class ReplayAuRaValidatorTests
{
    private static readonly Address _contractAddress = Address.FromNumber(1000);
    private static readonly byte[] _finalizeChangeData = AbiCodec.Encode(new AbiSignature("finalizeChange").With(), default);
    private static readonly Address[] _validators = [TestItem.AddressA];

    private IValidatorStore _validatorStore = null!;
    private IAuRaBlockFinalizationManager _finalizationManager = null!;
    private IWorldState _worldState = null!;
    private ITransactionProcessor _transactionProcessor = null!;

    [SetUp]
    public void SetUp()
    {
        _validatorStore = new ValidatorStore(new MemDb());
        _finalizationManager = Substitute.For<IAuRaBlockFinalizationManager>();
        _worldState = Substitute.For<IWorldState>();
        _transactionProcessor = Substitute.For<ITransactionProcessor>();
    }

    [TearDown]
    public void TearDown() => _finalizationManager?.Dispose();

    [TestCase(1UL, true, TestName = "First block of the contract")]
    [TestCase(2UL, false, TestName = "Block after the first block of the contract")]
    [TestCase(5UL, false, TestName = "Block that finalizes a change")]
    [TestCase(6UL, true, TestName = "Block after a finalized change")]
    [TestCase(7UL, false, TestName = "Second block after a finalized change")]
    public void Finalizes_change_of_contract_validator(ulong blockNumber, bool expectFinalizeChange)
    {
        _validatorStore.SetValidators(0, _validators);
        _validatorStore.SetValidators(1, _validators);
        _validatorStore.SetValidators(5, [TestItem.AddressA, TestItem.AddressB]);
        ReplayAuRaValidator validator = CreateValidator(new AuRaChainSpecEngineParameters.AuRaValidatorJson { SafeContract = _contractAddress });

        validator.OnBlockProcessingStart(Build.A.Block.WithNumber(blockNumber).TestObject);

        AssertFinalizeChange(expectFinalizeChange, expectSystemAccount: blockNumber == 1);
    }

    [TestCase(11UL, 12UL, false, TestName = "Multi: block after the transition")]
    [TestCase(13UL, null, false, TestName = "Multi: transition not finalized")]
    [TestCase(13UL, 12UL, true, TestName = "Multi: first block of the contract")]
    [TestCase(14UL, 12UL, false, TestName = "Multi: block after the first block of the contract")]
    [TestCase(20UL, 12UL, false, TestName = "Multi: block that finalizes a change")]
    [TestCase(21UL, 12UL, true, TestName = "Multi: block after a finalized change")]
    public void Finalizes_change_of_contract_in_multi_validator(ulong blockNumber, ulong? transitionFinalizedAt, bool expectFinalizeChange)
    {
        _validatorStore.SetValidators(1, _validators);
        _validatorStore.SetValidators(12, _validators);
        _validatorStore.SetValidators(13, _validators);
        _validatorStore.SetValidators(20, [TestItem.AddressA, TestItem.AddressB]);
        _finalizationManager.GetFinalizationLevel(10, Arg.Any<Hash256?>()).Returns(transitionFinalizedAt);
        ReplayAuRaValidator validator = CreateValidator(new AuRaChainSpecEngineParameters.AuRaValidatorJson
        {
            Multi =
            {
                [0] = new AuRaChainSpecEngineParameters.AuRaValidatorJson { List = _validators },
                [10] = new AuRaChainSpecEngineParameters.AuRaValidatorJson { Contract = _contractAddress }
            }
        });

        validator.OnBlockProcessingStart(Build.A.Block.WithNumber(blockNumber).TestObject);

        AssertFinalizeChange(expectFinalizeChange, expectSystemAccount: expectFinalizeChange && blockNumber == 13);
    }

    [Test]
    public void Does_not_finalize_change_of_list_validator([Values(1UL, 6UL)] ulong blockNumber)
    {
        _validatorStore.SetValidators(1, _validators);
        _validatorStore.SetValidators(5, _validators);
        ReplayAuRaValidator validator = CreateValidator(new AuRaChainSpecEngineParameters.AuRaValidatorJson { List = _validators });

        validator.OnBlockProcessingStart(Build.A.Block.WithNumber(blockNumber).TestObject);

        AssertFinalizeChange(false, expectSystemAccount: false);
    }

    [Test]
    public void Finalizes_indexed_call_on_parent_state_but_skips_call_on_block_state()
    {
        _validatorStore.SetValidators(0, _validators);
        _validatorStore.SetValidators(1, _validators);
        _validatorStore.SetValidators(5, [TestItem.AddressA, TestItem.AddressB]);
        ReplayAuRaValidator validator = CreateValidator(new AuRaChainSpecEngineParameters.AuRaValidatorJson { SafeContract = _contractAddress });
        Block block = Build.A.Block.WithNumber(6).WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).TestObject;
        Block callBlock = new(block.Header.Clone(), BlockBody.WithOneTransactionOnly(Build.A.Transaction.WithNonce(7).TestObject));

        validator.OnBlockProcessingStart(callBlock, ProcessingOptions.UseBlockAsBase);
        AssertFinalizeChange(false, expectSystemAccount: false);

        validator.OnBlockProcessingStart(callBlock);
        AssertFinalizeChange(true, expectSystemAccount: false);
    }

    [Test]
    public void Replaying_another_history_rechecks_the_transition_height()
    {
        _validatorStore.SetValidators(1, _validators);
        _validatorStore.SetValidators(12, _validators);
        _finalizationManager.GetFinalizationLevel(10, TestItem.KeccakA).Returns(12UL);
        _finalizationManager.GetFinalizationLevel(10, TestItem.KeccakB).Returns(14UL);
        ReplayAuRaValidator validator = CreateValidator(new AuRaChainSpecEngineParameters.AuRaValidatorJson
        {
            Multi =
            {
                [0] = new AuRaChainSpecEngineParameters.AuRaValidatorJson { List = _validators },
                [10] = new AuRaChainSpecEngineParameters.AuRaValidatorJson { Contract = _contractAddress }
            }
        });

        validator.OnBlockProcessingStart(Build.A.Block.WithNumber(13).WithParentHash(TestItem.KeccakA).TestObject);
        AssertFinalizeChange(true, expectSystemAccount: true);
        _worldState.ClearReceivedCalls();

        validator.OnBlockProcessingStart(Build.A.Block.WithNumber(13).WithParentHash(TestItem.KeccakB).TestObject);
        AssertFinalizeChange(false, expectSystemAccount: false);
    }

    [TestCase(5000000UL, 5000000UL)]
    [TestCase(60000000UL, 30000000UL)]
    public void Simulation_uses_the_overlay_and_bounds_the_validator_call(ulong blockGas, ulong expectedGas)
    {
        BlockTreeOverlay overlay = new(Substitute.For<IReadOnlyBlockTree>(), Substitute.For<IBlockTree>());
        _validatorStore.SetValidators(1, _validators);
        _validatorStore.SetValidators(12, _validators);
        _finalizationManager.GetFinalizationLevel(10, TestItem.KeccakA, overlay).Returns(12UL);
        ReplayAuRaValidator validator = CreateValidator(new AuRaChainSpecEngineParameters.AuRaValidatorJson
        {
            Multi =
            {
                [0] = new AuRaChainSpecEngineParameters.AuRaValidatorJson { List = _validators },
                [10] = new AuRaChainSpecEngineParameters.AuRaValidatorJson { Contract = _contractAddress }
            }
        }, overlay);
        Block block = Build.A.Block.WithNumber(13).WithParentHash(TestItem.KeccakA).TestObject;
        block.Header.GasLimit = blockGas;

        validator.OnBlockProcessingStart(block);

        _transactionProcessor.Received(1).Execute(Arg.Is<Transaction>(t => IsFinalizeChange(t) && t.GasLimit == expectedGas), Arg.Any<ITxTracer>());
    }

    private ReplayAuRaValidator CreateValidator(AuRaChainSpecEngineParameters.AuRaValidatorJson validators, BlockTreeOverlay? overlay = null) =>
        new(
            new AuRaChainSpecEngineParameters { ValidatorsJson = validators },
            _validatorStore,
            _finalizationManager,
            _worldState,
            _transactionProcessor,
            overlay);

    private void AssertFinalizeChange(bool expectFinalizeChange, bool expectSystemAccount)
    {
        _transactionProcessor.Received(expectFinalizeChange ? 1 : 0)
            .Execute(Arg.Is<Transaction>(t => IsFinalizeChange(t) && (!expectFinalizeChange || t.GasLimit == ulong.MaxValue)),
                Arg.Is<ITxTracer>(static t => t is CallOutputTracer));
        _worldState.Received(expectSystemAccount ? 1 : 0).CreateAccount(Address.SystemUser, UInt256.Zero);
        _transactionProcessor.ClearReceivedCalls();
    }

    private static bool IsFinalizeChange(Transaction t) =>
        t.SenderAddress == Address.SystemUser && t.To == _contractAddress && t.Data.Span.SequenceEqual(_finalizeChangeData);
}
