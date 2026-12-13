// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Consensus;
using Nethermind.Consensus.AuRa.Transactions;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.AuRa.Test.Transactions
{
    public class GeneratedTxSourceSealerTests
    {
        [Test]
        public void transactions_are_addable_to_block_after_sealing()
        {
            int chainId = 5;
            BlockHeader blockHeader = Build.A.BlockHeader.TestObject;
            GeneratedTransaction tx1 = Build.A.GeneratedTransaction.WithSenderAddress(TestItem.AddressA).TestObject;
            GeneratedTransaction tx2 = Build.A.GeneratedTransaction.WithSenderAddress(TestItem.AddressA).TestObject;
            ITimestamper timestamper = Substitute.For<ITimestamper>();
            IStateReader stateReader = Substitute.For<IStateReader>();
            Address nodeAddress = TestItem.AddressA;

            ulong expectedNonce = 10;
            stateReader.TryGetAccount(blockHeader, nodeAddress, out Arg.Any<AccountStruct>())
                .Returns(x =>
                {
                    x[2] = new AccountStruct(expectedNonce, 0UL);
                    return true;
                });

            ulong expectedTimeStamp = 100;
            timestamper.UnixTime.Returns(UnixTime.FromSeconds(expectedTimeStamp));

            ulong gasLimit = 200;
            ITxSource innerTxSource = Substitute.For<ITxSource>();
            BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(blockHeader.Number + 1).TestObject;
            innerTxSource.GetTransactions(blockHeader, targetBlock, gasLimit).Returns(new MempoolTransaction[] { tx1, tx2 });

            TxSealer txSealer = new(new Signer((ulong)chainId, Build.A.PrivateKey.TestObject, LimboLogs.Instance), timestamper);
            GeneratedTxSource transactionFiller = new(innerTxSource, txSealer, stateReader, LimboLogs.Instance);

            MempoolTransaction[] sealedTxs = transactionFiller.GetTransactions(blockHeader, targetBlock, gasLimit).ToArray();
            Transaction sealedTx1 = sealedTxs.First().Transaction;
            Transaction sealedTx2 = sealedTxs.Skip(1).First().Transaction;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sealedTx1.IsSigned, Is.True);
                Assert.That(sealedTx1.Nonce, Is.EqualTo(expectedNonce));
                Assert.That(sealedTx1.Hash, Is.EqualTo(tx1.CalculateHash()));
                Assert.That(sealedTxs[0].Timestamp, Is.EqualTo((UInt256)expectedTimeStamp));

                Assert.That(sealedTx2.IsSigned, Is.True);
                Assert.That(sealedTx2.Nonce, Is.EqualTo(expectedNonce + 1));
                Assert.That(sealedTx2.Hash, Is.Not.EqualTo(tx1.CalculateHash()));
                Assert.That(sealedTxs[1].Timestamp, Is.EqualTo((UInt256)expectedTimeStamp));
            }
        }
    }
}
