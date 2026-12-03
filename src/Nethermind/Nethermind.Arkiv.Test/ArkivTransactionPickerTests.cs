// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Arkiv.Execution;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

[TestFixture]
public class ArkivTransactionPickerTests
{
    [TestCase(GasCostOf.Transaction, BlockProcessor.TxAction.Stop)]
    [TestCase(GasCostOf.Transaction + 1, BlockProcessor.TxAction.Skip)]
    public void Oversized_transaction_uses_core_stop_or_skip_semantics(ulong gasLimit, BlockProcessor.TxAction expectedAction)
    {
        Transaction transaction = TransactionWithData(2_000, gasLimit);
        BlockProcessor.AddingTxEventArgs args = CreatePicker(1).CanAddTransaction(
            CreateBlock(), transaction, new HashSet<Transaction>(), Substitute.For<IReadOnlyStateProvider>(), 0, 0);

        Assert.That((args.Action, args.Reason), Is.EqualTo((expectedAction, "Too large for CL")));
    }

    [TestCase(0, 2_000, true)]
    [TestCase(1, 0, false)]
    public void Byte_limit_allows_an_exempt_or_fitting_transaction(long maxTxKilobytes, int dataLength, bool exempt)
    {
        Transaction transaction = TransactionWithData(dataLength, GasCostOf.Transaction + 1);
        BlockToProduce block = CreateBlock();
        if (exempt) block.TransactionsExemptFromByteLimit = new HashSet<Transaction> { transaction };

        BlockProcessor.AddingTxEventArgs args = CreatePicker(maxTxKilobytes).CanAddTransaction(
            block, transaction, new HashSet<Transaction>(), Substitute.For<IReadOnlyStateProvider>(), 0, 0);

        Assert.That(args.Action, Is.EqualTo(BlockProcessor.TxAction.Add));
    }

    private static ArkivTransactionPicker CreatePicker(long maxTxKilobytes) =>
        new(new BlocksConfig { BlockProductionMaxTxKilobytes = maxTxKilobytes });

    private static BlockToProduce CreateBlock() =>
        new(Build.A.BlockHeader.WithGasLimit(1_000_000).TestObject, [], []);

    private static Transaction TransactionWithData(int dataLength, ulong gasLimit) => Build.A.Transaction
        .WithSenderAddress(TestItem.AddressA)
        .WithTo(TestItem.AddressB)
        .WithGasLimit(gasLimit)
        .WithData(new byte[dataLength])
        .TestObject;
}
