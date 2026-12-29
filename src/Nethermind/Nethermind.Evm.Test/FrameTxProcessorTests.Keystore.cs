// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public partial class FrameTxProcessorTests
{
    private static readonly PrivateKey WalletKey = TestItem.PrivateKeyC;
    private static readonly PrivateKey SecondWalletKey = TestItem.PrivateKeyD;
    private static readonly Address OtherAuthenticator = TestItem.AddressE;
    private static readonly Address KeyedAccount = TestItem.AddressD;
    private static readonly Address SignatureChecker = new("0x0000000000000000000000000000000000c11271");
    private const int SignatureLength = 65;

    private void DeployKeystore() => Eip8141KeystoreContracts.Deploy(_stateProvider, Spec);

    private void AddSigner(Address account, PrivateKey key, byte config = 0, Address? authenticator = null) =>
        Eip8141KeystoreContracts.AddRow(_stateProvider, Spec, account, Eip8141KeystoreContracts.KeyId(key.Address), config, authenticator);

    private void SetUpKeyedAccount(Address account, UInt256 balance = default)
    {
        DeployContract(account, DefaultAccountDelegation(ecdsaDisabled: true), balance);
        AddSigner(account, WalletKey);
    }

    private void SetUpKeyedSender()
    {
        UseBogotaWithFrames(eip7851: true);
        DeployKeystore();
        SetUpKeyedAccount(Sender, 1.Ether);
    }

    private static byte[] WalletAuth => Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address);

    private static TxFrame KeyedVerifyFrame(byte[] auth, ulong gasLimit = 200_000, FrameFlags flags = FrameFlags.ApproveExecutionAndPayment) =>
        new(FrameMode.Verify, flags, target: null, gasLimit, UInt256.Zero, auth);

    private static Transaction KeyedFrameTx(ulong nonce, byte[] auth, params TxFrame[] frames) =>
        KeyedFrameTx(nonce, WalletKey, auth, frames);

    private static Transaction KeyedFrameTx(ulong nonce, PrivateKey signer, byte[] auth, params TxFrame[] frames)
    {
        Transaction tx = FrameTx(nonce, [FrameTxTestFrames.Secp256k1Proof(signer.Address), KeyedVerifyFrame(auth), .. frames]);
        FrameTxTestFrames.SignSecp256k1(tx, signer);
        return tx;
    }

    private static byte[] MessageSignature(PrivateKey key, Address account, byte[] hash)
    {
        ValueHash256 message = Eip8141DefaultCode.ComputeCallMessage(account, hash);
        Signature signature = new Ecdsa().Sign(key, message);
        return [.. signature.Bytes, (byte)(signature.RecoveryId + 27)];
    }

    private static byte[] IsValidSignatureData(byte[] hash, byte[] auth, int offset = 64)
    {
        byte[] data = new byte[4 + 32 + 32 + 32 + (auth.Length + 31) / 32 * 32];
        BinaryPrimitives.WriteUInt32BigEndian(data, Eip8141Constants.Erc1271Selector);
        hash.CopyTo(data, 4);
        data[4 + 32 + 31] = (byte)offset;
        data[4 + 64 + 31] = (byte)auth.Length;
        auth.CopyTo(data, 4 + 96);
        return data;
    }

    private static byte[] SignedIsValidSignatureData(PrivateKey key, Address account, byte[] hash) =>
        IsValidSignatureData(hash, Eip8141KeystoreContracts.SignatureAuth(MessageSignature(key, account, hash)));

    private static byte[] ValidIsValidSignatureData(Address account) =>
        SignedIsValidSignatureData(WalletKey, account, Keccak.Compute("permit"u8).BytesToArray());

    private static byte[] VouchData(byte[] vouchKey, UInt256 value) =>
        [Eip8141Constants.VouchSelector, .. vouchKey, .. value.ToBigEndian()];

    private static byte[] VouchInput(byte[] hash, Address account) => EcRecoverInput(hash, 27, UInt256.Zero, AddressAsWord(account));

    private static byte[] EcRecoverInput(byte[] hash, in UInt256 v, in UInt256 r, in UInt256 s) =>
        [.. hash, .. v.ToBigEndian(), .. r.ToBigEndian(), .. s.ToBigEndian()];

    private static byte[] Padded(uint selector, int length = 32)
    {
        byte[] word = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(word, selector);
        return word;
    }

    private static UInt256 Word(byte[] bytes) => new(bytes, isBigEndian: true);

    /// <summary>Code that makes the call to <paramref name="target"/> with <paramref name="input"/> and gas <paramref name="gas"/>, storing whether
    /// it succeeded at slot 1, the first word of its output at slot 0 and the size of its output at slot 2.</summary>
    private static byte[] CallAndStoreCode(Address target, byte[] input, bool isStatic = false, Instruction callType = Instruction.CALL, long gas = 1_000_000)
    {
        int outputOffset = (input.Length + 31) / 32 * 32;
        Prepare code = Prepare.EvmCode.StoreDataInMemory(0, input).PushData(32).PushData(outputOffset).PushData(input.Length).PushData(0);
        if (isStatic) callType = Instruction.STATICCALL;
        if (callType is Instruction.CALL or Instruction.CALLCODE) code.PushData(0);
        return code.PushData(target).PushData(gas).Op(callType)
            .PushData(1).Op(Instruction.SSTORE)
            .PushData(outputOffset).Op(Instruction.MLOAD).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.RETURNDATASIZE).PushData(2).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done;
    }

    private static TxFrame CheckerFrame(Address? target = null) =>
        new(FrameMode.Sender, FrameFlags.None, target ?? SignatureChecker, 1_000_000, 1_000_000, UInt256.Zero, Array.Empty<byte>());

    private void DeploySignatureChecker(Address target, byte[] input, bool isStatic = false, Instruction callType = Instruction.CALL, long gas = 1_000_000) =>
        DeployContract(SignatureChecker, CallAndStoreCode(target, input, isStatic, callType, gas));

    private void AssertCallResult(bool succeeded, UInt256 output, int outputSize, string? message = null)
    {
        using (Assert.EnterMultipleScope())
        {
            AssertStorage(SignatureChecker, 1, succeeded ? UInt256.One : UInt256.Zero, message is null ? "call succeeded" : $"call succeeded: {message}");
            AssertStorage(SignatureChecker, 0, output, message);
            AssertStorage(SignatureChecker, 2, (UInt256)outputSize, message is null ? "output size" : $"output size: {message}");
        }
    }

    private bool KeystoreAccessed(TracedAccessWorldState state) =>
        state.GetGeneratingBlockAccessList()!.GetAccountChanges(Eip8141Constants.KeystoreAddress) is not null;

    private sealed class ActionRecorder : TxTracer
    {
        public override bool IsTracingActions => true;

        public List<(Address From, Address To, ExecutionType Type, ulong Gas)> Actions { get; } = [];

        public List<(ulong GasLeft, byte[] Output)> Ends { get; } = [];

        public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false) =>
            Actions.Add((from, to, callType, gas));

        public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output) => Ends.Add((gas, output.ToArray()));

        public List<EvmExceptionType> Errors { get; } = [];

        public override void ReportActionError(EvmExceptionType evmExceptionType) => Errors.Add(evmExceptionType);
    }

    [Test]
    public void Execute_KeyedAccountWithAFullKey_ApprovesOnTheKeystoresAnswer([Values] bool splitScopes, [Values] bool noScope)
    {
        SetUpKeyedSender();
        FrameFlags flags = noScope ? FrameFlags.None : FrameFlags.ApproveExecution;
        TxFrame[] verifyFrames = splitScopes
            ? [KeyedVerifyFrame(WalletAuth, flags: flags), KeyedVerifyFrame(WalletAuth, flags: FrameFlags.ApprovePayment)]
            : [KeyedVerifyFrame(WalletAuth, flags: noScope ? FrameFlags.None : FrameFlags.ApproveExecutionAndPayment)];
        Transaction tx = FrameTx(0, [FrameTxTestFrames.Secp256k1Proof(WalletKey.Address), .. verifyFrames, Frame(FrameMode.Sender, target: Recipient, value: 5)]);
        FrameTxTestFrames.SignSecp256k1(tx, WalletKey);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(!noScope), result.ErrorDescription);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(noScope ? UInt256.Zero : (UInt256)5));
            if (!noScope) Assert.That(tracer.FrameReceipts![1].ExecutionGasUsed, Is.GreaterThan(Eip8038Constants.WarmAccess + Eip8038Constants.ColdAccountAccess), "the verify frame paid for the call to the Keystore");
        }
    }

    public enum KeyedAccountRefusal
    {
        UnknownKey,
        NonZeroConfig,
        WrongAuthenticator,
        KeyDidNotSign,
        NoAuth,
        AuthenticatorUnknown,
        KeystoreWithoutCode,
        KeystoreReverts,
        KeystoreAnswersTooShort,
        KeystoreAnswersTooLong,
        KeystoreAnswersZeroId,
        KeystoreAnswersNonZeroConfig,
        KeystoreAccepts,
    }

    private static byte[] KeystoreStub(KeyedAccountRefusal refusal) => refusal switch
    {
        KeyedAccountRefusal.KeystoreReverts => Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done,
        KeyedAccountRefusal.KeystoreAnswersTooShort => StubAnswering(1, 0, 32),
        KeyedAccountRefusal.KeystoreAnswersTooLong => StubAnswering(1, 0, 96),
        KeyedAccountRefusal.KeystoreAnswersZeroId => StubAnswering(0, 0, 64),
        KeyedAccountRefusal.KeystoreAnswersNonZeroConfig => StubAnswering(1, 1, 64),
        _ => StubAnswering(1, 0, 64),
    };

    private static byte[] StubAnswering(int id, int config, int size) =>
        Prepare.EvmCode.PushData(id).PushData(0).Op(Instruction.MSTORE).PushData(config).PushData(32).Op(Instruction.MSTORE)
            .PushData(size).PushData(0).Op(Instruction.RETURN).Done;

    [Test]
    public void Execute_KeyedAccount_IsApprovedOnlyWhenTheKeystoreAnswersWithAFullKey([Values] KeyedAccountRefusal refusal)
    {
        UseBogotaWithFrames(eip7851: true);
        bool realKeystore = refusal <= KeyedAccountRefusal.AuthenticatorUnknown;
        if (realKeystore) DeployKeystore();
        else if (refusal != KeyedAccountRefusal.KeystoreWithoutCode) DeployContract(Eip8141Constants.KeystoreAddress, KeystoreStub(refusal));
        DeployContract(Sender, DefaultAccountDelegation(ecdsaDisabled: true), 1.Ether);
        if (realKeystore && refusal != KeyedAccountRefusal.UnknownKey)
        {
            AddSigner(Sender, WalletKey, config: refusal == KeyedAccountRefusal.NonZeroConfig ? (byte)1 : (byte)0,
                authenticator: refusal == KeyedAccountRefusal.WrongAuthenticator ? OtherAuthenticator : null);
        }

        byte[] auth = refusal switch
        {
            KeyedAccountRefusal.NoAuth => [],
            KeyedAccountRefusal.AuthenticatorUnknown => [.. OtherAuthenticator.Bytes, .. Eip8141KeystoreContracts.KeyId(WalletKey.Address)],
            _ => WalletAuth,
        };
        PrivateKey signer = refusal == KeyedAccountRefusal.KeyDidNotSign ? SecondWalletKey : WalletKey;

        TransactionResult result = Process(KeyedFrameTx(0, signer, auth, Frame(FrameMode.Sender, target: Recipient, value: 5)));

        bool accepted = refusal == KeyedAccountRefusal.KeystoreAccepts;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(accepted), result.ErrorDescription);
            if (!accepted) Assert.That(result.ErrorDescription, Does.Contain("VERIFY frame reverted"));
            Assert.That(_stateProvider.GetNonce(Sender), accepted ? Is.EqualTo(1UL) : Is.Zero);
        }
    }

    [Test]
    public void Execute_KeyedAccountWithAKeyThatSignedAndWasNeverAdded_IsNotApproved()
    {
        SetUpKeyedSender();

        TransactionResult result = Process(KeyedFrameTx(0, SecondWalletKey, Eip8141KeystoreContracts.TransactionAuth(SecondWalletKey.Address)));

        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void Execute_KeyedAccountVerifyFrameShortOfTheKeystoreCharge_InvalidatesTheTransaction()
    {
        SetUpKeyedSender();
        ulong charge = Eip8141Constants.KeystoreCallBaseGas
            + Eip8141Constants.KeystoreCallWordGas * (ulong)((Eip8141DefaultCode.AuthenticateTransactionInputLength(WalletAuth.Length) + 31) / 32)
            + Eip8038Constants.ColdAccountAccess;
        Transaction tx = FrameTx(0, [FrameTxTestFrames.Secp256k1Proof(WalletKey.Address), KeyedVerifyFrame(WalletAuth, Eip8038Constants.WarmAccess + charge - 1)]);
        FrameTxTestFrames.SignSecp256k1(tx, WalletKey);

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void ComputeCallMessage_IsTheKeccak256OfTheErc191PrefixTheAccountAndTheHash([Values(3, 32, 234, 235, 1000)] int length)
    {
        byte[] hash = Enumerable.Repeat((byte)0x5a, length).ToArray();

        ValueHash256 message = Eip8141DefaultCode.ComputeCallMessage(KeyedAccount, hash);

        Assert.That(message, Is.EqualTo(ValueKeccak.Compute([0x19, 0x00, .. KeyedAccount.Bytes, .. hash])));
    }

    [Test]
    public void Execute_CodelessSenderVerifyFrameWithAuth_IsNotApproved()
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender([]);
        Transaction tx = FrameTx(0, [FrameTxTestFrames.Secp256k1Proof(Sender), KeyedVerifyFrame([1])]);
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.False);
    }

    private ulong IsValidSignatureFrameGas(byte[] data, ulong? frameGasLimit, bool keystoreWarm, out FrameReceiptTracer tracer, out bool keystoreAccessed)
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(KeyedAccount, DefaultAccountDelegation(ecdsaDisabled: true));
        (EthereumTransactionProcessor processor, TracedAccessWorldState state) = TracedProcessor();
        TxFrame call = new(FrameMode.Sender, FrameFlags.None, KeyedAccount, frameGasLimit ?? 200_000, DefaultFrameStateGasLimit, UInt256.Zero, data);
        TxFrame[] frames = keystoreWarm
            ? [SelfVerifyFrame(), Frame(FrameMode.Sender, target: KeyedAccount, data: data), call]
            : [SelfVerifyFrame(), call];
        tracer = new();

        Assert.That(Process(processor, FrameTx(0, frames), tracer: tracer).TransactionExecuted, Is.True);

        keystoreAccessed = KeystoreAccessed(state);
        return tracer.FrameReceipts![^1].ExecutionGasUsed;
    }

    private static ulong KeystoreCallCharge(int authLength, bool keystoreWarm, bool transaction = false) =>
        Eip8141Constants.KeystoreCallBaseGas + Eip8141Constants.KeystoreCallWordGas * (ulong)((transaction ? 4 : 5) + (authLength + 31) / 32)
        + (keystoreWarm ? Eip8038Constants.WarmAccess : Eip8038Constants.ColdAccountAccess);

    [Test]
    public void Execute_KeystoreReadsKeyedPayerBalance_ChargesWarmAccessAfterFrameEntry()
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecution));
        byte[] readBalance = Prepare.EvmCode.Op(Instruction.CALLER).Op(Instruction.BALANCE).Op(Instruction.POP).Done;
        DeployContract(Eip8141Constants.KeystoreAddress, [.. readBalance, .. StubAnswering(1, 0, 64)]);
        SetUpKeyedAccount(KeyedAccount, 1.Ether);
        Transaction tx = FrameTx(0, Frame(FrameMode.Verify, FrameFlags.ApproveExecution),
            Frame(FrameMode.Verify, FrameFlags.ApprovePayment, KeyedAccount, data: WalletAuth));
        using FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        const ulong readBalanceGas = GasCostOf.Base + Eip8038Constants.WarmAccess + GasCostOf.Base;
        const ulong answerGas = 6 * GasCostOf.VeryLow + 2 * (GasCostOf.VeryLow + GasCostOf.Memory);
        ulong expected = Eip8038Constants.ColdAccountAccess + KeystoreCallCharge(WalletAuth.Length, keystoreWarm: false, transaction: true)
            + readBalanceGas + answerGas;
        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider.GetBalance(KeyedAccount), Is.EqualTo(1.Ether - (UInt256)tracer.GasSpent));
            Assert.That(tracer.FrameReceipts?[1].ExecutionGasUsed, Is.EqualTo(expected));
        }
    }

    [Test]
    public void Execute_IsValidSignatureFrame_ChargesTheKeystoreCallAsOneChargeAndHaltsOneUnitBelowIt([Values] bool keystoreWarm, [Values] bool oneBelow)
    {
        byte[] auth = Eip8141KeystoreContracts.SignatureAuth(new byte[SignatureLength]);
        byte[] data = IsValidSignatureData(Keccak.Compute("permit"u8).BytesToArray(), auth);
        ulong entry = keystoreWarm ? Eip8038Constants.WarmAccess : Eip8038Constants.ColdAccountAccess;
        ulong exact = entry + KeystoreCallCharge(auth.Length, keystoreWarm);

        ulong gasUsed = IsValidSignatureFrameGas(data, oneBelow ? exact - 1 : exact, keystoreWarm, out FrameReceiptTracer tracer, out bool keystoreAccessed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(oneBelow ? TxFrameReceipt.StatusFailure : TxFrameReceipt.StatusSuccess));
            Assert.That(gasUsed, Is.EqualTo(exact - (oneBelow ? 1UL : 0UL)));
            Assert.That(keystoreAccessed, Is.EqualTo(keystoreWarm || !oneBelow), "KEYSTORE is not accessed when the charge cannot be paid");
        }
    }

    [Test]
    public void Execute_CallToKeyedAccount_HaltsWhenTheKeystoreChargeCannotBePaid([Values] bool paid)
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(KeyedAccount, DefaultAccountDelegation(ecdsaDisabled: true));
        byte[] data = IsValidSignatureData(Keccak.Compute("permit"u8).BytesToArray(), Eip8141KeystoreContracts.SignatureAuth(new byte[SignatureLength]));
        ulong charge = KeystoreCallCharge(Eip8141KeystoreContracts.AuthenticatorAddress.Bytes.Length + SignatureLength, keystoreWarm: false);
        DeploySignatureChecker(KeyedAccount, data, gas: (long)(paid ? charge : charge - 1));
        (EthereumTransactionProcessor processor, TracedAccessWorldState state) = TracedProcessor();

        Assert.That(Process(processor, FrameTx(0, SelfVerifyFrame(), CheckerFrame()), tracer: null).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            AssertStorage(SignatureChecker, 1, paid ? UInt256.One : UInt256.Zero, "call succeeded");
            AssertStorage(SignatureChecker, 0, paid ? Word(Eip8141DefaultCode.Erc1271Output(false)) : UInt256.Zero, "answer");
            Assert.That(KeystoreAccessed(state), Is.EqualTo(paid));
        }
    }

    [Test]
    public void Execute_ValueCallToKeyedAccountThatHalts_ReturnsTheValue()
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(KeyedAccount, DefaultAccountDelegation(ecdsaDisabled: true));
        DeployContract(SignatureChecker, Prepare.EvmCode.StoreDataInMemory(0, ValidIsValidSignatureData(KeyedAccount)).PushData(0).PushData(0)
            .PushData(ValidIsValidSignatureData(KeyedAccount).Length).PushData(0).PushData(7).PushData(KeyedAccount).PushData(200).Op(Instruction.CALL)
            .PushData(1).Op(Instruction.SSTORE).Op(Instruction.STOP).Done, 100);

        Assert.That(Process(FrameTx(0, SelfVerifyFrame(), CheckerFrame())).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            AssertStorage(SignatureChecker, 1, UInt256.Zero, "call halted");
            Assert.That(_stateProvider.GetBalance(KeyedAccount), Is.EqualTo(UInt256.Zero));
            Assert.That(_stateProvider.GetBalance(SignatureChecker), Is.EqualTo((UInt256)100));
        }
    }

    [Test]
    public void Execute_IsValidSignatureWhoseKeystoreCallFails_RollsBackTheAccessesMadeInIt([Values] bool keystoreReverts)
    {
        UseBogotaWithFrames(eip7851: true);
        Address probe = new("0x00000000000000000000000000000000000ac0de");
        Prepare touchProbe = Prepare.EvmCode.PushData(probe).Op(Instruction.BALANCE).Op(Instruction.POP);
        DeployContract(Eip8141Constants.KeystoreAddress, keystoreReverts
            ? touchProbe.PushData(0).PushData(0).Op(Instruction.REVERT).Done
            : [.. touchProbe.Done, .. StubAnswering(1, 0, 64)]);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(KeyedAccount, DefaultAccountDelegation(ecdsaDisabled: true));
        byte[] input = ValidIsValidSignatureData(KeyedAccount);
        int outputOffset = (input.Length + 31) / 32 * 32;
        DeployContract(SignatureChecker, Prepare.EvmCode.StoreDataInMemory(0, input)
            .PushData(32).PushData(outputOffset).PushData(input.Length).PushData(0).PushData(0).PushData(KeyedAccount).PushData(1_000_000).Op(Instruction.CALL)
            .PushData(1).Op(Instruction.SSTORE)
            .PushData(outputOffset).Op(Instruction.MLOAD).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.GAS).PushData(probe).Op(Instruction.BALANCE).Op(Instruction.POP).Op(Instruction.GAS).Op(Instruction.SWAP1).Op(Instruction.SUB).PushData(3).Op(Instruction.SSTORE)
            .Op(Instruction.GAS).PushData(Eip8141Constants.KeystoreAddress).Op(Instruction.BALANCE).Op(Instruction.POP).Op(Instruction.GAS).Op(Instruction.SWAP1).Op(Instruction.SUB).PushData(4).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        const ulong probeOverhead = GasCostOf.VeryLow + GasCostOf.Base + GasCostOf.Base;

        Assert.That(Process(FrameTx(0, SelfVerifyFrame(), CheckerFrame())).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            AssertStorage(SignatureChecker, 1, UInt256.One, "call succeeded");
            AssertStorage(SignatureChecker, 0, Word(Eip8141DefaultCode.Erc1271Output(!keystoreReverts)), "answer");
            AssertStorage(SignatureChecker, 3, probeOverhead + (keystoreReverts ? Eip8038Constants.ColdAccountAccess : Eip8038Constants.WarmAccess), "access of the address touched in the Keystore call");
            AssertStorage(SignatureChecker, 4, probeOverhead + Eip8038Constants.WarmAccess, "access of KEYSTORE, charged before the call");
        }
    }

    public enum Erc1271Case
    {
        Valid,
        ValidStatic,
        SignedByAKeyWithoutARow,
        SignedForAnotherHash,
        SignedForAnotherAccount,
        EmptyAuth,
        OffsetNotSixtyFour,
        SignatureLengthPastTheData,
        DataShorterThanAHundredBytes,
        OnlySelector,
    }

    [Test]
    public void Execute_IsValidSignatureOfAKeyedAccount_AnswersWhetherTheKeystoreNamesAFullKey([Values] Erc1271Case erc1271Case)
    {
        SetUpKeyedSender();
        byte[] hash = Keccak.Compute("permit"u8).BytesToArray();
        byte[] data = erc1271Case switch
        {
            Erc1271Case.SignedByAKeyWithoutARow => SignedIsValidSignatureData(SecondWalletKey, Sender, hash),
            Erc1271Case.SignedForAnotherHash => IsValidSignatureData(hash, Eip8141KeystoreContracts.SignatureAuth(MessageSignature(WalletKey, Sender, Keccak.Compute("other"u8).BytesToArray()))),
            Erc1271Case.SignedForAnotherAccount => SignedIsValidSignatureData(WalletKey, Recipient, hash),
            Erc1271Case.EmptyAuth => IsValidSignatureData(hash, []),
            Erc1271Case.OffsetNotSixtyFour => IsValidSignatureData(hash, Eip8141KeystoreContracts.SignatureAuth(MessageSignature(WalletKey, Sender, hash)), offset: 96),
            Erc1271Case.SignatureLengthPastTheData => SignedIsValidSignatureData(WalletKey, Sender, hash)[..^40],
            Erc1271Case.DataShorterThanAHundredBytes => SignedIsValidSignatureData(WalletKey, Sender, hash)[..99],
            Erc1271Case.OnlySelector => SignedIsValidSignatureData(WalletKey, Sender, hash)[..4],
            _ => SignedIsValidSignatureData(WalletKey, Sender, hash),
        };
        if (erc1271Case == Erc1271Case.SignatureLengthPastTheData) data[4 + 64 + 31] = (byte)(data[4 + 64 + 31] + 41);
        DeploySignatureChecker(Sender, data, isStatic: erc1271Case == Erc1271Case.ValidStatic);
        (EthereumTransactionProcessor processor, TracedAccessWorldState state) = TracedProcessor();
        bool malformed = erc1271Case >= Erc1271Case.OffsetNotSixtyFour;

        Assert.That(Process(processor, KeyedFrameTx(0, WalletAuth, CheckerFrame()), tracer: null).TransactionExecuted, Is.True);

        bool valid = erc1271Case is Erc1271Case.Valid or Erc1271Case.ValidStatic;
        AssertCallResult(succeeded: true, Word(Eip8141DefaultCode.Erc1271Output(valid)), outputSize: 32, erc1271Case.ToString());
        Assert.That(KeystoreAccessed(state), Is.True);
        if (malformed) AssertMalformedCallsReadNoKeystore(data);
    }

    private void AssertMalformedCallsReadNoKeystore(byte[] data)
    {
        ActionRecorder recorder = new();
        DeployContract(KeyedAccount, DefaultAccountDelegation(ecdsaDisabled: true));
        DeploySignatureChecker(KeyedAccount, data);
        PrivateKey caller = TestItem.PrivateKeys[21];
        DeployContract(caller.Address, [], 1.Ether);
        Transaction tx = Build.A.Transaction.WithTo(SignatureChecker).WithGasLimit(500_000).WithMaxFeePerGas(1).WithType(TxType.EIP1559)
            .WithChainId(TestBlockchainIds.ChainId).SignedAndResolved(caller).TestObject;

        Assert.That(Process(tx, tracer: recorder).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorder.Actions, Has.None.Matches<(Address From, Address To, ExecutionType Type, ulong Gas)>(static action => action.To == Eip8141Constants.KeystoreAddress), "no call to the Keystore");
            (ulong gasLeft, byte[] output) = recorder.Ends[^2];
            Assert.That(output, Is.EqualTo(Eip8141DefaultCode.Erc1271Output(false)));
            Assert.That(gasLeft, Is.EqualTo(recorder.Actions[1].Gas), "no charge");
        }
    }

    [Test]
    public void Execute_IsValidSignatureOfAKeyedAccount_IsBoundToTheAccount()
    {
        SetUpKeyedSender();
        SetUpKeyedAccount(KeyedAccount);
        byte[] hash = Keccak.Compute("permit"u8).BytesToArray();
        byte[] signedForSender = SignedIsValidSignatureData(WalletKey, Sender, hash);
        DeployContract(Observer, CallAndStoreCode(KeyedAccount, signedForSender));
        DeploySignatureChecker(Sender, signedForSender);

        Assert.That(Process(KeyedFrameTx(0, WalletAuth, CheckerFrame(), CheckerFrame(Observer))).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            AssertStorage(SignatureChecker, 0, Word(Eip8141DefaultCode.Erc1271Output(true)), "the account the signature was made for");
            AssertStorage(Observer, 0, Word(Eip8141DefaultCode.Erc1271Output(false)), "another account holding the same key");
        }
    }

    [Test]
    public void Execute_IsValidSignatureOfAKeyedAccountOutsideAFrameTransaction_AnswersFromTheKeystore([Values] bool throughContract)
    {
        UseBogotaWithFrames(eip7851: true);
        DeployKeystore();
        SetUpKeyedAccount(Sender);
        byte[] data = ValidIsValidSignatureData(Sender);
        DeploySignatureChecker(Sender, data);
        PrivateKey caller = TestItem.PrivateKeys[21];
        DeployContract(caller.Address, [], 1.Ether);
        Transaction tx = Build.A.Transaction.WithTo(throughContract ? SignatureChecker : Sender).WithData(throughContract ? [] : data).WithGasLimit(500_000)
            .WithMaxFeePerGas(1).WithType(TxType.EIP1559).WithChainId(TestBlockchainIds.ChainId).SignedAndResolved(caller).TestObject;
        ActionRecorder recorder = new();

        TransactionResult result = Process(tx, tracer: recorder);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            if (throughContract) AssertStorage(SignatureChecker, 0, Word(Eip8141DefaultCode.Erc1271Output(true)));
            else Assert.That(recorder.Ends[^1].Output, Is.EqualTo(Eip8141DefaultCode.Erc1271Output(true)));
        }
    }

    [Test]
    public void Execute_CallToKeyedAccount_RunsTheDefaultCodeOneLevelAboveTheKeystoreAndTheAuthenticatorAboveThat()
    {
        SetUpKeyedSender();
        DeploySignatureChecker(Sender, ValidIsValidSignatureData(Sender));
        ActionRecorder recorder = new();

        Assert.That(Process(KeyedFrameTx(0, WalletAuth, CheckerFrame()), tracer: recorder).TransactionExecuted, Is.True);

        List<(Address From, Address To, ExecutionType Type, ulong Gas)> calls = recorder.Actions;
        int checkerCall = calls.FindIndex(static action => action.To == SignatureChecker);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.GetRange(checkerCall, 4).ConvertAll(static action => (action.From, action.To, action.Type)), Is.EqualTo(new[]
            {
                (Sender, SignatureChecker, ExecutionType.TRANSACTION),
                (SignatureChecker, Sender, ExecutionType.CALL),
                (Sender, Eip8141Constants.KeystoreAddress, ExecutionType.STATICCALL),
                (Eip8141Constants.KeystoreAddress, Eip8141KeystoreContracts.AuthenticatorAddress, ExecutionType.STATICCALL),
            }.AsEnumerable()));
            Assert.That(calls[checkerCall + 2].Gas, Is.LessThan(calls[checkerCall + 1].Gas), "the Keystore call takes part of the default code's gas");
        }
    }

    [TestCase(Eip8141Constants.Erc721ReceivedSelector)]
    [TestCase(Eip8141Constants.Erc1155ReceivedSelector)]
    [TestCase(Eip8141Constants.Erc1155BatchReceivedSelector)]
    public void Execute_ReceiverHookCallToKeyedAccount_AnswersTheSelectorWithoutReadingArgumentsOrCharging(uint selector)
    {
        SetUpKeyedSender();
        DeploySignatureChecker(Sender, [.. Padded(selector, 4), 0xde, 0xad]);
        ActionRecorder recorder = new();

        Assert.That(Process(KeyedFrameTx(0, WalletAuth, CheckerFrame()), tracer: recorder).TransactionExecuted, Is.True);

        int defaultCodeCall = recorder.Actions.FindIndex(static action => action.From == SignatureChecker);
        using (Assert.EnterMultipleScope())
        {
            AssertCallResult(succeeded: true, Word(Padded(selector)), outputSize: 32);
            Assert.That(KeystoreCallsMadeByTheKeyedAccountAfterTheCall(recorder), Is.Zero, "no call to the Keystore");
            Assert.That(recorder.Ends.Exists(end => end.Output.AsSpan().SequenceEqual(Padded(selector)) && end.GasLeft == recorder.Actions[defaultCodeCall].Gas), Is.True, "no charge");
        }
    }

    [TestCase(0xdeadbeefu, 36)]
    [TestCase(0x1626ba7fu, 100)]
    [TestCase(0xf23a6e62u, 4)]
    [TestCase(0x01000000u, 65)]
    [TestCase(0u, 3)]
    [TestCase(0u, 0)]
    public void Execute_OtherCallToKeyedAccount_SucceedsWithoutOutputOrCharge(uint selector, int length)
    {
        SetUpKeyedSender();
        byte[] input = Padded(selector, Math.Max(length, 4))[..length];
        DeploySignatureChecker(Sender, input);
        ActionRecorder recorder = new();

        Assert.That(Process(KeyedFrameTx(0, WalletAuth, CheckerFrame()), tracer: recorder).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            AssertCallResult(succeeded: true, UInt256.Zero, outputSize: 0);
            Assert.That(KeystoreCallsMadeByTheKeyedAccountAfterTheCall(recorder), Is.Zero, "no call to the Keystore");
        }
    }

    private static int KeystoreCallsMadeByTheKeyedAccountAfterTheCall(ActionRecorder recorder)
    {
        int checkerCall = recorder.Actions.FindIndex(static action => action.To == SignatureChecker);
        return recorder.Actions.Skip(checkerCall).Count(static action => action.From == Sender && action.To == Eip8141Constants.KeystoreAddress);
    }

    [Test]
    public void Execute_CallcodeAndDelegatecallToKeyedAccount_RunEmptyCode([Values(Instruction.CALLCODE, Instruction.DELEGATECALL)] Instruction callType)
    {
        SetUpKeyedSender();
        DeploySignatureChecker(Sender, ValidIsValidSignatureData(Sender), callType: callType);
        ActionRecorder recorder = new();

        Assert.That(Process(KeyedFrameTx(0, WalletAuth, CheckerFrame()), tracer: recorder).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            AssertCallResult(succeeded: true, UInt256.Zero, outputSize: 0);
            Assert.That(KeystoreCallsMadeByTheKeyedAccountAfterTheCall(recorder), Is.Zero, "no call to the Keystore");
        }
    }

    [Test]
    public void Execute_CallToAnEip7702DelegationToTheDefaultAccount_RunsEmptyCode()
    {
        SetUpKeyedSender();
        DeployContract(KeyedAccount, DefaultAccountDelegation(ecdsaDisabled: false));
        AddSigner(KeyedAccount, WalletKey);
        DeploySignatureChecker(KeyedAccount, ValidIsValidSignatureData(KeyedAccount));
        ActionRecorder recorder = new();

        Assert.That(Process(KeyedFrameTx(0, WalletAuth, Frame(FrameMode.Sender, target: KeyedAccount, data: ValidIsValidSignatureData(KeyedAccount)), CheckerFrame()), tracer: recorder).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            AssertCallResult(succeeded: true, UInt256.Zero, outputSize: 0);
            Assert.That(recorder.Actions.Exists(static action => action.From == KeyedAccount), Is.False, "no call from the delegated account in the frame or the message call");
        }
    }

    [Test]
    public void Execute_FrameCallToKeyedAccount_AnswersLikeAMessageCall()
    {
        SetUpKeyedSender();
        DeployContract(Observer, Prepare.EvmCode.Op(Instruction.STOP).Done);
        byte[] data = ValidIsValidSignatureData(KeyedAccount);
        SetUpKeyedAccount(KeyedAccount);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(KeyedFrameTx(0, WalletAuth, Frame(FrameMode.Sender, target: KeyedAccount, data: data), Frame(FrameMode.Default, target: KeyedAccount, data: data)), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[3].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[3].ExecutionGasUsed, Is.GreaterThan(KeystoreCallCharge(Eip8141KeystoreContracts.AuthenticatorAddress.Bytes.Length + SignatureLength, keystoreWarm: true)));
        }
    }

    public enum MigrationCase
    {
        OneRow,
        TwoRows,
        TwoRowsOneFull,
        NoRow,
        KeyDidNotSign,
        AlreadyKeyed,
    }

    [Test]
    public void Execute_SetDelegateToTheDefaultAccount_RequiresTheKeystoreToHoldExactlyOneFullKey([Values] MigrationCase migration)
    {
        UseBogotaWithFrames(eip7851: true);
        DeployKeystore();
        DeploySmartSender(migration == MigrationCase.AlreadyKeyed ? DefaultAccountDelegation(ecdsaDisabled: true) : []);
        if (migration != MigrationCase.NoRow) AddSigner(Sender, WalletKey);
        if (migration == MigrationCase.TwoRows) AddSigner(Sender, SecondWalletKey);
        if (migration == MigrationCase.TwoRowsOneFull) AddSigner(Sender, SecondWalletKey, config: 1);
        PrivateKey signer = migration == MigrationCase.KeyDidNotSign ? SecondWalletKey : WalletKey;
        byte[] codeBefore = _stateProvider.GetCode(Sender).ToArray();
        TxFrame setDelegate = Frame(FrameMode.Sender, data: SetDelegateData(Eip8141Constants.DefaultAccountAddress, WalletAuth));
        Transaction tx = migration == MigrationCase.AlreadyKeyed
            ? KeyedFrameTx(0, WalletAuth, setDelegate)
            : FrameTx(0, [FrameTxTestFrames.Secp256k1Proof(TestItem.PrivateKeyA.Address), FrameTxTestFrames.Secp256k1Proof(signer.Address), SelfVerifyFrame(), setDelegate]);
        if (migration != MigrationCase.AlreadyKeyed)
        {
            FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);
            FrameTxTestFrames.SignSecp256k1(tx, signer, proofIndex: 1);
        }

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(tx, tracer: tracer);
        byte[] codeAfter = _stateProvider.GetCode(Sender).ToArray();
        bool migrates = migration == MigrationCase.OneRow;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(migrates ? TxFrameReceipt.StatusSuccess : TxFrameReceipt.StatusFailure));
            Assert.That(codeAfter, Is.EqualTo(migrates ? DefaultAccountDelegation(ecdsaDisabled: true) : codeBefore));
        }
    }

    [Test]
    public void Execute_AccountMigratedToTheDefaultAccount_ActsOnItsKeyAndNotOnItsEcdsaKey()
    {
        UseBogotaWithFrames(eip7851: true);
        DeployKeystore();
        DeploySmartSender([]);
        AddSigner(Sender, WalletKey);
        Transaction migration = FrameTx(0, [FrameTxTestFrames.Secp256k1Proof(TestItem.PrivateKeyA.Address), FrameTxTestFrames.Secp256k1Proof(WalletKey.Address), SelfVerifyFrame(),
            Frame(FrameMode.Sender, data: SetDelegateData(Eip8141Constants.DefaultAccountAddress, WalletAuth))]);
        FrameTxTestFrames.SignSecp256k1(tx: migration, TestItem.PrivateKeyA);
        FrameTxTestFrames.SignSecp256k1(migration, WalletKey, proofIndex: 1);

        TransactionResult migrated = Process(migration);
        TransactionResult ecdsa = Process(SelfSignedFrameTx(nonce: 1, Frame(FrameMode.Sender, target: Recipient, value: 5)));
        TransactionResult keyed = Process(KeyedFrameTx(1, WalletAuth, Frame(FrameMode.Sender, target: Recipient, value: 5)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(migrated.TransactionExecuted, Is.True, migrated.ErrorDescription);
            Assert.That(ecdsa.TransactionExecuted, Is.False, "the ECDSA key is off");
            Assert.That(keyed.TransactionExecuted, Is.True, keyed.ErrorDescription);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo((UInt256)5));
        }
    }

    [Test]
    public void Execute_SetDelegateToTheDefaultAccountRevertedWithItsBatch_UndoesTheIndicator()
    {
        UseBogotaWithFrames(eip7851: true);
        DeployKeystore();
        DeploySmartSender([]);
        AddSigner(Sender, WalletKey);
        DeployContract(Observer, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        TxFrame setDelegate = new(FrameMode.Sender, FrameFlags.AtomicBatch, target: null, executionGasLimit: 400_000, DefaultFrameStateGasLimit, UInt256.Zero,
            SetDelegateData(Eip8141Constants.DefaultAccountAddress, WalletAuth));
        Transaction tx = FrameTx(0, [FrameTxTestFrames.Secp256k1Proof(TestItem.PrivateKeyA.Address), FrameTxTestFrames.Secp256k1Proof(WalletKey.Address), SelfVerifyFrame(), setDelegate, CheckerFrame(Observer)]);
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);
        FrameTxTestFrames.SignSecp256k1(tx, WalletKey, proofIndex: 1);

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.Empty, "sender code");
        }
    }

    [Test]
    public void Execute_SetDelegateToAWallet_TakesNoAuthAndReplacesTheKeyedIndicator([Values] bool trailingAuth, [Values] bool fromKeyedAccount)
    {
        UseBogotaWithFrames(eip7851: true);
        DeployKeystore();
        Address wallet = TestItem.AddressF;
        DeployContract(wallet, [.. ApproveCode(FrameFlags.ApproveExecutionAndPayment), (byte)Instruction.STOP]);
        if (fromKeyedAccount) SetUpKeyedAccount(Sender, 1.Ether);
        else DeploySmartSender([]);
        byte[] codeBefore = _stateProvider.GetCode(Sender).ToArray();
        TxFrame setDelegate = Frame(FrameMode.Sender, data: SetDelegateData(wallet, trailingAuth ? WalletAuth : null));
        Transaction tx = fromKeyedAccount ? KeyedFrameTx(0, WalletAuth, setDelegate) : SelfSignedFrameTx(setDelegate);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(trailingAuth ? TxFrameReceipt.StatusFailure : TxFrameReceipt.StatusSuccess));
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.EqualTo(trailingAuth ? codeBefore : Eip7851Constants.CreateEcdsaDisabledDelegation(wallet)));
            if (!trailingAuth && fromKeyedAccount) Assert.That(tracer.FrameReceipts[^1].ExecutionGasUsed, Is.EqualTo(Eip8038Constants.WarmAccess + Eip7851Constants.SetSelfDelegateWriteGas), "replacing an indicator calls nothing");
        }
    }

    [Test]
    public void Execute_WalletAfterTheDefaultCodeRedelegates_Approves()
    {
        SetUpKeyedSender();
        Address wallet = TestItem.AddressF;
        DeployContract(wallet, [.. ApproveCode(FrameFlags.ApproveExecutionAndPayment), (byte)Instruction.STOP]);

        TransactionResult toWallet = Process(KeyedFrameTx(0, WalletAuth, Frame(FrameMode.Sender, data: SetDelegateData(wallet))));
        TransactionResult walletApproves = Process(FrameTx(1, SelfVerifyFrame()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(toWallet.TransactionExecuted, Is.True, toWallet.ErrorDescription);
            Assert.That(walletApproves.TransactionExecuted, Is.True, walletApproves.ErrorDescription);
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(2UL));
        }
    }

    [Test]
    public void Execute_SenderVouchOperation_NeedsExactlyTheVouchDataLengthAndNoAuth([Values(64, 65, 66)] int length)
    {
        SetUpKeyedSender();
        byte[] data = [.. VouchData(Keccak.Compute("ecrecover input"u8).BytesToArray(), UInt256.One), .. new byte[Math.Max(0, length - Eip8141Constants.VouchDataLength)]];
        data = data[..length];
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(KeyedFrameTx(0, WalletAuth, Frame(FrameMode.Sender, data: data)), tracer: tracer);

        bool exact = length == Eip8141Constants.VouchDataLength;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(exact ? TxFrameReceipt.StatusSuccess : TxFrameReceipt.StatusFailure));
            if (exact) Assert.That(tracer.FrameReceipts[^1].ExecutionGasUsed, Is.EqualTo(Eip8038Constants.WarmAccess + Eip8141Constants.VouchGas));
        }
    }

    [Test]
    public void Execute_SenderFrameWithAnUnassignedSelector_WritesNothing()
    {
        SetUpKeyedSender();
        byte[] data = [0x02, .. WalletAuth];
        byte[] codeBefore = _stateProvider.GetCode(Sender).ToArray();
        StorageCell row = new(Eip8141Constants.KeystoreAddress, Eip8141KeystoreContracts.RowSlot(Sender, data[1..33]));
        StorageCell counts = new(Eip8141Constants.KeystoreAddress, Eip8141KeystoreContracts.CountsSlot(Sender));
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(KeyedFrameTx(0, WalletAuth, Frame(FrameMode.Sender, data: data)), tracer: tracer);

        _stateProvider.Get(in row, out UInt256 rowAfter);
        _stateProvider.Get(in counts, out UInt256 countsAfter);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[^1].ExecutionGasUsed, Is.EqualTo(Eip8038Constants.WarmAccess));
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.EqualTo(codeBefore), "sender code");
            Assert.That(rowAfter, Is.EqualTo(UInt256.Zero), "row");
            Assert.That(countsAfter, Is.EqualTo(Eip8141KeystoreContracts.Counts(1, 1)), "counts");
        }
    }

    private void UseDefaultVouch()
    {
        SetUpKeyedSender();
        _spec.IsEip8151Enabled = true;
        _spec.IsEip8565Enabled = true;
    }

    public enum DefaultVouchCase
    {
        Missing,
        Sender,
        AnotherHash,
        DefaultFrame,
        MessageCall,
        SenderFrameToAnotherKeyedAccount,
        Cleared,
        UnrolledBatch,
    }

    private static readonly byte[] VouchedHash = Keccak.Compute("vouched hash"u8).BytesToArray();

    [Test]
    public void Execute_DefaultCodeVouch_AnswersTheVouchInputInALaterFrameOnlyFromTheSendersOwnSenderFrame([Values] DefaultVouchCase vouchCase)
    {
        UseDefaultVouch();
        byte[] data = VouchData(VouchedHash, UInt256.One);
        DeployContract(Observer, CallAndStoreCode(ECRecoverPrecompile.Address, VouchInput(VouchedHash, Sender), isStatic: true));
        SetUpKeyedAccount(KeyedAccount);
        if (vouchCase == DefaultVouchCase.MessageCall) DeployContract(Recipient, Prepare.EvmCode.CallWithInput(Sender, 100_000, data).Op(Instruction.POP).Done);
        if (vouchCase == DefaultVouchCase.UnrolledBatch) DeployContract(Recipient, RevertWithWord(0));
        TxFrame[] vouches = vouchCase switch
        {
            DefaultVouchCase.Missing => [],
            DefaultVouchCase.AnotherHash => [Frame(FrameMode.Sender, data: VouchData(Keccak.Compute("another hash"u8).BytesToArray(), UInt256.One))],
            DefaultVouchCase.DefaultFrame => [Frame(FrameMode.Default, target: Sender, data: data)],
            DefaultVouchCase.MessageCall => [Frame(FrameMode.Sender, target: Recipient)],
            DefaultVouchCase.SenderFrameToAnotherKeyedAccount => [Frame(FrameMode.Sender, target: KeyedAccount, data: data)],
            DefaultVouchCase.Cleared => [Frame(FrameMode.Sender, data: data), Frame(FrameMode.Sender, data: VouchData(VouchedHash, UInt256.Zero))],
            DefaultVouchCase.UnrolledBatch => [Frame(FrameMode.Sender, FrameFlags.AtomicBatch, data: data), Frame(FrameMode.Sender, target: Recipient)],
            _ => [Frame(FrameMode.Sender, data: data)],
        };
        Transaction tx = KeyedFrameTx(0, WalletAuth, [.. vouches, CheckerFrame(Observer)]);

        bool vouched = vouchCase == DefaultVouchCase.Sender;
        AssertEcRecoverResult(tx, vouched ? Sender : Address.Zero);
        if (vouched) AssertEcRecoverResult(KeyedFrameTx(1, WalletAuth, CheckerFrame(Observer)), Address.Zero);
    }

    public enum VouchInputCase
    {
        Vouched,
        VTwentyEight,
        VWithAHighBit,
        ROne,
        RAboveTheCurveOrder,
        SZero,
        STwoToThe160,
        STwoToThe160PlusTheAccount,
        SHighestAccount,
        ShorterThan128Bytes,
        LongerThan128Bytes,
    }

    private static readonly Address VouchingAccount = new("0x00000000000000000000000000000000000c0100");
    private static readonly Address HighestAccount = new("0xffffffffffffffffffffffffffffffffffffffff");

    private static Transaction KeyedFrameTxFrom(Address account, params TxFrame[] frames)
    {
        Transaction tx = FrameTx(0, [FrameTxTestFrames.Secp256k1Proof(WalletKey.Address), KeyedVerifyFrame(WalletAuth), .. frames]);
        tx.SenderAddress = account;
        FrameTxTestFrames.SignSecp256k1(tx, WalletKey);
        return tx;
    }

    [Test]
    public void Execute_EcRecoverInput_IsAVouchInputOnlyForAZeroRAVOfTwentySevenAndAnAccountInS([Values] VouchInputCase inputCase)
    {
        UInt256 account = AddressAsWord(VouchingAccount);
        UInt256 twoToThe160 = UInt256.One << 160;
        (Address vouching, byte[] input) = inputCase switch
        {
            VouchInputCase.VTwentyEight => (VouchingAccount, EcRecoverInput(VouchedHash, 28, UInt256.Zero, account)),
            VouchInputCase.VWithAHighBit => (VouchingAccount, EcRecoverInput(VouchedHash, (UInt256.One << 255) + 27, UInt256.Zero, account)),
            VouchInputCase.ROne => (VouchingAccount, EcRecoverInput(VouchedHash, 27, UInt256.One, account)),
            VouchInputCase.RAboveTheCurveOrder => (VouchingAccount, EcRecoverInput(VouchedHash, 27, UInt256.MaxValue, account)),
            VouchInputCase.SZero => (Address.Zero, EcRecoverInput(VouchedHash, 27, UInt256.Zero, UInt256.Zero)),
            VouchInputCase.STwoToThe160 => (Address.Zero, EcRecoverInput(VouchedHash, 27, UInt256.Zero, twoToThe160)),
            VouchInputCase.STwoToThe160PlusTheAccount => (VouchingAccount, EcRecoverInput(VouchedHash, 27, UInt256.Zero, twoToThe160 + account)),
            VouchInputCase.SHighestAccount => (HighestAccount, EcRecoverInput(VouchedHash, 27, UInt256.Zero, twoToThe160 - 1)),
            VouchInputCase.ShorterThan128Bytes => (VouchingAccount, VouchInput(VouchedHash, VouchingAccount)[..^1]),
            VouchInputCase.LongerThan128Bytes => (VouchingAccount, [.. VouchInput(VouchedHash, VouchingAccount), .. Enumerable.Repeat((byte)0xAA, 32)]),
            _ => (VouchingAccount, VouchInput(VouchedHash, VouchingAccount)),
        };
        UseDefaultVouch();
        SetUpKeyedAccount(vouching, 1.Ether);
        DeployContract(Observer, CallAndStoreCode(ECRecoverPrecompile.Address, input, isStatic: true, gas: (long)Eip8151Constants.EcRecoverBaseGasCost));
        bool isVouchInput = inputCase is VouchInputCase.Vouched or VouchInputCase.SHighestAccount or VouchInputCase.ShorterThan128Bytes or VouchInputCase.LongerThan128Bytes;

        TransactionResult result = Process(KeyedFrameTxFrom(vouching, Frame(FrameMode.Sender, data: VouchData(VouchedHash, UInt256.One)), CheckerFrame(Observer)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            if (isVouchInput) AssertStorage(Observer, 1, UInt256.One, "ecRecover succeeded on the base cost");
            AssertStorage(Observer, 0, AddressAsWord(isVouchInput ? vouching : Address.Zero), "output");
            AssertStorage(Observer, 2, isVouchInput ? (UInt256)32 : UInt256.Zero, "output size");
        }
    }

    [Test]
    public void Execute_SignatureOfAKeyedAccount_StaysWithheldAlthoughTheAccountVouchedForItsHash([Values] bool keyOverTheWholeInput)
    {
        PrivateKey ownerKey = TestItem.PrivateKeys[23];
        byte[] signature = Eip8151Tests.CreateInput(ownerKey);
        byte[] hash = signature[..32];
        UseDefaultVouch();
        SetUpKeyedAccount(ownerKey.Address, 1.Ether);
        DeployContract(Observer, CallAndStoreCode(ECRecoverPrecompile.Address, signature, isStatic: true));
        DeployContract(SignatureChecker, CallAndStoreCode(ECRecoverPrecompile.Address, VouchInput(hash, ownerKey.Address), isStatic: true));
        byte[] vouchKey = keyOverTheWholeInput ? Keccak.Compute(signature).BytesToArray() : hash;

        AssertEcRecoverResult(KeyedFrameTxFrom(ownerKey.Address, Frame(FrameMode.Sender, data: VouchData(vouchKey, UInt256.One)), CheckerFrame(Observer), CheckerFrame(SignatureChecker)),
            Address.Zero);
        AssertStorage(SignatureChecker, 0, AddressAsWord(keyOverTheWholeInput ? Address.Zero : ownerKey.Address), "vouch input for the same hash");
    }

    public enum VouchingAccountCode
    {
        None,
        DelegationToAContract,
    }

    [Test]
    public void Execute_VouchInput_ReturnsTheVouchingAccountWhateverItsCode([Values] VouchingAccountCode code)
    {
        UseBogotaWithFrames(eip7851: true);
        _spec.IsEip8151Enabled = true;
        _spec.IsEip8565Enabled = true;
        SetUpCodelessSenderAndMarkingDelegate();
        DeployContract(Observer, CallAndStoreCode(ECRecoverPrecompile.Address, VouchInput(VouchedHash, Sender), isStatic: true, gas: (long)Eip8151Constants.EcRecoverBaseGasCost));
        TxFrame vouch = Frame(FrameMode.Sender, data: VouchData(VouchedHash, UInt256.One));

        TransactionResult result = Process(code == VouchingAccountCode.None
            ? SelfSignedFrameTx(vouch, CheckerFrame(Observer))
            : SelfSignedFrameTx(vouch, Frame(FrameMode.Sender, data: SetDelegateData(SetDelegateTarget)), CheckerFrame(Observer)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetCode(Sender).ToArray(),
                Is.EqualTo(code == VouchingAccountCode.None ? Array.Empty<byte>() : (byte[])[.. Eip7851Constants.DelegationHeader, .. SetDelegateTarget.Bytes]), "sender code");
            AssertStorage(Observer, 1, UInt256.One, "ecRecover succeeded on the base cost");
            AssertStorage(Observer, 0, AddressAsWord(Sender), "output");
            AssertStorage(Observer, 2, 32, "output size");
        }
    }

    [TestCase(12345, true, false, false)]
    [TestCase(0, true, false, false)]
    [TestCase(12345, false, false, false)]
    [TestCase(12345, true, true, false)]
    [TestCase(12345, true, false, true)]
    [TestCase(12345, true, false, false, true)]
    public void Execute_DefaultCallFrame_LogsValueTransferOnlyUnderEip7708AndOnlyIfItCompletes(int amount, bool eip7708, bool halts, bool self, bool reverts = false)
    {
        SetUpKeyedSender();
        _spec.IsEip7708Enabled = eip7708;
        Address target = self ? Sender : KeyedAccount;
        if (!self) SetUpKeyedAccount(KeyedAccount);
        UInt256 value = (UInt256)amount;
        byte[] data = reverts ? SignedVouchCallData(SecondWalletKey, target, UInt256.One) : ValidIsValidSignatureData(target);
        ulong gasLimit = halts ? Eip8038Constants.ColdAccountAccess + 1 : 200_000;
        TxFrame frame = new(FrameMode.Sender, FrameFlags.None, target, gasLimit, DefaultFrameStateGasLimit, value, data);

        TxReceipt receipt = ProcessThroughReceiptsTracer(KeyedFrameTx(0, WalletAuth, frame), static _ => NullBlockTracer.Instance);

        TxFrameReceipt frameReceipt = receipt.FrameReceipts![^1];
        LogEntry[] expected = eip7708 && !value.IsZero && !self && !halts && !reverts ? [TransferLog.CreateTransfer(Sender, target, in value)] : [];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frameReceipt.Status, Is.EqualTo(halts || reverts ? TxFrameReceipt.StatusFailure : TxFrameReceipt.StatusSuccess));
            if (!self) Assert.That(_stateProvider.GetBalance(target), Is.EqualTo(halts || reverts ? UInt256.Zero : value));
            Assert.That(frameReceipt.Logs, Is.EqualTo(expected).UsingPropertiesComparer());
            Assert.That(receipt.Logs, Is.EqualTo(frameReceipt.Logs));
        }
    }

    [Test]
    public void Execute_TracedCallToTheDefaultCode_ReportsTheCallAndItsGas()
    {
        SetUpKeyedSender();
        DeploySignatureChecker(Sender, ValidIsValidSignatureData(Sender));
        Transaction tx = KeyedFrameTx(0, WalletAuth, CheckerFrame());
        GethLikeTxMemoryTracer opcodeTracer = new(tx, GethTraceOptions.Default);
        NativeCallTracer callTracer = new(tx, Spec, GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer });
        using CompositeTxTracer tracer = new(opcodeTracer, callTracer);

        Assert.That(ProcessTraced(tx, tracer).TransactionExecuted, Is.True);

        using GethLikeTxTrace opcodeTrace = opcodeTracer.BuildResult();
        using GethLikeTxTrace callResult = callTracer.BuildResult();
        JsonDocument callTrace = JsonDocument.Parse(JsonSerializer.Serialize(callResult.CustomTracerResult?.Value, EthereumJsonSerializer.JsonOptions));
        List<GethTxTraceEntry> entries = [.. opcodeTrace.Entries];
        int call = entries.FindIndex(static entry => entry.Opcode == nameof(Instruction.CALL));
        int resume = entries.FindIndex(call + 1, entry => entry.Depth == entries[call].Depth);
        JsonElement? defaultCodeCall = CallFromTo(callTrace.RootElement, SignatureChecker, Sender);
        using (callTrace)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call, Is.GreaterThanOrEqualTo(0));
            Assert.That(resume, Is.GreaterThan(call));
            Assert.That(defaultCodeCall, Is.Not.Null);
            Assert.That(CallFromTo(defaultCodeCall!.Value, Sender, Eip8141Constants.KeystoreAddress), Is.Not.Null, "the Keystore call is nested in the default code's");
            Assert.That(entries[call].GasCost, Is.GreaterThan(HexGas(defaultCodeCall.Value, "gas")));
            Assert.That(entries[resume].Gas,
                Is.EqualTo(entries[call].Gas - entries[call].GasCost + HexGas(defaultCodeCall.Value, "gas") - HexGas(defaultCodeCall.Value, "gasUsed")));
        }
    }

    private static ulong HexGas(JsonElement call, string property) => Convert.ToUInt64(call.GetProperty(property).GetString(), 16);

    private static JsonElement? CallFromTo(JsonElement node, Address caller, Address callee)
    {
        if (!node.TryGetProperty("calls", out JsonElement calls)) return null;
        bool isCaller = node.TryGetProperty("to", out JsonElement to) && string.Equals(to.GetString(), caller.ToString(), StringComparison.OrdinalIgnoreCase);
        foreach (JsonElement child in calls.EnumerateArray())
        {
            if (isCaller && string.Equals(child.GetProperty("to").GetString(), callee.ToString(), StringComparison.OrdinalIgnoreCase)) return child;
            if (CallFromTo(child, caller, callee) is JsonElement nested) return nested;
        }

        return null;
    }

    private void AssertEcRecoverResult(Transaction tx, Address expected)
    {
        TransactionResult result = Process(tx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            AssertStorage(Observer, 1, UInt256.One, "ecRecover succeeded");
            AssertStorage(Observer, 0, AddressAsWord(expected));
        }
    }

    private static readonly PrivateKey PermitOwnerKey = TestItem.PrivateKeys[22];
    private static readonly Address PermitOwner = PermitOwnerKey.Address;
    private static readonly byte[] PermitInput = Eip8151Tests.CreateInput(PermitOwnerKey);
    private static readonly byte[] PermitHash = PermitInput[..32];
    private static readonly byte[] PermitVouchInput = VouchInput(PermitHash, PermitOwner);
    private const int VouchCallHeadLength = 4 + 32 + 32 + 32 + 32;
    private static readonly Address Relayer = new("0x0000000000000000000000000000000000c0ffee");

    private void SetUpRelayedVouch(bool realKeystore = true)
    {
        UseBogotaWithFrames(eip7851: true);
        _spec.IsEip8151Enabled = true;
        _spec.IsEip8565Enabled = true;
        if (realKeystore) DeployKeystore();
        else DeployContract(Eip8141Constants.KeystoreAddress, StubAnswering(1, 0, 64));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        SetUpKeyedAccount(PermitOwner);
        DeployContract(Observer, CallAndStoreCode(ECRecoverPrecompile.Address, PermitVouchInput, isStatic: true));
    }

    private static byte[] VouchCallData(byte[] vouchKey, UInt256 value, byte[] auth, int offset = 96)
    {
        byte[] data = new byte[VouchCallHeadLength + (auth.Length + 31) / 32 * 32];
        BinaryPrimitives.WriteUInt32BigEndian(data, Eip8141Constants.VouchCallSelector);
        vouchKey.CopyTo(data, 4);
        value.ToBigEndian().CopyTo(data, 4 + 32);
        data[4 + 64 + 31] = (byte)offset;
        data[4 + 96 + 31] = (byte)auth.Length;
        auth.CopyTo(data, VouchCallHeadLength);
        return data;
    }

    private static byte[] VouchCallSignedData(byte[] vouchKey, UInt256 value) => VouchCallData(vouchKey, value, [])[..(4 + 64)];

    private static byte[] SignedVouchCallData(PrivateKey key, Address account, UInt256 value) =>
        VouchCallData(PermitHash, value, Eip8141KeystoreContracts.SignatureAuth(MessageSignature(key, account, VouchCallSignedData(PermitHash, value))));

    private static Transaction RelayedTx(ulong nonce, params TxFrame[] frames) => FrameTx(nonce, [SelfVerifyFrame(), .. frames, CheckerFrame(Observer)]);

    private void AssertPermitRecovered(bool vouched)
    {
        using (Assert.EnterMultipleScope())
        {
            AssertStorage(Observer, 1, UInt256.One, "ecRecover succeeded");
            AssertStorage(Observer, 0, AddressAsWord(vouched ? PermitOwner : Address.Zero), "ecRecover output");
        }
    }

    private static int KeystoreCallsOfThePermitOwner(ActionRecorder recorder) =>
        recorder.Actions.Count(static action => action.From == PermitOwner && action.To == Eip8141Constants.KeystoreAddress);

    [Test]
    public void Execute_RelayedVouchCallInTheRelayersFrame_LetsEcRecoverReturnTheKeyedAccount([Values] bool vouched)
    {
        SetUpRelayedVouch();
        TxFrame[] vouches = vouched
            ? [Frame(FrameMode.Sender, FrameFlags.AtomicBatch, target: PermitOwner, data: SignedVouchCallData(WalletKey, PermitOwner, UInt256.One))]
            : [];
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(RelayedTx(0, vouches), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts!.Select(static receipt => receipt.Status), Has.All.EqualTo(TxFrameReceipt.StatusSuccess));
            AssertPermitRecovered(vouched);
        }
    }

    /// <summary>Code that accepts <c>v, r, s</c> as call data when ecRecover returns <paramref name="owner"/> for them over
    /// <paramref name="hash"/>, storing 1 at slot 0 if it does and 0 otherwise.</summary>
    private static byte[] EcRecoverOnlyCheckerCode(byte[] hash, Address owner) =>
        Prepare.EvmCode.StoreDataInMemory(0, hash)
            .PushData(96).PushData(0).PushData(32).Op(Instruction.CALLDATACOPY)
            .PushData(32).PushData(128).PushData(128).PushData(0).PushData(ECRecoverPrecompile.Address).Op(Instruction.GAS).Op(Instruction.STATICCALL).Op(Instruction.POP)
            .PushData(128).Op(Instruction.MLOAD).PushData(owner).Op(Instruction.EQ).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done;

    private static readonly Address EcRecoverOnlyChecker = new("0x00000000000000000000000000000000000ec001");

    public enum EcRecoverOnlyCheckerCase
    {
        SignatureOfAnAccountWithoutCode,
        SignatureOfTheKeyedAccount,
        VouchInputOfTheKeyedAccount,
    }

    [Test]
    public void Execute_RelayedVouch_LetsAnEcRecoverOnlyCheckerAcceptTheKeyedAccount([Values] EcRecoverOnlyCheckerCase checkerCase)
    {
        SetUpRelayedVouch();
        PrivateKey ownerWithoutCode = TestItem.PrivateKeys[24];
        (Address owner, byte[] input) = checkerCase switch
        {
            EcRecoverOnlyCheckerCase.SignatureOfAnAccountWithoutCode => (ownerWithoutCode.Address, Eip8151Tests.CreateInput(ownerWithoutCode)),
            EcRecoverOnlyCheckerCase.SignatureOfTheKeyedAccount => (PermitOwner, PermitInput),
            _ => (PermitOwner, PermitVouchInput),
        };
        DeployContract(EcRecoverOnlyChecker, EcRecoverOnlyCheckerCode(PermitHash, owner));
        TxFrame relayedVouch = Frame(FrameMode.Sender, FrameFlags.AtomicBatch, target: PermitOwner, data: SignedVouchCallData(WalletKey, PermitOwner, UInt256.One));
        TxFrame check = new(FrameMode.Sender, FrameFlags.None, EcRecoverOnlyChecker, 1_000_000, 1_000_000, UInt256.Zero, input[32..]);

        TransactionResult result = Process(RelayedTx(0, relayedVouch, check));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            AssertStorage(EcRecoverOnlyChecker, 0, checkerCase == EcRecoverOnlyCheckerCase.SignatureOfTheKeyedAccount ? UInt256.Zero : UInt256.One, "accepted");
        }
    }

    [Test]
    public void ComputeCallMessage_OfIsValidSignatureAndOfVouch_MatchesTheEipTestCases()
    {
        Address account = new("0x1111111111111111111111111111111111111111");
        byte[] hash = Enumerable.Repeat((byte)0x22, 32).ToArray();
        byte[] auth = [.. Enumerable.Repeat((byte)0x33, 20), .. Enumerable.Range(1, 40).Select(static i => (byte)i)];

        bool isValidSignatureRead = Eip8141DefaultCode.TryReadIsValidSignature(IsValidSignatureData(hash, auth), out ReadOnlySpan<byte> signedHash, out ReadOnlySpan<byte> isValidSignatureAuth);
        bool vouchRead = Eip8141DefaultCode.TryReadVouchCall(VouchCallData(hash, UInt256.One, auth), out ReadOnlySpan<byte> signedVouch, out ReadOnlySpan<byte> vouchAuth);
        ValueHash256 isValidSignatureMessage = Eip8141DefaultCode.ComputeCallMessage(account, signedHash);
        ValueHash256 vouchMessage = Eip8141DefaultCode.ComputeCallMessage(account, signedVouch);
        byte[] isValidSignatureAuthBytes = isValidSignatureAuth.ToArray();
        byte[] vouchAuthBytes = vouchAuth.ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isValidSignatureRead && vouchRead, Is.True);
            Assert.That(isValidSignatureAuthBytes, Is.EqualTo(auth));
            Assert.That(vouchAuthBytes, Is.EqualTo(auth));
            Assert.That(isValidSignatureMessage, Is.EqualTo(new ValueHash256("0x111d85cde0e6bdb77002ef12f7d26b6b47d2ecda7e567b0b4fac35496f5a865a")));
            Assert.That(vouchMessage, Is.EqualTo(new ValueHash256("0x3409c48b43e0aed72395ec522c78f70ea25fb02a0964a905fd1a4bdff822456e")));
            Assert.That(Eip8141DefaultCode.EncodeAuthenticate(account, vouchMessage, auth), Has.Length.EqualTo(196));
        }
    }

    [Test]
    public void Execute_SignaturesForIsValidSignatureAndForVouch_AreNotInterchangeable([Values] bool vouchSignatureForIsValidSignature)
    {
        SetUpRelayedVouch();
        byte[] signedVouch = VouchCallSignedData(PermitHash, UInt256.One);
        byte[] hashOfTheVouch = Keccak.Compute(signedVouch).BytesToArray();
        byte[] data = vouchSignatureForIsValidSignature
            ? IsValidSignatureData(hashOfTheVouch, Eip8141KeystoreContracts.SignatureAuth(MessageSignature(WalletKey, PermitOwner, signedVouch)))
            : VouchCallData(PermitHash, UInt256.One, Eip8141KeystoreContracts.SignatureAuth(MessageSignature(WalletKey, PermitOwner, hashOfTheVouch)));
        DeploySignatureChecker(PermitOwner, data);

        Assert.That(Process(RelayedTx(0, CheckerFrame())).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            if (vouchSignatureForIsValidSignature) AssertCallResult(succeeded: true, Word(Eip8141DefaultCode.Erc1271Output(false)), outputSize: 32);
            else AssertCallResult(succeeded: false, UInt256.Zero, outputSize: 0);
            AssertPermitRecovered(vouched: false);
        }
    }

    public enum VouchCallCase
    {
        Valid,
        MissingAbiPadding,
        Static,
        SignedByAKeyWithoutARow,
        SignedByAScopedKey,
        SignedForAnotherAccount,
        ChangedKey,
        ChangedValue,
        OffsetNotNinetySix,
        AuthLengthPastTheData,
        DataShorterThanTheAuthHead,
        Callcode,
        Delegatecall,
    }

    [Test]
    public void Execute_VouchCallToAKeyedAccount_VouchesOnlyWhenAFullKeySignedTheCallData([Values] VouchCallCase vouchCase)
    {
        SetUpRelayedVouch();
        if (vouchCase == VouchCallCase.SignedByAScopedKey) AddSigner(PermitOwner, SecondWalletKey, config: 1);
        byte[] data = vouchCase switch
        {
            VouchCallCase.SignedByAKeyWithoutARow or VouchCallCase.SignedByAScopedKey => SignedVouchCallData(SecondWalletKey, PermitOwner, UInt256.One),
            VouchCallCase.SignedForAnotherAccount => SignedVouchCallData(WalletKey, Recipient, UInt256.One),
            _ => SignedVouchCallData(WalletKey, PermitOwner, UInt256.One),
        };
        int authLength = Eip8141KeystoreContracts.AuthenticatorAddress.Bytes.Length + SignatureLength;
        switch (vouchCase)
        {
            case VouchCallCase.MissingAbiPadding: data = data[..(VouchCallHeadLength + authLength)]; break;
            case VouchCallCase.ChangedKey: data[4] ^= 1; break;
            case VouchCallCase.ChangedValue: data[4 + 63] = 2; break;
            case VouchCallCase.OffsetNotNinetySix: data[4 + 64 + 31] = 64; break;
            case VouchCallCase.AuthLengthPastTheData: data[4 + 96 + 31] = (byte)(data.Length - VouchCallHeadLength + 1); break;
            case VouchCallCase.DataShorterThanTheAuthHead: data = data[..(VouchCallHeadLength - 1)]; break;
        }

        Instruction callType = vouchCase switch
        {
            VouchCallCase.Static => Instruction.STATICCALL,
            VouchCallCase.Callcode => Instruction.CALLCODE,
            VouchCallCase.Delegatecall => Instruction.DELEGATECALL,
            _ => Instruction.CALL,
        };
        DeploySignatureChecker(PermitOwner, data, callType: callType);
        ActionRecorder recorder = new();

        Assert.That(Process(RelayedTx(0, CheckerFrame()), tracer: recorder).TransactionExecuted, Is.True);

        bool vouched = vouchCase is VouchCallCase.Valid or VouchCallCase.MissingAbiPadding;
        bool asksTheKeystore = vouchCase is not (VouchCallCase.Static or VouchCallCase.OffsetNotNinetySix or VouchCallCase.AuthLengthPastTheData
            or VouchCallCase.DataShorterThanTheAuthHead or VouchCallCase.Callcode or VouchCallCase.Delegatecall);
        using (Assert.EnterMultipleScope())
        {
            AssertCallResult(succeeded: vouched || vouchCase is VouchCallCase.Callcode or VouchCallCase.Delegatecall, UInt256.Zero, outputSize: 0, vouchCase.ToString());
            Assert.That(KeystoreCallsOfThePermitOwner(recorder), Is.EqualTo(asksTheKeystore ? 1 : 0), "calls to the Keystore");
            Assert.That(recorder.Errors.Contains(EvmExceptionType.StaticCallViolation), Is.EqualTo(vouchCase == VouchCallCase.Static), "static call halts");
            AssertPermitRecovered(vouched);
        }
    }

    [Test]
    public void Execute_VouchCallFrame_HaltsOneUnitBelowVouchGasOnceTheKeystoreAccepts([Values] bool oneBelow)
    {
        SetUpRelayedVouch(realKeystore: false);
        byte[] data = VouchCallData(PermitHash, UInt256.One, Eip8141KeystoreContracts.SignatureAuth(new byte[SignatureLength]));
        FrameReceiptTracer measured = new();
        Assert.That(Process(RelayedTx(0, Frame(FrameMode.Sender, target: PermitOwner, data: data)), tracer: measured).TransactionExecuted, Is.True);
        ulong exact = measured.FrameReceipts![1].ExecutionGasUsed;
        ulong gasLimit = oneBelow ? exact - 1 : exact;
        TxFrame vouch = new(FrameMode.Sender, FrameFlags.None, PermitOwner, gasLimit, DefaultFrameStateGasLimit, UInt256.Zero, data);
        FrameReceiptTracer tracer = new();
        ActionRecorder recorder = new();
        using CompositeTxTracer composite = new(tracer, recorder);

        Assert.That(Process(RelayedTx(1, vouch), tracer: composite).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(measured.FrameReceipts[1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(oneBelow ? TxFrameReceipt.StatusFailure : TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[1].ExecutionGasUsed, Is.EqualTo(gasLimit), "a halt consumes the frame's gas");
            Assert.That(KeystoreCallsOfThePermitOwner(recorder), Is.EqualTo(1), "the Keystore was asked before the charge");
            AssertPermitRecovered(vouched: !oneBelow);
        }
    }

    [Test]
    public void Execute_RelayedVouchCallWithValueZero_ClearsTheVouch()
    {
        SetUpRelayedVouch();

        Assert.That(Process(RelayedTx(0,
            Frame(FrameMode.Sender, target: PermitOwner, data: SignedVouchCallData(WalletKey, PermitOwner, UInt256.One)),
            Frame(FrameMode.Sender, target: PermitOwner, data: SignedVouchCallData(WalletKey, PermitOwner, UInt256.Zero)))).TransactionExecuted, Is.True);

        AssertPermitRecovered(vouched: false);
    }

    [Test]
    public void Execute_VouchCallInACallThatReverts_IsUndone([Values] bool enclosingCallReverts)
    {
        SetUpRelayedVouch();
        Prepare relay = Prepare.EvmCode.CallWithInput(PermitOwner, 1_000_000, SignedVouchCallData(WalletKey, PermitOwner, UInt256.One)).Op(Instruction.POP);
        DeployContract(Relayer, enclosingCallReverts ? relay.PushData(0).PushData(0).Op(Instruction.REVERT).Done : relay.Op(Instruction.STOP).Done);

        Assert.That(Process(RelayedTx(0, CheckerFrame(Relayer))).TransactionExecuted, Is.True);

        AssertPermitRecovered(vouched: !enclosingCallReverts);
    }

    [Test]
    public void Execute_ValueCallFromTCreate_PreservesTheDefaultCodeAnswerAndVouch([Values] bool vouch)
    {
        SetUpRelayedVouch();
        _spec.IsEip8360Enabled = true;
        byte[] data = vouch ? SignedVouchCallData(WalletKey, PermitOwner, UInt256.One) : ValidIsValidSignatureData(PermitOwner);
        byte[] init = Prepare.EvmCode.StoreDataInMemory(0, data)
            .PushData(32).PushData(0).PushData(data.Length).PushData(0).PushData(1).PushData(PermitOwner).PushData(100_000)
            .Op(Instruction.CALL).PushData(32).Op(Instruction.MSTORE).Return(64, 0).Done;
        byte[] salt = new byte[32];
        Address created = ContractAddress.FromTransientCreate(Relayer, salt, init);
        Prepare relay = Prepare.EvmCode.TCreate(init, salt, UInt256.One).Op(Instruction.POP)
            .PushData(64).PushData(0).PushData(0).PushData(created).Op(Instruction.EXTCODECOPY)
            .PushData(32).Op(Instruction.MLOAD).PushData(1).Op(Instruction.SSTORE)
            .PushData(0).Op(Instruction.MLOAD).PushData(0).Op(Instruction.SSTORE);
        DeployContract(Relayer, relay.Done, UInt256.One);
        FrameReceiptTracer tracer = new();

        Assert.That(Process(RelayedTx(0, CheckerFrame(Relayer)), tracer: tracer).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            AssertStorage(Relayer, 1, UInt256.One);
            Assert.That(tracer.MaxUsedGas - tracer.GasSpent, Is.EqualTo(Eip8038Constants.AccountWrite));
            Assert.That(_stateProvider.GetBalance(PermitOwner), Is.EqualTo(UInt256.One));
            if (!vouch) AssertStorage(Relayer, 0, Word(Eip8141DefaultCode.Erc1271Output(true)));
            AssertPermitRecovered(vouch);
        }
    }

    [Test]
    public void Execute_VouchCallOutsideAFrameTransaction_VouchesForTheCalledAccount()
    {
        SetUpRelayedVouch();
        byte[] relayThenRecover = [.. Prepare.EvmCode.CallWithInput(PermitOwner, 300_000, SignedVouchCallData(WalletKey, PermitOwner, UInt256.One)).Op(Instruction.POP).Done,
            .. CallAndStoreCode(ECRecoverPrecompile.Address, PermitVouchInput, isStatic: true)];
        DeployContract(Observer, relayThenRecover);
        PrivateKey caller = TestItem.PrivateKeys[21];
        DeployContract(caller.Address, [], 1.Ether);
        Transaction tx = Build.A.Transaction.WithTo(Observer).WithGasLimit(500_000).WithMaxFeePerGas(1).WithType(TxType.EIP1559)
            .WithChainId(TestBlockchainIds.ChainId).SignedAndResolved(caller).TestObject;

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AssertPermitRecovered(vouched: true);
    }

    public enum TransferRecipient { KeyedAccount, CodelessAccount, DelegationToAContract, EcdsaDisabledDelegationToAContract }

    private static readonly Address TransferTarget = new("0x00000000000000000000000000000000000c2780");
    private static readonly Address TransferDelegate = new("0x00000000000000000000000000000000000c2781");
    private static readonly Address ValueCaller = new("0x00000000000000000000000000000000000c2782");
    private static readonly PrivateKey TransferSender = TestItem.PrivateKeys[21];

    private void SetUpTransferRecipient(TransferRecipient recipient)
    {
        UseBogotaWithFrames(eip7851: true);
        DeployKeystore();
        DeployContract(TransferSender.Address, [], 1.Ether);
        switch (recipient)
        {
            case TransferRecipient.KeyedAccount:
                SetUpKeyedAccount(TransferTarget, 1);
                break;
            case TransferRecipient.CodelessAccount:
                DeployContract(TransferTarget, [], 1);
                break;
            case TransferRecipient.DelegationToAContract:
            case TransferRecipient.EcdsaDisabledDelegationToAContract:
                DeployContract(TransferDelegate, Prepare.EvmCode.Op(Instruction.STOP).Done);
                ReadOnlySpan<byte> header = recipient == TransferRecipient.DelegationToAContract ? Eip7702Constants.DelegationHeader : Eip7851Constants.DelegationHeader;
                DeployContract(TransferTarget, [.. header, .. TransferDelegate.Bytes], 1);
                break;
        }
    }

    private void AssertTheSpecOfEip8141IsActive()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Spec.IsEip2780Enabled, Is.True, "EIP-2780");
            Assert.That(Spec.IsEip2929Enabled, Is.True, "EIP-2929");
            Assert.That(Spec.IsEip3529Enabled, Is.True, "EIP-3529");
            Assert.That(Spec.IsEip3607Enabled, Is.True, "EIP-3607");
            Assert.That(Spec.IsEip3651Enabled, Is.True, "EIP-3651");
            Assert.That(Spec.IsEip4844Enabled, Is.True, "EIP-4844");
            Assert.That(Spec.IsEip7594Enabled, Is.True, "EIP-7594");
            Assert.That(Spec.IsEip7702Enabled, Is.True, "EIP-7702");
            Assert.That(Spec.IsEip7708Enabled, Is.True, "EIP-7708");
            Assert.That(Spec.IsEip7825Enabled, Is.True, "EIP-7825");
            Assert.That(Spec.IsEip7851Enabled, Is.True, "EIP-7851");
            Assert.That(Spec.IsEip7928Enabled, Is.True, "EIP-7928");
            Assert.That(Spec.IsEip7976Enabled, Is.True, "EIP-7976");
            Assert.That(Spec.IsEip8037Enabled, Is.True, "EIP-8037");
            Assert.That(Spec.IsEip8038Enabled, Is.True, "EIP-8038");
            Assert.That(Spec.IsEip8141Enabled, Is.True, "EIP-8141");
        }
    }

    private Transaction TransferFromSender(Address to, ulong gasLimit, int value, byte[]? data = null) =>
        Build.A.Transaction.WithTo(to).WithValue(value).WithData(data ?? []).WithGasLimit(gasLimit).WithNonce(_stateProvider.GetNonce(TransferSender.Address))
            .WithMaxFeePerGas(1).WithMaxPriorityFeePerGas(1).WithType(TxType.EIP1559).WithChainId(TestBlockchainIds.ChainId).SignedAndResolved(TransferSender).TestObject;

    private (TransactionResult Result, CallOutputTracer Tracer) SendFromTransferSender(ITransactionProcessor processor, Address to, ulong gasLimit, int value)
    {
        CallOutputTracer tracer = new();
        return (Process(processor, TransferFromSender(to, gasLimit, value), tracer: tracer), tracer);
    }

    [TestCase(TransferRecipient.KeyedAccount, 21_000UL)]
    [TestCase(TransferRecipient.CodelessAccount, 21_000UL)]
    [TestCase(TransferRecipient.DelegationToAContract, 24_000UL)]
    [TestCase(TransferRecipient.EcdsaDisabledDelegationToAContract, 24_000UL)]
    public void Execute_PlainTransferOfOneWei_ToAKeyedAccountCosts21000GasWithoutAccessingDefaultAccount(TransferRecipient recipient, ulong leastGas)
    {
        SetUpTransferRecipient(recipient);
        AssertTheSpecOfEip8141IsActive();

        (TransactionResult belowIntrinsic, _) = SendFromTransferSender(_transactionProcessor, TransferTarget, 20_999, 1);
        (TransactionResult at21000, CallOutputTracer at21000Tracer) = SendFromTransferSender(_transactionProcessor, TransferTarget, 21_000, 1);
        (TransactionResult oneBelow, CallOutputTracer oneBelowTracer) = SendFromTransferSender(_transactionProcessor, TransferTarget, leastGas - 1, 1);
        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();
        (TransactionResult atLeast, CallOutputTracer atLeastTracer) = SendFromTransferSender(tracedProcessor, TransferTarget, leastGas, 1);

        bool chargesDelegate = recipient is TransferRecipient.DelegationToAContract or TransferRecipient.EcdsaDisabledDelegationToAContract;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(belowIntrinsic.TransactionExecuted, Is.False, "20,999 is below the intrinsic gas");
            Assert.That(at21000.TransactionExecuted, Is.True, at21000.ErrorDescription);
            Assert.That(at21000Tracer.StatusCode, Is.EqualTo(chargesDelegate ? StatusCode.Failure : StatusCode.Success), "status at 21,000");
            Assert.That(at21000Tracer.GasSpent, Is.EqualTo(21_000UL));
            Assert.That(oneBelow.TransactionExecuted, Is.EqualTo(chargesDelegate), "one unit below the least gas");
            if (chargesDelegate) Assert.That(oneBelowTracer.StatusCode, Is.EqualTo(StatusCode.Failure), "status one unit below the least gas");
            Assert.That(atLeast.TransactionExecuted, Is.True, atLeast.ErrorDescription);
            Assert.That(atLeastTracer.StatusCode, Is.EqualTo(StatusCode.Success), "status at the least gas");
            Assert.That(atLeastTracer.GasSpent, Is.EqualTo(leastGas));
            Assert.That(leastGas - 21_000UL, Is.EqualTo(chargesDelegate ? Eip8038Constants.ColdAccountAccess : 0UL));
            Assert.That(tracedState.GetGeneratingBlockAccessList()!.HasAccount(Eip8141Constants.DefaultAccountAddress), Is.False, "DEFAULT_ACCOUNT in the block access list");
            Assert.That(tracedState.GetGeneratingBlockAccessList()!.HasAccount(TransferDelegate), Is.EqualTo(chargesDelegate), "the contract delegate in the block access list");
            Assert.That(_stateProvider.GetBalance(TransferTarget), Is.EqualTo((UInt256)(chargesDelegate ? 2 : 3)), "balance of the recipient");
        }
    }

    [Test]
    public void Execute_TransferBeforeEip8037_OnlyEip7702WarmsDefaultAccount([Values] bool ecdsaDisabled)
    {
        UseBogotaWithFrames(eip7851: true);
        _spec.IsEip8037Enabled = false;
        DeployContract(TransferSender.Address, [], 1.Ether);
        DeployContract(TransferTarget, DefaultAccountDelegation(ecdsaDisabled), 1);
        AccessTxTracer tracer = new();

        TransactionResult result = ProcessTraced(TransferFromSender(TransferTarget, 21_000, 1), tracer, out BlockAccessListAtIndex slice, parallel: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.AccessList!.Any(entry => entry.Address == Eip8141Constants.DefaultAccountAddress), Is.EqualTo(!ecdsaDisabled));
            Assert.That(slice.HasAccount(Eip8141Constants.DefaultAccountAddress), Is.EqualTo(!ecdsaDisabled));
        }
    }

    private static byte[] StipendValueCallCode(bool readDefaultAccountBalance)
    {
        Prepare code = Prepare.EvmCode.Op(Instruction.GAS)
            .PushData(0).PushData(0).PushData(0).PushData(0).PushData(1).PushData(TransferTarget).PushData(0).Op(Instruction.CALL)
            .Op(Instruction.GAS).Op(Instruction.SWAP1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.SWAP1).Op(Instruction.SUB).PushData(1).Op(Instruction.SSTORE);
        if (readDefaultAccountBalance)
        {
            code = code.Op(Instruction.GAS).PushData(Eip8141Constants.DefaultAccountAddress).Op(Instruction.BALANCE).Op(Instruction.POP)
                .Op(Instruction.GAS).Op(Instruction.SWAP1).Op(Instruction.SUB).PushData(2).Op(Instruction.SSTORE);
        }

        return code.Op(Instruction.STOP).Done;
    }

    private const ulong GasReadingOverheadAroundTheCall = 7 * GasCostOf.VeryLow + GasCostOf.Base;
    private const ulong GasReadingOverheadAroundTheBalance = GasCostOf.VeryLow + 2 * GasCostOf.Base;

    [TestCase(TransferRecipient.KeyedAccount, 12_000UL)]
    [TestCase(TransferRecipient.CodelessAccount, 12_000UL)]
    [TestCase(TransferRecipient.DelegationToAContract, 15_000UL)]
    [TestCase(TransferRecipient.EcdsaDisabledDelegationToAContract, 15_000UL)]
    public void Execute_ValueCallWithOnlyTheStipendToAKeyedAccount_SucceedsAndLeavesDefaultAccountCold(TransferRecipient recipient, ulong callCharge)
    {
        SetUpTransferRecipient(recipient);
        DeployContract(ValueCaller, StipendValueCallCode(readDefaultAccountBalance: false), 10);
        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();

        (TransactionResult result, CallOutputTracer tracer) = SendFromTransferSender(tracedProcessor, ValueCaller, 3_000_000, 0);

        Assert.That(result.TransactionExecuted && tracer.StatusCode == StatusCode.Success, Is.True, result.ErrorDescription);
        _stateProvider.Get(new StorageCell(ValueCaller, 0), out UInt256 callSucceeded);
        _stateProvider.Get(new StorageCell(ValueCaller, 1), out UInt256 gasAroundTheCall);
        bool inBlockAccessList = tracedState.GetGeneratingBlockAccessList()!.HasAccount(Eip8141Constants.DefaultAccountAddress);
        UInt256 balanceAfterTheCall = _stateProvider.GetBalance(TransferTarget);

        Address warmthProbe = new("0x00000000000000000000000000000000000c2783");
        DeployContract(warmthProbe, StipendValueCallCode(readDefaultAccountBalance: true), 10);
        (TransactionResult probeResult, CallOutputTracer probeTracer) = SendFromTransferSender(_transactionProcessor, warmthProbe, 3_000_000, 0);
        _stateProvider.Get(new StorageCell(warmthProbe, 2), out UInt256 gasAroundTheBalance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(callSucceeded, Is.EqualTo(UInt256.One), "the call with gas 0 and value 1 succeeds on the stipend");
            Assert.That(balanceAfterTheCall, Is.EqualTo((UInt256)2), "the recipient received the wei");
            Assert.That(gasAroundTheCall, Is.EqualTo((UInt256)(callCharge + GasReadingOverheadAroundTheCall)), "net charge of the CALL to the caller");
            Assert.That(callCharge - 12_000UL, Is.EqualTo(recipient is TransferRecipient.KeyedAccount or TransferRecipient.CodelessAccount ? 0UL : Eip8038Constants.ColdAccountAccess), "delegate access paid by the caller");
            Assert.That(inBlockAccessList, Is.False, "DEFAULT_ACCOUNT in the block access list");
            Assert.That(probeResult.TransactionExecuted && probeTracer.StatusCode == StatusCode.Success, Is.True, probeResult.ErrorDescription);
            Assert.That(gasAroundTheBalance, Is.EqualTo((UInt256)(Eip8038Constants.ColdAccountAccess + GasReadingOverheadAroundTheBalance)),
                "BALANCE of DEFAULT_ACCOUNT after the call is cold");
        }
    }

    [TestCase(Instruction.CALL, true, 32)]
    [TestCase(Instruction.STATICCALL, true, 32)]
    [TestCase(Instruction.DELEGATECALL, true, 0)]
    [TestCase(Instruction.CALLCODE, true, 0)]
    [TestCase(Instruction.CALL, false, 0)]
    public void Execute_MessageCallToDefaultAccountDelegation_OnlyEip7702AccessesTheDelegate(Instruction callType, bool ecdsaDisabled, int outputSize)
    {
        UseBogotaWithFrames(eip7851: true);
        DeployContract(TransferSender.Address, [], 1.Ether);
        DeployContract(KeyedAccount, DefaultAccountDelegation(ecdsaDisabled));
        byte[] selector = Padded(Eip8141Constants.Erc721ReceivedSelector);
        DeploySignatureChecker(KeyedAccount, selector, callType: callType, gas: 0);
        Transaction tx = TransferFromSender(SignatureChecker, 3_000_000, 0);
        GethLikeTxMemoryTracer opcodeTracer = new(tx, GethTraceOptions.Default);
        NativePrestateTracer prestateTracer = new(_stateProvider, PrestateOptions(diffMode: false), tx.Hash, tx.SenderAddress, tx.To, releaseSpec: Spec);
        AccessTxTracer accessTracer = new();
        using CompositeTxTracer tracer = new(opcodeTracer, prestateTracer, accessTracer);

        Assert.That(ProcessTraced(tx, tracer, out BlockAccessListAtIndex slice, parallel: false).TransactionExecuted, Is.True);

        using GethLikeTxTrace opcodeTrace = opcodeTracer.BuildResult();
        using GethLikeTxTrace prestateTrace = prestateTracer.BuildResult();
        GethTxTraceEntry call = opcodeTrace.Entries.Single(entry => entry.Opcode == callType.ToString());
        Dictionary<AddressAsKey, NativePrestateTracerAccount> prestate = (Dictionary<AddressAsKey, NativePrestateTracerAccount>)prestateTrace.CustomTracerResult!.Value!;
        using (Assert.EnterMultipleScope())
        {
            AssertCallResult(succeeded: true, outputSize == 0 ? UInt256.Zero : Word(selector), outputSize);
            Assert.That(call.GasCost, Is.EqualTo((ecdsaDisabled ? 1UL : 2UL) * Eip8038Constants.ColdAccountAccess + GasCostOf.Memory));
            Assert.That(slice.HasAccount(Eip8141Constants.DefaultAccountAddress), Is.EqualTo(!ecdsaDisabled));
            Assert.That(accessTracer.AccessList!.Any(entry => entry.Address == Eip8141Constants.DefaultAccountAddress), Is.EqualTo(!ecdsaDisabled));
            Assert.That(prestate.ContainsKey(Eip8141Constants.DefaultAccountAddress), Is.EqualTo(!ecdsaDisabled));
        }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void Execute_NativeKeystoreCall_RecordsCodeAndSignerRowOnlyInFullPrestate(bool frameTx, bool diffMode)
    {
        SetUpKeyedSender();
        if (!frameTx) DeployContract(TransferSender.Address, [], 1.Ether);
        Transaction tx = frameTx
            ? KeyedFrameTx(0, WalletAuth)
            : TransferFromSender(Sender, 500_000, 0, ValidIsValidSignatureData(Sender));
        using NativePrestateTracer tracer = new(_stateProvider, PrestateOptions(diffMode), tx.Hash, tx.SenderAddress, tx.To, transaction: tx, releaseSpec: Spec);

        TransactionResult result = Process(tx, tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        using GethLikeTxTrace trace = tracer.BuildResult();
        AddressAsKey keystore = Eip8141Constants.KeystoreAddress;
        if (diffMode)
        {
            NativePrestateTracerDiffMode? diff = trace.CustomTracerResult?.Value as NativePrestateTracerDiffMode;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(diff?.pre?.ContainsKey(keystore), Is.False);
                Assert.That(diff?.post?.ContainsKey(keystore), Is.False);
            }
            return;
        }

        Dictionary<AddressAsKey, NativePrestateTracerAccount>? prestate = trace.CustomTracerResult?.Value as Dictionary<AddressAsKey, NativePrestateTracerAccount>;
        NativePrestateTracerAccount? account = prestate?.GetValueOrDefault(keystore);
        UInt256 slot = Eip8141KeystoreContracts.RowSlot(Sender, Eip8141KeystoreContracts.KeyId(WalletKey.Address));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account?.Code.ToArray(), Is.EqualTo(Eip8141KeystoreContracts.KeystoreCode));
            Assert.That(account?.Storage?[slot], Is.EqualTo(Eip8141KeystoreContracts.Row(Eip8141KeystoreContracts.AuthenticatorAddress)));
        }
    }

    [TestCase(3_123L, false, false)]
    [TestCase(3_124L, true, false)]
    [TestCase(14_641L, true, false)]
    [TestCase(14_642L, true, true)]
    public void Execute_IsValidSignatureWithAValidSignatureAndTooLittleGas_AnswersInvalidInsteadOfHalting(long gas, bool callSucceeds, bool answersValid)
    {
        UseBogotaWithFrames(eip7851: true);
        DeployKeystore();
        SetUpKeyedAccount(KeyedAccount);
        DeployContract(TransferSender.Address, [], 1.Ether);
        DeploySignatureChecker(KeyedAccount, ValidIsValidSignatureData(KeyedAccount), gas: gas);
        ulong keystoreCallCharge = KeystoreCallCharge(Eip8141KeystoreContracts.AuthenticatorAddress.Bytes.Length + SignatureLength, keystoreWarm: false);

        (TransactionResult result, CallOutputTracer tracer) = SendFromTransferSender(_transactionProcessor, SignatureChecker, 3_000_000, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted && tracer.StatusCode == StatusCode.Success, Is.True, result.ErrorDescription);
            Assert.That(keystoreCallCharge, Is.EqualTo(3_124UL), "the Keystore call charge that the call must cover");
            AssertCallResult(callSucceeds, callSucceeds ? Word(Eip8141DefaultCode.Erc1271Output(answersValid)) : UInt256.Zero, callSucceeds ? 32 : 0);
        }
    }
}
