// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Spec;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Events;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class TxPoolAccountCacheSizeTests
{
    [Test]
    public async Task Head_update_reads_no_state_for_pooled_senders_the_block_left_alone()
    {
        // More senders than the smallest account cache holds, in a pool sized for them.
        const int senderCount = TxPool.AccountCache.MinCapacity + 2_000;
        TestSpecProvider specProvider = new(Prague.Instance);
        EthereumEcdsa ecdsa = new(specProvider.ChainId);
        TestReadOnlyStateProvider accounts = new();
        CountingReadOnlyStateProvider state = new(accounts);
        Block head = Build.A.Block.WithNumber(10_000_000).WithBaseFeePerGas(1.GWei).TestObject;
        TestBlockTree blockTree = new() { Head = head, BestSuggestedHeader = head.Header };
        TxPoolConfig config = new() { Size = senderCount, BlobsSupport = BlobsSupportMode.Disabled };
        ChainHeadInfoProvider headInfo = new(new ChainHeadSpecProvider(specProvider, blockTree), blockTree, state, new()) { HasSynced = true };
        await using TxPool txPool = new(
            ecdsa,
            new BlobTxStorage(),
            headInfo,
            config,
            new TxValidator(specProvider.ChainId),
            new SpecChangeTxValidator(specProvider.ChainId),
            LimboLogs.Instance,
            new TransactionComparerProvider(specProvider, blockTree).GetDefaultComparer(),
            TestFrameTxWidthLedger.For(config),
            ShouldGossip.Instance,
            incomingTxFilters: null,
            thereIsPriorityContract: false);

        Transaction[] transactions = new Transaction[senderCount];
        Parallel.For(0, senderCount, i =>
        {
            byte[] keyBytes = new byte[32];
            keyBytes[0] = 1;
            BitConverter.TryWriteBytes(keyBytes.AsSpan(28), i + 1);
            transactions[i] = Build.A.Transaction
                .WithType(TxType.EIP1559)
                .WithChainId(specProvider.ChainId)
                .WithMaxFeePerGas(10.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .WithGasLimit(21_000)
                .WithTo(TestItem.AddressA)
                .SignedAndResolved(ecdsa, new PrivateKey(keyBytes))
                .TestObject;
        });

        foreach (Transaction tx in transactions)
        {
            accounts.CreateAccount(tx.SenderAddress!, 1.Ether);
            Assert.That(txPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        // The first head settles the cache, whatever it held before; the second finds every sender in it.
        head = await RaiseEmptyHead(txPool, blockTree, head);
        state.ResetCounts();
        await RaiseEmptyHead(txPool, blockTree, head);

        int reads = 0;
        foreach (Transaction tx in transactions) reads += state.AccountReads(tx.SenderAddress!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txPool.GetPendingTransactionsCount(), Is.EqualTo(senderCount));
            Assert.That(reads, Is.Zero, "state reads of pooled senders during a head that changed none of them");
        }
    }

    private static async Task<Block> RaiseEmptyHead(TxPool txPool, TestBlockTree blockTree, Block parent)
    {
        Block block = Build.A.Block.WithParent(parent).WithBaseFeePerGas(parent.BaseFeePerGas).TestObject;
        block.AccountChanges = [with(1)];
        blockTree.Head = block;
        blockTree.BestSuggestedHeader = block.Header;

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        Task waitTask = Wait.ForEventCondition<Block>(
            timeout.Token,
            e => txPool.TxPoolHeadChanged += e,
            e => txPool.TxPoolHeadChanged -= e,
            e => e.Number == block.Number);
        blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(block));
        await waitTask;
        return block;
    }
}
