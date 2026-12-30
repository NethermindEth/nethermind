// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.TxPool;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Test.Helpers;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

[Parallelizable(ParallelScope.All)]
internal class XdcTxSenderTests
{
    private static readonly Address BlockSigner = TestItem.AddressA;
    private static readonly Address Randomize = TestItem.AddressB;

    [TestCase("0x00000000000000000000000000000000000000aa", false, TestName = "Regular transaction is sent")]
    [TestCase(null, true, TestName = "Transaction to BlockSigners is refused")]
    [TestCase(null, false, TestName = "Transaction to RandomizeSMC is refused")]
    public async Task SendTransaction_RefusesSpecialTransactions(string? regularTo, bool toBlockSigner)
    {
        ITxSender inner = Substitute.For<ITxSender>();
        inner.SendTransaction(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>())
            .Returns(new ValueTask<(Hash256, AcceptTxResult?)>((Keccak.Zero, AcceptTxResult.Accepted)));
        IXdcReleaseSpec spec = Substitute.For<IXdcReleaseSpec>();
        spec.BlockSignerContract.Returns(BlockSigner);
        spec.RandomizeSMCBinary.Returns(Randomize);
        IChainHeadSpecProvider specProvider = Substitute.For<IChainHeadSpecProvider>();
        specProvider.GetCurrentHeadSpec().Returns(spec);
        XdcTxSender sender = new(inner, specProvider);

        Address to = regularTo is null ? toBlockSigner ? BlockSigner : Randomize : new Address(regularTo);
        Transaction tx = Build.A.Transaction.WithTo(to).TestObject;

        (_, AcceptTxResult? result) = await sender.SendTransaction(tx, TxHandlingOptions.PersistentBroadcast);

        bool refused = regularTo is null;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.Equals(AcceptTxResult.Accepted), Is.EqualTo(!refused));
            await inner.Received(refused ? 0 : 1).SendTransaction(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>());
        }
    }

    [Test]
    public async Task SendTransaction_FromTheContainer_RefusesASignTransactionWithTheReferenceMessage()
    {
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create(5);
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec(chain.BlockTree.Head!.Number + 1);
        PrivateKey sender = chain.MasterNodeCandidates[0];
        Transaction tx = Build.A.Transaction
            .WithTo(spec.BlockSignerContract)
            .WithGasPrice(0)
            .WithNonce(chain.TxPool.GetLatestPendingNonce(sender.Address))
            .SignedAndResolved(new EthereumEcdsa(chain.SpecProvider.ChainId), sender)
            .TestObject;

        (_, AcceptTxResult? result) = await chain.Container.Resolve<ITxSender>().SendTransaction(tx, TxHandlingOptions.PersistentBroadcast);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.ToString(), Is.EqualTo("don't allow transaction sent to BlockSigners & RandomizeSMC smart contract via API"));
            Assert.That(chain.TxPool.GetPendingTransactions().Any(t => t.Hash == tx.Hash), Is.False);
        }
    }
}
