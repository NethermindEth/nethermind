// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc.Modules.Proof;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Evm;
using Nethermind.Evm.State;
using NUnit.Framework;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Headers;
using Nethermind.Config;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Modules;
using Nethermind.JsonRpc.Modules;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.OverridableEnv;
using Nethermind.State.Proofs;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Nethermind.JsonRpc.Test.Modules.Proof;

[Parallelizable(ParallelScope.None)]
public class ProofRpcModuleTests
{
    private IProofRpcModule _proofRpcModule = null!;
    private IBlockTree _blockTree = null!;
    private TestSpecProvider _specProvider = null!;
    private IWorldStateManager _worldStateManager = null!;
    private IContainer _worldStateContainer = null!;
    private IHeaderFinder _headerFinder = null!;
    private TestStateHeaderProvider _stateHeaderProvider = null!;
    private IReceiptStorage _receiptStorage = null!;
    private IContainer _container = null!;

    /// <summary>The flat world state's databases; owned and disposed by <see cref="_worldStateContainer"/>.</summary>
    private IDbProvider DbProvider => _worldStateContainer.Resolve<IDbProvider>();

    private const string NullResultResponse = """{"jsonrpc":"2.0","result":null,"id":67}""";
    private const string PrunedHistoryResponse = """{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable"},"id":67}""";

    /// <summary>Position in block 1 the stale-index arrangements request; not 0, so serving the block's first
    /// transaction instead of the requested one is a visible failure.</summary>
    private const int StaleReceiptIndexTxIndex = 1;

    /// <summary>Logs the stale-index arrangements put on the transaction preceding the requested one; the only logs
    /// a prefix taken in block transaction order may count.</summary>
    private const int StaleReceiptIndexLogsBefore = 3;

    /// <summary>Logs the stale-index arrangements put on the requested transaction itself; more than one, so the
    /// offset the served receipt applies per log is pinned past its first entry.</summary>
    private const int StaleReceiptIndexLogsOnRequested = 2;

