// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.TxPool;
using Nethermind.Xdc.Spec;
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
}
