// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>An EIP-8565 vouch lasts across the frames of a transaction and goes with a failed frame or an unrolled batch.</summary>
/// <remarks><see cref="Recipient"/> holds code and a known key: it vouches for its own signature in one frame, and
/// <see cref="Observer"/> stores, in a later frame, the word ecRecover returns for that signature to its slot 0.</remarks>
public partial class FrameTxProcessorTests
{
    private static readonly byte[] RecipientSignature = Eip8151Tests.CreateInput(TestItem.PrivateKeyC);

    /// <remarks>The EIP-8151 transient-storage vouch, which applies without EIP-8565, is discarded between frames.</remarks>
    [Test]
    public void Execute_VouchInAFrame_ServesEcRecoverInALaterFrame([Values] bool eip8565)
    {
        UseEip8565(eip8565);
        byte[] vouch = eip8565
            ? VouchCode(Eip8151Tests.VouchKey(RecipientSignature)).Op(Instruction.STOP).Done
            : Prepare.EvmCode.PushData(UInt256.One).PushData(TransientVouchSlot(RecipientSignature)).Op(Instruction.TSTORE).Op(Instruction.STOP).Done;
        DeployContract(Recipient, vouch);
        DeployContract(Observer, RecordEcRecoverCode(RecipientSignature));
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient),
            Frame(FrameMode.Sender, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AssertStorage(Observer, 0, eip8565 ? AddressAsWord(Recipient) : UInt256.Zero);
    }

    [Test]
    public void Execute_VouchInAnAtomicBatch_GoesWithTheUnroll([Values] bool batchFails)
    {
        UseEip8565(true);
        Address terminator = TestItem.AddressD;
        DeployContract(Recipient, VouchCode(Eip8151Tests.VouchKey(RecipientSignature)).Op(Instruction.STOP).Done);
        DeployContract(terminator, batchFails ? RevertWithWord(0) : Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Observer, RecordEcRecoverCode(RecipientSignature));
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
        UseEip8565(true);
        Prepare vouch = VouchCode(Eip8151Tests.VouchKey(RecipientSignature));
        DeployContract(Recipient, (frameReverts ? vouch.PushData(0).PushData(0).Op(Instruction.REVERT) : vouch.Op(Instruction.STOP)).Done);
        DeployContract(Observer, RecordEcRecoverCode(RecipientSignature));
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient),
            Frame(FrameMode.Sender, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AssertStorage(Observer, 0, frameReverts ? UInt256.Zero : AddressAsWord(Recipient));
    }

    private void UseEip8565(bool enabled)
    {
        _spec.IsEip8151Enabled = true;
        _spec.IsEip8565Enabled = enabled;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
    }

    private static Prepare VouchCode(byte[] key) => Prepare.EvmCode.PushData(UInt256.One).PushData(key).Op(Instruction.VOUCH);

    /// <summary>The EIP-8151 transient-storage slot under which an account vouches for <paramref name="input"/>.</summary>
    private static byte[] TransientVouchSlot(byte[] input) =>
        Keccak.Compute(Bytes.Concat(Eip8151Constants.VouchPrefix.ToArray(), input)).BytesToArray();

    /// <summary>Stores to slot 0 the word ecRecover leaves at the output for <paramref name="input"/>, zero for empty output.</summary>
    private static byte[] RecordEcRecoverCode(byte[] input) => Prepare.EvmCode
        .StoreDataInMemory(0, input)
        .PushData(32).PushData(input.Length).PushData(input.Length).PushData(0)
        .PushData(ECRecoverPrecompile.Address).PushData(50_000).Op(Instruction.STATICCALL).Op(Instruction.POP)
        .PushData(input.Length).Op(Instruction.MLOAD).PushData(0).Op(Instruction.SSTORE)
        .Op(Instruction.STOP).Done;
}