    [SetUp]
    public void Setup()
    {
        // The proof tests target block 1, whose parent is the genesis header built below.
        _stateHeaderProvider = new();
        (IWorldState worldState, _, _worldStateContainer) = TestWorldStateFactory.CreateFlatForTestWithStateReader(stateHeaderProvider: _stateHeaderProvider);
        _worldStateManager = _worldStateContainer.Resolve<IWorldStateManager>();

        Hash256 stateRoot;
        using (IDisposable _ = worldState.BeginScope(IWorldState.PreGenesis))
        {
            worldState.CreateAccount(TestItem.AddressA, 100000);
            worldState.Commit(London.Instance);
            worldState.CommitTree(0);
            stateRoot = worldState.StateRoot;
        }

        InMemoryReceiptStorage receiptStorage = new();
        _receiptStorage = receiptStorage;
        _specProvider = new TestSpecProvider(London.Instance);
        BlockTreeBuilder blockTreeBuilder = Build.A.BlockTree(new Block(Build.A.BlockHeader.WithStateRoot(stateRoot).TestObject, new BlockBody()), _specProvider)
            .WithTransactions(receiptStorage)
            .OfChainLength(10);
        _blockTree = blockTreeBuilder.TestObject;
        _stateHeaderProvider.Parent = _blockTree.FindHeader(0, BlockTreeLookupOptions.None);
        _headerFinder = blockTreeBuilder.HeaderStore;

        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(CreateTrieConfigProvider()))
            .AddSingleton<ISpecProvider>(_specProvider)
            .AddSingleton<IBlockTree>(_blockTree)
            .AddSingleton<IDbProvider>(DbProvider)
            .AddSingleton<IHeaderFinder>(_headerFinder)
            .AddSingleton<IReceiptStorage>(_receiptStorage)
            .AddSingleton<IWorldStateManager>(_worldStateManager)
            .Build();
        _proofRpcModule = _container.Resolve<IRpcModuleFactory<IProofRpcModule>>().Create();
    }

    [TearDown]
    public void TearDown()
    {
        _container.Dispose();
        _worldStateContainer.Dispose();
    }

    [Test]
    public async Task Can_get_transaction([Values] bool withHeader, [Values(0, 1)] int txIndex)
    {
        Hash256 txHash = _blockTree.FindBlock(1)!.Transactions[txIndex].Hash!;
        TransactionForRpcWithProof txWithProof = _proofRpcModule.proof_getTransactionByHash(txHash, withHeader).Data!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txWithProof.Transaction.Hash, Is.EqualTo(txHash));
            Assert.That(txWithProof.TxProof.Length, Is.EqualTo(2));
        }
        if (withHeader)
        {
            Assert.That(txWithProof.BlockHeader, Is.Not.Null);
        }
        else
        {
            Assert.That(txWithProof.BlockHeader, Is.Null);
        }

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionByHash", txHash, withHeader);
        Assert.That(response.Contains("\"result\""), Is.True);
    }

    [Test]
    public async Task Can_get_transaction_whose_sender_is_not_recovered()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        Transaction transfer = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(chain.ReadOnlyState.GetNonce(TestItem.AddressB))
            .WithValue(1).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transfer);
        DebugRpcModuleTests.ClearSenders(chain, block);

        TransactionForRpcWithProof? result = chain.ProofRpcModule.proof_getTransactionByHash(transfer.Hash!, false).Data;

        Assert.That((result?.Transaction as LegacyTransactionForRpc)?.From, Is.EqualTo(TestItem.AddressB), "the method recovers the sender itself");
    }

    [Test]
    public async Task When_transaction_is_unknown_null_result_is_returned([Values] ProofMethod method, [Values] bool withHeader)
    {
        Hash256 txHash = TestItem.KeccakH;
        Assert.That(Invoke(method, txHash, withHeader).Data, Is.Null);

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, MethodName(method), txHash, withHeader);
        Assert.That(response, Is.EqualTo(NullResultResponse));
    }

    [Test]
    public async Task When_transaction_not_servable_transaction_by_hash_returns_null_result(
        [Values(NotServableScenario.HeaderNotFound, NotServableScenario.TransactionAbsentFromResolvedBlock)] NotServableScenario scenario)
    {
        Hash256 txHash = ArrangeNotServable(scenario);

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionByHash", txHash, false);
        Assert.That(response, Is.EqualTo(NullResultResponse));
    }

    /// <remarks>
    /// A transactionsRoot proof needs only the transaction's position in the resolved block, so receipts are not
    /// looked up. A deliberate divergence from <c>eth_getTransactionByHash</c>, which
    /// returns null when the receipt at the transaction's index is absent or carries a different hash.
    /// </remarks>
    [Test]
    public void When_only_the_receipt_is_missing_transaction_by_hash_still_serves_the_transaction(
        [Values(NotServableScenario.ReceiptsPruned, NotServableScenario.ReceiptsUnreproducible, NotServableScenario.MismatchedReceiptSet)] NotServableScenario scenario)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = ArrangeNotServable(scenario);

        TransactionForRpcWithProof? txWithProof = _proofRpcModule.proof_getTransactionByHash(txHash, false).Data;

        Assert.That(txWithProof, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txWithProof.Transaction.Hash, Is.EqualTo(txHash));
            Assert.That(txWithProof.Transaction.TransactionIndex, Is.Zero);
            Assert.That(txWithProof.TxProof, Is.EqualTo(TxTrie.CalculateProof(block.Transactions, 0)));
        }
    }

    [Test]
    public async Task When_transaction_not_servable_transaction_receipt_returns_null_result(
        [Values(NotServableScenario.HeaderNotFound, NotServableScenario.TransactionAbsentFromResolvedBlock)] NotServableScenario scenario)
    {
        Hash256 txHash = ArrangeNotServable(scenario);

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash, false);
        Assert.That(response, Is.EqualTo(NullResultResponse));
    }

    [Test]
    public async Task When_receipts_are_unreproducible_transaction_receipt_fails_with_pruned_history()
    {
        Hash256 txHash = ArrangeNotServable(NotServableScenario.ReceiptsUnreproducible);

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash, false);
        Assert.That(response, Does.Contain($"\"code\":{ErrorCodes.PrunedHistoryUnavailable}"));
    }

    /// <remarks>
    /// The answer <c>eth_getTransactionReceipt</c> gives for the same miss, and <c>eth_getBlockReceipts</c> for the block:
    /// it is canonical, below the head, and has fewer receipts than its two transactions.
    /// </remarks>
    [Test]
    public async Task When_the_receipt_is_missing_from_a_settled_canonical_block_transaction_receipt_fails_with_pruned_history(
        [Values(NotServableScenario.ReceiptsPruned, NotServableScenario.MismatchedReceiptSet)] NotServableScenario scenario)
    {
        Hash256 txHash = ArrangeNotServable(scenario);

        _blockTree.UpdateLowestServedBlock(1);
        string atTheFloor = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash, false);
        _blockTree.UpdateLowestServedBlock(2);
        string belowTheFloor = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash, false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(atTheFloor, Is.EqualTo(PrunedHistoryResponse), "at the served floor");
            Assert.That(belowTheFloor, Is.EqualTo(PrunedHistoryResponse), "below the served floor");
        }
    }

    /// <remarks>The proof method finds a block by hash whether it is canonical or not; only a canonical one is pruned history.</remarks>
    [Test]
    public async Task When_the_index_names_a_side_chain_block_below_the_served_floor_transaction_receipt_returns_null()
    {
        Block sideChain = Build.A.Block.WithParent(_blockTree.FindBlock(0)!)
            .WithTransactions(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyD).TestObject).WithExtraData([1]).TestObject;
        _blockTree.SuggestBlock(sideChain, BlockTreeSuggestOptions.ForceDontSetAsMain);
        Hash256 sideChainTx = sideChain.Transactions[0].Hash!;
        // A hash-valued entry still naming a reorganised-out block, and no receipts for it.
        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        receiptFinder.FindBlockHash(sideChainTx).Returns(sideChain.Hash);
        receiptFinder.Get(Arg.Any<Block>()).Returns(Array.Empty<TxReceipt>());
        RebuildContainerWith(receiptFinder);
        _blockTree.UpdateLowestServedBlock(2);
        Assert.That(_blockTree.IsMainChain(sideChain.Header), Is.False, "precondition: a side-chain block below the served floor");

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", sideChainTx, false);

        Assert.That(response, Is.EqualTo(NullResultResponse));
    }

    /// <remarks>
    /// Block 1 holds the transaction, and the receipts read for it have none for it. Block 1 is at a floor of 1 and below
    /// a floor of 2; settled means canonical and at or below the head, and otherwise the block is above the head and was
    /// never processed.
    /// </remarks>
    private static IEnumerable<TestCaseData> MissingReceiptCases()
    {
        yield return new TestCaseData(true, 2ul, true, false, true).SetName("Proof_missing_receipt_below_the_floor");
        yield return new TestCaseData(true, 2ul, false, true, true).SetName("Proof_missing_receipt_below_the_floor_not_settled_with_a_receipt_per_transaction");
        yield return new TestCaseData(false, 2ul, true, false, false).SetName("Proof_missing_receipt_of_a_side_chain_block_below_the_floor");
        yield return new TestCaseData(true, 1ul, true, false, true).SetName("Proof_missing_receipt_at_the_floor_with_fewer_receipts_than_transactions");
        yield return new TestCaseData(true, 1ul, true, true, false).SetName("Proof_missing_receipt_at_the_floor_with_a_receipt_per_transaction");
        yield return new TestCaseData(true, 1ul, false, false, false).SetName("Proof_missing_receipt_at_the_floor_not_settled");
    }

    /// <remarks>
    /// The rule <c>eth_getTransactionReceipt</c> applies, decided from the block the method resolved and the receipts it
    /// read: one index lookup, one receipts read, and no header or body read by hash, so it cannot decide on another block
    /// after a reorg or start a second regeneration.
    /// </remarks>
    [TestCaseSource(nameof(MissingReceiptCases))]
    public async Task When_the_receipt_is_missing_transaction_receipt_decides_from_the_block_and_the_receipts_it_read(
        bool canonical, ulong floor, bool settled, bool receiptPerTransaction, bool pruned)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[0].Hash!;
        TxReceipt[] receipts = receiptPerTransaction
            ? [new TxReceipt { TxHash = TestItem.KeccakG, Index = 0 }, new TxReceipt { TxHash = TestItem.KeccakH, Index = 1 }]
            : [new TxReceipt { TxHash = TestItem.KeccakH, Index = 0 }];
        Assert.That(block.Transactions, Has.Length.EqualTo(2), "precondition: a receipt per transaction is two receipts");

        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        receiptFinder.FindBlockHash(txHash).Returns(block.Hash);
        receiptFinder.Get(block, Arg.Any<bool>(), Arg.Any<bool>()).Returns(receipts);
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        blockFinder.IsMainChain(block.Header).Returns(canonical);
        blockFinder.LowestServedBlock.Returns(floor);
        blockFinder.Head.Returns(Build.A.Block.WithNumber(settled ? block.Number + 1 : block.Number - 1).TestObject);
        blockFinder.GetInfo(block.Number, block.Hash!).Returns(((BlockInfo?)null, (ChainLevelInfo?)null));
        RebuildContainerWith(receiptFinder, blockFinder: blockFinder);

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash, false);

        Assert.That(response, Is.EqualTo(pruned ? PrunedHistoryResponse : NullResultResponse));
        receiptFinder.Received(1).FindBlockHash(txHash);
        receiptFinder.ReceivedWithAnyArgs(1).Get(null!, default, default);
        blockFinder.DidNotReceiveWithAnyArgs().FindHeader(null!, default, default);
        blockFinder.DidNotReceiveWithAnyArgs().FindBlock(null!, default, default);
    }

    /// <remarks>
    /// Unlike <see cref="NotServableScenario"/>, a pruned block is a genuine <c>SearchForBlock</c> error, not an
    /// unknown-block miss — <c>TryResolveTransaction</c> must preserve it rather than fold it into a null result.
    /// </remarks>
    [Test]
    public void When_resolved_block_is_pruned_returns_the_preserved_error([Values] ProofMethod method)
    {
        Hash256 txHash = ArrangePrunedBlock();

        IResultWrapper result = Invoke(method, txHash, false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.PrunedHistoryUnavailable));
        }
    }

    [Test]
    public void When_receipt_index_is_stale_transaction_by_hash_serves_the_requested_transaction([Values] StaleReceiptIndexScenario scenario)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[StaleReceiptIndexTxIndex].Hash!;
        ArrangeStaleReceiptIndex(scenario);

        TransactionForRpcWithProof txWithProof = _proofRpcModule.proof_getTransactionByHash(txHash, false).Data!;

        Assert.That(txWithProof, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txWithProof.Transaction.Hash, Is.EqualTo(txHash));
            Assert.That(txWithProof.Transaction.TransactionIndex, Is.EqualTo(StaleReceiptIndexTxIndex));
            Assert.That(txWithProof.TxProof, Is.EqualTo(TxTrie.CalculateProof(block.Transactions, StaleReceiptIndexTxIndex)));
        }
    }

    [Test]
    public void When_receipt_index_is_stale_transaction_receipt_proves_the_requested_transaction([Values] StaleReceiptIndexScenario scenario)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[StaleReceiptIndexTxIndex].Hash!;
        // Block 1's two transfers each carry one non-zero calldata byte (21,016 gas), which is what the real tracer
        // reproduces once the three-receipt stale-index arrangement below forces the replay fallback.
        TxReceipt[] expectedRetraced =
        [
            new TxReceipt { StatusCode = StatusCode.Success, GasUsedTotal = 21_016, Logs = [] },
            new TxReceipt { StatusCode = StatusCode.Success, GasUsedTotal = 42_032, Logs = [] }
        ];
        byte[][] expectedReceiptProof = ReceiptTrie.CalculateReceiptProofs(
            London.Instance,
            expectedRetraced,
            StaleReceiptIndexTxIndex,
            Rlp.GetDecoderOrThrow<TxReceipt>(RlpDecoderKey.Trie),
            out Hash256 retracedRoot);
        block.Header.ReceiptsRoot = retracedRoot;

        ArrangeStaleReceiptIndex(scenario);

        ReceiptWithProof receiptWithProof = _proofRpcModule.proof_getTransactionReceipt(txHash, false).Data!;

        Assert.That(receiptWithProof, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptWithProof.Receipt.TransactionIndex, Is.EqualTo(StaleReceiptIndexTxIndex));
            Assert.That(receiptWithProof.Receipt.BlockHash, Is.EqualTo(block.Hash));
            Assert.That(receiptWithProof.Receipt.BlockNumber, Is.EqualTo(block.Number));
            Assert.That(receiptWithProof.Receipt.Status, Is.EqualTo(StatusCode.Success));
            Assert.That(receiptWithProof.Receipt.Logs, Is.Empty);
            Assert.That(Keccak.Compute(receiptWithProof.ReceiptProof[0]), Is.EqualTo(block.Header.ReceiptsRoot));
            Assert.That(receiptWithProof.TxProof, Is.EqualTo(TxTrie.CalculateProof(block.Transactions, StaleReceiptIndexTxIndex)));
            Assert.That(receiptWithProof.ReceiptProof, Is.EqualTo(expectedReceiptProof));
        }
    }

    /// <remarks>
    /// The receipt guard runs before the tracer environment is built, so a transaction the method cannot serve
    /// never opens an overridable environment it has no use for.
    /// </remarks>
    [Test]
    public void When_transaction_not_servable_transaction_receipt_does_not_build_tracer_env()
    {
        IOverridableEnv<ITracer> tracerEnv = Substitute.For<IOverridableEnv<ITracer>>();
        Hash256 txHash = ArrangeNotServable(NotServableScenario.MismatchedReceiptSet, tracerEnv);

        ResultWrapper<ReceiptWithProof?> result = _proofRpcModule.proof_getTransactionReceipt(txHash, false);

        tracerEnv.DidNotReceiveWithAnyArgs().TryBuildAndOverrideAtTarget(null!, null, null, out _);
        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.PrunedHistoryUnavailable));
    }

    /// <remarks>
    /// Pins the replay-verification backstop, which the real tracer does not reach once the parent check has passed, hence
    /// the substituted <see cref="ITracer"/>. Neither a truncated receipt set nor one whose trie root disagrees with
    /// <see cref="BlockHeader.ReceiptsRoot"/> may be served.
    /// </remarks>
    [Test]
    public async Task When_the_retrace_yields_no_receipts_transaction_receipt_fails_instead_of_proving_an_empty_trie([Values] bool emptySet)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[0].Hash!;
        TxReceipt[] stored = _receiptStorage.Get(block);
        TxReceipt[] invalidReplay = emptySet
            ? []
            : [new TxReceipt(stored[0]) { GasUsedTotal = 999 }, new TxReceipt(stored[1]) { GasUsedTotal = 1998 }];

        ITracer tracer = Substitute.For<ITracer>();
        tracer.TraceReceipts(Arg.Is<Block>(candidate => candidate.Hash == block.Hash)).Returns(invalidReplay);
        IDisposable scopeCloser = Substitute.For<IDisposable>();
        IOverridableEnv<ITracer> tracerEnv = Substitute.For<IOverridableEnv<ITracer>>();
        tracerEnv.TryBuildAndOverrideAtTarget(null!, null, null, out _).ReturnsForAnyArgs(call =>
        {
            call[3] = new Scope<ITracer>(tracer, scopeCloser);
            return true;
        });
        // A single stored receipt forces the retrace fallback while keeping the block and its hash intact.
        ArrangeReceiptFinder(block, txHash, [stored[0]], tracerEnv);

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash, false);

        tracer.Received(1).TraceReceipts(Arg.Is<Block>(candidate => candidate.Hash == block.Hash));
        scopeCloser.Received(1).Dispose();
        Assert.That(response, Is.EqualTo(
            """{"jsonrpc":"2.0","error":{"code":-32002,"message":"Unable to re-execute block 1 (0xda4b91...9f813d) for a receipt proof"},"id":67}"""));
    }

    [Test]
    public void When_stored_receipts_match_receipts_root_transaction_receipt_skips_retrace([Values(0, 1)] int txIndex, [Values] bool staleReceiptIndex)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[txIndex].Hash!;
        TxReceipt[] storedReceipts = _receiptStorage.Get(block);
        TxReceipt[] servedReceipts =
        [
            new TxReceipt(storedReceipts[0])
            {
                Index = staleReceiptIndex ? 1 : 0,
                BlockHash = staleReceiptIndex ? TestItem.KeccakH : block.Hash,
                BlockNumber = staleReceiptIndex ? 5 : block.Number,
                Logs = CreateLogs(StaleReceiptIndexLogsBefore)
            },
            new TxReceipt(storedReceipts[1])
            {
                Index = staleReceiptIndex ? block.Transactions.Length : 1,
                BlockHash = staleReceiptIndex ? TestItem.KeccakH : block.Hash,
                BlockNumber = staleReceiptIndex ? 5 : block.Number,
                Logs = CreateLogs(StaleReceiptIndexLogsOnRequested)
            }
        ];
        servedReceipts[0].CalculateBloom();
        servedReceipts[1].CalculateBloom();
        IRlpDecoder<TxReceipt> trieDecoder = Rlp.GetDecoderOrThrow<TxReceipt>(RlpDecoderKey.Trie);
        block.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(London.Instance, servedReceipts, trieDecoder);
        IOverridableEnv<ITracer> tracerEnv = Substitute.For<IOverridableEnv<ITracer>>();
        ArrangeReceiptFinder(block, txHash, servedReceipts, tracerEnv);

        ReceiptWithProof? result = _proofRpcModule.proof_getTransactionReceipt(txHash, false).Data;

        tracerEnv.DidNotReceiveWithAnyArgs().TryBuildAndOverrideAtTarget(null!, null, null, out _);
        Assert.That(result, Is.Not.Null);
        byte[][] expectedProof = ReceiptTrie.CalculateReceiptProofs(London.Instance, servedReceipts, txIndex, trieDecoder);
        int expectedLogCount = txIndex == 0 ? StaleReceiptIndexLogsBefore : StaleReceiptIndexLogsOnRequested;
        int expectedLogOffset = txIndex == 0 ? 0 : StaleReceiptIndexLogsBefore;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Receipt.TransactionIndex, Is.EqualTo(txIndex));
            Assert.That(result.Receipt.BlockHash, Is.EqualTo(block.Hash));
            Assert.That(result.Receipt.BlockNumber, Is.EqualTo(block.Number));
            Assert.That(result.Receipt.Logs, Has.Count.EqualTo(expectedLogCount));
            for (int i = 0; i < result.Receipt.Logs!.Count; i++)
            {
                Assert.That(result.Receipt.Logs[i].LogIndex, Is.EqualTo(expectedLogOffset + i), $"log {i} index");
                Assert.That(result.Receipt.Logs[i].TransactionIndex, Is.EqualTo(txIndex), $"log {i} transaction index");
                Assert.That(result.Receipt.Logs[i].BlockHash, Is.EqualTo(block.Hash), $"log {i} block hash");
                Assert.That(result.Receipt.Logs[i].BlockNumber, Is.EqualTo(block.Number), $"log {i} block number");
            }
            Assert.That(Keccak.Compute(result.ReceiptProof[0]), Is.EqualTo(block.Header.ReceiptsRoot));
            Assert.That(result.ReceiptProof, Is.EqualTo(expectedProof));
            Assert.That(Keccak.Compute(result.TxProof[0]), Is.EqualTo(block.Header.TxRoot));
        }
    }

    [Test]
    public void When_parent_state_is_unavailable_and_stored_receipts_match_root_transaction_receipt_succeeds(
        [Values] bool parentHeaderKnown,
        [Values(0, 1)] int txIndex)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[txIndex].Hash!;

        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        receiptFinder.FindBlockHash(txHash).Returns(block.Hash);
        receiptFinder.Get(Arg.Any<Block>()).Returns(_receiptStorage.Get(block));
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        _stateHeaderProvider.Parent = parentHeaderKnown
            ? Build.A.BlockHeader.WithNumber(0).WithHash(block.ParentHash!).WithStateRoot(TestItem.KeccakH).TestObject
            : null;
        RebuildContainerWith(receiptFinder, blockFinder: blockFinder);

        ResultWrapper<ReceiptWithProof?> result = _proofRpcModule.proof_getTransactionReceipt(txHash, false);

        Assert.That(result.Data, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(result.Data.Receipt.TransactionIndex, Is.EqualTo(txIndex));
            Assert.That(Keccak.Compute(result.Data.ReceiptProof[0]), Is.EqualTo(block.Header.ReceiptsRoot));
            Assert.That(Keccak.Compute(result.Data.TxProof[0]), Is.EqualTo(block.Header.TxRoot));
        }
    }

    [Test]
    public void When_stored_receipts_omit_trie_fields_transaction_receipt_falls_back_to_retrace([Values(0, 1)] int txIndex)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[txIndex].Hash!;
        TxReceipt[] tracedReceipts =
        [
            new TxReceipt
            {
                TxHash = block.Transactions[0].Hash,
                PostTransactionState = TestItem.KeccakA,
                GasUsedTotal = 21_000,
                Logs = CreateLogs(StaleReceiptIndexLogsBefore)
            },
            new TxReceipt
            {
                TxHash = block.Transactions[1].Hash,
                PostTransactionState = TestItem.KeccakB,
                GasUsedTotal = 53_000,
                Logs = CreateLogs(StaleReceiptIndexLogsOnRequested)
            }
        ];
        IRlpDecoder<TxReceipt> trieDecoder = Rlp.GetDecoderOrThrow<TxReceipt>(RlpDecoderKey.Trie);
        _specProvider = new TestSpecProvider(Frontier.Instance);
        block.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(Frontier.Instance, tracedReceipts, trieDecoder);

        // Compact eth/69-synced pre-Byzantium receipts omit PostTransactionState; give them conflicting gas and log sets
        // as well so any field or log offset taken from the unverified stored array fails below.
        TxReceipt[] strippedStored =
        [
            new TxReceipt { TxHash = block.Transactions[0].Hash, GasUsedTotal = 1, Logs = [] },
            new TxReceipt { TxHash = block.Transactions[1].Hash, GasUsedTotal = 2, Logs = [] }
        ];
        ITracer tracer = Substitute.For<ITracer>();
        tracer.TraceReceipts(Arg.Is<Block>(candidate => candidate.Hash == block.Hash)).Returns(tracedReceipts);
        IDisposable scopeCloser = Substitute.For<IDisposable>();
        IOverridableEnv<ITracer> tracerEnv = Substitute.For<IOverridableEnv<ITracer>>();
        tracerEnv.TryBuildAndOverrideAtTarget(null!, null, null, out _).ReturnsForAnyArgs(call =>
        {
            call[3] = new Scope<ITracer>(tracer, scopeCloser);
            return true;
        });
        ArrangeReceiptFinder(block, txHash, strippedStored, tracerEnv);

        ReceiptWithProof? result = _proofRpcModule.proof_getTransactionReceipt(txHash, false).Data;

        tracer.Received(1).TraceReceipts(Arg.Is<Block>(candidate => candidate.Hash == block.Hash));
        scopeCloser.Received(1).Dispose();
        Assert.That(result, Is.Not.Null);

        TrieNode leafNode = new(NodeType.Unknown, result.ReceiptProof[^1]);
        leafNode.ResolveNode(Substitute.For<ITrieNodeResolver>(), TreePath.Empty);
        RlpReader leafReader = new(leafNode.Value.AsSpan());
        TxReceipt? provenLeaf = trieDecoder.Decode(ref leafReader);
        Assert.That(provenLeaf, Is.Not.Null);

        TxReceipt expected = tracedReceipts[txIndex];
        int expectedLogOffset = txIndex == 0 ? 0 : StaleReceiptIndexLogsBefore;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Keccak.Compute(result.ReceiptProof[0]), Is.EqualTo(block.Header.ReceiptsRoot));
            Assert.That(result.ReceiptProof, Is.EqualTo(ReceiptTrie.CalculateReceiptProofs(Frontier.Instance, tracedReceipts, txIndex, trieDecoder)));
            Assert.That(provenLeaf.PostTransactionState, Is.EqualTo(expected.PostTransactionState));
            Assert.That(provenLeaf.GasUsedTotal, Is.EqualTo(expected.GasUsedTotal));
            Assert.That(provenLeaf.Logs, Has.Length.EqualTo(expected.Logs!.Length));
            Assert.That(result.Receipt.Root, Is.EqualTo(expected.PostTransactionState));
            Assert.That(result.Receipt.Status, Is.Null);
            Assert.That(result.Receipt.CumulativeGasUsed, Is.EqualTo(expected.GasUsedTotal));
            Assert.That(result.Receipt.GasUsed, Is.EqualTo(txIndex == 0 ? 21_000ul : 32_000ul));
            Assert.That(result.Receipt.From, Is.EqualTo(TestItem.AddressA));
            Assert.That(result.Receipt.To, Is.EqualTo(Address.Zero));
            Assert.That(result.Receipt.LogsBloom, Is.EqualTo(expected.Bloom));
            Assert.That(result.Receipt.Logs, Has.Count.EqualTo(expected.Logs!.Length));
            for (int i = 0; i < result.Receipt.Logs!.Count; i++)
            {
                Assert.That(result.Receipt.Logs[i].LogIndex, Is.EqualTo(expectedLogOffset + i), $"log {i} index");
                Assert.That(result.Receipt.Logs[i].TransactionIndex, Is.EqualTo(txIndex), $"log {i} transaction index");
                Assert.That(result.Receipt.Logs[i].TransactionHash, Is.EqualTo(txHash), $"log {i} transaction hash");
                Assert.That(result.Receipt.Logs[i].BlockHash, Is.EqualTo(block.Hash), $"log {i} block hash");
                Assert.That(result.Receipt.Logs[i].BlockNumber, Is.EqualTo(block.Number), $"log {i} block number");
            }
        }
    }

    public enum UnencodableStoredReceiptScenario
    {
        NullLogs,
        FrameNullReceipts,
        FrameEmptyReceipts,
        FrameNullPayer,
        FrameUnknownStatus
    }

    [Test]
    public void When_stored_receipts_cannot_encode_for_trie_transaction_receipt_falls_back_to_retrace(
        [Values] UnencodableStoredReceiptScenario scenario)
    {
        Block block = _blockTree.FindBlock(1)!;
        const int txIndex = 1;
        Hash256 txHash = block.Transactions[txIndex].Hash!;
        TxReceipt[] tracedReceipts =
        [
            new TxReceipt { TxHash = block.Transactions[0].Hash, StatusCode = StatusCode.Success, GasUsed = 21_000, GasUsedTotal = 21_000, Logs = [] },
            new TxReceipt { TxHash = txHash, StatusCode = StatusCode.Success, GasUsed = 21_000, GasUsedTotal = 42_000, Logs = [] }
        ];
        IRlpDecoder<TxReceipt> trieDecoder = Rlp.GetDecoderOrThrow<TxReceipt>(RlpDecoderKey.Trie);
        block.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(London.Instance, tracedReceipts, trieDecoder);

        TxReceipt unencodableOther = scenario switch
        {
            UnencodableStoredReceiptScenario.NullLogs => new TxReceipt
            {
                TxHash = block.Transactions[0].Hash,
                Logs = null
            },
            UnencodableStoredReceiptScenario.FrameNullReceipts => new TxReceipt
            {
                TxHash = block.Transactions[0].Hash,
                TxType = TxType.FrameTx,
                Payer = TestItem.AddressA,
                FrameReceipts = null,
                Logs = []
            },
            UnencodableStoredReceiptScenario.FrameEmptyReceipts => new TxReceipt
            {
                TxHash = block.Transactions[0].Hash,
                TxType = TxType.FrameTx,
                Payer = TestItem.AddressA,
                FrameReceipts = [],
                Logs = []
            },
            UnencodableStoredReceiptScenario.FrameNullPayer => new TxReceipt
            {
                TxHash = block.Transactions[0].Hash,
                TxType = TxType.FrameTx,
                Payer = null,
                FrameReceipts = [new TxFrameReceipt(TxFrameReceipt.StatusSuccess, 21_000, 0, [])],
                Logs = []
            },
            UnencodableStoredReceiptScenario.FrameUnknownStatus => new TxReceipt
            {
                TxHash = block.Transactions[0].Hash,
                TxType = TxType.FrameTx,
                Payer = TestItem.AddressA,
                FrameReceipts = [new TxFrameReceipt(99, 21_000, 0, [])],
                Logs = []
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        TxReceipt[] storedReceipts = [unencodableOther, new TxReceipt(tracedReceipts[txIndex])];

        ITracer tracer = Substitute.For<ITracer>();
        tracer.TraceReceipts(Arg.Is<Block>(candidate => candidate.Hash == block.Hash)).Returns(tracedReceipts);
        IDisposable scopeCloser = Substitute.For<IDisposable>();
        IOverridableEnv<ITracer> tracerEnv = Substitute.For<IOverridableEnv<ITracer>>();
        tracerEnv.TryBuildAndOverrideAtTarget(null!, null, null, out _).ReturnsForAnyArgs(call =>
        {
            call[3] = new Scope<ITracer>(tracer, scopeCloser);
            return true;
        });
        ArrangeReceiptFinder(block, txHash, storedReceipts, tracerEnv);

        ResultWrapper<ReceiptWithProof?> result = _proofRpcModule.proof_getTransactionReceipt(txHash, false);

        tracer.Received(1).TraceReceipts(Arg.Is<Block>(candidate => candidate.Hash == block.Hash));
        scopeCloser.Received(1).Dispose();
        Assert.That(result.Data, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(Keccak.Compute(result.Data.ReceiptProof[0]), Is.EqualTo(block.Header.ReceiptsRoot));
            Assert.That(result.Data.Receipt.CumulativeGasUsed, Is.EqualTo(tracedReceipts[txIndex].GasUsedTotal));
        }
    }

    [Test]
    public void When_skip_state_receipts_root_is_used_proof_follows_validate_receipts(
        [Values] bool validateReceipts,
        [Values] bool storedMatchesRoot)
    {
        Block block = _blockTree.FindBlock(1)!;
        const int txIndex = 1;
        Hash256 txHash = block.Transactions[txIndex].Hash!;
        ReleaseSpec spec = new() { IsEip658Enabled = true, ValidateReceipts = validateReceipts };
        _specProvider = new TestSpecProvider(spec);

        TxReceipt[] canonicalReceipts =
        [
            new TxReceipt { TxHash = block.Transactions[0].Hash, StatusCode = StatusCode.Success, GasUsed = 21_000, GasUsedTotal = 21_000, Logs = [] },
            new TxReceipt { TxHash = txHash, StatusCode = StatusCode.Success, GasUsed = 21_000, GasUsedTotal = 42_000, Logs = [] }
        ];
        ReceiptMessageDecoder skipStateDecoder = new(skipStateAndStatus: true);
        block.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(spec, canonicalReceipts, skipStateDecoder);

        TxReceipt[] storedReceipts = storedMatchesRoot
            ? canonicalReceipts
            : [new TxReceipt(canonicalReceipts[0]) { GasUsedTotal = 1 }, new TxReceipt(canonicalReceipts[1]) { GasUsedTotal = 2 }];

        ITracer tracer = Substitute.For<ITracer>();
        tracer.TraceReceipts(Arg.Is<Block>(candidate => candidate.Hash == block.Hash)).Returns(canonicalReceipts);
        IDisposable scopeCloser = Substitute.For<IDisposable>();
        IOverridableEnv<ITracer> tracerEnv = Substitute.For<IOverridableEnv<ITracer>>();
        tracerEnv.TryBuildAndOverrideAtTarget(null!, null, null, out _).ReturnsForAnyArgs(call =>
        {
            call[3] = new Scope<ITracer>(tracer, scopeCloser);
            return true;
        });
        ArrangeReceiptFinder(block, txHash, storedReceipts, tracerEnv);

        ResultWrapper<ReceiptWithProof?> result = _proofRpcModule.proof_getTransactionReceipt(txHash, false);

        if (!validateReceipts)
        {
            if (storedMatchesRoot)
            {
                tracerEnv.DidNotReceiveWithAnyArgs().TryBuildAndOverrideAtTarget(null!, null, null, out _);
            }
            else
            {
                tracer.Received(1).TraceReceipts(Arg.Is<Block>(candidate => candidate.Hash == block.Hash));
            }

            Assert.That(result.Data, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
                Assert.That(Keccak.Compute(result.Data.ReceiptProof[0]), Is.EqualTo(block.Header.ReceiptsRoot));
                Assert.That(result.Data.ReceiptProof, Is.EqualTo(ReceiptTrie.CalculateReceiptProofs(spec, canonicalReceipts, txIndex, skipStateDecoder)));
                Assert.That(result.Data.Receipt.CumulativeGasUsed, Is.EqualTo(canonicalReceipts[txIndex].GasUsedTotal));
            }
        }
        else
        {
            tracer.Received(1).TraceReceipts(Arg.Is<Block>(candidate => candidate.Hash == block.Hash));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
                Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
            }
        }
    }

    /// <remarks>
    /// Runs the real tracer environment when stored receipts do not match <c>receiptsRoot</c>. Without the parent check,
    /// an unknown parent retraces over empty state and fails on the first transaction with "insufficient funds", and a
    /// pruned one with a missing trie node.
    /// </remarks>
    [Test]
    public void When_parent_state_is_unavailable_transaction_receipt_fails_with_resource_unavailable(
        [Values] bool parentHeaderKnown,
        [Values] bool countMismatch)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[0].Hash!;
        TxReceipt[] stored = _receiptStorage.Get(block);
        TxReceipt[] mismatched = countMismatch
            ? [stored[0]]
            : [new TxReceipt(stored[0]) { GasUsedTotal = 1 }, new TxReceipt(stored[1]) { GasUsedTotal = 2 }];

        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        receiptFinder.FindBlockHash(txHash).Returns(block.Hash);
        receiptFinder.Get(Arg.Any<Block>()).Returns(mismatched);
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        // A known parent whose state root the node no longer holds, or no parent at all. The header must carry the
        // block's own parent hash, or the "known" case would resolve to nothing and repeat the unknown one.
        _stateHeaderProvider.Parent = parentHeaderKnown
            ? Build.A.BlockHeader.WithNumber(0).WithHash(block.ParentHash!).WithStateRoot(TestItem.KeccakH).TestObject
            : null;
        RebuildContainerWith(receiptFinder, blockFinder: blockFinder);

        ResultWrapper<ReceiptWithProof?> result = _proofRpcModule.proof_getTransactionReceipt(txHash, false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
        }
    }

    /// <summary>
    /// A transaction <c>proof_getTransactionReceipt</c> cannot serve, either because its block cannot be resolved at
    /// all, or because a resolved block and receipt set cannot serve it.
    /// </summary>
    /// <remarks>
    /// Only the first and last also stop <c>proof_getTransactionByHash</c>: the receipt-set scenarios leave the
    /// transaction in the resolved block, which is all its proof needs.
    /// </remarks>
    public enum NotServableScenario
    {
        /// <summary>The receipt store's recorded block hash for this tx no longer resolves to any block the
        /// block finder holds — <c>SearchForBlock</c> fails with <see cref="BlockFinderExtensions.HeaderNotFound"/>.</summary>
        HeaderNotFound,

        /// <summary>The resolved block has no receipts at all, as on a node that does not regenerate them.</summary>
        ReceiptsPruned,

        /// <summary>The resolved block's receipts are neither stored nor reproducible, for which the wired
        /// <c>RegeneratingReceiptFinder</c> throws rather than returning an empty set.</summary>
        ReceiptsUnreproducible,

        /// <summary>The resolved block's receipts are for other transactions — what a compact transaction index
        /// leaves behind once a reorg re-resolves the stored block number to a different canonical block.</summary>
        MismatchedReceiptSet,

        /// <summary>The resolved block does not carry the requested transaction at all, so it has no position in it
        /// to prove, even though a receipt claiming that hash is present.</summary>
        TransactionAbsentFromResolvedBlock
    }

    /// <summary>
    /// A receipt whose stored <c>Index</c> disagrees with the requested transaction's position in the resolved block.
    /// </summary>
    /// <remarks>
    /// Reachable: <c>ReceiptsRecovery.TryRecover</c> leaves a stored <c>Index</c> intact unless the set matches the
    /// block's transaction count and some receipt is missing a recoverable field.
    /// </remarks>
    public enum StaleReceiptIndexScenario
    {
        /// <summary>The stored <c>Index</c> falls past the end of the block's transaction list.</summary>
        BeyondBlockTransactions,

        /// <summary>The stored <c>Index</c> falls inside the block's transaction list, but on a different transaction.</summary>
        PointsToDifferentTransaction
    }

    private Hash256 ArrangeNotServable(NotServableScenario scenario, IOverridableEnv<ITracer>? tracerEnv = null)
    {
        if (scenario is NotServableScenario.HeaderNotFound)
        {
            return ArrangeHeaderNotFound(tracerEnv);
        }

        Block block = _blockTree.FindBlock(1)!;
        if (scenario is NotServableScenario.ReceiptsUnreproducible)
        {
            Hash256 unreproducibleTxHash = block.Transactions[0].Hash!;
            IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
            receiptFinder.FindBlockHash(unreproducibleTxHash).Returns(block.Hash);
            receiptFinder.Get(Arg.Any<Block>()).Throws(new ResourceNotFoundException("receipts neither stored nor reproducible"));
            RebuildContainerWith(receiptFinder, tracerEnv);
            return unreproducibleTxHash;
        }

        Hash256 txHash = scenario is NotServableScenario.TransactionAbsentFromResolvedBlock
            ? TestItem.KeccakA
            : block.Transactions[0].Hash!;
        TxReceipt[] receipts = scenario switch
        {
            NotServableScenario.ReceiptsPruned => [],
            NotServableScenario.MismatchedReceiptSet => [new TxReceipt { TxHash = TestItem.KeccakH, Index = 0 }],
            NotServableScenario.TransactionAbsentFromResolvedBlock => [new TxReceipt { TxHash = txHash, Index = 0 }],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        ArrangeReceiptFinder(block, txHash, receipts, tracerEnv);

        return txHash;
    }

    /// <remarks>
    /// Points the receipt store at a block hash the (real) block tree does not know, reproducing
    /// <c>SearchForBlock</c>'s <see cref="BlockFinderExtensions.HeaderNotFound"/> path.
    /// </remarks>
    private Hash256 ArrangeHeaderNotFound(IOverridableEnv<ITracer>? tracerEnv)
    {
        Hash256 txHash = TestItem.KeccakB;
        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        receiptFinder.FindBlockHash(txHash).Returns(TestItem.KeccakC);
        RebuildContainerWith(receiptFinder, tracerEnv);

        return txHash;
    }

    /// <remarks>
    /// Reproduces <c>SearchForBlock</c>'s <see cref="ErrorCodes.PrunedHistoryUnavailable"/> path: the resolved
    /// block's header is known but its body has been pruned below the served floor. The real test chain has no
    /// pruned blocks, so the block finder is substituted directly rather than the block tree.
    /// </remarks>
    private Hash256 ArrangePrunedBlock()
    {
        Hash256 txHash = TestItem.KeccakD;
        Hash256 blockHash = TestItem.KeccakE;
        BlockHeader prunedHeader = Build.A.BlockHeader.WithNumber(1).TestObject;

        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        receiptFinder.FindBlockHash(txHash).Returns(blockHash);

        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.Head.Returns(Build.A.Block.WithNumber(prunedHeader.Number + 1).TestObject);
        // The block-hash overload is a default interface member; stubbing it directly (rather than the
        // Hash256 overload it would otherwise delegate to) is what NSubstitute actually intercepts.
        blockFinder.FindHeader(Arg.Any<BlockParameter>()).Returns(prunedHeader);
        blockFinder.LowestServedBlock.Returns(prunedHeader.Number + 1);

        RebuildContainerWith(receiptFinder, blockFinder: blockFinder);

        return txHash;
    }

    /// <remarks>
    /// The substituted set is wider than the block and carries logs and block coordinates the block never emitted, so
    /// the stored-receipt fast path rejects it and falls back to the block's retrace, whose empty log set and resolved
    /// block coordinates must govern the served receipt rather than the unverified stored array.
    /// </remarks>
    private void ArrangeStaleReceiptIndex(StaleReceiptIndexScenario scenario)
    {
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[StaleReceiptIndexTxIndex].Hash!;

        const int logsOnDroppedTransaction = 5;

        int staleIndex = scenario switch
        {
            StaleReceiptIndexScenario.BeyondBlockTransactions => block.Transactions.Length,
            StaleReceiptIndexScenario.PointsToDifferentTransaction => 0,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        // A blob left by a block that began with a transaction this one no longer contains: that receipt leads,
        // so every receipt behind it sits one array position and one stored Index past where its transaction is,
        // except the requested receipt, whose stored Index the scenario sets.
        TxReceipt[] receipts =
        [
            ReceiptWithLogs(TestItem.KeccakF, 0, logsOnDroppedTransaction),
            ReceiptWithLogs(block.Transactions[0].Hash!, 1, StaleReceiptIndexLogsBefore),
            ReceiptWithLogs(txHash, staleIndex, StaleReceiptIndexLogsOnRequested)
        ];

        ArrangeReceiptFinder(block, txHash, receipts);
    }

    private static LogEntry[] CreateLogs(int logCount)
    {
        LogEntry[] logs = new LogEntry[logCount];
        for (int i = 0; i < logCount; i++)
        {
            logs[i] = Build.A.LogEntry.TestObject;
        }

        return logs;
    }

    private static TxReceipt ReceiptWithLogs(Hash256 txHash, int index, int logCount)
    {
        LogEntry[] logs = CreateLogs(logCount);

        // Block coordinates of another block, as a stale blob would carry.
        return new TxReceipt { TxHash = txHash, Index = index, Logs = logs, Bloom = new Bloom(logs), BlockHash = TestItem.KeccakH, BlockNumber = 5 };
    }

    public enum ProofMethod
    {
        TransactionByHash,
        TransactionReceipt
    }

    private IResultWrapper Invoke(ProofMethod method, Hash256 txHash, bool includeHeader) => method switch
    {
        ProofMethod.TransactionByHash => _proofRpcModule.proof_getTransactionByHash(txHash, includeHeader),
        ProofMethod.TransactionReceipt => _proofRpcModule.proof_getTransactionReceipt(txHash, includeHeader),
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };

    private static string MethodName(ProofMethod method) => method switch
    {
        ProofMethod.TransactionByHash => nameof(IProofRpcModule.proof_getTransactionByHash),
        ProofMethod.TransactionReceipt => nameof(IProofRpcModule.proof_getTransactionReceipt),
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };

    private void ArrangeReceiptFinder(Block block, Hash256 txHash, TxReceipt[] receipts, IOverridableEnv<ITracer>? tracerEnv = null)
    {
        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        receiptFinder.FindBlockHash(txHash).Returns(block.Hash);
        receiptFinder.Get(Arg.Any<Block>()).Returns(receipts);
        RebuildContainerWith(receiptFinder, tracerEnv);
    }

    // The world state manager is a trie one, so the configured backend must be trie as well.
    private static ConfigProvider CreateTrieConfigProvider() => new(new FlatDbConfig { Enabled = false });

    /// <remarks>
    /// Swaps in a substituted <see cref="IReceiptFinder"/> while keeping the real block tree, so
    /// <c>FindBlockHash</c> and <c>Get(block)</c> can be driven independently — used to reproduce a
    /// resolved block whose receipt set doesn't contain the tx. A supplied <paramref name="tracerEnv"/>
    /// replaces the environment the receipt method traces the block in, and a supplied
    /// <paramref name="blockFinder"/> replaces the block tree's own <c>SearchForBlock</c> resolution —
    /// used to reproduce a search failure (e.g. pruned history) the real, fully-populated test chain
    /// cannot otherwise produce.
    /// </remarks>
    private void RebuildContainerWith(IReceiptFinder receiptFinder, IOverridableEnv<ITracer>? tracerEnv = null, IBlockFinder? blockFinder = null)
    {
        _container.Dispose();
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule(CreateTrieConfigProvider()))
            .AddSingleton<ISpecProvider>(_specProvider)
            .AddSingleton<IBlockTree>(_blockTree)
            .AddSingleton<IReceiptFinder>(receiptFinder)
            .AddSingleton<IDbProvider>(DbProvider)
            .AddSingleton<IHeaderFinder>(_headerFinder)
            .AddSingleton<IReceiptStorage>(_receiptStorage)
            .AddSingleton<IWorldStateManager>(_worldStateManager);

        if (tracerEnv is not null)
        {
            builder.AddSingleton<IOverridableEnv<ITracer>>(tracerEnv);
        }

        if (blockFinder is not null)
        {
            builder.AddSingleton<IBlockFinder>(blockFinder);
        }

        _container = builder.Build();
        _proofRpcModule = _container.Resolve<IRpcModuleFactory<IProofRpcModule>>().Create();
    }

    [TestCase]
    public async Task On_incorrect_params_returns_correct_error_code()
    {
        Hash256 txHash = TestItem.KeccakH;

        // missing with header
        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash);
        Assert.That(response.Contains($"{ErrorCodes.InvalidParams}"), Is.True, "missing");

        // too many
        response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash, true, false);
        Assert.That(response.Contains($"{ErrorCodes.InvalidParams}"), Is.True, "too many");

        // missing with header
        response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionByHash", txHash);
        Assert.That(response.Contains($"{ErrorCodes.InvalidParams}"), Is.True, "missing");

        // too many
        response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionByHash", txHash, true, false);
        Assert.That(response.Contains($"{ErrorCodes.InvalidParams}"), Is.True, "too many");

        // all wrong
        response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_call", txHash);
        Assert.That(response.Contains($"{ErrorCodes.InvalidParams}"), Is.True, "missing");
    }

    [TestCase(true, "{\"jsonrpc\":\"2.0\",\"result\":{\"receipt\":{\"transactionHash\":\"0x9d335cdd632432bc4181dabfc07b9a614f1fcf9f0d2c0c1340e35a403875fdb1\",\"transactionIndex\":\"0x0\",\"blockHash\":\"0xda4b917515655b1aabcc9b01125df34a76c6ebb3e7e2f2b060d4daa70d9f813d\",\"blockNumber\":\"0x1\",\"cumulativeGasUsed\":\"0x0\",\"gasUsed\":\"0x0\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x0000000000000000000000000000000000000000\",\"contractAddress\":null,\"logs\":[],\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x0\",\"type\":\"0x0\"},\"txProof\":[\"0xf851a06117a58d8edcda760c88d4bddab0071e70676d4ff1593954cb01a66fad5fd2de80808080808080a0850e08970f6beee9bd3687c74e591429cf6f65d5faf9db298ddc627ac4a26a1b8080808080808080\",\"0xf86530b862f860800182a41094000000000000000000000000000000000000000001818026a0e4830571029d291f22478cbb60a04115f783fb687f9c3a98bf9d4a008f909817a010f0f7a1c274747616522ea29771cb026bf153362227563e2657d25fa57816bd\"],\"receiptProof\":[\"0xf851a0213320528b4b7a3aa33cbfa2743ca6f283acafb9aed6ff6a361733b44638c06d80808080808080a0357ae583b7567c56529c20ab3542313db4fcd58db87fb19f6b4b32c804a59e618080808080808080\",\"0xf9010d30b90109f901068080b9010000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000c0\"],\"blockHeader\":\"0xf901f9a0a3e31eb259593976b3717142a5a9e90637f614d33e2ad13f01134ea00c24ca5aa01dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347940000000000000000000000000000000000000000a056e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421a009e11c477e0a0dfdfe036492b9bce7131991eb23bcf9575f9bff1e4016f90447a0e1b1585a222beceb3887dc6701802facccf186c2d0f6aa69e26ae0c431fc2b5db9010000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000830f424001833d090080830f424183010203a02ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e28800000000000003e8\"},\"id\":67}")]
    [TestCase(false, "{\"jsonrpc\":\"2.0\",\"result\":{\"receipt\":{\"transactionHash\":\"0x9d335cdd632432bc4181dabfc07b9a614f1fcf9f0d2c0c1340e35a403875fdb1\",\"transactionIndex\":\"0x0\",\"blockHash\":\"0xda4b917515655b1aabcc9b01125df34a76c6ebb3e7e2f2b060d4daa70d9f813d\",\"blockNumber\":\"0x1\",\"cumulativeGasUsed\":\"0x0\",\"gasUsed\":\"0x0\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x0000000000000000000000000000000000000000\",\"contractAddress\":null,\"logs\":[],\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x0\",\"type\":\"0x0\"},\"txProof\":[\"0xf851a06117a58d8edcda760c88d4bddab0071e70676d4ff1593954cb01a66fad5fd2de80808080808080a0850e08970f6beee9bd3687c74e591429cf6f65d5faf9db298ddc627ac4a26a1b8080808080808080\",\"0xf86530b862f860800182a41094000000000000000000000000000000000000000001818026a0e4830571029d291f22478cbb60a04115f783fb687f9c3a98bf9d4a008f909817a010f0f7a1c274747616522ea29771cb026bf153362227563e2657d25fa57816bd\"],\"receiptProof\":[\"0xf851a0213320528b4b7a3aa33cbfa2743ca6f283acafb9aed6ff6a361733b44638c06d80808080808080a0357ae583b7567c56529c20ab3542313db4fcd58db87fb19f6b4b32c804a59e618080808080808080\",\"0xf9010d30b90109f901068080b9010000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000c0\"]},\"id\":67}")]
    public async Task Can_get_receipt(bool withHeader, string expectedResult)
    {
        Hash256 txHash = _blockTree.FindBlock(1)!.Transactions[0].Hash!;
        ReceiptWithProof receiptWithProof = _proofRpcModule.proof_getTransactionReceipt(txHash, withHeader).Data!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptWithProof.Receipt, Is.Not.Null);
            Assert.That(receiptWithProof.ReceiptProof.Length, Is.EqualTo(2));
            Assert.That(Keccak.Compute(receiptWithProof.ReceiptProof[0]), Is.EqualTo(_blockTree.FindBlock(1)!.Header.ReceiptsRoot),
                "the receipt proof proves against the block's receipts root");
            Assert.That(Keccak.Compute(receiptWithProof.TxProof[0]), Is.EqualTo(_blockTree.FindBlock(1)!.Header.TxRoot),
                "the transaction proof proves against the block's transactions root");

            Assert.That(receiptWithProof.BlockHeader, withHeader ? Is.Not.Null : Is.Null);
        }

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash, withHeader);
        Assert.That(response, Is.EqualTo(expectedResult));
    }

    [TestCase(true, "{\"jsonrpc\":\"2.0\",\"result\":{\"receipt\":{\"transactionHash\":\"0x4901390ae91e8a4286f7ae9053440c48eb5c2bca11ca83439f0088a4af90ceb8\",\"transactionIndex\":\"0x1\",\"blockHash\":\"0xda4b917515655b1aabcc9b01125df34a76c6ebb3e7e2f2b060d4daa70d9f813d\",\"blockNumber\":\"0x1\",\"cumulativeGasUsed\":\"0x7d0\",\"gasUsed\":\"0x3e8\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0x475674cb523a0a2736b7f7534390288fce16982c\",\"to\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"contractAddress\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"logs\":[{\"removed\":false,\"logIndex\":\"0x2\",\"transactionIndex\":\"0x1\",\"transactionHash\":\"0x4901390ae91e8a4286f7ae9053440c48eb5c2bca11ca83439f0088a4af90ceb8\",\"blockHash\":\"0xda4b917515655b1aabcc9b01125df34a76c6ebb3e7e2f2b060d4daa70d9f813d\",\"blockNumber\":\"0x1\",\"blockTimestamp\":\"0xf4241\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]},{\"removed\":false,\"logIndex\":\"0x3\",\"transactionIndex\":\"0x1\",\"transactionHash\":\"0x4901390ae91e8a4286f7ae9053440c48eb5c2bca11ca83439f0088a4af90ceb8\",\"blockHash\":\"0xda4b917515655b1aabcc9b01125df34a76c6ebb3e7e2f2b060d4daa70d9f813d\",\"blockNumber\":\"0x1\",\"blockTimestamp\":\"0xf4241\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]}],\"logsBloom\":\"0x00000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x0\",\"type\":\"0x0\"},\"txProof\":[\"0xf851a06117a58d8edcda760c88d4bddab0071e70676d4ff1593954cb01a66fad5fd2de80808080808080a0850e08970f6beee9bd3687c74e591429cf6f65d5faf9db298ddc627ac4a26a1b8080808080808080\",\"0xf86431b861f85f800182a410940000000000000000000000000000000000000000020126a0872929cb57ab6d88d0004a60f00df3dd9e0755860549aea25e559bce3d4a66dba01c06266ee2085ae815c258dd9dbb601bfc08c35c13b7cc9cd4ed88a16c3eb3f0\"],\"receiptProof\":[\"0xf851a01b702acd07d7c8739178ef15ec7da89c0b6dc076e54d313021e58258fd414ce080808080808080a0125adecfbfdd983b13cdf033f84c5464cab1c8ffbe39868972bd9cac09a1cf198080808080808080\",\"0xf9018431b90180f9017d808207d0b9010000000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000f874f838940000000000000000000000000000000000000000e1a0000000000000000000000000000000000000000000000000000000000000000080f838940000000000000000000000000000000000000000e1a0000000000000000000000000000000000000000000000000000000000000000080\"],\"blockHeader\":\"0xf901f9a0a3e31eb259593976b3717142a5a9e90637f614d33e2ad13f01134ea00c24ca5aa01dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347940000000000000000000000000000000000000000a056e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421a009e11c477e0a0dfdfe036492b9bce7131991eb23bcf9575f9bff1e4016f90447a0b7890872f200749927f86b2c40864f11e05bfbf67f633ddac3a300a9235135d0b9010000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000830f424001833d090080830f424183010203a02ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e28800000000000003e8\"},\"id\":67}")]
    [TestCase(false, "{\"jsonrpc\":\"2.0\",\"result\":{\"receipt\":{\"transactionHash\":\"0x4901390ae91e8a4286f7ae9053440c48eb5c2bca11ca83439f0088a4af90ceb8\",\"transactionIndex\":\"0x1\",\"blockHash\":\"0xda4b917515655b1aabcc9b01125df34a76c6ebb3e7e2f2b060d4daa70d9f813d\",\"blockNumber\":\"0x1\",\"cumulativeGasUsed\":\"0x7d0\",\"gasUsed\":\"0x3e8\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0x475674cb523a0a2736b7f7534390288fce16982c\",\"to\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"contractAddress\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"logs\":[{\"removed\":false,\"logIndex\":\"0x2\",\"transactionIndex\":\"0x1\",\"transactionHash\":\"0x4901390ae91e8a4286f7ae9053440c48eb5c2bca11ca83439f0088a4af90ceb8\",\"blockHash\":\"0xda4b917515655b1aabcc9b01125df34a76c6ebb3e7e2f2b060d4daa70d9f813d\",\"blockNumber\":\"0x1\",\"blockTimestamp\":\"0xf4241\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]},{\"removed\":false,\"logIndex\":\"0x3\",\"transactionIndex\":\"0x1\",\"transactionHash\":\"0x4901390ae91e8a4286f7ae9053440c48eb5c2bca11ca83439f0088a4af90ceb8\",\"blockHash\":\"0xda4b917515655b1aabcc9b01125df34a76c6ebb3e7e2f2b060d4daa70d9f813d\",\"blockNumber\":\"0x1\",\"blockTimestamp\":\"0xf4241\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]}],\"logsBloom\":\"0x00000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x0\",\"type\":\"0x0\"},\"txProof\":[\"0xf851a06117a58d8edcda760c88d4bddab0071e70676d4ff1593954cb01a66fad5fd2de80808080808080a0850e08970f6beee9bd3687c74e591429cf6f65d5faf9db298ddc627ac4a26a1b8080808080808080\",\"0xf86431b861f85f800182a410940000000000000000000000000000000000000000020126a0872929cb57ab6d88d0004a60f00df3dd9e0755860549aea25e559bce3d4a66dba01c06266ee2085ae815c258dd9dbb601bfc08c35c13b7cc9cd4ed88a16c3eb3f0\"],\"receiptProof\":[\"0xf851a01b702acd07d7c8739178ef15ec7da89c0b6dc076e54d313021e58258fd414ce080808080808080a0125adecfbfdd983b13cdf033f84c5464cab1c8ffbe39868972bd9cac09a1cf198080808080808080\",\"0xf9018431b90180f9017d808207d0b9010000000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000f874f838940000000000000000000000000000000000000000e1a0000000000000000000000000000000000000000000000000000000000000000080f838940000000000000000000000000000000000000000e1a0000000000000000000000000000000000000000000000000000000000000000080\"]},\"id\":67}")]
    public async Task Get_receipt_when_block_has_few_receipts(bool withHeader, string expectedResult)
    {
        IReceiptFinder _receiptFinder = Substitute.For<IReceiptFinder>();
        LogEntry[] logEntries = new[] { Build.A.LogEntry.TestObject, Build.A.LogEntry.TestObject };

        TxReceipt receipt1 = new()
        {
            Bloom = new Bloom(logEntries),
            Index = 0,
            Recipient = TestItem.AddressA,
            Sender = TestItem.AddressB,
            BlockHash = _blockTree.FindBlock(1)!.Hash,
            BlockNumber = 1,
            ContractAddress = TestItem.AddressC,
            GasUsed = 1000,
            TxHash = _blockTree.FindBlock(1)!.Transactions[0].Hash,
            StatusCode = 0,
            GasUsedTotal = 2000,
            Logs = logEntries
        };

        TxReceipt receipt2 = new()
        {
            Bloom = new Bloom(logEntries),
            Index = 1,
            Recipient = TestItem.AddressC,
            Sender = TestItem.AddressD,
            BlockHash = _blockTree.FindBlock(1)!.Hash,
            BlockNumber = 1,
            ContractAddress = TestItem.AddressC,
            GasUsed = 1000,
            TxHash = _blockTree.FindBlock(1)!.Transactions[1].Hash,
            StatusCode = 0,
            GasUsedTotal = 2000,
            Logs = logEntries
        };
        Block block = _blockTree.FindBlock(1)!;
        Hash256 txHash = block.Transactions[1].Hash!;
        TxReceipt[] receipts = { receipt1, receipt2 };
        block.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(London.Instance, receipts, Rlp.GetDecoderOrThrow<TxReceipt>(RlpDecoderKey.Trie));
        _receiptFinder.Get(Arg.Any<Block>()).Returns(receipts);
        _receiptFinder.Get(Arg.Any<Hash256>()).Returns(receipts);
        _receiptFinder.FindBlockHash(Arg.Any<Hash256>()).Returns(block.Hash);

        RebuildContainerWith(_receiptFinder);
        ReceiptWithProof receiptWithProof = _proofRpcModule.proof_getTransactionReceipt(txHash, withHeader).Data!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Keccak.Compute(receiptWithProof.ReceiptProof[0]), Is.EqualTo(block.Header.ReceiptsRoot),
                "the receipt proof proves against the block's receipts root");
            // The proof must encode the transaction as the block holds it: only then does it prove against the block's
            // transactions root.
            Assert.That(Keccak.Compute(receiptWithProof.TxProof[0]), Is.EqualTo(block.Header.TxRoot),
                "the transaction proof proves against the block's transactions root");
            Assert.That(receiptWithProof.BlockHeader, withHeader ? Is.Not.Null : Is.Null);
        }

        string response = await RpcTest.TestSerializedRequest(_proofRpcModule, "proof_getTransactionReceipt", txHash, withHeader);
        Assert.That(response, Is.EqualTo(expectedResult));
    }

}
