// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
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

    private static readonly byte[] SenderSignature = Eip8151Tests.CreateInput(TestItem.PrivateKeyA);

    private static byte[] DefaultVouchData(UInt256 value) =>
        [Eip8141Constants.VouchSelector, .. Eip8151Tests.VouchKey(SenderSignature), .. value.ToBigEndian()];

    private void UseDefaultVouch(bool enabled = true)
    {
        UseBogotaWithFrames(eip7851: true);
        _spec.IsEip8151Enabled = true;
        _spec.IsEip8565Enabled = enabled;
    }

    public enum DefaultVouchCase
    {
        Vouches,
        DataTooShort,
        DataTooLong,
        ClearedByZero,
        UnrolledWithItsBatch,
        Eip8565Disabled,
    }

    [Test]
    public void Execute_DefaultCodeVouch_ServesEcRecoverInALaterFrame([Values] DefaultVouchCase vouchCase)
    {
        UseDefaultVouch(vouchCase != DefaultVouchCase.Eip8565Disabled);
        byte[] accountKey = AccountKey(40);
        SetUpKeyedSender(accountKey);
        DeployContract(Recipient, RevertWithWord(0));
        DeployContract(Observer, RecordEcRecoverCode(SenderSignature));
        byte[] data = DefaultVouchData(UInt256.One);
        TxFrame[] vouchFrames = vouchCase switch
        {
            DefaultVouchCase.DataTooShort => [Frame(FrameMode.Sender, data: data[..^1])],
            DefaultVouchCase.DataTooLong => [Frame(FrameMode.Sender, data: [.. data, 0])],
            DefaultVouchCase.ClearedByZero => [Frame(FrameMode.Sender, data: data), Frame(FrameMode.Sender, data: DefaultVouchData(UInt256.Zero))],
            DefaultVouchCase.UnrolledWithItsBatch => [Frame(FrameMode.Sender, FrameFlags.AtomicBatch, data: data), Frame(FrameMode.Sender, target: Recipient)],
            _ => [Frame(FrameMode.Sender, data: data)],
        };
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(FrameTx(nonce: 0, [KeyProof(accountKey), SelfVerifyFrame(), .. vouchFrames, Frame(FrameMode.Sender, target: Observer)]), tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        TxFrameReceipt vouch = tracer.FrameReceipts![2];
        bool wrongLength = vouchCase is DefaultVouchCase.DataTooShort or DefaultVouchCase.DataTooLong;
        ulong expectedGas = wrongLength || vouchCase == DefaultVouchCase.Eip8565Disabled
            ? Eip8038Constants.WarmAccess
            : 3 * Eip8038Constants.WarmAccess + Eip8565Constants.VouchGasCost;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vouch.Status, Is.EqualTo(wrongLength ? TxFrameReceipt.StatusFailure : TxFrameReceipt.StatusSuccess));
            Assert.That(vouch.ExecutionGasUsed, Is.EqualTo(expectedGas));
            Assert.That(vouch.StateGasUsed, Is.Zero);
            Assert.That(vouch.Logs, Is.Empty);
            Assert.That(tracer.FrameReceipts[^1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess), "observer");
            AssertStorage(Observer, 0, vouchCase == DefaultVouchCase.Vouches ? AddressAsWord(Sender) : UInt256.Zero);
        }
    }

    [TestCase(Eip8565Constants.VouchGasCost, true)]
    [TestCase(Eip8565Constants.VouchGasCost - 1, false)]
    public void Execute_DefaultCodeVouch_HaltsWhenItsGasRunsOut(ulong vouchGas, bool succeeds)
    {
        UseDefaultVouch();
        SetUpSender(delegatedToDefaultAccount: false);
        ulong gasLimit = Eip8038Constants.WarmAccess + vouchGas;
        TxFrame vouch = new(FrameMode.Sender, FrameFlags.None, target: null, executionGasLimit: gasLimit, stateGasLimit: 0, UInt256.Zero, DefaultVouchData(UInt256.One));
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(SelfSignedFrameTx(vouch), tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(succeeds ? TxFrameReceipt.StatusSuccess : TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[^1].ExecutionGasUsed, Is.EqualTo(gasLimit));
        }
    }

    [Test]
    public void Execute_DefaultCodeVouchWithoutTheSenderKeyProven_RevertsAfterWalletApproval()
    {
        UseDefaultVouch();
        SetUpKeyedSender(AccountKey(40));
        Address wallet = TestItem.AddressF;
        _stateProvider.InsertCode(Sender, Eip7851Constants.CreateEcdsaDisabledDelegation(wallet), Spec);
        DeployContract(wallet, BranchOnStackTop(Prepare.EvmCode.CALLDATASIZE().Done,
            Prepare.EvmCode.SETSELFDELEGATE(Eip8141Constants.DefaultAccountAddress).Done,
            ApproveCode(FrameFlags.ApproveExecutionAndPayment)));
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, data: [1]),
            Frame(FrameMode.Sender, data: DefaultVouchData(UInt256.One))), tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[2].ExecutionGasUsed, Is.EqualTo(Eip8038Constants.WarmAccess + 2 * Eip8038Constants.ColdStorageAccess));
        }
    }
}
