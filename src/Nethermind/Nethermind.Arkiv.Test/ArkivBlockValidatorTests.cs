// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Arkiv.Execution;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

[TestFixture]
public sealed class ArkivBlockValidatorTests
{
    private const ulong ChainId = TestBlockchainIds.ChainId;
    private static readonly IReleaseSpec Spec = Prague.Instance;

    [TestCase(TxType.AccessList)]
    [TestCase(TxType.EIP1559)]
    public void Accepts_typed_transfer_with_access_list_at_transfer_gas(TxType type)
    {
        Transaction transaction = BuildTypedTransfer(type);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.True);
            Assert.That(new TxValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.False);
        }
    }

    [Test]
    public void Accepts_blob_transfer_with_access_list_at_transfer_gas()
    {
        Transaction transaction = BuildBlobTransfer();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.True);
            Assert.That(new TxValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.False);
        }
    }

    [Test]
    public void Accepts_set_code_transfer_with_authorization_at_transfer_gas()
    {
        Transaction transaction = BuildSetCodeTransfer([new AuthorizationTuple(0, TestItem.AddressA, 0, 0, 0, 0)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.True);
            Assert.That(new TxValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.False);
        }
    }

    [Test]
    public void Accepts_set_code_transfer_with_empty_authorization_list()
    {
        Transaction transaction = BuildSetCodeTransfer([]);

        Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.True);
    }

    [TestCase(TxType.Legacy)]
    [TestCase(TxType.AccessList)]
    [TestCase(TxType.EIP1559)]
    [TestCase(TxType.SetCode)]
    public void Rejects_contract_creation_for_supported_transaction_types(TxType type)
    {
        Transaction transaction = BuildContractCreation(type);

        Assert.That(
            new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).Error,
            Is.EqualTo(TxErrorMessages.NotAllowedCreateTransaction));
    }

    [Test]
    public void Rejects_data_that_exceeds_transfer_gas()
    {
        Transaction transaction = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithChainId(ChainId)
            .WithTo(TestItem.AddressB)
            .WithData([1])
            .WithAccessList(AccessList.Empty)
            .WithMaxFeePerGas(1)
            .WithMaxPriorityFeePerGas(1)
            .WithGasLimit(GasCostOf.Transaction)
            .SignedAndResolved()
            .TestObject;

        Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.False);
    }

    [TestCase(0, 21_009UL, ExpectedResult = false)]
    [TestCase(0, 21_010UL, ExpectedResult = true)]
    [TestCase(1, 21_039UL, ExpectedResult = false)]
    [TestCase(1, 21_040UL, ExpectedResult = true)]
    public bool Floor_pricing_uses_Arkiv_data_tokens(byte data, ulong gasLimit)
    {
        Transaction transaction = Build.A.Transaction
            .WithType(TxType.Legacy)
            .WithChainId(ChainId)
            .WithTo(TestItem.AddressB)
            .WithData([data])
            .WithGasLimit(gasLimit)
            .SignedAndResolved()
            .TestObject;

        return new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool();
    }

    [Test]
    public void Validates_typed_transfer_through_Arkiv_block_validator()
    {
        TestSpecProvider specProvider = new(Spec);
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        Block block = Build.A.Block
            .WithParent(parent)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithWithdrawals(Array.Empty<Withdrawal>())
            .WithTransactions(BuildTypedTransfer(TxType.AccessList))
            .TestObject;
        ArkivBlockValidator validator = new(specProvider, Always.Valid, Always.Valid, LimboLogs.Instance);

        Assert.That(validator.ValidateSuggestedBlock(block, parent, out string? error, validateHashes: false), Is.True, error);
    }

    private static Transaction BuildTypedTransfer(TxType type)
    {
        TransactionBuilder<Transaction> builder = Build.A.Transaction
            .WithType(type)
            .WithChainId(ChainId)
            .WithTo(TestItem.AddressB)
            .WithGasLimit(GasCostOf.Transaction)
            .WithAccessList(new AccessList.Builder().AddAddress(TestItem.AddressC).Build());

        if (type == TxType.EIP1559)
        {
            builder.WithMaxFeePerGas(1).WithMaxPriorityFeePerGas(1);
        }

        return builder.SignedAndResolved().TestObject;
    }

    private static Transaction BuildBlobTransfer() => Build.A.Transaction
        .WithType(TxType.Blob)
        .WithChainId(ChainId)
        .WithTo(TestItem.AddressB)
        .WithGasLimit(GasCostOf.Transaction)
        .WithMaxFeePerGas(1)
        .WithMaxPriorityFeePerGas(1)
        .WithMaxFeePerBlobGas(1)
        .WithBlobVersionedHashes(1)
        .WithAccessList(new AccessList.Builder().AddAddress(TestItem.AddressC).Build())
        .SignedAndResolved()
        .TestObject;

    private static Transaction BuildContractCreation(TxType type)
    {
        TransactionBuilder<Transaction> builder = Build.A.Transaction
            .WithType(type)
            .WithChainId(ChainId)
            .WithTo(null)
            .WithData(Array.Empty<byte>())
            .WithGasLimit(100_000);

        if (type is TxType.AccessList)
        {
            builder.WithAccessList(AccessList.Empty);
        }

        if (type is TxType.EIP1559 or TxType.SetCode)
        {
            builder.WithMaxFeePerGas(1).WithMaxPriorityFeePerGas(1);
        }

        if (type is TxType.SetCode)
        {
            builder.WithAuthorizationCode(Array.Empty<AuthorizationTuple>());
        }

        return builder.SignedAndResolved().TestObject;
    }

    private static Transaction BuildSetCodeTransfer(AuthorizationTuple[] authorizations) => Build.A.Transaction
        .WithType(TxType.SetCode)
        .WithChainId(ChainId)
        .WithTo(TestItem.AddressB)
        .WithGasLimit(GasCostOf.Transaction)
        .WithMaxFeePerGas(1)
        .WithMaxPriorityFeePerGas(1)
        .WithAuthorizationCode(authorizations)
        .SignedAndResolved()
        .TestObject;
}
