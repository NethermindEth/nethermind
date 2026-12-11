// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Test;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using NUnit.Framework;
using NSubstitute;

namespace Nethermind.Merge.Plugin.Test;

public class TestingRpcModuleTests
{
    private readonly List<IDisposable> _disposables = [];

    [TearDown]
    public void TearDown()
    {
        foreach (IDisposable disposable in _disposables) disposable.Dispose();
        _disposables.Clear();
    }

    [Test]
    public async Task Sets_excess_blob_gas_and_withdrawals_root()
    {
        Hash256? suggestedWithdrawalsRoot = null;
        (TestingRpcModule module, Hash256 parentHash, BlockHeader parentHeader) = CreateBuildTestingModule(
            onProcess: block => suggestedWithdrawalsRoot = block.Header.WithdrawalsRoot);

        PayloadAttributes payloadAttributes = CreateDefaultPayloadAttributes(parentHeader,
            withdrawals: [new Withdrawal { Index = 0, ValidatorIndex = 0, Address = Address.Zero, AmountInGwei = 1 }]);

        ResultWrapper<object> result = await module.testing_buildBlockV1(parentHash, payloadAttributes, [], []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(result.Data, Is.AssignableTo<GetPayloadV5Result>());
        }
        GetPayloadV5Result payloadResult = (GetPayloadV5Result)result.Data!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloadResult.ExecutionPayload.BlobGasUsed, Is.EqualTo(0));
            Assert.That(payloadResult.ExecutionPayload.ExcessBlobGas, Is.EqualTo(BlobGasCalculator.CalculateExcessBlobGas(parentHeader, Osaka.Instance)));
            Assert.That(suggestedWithdrawalsRoot, Is.EqualTo(new WithdrawalTrie(payloadAttributes.Withdrawals!).RootHash));
        }
    }

    [Test]
    public async Task Overlapping_builds_use_separate_environments()
    {
        IBlockProducerEnvFactory factory = Substitute.For<IBlockProducerEnvFactory>();
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        (TestingRpcModule module, Hash256 parent, BlockHeader header) = CreateBuildTestingModule(buildFactory: factory, onProcess: _ =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            processing.SetResult();
            resume.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        });
        PayloadAttributes attributes = CreateDefaultPayloadAttributes(header);
        Task<ResultWrapper<object>> first = Task.Run(() => module.testing_buildBlockV1(parent, attributes, []));
        try
        {
            await processing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That((await module.testing_buildBlockV1(parent, attributes, [])).Result.ResultType, Is.EqualTo(ResultType.Success));
        }
        finally
        {
            resume.SetResult();
            await first;
        }
        Assert.That((await module.testing_buildBlockV1(parent, attributes, [])).Result.ResultType, Is.EqualTo(ResultType.Success));
        factory.Received(1).CreatePersistent();
        factory.Received(1).CreateTransient();
    }

    [Test]
    public async Task Json_rpc_accepts_omitted_extraData()
    {
        (TestingRpcModule module, Hash256 parentHash, BlockHeader parentHeader) = CreateBuildTestingModule();

        JsonRpcResponse response = await RpcTest.TestRequest<ITestingRpcModule>(
            module,
            nameof(ITestingRpcModule.testing_buildBlockV1),
            parentHash,
            CreateDefaultPayloadAttributes(parentHeader),
            (byte[][])[]);

        Assert.That(response, Is.TypeOf<ResultWrapper<object>>());
    }

    [TestCaseSource(nameof(BuildBlockV1ForkCases))]
    public async Task Returns_fork_specific_payload(
        IReleaseSpec spec,
        bool expectsBlockAccessList,
        bool expectsSlotNumber)
    {
        ulong? parentSlot = expectsSlotNumber ? 1UL : null;
        (TestingRpcModule module, Hash256 parentHash, BlockHeader parentHeader) = CreateBuildTestingModule(
            spec: spec, slotNumber: parentSlot);

        Transaction[] transactions = BuildSignedTransactions(2);
        byte[][] txRlps = EncodeTransactions(transactions, out string[] txHex);

        ulong? slotNumber = expectsSlotNumber ? parentSlot!.Value + 1 : null;
        PayloadAttributes payloadAttributes = CreateDefaultPayloadAttributes(parentHeader, slotNumber: slotNumber);

        string json = await RpcTest.TestSerializedRequest<ITestingRpcModule>(
            module,
            nameof(ITestingRpcModule.testing_buildBlockV1),
            parentHash,
            payloadAttributes,
            txRlps,
            (byte[])[]);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        Assert.That(root.TryGetProperty("error", out _), Is.False);

        JsonElement executionPayload = root.GetProperty("result").GetProperty("executionPayload");
        JsonElement transactionsJson = executionPayload.GetProperty("transactions");

        Assert.That(transactionsJson.GetArrayLength(), Is.EqualTo(txHex.Length));
        for (int i = 0; i < txHex.Length; i++)
        {
            Assert.That(transactionsJson[i].GetString(), Is.EqualTo(txHex[i]));
        }

        if (expectsBlockAccessList)
        {
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
            Assert.That(executionPayload.TryGetProperty("blockAccessList", out JsonElement blockAccessList), Is.True);
#pragma warning restore NUnit2045
            Assert.That(blockAccessList.GetString(), Is.Not.Null.And.Not.Empty);
        }
        else
        {
            Assert.That(executionPayload.TryGetProperty("blockAccessList", out _), Is.False);
        }

        if (expectsSlotNumber)
        {
#pragma warning disable NUnit2045 // The call establishes an output or mutable state needed by later assertions; keep the success prerequisite fail-fast.
            Assert.That(executionPayload.TryGetProperty("slotNumber", out JsonElement slotNumberJson), Is.True);
#pragma warning restore NUnit2045
            Assert.That(slotNumberJson.GetString(), Is.EqualTo(slotNumber!.Value.ToHexString(skipLeadingZeros: true)));
        }
        else
        {
            Assert.That(executionPayload.TryGetProperty("slotNumber", out _), Is.False);
        }
    }

    public static IEnumerable<TestCaseData> BuildBlockV1ForkCases()
    {
        yield return new TestCaseData(Osaka.Instance, false, false)
            .SetName("Returns_fork_specific_payload_for_fusaka");
        yield return new TestCaseData(Amsterdam.Instance, true, true)
            .SetName("Returns_fork_specific_payload_for_amsterdam");
    }

    [Test]
    public async Task Returns_invalid_params_for_blob_transaction_without_cell_proofs([Values] bool amsterdam)
    {
        IReleaseSpec spec = amsterdam ? Amsterdam.Instance : Osaka.Instance;
        (TestingRpcModule module, Hash256 parentHash, BlockHeader parentHeader) = CreateBuildTestingModule(
            spec: spec, slotNumber: amsterdam ? 1UL : null);
        Transaction transaction = Core.Test.Builders.Build.A.Transaction
            .WithShardBlobTxTypeAndFields(blobCount: 1, isMempoolTx: false).SignedAndResolved().TestObject;
        byte[][] txRlps = EncodeTransactions([transaction], out _);

        string json = await RpcTest.TestSerializedRequest<ITestingRpcModule>(
            module,
            nameof(ITestingRpcModule.testing_buildBlockV1),
            parentHash,
            CreateDefaultPayloadAttributes(parentHeader, slotNumber: amsterdam ? 2UL : null),
            txRlps);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement error = doc.RootElement.GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(error.GetProperty("message").GetString(), Does.Contain("network wrapper data"));
            Assert.That(doc.RootElement.TryGetProperty("result", out _), Is.False);
        }
    }

    [TestCase(true, 1, Description = "null txRlps uses mempool")]
    [TestCase(false, 0, Description = "empty txRlps builds empty block")]
    public async Task Tx_source_behavior(bool useNull, int expectedTxCount)
    {
        Transaction mempoolTx = BuildSignedTransactions(1)[0];
        ITxSource txSource = Substitute.For<ITxSource>();
        txSource.GetTransactions(Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<PayloadAttributes>(), Arg.Any<bool>())
            .Returns(new MempoolTransaction[] { mempoolTx });

        (TestingRpcModule module, Hash256 parentHash, BlockHeader parentHeader) = CreateBuildTestingModule(txSource: txSource);

        byte[][]? txRlps = useNull ? null : [];
        ResultWrapper<object> result = await module.testing_buildBlockV1(
            parentHash, CreateDefaultPayloadAttributes(parentHeader), txRlps, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(((GetPayloadV5Result)result.Data!).ExecutionPayload.Transactions.Length, Is.EqualTo(expectedTxCount));
        }

        if (useNull)
            txSource.Received(1).GetTransactions(Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<PayloadAttributes>(), true);
        else
            txSource.DidNotReceive().GetTransactions(Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<ulong>(), Arg.Any<PayloadAttributes>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Fails_when_transaction_is_invalid()
    {
        (TestingRpcModule module, Hash256 parentHash, BlockHeader parentHeader) = CreateBuildTestingModule(
            processOverride: block =>
            {
                Block processedBlock = new(block.Header, [block.Transactions[0]], [], block.Withdrawals);
                processedBlock.Header.StateRoot ??= Keccak.EmptyTreeHash;
                processedBlock.Header.ReceiptsRoot ??= Keccak.EmptyTreeHash;
                processedBlock.Header.Bloom ??= Bloom.Empty;
                processedBlock.Header.GasUsed = 21_000;
                processedBlock.Header.Hash ??= Keccak.Compute("produced");
                return processedBlock;
            });

        byte[][] txRlps = EncodeTransactions(BuildSignedTransactions(2), out _);

        ResultWrapper<object> result = await module.testing_buildBlockV1(
            parentHash, CreateDefaultPayloadAttributes(parentHeader), txRlps, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.Result.Error, Does.Contain("expected 2 transactions but only 1 were included"));
        }
    }

    /// <summary>
    /// An explicit list is built exactly: the block carries those transactions in that order, alone or after the
    /// transactions the producer itself puts first (<see cref="BlockToProduce.MandatoryPrefix"/>), which a stock
    /// producer does not have. Each digit names a requested transaction and P the producer's own; counts alone cannot
    /// tell the refused cases apart. Both testing methods take the same check.
    /// </summary>
    [TestCase("", "", "", true, TestName = "Explicit list: empty")]
    [TestCase("01", "01", "", true, TestName = "Explicit list: all included")]
    [TestCase("01", "0", "", false, TestName = "Explicit list: one missing")]
    [TestCase("01", "02", "", false, TestName = "Explicit list: one substituted")]
    [TestCase("01", "10", "", false, TestName = "Explicit list: out of order")]
    [TestCase("01", "00", "", false, TestName = "Explicit list: one duplicated")]
    [TestCase("01", "P0", "", false, TestName = "Explicit list: a stock producer adds no prefix")]
    [TestCase("", "P", "P", true, TestName = "Explicit list: empty after the producer's prefix")]
    [TestCase("01", "P01", "P", true, TestName = "Explicit list: all after the producer's prefix")]
    [TestCase("P0", "P0", "P", true, TestName = "Explicit list: the prefix itself listed first")]
    [TestCase("01", "P0", "P", false, TestName = "Explicit list: one missing after the prefix")]
    [TestCase("01", "P02", "P", false, TestName = "Explicit list: one substituted after the prefix")]
    [TestCase("01", "P10", "P", false, TestName = "Explicit list: out of order after the prefix")]
    [TestCase("00", "P0", "P", false, TestName = "Explicit list: a duplicated request after the prefix")]
    [TestCase("01", "01P", "P", false, TestName = "Explicit list: the prefix not first")]
    [TestCase("1", "01", "P", false, TestName = "Explicit list: another transaction where the prefix goes")]
    public async Task Builds_an_explicit_list_exactly(string requested, string included, string prefix, bool accepted)
    {
        Transaction[] candidates = BuildSignedTransactions(3);
        Transaction own = Core.Test.Builders.Build.A.Transaction.WithNonce(100).WithTo(Core.Test.Builders.TestItem.AddressD)
            .WithGasLimit(21_000).SignedAndResolved(Core.Test.Builders.TestItem.PrivateKeyB).TestObject;
        Transaction[] Pick(string names) => [.. names.Select(c => c == 'P' ? own : candidates[c - '0'])];

        Block Process(Block block)
        {
            if (prefix.Length > 0) ((BlockToProduce)block).MandatoryPrefix = Pick(prefix);
            Block processed = new(block.Header, Pick(included), [], block.Withdrawals);
            processed.Header.StateRoot ??= Keccak.EmptyTreeHash;
            processed.Header.ReceiptsRoot ??= Keccak.EmptyTreeHash;
            processed.Header.Bloom ??= Bloom.Empty;
            processed.Header.Hash ??= Keccak.Compute("produced");
            return processed;
        }

        byte[][] txRlps = EncodeTransactions(Pick(requested), out _);
        (TestingRpcModule build, Hash256 parentHash, BlockHeader parentHeader) = CreateBuildTestingModule(processOverride: Process);
        ResultWrapper<object> built = await build.testing_buildBlockV1(parentHash, CreateDefaultPayloadAttributes(parentHeader), txRlps, []);
        (TestingRpcModule commit, _, BlockHeader headHeader) = CreateCommitTestingModule(processOverride: Process);
        ResultWrapper<Hash256> committed = await commit.testing_commitBlockV1(CreateDefaultPayloadAttributes(headHeader), txRlps, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(built.Result.ResultType, Is.EqualTo(accepted ? ResultType.Success : ResultType.Failure), built.Result.Error);
            Assert.That(committed.Result.ResultType, Is.EqualTo(accepted ? ResultType.Success : ResultType.Failure), committed.Result.Error);
            if (!accepted)
            {
                Assert.That(built.ErrorCode, Is.EqualTo(ErrorCodes.InvalidInput));
                Assert.That(committed.ErrorCode, Is.EqualTo(ErrorCodes.InvalidInput));
            }
        }
    }

    /// <summary>
    /// A producer that set something aside for the block it built (<see cref="BlockToProduce.Settle"/>) hears once what
    /// became of it: <c>testing_commitBlockV1</c> settles the processed block as canonical once it is the head, and as
    /// dropped when its list is refused or the commit fails; <c>testing_buildBlockV1</c>, which never keeps its block,
    /// settles it as dropped, its list refused or not.
    /// </summary>
    [TestCase("0", AddBlockResult.Added, true, TestName = "Settle: committed")]
    [TestCase("01", AddBlockResult.Added, false, TestName = "Settle: list refused")]
    [TestCase("0", AddBlockResult.InvalidBlock, false, TestName = "Settle: commit refused")]
    public async Task Settles_a_committed_block_once_with_its_fate(string requested, AddBlockResult suggestResult, bool canonical)
    {
        Transaction[] candidates = BuildSignedTransactions(2);
        List<(Hash256? Hash, bool Canonical)> settled = [];
        Block? processedBlock = null;

        Block Process(Block block)
        {
            ((BlockToProduce)block).Settle = (processed, kept) => settled.Add((processed.Hash, kept));
            Block processed = new(block.Header, [candidates[0]], [], block.Withdrawals);
            processed.Header.StateRoot ??= Keccak.EmptyTreeHash;
            processed.Header.ReceiptsRoot ??= Keccak.EmptyTreeHash;
            processed.Header.Bloom ??= Bloom.Empty;
            processed.Header.Hash ??= Keccak.Compute("produced");
            processedBlock = processed;
            return processed;
        }

        byte[][] txRlps = EncodeTransactions([.. requested.Select(c => candidates[c - '0'])], out _);
        (TestingRpcModule build, Hash256 parentHash, BlockHeader parentHeader) = CreateBuildTestingModule(processOverride: Process);
        await build.testing_buildBlockV1(parentHash, CreateDefaultPayloadAttributes(parentHeader), txRlps, []);
        Assert.That(settled, Is.EqualTo(new[] { (processedBlock!.Hash, false) }), "a built block is never kept");
        settled.Clear();

        (TestingRpcModule commit, _, BlockHeader headHeader) = CreateCommitTestingModule(suggestResult: suggestResult, processOverride: Process);
        await commit.testing_commitBlockV1(CreateDefaultPayloadAttributes(headHeader), txRlps, []);
        Assert.That(settled, Is.EqualTo(new[] { (processedBlock!.Hash, canonical) }));
    }

    /// <summary>
    /// A commit that throws still settles the processed block once, as the chain has it by then: dropped when the head
    /// had not moved, canonical when it had. The call fails with the commit's own exception.
    /// </summary>
    [TestCase(false, TestName = "Settle: commit throws before the head moves")]
    [TestCase(true, TestName = "Settle: commit throws after the head moved")]
    public async Task Settles_a_block_whose_commit_throws_as_the_chain_has_it(bool headMoved)
    {
        List<(Hash256? Hash, bool Canonical)> settled = [];
        Block? processedBlock = null;

        Block Process(Block block)
        {
            ((BlockToProduce)block).Settle = (processed, kept) => settled.Add((processed.Hash, kept));
            Block processed = new(block.Header, [], [], block.Withdrawals);
            processed.Header.StateRoot ??= Keccak.EmptyTreeHash;
            processed.Header.ReceiptsRoot ??= Keccak.EmptyTreeHash;
            processed.Header.Bloom ??= Bloom.Empty;
            processed.Header.Hash ??= Keccak.Compute("produced");
            processedBlock = processed;
            return processed;
        }

        InvalidOperationException failure = new("the commit failed");
        ThrowingCommitBlockTree tree = new(failure, headMoved);
        (TestingRpcModule commit, _, _, BlockHeader headHeader) = CreateModuleWithMocks(processOverride: Process, blockTree: tree);
        tree.Head = new Block(headHeader, [], [], []);

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => commit.testing_commitBlockV1(CreateDefaultPayloadAttributes(headHeader), [], []));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(settled, Is.EqualTo(new[] { (processedBlock!.Hash, headMoved) }));
        }
    }

    /// <summary>
    /// A commit that throws, over a chain that then cannot tell whether the block is canonical (its main-chain lookup
    /// throws too), settles the processed block once as kept, whether or not the head had moved: what was set aside for
    /// a block that may be canonical is not dropped. The call fails with the commit's own exception.
    /// </summary>
    [TestCase(false, TestName = "Settle: commit throws before the head moves, the chain cannot tell")]
    [TestCase(true, TestName = "Settle: commit throws after the head moved, the chain cannot tell")]
    public async Task Settles_a_block_as_kept_when_the_chain_cannot_tell_after_its_commit_threw(bool headMoved)
    {
        List<(Hash256? Hash, bool Kept)> settled = [];
        Block? processedBlock = null;

        Block Process(Block block)
        {
            ((BlockToProduce)block).Settle = (processed, kept) => settled.Add((processed.Hash, kept));
            Block processed = new(block.Header, [], [], block.Withdrawals);
            processed.Header.StateRoot ??= Keccak.EmptyTreeHash;
            processed.Header.ReceiptsRoot ??= Keccak.EmptyTreeHash;
            processed.Header.Bloom ??= Bloom.Empty;
            processed.Header.Hash ??= Keccak.Compute("produced");
            processedBlock = processed;
            return processed;
        }

        InvalidOperationException failure = new("the commit failed");
        ThrowingCommitBlockTree tree = new(failure, headMoved, lookupFails: true);
        (TestingRpcModule commit, _, _, BlockHeader headHeader) = CreateModuleWithMocks(processOverride: Process, blockTree: tree);
        tree.Head = new Block(headHeader, [], [], []);

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => commit.testing_commitBlockV1(CreateDefaultPayloadAttributes(headHeader), [], []));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(settled, Is.EqualTo(new[] { (processedBlock!.Hash, true) }));
        }
    }

    /// <summary>
    /// A producer that set something aside before its block's processing failed hears it once, as dropped, from both
    /// testing methods: when the processing throws (the exception goes on to the caller) and when it ends without a block.
    /// </summary>
    [TestCase(true, TestName = "Settle: processing throws")]
    [TestCase(false, TestName = "Settle: processing gives no block")]
    public async Task Settles_a_block_whose_processing_fails_as_dropped(bool throws)
    {
        List<(Block Block, bool Canonical)> settled = [];
        Block? suggested = null;
        InvalidOperationException failure = new("the processing failed");

        Block? Process(Block block)
        {
            suggested = block;
            ((BlockToProduce)block).Settle = (processed, kept) => settled.Add((processed, kept));
            if (throws) throw failure;
            return null;
        }

        (TestingRpcModule build, Hash256 parentHash, BlockHeader parentHeader) = CreateBuildTestingModule(processOverride: Process);
        (TestingRpcModule commit, _, BlockHeader headHeader) = CreateCommitTestingModule(processOverride: Process);
        Func<Task<ResultType>>[] calls =
        [
            async () => (await build.testing_buildBlockV1(parentHash, CreateDefaultPayloadAttributes(parentHeader), [], [])).Result.ResultType,
            async () => (await commit.testing_commitBlockV1(CreateDefaultPayloadAttributes(headHeader), [], [])).Result.ResultType,
        ];

        foreach (Func<Task<ResultType>> call in calls)
        {
            settled.Clear();
            if (throws)
            {
                Assert.That(await Assert.ThrowsAsync<InvalidOperationException>(() => call()), Is.SameAs(failure));
            }
            else
            {
                Assert.That(await call(), Is.EqualTo(ResultType.Failure));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(settled, Has.Count.EqualTo(1));
                Assert.That(settled.Select(static s => s.Block), Is.All.SameAs(suggested));
                Assert.That(settled.Select(static s => s.Canonical), Is.All.False);
            }
        }
    }

    [Test]
    public async Task Returns_error_for_unknown_parent()
    {
        (TestingRpcModule module, _, BlockHeader parentHeader) = CreateBuildTestingModule();

        Hash256 unknownHash = Keccak.Compute("unknown");
        ResultWrapper<object> result = await module.testing_buildBlockV1(
            unknownHash, CreateDefaultPayloadAttributes(parentHeader), null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.Result.Error, Does.Contain("unknown parent block"));
        }
    }

    [Test]
    public async Task Testing_commitBlockV1_commits_block_to_chain_head()
    {
        (TestingRpcModule module, RecordingCommitBlockTree blockTree, BlockHeader chainHeadHeader) =
            CreateCommitTestingModule(suggestResult: AddBlockResult.Added);

        ResultWrapper<Hash256> result = await module.testing_commitBlockV1(
            CreateDefaultPayloadAttributes(chainHeadHeader),
            [],
            []);

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));

        Block suggested = blockTree.SuggestedBlock!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(suggested.Header.Number, Is.EqualTo(chainHeadHeader.Number + 1));
            Assert.That(suggested.Hash, Is.Not.Null);
            Assert.That(result.Data, Is.EqualTo(suggested.Hash!));
        }
    }

    [Test]
    public async Task Testing_commitBlockV1_skips_reprocessing_by_setting_main_chain_directly()
    {
        (TestingRpcModule module, RecordingCommitBlockTree blockTree, BlockHeader chainHeadHeader) =
            CreateCommitTestingModule(suggestResult: AddBlockResult.Added);

        ResultWrapper<Hash256> result = await module.testing_commitBlockV1(
            CreateDefaultPayloadAttributes(chainHeadHeader), [], []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));

            Assert.That(blockTree.SuggestOptions, Is.EqualTo(BlockTreeSuggestOptions.ForceDontSetAsMain),
                "ShouldProcess would force the main BlockchainProcessor to re-execute every tx; " +
                "ForceDontSetAsMain leaves the main-chain write to TryUpdateMainChain (single writer).");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockTree.TryUpdatePreloadedBlocks?.Length, Is.EqualTo(1), "the already-executed block is handed over as the preloaded cache, not re-read");
            Assert.That(blockTree.TryUpdateWereProcessed, Is.True, "the producer already executed the block; the main chain must reflect that");
            Assert.That(blockTree.TryUpdateForceUpdateHeadBlock, Is.True,
                "post-merge chains have TotalDifficulty=0; without forceUpdateHeadBlock MoveToMain skips UpdateHeadBlock and the next commit reads a stale head.");
        }
    }

    [Test]
    public async Task Testing_commitBlockV1_passes_correct_flags_to_producer()
    {
        // Options must mirror BlockProducerBase.GetProcessingOptions for BuildBlocksOnMainState;
        // state persistence itself is covered end-to-end by TestingRpcModuleBlockchainTests.
        ProcessingOptions? observedOptions = null;
        (TestingRpcModule module, _, BlockHeader chainHeadHeader) =
            CreateCommitTestingModule(suggestResult: AddBlockResult.Added,
                onProcess: (block, opts) => observedOptions = opts);

        await module.testing_commitBlockV1(CreateDefaultPayloadAttributes(chainHeadHeader), [], []);

        Assert.That(observedOptions, Is.Not.Null);
        ProcessingOptions opts = observedOptions!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(opts.ContainsFlag(ProcessingOptions.StoreReceipts), Is.True);
            Assert.That(opts.ContainsFlag(ProcessingOptions.NoValidation), Is.True);
            Assert.That(opts.ContainsFlag(ProcessingOptions.ForceProcessing), Is.True);
            Assert.That(opts.ContainsFlag(ProcessingOptions.DoNotUpdateHead), Is.True);
            Assert.That(opts.ContainsFlag(ProcessingOptions.ReadOnlyChain), Is.False);
        }
    }

    [Test]
    public async Task Testing_commitBlockV1_fails_when_chain_head_not_found()
    {
        (TestingRpcModule module, _, BlockHeader chainHeadHeader) =
            CreateCommitTestingModule(nullChainHead: true);

        ResultWrapper<Hash256> result = await module.testing_commitBlockV1(
            CreateDefaultPayloadAttributes(chainHeadHeader),
            [],
            null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public async Task Testing_commitBlockV1_fails_when_block_commit_fails()
    {
        (TestingRpcModule module, _, BlockHeader chainHeadHeader) =
            CreateCommitTestingModule(suggestResult: AddBlockResult.InvalidBlock);

        ResultWrapper<Hash256> result = await module.testing_commitBlockV1(
            CreateDefaultPayloadAttributes(chainHeadHeader),
            [],
            null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
        }
    }

    [Test]
    public async Task Testing_commitBlockV1_fails_on_invalid_transaction_rlp()
    {
        (TestingRpcModule module, _, BlockHeader chainHeadHeader) = CreateCommitTestingModule();

        ResultWrapper<Hash256> result = await module.testing_commitBlockV1(
            CreateDefaultPayloadAttributes(chainHeadHeader),
            new[] { new byte[] { 0xff, 0xff, 0xff } },
            null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.Result.Error, Does.Contain("invalid transaction RLP"));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidInput));
        }
    }

    private (TestingRpcModule module, IBlockTree blockTree, IBlockFinder blockFinder, BlockHeader parentHeader) CreateModuleWithMocks(
        IReleaseSpec? spec = null,
        ulong? slotNumber = null,
        Action<Block>? onProcess = null,
        Func<Block, Block?>? processOverride = null,
        ITxSource? txSource = null,
        Action<Block, ProcessingOptions>? onProcessWithOptions = null,
        IBlockTree? blockTree = null,
        IBlockProducerEnvFactory? buildFactory = null)
    {
        BlockHeader parentHeader = CreateDefaultParentHeader(slotNumber);

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec ?? Osaka.Instance);

        IGasLimitCalculator gasLimitCalculator = Substitute.For<IGasLimitCalculator>();
        gasLimitCalculator.GetGasLimit(Arg.Any<BlockHeader>(), Arg.Any<ulong?>()).Returns(parentHeader.GasLimit);

        IBlockchainProcessor blockchainProcessor = CreateBlockProcessor(processOverride, onProcess, onProcessWithOptions);

        IBlockProducerEnv blockProducerEnv = Substitute.For<IBlockProducerEnv>();
        blockProducerEnv.ChainProcessor.Returns(blockchainProcessor);
        if (txSource is not null)
            blockProducerEnv.TxSource.Returns(txSource);

        IBlockProducerEnvFactory blockProducerEnvFactory = buildFactory ?? Substitute.For<IBlockProducerEnvFactory>();
        blockProducerEnvFactory.CreatePersistent().Returns(blockProducerEnv);
        blockProducerEnvFactory.CreateTransient().Returns(new ScopedBlockProducerEnv(blockProducerEnv, Substitute.For<IAsyncDisposable>()));

        IMainStateBlockProducerEnvFactory mainStateBlockProducerEnvFactory = Substitute.For<IMainStateBlockProducerEnvFactory>();
        mainStateBlockProducerEnvFactory.CreatePersistent().Returns(blockProducerEnv);

        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        IBlockTree tree = blockTree ?? Substitute.For<IBlockTree>();

        TestingRpcModule module = new(blockProducerEnvFactory, mainStateBlockProducerEnvFactory, gasLimitCalculator, specProvider, blockFinder, tree, Substitute.For<IProcessExitSource>(), Substitute.For<IBlockProcessingQueue>(), LimboLogs.Instance);
        _disposables.Add(module);
        return (module, tree, blockFinder, parentHeader);
    }

    private (TestingRpcModule module, Hash256 parentHash, BlockHeader parentHeader) CreateBuildTestingModule(
        IReleaseSpec? spec = null,
        ulong? slotNumber = null,
        Action<Block>? onProcess = null,
        Func<Block, Block?>? processOverride = null,
        ITxSource? txSource = null,
        IBlockProducerEnvFactory? buildFactory = null)
    {
        (TestingRpcModule module, _, IBlockFinder blockFinder, BlockHeader parentHeader) =
            CreateModuleWithMocks(spec, slotNumber, onProcess, processOverride, txSource, buildFactory: buildFactory);

        Hash256 parentHash = parentHeader.Hash!;
        Block parentBlock = new(parentHeader, [], [], []);
        blockFinder.FindBlock(parentHash).Returns(parentBlock);

        return (module, parentHash, parentHeader);
    }

    private (TestingRpcModule module, RecordingCommitBlockTree blockTree, BlockHeader chainHeadHeader) CreateCommitTestingModule(
        AddBlockResult suggestResult = AddBlockResult.Added,
        bool nullChainHead = false,
        Action<Block, ProcessingOptions>? onProcess = null,
        Func<Block, Block?>? processOverride = null)
    {
        RecordingCommitBlockTree recordingTree = new();
        (TestingRpcModule module, _, _, BlockHeader chainHeadHeader) =
            CreateModuleWithMocks(processOverride: processOverride, onProcessWithOptions: onProcess, blockTree: recordingTree);

        if (!nullChainHead)
            recordingTree.Head = new Block(chainHeadHeader, [], [], []);
        recordingTree.SuggestResult = suggestResult;

        return (module, recordingTree, chainHeadHeader);
    }

    private static BlockHeader CreateDefaultParentHeader(ulong? slotNumber = null) =>
        new(
            Keccak.Compute("grandparent"),
            Keccak.OfAnEmptySequenceRlp,
            Address.Zero,
            UInt256.Zero,
            1,
            30_000_000,
            1,
            [])
        {
            Hash = Keccak.Compute("parent"),
            TotalDifficulty = UInt256.Zero,
            BaseFeePerGas = UInt256.One,
            GasUsed = 0,
            StateRoot = Keccak.EmptyTreeHash,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            Bloom = Bloom.Empty,
            BlobGasUsed = 0,
            ExcessBlobGas = 0,
            SlotNumber = slotNumber
        };

    private static IBlockchainProcessor CreateBlockProcessor(
        Func<Block, Block?>? processOverride = null,
        Action<Block>? onProcess = null,
        Action<Block, ProcessingOptions>? onProcessWithOptions = null)
    {
        IBlockchainProcessor processor = Substitute.For<IBlockchainProcessor>();

        if (processOverride is not null)
        {
            processor
                .Process(Arg.Any<Block>(), Arg.Any<ProcessingOptions>(), Arg.Any<IBlockTracer>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => processOverride(callInfo.Arg<Block>()));
        }
        else
        {
            processor
                .Process(Arg.Any<Block>(), Arg.Any<ProcessingOptions>(), Arg.Any<IBlockTracer>(), Arg.Any<CancellationToken>())
                .Returns(static callInfo =>
                {
                    Block block = callInfo.Arg<Block>();
                    block.Header.StateRoot ??= Keccak.EmptyTreeHash;
                    block.Header.ReceiptsRoot ??= Keccak.EmptyTreeHash;
                    block.Header.Bloom ??= Bloom.Empty;
                    block.Header.GasUsed = 0;
                    block.Header.Hash ??= Keccak.Compute("produced");

                    if (block.Header.SlotNumber is not null && block.BlockAccessList is null && block.Header.ParentHash is not null)
                    {
                        block.BlockAccessList = Nethermind.Core.Test.Builders.Build.A.BlockAccessList.WithPrecompileChanges(block.Header.ParentHash, block.Header.Timestamp).TestObject;
                    }

                    return block;
                });
        }

        if (onProcess is not null)
        {
            processor
                .When(x => x.Process(Arg.Any<Block>(), Arg.Any<ProcessingOptions>(), Arg.Any<IBlockTracer>(), Arg.Any<CancellationToken>()))
                .Do(callInfo => onProcess(callInfo.Arg<Block>()));
        }

        if (onProcessWithOptions is not null)
        {
            processor
                .When(x => x.Process(Arg.Any<Block>(), Arg.Any<ProcessingOptions>(), Arg.Any<IBlockTracer>(), Arg.Any<CancellationToken>()))
                .Do(callInfo => onProcessWithOptions(callInfo.Arg<Block>(), callInfo.Arg<ProcessingOptions>()));
        }

        return processor;
    }

    private static PayloadAttributes CreateDefaultPayloadAttributes(
        BlockHeader parentHeader,
        Withdrawal[]? withdrawals = null,
        ulong? slotNumber = null) => new()
        {
            Timestamp = parentHeader.Timestamp + 12,
            PrevRandao = Keccak.Compute("randao"),
            SuggestedFeeRecipient = Address.Zero,
            Withdrawals = withdrawals ?? [],
            ParentBeaconBlockRoot = Keccak.Compute("parentBeaconBlockRoot"),
            SlotNumber = slotNumber
        };

    private static Transaction[] BuildSignedTransactions(int count)
    {
        Transaction[] transactions = new Transaction[count];

        for (uint i = 0; i < count; i++)
        {
            transactions[i] = Core.Test.Builders.Build.A.Transaction
                .WithNonce(i)
                .WithTimestamp((UInt256)(1_000 + i))
                .WithTo(Core.Test.Builders.TestItem.AddressC)
                .WithValue(i + 1)
                .WithGasLimit(21_000)
                .WithType(TxType.EIP1559)
                .WithChainId(1)
                .WithMaxFeePerGas(1.GWei)
                .WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(Core.Test.Builders.TestItem.PrivateKeyA)
                .TestObject;
        }

        return transactions;
    }

    private static byte[][] EncodeTransactions(Transaction[] transactions, out string[] txHex)
    {
        byte[][] txRlps = new byte[transactions.Length][];
        txHex = new string[transactions.Length];

        for (int i = 0; i < transactions.Length; i++)
        {
            byte[] encoded = TxDecoder.Instance.Encode(transactions[i], RlpBehaviors.SkipTypedWrapping);
            txRlps[i] = encoded;
            txHex[i] = encoded.ToHexString(true);
        }

        return txRlps;
    }

    /// <summary>
    /// A block tree whose main-chain update throws, after making the new head canonical or before; it reports a block
    /// on the main chain only once that update made it so, or, with <paramref name="lookupFails"/>, throws when asked,
    /// as a storage error would.
    /// </summary>
    private sealed class ThrowingCommitBlockTree(Exception failure, bool moveHeadFirst, bool lookupFails = false) : Core.Test.Builders.BlockTreeTestDouble
    {
        private Hash256? _canonical;

        public override AddBlockResult SuggestBlock(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess) =>
            AddBlockResult.Added;

        public override bool TryUpdateMainChain(BlockHeader newHead, bool wereProcessed, bool forceUpdateHeadBlock = false, params ReadOnlySpan<Block> preloadedBlocks)
        {
            if (moveHeadFirst) _canonical = newHead.Hash;
            throw failure;
        }

        public override bool IsMainChain(BlockHeader blockHeader) =>
            lookupFails ? throw new System.IO.IOException("the chain could not be read") : blockHeader.Hash is { } hash && hash == _canonical;
    }
}
