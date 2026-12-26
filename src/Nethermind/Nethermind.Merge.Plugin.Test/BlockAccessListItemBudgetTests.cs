// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

/// <summary>
/// EIP-7928: a produced block's access list must stay within <c>block_gas_limit / ITEM_COST</c> items (plus
/// <c>BAL_SYSTEM_ITEMS</c> from EIP-8483), end-of-block items included. The chain runs a low gas limit, where the cap's
/// <c>gas_limit / 42000</c> slack no longer covers the items that withdrawals and request dequeues add without spending
/// block gas.
/// </summary>
[TestFixture(true)]
[TestFixture(false)]
public class BlockAccessListItemBudgetTests(bool parallel) : BaseEngineModuleTests
{
    /// <summary>Cap of 200 items.</summary>
    private const ulong LowGasLimit = 400_000;
    private const ulong ItemLimit = LowGasLimit / Eip7928Constants.ItemCost;

    /// <summary>Items of the four request-queue contracts with empty queues: address plus excess, count, head, tail.</summary>
    private const int EmptyQueueItems = 4 * 5;

    private static readonly Address SloadContract = new("0x000000000000000000000000000000000000c0de");

    /// <summary>Reads <c>calldata[32:64]</c> consecutive slots starting at <c>calldata[0:32]</c>, all cold.</summary>
    private static readonly byte[] SloadLoopCode = Bytes.FromHexString("0x6020355f355b8115601a578054506001019060019003906005565b00");

    // A reads 120 slots (123 items with its sender, the contract and the fee recipient), B 45 more (46 with its sender):
    // together 169 items, above 200 - 36 - 5 with 16 withdrawals, within 200 - 20 - 5 without. C adds its sender only.
    private static Transaction TxA => SloadTx(TestItem.PrivateKeyB, priorityFee: 30, gasLimit: 290_000, firstSlot: 0x10000, count: 120);
    private static Transaction TxB => SloadTx(TestItem.PrivateKeyC, priorityFee: 20, gasLimit: 120_000, firstSlot: 0x20000, count: 45);
    private static Transaction TxC => Build.A.Transaction
        .WithType(TxType.EIP1559).WithTo(TestItem.AddressB).WithValue(1)
        .WithMaxFeePerGas(9.GWei).WithMaxPriorityFeePerGas(10).WithGasLimit(50_000)
        .SignedAndResolved(TestItem.PrivateKeyD).TestObject;

    protected override MergeTestBlockchain CreateBaseBlockchain(IMergeConfig? mergeConfig = null)
    {
        MergeTestBlockchain chain = base.CreateBaseBlockchain(mergeConfig);
        chain.ParallelExecutionOverride = parallel;
        return chain;
    }

