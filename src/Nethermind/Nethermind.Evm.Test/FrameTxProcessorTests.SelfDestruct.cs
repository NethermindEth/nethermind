// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public partial class FrameTxProcessorTests
{
    [Test]
    public void Execute_PrefixCreatedSenderSelfDestructs_RejectsReplay(
        [Values] bool sponsored, [Values] bool nextBlock, [Values(FrameMode.Sender, FrameMode.Default)] FrameMode mode)
    {
        UseBogotaWithFrames();
        Address? sponsor = sponsored ? TestItem.AddressD : null;
        (Transaction tx, Address sender, byte[] runtime) = SelfDestructingSenderTx(mode, sponsor);

        AssertSelfDestructReplayRejected(tx, sender, runtime, sponsor, nextBlock);
    }

    [Test]
    public void Execute_PrefixCreatedSenderSelfDestructs_KeepsNonceCodeAndStorage([Values] bool toSelf, [Values] bool eip8360)
    {
        UseBogotaWithFrames(eip8360: eip8360);
        (Transaction tx, Address sender, byte[] runtime) = SelfDestructingSenderTx(toSelf: toSelf);
        UInt256 swept = toSelf ? UInt256.Zero : 1.Ether - MaxGas(tx);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts?[^1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(swept));
            Assert.That(_stateProvider.GetBalance(sender), Is.EqualTo(1.Ether - swept - tx.SpentGas));
            AssertSenderState(sender, runtime);
        }
    }

    [Test]
    public void Execute_PrefixCreatedSenderSelfDestructs_RecordsSenderChangesInBlockAccessList()
    {
        UseBogotaWithFrames();
        (Transaction tx, Address sender, byte[] runtime) = SelfDestructingSenderTx();
        (EthereumTransactionProcessor processor, TracedAccessWorldState state) = TracedProcessor();

        TransactionResult result = Process(processor, tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        BlockAccessListAtIndex? bal = state.GetGeneratingBlockAccessList();
        AccountChangesAtIndex? changes = bal?.GetAccountChanges(sender);
        Assert.That(changes, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.NonceChange?.Value, Is.EqualTo(2UL));
            Assert.That(changes.CodeChange?.Code, Is.EqualTo(runtime));
            UInt256? stored = changes.StorageChanges.TryGetValue(0, out StorageChange slot) ? slot.Value : null;
            Assert.That(stored, Is.EqualTo((UInt256)42));
            Assert.That(changes.BalanceChange?.Value, Is.EqualTo(_stateProvider.GetBalance(sender)));
        }
    }

    [Test]
    public void Execute_PrefixTcreatedSenderSelfDestructs_KeepsOnlyItsBalance()
    {
        UseBogotaWithEip8360();
        (Transaction tx, Address sender, _) = SelfDestructingSenderTx(transient: true);
        UInt256 swept = 1.Ether - MaxGas(tx);
        (EthereumTransactionProcessor processor, TracedAccessWorldState state) = TracedProcessor();

        TransactionResult result = Process(processor, tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AccountChangesAtIndex? changes = state.GetGeneratingBlockAccessList()?.GetAccountChanges(sender);
        Assert.That(changes, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(swept));
            Assert.That(_stateProvider.GetNonce(sender), Is.Zero);
            Assert.That(_stateProvider.IsContract(sender), Is.False);
            Assert.That(_stateProvider.GetBalance(sender), Is.EqualTo(1.Ether - swept - tx.SpentGas));
            Assert.That(changes.NonceChange, Is.Null);
            Assert.That(changes.CodeChange, Is.Null);
            Assert.That(_stateProvider.GetCode(sender).IsEmpty, Is.True);
        }
    }

    [Test]
    public void Execute_CreatedSenderAndChildSelfDestruct_DeletesOnlyChild()
    {
        UseBogotaWithFrames();
        Address factory = TestItem.AddressD;
        byte[] runtime = Prepare.EvmCode.PushData(Observer).Op(Instruction.SELFDESTRUCT).Done;
        byte[] init = Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.SSTORE).ForInitOf(runtime).Done;
        byte[] salt = new byte[32];
        Address child = ContractAddress.From(factory, salt, init);
        DeployContract(factory, Prepare.EvmCode.Create2(init, salt, 7).POP().STOP().Done, 7);
        (Transaction tx, Address sender, byte[] senderRuntime) = SelfDestructingSenderTx(additionalFrames:
        [
            Frame(FrameMode.Default, target: factory, stateGasLimit: 400_000),
            Frame(FrameMode.Sender, target: child)
        ]);
        UInt256 swept = 1.Ether - MaxGas(tx);

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(swept));
            Assert.That(_stateProvider.GetBalance(Observer), Is.EqualTo((UInt256)7));
            Assert.That(_stateProvider.AccountExists(child), Is.False);
            Assert.That(_stateProvider.GetCode(child).IsEmpty, Is.True);
            Assert.That(_stateProvider.GetNonce(child), Is.Zero);
            AssertStorage(child, 0, UInt256.Zero);
            AssertSenderState(sender, senderRuntime);
        }
    }

    [Test]
    public void Execute_Create2SweeperAtSameDepositAddress_SweepsBothDeposits()
    {
        UseBogotaWithFrames();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] init = Prepare.EvmCode.PushData(Recipient).Op(Instruction.SELFDESTRUCT).Done;
        byte[] salt = new byte[32];
        Address deposit = ContractAddress.From(Observer, salt, init);
        DeployContract(Observer, Prepare.EvmCode.Create2(init, salt, UInt256.Zero).POP().STOP().Done);

        for (ulong nonce = 0; nonce < 2; nonce++)
        {
            _stateProvider.AddToBalanceAndCreateIfNotExists(deposit, 1.Ether, Spec);
            _stateProvider.Commit(Spec);
            Transaction tx = FrameTx(nonce, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer, stateGasLimit: 400_000));

            TransactionResult result = Process(tx);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
                Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo((nonce + 1) * 1.Ether));
                Assert.That(_stateProvider.AccountExists(deposit), Is.False);
            }
        }
    }

    [Test]
    public void Execute_PrefixCreatedDelegatedSenderSelfDestructs_KeepsDelegationAndRejectsReplay()
    {
        UseBogotaWithFrames(eip7851: true);
        (Transaction tx, Address sender, byte[] indicator) = SelfDestructingSenderTx(wallet: Observer);

        AssertSelfDestructReplayRejected(tx, sender, indicator, sponsor: null, nextBlock: false);
    }

    private (Transaction Tx, Address Sender, byte[] Code) SelfDestructingSenderTx(
        FrameMode mode = FrameMode.Sender, Address? sponsor = null, bool toSelf = false, Address? wallet = null,
        bool transient = false, params TxFrame[] additionalFrames)
    {
        FrameFlags approval = sponsor is null ? FrameFlags.ApproveExecutionAndPayment : FrameFlags.ApproveExecution;
        Prepare beneficiary = toSelf ? Prepare.EvmCode.Op(Instruction.ADDRESS) : Prepare.EvmCode.PushData(Recipient);
        byte[] runtime = BranchOnStackTop(Prepare.EvmCode.CALLDATASIZE().Done,
            whenTrue: beneficiary.Op(Instruction.SELFDESTRUCT).Done,
            whenFalse: ApproveCode(approval));
        byte[] init;
        if (wallet is null)
        {
            Prepare setup = transient ? Prepare.EvmCode : Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.SSTORE);
            init = setup.ForInitOf(runtime).Done;
        }
        else
        {
            DeployContract(wallet, runtime);
            init = Prepare.EvmCode.SETSELFDELEGATE(wallet).Done;
            runtime = Eip7851Constants.CreateEcdsaDisabledDelegation(wallet);
        }

        Address factory = TestItem.AddressF;
        byte[] salt = new byte[32];
        Address sender = transient ? ContractAddress.FromTransientCreate(factory, salt, init) : ContractAddress.From(factory, salt, init);
        Prepare create = transient ? Prepare.EvmCode.TCreate(init, salt, UInt256.Zero) : Prepare.EvmCode.Create2(init, salt, UInt256.Zero);
        DeployContract(factory, create.POP().STOP().Done);
        if (sponsor is not null) DeployContract(sponsor, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);
        _stateProvider.CreateAccount(sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        TxFrame deploy = Frame(FrameMode.Default, target: factory, stateGasLimit: 400_000);
        TxFrame[] verify = sponsor is null
            ? [SelfVerifyFrame()]
            : [Frame(FrameMode.Verify, approval, stateGasLimit: 0), Frame(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, stateGasLimit: 0)];
        Transaction tx = FrameTx(0, [deploy, .. verify, Frame(mode, target: sender, data: [1]), .. additionalFrames]);
        tx.SenderAddress = sender;
        return (tx, sender, runtime);
    }

    private void AssertSenderState(Address sender, byte[] runtime)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider.GetNonce(sender), Is.EqualTo(2UL));
            Assert.That(_stateProvider.GetCode(sender), Is.SequenceEqualTo(runtime));
            AssertStorage(sender, 0, 42);
        }
    }

    private void AssertSelfDestructReplayRejected(Transaction tx, Address sender, byte[] expectedCode, Address? sponsor, bool nextBlock)
    {
        UInt256 swept = sponsor is null ? 1.Ether - MaxGas(tx) : 1.Ether;
        FrameReceiptTracer tracer = new();
        TransactionResult first = Process(tx, tracer: tracer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.TransactionExecuted, Is.True, first.ErrorDescription);
            Assert.That(tracer.FrameReceipts?[0].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts?[^1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(swept));
        }

        ulong nonce = _stateProvider.GetNonce(sender);
        ReadOnlyMemory<byte> code = _stateProvider.GetCode(sender);
        _stateProvider.AddToBalanceAndCreateIfNotExists(sender, 1.Ether, Spec);
        _stateProvider.Commit(Spec);
        Address payer = sponsor ?? sender;
        UInt256 payerBalance = _stateProvider.GetBalance(payer);
        TransactionResult replay;
        if (nextBlock)
        {
            _stateProvider.CommitTree(1);
            Block block = Build.A.Block.WithNumber(2).WithBaseFeePerGas(0).WithBeneficiary(Beneficiary)
                .WithTransactions(tx).WithGasLimit(30_000_000).TestObject;
            replay = _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance);
        }
        else
        {
            replay = Process(tx);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nonce, Is.EqualTo(2UL));
            Assert.That(code, Is.SequenceEqualTo(expectedCode));
            Assert.That(replay.TransactionExecuted, Is.False);
            Assert.That(replay.Error, Is.EqualTo(TransactionResult.ErrorType.TransactionNonceTooLow));
            Assert.That(_stateProvider.GetBalance(payer), Is.EqualTo(payerBalance));
        }
    }
}
