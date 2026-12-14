// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
using Nethermind.Core.Test.Builders;
using Nethermind.Xdc.Spec;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

[Parallelizable(ParallelScope.All)]
internal class XdcTxValidatorTests
{
    private static readonly Address BlockSignerContract = TestItem.AddressA;

    private static readonly XdcReleaseSpec Spec = new()
    {
        BlockSignerContract = BlockSignerContract,
        IsEip155Enabled = true,
        IsEip1559Enabled = true,
        IsEip2028Enabled = true,
        IsEip4844Enabled = true,
        IsEip7623Enabled = true,
        MaxBlobCount = Eip4844Constants.DefaultMaxBlobCount,
    };

    private static readonly TxValidator StandardTxValidator = new(TestBlockchainIds.ChainId);
    private static readonly XdcTxValidator Validator = new(StandardTxValidator);

    [TestCase(0UL)]
    [TestCase(21_500UL, Description = "Covers the intrinsic gas of the sign calldata, but not its EIP-7623 floor")]
    public void IsWellFormed_SignTxBelowRequiredGas_IsAccepted(ulong gasLimit)
    {
        byte[] signData = SignTransactionManager.CreateTxSign(99, Hash256.Zero, 0, BlockSignerContract, TestItem.AddressB).Data.ToArray();
        Transaction signTx = BuildLegacyTx(BlockSignerContract, signData, gasLimit);
        Transaction regularTx = BuildLegacyTx(TestItem.AddressC, signData, gasLimit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validator.IsWellFormed(signTx, Spec).AsBool(), Is.True);
            Assert.That(Validator.IsWellFormed(regularTx, Spec).Error, Does.StartWith(TxErrorMessages.IntrinsicGasTooLow));
        }
    }

    [Test]
    public void IsWellFormed_BlobTx_IsRejected()
    {
        Transaction blobTx = Build.A.Transaction
            .WithShardBlobTxTypeAndFields(isMempoolTx: false)
            .WithTo(TestItem.AddressC)
            .WithChainId(TestBlockchainIds.ChainId)
            .WithMaxFeePerGas(1)
            .WithGasLimit(21_000)
            .SignedAndResolved()
            .TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StandardTxValidator.IsWellFormed(blobTx, Spec).Error, Is.Null);
            Assert.That(Validator.IsWellFormed(blobTx, Spec).Error, Is.EqualTo(TxErrorMessages.InvalidTxType(Spec.Name)));
        }
    }

    private static Transaction BuildLegacyTx(Address to, byte[] data, ulong gasLimit) =>
        Build.A.Transaction
            .WithTo(to)
            .WithData(data)
            .WithGasLimit(gasLimit)
            .WithGasPrice(0)
            .SignedAndResolved()
            .TestObject;
}
