// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using NUnit.Framework;
using System.Collections.Generic;
using System.Text;
using Nethermind.Config;

namespace Nethermind.Consensus.Test
{
    public class BlockExtensionsTests
    {
        private static IEnumerable<TestCaseData> IsByNethermindNodeCases()
        {
            yield return new TestCaseData(Encoding.ASCII.GetBytes(BlocksConfig.DefaultExtraData)).Returns(true).SetName("Default extra data");
            yield return new TestCaseData(Encoding.ASCII.GetBytes("helloNeThErMiNdWorld!")).Returns(true).SetName("Contains Nethermind");
            yield return new TestCaseData(new byte[] { 1, 2, 3 }).Returns(false).SetName("Random bytes");
            yield return new TestCaseData(null).Returns(false).SetName("Null extra data");
        }

        [TestCaseSource(nameof(IsByNethermindNodeCases))]
        public bool Is_by_nethermind_node(byte[] extraData)
        {
            Block block = Build.A.Block.WithExtraData(extraData).TestObject;
            return block.IsByNethermindNode();
        }

        [Test]
        public void TrySetTransactions_keeps_the_sidecar_of_each_kept_transaction()
        {
            MempoolTransaction blobTx = Build.A.Transaction.WithShardBlobTxTypeAndFields().SignedAndResolved().MempoolTestObject;
            Transaction otherTx = Build.A.Transaction.WithNonce(1).SignedAndResolved().TestObject;
            BlockToProduce block = new(Build.A.BlockHeader.TestObject, [blobTx, otherTx], []);

            bool set = block.TrySetTransactions([blobTx.Transaction]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(set, Is.True);
                Assert.That(block.Transactions, Is.EqualTo(new[] { blobTx }));
            }
        }
    }
}
