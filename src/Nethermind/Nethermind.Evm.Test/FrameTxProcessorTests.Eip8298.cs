// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>EIP-8298 <c>SETCODEFROM</c> in frame transactions, where each frame's top-level end writes its pending code hashes.</summary>
public partial class FrameTxProcessorTests
{
    private static readonly Address CodeSource = TestItem.AddressF;
    private static readonly byte[] CodeSourceCode = Prepare.EvmCode.PushData(7).PushData(0).Op(Instruction.SSTORE).STOP().Done;
    private static readonly byte[] AdoptingCode = Prepare.EvmCode.SETCODEFROM(CodeSource).POP().STOP().Done;

    private void EnableEip8298WithCodeSource()
    {
        _spec.IsEip8298Enabled = true;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(CodeSource, CodeSourceCode);
    }

    [Test]
    [Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE")]
    public void Execute_Eip8298_LaterFrameRunsTheCodeAnEarlierFrameAdopted()
    {
        EnableEip8298WithCodeSource();
        DeployContract(Observer, AdoptingCode);

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Sender, target: Observer)), tracer: tracer);

        _stateProvider.Get(new StorageCell(Observer, UInt256.Zero), out UInt256 stored);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(_stateProvider.GetCodeHash(Observer), Is.EqualTo(Keccak.Compute(CodeSourceCode).ValueHash256));
            Assert.That(stored, Is.EqualTo((UInt256)7), "the later frame ran the adopted code");
        }
    }

    [Test]
    [Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE")]
    public void Execute_Eip8298_RevertedFrameDiscardsItsRecording()
    {
        EnableEip8298WithCodeSource();
        byte[] prefix = Prepare.EvmCode.SETCODEFROM(CodeSource).POP().Op(Instruction.CALLDATASIZE).Done;
        int revertAt = prefix.Length + 4;
        byte[] adoptsAndRevertsOnData = [.. prefix, .. Prepare.EvmCode.PushData(revertAt).Op(Instruction.JUMPI).STOP()
            .Op(Instruction.JUMPDEST).Revert(0, 0).Done];
        DeployContract(Observer, adoptsAndRevertsOnData);
        DeployContract(Recipient, Prepare.EvmCode.STOP().Done);

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer, data: [1]), Frame(FrameMode.Sender, target: Recipient)), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(_stateProvider.GetCodeHash(Observer), Is.EqualTo(Keccak.Compute(adoptsAndRevertsOnData).ValueHash256),
                "the reverted frame's recording is not written by the next successful frame");
        }
    }

    [Test]
    [Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE")]
    public void Execute_Eip8298_FailedAtomicBatchRollsBackAnAdoptedCode([Values] bool laterFrameAdoptsAgain)
    {
        EnableEip8298WithCodeSource();
        DeployContract(Observer, AdoptingCode);
        DeployContract(Recipient, Prepare.EvmCode.Revert(0, 0).Done);

        FrameReceiptTracer tracer = new();
        TxFrame[] frames = laterFrameAdoptsAgain
            ? [SelfVerifyFrame(), Frame(FrameMode.Sender, FrameFlags.AtomicBatch, Observer), Frame(FrameMode.Sender, target: Recipient), Frame(FrameMode.Sender, target: Observer)]
            : [SelfVerifyFrame(), Frame(FrameMode.Sender, FrameFlags.AtomicBatch, Observer), Frame(FrameMode.Sender, target: Recipient)];
        TransactionResult result = Process(FrameTx(nonce: 0, frames), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure), "the batch failed");
            Assert.That(_stateProvider.GetCodeHash(Observer),
                Is.EqualTo((laterFrameAdoptsAgain ? Keccak.Compute(CodeSourceCode) : Keccak.Compute(AdoptingCode)).ValueHash256));
        }
    }
}
