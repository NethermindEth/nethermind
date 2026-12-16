// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Test.Helpers;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

internal class XdcReceiptsTrieTests
{
    private static readonly Address BlockSigner = TestItem.AddressE;

    private static XdcReleaseSpec Spec => new() { BlockSignerContract = BlockSigner, RandomizeSMCBinary = TestItem.AddressC };

    private static TxReceipt Receipt(Address recipient, TxType type) => new()
    {
        TxType = type,
        Recipient = recipient,
        StatusCode = StatusCode.Success,
        GasUsedTotal = 0,
        Logs = [new LogEntry(recipient, [], [])],
        Bloom = Bloom.Empty,
    };

    // Receipts as a peer sends them: no recipient, only what the receipt encoding carries.
    private static TxReceipt Received(LogEntry log, TxType type) => new()
    {
        TxType = type,
        StatusCode = StatusCode.Success,
        GasUsedTotal = 0,
        Logs = [log],
        Bloom = Bloom.Empty,
    };

    private static readonly XdcReceiptsRootCalculator Calculator = new(ReceiptsRootCalculator.Instance);

    private static Hash256 Root(params TxReceipt[] receipts) =>
        ReceiptTrie.CalculateRoot(Spec, receipts, Rlp.GetDecoderOrThrow<TxReceipt>(RlpDecoderKey.Trie));

    [TestCase(TxType.EIP1559)]
    [TestCase(TxType.AccessList)]
    public void SignTransactionReceipt_IsEncodedAsLegacy(TxType txType)
    {
        TxReceipt typed = Receipt(BlockSigner, txType);

        Hash256 asEncoded = Root(XdcBlockProcessor.AsEncodedForTrie([typed], Spec));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asEncoded, Is.EqualTo(Root(Receipt(BlockSigner, TxType.Legacy))));
            Assert.That(asEncoded, Is.Not.EqualTo(Root(typed)));
        }
    }

    [TestCase(TxType.EIP1559)]
    [TestCase(TxType.AccessList)]
    public void OtherRecipientReceipt_KeepsItsType(TxType txType)
    {
        TxReceipt randomize = Receipt(TestItem.AddressC, txType);
        TxReceipt ordinary = Receipt(TestItem.AddressD, txType);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Root(XdcBlockProcessor.AsEncodedForTrie([randomize], Spec)), Is.EqualTo(Root(randomize)));
            Assert.That(Root(XdcBlockProcessor.AsEncodedForTrie([ordinary], Spec)), Is.EqualTo(Root(ordinary)));
        }
    }

    // The caller keeps using these receipts after the root is taken — they are what gets stored and
    // served over RPC — so the trie encoding must not reach back into the array or the receipts in it.
    [Test]
    public void OriginalReceipts_AreNotTouched()
    {
        TxReceipt signReceipt = Receipt(BlockSigner, TxType.EIP1559);
        TxReceipt[] receipts = [signReceipt, Receipt(TestItem.AddressD, TxType.EIP1559), Receipt(TestItem.AddressD, TxType.Legacy)];
        TxReceipt[] before = (TxReceipt[])receipts.Clone();
        TxType[] typesBefore = Array.ConvertAll(receipts, r => r.TxType);

        TxReceipt[] forTrie = XdcBlockProcessor.AsEncodedForTrie(receipts, Spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forTrie, Is.Not.SameAs(receipts));
            for (int i = 0; i < receipts.Length; i++)
            {
                Assert.That(receipts[i], Is.SameAs(before[i]));
                Assert.That(receipts[i].TxType, Is.EqualTo(typesBefore[i]));
            }
        }
    }

    [Test]
    public void NothingToAdjust_ReturnsTheSameArray()
    {
        TxReceipt[] receipts = [Receipt(TestItem.AddressD, TxType.EIP1559), Receipt(BlockSigner, TxType.Legacy)];

        Assert.That(XdcBlockProcessor.AsEncodedForTrie(receipts, Spec), Is.SameAs(receipts));
    }

    [TestCase(TxType.EIP1559)]
    [TestCase(TxType.AccessList)]
    public void ReceivedSignTransactionReceipt_MatchesTheRootOfItsLegacyEncoding(TxType txType)
    {
        TxReceipt[] received = [Received(new LogEntry(BlockSigner, [], []), txType), Received(new LogEntry(TestItem.AddressD, [], []), txType)];
        Hash256 headerRoot = Root(Received(new LogEntry(BlockSigner, [], []), TxType.Legacy), received[1]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReceiptsRootCalculator.Instance.GetReceiptsRoot(received, Spec, headerRoot), Is.Not.EqualTo(headerRoot));
            Assert.That(Calculator.GetReceiptsRoot(received, Spec, headerRoot), Is.EqualTo(headerRoot));
        }
    }

    [Test]
    public void ReceivedReceiptsTheRootTakesAsTheyAre_AreNotRetyped()
    {
        TxReceipt[] received = [Received(new LogEntry(BlockSigner, [], []), TxType.EIP1559)];
        Hash256 typedRoot = Root(received);

        Assert.That(Calculator.GetReceiptsRoot(received, Spec, typedRoot), Is.EqualTo(typedRoot));
    }

    [Test]
    public void ReceivedReceiptWithAnotherLog_KeepsItsType([Values] bool fromBlockSigner)
    {
        LogEntry log = fromBlockSigner ? new LogEntry(BlockSigner, [], [TestItem.KeccakA]) : new LogEntry(TestItem.AddressD, [], []);
        TxReceipt[] received = [Received(log, TxType.EIP1559)];
        Hash256 legacyRoot = Root(Received(log, TxType.Legacy));

        Assert.That(Calculator.GetReceiptsRoot(received, Spec, legacyRoot), Is.EqualTo(Root(received)));
    }

    [Test]
    public async Task XdcContainer_ChecksReceivedReceiptsWithTheXdcCalculator()
    {
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create();

        Assert.That(chain.Container.Resolve<IReceiptsRootCalculator>(), Is.TypeOf<XdcReceiptsRootCalculator>());
    }
}
