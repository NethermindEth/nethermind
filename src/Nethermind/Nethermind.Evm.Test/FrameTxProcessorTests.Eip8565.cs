// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>An EIP-8565 vouch lasts across the frames of a transaction and goes with a failed frame or an unrolled batch.</summary>
/// <remarks><see cref="Recipient"/> holds code and a known key: it vouches for a hash in one frame, and
/// <see cref="Observer"/> stores, in a later frame, the word ecRecover returns for that vouch input to its slot 0.</remarks>
public partial class FrameTxProcessorTests
{
    private static readonly byte[] RecipientVouchInput = Eip8151Tests.VouchInput(Eip8151Tests.CreateInput(TestItem.PrivateKeyC)[..32], TestItem.AddressC);

    [Test]
    public void Execute_VouchInAFrame_ServesEcRecoverInALaterFrame()
    {
        UseEip8565();
        DeployContract(Recipient, VouchCode(Eip8151Tests.VouchKey(RecipientVouchInput)).Op(Instruction.STOP).Done);
        DeployContract(Observer, RecordEcRecoverCode(RecipientVouchInput));
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient),
            Frame(FrameMode.Sender, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AssertStorage(Observer, 0, AddressAsWord(Recipient));
    }

    [Test]
    public void Execute_VouchInAnAtomicBatch_GoesWithTheUnroll([Values] bool batchFails)
    {
        UseEip8565();
        Address terminator = TestItem.AddressD;
        DeployContract(Recipient, VouchCode(Eip8151Tests.VouchKey(RecipientVouchInput)).Op(Instruction.STOP).Done);
        DeployContract(terminator, batchFails ? RevertWithWord(0) : Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Observer, RecordEcRecoverCode(RecipientVouchInput));
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, FrameFlags.AtomicBatch, target: Recipient),
            Frame(FrameMode.Sender, target: terminator),
            Frame(FrameMode.Sender, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AssertStorage(Observer, 0, batchFails ? UInt256.Zero : AddressAsWord(Recipient));
    }

    [Test]
    public void Execute_VouchInAFrame_GoesWithTheFrameRevert([Values] bool frameReverts)
    {
        UseEip8565();
        Prepare vouch = VouchCode(Eip8151Tests.VouchKey(RecipientVouchInput));
        DeployContract(Recipient, (frameReverts ? vouch.PushData(0).PushData(0).Op(Instruction.REVERT) : vouch.Op(Instruction.STOP)).Done);
        DeployContract(Observer, RecordEcRecoverCode(RecipientVouchInput));
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient),
            Frame(FrameMode.Sender, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AssertStorage(Observer, 0, frameReverts ? UInt256.Zero : AddressAsWord(Recipient));
    }

    private void UseEip8565()
    {
        _spec.IsEip8151Enabled = true;
        _spec.IsEip8565Enabled = true;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
    }

    private static Prepare VouchCode(byte[] key) => Prepare.EvmCode.PushData(UInt256.One).PushData(key).Op(Instruction.VOUCH);

    /// <summary>Stores to slot 0 the word ecRecover leaves at the output for <paramref name="input"/>, zero for empty output.</summary>
    private static byte[] RecordEcRecoverCode(byte[] input) => Prepare.EvmCode
        .StoreDataInMemory(0, input)
        .PushData(32).PushData(input.Length).PushData(input.Length).PushData(0)
        .PushData(ECRecoverPrecompile.Address).PushData(50_000).Op(Instruction.STATICCALL).Op(Instruction.POP)
        .PushData(input.Length).Op(Instruction.MLOAD).PushData(0).Op(Instruction.SSTORE)
        .Op(Instruction.STOP).Done;
}
