// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Consensus.AuRa.Transactions;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.AuRa.Test.Transactions
{
    public class GeneratedTxSourceTests
    {
        [Test]
        public void Reseal_generated_transactions()
        {
            ITxSource innerSource = Substitute.For<ITxSource>();
            ITxSealer txSealer = Substitute.For<ITxSealer>();
            txSealer.TrySeal(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>()).Returns(true);
            IStateReader stateReader = Substitute.For<IStateReader>();

            BlockHeader parent = Build.A.BlockHeader.TestObject;
            BlockHeader targetBlock = Build.A.BlockHeader.WithNumber(parent.Number + 1).TestObject;
            ulong gasLimit = ulong.MaxValue;
            Transaction poolTx = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).TestObject;
            GeneratedTransaction generatedTx = Build.A.GeneratedTransaction.WithSenderAddress(TestItem.AddressB).TestObject;
            innerSource.GetTransactions(parent, targetBlock, gasLimit).Returns(new MempoolTransaction[] { poolTx, generatedTx });

            GeneratedTxSource txSource = new(innerSource, txSealer, stateReader, LimboLogs.Instance);

            txSource.GetTransactions(parent, targetBlock, gasLimit).ToArray();

            txSealer.Received().TrySeal(Arg.Is<MempoolTransaction>(tx => tx.Transaction == generatedTx), TxHandlingOptions.ManagedNonce | TxHandlingOptions.AllowReplacingSignature);
            txSealer.DidNotReceive().TrySeal(Arg.Is<MempoolTransaction>(tx => tx.Transaction == poolTx), Arg.Any<TxHandlingOptions>());
        }
    }
}
