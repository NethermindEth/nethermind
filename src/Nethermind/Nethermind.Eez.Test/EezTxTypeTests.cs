// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public partial class EezTxTypeTests
{
    private const ulong ChainId = 6290;

    private TxValidator _txValidator = null!;

    [SetUp]
    public void Setup()
    {
        _txValidator = new TxValidator(ChainId);
        _txValidator.RegisterValidator(EezConstants.SystemTxType, EezTxType.CreateValidator(ChainId));
    }

    [Test]
    public void IsWellFormed_SystemTransaction_IsAcceptedOnlyOnceRegistered()
    {
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(new TxValidator(ChainId).IsWellFormed(SystemTransaction(), Osaka.Instance).AsBool(), Is.False,
        "precondition: block import rejects the type until the plugin registers it");
        Assert.That(_txValidator.IsWellFormed(SystemTransaction(), Osaka.Instance).AsBool(), Is.True,
            "an unsigned system transaction is well formed once its validator is registered");
    }

    [TestCase(false, "system transactions keep the chain id check", TestName = "IsWellFormed_SystemTransactionForOtherChain_IsRejected")]
    [TestCase(true, "EIP-2681 caps the nonce of every transaction", TestName = "IsWellFormed_SystemTransactionWithMaximumNonce_IsRejected")]
    public void IsWellFormed_SystemTransactionOutsideChainOrNonceRange_IsRejected(bool nonce, string because)
    {
        Transaction tx = SystemTransaction();
        if (nonce) tx.Nonce = ulong.MaxValue;
        else tx.ChainId = ChainId + 1;
        Assert.That(_txValidator.IsWellFormed(tx, Osaka.Instance).AsBool(), Is.False, because);
    }

    [TestCase(418_905, true, TestName = "IsWellFormed_CalldataFloorWithinBudget_IsAccepted")]
    [TestCase(418_906, false, TestName = "IsWellFormed_CalldataFloorBeyondBudget_IsRejected")]
    public void IsWellFormed_SystemTransactionCalldata_IsBoundByTheEip7623FloorOfItsBudget(int nonZeroBytes, bool expectedValid)
    {
        byte[] data = new byte[nonZeroBytes];
        Array.Fill(data, (byte)0xff);
        Transaction tx = SystemTransactions.Create(ChainId, data: data);
        Assert.That(_txValidator.IsWellFormed(tx, Osaka.Instance).AsBool(), Is.EqualTo(expectedValid),
            "the EIP-7623 calldata floor, not only the standard intrinsic cost, must fit the system transaction gas cap");
    }

    private static Transaction SystemTransaction() => SystemTransactions.Create(ChainId);

    [Test]
    public void CreateDecoder_ChoosesExactProfileType([Values] bool native)
    {
        EezChainRules rules = native ? NativeTxRules() : LegacyTxRules();
        Assert.That((EezTxType.CreateDecoder(rules).Type, EezTxType.CreateDecoder().Type),
            Is.EqualTo((native ? EezConstants.NativeSystemTxType : EezConstants.SystemTxType, EezConstants.SystemTxType)));
    }

    [Test]
    public void CreateValidator_NativeType_IsLocalToRegisteredProfile()
    {
        Transaction tx = NativeEnvelope();
        TxValidator native = NativeTxValidator();
        Assert.That((new TxValidator(ChainId).IsWellFormed(tx, Osaka.Instance).AsBool(), _txValidator.IsWellFormed(tx, Osaka.Instance).AsBool(),
                native.IsWellFormed(tx, Osaka.Instance).AsBool(), native.IsWellFormed(SystemTransaction(), Osaka.Instance).AsBool()),
            Is.EqualTo((false, false, true, false)));
    }

    private static readonly string[] InvalidNativeEnvelopeFields =
        ["sender", "target", "source", "nonce", "signature", "gas-price", "max-fee", "blob-fee", "access", "authorization", "blobs", "chain", "history-target", "intrinsic", "floor"];

    [Test]
    public void CreateValidator_NativeInvalidFields_RejectBeforeBlockExecution([ValueSource(nameof(InvalidNativeEnvelopeFields))] string field)
    {
        Transaction tx = NativeEnvelope();
        switch (field)
        {
            case "sender": tx.SenderAddress = EezConstants.SystemAddress; break;
            case "target": tx.To = TestItem.AddressA; break;
            case "source": tx.ExtensionData = null; break;
            case "nonce": tx.Nonce = 1; break;
            case "signature": tx.Signature = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject.Signature; break;
            case "gas-price": tx.GasPrice = 1; break;
            case "max-fee": tx.DecodedMaxFeePerGas = 1; break;
            case "blob-fee": tx.MaxFeePerBlobGas = UInt256.Zero; break;
            case "access": tx.AccessList = AccessList.Empty; break;
            case "authorization": tx.AuthorizationList = []; break;
            case "blobs": tx.BlobVersionedHashes = []; break;
            case "chain": tx.ChainId = ChainId + 1; break;
            case "history-target": tx.To = EezConstants.L1HistoryAddress; tx.GasLimit = EezConstants.L1HistoryTxGasCap; break;
            case "intrinsic": tx.GasLimit = 20_999; break;
            case "floor":
                byte[] bytes = new byte[10_000];
                bytes.AsSpan().Fill(1);
                tx.Data = bytes;
                tx.GasLimit = 200_000;
                break;
        }
        Assert.That(NativeTxValidator().IsWellFormed(tx, Osaka.Instance).AsBool(), Is.False);
    }

    [Test]
    public void CreateTxValidator_UsesOnlySelectedWireProfile([Values] bool native)
    {
        ITxValidator validator = EezStatelessExecutor.CreateTxValidator(ChainId, native ? NativeTxRules() : LegacyTxRules());
        Assert.That((validator.IsWellFormed(NativeEnvelope(), Osaka.Instance).AsBool(), validator.IsWellFormed(SystemTransaction(), Osaka.Instance).AsBool()),
            Is.EqualTo((native, !native)));
    }

    private static TxValidator NativeTxValidator()
    {
        TxValidator validator = new(ChainId);
        validator.RegisterValidator(EezConstants.NativeSystemTxType, EezTxType.CreateValidator(ChainId, NativeTxRules()));
        return validator;
    }

    private static readonly RollupXSchedule Schedule = new(2, 6, new RollupXL1Reference(1, 99, TestItem.KeccakA, 108, TestItem.KeccakB), 120);

    private static EezChainRules NativeTxRules() => EezChainRules.NativeRollupX(Schedule, TestItem.AddressD);

    private static EezChainRules LegacyTxRules() => EezChainRules.RollupX(Schedule);

    private static Transaction NativeEnvelope() => new()
    {
        Type = EezConstants.NativeSystemTxType,
        ChainId = ChainId,
        SenderAddress = Address.SystemUser,
        ExtensionData = TestItem.KeccakC,
        To = EezConstants.RollupXEezl2Address,
        GasLimit = EezChainRules.RollupXSystemTxGasCap,
    };
}
