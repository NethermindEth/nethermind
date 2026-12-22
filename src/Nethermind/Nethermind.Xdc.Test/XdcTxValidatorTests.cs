// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.TxPool;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Test.Helpers;
using Nethermind.Xdc.Types;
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
        ValidateChainId = true,
        IsEip1559Enabled = true,
        IsEip2028Enabled = true,
        IsEip4844Enabled = true,
        IsEip7623Enabled = true,
        MaxBlobCount = Eip4844Constants.DefaultMaxBlobCount,
    };

    private static readonly TxValidator StandardTxValidator = new(TestBlockchainIds.ChainId);

    private static IEnumerable<ITxValidator> Validators()
    {
        yield return new XdcTxValidator(StandardTxValidator);
        SpecChangeTxValidator specChangeTxValidator = new(TestBlockchainIds.ChainId);
        yield return new XdcSpecChangeTxValidator(specChangeTxValidator, specChangeTxValidator);
    }

    // 21,500 covers the intrinsic gas of the sign calldata, but not its EIP-7623 floor.
    [Test]
    public void IsWellFormed_SignTxBelowRequiredGas_IsAccepted(
        [Values(0UL, 21_500UL)] ulong gasLimit,
        [ValueSource(nameof(Validators))] ITxValidator validator)
    {
        Transaction signTx = BuildLegacyTx(BlockSignerContract, SignData(), gasLimit);
        Transaction regularTx = BuildLegacyTx(TestItem.AddressC, SignData(), gasLimit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validator.IsWellFormed(signTx, Spec).AsBool(), Is.True);
            Assert.That(validator.IsWellFormed(regularTx, Spec).Error, Does.StartWith(TxErrorMessages.IntrinsicGasTooLow));
        }
    }

    // Only an intrinsic gas failure is waived, which relies on it being checked last: any other failure must remain.
    [Test]
    public void IsWellFormed_SignTxBelowRequiredGasWithWrongChainId_IsRejected([ValueSource(nameof(Validators))] ITxValidator validator)
    {
        Transaction signTx = Build.A.Transaction
            .WithTo(BlockSignerContract)
            .WithData(SignData())
            .WithGasLimit(0)
            .WithGasPrice(0)
            .SignedAndResolved(new EthereumEcdsa(TestBlockchainIds.ChainId + 1), TestItem.PrivateKeyA)
            .TestObject;

        ValidationResult result = validator.IsWellFormed(signTx, Spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.AsBool(), Is.False);
            Assert.That(TxErrorMessages.IsIntrinsicGasError(result.Error), Is.False, result.Error);
        }
    }

    [Test]
    public void IsWellFormed_BlobTx_IsRejected([ValueSource(nameof(Validators))] ITxValidator validator)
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
            Assert.That(validator.IsWellFormed(blobTx, Spec).Error, Is.EqualTo(TxErrorMessages.InvalidTxType(Spec.Name)));
            if (validator is ILightTxValidator lightTxValidator)
                Assert.That(lightTxValidator.IsWellFormedLight(new LightTransaction(blobTx), Spec).Error, Is.EqualTo(TxErrorMessages.InvalidTxType(Spec.Name)));
        }
    }

    [Test]
    public async Task Container_DecoratesBothValidators_AndKeepsSpecChangeValidation()
    {
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Container.Resolve<ITxValidator>(), Is.TypeOf<XdcTxValidator>());
            Assert.That(chain.Container.ResolveKeyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey), Is.TypeOf<XdcSpecChangeTxValidator>());
        }
    }

    // The first sign transaction is produced into the fork block, before the pool revalidates for the new spec. The
    // last one, held back by a nonce gap, stays pending across the fork until the gap is filled.
    [Test]
    public async Task SignTxBelowIntrinsicGas_PendingAcrossAFork_IsIncludedInValidBlocks()
    {
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create(5);
        XdcBlockHeader head = (XdcBlockHeader)chain.BlockTree.Head!.Header;
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec(head.Number + 1);
        Snapshot snapshot = chain.Container.Resolve<ISnapshotManager>().GetSnapshotByBlockNumber(head.Number + 1, spec)!;
        PrivateKey candidate = chain.MasterNodeCandidates.First(k => snapshot.NextEpochCandidates.Contains(k.Address));
        ulong nonce = chain.TxPool.GetLatestPendingNonce(candidate.Address);

        Transaction includedAtFork = LowGasSignTx(chain, candidate, nonce);
        Transaction gapFiller = LowGasSignTx(chain, candidate, nonce + 1);
        Transaction pendingAcrossFork = LowGasSignTx(chain, candidate, nonce + 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.TxPool.SubmitTx(includedAtFork, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(chain.TxPool.SubmitTx(pendingAcrossFork, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        TestSpecProvider specProvider = (TestSpecProvider)chain.SpecProvider;
        specProvider.NextForkSpec = ((XdcReleaseSpec)specProvider.GetSpec(head)).Clone();
        specProvider.ForkOnBlockNumber = head.Number + 1;

        // Fills the gap once the fork block is built but before the pool takes it as its head, so the pool's sweep for
        // the fork spec runs only after it: a sender none of whose transactions is at the account nonce is dropped
        // whatever the validator.
        AcceptTxResult? gapFillerResult = null;
        void SubmitGapFiller(object? sender, BlockEventArgs e)
        {
            chain.BranchProcessor.BlockProcessing -= SubmitGapFiller;
            gapFillerResult = chain.TxPool.SubmitTx(gapFiller, TxHandlingOptions.None);
        }
        chain.BranchProcessor.BlockProcessing += SubmitGapFiller;

        Block forkBlock = await chain.AddBlock();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gapFillerResult, Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(specProvider.GetSpec(forkBlock.Header), Is.Not.SameAs(specProvider.GetSpec(head)));
        }

        Assert.That(() => chain.TxPool.GetPendingForProduction(forkBlock.Header, false, UInt256.Zero).IsRevalidated, Is.True.After(5000, 50));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.TxPool.TryGetPendingTransaction(gapFiller.Hash, out _), Is.True);
            Assert.That(chain.TxPool.TryGetPendingTransaction(pendingAcrossFork.Hash, out _), Is.True);
        }

        Block nextBlock = await chain.AddBlock();
        ITxValidator blockTxValidator = chain.Container.Resolve<ITxValidator>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkBlock.Transactions.Select(t => t.Hash), Does.Contain(includedAtFork.Hash));
            Assert.That(nextBlock.Transactions.Select(t => t.Hash), Does.Contain(gapFiller.Hash).And.Contain(pendingAcrossFork.Hash));
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(nextBlock.Hash));

            // Locally produced blocks skip block validation, so check their transactions as it does.
            foreach (Block block in new[] { forkBlock, nextBlock })
            {
                foreach (Transaction tx in block.Transactions)
                {
                    Assert.That(blockTxValidator.IsWellFormed(tx, chain.SpecProvider.GetSpec(block.Header), block.Header.GasLimit).AsBool(), Is.True, $"transaction {tx.Hash} in block {block.Number}");
                }
            }
        }
    }

    private static Transaction LowGasSignTx(XdcTestBlockchain chain, PrivateKey candidate, ulong nonce)
    {
        XdcBlockHeader head = (XdcBlockHeader)chain.BlockTree.Head!.Header;
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec(head.Number + 1);
        Transaction tx = Build.A.Transaction
            .WithTo(spec.BlockSignerContract)
            .WithData(SignTransactionManager.CreateTxSign(head.Number, head.Hash!, nonce, spec.BlockSignerContract, candidate.Address).Data.ToArray())
            .WithGasLimit(21_000)
            // Priced because the test pool rejects zero-fee transactions, which a node's pool admits.
            .WithGasPrice(XdcConstants.DefaultMinGasPrice * XdcConstants.Gas50xMultiplier)
            .WithType(TxType.Legacy)
            .WithNonce(nonce)
            .TestObject;
        new Signer(chain.SpecProvider.ChainId, candidate, NullLogManager.Instance).TrySign(tx);
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    private static byte[] SignData() =>
        SignTransactionManager.CreateTxSign(99, Hash256.Zero, 0, BlockSignerContract, TestItem.AddressB).Data.ToArray();

    private static Transaction BuildLegacyTx(Address to, byte[] data, ulong gasLimit) =>
        Build.A.Transaction
            .WithTo(to)
            .WithData(data)
            .WithGasLimit(gasLimit)
            .WithGasPrice(0)
            .SignedAndResolved()
            .TestObject;
}