    [TestCase(true, 20u, 1, false)]
    [TestCase(true, 5u, 2, false)]
    [TestCase(true, 5u, 16, false, 14)] // Enough receipts to overlap BAL encoding and the state root.
    [TestCase(false, 20u, 1, false)]
    [TestCase(false, 5u, 2, true)]
    [TestCase(true, 5u, 0, false, 0, false, TestName = "Disabling incremental payloads rebuilds the full block from parent state")]
    public async Task Improved_payload_reuses_the_matching_prefix_and_matches_full_execution(bool withBal, uint tip, int reused, bool discardFirst, int extraTransactions = 0, bool incremental = true)
    {
        IReleaseSpec spec = withBal ? Amsterdam.Instance : Osaka.Instance;
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(spec, 2_000_000, state =>
            // Increment slot zero and emit a log so storage originals, receipts and blooms depend on the prefix.
            state.InsertCode(SloadContract, Bytes.FromHexString("5f546001015f555f5fa000"), spec),
            builder =>
            {
                UseStableSpec(builder, spec);
                if (!incremental)
                    builder.Intercept<IBlocksConfig>(static config => config.BuildPayloadsIncrementally = false);
            });
        await using ScopedBlockProducerEnv env = chain.Container.Resolve<IBlockProducerEnvFactory>().CreateTransient();
        Assert.That(env.ReadOnlyStateProvider.ScopeProvider is PayloadFinalizationScopeProvider, Is.EqualTo(incremental));
        Transaction a = SloadTx(TestItem.PrivateKeyB, 30, 100_000, 0, 0);
        Transaction b = SloadTx(TestItem.PrivateKeyC, 10, 100_000, 0, 0);
        Submit(chain, a, b);
        for (int nonce = 1; nonce <= extraTransactions; nonce++)
            Submit(chain, SloadTx(TestItem.PrivateKeyB, 30, 100_000, 0, 0, (ulong)nonce));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        PayloadAttributes attributes = Attributes(chain, Withdrawals(1), withBal);
        SharedCancellationTokenSource round = new(new());
        try
        {
            PayloadImprovementTracer firstTracer = new(discardFirst ? new(new Block(parent), UInt256.MaxValue) : new(null, 0), round);
            Block? first = await chain.BlockProducer!.BuildBlock(parent, firstTracer, attributes);
            if (discardFirst) Assert.That(first, Is.Null);
            else Assert.That(first!.Transactions, Has.Length.EqualTo(2 + extraTransactions));

            Submit(chain, SloadTx(TestItem.PrivateKeyD, tip, 100_000, 0, 0));
            PayloadImprovementTracer nextTracer = new(new(first, firstTracer.Fees), round);
            BlockToProduce improved = (BlockToProduce)(await chain.BlockProducer.BuildBlock(parent, nextTracer, attributes))!;
            FeesTracer referenceTracer = new();
            Block reference = (await chain.BlockProducer.BuildBlock(parent, referenceTracer, attributes))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(((Block)improved).Transactions, Has.Length.EqualTo(3 + extraTransactions));
                Assert.That(improved.ReusedReceiptCount, Is.EqualTo(reused));
                if (first is BlockToProduce { CommittedTransactions: { } previous })
                {
                    byte[][] encoded = improved.CommittedTransactions!.Encoded;
                    byte[][] dto = ExecutionPayload.Create(improved).Transactions;
                    for (int i = 0; i < reused; i++)
                    {
                        Assert.That(encoded[i], Is.SameAs(previous.Encoded[i]));
                        Assert.That(dto[i], Is.Not.SameAs(encoded[i]));
                    }
                }
                Assert.That(improved.Hash, Is.EqualTo(reference.Hash));
                Assert.That(improved.EncodedBlockAccessList, Is.EqualTo(reference.EncodedBlockAccessList));
                if (!withBal) Assert.That(improved.Bloom, Is.Not.EqualTo(Bloom.Empty));
                Assert.That(nextTracer.Fees, Is.EqualTo(referenceTracer.Fees));
            }
        }
        finally
        {
            round.CancelAndDispose();
        }
    }

    [Test]
    public async Task Storage_heavy_payload_reexecutes_the_suffix_beyond_the_checkpoint_budget()
    {
        const int count = 16, slots = 1024;
        IReleaseSpec spec = Amsterdam.Instance;
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(spec, 240_000_000, state =>
        {
            // Increment the same slots in every transaction. Each checkpoint retains its own journal and BAL slice.
            state.InsertCode(SloadContract, Bytes.FromHexString("6020355f355b8115601e57805460010181556001019060019003906005565b00"), spec);
            for (int i = 0; i < slots; i++) state.Set(new StorageCell(SloadContract, (UInt256)i), UInt256.One);
        }, builder => UseStableSpec(builder, spec));
        Submit(chain, Enumerable.Range(0, count).Select(i => SloadTx(TestItem.PrivateKeyB, 30, 15_000_000, 0, slots, (ulong)i)).ToArray());
        BlockHeader parent = chain.BlockTree.Head!.Header;
        PayloadAttributes attributes = Attributes(chain, []);
        SharedCancellationTokenSource round = new(new());
        try
        {
            PayloadImprovementTracer first = new(new(null, 0), round);
            Block initial = (await chain.BlockProducer!.BuildBlock(parent, first, attributes))!;
            GeneratedAccountChanges? changes = initial.GeneratedBlockAccessList?.GetAccountChanges(SloadContract);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(initial.Transactions, Has.Length.EqualTo(count));
                Assert.That(changes?.StorageChanges, Has.Count.EqualTo(slots));
            }
            PayloadImprovementTracer next = new(new(null, 0), round);
            BlockToProduce improved = (BlockToProduce)(await chain.BlockProducer.BuildBlock(parent, next, attributes))!;
            Block reference = (await chain.BlockProducer.BuildBlock(parent, new FeesTracer(), attributes))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(((Block)improved).Transactions, Has.Length.EqualTo(count));
                Assert.That(improved.ReusedReceiptCount, Is.EqualTo(count - 1));
                Assert.That(improved.Hash, Is.EqualTo(reference.Hash));
                Assert.That(improved.EncodedBlockAccessList, Is.EqualTo(reference.EncodedBlockAccessList));
            }
        }
        finally
        {
            round.CancelAndDispose();
        }
    }

    [Test]
    public async Task Improving_a_discarded_payload_reexecutes_a_contract_deployment()
    {
        IReleaseSpec spec = Osaka.Instance;
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(spec, 2_000_000, configurer: builder =>
        {
            UseStableSpec(builder, spec);
            builder.AddSingleton<ICodeCache>(NoopCodeCache.Instance);
        });
        Transaction transfer = TxC;
        byte[] runtimeCode = Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.LOG0).Done;
        Transaction deploy = Build.A.Transaction.WithCode(Prepare.EvmCode.ForInitOf(runtimeCode).Done)
            .WithNonce(1).WithGasPrice(9.GWei).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyD).TestObject;
        Submit(chain, transfer, deploy);
        BlockHeader parent = chain.BlockTree.Head!.Header;
        PayloadAttributes attributes = Attributes(chain, [], slotNumber: false);
        SharedCancellationTokenSource round = new(new());
        try
        {
            PayloadImprovementTracer discard = new(new(new Block(parent), UInt256.MaxValue), round);
            Assert.That(await chain.BlockProducer!.BuildBlock(parent, discard, attributes), Is.Null);

            Address contract = ContractAddress.From(TestItem.AddressD, 1);
            Transaction call = Build.A.Transaction.WithTo(contract)
                .WithNonce(2).WithGasPrice(9.GWei).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyD).TestObject;
            Submit(chain, call);
            PayloadImprovementTracer next = new(new(null, 0), round);
            Block improved = (await chain.BlockProducer.BuildBlock(parent, next, attributes))!;
            Block reference = (await chain.BlockProducer.BuildBlock(parent, new FeesTracer(), attributes))!;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(improved.Transactions.Select(tx => tx.Hash), Is.EqualTo(new[] { transfer.Hash, deploy.Hash, call.Hash }));
                Assert.That(((BlockToProduce)improved).ReusedReceiptCount, Is.EqualTo(1));
                Assert.That(improved.Bloom, Is.Not.EqualTo(Bloom.Empty));
                Assert.That(improved.Hash, Is.EqualTo(reference.Hash));
            }
        }
        finally
        {
            round.CancelAndDispose();
        }
    }

    [Test]
    public async Task Picker_can_reject_a_transaction_in_a_cached_prefix()
    {
        IReleaseSpec spec = Osaka.Instance;
        BlockProcessor.BlockProductionTransactionPicker picker = new(new TestSpecProvider(spec));
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(spec, 2_000_000, configurer: builder =>
        {
            UseStableSpec(builder, spec);
            builder.AddSingleton<BlockProcessor.IBlockProductionTransactionPicker>(picker);
        });
        Submit(chain, TxC);
        BlockHeader parent = chain.BlockTree.Head!.Header;
        PayloadAttributes attributes = Attributes(chain, [], slotNumber: false);
        SharedCancellationTokenSource round = new(new());
        try
        {
            Block? first = await chain.BlockProducer!.BuildBlock(parent, new PayloadImprovementTracer(new(null, 0), round), attributes);
            Assert.That(first!.Transactions, Has.Length.EqualTo(1));
            picker.AddingTransaction += (_, args) => args.Set(BlockProcessor.TxAction.Skip, "Skipped by picker");
            Block? next = await chain.BlockProducer.BuildBlock(parent, new PayloadImprovementTracer(new(null, 0), round), attributes);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(next!.Transactions, Is.Empty);
                Assert.That(((BlockToProduce)next).ArrivalWatermark, Is.Null);
            }
        }
        finally
        {
            round.CancelAndDispose();
        }
    }

    // Production providers return a stable release spec for a fork. The default test-chain decorator
    // synthesizes a new overridden spec for every lookup, which correctly invalidates the execution cache.
    private static void UseStableSpec(ContainerBuilder builder, IReleaseSpec spec) =>
        builder.AddSingleton<ISpecProvider>(new TestSpecProvider(spec) { AllowTestChainOverride = false });

    [Test, NonParallelizable, Explicit("Measures first and repeated native payload builds with a fixed transaction prefix")]
    public async Task Measure_incremental_payload_builds([Values] bool storageReads)
    {
        const int count = 128, warmups = 30, samples = 20;
        IReleaseSpec spec = Amsterdam.Instance;
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(spec, 60_000_000, state =>
            state.InsertCode(SloadContract, Bytes.FromHexString("6020355f355b8115601a578054506001019060019003906005565b50505f3560015500"), spec),
            builder => UseStableSpec(builder, spec));
        Transaction Tx(int i, int trial = 0) => storageReads
            ? SloadTx(TestItem.PrivateKeyB, 30, 190_000, (ulong)(4096 + i * 40), 40, (ulong)i, 9.GWei + (ulong)trial)
            : Build.A.Transaction.WithType(TxType.EIP1559).WithNonce(i).WithTo(TestItem.AddressC).WithValue(1)
                .WithMaxFeePerGas(9.GWei + (ulong)trial).WithMaxPriorityFeePerGas(30).WithGasLimit(21_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Submit(chain, Enumerable.Range(0, count).Select(i => Tx(i)).ToArray());
        BlockHeader parent = chain.BlockTree.Head!.Header;
        PayloadAttributes attributes = Attributes(chain, []);
        double[][] timings = [new double[samples], new double[samples], new double[samples], new double[samples]];
        for (int trial = -warmups; trial < samples; trial++)
        {
            if (trial == 0) await Task.Delay(TimeSpan.FromSeconds(1));
            SharedCancellationTokenSource round = new(new());
            try
            {
                async Task<(Block block, UInt256 fees)> Run(int phase, FeesTracer tracer)
                {
                    long start = Stopwatch.GetTimestamp();
                    Block block = (await chain.BlockProducer!.BuildBlock(parent, tracer, attributes))!;
                    if (trial >= 0) timings[phase][trial] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    return (block, tracer.Fees);
                }

                async Task<(Block block, UInt256 fees)> Compare(int phase, BlockProductionSnapshot best)
                {
                    FeesTracer baseline = new();
                    PayloadImprovementTracer tracer = new(best, round);
                    (Block block, UInt256 fees) full, incremental;
                    if ((trial & 1) == 0)
                    {
                        full = await Run(phase, baseline);
                        incremental = await Run(phase + 1, tracer);
                    }
                    else
                    {
                        incremental = await Run(phase + 1, tracer);
                        full = await Run(phase, baseline);
                    }
                    using IDisposable assertions = Assert.EnterMultipleScope();
                    Assert.That(incremental.block.Transactions, Has.Length.EqualTo(count + phase / 2));
                    Assert.That(((BlockToProduce)incremental.block).ReusedReceiptCount, Is.EqualTo(phase == 0 ? 0 : count));
                    Assert.That(incremental.block.Hash, Is.EqualTo(full.block.Hash));
                    Assert.That(incremental.block.EncodedBlockAccessList, Is.EqualTo(full.block.EncodedBlockAccessList));
                    Assert.That(incremental.fees, Is.EqualTo(full.fees));
                    return incremental;
                }

                (Block block, UInt256 fees) = await Compare(0, new(null, 0));
                // Keep the effective price fixed while supplying a distinct hash to the pool on each trial.
                Transaction tail = Tx(count, trial + warmups);
                Submit(chain, tail);
                await Compare(2, new(block, fees));
                Assert.That(chain.TxPool.EvictTransaction(tail), Is.True);
            }
            finally
            {
                round.CancelAndDispose();
            }
        }

        string[] phases = ["First full", "First incremental", "Append full", "Append incremental"];
        for (int phase = 0; phase < phases.Length; phase++)
        {
            double[] times = timings[phase];
            Array.Sort(times);
            TestContext.Out.WriteLine($"{(storageReads ? "Storage" : "Transfer")}, parallel {parallel}, {phases[phase]} median {(times[9] + times[10]) / 2:F3} ms, P25 {times[4]:F3}, P75 {times[14]:F3}");
        }
    }

    [Test]
    public async Task Equal_fee_candidate_reaches_withdrawals_only_when_it_uses_more_gas([Values] bool moreGas)
    {
        ExtraReadsWithdrawalProcessorFactory? factory = null;
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(Amsterdam.Instance, LowGasLimit,
            configurer: builder => builder.AddSingleton<IWithdrawalProcessorFactory>(ctx =>
                factory = new ExtraReadsWithdrawalProcessorFactory(ctx.Resolve<ILogManager>(), 0)));
        Submit(chain, TxC);
        BlockHeader parent = chain.BlockTree.Head!.Header;
        PayloadAttributes attributes = Attributes(chain, []);
        SharedCancellationTokenSource round = new(new());
        try
        {
            PayloadImprovementTracer first = new(new(null, 0), round);
            Block initial = (await chain.BlockProducer!.BuildBlock(parent, first, attributes))!;
            BlockHeader best = initial.Header.Clone();
            if (moreGas) best.GasUsed--;
            int withdrawalsBefore = factory!.Calls;
            PayloadImprovementTracer retry = new(new(new Block(best), first.Fees), round);
            Block? rebuilt = await chain.BlockProducer.BuildBlock(parent, retry, attributes);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rebuilt is not null, Is.EqualTo(moreGas));
                Assert.That(retry.DiscardedWatermark is not null, Is.EqualTo(!moreGas));
                Assert.That(factory.Calls - withdrawalsBefore, Is.EqualTo(moreGas ? 1 : 0));
            }
        }
        finally
        {
            round.CancelAndDispose();
        }
    }

    [TestCase(0, TestName = "Block under the item limit keeps every transaction that fits its gas")]
    [TestCase(16, TestName = "Withdrawal recipients shrink the item budget")]
    public async Task Producer_keeps_the_access_list_within_the_item_limit(int withdrawalCount)
    {
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(Amsterdam.Instance, LowGasLimit);
        Transaction a = TxA, b = TxB, c = TxC;
        Submit(chain, a, b, c);

        Block block = (await BuildBlock(chain, Withdrawals(withdrawalCount)))!;

        Transaction[] expected = withdrawalCount == 0 ? [a, b] : [a, c];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions.Select(static t => t.Hash), Is.EqualTo(expected.Select(static t => t.Hash)));
            Assert.That(block.GeneratedBlockAccessList!.ItemCount, Is.LessThanOrEqualTo((int)ItemLimit));
        }
        await AssertValidates(chain, block);
    }

    [Test]
    public async Task Full_request_queue_shrinks_the_item_budget()
    {
        // 40 withdrawal requests queued before the block: the end-of-block call reads 16 records of 3 slots each.
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(Amsterdam.Instance, LowGasLimit,
            static state => Enqueue(state, Eip7002Constants.WithdrawalRequestPredeployAddress, 40));
        Transaction a = TxA, b = TxB, c = TxC;
        Submit(chain, a, b, c);

        Block block = (await BuildBlock(chain, []))!;

        ReadOnlyBlockAccessList bal = Rlp.Decode<ReadOnlyBlockAccessList>(block.EncodedBlockAccessList!)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { a.Hash, c.Hash }));
            Assert.That(StorageKeys(bal, Eip7002Constants.WithdrawalRequestPredeployAddress), Is.EqualTo(4 + 16 * 3));
            Assert.That(bal.ItemCount, Is.LessThanOrEqualTo((int)ItemLimit));
        }
        await AssertValidates(chain, block);
    }

    /// <summary>
    /// The reserve's per-record slot counts against the predeploy bytecode: every queue holds more than its per-block
    /// maximum, so each end-of-block call reads the queue words (four, or three for EIP-8483, which leaves slot 1 unused)
    /// and the maximum number of whole records. At 10,000,000 gas the EIP-8483 block's items fit only with
    /// <c>BAL_SYSTEM_ITEMS</c> (5,000 without it), so the builder, the produced-block check and newPayload all need it.
    /// </summary>
    [Test]
    public async Task Request_dequeues_read_the_slots_the_reserve_counts([Values] bool eip8483)
    {
        using MergeTestBlockchain chain = eip8483
            ? await CreateLowGasLimitChain(Eip8483Prototype.Instance, 10_000_000, static state =>
            {
                EnqueueAboveMax(state);
                Enqueue(state, Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress, 1030);
                Enqueue(state, Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress, 1030);
            })
            : await CreateLowGasLimitChain(Amsterdam.Instance, 30_000_000, EnqueueAboveMax);
        Transaction c = TxC;
        Submit(chain, c);

        Block block = (await BuildBlock(chain, []))!;

        ReadOnlyBlockAccessList bal = Rlp.Decode<ReadOnlyBlockAccessList>(block.EncodedBlockAccessList!)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { c.Hash }));
            Assert.That(StorageKeys(bal, Eip7002Constants.WithdrawalRequestPredeployAddress), Is.EqualTo(4 + 16 * 3));
            Assert.That(StorageKeys(bal, Eip7251Constants.ConsolidationRequestPredeployAddress), Is.EqualTo(4 + 2 * 4));
            Assert.That(StorageKeys(bal, Eip8282Constants.BuilderDepositRequestPredeployAddress), Is.EqualTo(4 + 64 * 6));
            Assert.That(StorageKeys(bal, Eip8282Constants.BuilderExitRequestPredeployAddress), Is.EqualTo(4 + 16 * 3));
            if (eip8483)
            {
                Assert.That(StorageKeys(bal, Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress), Is.EqualTo(3 + 1024 * 5));
                Assert.That(StorageKeys(bal, Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress), Is.EqualTo(3 + 1024 * 4));
            }
        }
        await AssertValidates(chain, block);
    }

    /// <summary>
    /// With every request queue above its per-block maximum the end-of-block dequeues alone exceed a 200-item limit,
    /// so even an empty block is invalid: production fails rather than returning it, and the payload has no block to
    /// serve. Info logging stays on, as the payload service logs the empty build it starts from.
    /// </summary>
    [Test]
    public async Task Producer_fails_when_the_empty_block_exceeds_the_item_limit()
    {
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(Amsterdam.Instance, LowGasLimit, EnqueueAboveMax,
            configurer: static builder => builder.AddSingleton<ILogManager>(LimboLogs.Instance));
        Submit(chain, TxC);
        Hash256 head = chain.BlockTree.Head!.Hash!;

        Block? block = await BuildBlock(chain, []);
        ResultWrapper<ForkchoiceUpdatedV1Result> fcu = await chain.EngineRpcModule.engine_forkchoiceUpdatedV4(
            new ForkchoiceStateV1(head, head, head), Attributes(chain, []));
        ResultWrapper<GetPayloadV6Result?> payload = await chain.EngineRpcModule.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block, Is.Null);
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(payload.ErrorCode, Is.EqualTo(MergeErrorCodes.UnknownPayload));
        }
    }

    [Test]
    public async Task Pre_amsterdam_producer_ignores_the_item_limit()
    {
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(Osaka.Instance, 500_000);
        Transaction a = TxA, b = TxB, c = TxC;
        Submit(chain, a, b, c);

        Block block = (await BuildBlock(chain, Withdrawals(16), slotNumber: false))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { a.Hash, b.Hash, c.Hash }));
            Assert.That(block.Header.BlockAccessListHash, Is.Null);
        }
    }

    /// <summary>
    /// End-of-block work the reserve does not model (here a withdrawal processor reading extra accounts) pushes the
    /// first build over the limit: that block is rejected rather than returned, and the next build reserves the excess.
    /// </summary>
    [Test]
    public async Task Producer_rejects_an_over_limit_block_and_reserves_the_excess_in_the_next_build()
    {
        const int extraReads = 30;
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(Amsterdam.Instance, LowGasLimit,
            configurer: builder => builder.AddSingleton<IWithdrawalProcessorFactory>(ctx =>
                new ExtraReadsWithdrawalProcessorFactory(ctx.Resolve<ILogManager>(), extraReads)));
        Transaction a = TxA, b = TxB, c = TxC;
        Submit(chain, a, b, c);

        Block? rejected = await BuildBlock(chain, []);
        Block block = (await BuildBlock(chain, []))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejected, Is.Null);
            Assert.That(block.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { a.Hash, c.Hash }));
            Assert.That(block.GeneratedBlockAccessList!.ItemCount, Is.LessThanOrEqualTo((int)ItemLimit));
        }
        await AssertValidates(chain, block);
    }

    /// <summary>
    /// The excess a rejected build reserves applies to builds on that parent only, so a later payload on a new parent
    /// gets the full budget back.
    /// </summary>
    [Test]
    public async Task Reserved_excess_does_not_carry_over_to_a_new_parent()
    {
        ExtraReadsWithdrawalProcessorFactory? factory = null;
        using MergeTestBlockchain chain = await CreateLowGasLimitChain(Amsterdam.Instance, LowGasLimit,
            configurer: builder => builder.AddSingleton<IWithdrawalProcessorFactory>(ctx =>
                factory = new ExtraReadsWithdrawalProcessorFactory(ctx.Resolve<ILogManager>(), 30)));
        Transaction a = TxA, b = TxB, c = TxC;
        Submit(chain, a, b, c);

        Assert.That(await BuildBlock(chain, []), Is.Null);
        Block first = (await BuildBlock(chain, []))!;
        Assert.That(first.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { a.Hash, c.Hash }));
        await AssertValidates(chain, first);
        await MakeHead(chain, first.Hash!);

        // Without the unmodelled reads the full budget (200 - 20 - 5) fits A2 and B again; a carried-over excess of
        // 24 items would still leave B out.
        factory!.ExtraReads = 0;
        Transaction a2 = SloadTx(TestItem.PrivateKeyB, priorityFee: 30, gasLimit: 290_000, firstSlot: 0x30000, count: 120, nonce: 1);
        Submit(chain, a2);

        Block next = (await BuildBlock(chain, []))!;

        Assert.That(next.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { a2.Hash, b.Hash }));
        await AssertValidates(chain, next);
    }

    private static async Task MakeHead(MergeTestBlockchain chain, Hash256 blockHash)
    {
        await chain.WaitForCommitted(blockHash);
        Task poolHead = chain.WaitForTxPoolHead(blockHash);
        ResultWrapper<ForkchoiceUpdatedV1Result> fcu = await chain.EngineRpcModule.engine_forkchoiceUpdatedV4(
            new ForkchoiceStateV1(blockHash, blockHash, blockHash), null);
        Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
        await poolHead;
    }

    private async Task<MergeTestBlockchain> CreateLowGasLimitChain(IReleaseSpec spec, ulong gasLimit,
        Action<IWorldState>? setUpState = null, Action<ContainerBuilder>? configurer = null) =>
        await CreateBlockchain(spec, configurer: builder =>
        {
            builder.WithGenesisPostProcessor((genesis, state, specProvider) =>
            {
                genesis.Header.GasLimit = gasLimit;
                state.CreateAccount(SloadContract, 0);
                state.InsertCode(SloadContract, SloadLoopCode, specProvider.GenesisSpec);
                state.CreateAccount(TestItem.AddressD, 1000.Ether);
                setUpState?.Invoke(state);
            });
            configurer?.Invoke(builder);
        });

    private static void EnqueueAboveMax(IWorldState state)
    {
        Enqueue(state, Eip7002Constants.WithdrawalRequestPredeployAddress, 40);
        Enqueue(state, Eip7251Constants.ConsolidationRequestPredeployAddress, 10);
        Enqueue(state, Eip8282Constants.BuilderDepositRequestPredeployAddress, 100);
        Enqueue(state, Eip8282Constants.BuilderExitRequestPredeployAddress, 40);
    }

    private static void Enqueue(IWorldState state, Address queueContract, int records) =>
        state.Set(new StorageCell(queueContract, 3), (UInt256)records);

    private static Transaction SloadTx(PrivateKey key, ulong priorityFee, ulong gasLimit, ulong firstSlot, int count, ulong nonce = 0, UInt256? maxFee = null) =>
        Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithNonce(nonce)
            .WithTo(SloadContract)
            .WithValue(0)
            .WithData([.. ((UInt256)firstSlot).ToBigEndian(), .. ((UInt256)count).ToBigEndian()])
            .WithMaxFeePerGas(maxFee ?? 9.GWei)
            .WithMaxPriorityFeePerGas(priorityFee)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(key)
            .TestObject;

    private static void Submit(MergeTestBlockchain chain, params Transaction[] transactions)
    {
        foreach (Transaction tx in transactions)
        {
            Assert.That(chain.TxPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }
    }

    private static Withdrawal[] Withdrawals(int count) =>
        Enumerable.Range(0, count)
            .Select(static i => new Withdrawal { Index = (ulong)i, ValidatorIndex = (ulong)i, Address = Address.FromNumber((UInt256)(0x5000 + i)), AmountInGwei = 1 })
            .ToArray();

    private static Task<Block?> BuildBlock(MergeTestBlockchain chain, Withdrawal[] withdrawals, bool slotNumber = true) =>
        chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: Attributes(chain, withdrawals, slotNumber));

    private static PayloadAttributes Attributes(MergeTestBlockchain chain, Withdrawal[] withdrawals, bool slotNumber = true)
    {
        BlockHeader head = chain.BlockTree.Head!.Header;
        return new()
        {
            Timestamp = head.Timestamp + 12,
            PrevRandao = TestItem.KeccakH,
            SuggestedFeeRecipient = TestItem.AddressE,
            Withdrawals = withdrawals,
            ParentBeaconBlockRoot = TestItem.KeccakE,
            SlotNumber = slotNumber ? head.SlotNumber + 1 : null,
            TargetGasLimit = head.GasLimit
        };
    }

    /// <summary>Re-executes a produced block through the node's own newPayload, which checks the item limit.</summary>
    private static async Task AssertValidates(MergeTestBlockchain chain, Block block)
    {
        ResultWrapper<PayloadStatusV1> status = await chain.EngineRpcModule.engine_newPayloadV5(
            ExecutionPayloadV4.Create(block), [], block.ParentBeaconBlockRoot, block.ExecutionRequests);
        Assert.That(status.Data.Status, Is.EqualTo(PayloadStatus.Valid), status.Data.ValidationError);
    }

    private static int StorageKeys(ReadOnlyBlockAccessList bal, Address address)
    {
        ReadOnlyAccountChanges account = bal.GetAccountChanges(address)!;
        return account.StorageChanges.Length + account.StorageReads.Length;
    }

    private sealed class ExtraReadsWithdrawalProcessorFactory(ILogManager logManager, int extraReads) : IWithdrawalProcessorFactory
    {
        public int ExtraReads { get; set; } = extraReads;
        public int Calls { get; private set; }

        public IWithdrawalProcessor Create(IWorldState worldState, ITransactionProcessor transactionProcessor) =>
            new ExtraReadsWithdrawalProcessor(new WithdrawalProcessor(worldState, logManager), worldState, this);

        private sealed class ExtraReadsWithdrawalProcessor(IWithdrawalProcessor inner, IWorldState state, ExtraReadsWithdrawalProcessorFactory factory) : IWithdrawalProcessor
        {
            public void ProcessWithdrawals(Block block, IReleaseSpec spec)
            {
                factory.Calls++;
                inner.ProcessWithdrawals(block, spec);
                for (int i = 0; i < factory.ExtraReads; i++)
                {
                    state.GetBalance(Address.FromNumber((UInt256)(0x6000 + i)));
                }
            }
        }
    }
}
