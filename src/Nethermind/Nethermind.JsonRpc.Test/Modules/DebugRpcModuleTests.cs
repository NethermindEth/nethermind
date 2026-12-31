// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Synchronization;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.History;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules;

[Parallelizable(ParallelScope.Self)]
public partial class DebugRpcModuleTests
{
    private static IEnumerable<TestCaseData> TransactionIndexingCases()
    {
        foreach (string scenario in new[]
        {
            "unfinished", "not-started", "completed", "no-fast-sync", "no-download", "no-pivot", "no-index",
            "horizon-next", "horizon-boundary", "horizon-below", "pivot-outside-horizon", "barrier",
            "uninitialized-completed-receipts", "uninitialized-completed-bodies", "uninitialized-unfinished",
            "uninitialized-completed-history", "uninitialized-unfinished-history"
        })
            foreach (bool stream in new[] { false, true })
                yield return new TestCaseData(scenario, stream);
    }

    [TestCaseSource(nameof(TransactionIndexingCases))]
    public async Task Debug_traceTransaction_indexing_miss(string scenario, bool stream)
    {
        List<Transaction> executed = [];
        bool history = scenario is "uninitialized-completed-history" or "uninitialized-unfinished-history";
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new ReceiptSyncRpcBlockchain { SealEngineType = SealEngineType.NethDev })
            .WithFlatDb(false)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = stream })
            .WithReceiptConfig(new ReceiptConfig { TxLookupLimit = 0 })
            .Build(builder =>
            {
                builder.AddDecorator<ITransactionProcessorAdapter>((_, inner) => new ExecutedTransactionsAdapter(inner, executed));
                if (history)
                {
                    ReleaseSpec spec = Berlin.Instance.Clone();
                    spec.MinHistoryRetentionEpochs = 0;
                    builder.AddSingleton<ISpecProvider>(new TestSpecProvider(spec));
                    builder.AddSingleton<IHistoryConfig>(new HistoryConfig { Pruning = PruningModes.Rolling, RetentionEpochs = 0 });
                }
            });
        if (history)
            for (int i = 0; i < 40; i++) await chain.AddBlock();
        await chain.AddBlock();
        await chain.AddBlock();
        ulong head = chain.BlockTree.Head!.Number;
        Assert.That(head, Is.GreaterThan(2UL));
        ISyncConfig syncConfig = chain.Container.Resolve<ISyncConfig>();
        IReceiptConfig receiptConfig = chain.Container.Resolve<IReceiptConfig>();
        ISyncPointers pointers = chain.Container.Resolve<ISyncPointers>();
        IBarrierSyncFeed<ReceiptsSyncBatch> feed = chain.Container.Resolve<IBarrierSyncFeed<ReceiptsSyncBatch>>();
        Assert.That(feed, Is.TypeOf<ReceiptsSyncFeed>(), "use the production receipt feed, not a readiness substitute");
        chain.BlockTree.SyncPivot = (head, chain.BlockTree.Head.Hash!);
        pointers.LowestInsertedReceiptBlockNumber = head;
        switch (scenario)
        {
            case "not-started": pointers.LowestInsertedReceiptBlockNumber = null; break;
            case "completed": pointers.LowestInsertedReceiptBlockNumber = 1; break;
            case "no-fast-sync": syncConfig.FastSync = false; break;
            case "no-download": syncConfig.DownloadReceiptsInFastSync = false; break;
            case "no-pivot": chain.BlockTree.SyncPivot = (0, Keccak.Zero); break;
            case "no-index": receiptConfig.TxLookupLimit = ulong.MaxValue; break;
            case "horizon-next": receiptConfig.TxLookupLimit = 2; break;
            case "horizon-boundary": receiptConfig.TxLookupLimit = 1; break;
            case "horizon-below": receiptConfig.TxLookupLimit = 1; pointers.LowestInsertedReceiptBlockNumber = head - 1; break;
            case "pivot-outside-horizon":
                receiptConfig.TxLookupLimit = 1;
                chain.BlockTree.SyncPivot = (head - 1, chain.BlockTree.Head.ParentHash!);
                pointers.LowestInsertedReceiptBlockNumber = null;
                break;
            case "barrier": syncConfig.AncientReceiptsBarrier = head; break;
            case "uninitialized-completed-receipts": syncConfig.AncientReceiptsBarrier = head; break;
            case "uninitialized-completed-bodies": syncConfig.AncientBodiesBarrier = head; break;
            case "uninitialized-unfinished": syncConfig.AncientReceiptsBarrier = head - 2; break;
            case "uninitialized-completed-history": pointers.LowestInsertedReceiptBlockNumber = head - 32; break;
            case "uninitialized-unfinished-history": pointers.LowestInsertedReceiptBlockNumber = head - 31; break;
        }
        if (history)
            Assert.That(chain.Container.Resolve<IHistoryPruner>().CutoffBlockNumber, Is.EqualTo(head - 32));
        if (!scenario.StartsWith("uninitialized-", StringComparison.Ordinal))
            feed.InitializeFeed();
        executed.Clear();

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceTransaction", TestItem.KeccakA.ToString());
        JToken json = JToken.Parse(response);
        bool indexing = scenario is "unfinished" or "not-started" or "horizon-next" or "horizon-boundary" or "uninitialized-unfinished" or "uninitialized-unfinished-history";
        string message = indexing ? "transaction indexing is in progress" : "transaction not found";
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(-32000), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo(message), response);
            Assert.That((string?)json["error"]?["data"], Is.EqualTo(indexing ? message : null), response);
            Assert.That(json["result"], Is.Null, response);
            Assert.That(executed, Is.Empty, "lookup failure must not execute a trace, including a deferred streaming trace");
        }
    }

    [Test]
    public async Task Debug_traceTransaction_indexing_inflight_retained_boundary([Values] bool stream)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new ReceiptSyncRpcBlockchain { SealEngineType = SealEngineType.NethDev })
            .WithFlatDb(false)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = stream })
            .WithReceiptConfig(new ReceiptConfig { TxLookupLimit = 1 })
            .Build();
        Block block = chain.BlockTree.Head!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Number, Is.GreaterThan(1UL));
            Assert.That(block.Transactions, Is.Not.Empty);
        }
        TxReceipt[] receipts = chain.ReceiptStorage.Get(block);
        chain.ReceiptStorage.RemoveReceipts(block);
        Hash256 transactionHash = block.Transactions[0].Hash!;
        Assert.That(chain.ReceiptStorage.FindBlockHash(transactionHash), Is.Null);

        chain.BlockTree.SyncPivot = (block.Number, block.Hash!);
        ISyncPointers pointers = chain.Container.Resolve<ISyncPointers>();
        pointers.LowestInsertedReceiptBlockNumber = null;
        ReceiptsSyncFeed feed = (ReceiptsSyncFeed)chain.Container.Resolve<IBarrierSyncFeed<ReceiptsSyncBatch>>();
        feed.InitializeFeed();
        using ReceiptsSyncBatch? batch = await feed.PrepareRequest();
        Assert.That(batch, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pointers.LowestInsertedReceiptBlockNumber, Is.EqualTo(block.Number));
            Assert.That(batch!.Infos[0]!.BlockNumber, Is.EqualTo(block.Number));
        }

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceTransaction", transactionHash.ToString());
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(-32000), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo("transaction indexing is in progress"), response);
            Assert.That((string?)json["error"]?["data"], Is.EqualTo("transaction indexing is in progress"), response);
            Assert.That(json["result"], Is.Null, response);
        }

        batch!.Response = new ArrayPoolList<TxReceipt[]?>(1) { receipts };
        SyncResponseHandlingResult handlingResult = feed.HandleResponse(batch);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handlingResult, Is.EqualTo(SyncResponseHandlingResult.OK));
            Assert.That(chain.ReceiptStorage.FindBlockHash(transactionHash), Is.EqualTo(block.Hash));
        }
        response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceTransaction", transactionHash.ToString());
        json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((long?)json["result"]?["gas"], Is.GreaterThan(0), response);
            Assert.That((bool?)json["result"]?["failed"], Is.False, response);
            Assert.That(json["result"]?["structLogs"], Is.TypeOf<JArray>(), response);
        }
    }

    [Test]
    public async Task Debug_traceTransaction_indexing_preserves_available_traces(
        [Values("debug_traceTransaction", "debug_traceBlockByNumber", "debug_traceBlockByHash", "debug_traceTransactionByBlockhashAndIndex")] string method,
        [Values] bool stream)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new ReceiptSyncRpcBlockchain { SealEngineType = SealEngineType.NethDev })
            .WithFlatDb(false)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = stream }).Build();
        Block block = chain.BlockTree.Head!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Number, Is.GreaterThan(1UL), "the pivot must be above the receipt barrier");
            Assert.That(block.Transactions, Is.Not.Empty);
        }
        chain.BlockTree.SyncPivot = (block.Number, block.Hash!);
        ISyncPointers pointers = chain.Container.Resolve<ISyncPointers>();
        pointers.LowestInsertedReceiptBlockNumber = 1;
        IBarrierSyncFeed<ReceiptsSyncBatch> feed = chain.Container.Resolve<IBarrierSyncFeed<ReceiptsSyncBatch>>();
        feed.InitializeFeed();
        ISyncProgressResolver progress = chain.Container.Resolve<ISyncProgressResolver>();
        Assert.That(progress.IsFastBlocksReceiptsFinished(), Is.True);

        object[] parameters = method switch
        {
            "debug_traceTransaction" => [block.Transactions[0].Hash!.ToString()],
            "debug_traceBlockByNumber" => [block.Number.ToHexString(true)],
            "debug_traceTransactionByBlockhashAndIndex" => [block.Hash!.ToString(), 0, new { }],
            _ => [block.Hash!.ToString()]
        };
        string baselineResponse = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, parameters);
        JToken baseline = JToken.Parse(baselineResponse);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseline["error"], Is.Null, baselineResponse);
            Assert.That(baseline["result"], Is.Not.Null, baselineResponse);
        }
        JToken expected = baseline["result"]!;
        bool blockTrace = method is "debug_traceBlockByNumber" or "debug_traceBlockByHash";
        if (blockTrace)
        {
            Assert.That(expected, Is.TypeOf<JArray>().And.Property(nameof(JArray.Count)).EqualTo(block.Transactions.Length), baselineResponse);
        }
        for (int i = 0; i < (blockTrace ? block.Transactions.Length : 1); i++)
        {
            JToken trace = blockTrace ? expected[i]!["result"]! : expected;
            Assert.That(trace, Is.Not.Null, baselineResponse);
            using (Assert.EnterMultipleScope())
            {
                if (blockTrace)
                    Assert.That((string?)expected[i]!["txHash"], Is.EqualTo(block.Transactions[i].Hash!.ToString()), baselineResponse);
                Assert.That((long?)trace["gas"], Is.GreaterThan(0), baselineResponse);
                Assert.That((bool?)trace["failed"], Is.False, baselineResponse);
                Assert.That(trace["structLogs"], Is.TypeOf<JArray>(), baselineResponse);
            }
        }

        pointers.LowestInsertedReceiptBlockNumber = block.Number;
        Assert.That(progress.IsFastBlocksReceiptsFinished(), Is.False);
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, parameters);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That(json["result"], Is.Not.Null, response);
            Assert.That(JToken.DeepEquals(json["result"], expected), Is.True, response);
        }
    }

    private sealed class ReceiptSyncRpcBlockchain : TestRpcBlockchain
    {
        protected override IEnumerable<IConfig> CreateConfigs() =>
            [.. base.CreateConfigs(), new SyncConfig { FastSync = true }];
    }

    private static IEnumerable<TestCaseData> ValidTransactionIndices()
    {
        (string Json, ulong? Value)[] cases =
        [
            ("null", null),
            ("\"0x0\"", 0),
            ("\"0XABCDEF\"", 0xabcdef),
            ("\"0xffffffffffffffff\"", ulong.MaxValue),
            ("\"\\u0030\\u0078\\u0031\"", 1),
            ("\"\\u0030\\u0078" + new string('f', 16).Replace("f", "\\u0066") + "\"", ulong.MaxValue)
        ];
        foreach ((string json, ulong? value) in cases)
            foreach (bool segmented in new[] { false, true })
                yield return new TestCaseData(json, value, segmented);
    }

    [TestCaseSource(nameof(ValidTransactionIndices))]
    public void Trace_options_read_transaction_index_quantities(string json, ulong? expected, bool segmented) =>
        Assert.That(ReadTransactionIndex(json, segmented), Is.EqualTo(expected));

    private static IEnumerable<TestCaseData> InvalidTransactionIndices()
    {
        string[] cases =
        [
            "0", "true", "[]", "{}", "\"\"", "\"0x\"", "\"0x00\"", "\"0xg\"", "\"0x1 \"",
            "\"0x10000000000000000\"", "\"\\u0030\\u0078\\u0030\\u0030\"",
            "\"0x" + new string('f', 107) + "\""
        ];
        foreach (string json in cases)
            foreach (bool segmented in new[] { false, true })
                yield return new TestCaseData(json, segmented);
    }

    [TestCaseSource(nameof(InvalidTransactionIndices))]
    public void Trace_options_reject_invalid_transaction_index_quantities(string json, bool segmented) =>
        Assert.Catch<JsonException>(() => ReadTransactionIndex(json, segmented));

    [TestCase("\"0x1\"")]
    [TestCase("\"\\u0030\\u0078\\u0031\"")]
    public void Transaction_index_reader_does_not_allocate_strings(string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        GethTraceOptions.TransactionIndexConverter converter = new();
        JsonSerializerOptions options = new();
        ulong Read()
        {
            Utf8JsonReader reader = new(bytes);
            reader.Read();
            return converter.Read(ref reader, typeof(ulong), options);
        }
        Assert.That(Read(), Is.EqualTo(1UL));
        // A background GC that finishes marking inside the measured window counts the unused part of this thread's
        // allocation context as allocated (dotnet/runtime#134724, fixed for .NET 12 by dotnet/runtime#134855).
        // A blocking collection leaves the context empty, and it stays empty while nothing allocates.
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) Read();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
    }

    private static ulong? ReadTransactionIndex(string json, bool segmented)
    {
        const string prefix = "{\"txIndex\":";
        byte[] bytes = Encoding.UTF8.GetBytes(prefix + json + "}");
        if (!segmented) return JsonSerializer.Deserialize<GethTraceOptions>(bytes, EthereumJsonSerializer.JsonOptions)!.TxIndex;
        int split = prefix.Length + Encoding.UTF8.GetByteCount(json) / 2;
        TransactionIndexJsonSegment first = new(bytes.AsMemory(0, split));
        TransactionIndexJsonSegment last = first.Append(bytes.AsMemory(split));
        Utf8JsonReader reader = new(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
        Utf8JsonReader tokenReader = reader;
        tokenReader.Read();
        tokenReader.Read();
        tokenReader.Read();
        if (tokenReader.TokenType == JsonTokenType.String && json.Length > 2)
            Assert.That(tokenReader.HasValueSequence, Is.True, "the quantity must cross the buffer boundary");
        return JsonSerializer.Deserialize<GethTraceOptions>(ref reader, EthereumJsonSerializer.JsonOptions)!.TxIndex;
    }

    private sealed class TransactionIndexJsonSegment : ReadOnlySequenceSegment<byte>
    {
        public TransactionIndexJsonSegment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public TransactionIndexJsonSegment Append(ReadOnlyMemory<byte> memory)
        {
            TransactionIndexJsonSegment next = new(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    [Test]
    public async Task Debug_traceCall_txIndex_uses_prefix_before_overrides(
        [Values(-1, 0, 1, 2)] int index,
        [Values("buffered", "streamed", "callTracer")] string mode,
        [Values] bool overridePrefixSender,
        [Values] bool blockAccessLists)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = mode == "streamed" })
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(blockAccessLists ? Amsterdam.Instance : Prague.Instance) { AllowTestChainOverride = false }));
        BlockHeader parent = chain.BlockTree.Head!.Header;
        UInt256 initial = chain.WorldStateManager.GlobalStateReader.GetBalance(parent, TestItem.AddressC);
        UInt256 senderBalance = chain.WorldStateManager.GlobalStateReader.GetBalance(parent, TestItem.AddressB);
        Block block = await AddTraceCallPrefixTransfers(chain, 3);
        Transaction[] transactions = block.Transactions;
        string canonicalHeader = Nethermind.Serialization.Rlp.Rlp.Encode(block.Header).ToHexString(true);
        int prefixLength = index < 0 ? 3 : index;
        for (int i = 0; i < prefixLength; i++)
            senderBalance -= transactions[i].Value + transactions[i].GasPrice * transactions[i].BlockGasUsed;
        if (overridePrefixSender) senderBalance = UInt256.Zero;
        byte[] code = Prepare.EvmCode.PushData(TestItem.AddressC).Op(Instruction.BALANCE).PushData(0).Op(Instruction.MSTORE)
            .PushData(TestItem.AddressB).Op(Instruction.BALANCE).PushData(32).Op(Instruction.MSTORE)
            .Op(Instruction.NUMBER).PushData(64).Op(Instruction.MSTORE).Return(96, 0).Done;
        Dictionary<string, object> overrides = new()
        {
            [TestItem.AddressD.ToString()] = new { code = code.ToHexString(true) }
        };
        if (overridePrefixSender) overrides[TestItem.AddressB.ToString()] = new { balance = "0x0" };
        object call = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressD.ToString(), gas = "0x186a0" };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest",
            new
            {
                txIndex = index < 0 ? null : $"0x{index:x}",
                tracer = mode == "callTracer" ? "callTracer" : null,
                stateOverrides = overrides,
                blockOverrides = new { number = "0x4d2" }
            });
        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        string output = (string)json["result"]![mode == "callTracer" ? "output" : "returnValue"]!;
        string expected = (initial + (UInt256)prefixLength).ToBigEndian().ToHexString()
            + senderBalance.ToBigEndian().ToHexString() + ((UInt256)1234).ToBigEndian().ToHexString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((output.StartsWith("0x") ? output[2..] : output), Is.EqualTo(expected), response);
            Assert.That(Nethermind.Serialization.Rlp.Rlp.Encode(block.Header).ToHexString(true), Is.EqualTo(canonicalHeader));
            Assert.That(chain.WorldStateManager.GlobalStateReader.GetBalance(block.Header, TestItem.AddressC), Is.EqualTo(initial + 3));
        }
    }

    [Test]
    public async Task Debug_traceCall_with_time_override_past_amsterdam_reads_a_missing_slot_as_zero()
    {
        const ulong amsterdamTime = 4_000_000_000;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<ISpecProvider>(
                new CustomSpecProvider(((ForkActivation)0, BPO2.Instance), (new ForkActivation(0, amsterdamTime), Amsterdam.Instance))));
        object call = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressD.ToString(), gas = "0x30d40" };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest",
            new
            {
                stateOverrides = new Dictionary<string, object> { [TestItem.AddressD.ToString()] = new { code = "0x4b60005260206000f3" } },
                blockOverrides = new { time = $"0x{amsterdamTime:x}" }
            });

        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        string output = (string)json["result"]!["returnValue"]!;
        Assert.That(output.StartsWith("0x") ? output[2..] : output, Is.EqualTo(new string('0', 64)), response);
    }

    [Test]
    public async Task Debug_traceCall_txIndex_keeps_block_overrides_out_of_prefix([Values] bool blockAccessLists)
    {
        OverridableReleaseSpec spec = new(blockAccessLists ? Amsterdam.Instance : Prague.Instance) { Eip1559TransitionBlock = 1 };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(spec) { AllowTestChainOverride = false }));
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        byte[] initCode = Prepare.EvmCode.Op(Instruction.NUMBER).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.BASEFEE).PushData(1).Op(Instruction.SSTORE).STOP().Done;
        Transaction create = Build.A.Transaction.WithCode(initCode).WithNonce(nonce).WithGasPrice(1_000_000_000)
            .WithGasLimit(1_000_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction transfer = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + 1).WithGasPrice(1_000_000_000)
            .WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(create, transfer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions, Has.Length.EqualTo(2));
            Assert.That(block.Header.BaseFeePerGas, Is.Not.EqualTo(UInt256.Zero));
        }
        Address contract = ContractAddress.From(TestItem.AddressB, nonce);
        TxReceipt receipt = chain.ReceiptStorage.Get(block)[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(receipt.ContractAddress, Is.EqualTo(contract));
        }
        byte[] probe = Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD).PushData(0).Op(Instruction.MSTORE)
            .PushData(1).Op(Instruction.SLOAD).PushData(32).Op(Instruction.MSTORE)
            .Op(Instruction.NUMBER).PushData(64).Op(Instruction.MSTORE)
            .Op(Instruction.BASEFEE).PushData(96).Op(Instruction.MSTORE).Return(128, 0).Done;
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = contract.ToString(), gas = "0x186a0" }, block.Hash!.ToString(), new
            {
                txIndex = "0x1",
                blockOverrides = new { number = "0x4d2" },
                stateOverrides = new Dictionary<string, object> { [contract.ToString()] = new { code = probe.ToHexString(true) } }
            });
        JToken json = JToken.Parse(response);
        string expected = ((UInt256)block.Number).ToBigEndian().ToHexString() + block.Header.BaseFeePerGas.ToBigEndian().ToHexString()
            + ((UInt256)1234).ToBigEndian().ToHexString() + UInt256.Zero.ToBigEndian().ToHexString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((string?)json["result"]?["returnValue"], Is.EqualTo("0x" + expected), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_txIndex_javascript_context_uses_call_overrides(
        [Values(-1, 0, 1)] int index, [Values] bool blockAccessLists)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(blockAccessLists ? Amsterdam.Instance : Prague.Instance) { AllowTestChainOverride = false }));
        await AddTraceCallPrefixTransfers(chain, 2);
        const string tracer = "{step:function(){},fault:function(){},result:function(ctx){return {block:ctx.block,gasPrice:ctx.gasPrice.toString(10)};}}";
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { from = TestItem.AddressA.ToString(), to = TestItem.AddressD.ToString(), gas = "0x186a0" }, "latest",
            new
            {
                txIndex = index < 0 ? null : $"0x{index:x}",
                tracer,
                blockOverrides = new { number = "0x4d2" },
                stateOverrides = new Dictionary<string, object> { [TestItem.AddressD.ToString()] = new { code = "0x00" } }
            });
        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["result"]!["block"], Is.EqualTo(1234), response);
            Assert.That((string?)json["result"]!["gasPrice"], Is.EqualTo("0"), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_txIndex_creation_uses_overridden_sender_nonce(
        [Values(-1, 0, 1)] int index, [Values] bool blockAccessLists)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(blockAccessLists ? Amsterdam.Instance : Prague.Instance) { AllowTestChainOverride = false }));
        await AddTraceCallPrefixTransfers(chain, 2);
        const ulong overriddenNonce = 37;
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { from = TestItem.AddressA.ToString(), gas = "0x989680", data = "0x00" }, "latest",
            new
            {
                txIndex = index < 0 ? null : $"0x{index:x}",
                tracer = "callTracer",
                stateOverrides = new Dictionary<string, object> { [TestItem.AddressA.ToString()] = new { nonce = $"0x{overriddenNonce:x}" } }
            });
        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)json["result"]!["type"], Is.EqualTo("CREATE"), response);
            Assert.That((string?)json["result"]!["to"], Is.EqualTo(ContractAddress.From(TestItem.AddressA, overriddenNonce).ToString()), response);
        }
    }

    private static async Task<Block> AddTraceCallPrefixTransfers(TestRpcBlockchain chain, int count)
    {
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Transaction[] transactions = new Transaction[count];
        for (int i = 0; i < transactions.Length; i++)
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i)
                .WithValue(1).WithGasPrice(1_000_000_000).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(transactions);
        Assert.That(block.Transactions, Has.Length.EqualTo(count));
        return block;
    }

    [TestCase("0x3", -32000, null)]
    [TestCase("0xffffffffffffffff", -32000, null)]
    [TestCase("0", -32602, InvalidTxIndexQuantity)]
    [TestCase("-1", -32602, InvalidTxIndexQuantity)]
    [TestCase("0x00", -32602, InvalidTxIndexQuantity)]
    [TestCase("0x", -32602, InvalidTxIndexQuantity)]
    [TestCase("0xg", -32602, InvalidTxIndexQuantity)]
    [TestCase("0x10000000000000000", -32602, InvalidTxIndexQuantity)]
    [TestCase("NUMBER", -32602, "invalid argument 2: Transaction index must be a hex quantity string.")]
    public async Task Debug_traceCall_txIndex_rejects_invalid_input(string value, int errorCode, string? expectedMessage)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        object index = value == "NUMBER" ? 0 : value;
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest", new { txIndex = index });
        JToken error = JToken.Parse(response)["error"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)error["code"], Is.EqualTo(errorCode), response);
            if (expectedMessage is not null) Assert.That((string?)error["message"], Is.EqualTo(expectedMessage), response);
        }
    }

    private const string InvalidTxIndexQuantity = "invalid argument 2: Invalid transaction index hex quantity.";

    [Test]
    public async Task Debug_traceCall_hash_selector_ignores_requireCanonical(
        [Values] bool requireCanonical, [Values] bool indexed)
    {
        using Context context = await Context.Create();
        await AddBlockWithTransfer(context);
        Block canonical = context.Blockchain.BlockTree.Head!;
        BlockHeader parent = context.Blockchain.BlockTree.FindHeader(canonical.ParentHash!, BlockTreeLookupOptions.None)!;
        Address beneficiary = canonical.Beneficiary == TestItem.AddressD ? TestItem.AddressE : TestItem.AddressD;
        // Flat-state retention identifies snapshots by both height and root, not by root alone.
        Block sibling = Build.A.Block.WithParent(parent).WithStateRoot(canonical.StateRoot!)
            .WithBeneficiary(beneficiary).WithExtraData([1]).TestObject;
        AddBlockResult suggested = context.Blockchain.BlockTree.SuggestBlock(sibling, BlockTreeSuggestOptions.ForceDontSetAsMain);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(suggested, Is.EqualTo(AddBlockResult.Added));
            Assert.That(sibling.Hash, Is.Not.EqualTo(canonical.Hash));
            Assert.That(sibling.Transactions, Is.Empty);
            Assert.That(context.Blockchain.StateReader.HasStateForBlock(sibling.Header), Is.True,
                "The non-indexed call must have a retained snapshot at the sibling's own height and root.");
            Assert.That(context.Blockchain.BlockTree.FindBlock(canonical.Number, BlockTreeLookupOptions.RequireCanonical)!.Hash,
                Is.EqualTo(canonical.Hash));
        }

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceCall",
            new { from = TestItem.AddressA.ToString(), to = TestItem.AddressC.ToString(), gas = "0x186a0" },
            new { blockHash = sibling.Hash!.ToString(), requireCanonical },
            new
            {
                streamMode = false,
                txIndex = indexed ? "0x0" : null,
                stateOverrides = new Dictionary<string, object>
                {
                    [TestItem.AddressC.ToString()] = new { code = "0x4160005260206000f3" }
                }
            });
        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool?)json["result"]?["failed"], Is.False, response);
            Assert.That((string?)json["result"]?["returnValue"], Is.EqualTo("0x" + new string('0', 24) + beneficiary.ToString()[2..]), response);
            Assert.That(context.Blockchain.BlockTree.FindBlock(canonical.Number, BlockTreeLookupOptions.RequireCanonical)!.Hash,
                Is.EqualTo(canonical.Hash));
            Assert.That(context.Blockchain.BlockTree.Head!.Hash, Is.EqualTo(canonical.Hash));
            Assert.That(sibling.Header.StateRoot, Is.EqualTo(canonical.StateRoot));
        }
    }

    [Test]
    public async Task Debug_traceCall_missing_block_preserves_selector_policy(
        [Values("number", "number-object", "hash", "hash-object", "safe", "finalized")] string selectorKind,
        [Values] bool streaming, [Values(null, "0x0")] string? txIndex, [Values] bool invalidOptions)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        object selector = selectorKind switch
        {
            "number" => "0x190",
            "number-object" => new { blockNumber = "0x190" },
            "hash" => TestItem.KeccakA.ToString(),
            "safe" or "finalized" => selectorKind,
            _ => new { blockHash = TestItem.KeccakA.ToString(), requireCanonical = true }
        };
        int expectedCode = ErrorCodes.ResourceNotFound;
        string expected = selectorKind switch
        {
            "number" or "number-object" => "block #400 not found",
            "safe" or "finalized" => $"{selectorKind} block not found",
            _ => $"block {TestItem.KeccakA} not found"
        };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressD.ToString(), gas = "0x186a0" }, selector,
            new
            {
                txIndex,
                tracer = invalidOptions ? "missingTracer" : null,
                blockOverrides = invalidOptions ? new { withdrawals = Array.Empty<object>() } : null,
                stateOverrides = invalidOptions
                    ? new Dictionary<string, object> { [TestItem.AddressD.ToString()] = new { state = new { }, stateDiff = new { } } }
                    : null
            });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(expectedCode), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo(expected), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    [Test]
    public async Task Debug_traceCall_missing_body_retains_header_selection(
        [Values("number", "hash", "canonical-hash", "safe", "finalized")] string selectorKind,
        [Values] bool streaming, [Values(null, "0x0")] string? txIndex, [Values] bool temporary)
    {
        ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming })
            .Build(builder => builder.AddSingleton<ISyncModeSelector>(syncModeSelector));
        Block block = await AddTraceCallPrefixTransfers(chain, 2);
        await chain.AddBlock();
        if (selectorKind is "safe" or "finalized")
            chain.BlockTree.ForkChoiceUpdated(block.Hash!, block.Hash!);
        chain.BlockTree.DeleteOldBlock(block.Number, block.Hash!);
        syncModeSelector.Current.Returns(temporary ? SyncMode.FastHeaders : SyncMode.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.FindHeader(block.Hash!), Is.Not.Null);
            Assert.That(chain.BlockTree.IsMainChain(block.Header), Is.True);
            Assert.That(chain.BlockTree.FindBlock(block.Hash!), Is.Null);
            Assert.That(chain.Bridge.HasStateForBlock(block.Header), Is.True);
        }

        object selector = selectorKind switch
        {
            "number" => $"0x{block.Number:x}",
            "hash" => block.Hash!.ToString(),
            "safe" or "finalized" => selectorKind,
            _ => new { blockHash = block.Hash!.ToString(), requireCanonical = true }
        };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressD.ToString(), gas = "0x186a0" }, selector, new { txIndex });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            if (txIndex is not null)
            {
                bool knownTag = selectorKind is "safe" or "finalized";
                string expected = knownTag ? $"{selectorKind} block not found"
                    : selectorKind == "number" ? $"block #{block.Number} not found" : $"block {block.Hash} not found";
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.ResourceNotFound), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo(expected), response);
                Assert.That(json["result"], Is.Null, response);
                if (knownTag)
                {
                    using ResultWrapper<GethLikeTxTrace> result = chain.DebugRpcModule.debug_traceCall(
                        new LegacyTransactionForRpc { To = TestItem.AddressD, Gas = 100_000 },
                        selectorKind == "safe" ? BlockParameter.Safe : BlockParameter.Finalized,
                        new GethTraceOptions { TxIndex = 0UL });
                    Assert.That(result.IsTemporary, Is.False);
                }
            }
            else
            {
                // Nethermind permits header/state-only tracing without txIndex; Geth requires a body in both modes.
                Assert.That(json["error"], Is.Null, response);
                Assert.That((bool?)json["result"]?["failed"], Is.False, response);
                Assert.That((long?)json["result"]?["gas"], Is.EqualTo(21_000), response);
            }
        }
    }

    [Test]
    public async Task Debug_traceCall_missing_block_preserves_temporary_status(
        [Values("number", "hash", "safe", "finalized")] string selectorKind, [Values] bool indexed, [Values] bool temporary)
    {
        ISyncModeSelector syncModeSelector = Substitute.For<ISyncModeSelector>();
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<ISyncModeSelector>(syncModeSelector));
        syncModeSelector.Current.Returns(temporary ? SyncMode.FastHeaders : SyncMode.None);
        BlockParameter selector = selectorKind switch
        {
            "hash" => new(TestItem.KeccakA),
            "safe" => BlockParameter.Safe,
            "finalized" => BlockParameter.Finalized,
            _ => new(400UL)
        };
        string expected = selectorKind switch
        {
            "hash" => $"block {TestItem.KeccakA} not found",
            "safe" or "finalized" => $"{selectorKind} block not found",
            _ => "block #400 not found"
        };
        bool expectedTemporary = temporary && (!indexed || selectorKind is "number" or "hash");
        using ResultWrapper<GethLikeTxTrace> result = chain.DebugRpcModule.debug_traceCall(
            new LegacyTransactionForRpc { To = TestItem.AddressD, Gas = 100_000 }, selector,
            new GethTraceOptions { TxIndex = indexed ? 0UL : null });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceNotFound));
            Assert.That(result.Result.Error, Is.EqualTo(expected));
            Assert.That(result.IsTemporary, Is.EqualTo(expectedTemporary));
        }
    }

    [Test]
    public async Task Debug_traceCall_txIndex_rejects_end_of_nonempty_block([Values] bool streaming, [Values] bool conflictingStorage)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        Block block = await AddTraceCallPrefixTransfers(chain, 3);
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressD.ToString(), gas = "0x186a0" }, block.Hash!.ToString(),
            new
            {
                txIndex = $"0x{block.Transactions.Length:x}",
                stateOverrides = conflictingStorage
                    ? new Dictionary<string, object> { [TestItem.AddressD.ToString()] = new { state = new { }, stateDiff = new { } } }
                    : null
            });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(-32000), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo($"transaction index {block.Transactions.Length} out of range for block {block.Hash}"), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    [Test]
    public async Task Debug_traceCall_txIndex_checks_parent_state_before_bounds([Values] bool streaming)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        Block parent = chain.BlockTree.Head!;
        Block empty = await chain.AddBlock();
        parent.Header.StateRoot = TestItem.KeccakA;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Bridge.HasStateForBlock(parent.Header), Is.False);
            Assert.That(chain.Bridge.HasStateForBlock(empty.Header), Is.True);
        }

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressD.ToString(), gas = "0x186a0" }, empty.Hash!.ToString(), new { txIndex = "0x1" });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.ResourceUnavailable), response);
            Assert.That((string?)json["error"]?["message"],
                Is.EqualTo($"No state available for block {parent.Header.ToString(BlockHeader.Format.FullHashAndNumber)}"), response);
        }
    }

    [TestCase(true, "0x0", -32000, false)]
    [TestCase(true, "0x0", -32000, true)]
    [TestCase(false, "0x0", null, false)]
    [TestCase(false, "0x0", null, true)]
    [TestCase(false, "0x1", -32000, false)]
    [TestCase(false, "0x1", -32000, true)]
    public async Task Debug_traceCall_txIndex_empty_and_genesis(bool genesis, string index, int? errorCode, bool stream)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = stream }).Build();
        Block empty = await chain.AddBlock();
        Assert.That(empty.Transactions, Is.Empty);
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressD.ToString(), gas = "0x186a0" }, genesis ? "0x0" : empty.Hash!.ToString(), new { txIndex = index });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(errorCode), response);
            if (errorCode is null) Assert.That((bool?)json["result"]?["failed"], Is.False, response);
            if (genesis) Assert.That((string?)json["error"]?["message"], Is.EqualTo("no transaction in genesis"), response);
        }
    }

    public static IEnumerable<TestCaseData> TransactionTracingPrefixCases()
    {
        foreach (string method in new[] { "debug_traceTransaction", "trace_transaction", "trace_replayTransaction" })
        {
            for (int targetIndex = 0; targetIndex <= 2; targetIndex++)
            {
                yield return new TestCaseData(method, targetIndex, false, false);
                yield return new TestCaseData(method, targetIndex, true, false);
            }

            yield return new TestCaseData(method, 0, false, true);
            yield return new TestCaseData(method, 0, true, true);
        }
    }

    [TestCaseSource(nameof(TransactionTracingPrefixCases))]
    public async Task TransactionTracing_WhenTargetSelected_ExecutesOnlyPrefix(
        string method, int targetIndex, bool stream, bool unsupportedValidationModule)
    {
        List<Transaction> executed = [];
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { Timeout = -1, EnableTracingStreamMode = stream })
            .Build(builder =>
            {
                builder.AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                    .AddDecorator<ITransactionProcessorAdapter>((_, inner) => new ExecutedTransactionsAdapter(inner, executed));
                if (unsupportedValidationModule) builder.AddSingleton<IBlockValidationModule, UnsupportedTraceValidationModule>();
            });
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.AddressB);
        Transaction[] transactions = new Transaction[3];
        for (int i = 0; i < transactions.Length; i++)
        {
            transactions[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce + (ulong)i)
                .WithValue((UInt256)(i + 1)).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        }
        Block block = await chain.AddBlock(transactions);
        Assert.That(block.Transactions.Length, Is.EqualTo(3), "precondition: all three test transactions must be mined");
        executed.Clear();
        string hash = block.Transactions[targetIndex].Hash!.ToString();
        string response = method switch
        {
            "debug_traceTransaction" => await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, hash, new { tracer = "callTracer" }),
            "trace_replayTransaction" => await RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, hash, new[] { "trace", "stateDiff" }),
            _ => await RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, hash)
        };

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, "the prefix must produce a successful RPC response");
            Assert.That(json["result"], Is.Not.Null, "the selected transaction must have a trace result");
            Assert.That(executed.Count, Is.EqualTo(unsupportedValidationModule ? 3 : targetIndex + 1),
                "an additional validation module without explicit prefix support must retain full replay");
        }
        for (int i = 0; i < executed.Count; i++)
            Assert.That(executed[i].Hash, Is.EqualTo(block.Transactions[i].Hash), "prefix order and original transaction identities must be preserved");
    }

    private sealed class UnsupportedTraceValidationModule : Module, IBlockValidationModule;

    [TestCase("{}", false, null, 53000)]
    [TestCase("""{"to":null}""", true, null, 53000)]
    [TestCase("""{"input":"0x"}""", true, null, 53000)]
    [TestCase("""{"to":null,"data":"0x"}""", false, null, 53000)]
    [TestCase("""{"to":null,"input":"0x"}""", false, "callTracer", 53000)]
    [TestCase("""{"data":"0x"}""", true, "callTracer", 53000)]
    [TestCase("""{"accessList":[],"input":"0x"}""", false, null, 53000)]
    [TestCase("""{"maxFeePerGas":"0x0","input":"0x"}""", true, "callTracer", 53000)]
    [TestCase("""{"input":"0x00"}""", false, null, 53006)]
    [TestCase("""{"to":null,"input":"0x00"}""", true, "callTracer", 53006)]
    public async Task Debug_traceCall_executes_contract_creation(string fields, bool streaming, string? tracer, long expectedGas)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming })
            .Build(new TestSpecProvider(Prague.Instance));
        Dictionary<string, object?> call = JsonSerializer.Deserialize<Dictionary<string, object?>>(fields)!;
        call["from"] = TestItem.AddressA.ToString();
        call["gas"] = "0x186a0";

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest", new { tracer });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That(json["result"], Is.Not.Null, response);
            Assert.That(json["result"]?["error"], Is.Null, response);
            if (tracer is null)
            {
                Assert.That((bool?)json["result"]?["failed"], Is.False, response);
                Assert.That((long?)json["result"]?["gas"], Is.EqualTo(expectedGas), response);
                Assert.That(json["result"]?["structLogs"]?.Count(), Is.EqualTo(expectedGas == 53000 ? 0 : 1), response);
            }
            else
            {
                Assert.That((string?)json["result"]?["type"], Is.EqualTo("CREATE"), response);
                Assert.That((string?)json["result"]?["gasUsed"], Is.EqualTo($"0x{expectedGas:x}"), response);
            }
        }
    }

    [TestCase("""{"gasPrice":"0x1","maxFeePerGas":"0x2"}""", RpcTransactionErrors.GasPriceInEip1559)]
    [TestCase("""{"maxFeePerGas":"0x1","maxPriorityFeePerGas":"0x2"}""", "maxFeePerGas (1) < maxPriorityFeePerGas (2)")]
    [TestCase("""{"blobVersionedHashes":["0x0100000000000000000000000000000000000000000000000000000000000000"],"maxFeePerBlobGas":"0x1"}""", Nethermind.Core.Messages.TxErrorMessages.TxMissingTo)]
    [TestCase("""{"authorizationList":[]}""", Nethermind.Core.Messages.TxErrorMessages.NotAllowedCreateTransaction)]
    [TestCase("""{"authorizationList":[],"input":"0x00"}""", Nethermind.Core.Messages.TxErrorMessages.NotAllowedCreateTransaction)]
    public async Task Debug_traceCall_contract_creation_preserves_validation(string fields, string expectedError)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Prague.Instance));
        Dictionary<string, object?> call = JsonSerializer.Deserialize<Dictionary<string, object?>>(fields)!;
        call["gas"] = "0x186a0";
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", call, "latest");
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(-32000), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo(expectedError), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_contract_creation_does_not_change_original_request([Values] bool derived)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = false })
            .Build(new TestSpecProvider(Prague.Instance));
        LegacyTransactionForRpc call = derived ? new EmptyCreationCall() : new LegacyTransactionForRpc();
        call.From = TestItem.AddressA;
        call.Gas = 100_000;
        using ResultWrapper<GethLikeTxTrace> response = chain.DebugRpcModule.debug_traceCall(call);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(call.To, Is.Null);
            Assert.That(call.Input, Is.Null);
            Assert.That(call.Gas, Is.EqualTo(100_000UL));
            Assert.That(call.From, Is.EqualTo(TestItem.AddressA));
            if (call is EmptyCreationCall custom) Assert.That(custom.Conversions, Is.EqualTo(1));
            Assert.That(call.ToCallTransaction(Prague.Instance).IsError, Is.False);
            Assert.That(call.ToValidatedTransaction().Error, Is.EqualTo(RpcTransactionErrors.ContractCreationWithoutData));
        }
    }

    private sealed class EmptyCreationCall : LegacyTransactionForRpc
    {
        public int Conversions { get; private set; }

        public override Result<Transaction> ToTransaction(bool validateUserInput = false, ulong? gasCap = null, IReleaseSpec? spec = null)
        {
            Conversions++;
            return base.ToTransaction(validateUserInput, gasCap, spec);
        }
    }


    [Test]
    public async Task Debug_traceCall_stops_after_the_call([Values("prestateTracer", "callTracer", null)] string? tracer)
    {
        int requestsProcessed = 0;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { Timeout = -1 })
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddDecorator<IExecutionRequestsProcessor>((_, inner) => new CountingExecutionRequestsProcessor(inner, () => requestsProcessed++)));
        requestsProcessed = 0;

        object call = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressC.ToString(), value = "0x1", gas = "0x186a0" };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest", new { tracer });

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That(json["result"], Is.Not.Null, response);
            Assert.That(requestsProcessed, Is.Zero, "nothing after the call reaches the trace, so the block must not be finalized");
        }
    }

    [Test]
    public async Task Debug_traceCall_state_override_is_not_replaced_by_the_block_system_calls([Values] bool blockAccessLists)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(blockAccessLists ? Amsterdam.Instance : Prague.Instance) { AllowTestChainOverride = false }));
        Block block = await chain.AddBlock();
        UInt256 parentNumber = (UInt256)(block.Number - 1);
        UInt256 slot = (UInt256)((block.Number - 1) % Eip2935Constants.RingBufferSize);
        Hash256 overridden = TestItem.KeccakA;

        object call = new
        {
            from = TestItem.AddressA.ToString(),
            to = Eip2935Constants.BlockHashHistoryAddress.ToString(),
            gas = "0x186a0",
            input = parentNumber.ToBigEndian().ToHexString(true)
        };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest", new
        {
            tracer = "callTracer",
            stateOverrides = new Dictionary<string, object>
            {
                [Eip2935Constants.BlockHashHistoryAddress.ToString()] = new
                {
                    stateDiff = new Dictionary<string, string> { [slot.ToBigEndian().ToHexString(true)] = overridden.ToString() }
                }
            }
        });

        // The block's EIP-2935 system call writes this slot before the call runs; as in eth_call, the override wins.
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((string?)json["result"]?["output"], Is.EqualTo(overridden.ToString()), response);
        }
    }

    /// <remarks>The calls and the expected values are those of the execution-apis fixture <c>debug_traceCall/trace-call-state-gas-refill</c>.</remarks>
    [Test]
    public async Task Debug_traceCall_struct_logs_report_state_gas([Values] bool stream, [Values] bool amsterdam)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = stream })
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(amsterdam ? Amsterdam.Instance : Prague.Instance) { AllowTestChainOverride = false }));
        object call = new { from = TestItem.AddressA.ToString(), to = "0x00000000000000000000000000000000000000c1", gas = "0x100000" };
        Dictionary<string, object> overrides = new()
        {
            ["0x00000000000000000000000000000000000000c1"] = new { code = "0x6000600060006000600060c262040000f1506000600060006000600060c262040000f15000" },
            ["0x00000000000000000000000000000000000000c2"] = new { code = "0x6001541560015500" }
        };

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest", new { stateOverrides = overrides });

        JToken result = JToken.Parse(response)["result"]!;
        JToken[] logs = [.. result["structLogs"]!];
        int[] sstores = [.. Enumerable.Range(0, logs.Length).Where(i => (string?)logs[i]["op"] == "SSTORE")];
        long?[] stateGasCosts = [.. logs.Select(static l => (long?)l["stateGasCost"])];
        long?[] reservoirs = [.. logs.Select(static l => (long?)l["stateGasReservoir"])];
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result["failed"]!, Is.False, response);
            Assert.That(sstores, Has.Length.EqualTo(2));
            if (amsterdam)
            {
                Assert.That((long)result["gas"]!, Is.EqualTo(24452));
                Assert.That((long?)result["regularGasUsed"], Is.EqualTo(30564));
                Assert.That((long?)result["stateGasUsed"], Is.Zero);
                Assert.That((long?)result["gasRefund"], Is.EqualTo(6112));
                Assert.That(stateGasCosts.Index().Where(static c => c.Item is not null),
                    Is.EqualTo(new (int, long?)[] { (sstores[0], 97920), (sstores[1], -97920) }));
                Assert.That(reservoirs.Index().Where(static r => r.Item is not null),
                    Is.EqualTo(new (int, long?)[] { (sstores[1] + 1, 97920) }));
            }
            else
            {
                Assert.That(result["regularGasUsed"] ?? result["stateGasUsed"] ?? result["gasRefund"], Is.Null);
                Assert.That(stateGasCosts, Is.All.Null);
                Assert.That(reservoirs, Is.All.Null);
            }
        }
    }

    /// <remarks>The calls and the expected values are those of the execution-apis fixture <c>debug_traceCall/calltracer-nested-state-gas-spill</c>.</remarks>
    [Test]
    public async Task Debug_traceCall_callTracer_reports_state_gas_reservoir([Values] bool amsterdam)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(amsterdam ? Amsterdam.Instance : Prague.Instance) { AllowTestChainOverride = false }));
        object call = new { from = TestItem.AddressA.ToString(), to = "0x00000000000000000000000000000000000000c1", gas = "0x100000" };
        Dictionary<string, object> overrides = new()
        {
            ["0x00000000000000000000000000000000000000c1"] = new { code = "0x5f5f5f5f5f60c25af1505f5f5f5f5f60c25af15000" },
            ["0x00000000000000000000000000000000000000c2"] = new { code = "0x6001541560015500" }
        };

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest",
            new { stateOverrides = overrides, tracer = "callTracer" });

        JToken result = JToken.Parse(response)["result"]!;
        JToken child = result["calls"]![0]!;
        using (Assert.EnterMultipleScope())
        {
            if (amsterdam)
            {
                Assert.That((string?)result["gasUsed"], Is.EqualTo("0x5f7a"));
                Assert.That((string?)result["regularGasUsed"], Is.EqualTo("0x7758"));
                Assert.That((string?)result["stateGasUsed"], Is.EqualTo("0x0"));
                Assert.That((string?)result["stateGasReservoir"], Is.EqualTo("0x0"));
                Assert.That((string?)child["gas"], Is.EqualTo("0xf7abb"));
                Assert.That((string?)child["gasUsed"], Is.EqualTo("0x1ae31"));
                Assert.That((string?)child["regularGasUsed"], Is.EqualTo("0x2fb1"));
                Assert.That((string?)child["stateGasUsed"], Is.EqualTo("0x17e80"));
                Assert.That(child["gasRefund"], Is.Null);
                JToken clear = result["calls"]![1]!;
                Assert.That((string?)clear["regularGasUsed"], Is.EqualTo("0xd1"));
                Assert.That((string?)clear["stateGasUsed"], Is.EqualTo("-0x17e80"));
                Assert.That((string?)child["stateGasReservoir"], Is.EqualTo("0x0"));
            }
            else
            {
                Assert.That(result["stateGasReservoir"] ?? child["stateGasReservoir"] ?? child["regularGasUsed"] ?? child["stateGasUsed"], Is.Null, response);
            }
        }
    }

    [Test]
    public async Task Debug_traceBlockByNumber_struct_logs_report_gas_dimensions([Values] bool stream, [Values] bool amsterdam)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = stream })
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(amsterdam ? Amsterdam.Instance : Prague.Instance) { AllowTestChainOverride = false }));
        await AddTraceCallPrefixTransfers(chain, 2);

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceBlockByNumber", "latest");

        JToken[] results = [.. JToken.Parse(response)["result"]!.Select(static t => t["result"]!)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Has.Length.EqualTo(2), response);
            foreach (JToken result in results)
            {
                Assert.That((long?)result["regularGasUsed"], Is.EqualTo(amsterdam ? (long?)result["gas"] : null));
                Assert.That((long?)result["stateGasUsed"], Is.EqualTo(amsterdam ? 0 : null));
                Assert.That((long?)result["gasRefund"], Is.EqualTo(amsterdam ? 0 : null));
            }
        }
    }

    [Test]
    public async Task Call_history_contract_under_a_number_override_matches_eth_call(
        [Values("eth_call", "debug_traceCall")] string mode,
        [Values(1, 10)] int offset)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false }));
        await chain.AddBlock();
        await chain.AddBlock();
        Block head = await chain.AddBlock();
        // Query the slot EIP-2935 would write under the overridden number: (overriddenNumber - 1).
        UInt256 queried = (UInt256)(head.Number + (ulong)offset - 1);
        object call = new
        {
            from = TestItem.AddressA.ToString(),
            to = Eip2935Constants.BlockHashHistoryAddress.ToString(),
            gas = "0x186a0",
            input = queried.ToBigEndian().ToHexString(true)
        };
        object blockOverrides = new { number = $"0x{head.Number + (ulong)offset:x}" };

        string response = mode == "eth_call"
            ? await RpcTest.TestSerializedRequest(chain.EthRpcModule, "eth_call", call, "latest", new { }, blockOverrides)
            : await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest",
                new { tracer = "callTracer", blockOverrides });

        byte[] actual = mode == "eth_call"
            ? Bytes.FromHexString(JToken.Parse(response)["result"]!.Value<string>()!)
            : Bytes.FromHexString((string)JToken.Parse(response)["result"]!["output"]!);
        Assert.That(actual, Is.EqualTo(new byte[32]), response);
    }

    /// <summary>
    /// Number overrides clear ParentHash to skip EIP-2935. EIP-8253's fork-block check must tolerate that null
    /// instead of throwing through HeaderStore.Get (#16673).
    /// </summary>
    [Test]
    public async Task TraceCall_with_number_override_does_not_throw_under_eip8253()
    {
        OverridableReleaseSpec pragueWith8253 = new(Prague.Instance)
        {
            IsEip8253Enabled = true,
            Eip8253Accounts = [TestItem.AddressA]
        };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<ISpecProvider>(new TestSpecProvider(pragueWith8253) { AllowTestChainOverride = false }));
        await chain.AddBlock();
        Block head = await chain.AddBlock();
        object call = new { from = TestItem.AddressB.ToString(), to = TestItem.AddressC.ToString(), gas = "0x5208" };
        object blockOverrides = new { number = $"0x{head.Number + 1:x}" };

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest",
            new { tracer = "callTracer", blockOverrides });

        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
    }

    private sealed class CountingExecutionRequestsProcessor(IExecutionRequestsProcessor inner, Action onProcess) : IExecutionRequestsProcessor
    {
        public void ProcessExecutionRequests(Block block, IWorldState state, TxReceipt[] receipts, IReleaseSpec spec)
        {
            onProcess();
            inner.ProcessExecutionRequests(block, state, receipts, spec);
        }
    }

    private class Context : IDisposable
    {
        public IDebugRpcModule DebugRpcModule { get; }
        public TestRpcBlockchain Blockchain { get; }

        private Context(TestRpcBlockchain blockchain, IDebugRpcModule debugRpcModule)
        {
            DebugRpcModule = debugRpcModule;
            Blockchain = blockchain;
        }

        public static async Task<Context> Create(ISpecProvider? specProvider = null, bool isAura = false)
        {
            TestRpcBlockchain blockchain = await TestRpcBlockchain.ForTest(isAura ? SealEngineType.AuRa : SealEngineType.NethDev).Build(specProvider);

            IDebugRpcModule debugRpcModule = blockchain.DebugRpcModule;

            return new(blockchain, debugRpcModule);
        }

        public void Dispose() => Blockchain.Dispose();
    }

    private static IEnumerable<TestCaseData> DebugConfigSpecProviders()
    {
        yield return new TestCaseData(MainnetSpecProvider.Instance, 0).SetArgDisplayNames("pre-merge genesis");
        // Cancun is folded into genesis and the next fork is scheduled after the test chain's head.
        yield return new TestCaseData(new TestSpecProvider(Cancun.Instance) { TransitionActivations = [new ForkActivation(0, 2_000_000_000)] }, 0)
            .SetArgDisplayNames("post-merge genesis");
        yield return new TestCaseData(new TestSpecProvider(Cancun.Instance) { TransitionActivations = [new ForkActivation(0, 1), new ForkActivation(0, 2_000_000_000)] }, 1)
            .SetArgDisplayNames("timestamp fork");
    }

    [TestCaseSource(nameof(DebugConfigSpecProviders))]
    public async Task Debug_config_returns_all_forks_with_current_marked_active(ISpecProvider specProvider, int activeIndex)
    {
        using Context ctx = await Context.Create(specProvider);
        JArray forks = (JArray)JToken.Parse(await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_config"))["result"]!["forks"]!;
        JToken current = JToken.Parse(await ctx.Blockchain.TestEthRpc("eth_config"))["result"]!["current"]!;
        string[] scheduledForkIds = ctx.Blockchain.ForkInfo.GetAllForks().ToArray().Select(static fork => fork.Id.HashBytes.ToHexString(true)).ToArray();
        JObject[] active = forks.Children<JObject>().Where(static fork => fork.ContainsKey("active")).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forks, Has.Count.GreaterThan(1));
            Assert.That(forks.Select(static fork => (string?)fork["forkId"]), Is.EqualTo(scheduledForkIds));
            Assert.That(active, Has.Length.EqualTo(1));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forks.IndexOf(active[0]), Is.EqualTo(activeIndex));
            Assert.That((bool?)active[0]["active"], Is.True);
        }

        active[0].Remove("active");
        Assert.That(active[0], Is.EqualTo(current).Using(JToken.EqualityComparer));
    }

    [TestCaseSource(nameof(TraceCallGethCompatFailureCases))]
    public async Task Debug_traceCall_failure_returns_geth_compatible_error(object txArgs, string expectedErrorPrefix, int expectedErrorCode)
    {
        using Context ctx = await Context.Create();

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", txArgs);

        JToken result = JToken.Parse(response)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((bool)result["failed"]!), Is.True, "pre-flight failures surface as failed:true under streaming");
            Assert.That(((string)result["returnValue"]!), Is.EqualTo("0x"));
            Assert.That(((string)result["error"]!), Does.StartWith(expectedErrorPrefix), "Geth-compatible wording must be preserved verbatim");
            Assert.That(((int)result["errorCode"]!), Is.EqualTo(expectedErrorCode), "errorCode mirrors Geth's per-scenario JSON-RPC code");
        }
    }

    [TestCaseSource(nameof(TraceCallGethCompatFailureCases))]
    public async Task Debug_traceCall_buffered_failure_returns_geth_compatible_error(object txArgs, string expectedErrorPrefix, int expectedErrorCode)
    {
        using Context ctx = await Context.Create();

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", txArgs, "latest", new { tracer = "callTracer" });

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)json["error"]?["message"], Does.StartWith(expectedErrorPrefix), response);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(expectedErrorCode), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    private static IEnumerable<TestCaseData> TraceCallGethCompatFailureCases()
    {
        Address freshA = Build.An.Address.TestObject;
        yield return new TestCaseData(
            (object)new { from = $"{freshA}", to = $"{TestItem.AddressC}", value = 50.Ether.ToString("X") },
            $"tracing failed: {TxErrorMessages.InsufficientFundsForGas}: address ",
            ErrorCodes.InvalidInput)
        { TestName = "{m}_InsufficientFundsForTransfer" };

        Address freshB = Build.An.Address.TestObject;
        yield return new TestCaseData(
            (object)new { from = $"{freshB}", to = $"{TestItem.AddressC}", gas = "0x64" },
            "tracing failed: intrinsic gas too low: have 100, want ",
            ErrorCodes.InvalidInput)
        { TestName = "{m}_IntrinsicGasTooLow" };

        Address freshC = Build.An.Address.TestObject;
        yield return new TestCaseData(
            (object)new { from = $"{freshC}", to = $"{TestItem.AddressC}", gasPrice = "0x1" },
            $"tracing failed: {TxErrorMessages.InsufficientFundsForGas}: address ",
            ErrorCodes.InvalidInput)
        { TestName = "{m}_InsufficientFundsForGasPriceValue" };
    }

    public static IEnumerable<TestCaseData> KeccakPreimageCases()
    {
        (string Name, string Code, string Expected, long Gas)[] cases =
        [
            ("none", "00", """{}""", 100_000),
            ("empty", "600060002000", """{"0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470":"0x"}""", 100_000),
            ("padded", "600160002000", """{"0xbc36789e7a1e281436464229828f817d6612f7b477d66591ff96a9e064bcc98a":"0x00"}""", 100_000),
            ("byte", "602a600053600160002000", """{"0x04994f67dc55b09e814ab7ffc8df3686b4afb2bb53e60eae97ef043fe03fb829":"0x2a"}""", 100_000),
            ("overlap", "602a601f536002601f2000", """{"0x71378d9bd65a614e4926f9fa621eae99b3f2a1cf19e8c22e41594dc15c16dd33":"0x2a00"}""", 100_000),
            ("offset", "600160202000", """{"0xbc36789e7a1e281436464229828f817d6612f7b477d66591ff96a9e064bcc98a":"0x00"}""", 100_000),
            ("duplicate", "6000600020600060002000", """{"0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470":"0x"}""", 100_000),
            ("duplicate_before_memory_overwrite", "602a600053600160002050600160002050602b60005300", """{"0x04994f67dc55b09e814ab7ffc8df3686b4afb2bb53e60eae97ef043fe03fb829":"0x2a"}""", 100_000),
            ("distinct_before_memory_overwrite", "602a6000536001600020506000600053600160002050602b60005300", """{"0x04994f67dc55b09e814ab7ffc8df3686b4afb2bb53e60eae97ef043fe03fb829":"0x2a","0xbc36789e7a1e281436464229828f817d6612f7b477d66591ff96a9e064bcc98a":"0x00"}""", 100_000),
            ("revert", "602a600053600160002060006000fd", """{"0x04994f67dc55b09e814ab7ffc8df3686b4afb2bb53e60eae97ef043fe03fb829":"0x2a"}""", 100_000),
            ("empty_stack", "20", """{}""", 100_000),
            ("short_stack", "600020", """{}""", 100_000),
            ("padding_limit", "6001621000012000", """{}""", 100_000),
            ("negative_offset", "600167ffffffffffffffff2000", """{}""", 100_000),
            ("signed_end_overflow", "6740000000000000006740000000000000002000", """{"0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470":"0x"}""", 100_000),
            ("large_size", "63ffffffff60002000", """{}""", 100_000),
            ("truncated_offset", "60007f01000000000000000000000000000000000000000000000000000000000000002000", """{"0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470":"0x"}""", 100_000),
            ("distinct", "6000600020600160002000", """{"0xbc36789e7a1e281436464229828f817d6612f7b477d66591ff96a9e064bcc98a":"0x00","0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470":"0x"}""", 100_000),
            ("out_of_gas", "6001620fffff2000", """{"0xbc36789e7a1e281436464229828f817d6612f7b477d66591ff96a9e064bcc98a":"0x00"}""", 100_000),
            ("nested_revert", "6000600060006000600073000000000000000000000000000000000000901261c350f150600160002000", """{"0x04994f67dc55b09e814ab7ffc8df3686b4afb2bb53e60eae97ef043fe03fb829":"0x2a","0xbc36789e7a1e281436464229828f817d6612f7b477d66591ff96a9e064bcc98a":"0x00"}""", 100_000),
            ("unwritten_memory", "60016210080060006000600073000000000000000000000000000000000000901361c350f1506001621008002000", """{"0xbc36789e7a1e281436464229828f817d6612f7b477d66591ff96a9e064bcc98a":"0x00"}""", 3_000_000),
        ];
        foreach ((string name, string code, string expected, long gas) in cases)
        {
            foreach (bool disableStack in new[] { false, true })
            {
                yield return new TestCaseData(code, expected, disableStack, gas)
                    .SetName($"Debug_traceCall_keccak_preimages_{name}_disableStack_{disableStack}");
            }
        }
    }

    [TestCaseSource(nameof(KeccakPreimageCases))]
    public async Task Debug_traceCall_keccak_preimages(string code, string expected, bool disableStack, long gas)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        Dictionary<string, object> stateOverrides = new()
        {
            [TestItem.AddressC.ToString()] = new { code = "0x" + code },
            ["0x0000000000000000000000000000000000009012"] = new { code = "0x602a600053600160002060006000fd" }
        };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = $"0x{gas:x}" }, "latest",
            new { tracer = "keccak256PreimageTracer", disableStack, enableMemory = false, stateOverrides });

        JToken result = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["error"], Is.Null, response);
            Assert.That(JToken.DeepEquals(result["result"], JToken.Parse(expected)), Is.True, response);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Debug_traceCall_applies_the_native_preimage_data_limit(bool useMux)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        ctx.Blockchain.Container.Resolve<IJsonRpcConfig>().MaxBufferedTraceLogSize = 1;
        Dictionary<string, object> stateOverrides = new()
        {
            [TestItem.AddressC.ToString()] = new { code = "0x600260002000" }
        };

        object options = useMux
            ? new { tracer = "muxTracer", tracerConfig = new { keccak256PreimageTracer = new { } }, stateOverrides }
            : new { tracer = "keccak256PreimageTracer", stateOverrides };

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest",
            options);

        Assert.That((int?)JToken.Parse(response)["error"]?["code"], Is.EqualTo(ErrorCodes.ClientLimitExceededError), response);
    }

    public static IEnumerable<TestCaseData> OpcodeLoggerLimitCases()
    {
        // Streamed counts pin Geth boundaries; buffered counts pin the conservative estimate.
        // Rows whose steps change the refund counter follow the execution-apis refund timing, not Geth's.
        (string Code, bool DisableStack, bool EnableMemory, long Limit, int Count, int EstimatedCount)[] cases =
        [
            ("6000600060006000600073000000000000000000000000000000000000901261c350f15060206000f3", false, false, 770, 9, 3),
            ("6000600060006000600073000000000000000000000000000000000000901261c350f15060206000f3", false, false, 771, 10, 3),
            ("6000600060006000600073000000000000000000000000000000000000901261c350f15060206000f3", false, false, 1138, 14, 4),
            ("6000600060006000600073000000000000000000000000000000000000901261c350f15060206000f3", false, false, 1139, 15, 4),
            ("6000600060006000600073000000000000000000000000000000000000901261c350f15060206000f3", false, false, 1290, 15, 4),
            ("6000600060006000600073000000000000000000000000000000000000901261c350f15060206000f3", false, false, 1291, 16, 4),
            ("6000600060006000600073000000000000000000000000000000000000901261c350f15060206000f3", false, false, 1439, 16, 4),
            ("6000600060006000600073000000000000000000000000000000000000901261c350f15060206000f3", false, false, 1440, 17, 4),
            ("602a600055600060005500", false, false, 507, 5, 2),
            ("602a600055600060005500", false, false, 508, 6, 2),
            ("602a600055600060005500", false, false, 737, 6, 3),
            ("602a600055600060005500", false, false, 738, 7, 3),
            ("602a61ffff5360006000f3", false, true, 224, 3, 1),
            ("602a61ffff5360006000f3", false, true, 225, 4, 1),
            ("602a61ffff5360006000f3", false, true, 141613, 4, 4),
            ("602a61ffff5360006000f3", false, true, 141614, 5, 4),
            ("602a60005260206000f3", false, false, -1, 0, 0),
            ("602a60005260206000f3", false, false, 0, 6, 6),
            ("602a60005260206000f3", false, false, 1, 1, 1),
            ("602a60005260206000f3", false, false, 65, 1, 1),
            ("602a60005260206000f3", false, false, 66, 2, 1),
            ("602a60005260206000f3", false, false, 137, 2, 1),
            ("602a60005260206000f3", false, false, 138, 3, 1),
            ("602a60005260206000f3", false, false, 2147483648, 6, 6),
            ("602a60005260206000f3", true, false, 54, 1, 1),
            ("602a60005260206000f3", true, false, 55, 2, 1),
            ("602a60005260206000f3", true, false, 109, 2, 1),
            ("602a60005260206000f3", true, false, 110, 3, 1),
            ("602a60005260206000f3", false, true, 362, 4, 2),
            ("602a60005260206000f3", false, true, 363, 5, 2),
            ("602a60005560005460005260206000f3", false, false, 370, 3, 2),
            ("602a60005560005460005260206000f3", false, false, 371, 4, 2),
            ("602a60005560005460005260206000f3", false, false, 659, 5, 3),
            ("602a60005560005460005260206000f3", false, false, 660, 6, 3),
            ("602a60005260206000fd", false, false, -1, 0, 0),
            ("602a60005260206000fd", false, false, 1, 1, 1),
            ("602a60005260206000fd", false, false, 138, 3, 1),
        ];
        foreach ((string code, bool disableStack, bool enableMemory, long limit, int count, int estimatedCount) in cases)
        {
            foreach (bool streamMode in new[] { false, true })
                yield return new TestCaseData(code, disableStack, enableMemory, limit, streamMode ? count : estimatedCount, streamMode);
        }
    }

    /// <remarks>
    /// <c>debug_traceCallMany</c> counts <c>limit</c> in bytes.
    /// </remarks>
    [TestCaseSource(nameof(OpcodeLoggerLimitCases))]
    public async Task Debug_traceCallMany_opcode_logger_limit(
        string code, bool disableStack, bool enableMemory, long limit, int expectedCount, bool streamMode)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        Dictionary<string, object> stateOverrides = new()
        {
            [TestItem.AddressC.ToString()] = new { code = "0x" + code, state = new Dictionary<string, string>() },
            ["0x0000000000000000000000000000000000009012"] = new { code = "0x602a60005260206000f3" }
        };
        object[] bundles = [new { transactions = new[] { new { to = TestItem.AddressC.ToString(), gas = "0x186a0" } } }];
        string unlimitedResponse = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany",
            bundles, "latest", new { streamMode, disableStack, enableMemory, enableReturnData = true, stateOverrides });
        string limitedResponse = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany",
            bundles, "latest", new { streamMode, disableStack, enableMemory, enableReturnData = true, limit = JsonSerializer.SerializeToElement(limit), stateOverrides });

        JToken expected = JToken.Parse(unlimitedResponse)["result"]![0]![0]!;
        JArray entries = (JArray)expected["structLogs"]!;
        while (entries.Count > expectedCount)
            entries.RemoveAt(entries.Count - 1);

        JToken actual = JToken.Parse(limitedResponse);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual["error"], Is.Null, limitedResponse);
            Assert.That(JToken.DeepEquals(actual["result"]?[0]?[0], expected), Is.True, limitedResponse);
        }
    }

    /// <remarks>As in <c>debug_traceTransaction</c> and <c>debug_traceBlock*</c>, <c>limit</c> counts opcode steps, also in a child frame.</remarks>
    [Test]
    public async Task Debug_traceCall_opcode_logger_limit_counts_steps(
        [Values("602a60005260206000f3", "602a60005260206000fd", "6000600060006000600073000000000000000000000000000000000000901261c350f15060206000f3")] string code,
        [Values(0L, 1L, 3L, 9L, 2147483648L)] long limit,
        [Values] bool streamMode)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        Dictionary<string, object> stateOverrides = new()
        {
            [TestItem.AddressC.ToString()] = new { code = "0x" + code, state = new Dictionary<string, string>() },
            ["0x0000000000000000000000000000000000009012"] = new { code = "0x602a60005260206000f3" }
        };
        object call = new { to = TestItem.AddressC.ToString(), gas = "0x186a0" };
        string unlimitedResponse = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            call, "latest", new { streamMode, enableMemory = true, enableReturnData = true, stateOverrides });
        string limitedResponse = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            call, "latest", new { streamMode, enableMemory = true, enableReturnData = true, limit = JsonSerializer.SerializeToElement(limit), stateOverrides });

        JToken expected = JToken.Parse(unlimitedResponse)["result"]!;
        JArray entries = (JArray)expected["structLogs"]!;
        long expectedCount = limit == 0 ? entries.Count : limit;
        while (entries.Count > expectedCount)
            entries.RemoveAt(entries.Count - 1);

        JToken actual = JToken.Parse(limitedResponse);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual["error"], Is.Null, limitedResponse);
            Assert.That(JToken.DeepEquals(actual["result"], expected), Is.True, limitedResponse);
        }
    }

    // The first three opcode logs are small and each later one carries the 64 KiB of memory MSTORE8 grows,
    // so this cap ends the buffered trace at the fourth without depending on the exact size estimate.
    private static readonly long BufferedTraceCap = 64.KiB;

    [TestCase(false, 0L, 4)]
    [TestCase(false, long.MaxValue, 4)]
    [TestCase(false, 2L, 2)]
    [TestCase(true, 0L, 6)]
    public async Task Debug_traceCall_buffered_opcode_logs_are_capped_by_config(bool streamMode, long limit, int expectedCount)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        IJsonRpcConfig config = ctx.Blockchain.Container.Resolve<IJsonRpcConfig>();
        Dictionary<string, object> stateOverrides = new()
        {
            [TestItem.AddressC.ToString()] = new { code = "0x602a61ffff5360006000f3" }
        };
        object call = new { to = TestItem.AddressC.ToString(), gas = "0x186a0" };
        config.MaxBufferedTraceLogSize = 0;
        string unlimitedResponse = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            call, "latest", new { streamMode, enableMemory = true, stateOverrides });
        config.MaxBufferedTraceLogSize = BufferedTraceCap;
        string cappedResponse = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            call, "latest", new { streamMode, enableMemory = true, limit = JsonSerializer.SerializeToElement(limit), stateOverrides });

        JToken expected = JToken.Parse(unlimitedResponse)["result"]!;
        JArray entries = (JArray)expected["structLogs"]!;
        Assert.That(entries, Has.Count.EqualTo(6), unlimitedResponse);
        while (entries.Count > expectedCount)
            entries.RemoveAt(entries.Count - 1);

        JToken actual = JToken.Parse(cappedResponse);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual["error"], Is.Null, cappedResponse);
            Assert.That(JToken.DeepEquals(actual["result"], expected), Is.True, cappedResponse);
        }
    }

    [TestCase("null", null)]
    [TestCase("1", 1)]
    [TestCase("-1", -32602)]
    [TestCase("-9223372036854775808", -32602)]
    [TestCase("9223372036854775807", null)]
    [TestCase("\"1\"", -32602)]
    [TestCase("\"0x1\"", -32602)]
    [TestCase("1.0", -32602)]
    [TestCase("true", -32602)]
    [TestCase("9223372036854775808", -32602)]
    public async Task Debug_traceCall_opcode_logger_limit_input(string limitJson, int? expected)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        Dictionary<string, object> stateOverrides = new()
        {
            [TestItem.AddressC.ToString()] = new { code = "0x602a60005260206000f3" }
        };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest",
            new { limit = JsonSerializer.Deserialize<JsonElement>(limitJson), stateOverrides });
        JToken result = JToken.Parse(response);
        if (expected == -32602)
            Assert.That((int?)result["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidParams), response);
        else
            Assert.That((JArray?)result["result"]?["structLogs"], Has.Count.EqualTo(expected ?? 6), response);
    }

    [Test]
    public async Task Negative_opcode_logger_limit_is_rejected_by_the_step_limit_methods(
        [Values("debug_traceCall", "debug_traceTransaction", "debug_traceBlock", "debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values(null, "")] string? tracer)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        object options = new { tracer, limit = -1 };
        object[] parameters = method switch
        {
            "debug_traceCall" => [new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest", options],
            "debug_traceBlock" => ["0xc0", options],
            "debug_traceBlockByNumber" => ["latest", options],
            _ => [TestItem.KeccakA, options]
        };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, method, parameters);
        Assert.That((int?)JToken.Parse(response)["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidParams), response);
    }

    [TestCase("6000600060006000600073000000000000000000000000000000000000beef6000f1", 23000UL, "out of gas: out of gas")]
    [TestCase("600060006000600060017300000000000000000000000000000000000056786000f1", 29548UL, "out of gas: out of gas")]
    [TestCase("6001600055", 23306UL, "out of gas: not enough gas for reentrancy sentry")]
    [TestCase("6001600101", 21006UL, "out of gas")]
    public async Task Debug_traceCall_preserves_out_of_gas_reason(string bytecode, ulong gasLimit, string expectedError)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        string sender = TestItem.AddressA.ToString();
        string contract = TestItem.AddressC.ToString();
        const string balance = "0x100000000000000000000";
        Dictionary<string, object> stateOverrides = new()
        {
            [sender] = new { balance, code = "0x", nonce = "0x1" },
            [contract] = new { balance, code = "0x" + bytecode, nonce = "0x1", state = new Dictionary<string, string>() }
        };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { from = sender, to = contract, gas = $"0x{gasLimit:x}" }, "latest",
            new { tracer = "callTracer", stateOverrides });
        JToken result = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)result["result"]?["error"], Is.EqualTo(expectedError), response);
            Assert.That((string?)result["result"]?["gasUsed"], Is.EqualTo($"0x{gasLimit:x}"), response);
            Assert.That(result["error"], Is.Null, response);
        }
    }

    [Test]
    public async Task Debug_traceCall_named_tracer_ignores_opcode_logger_limit([Values(-1, 0, 1)] long limit)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        Dictionary<string, object> stateOverrides = new()
        {
            [TestItem.AddressC.ToString()] = new { code = "0x602a60005260206000f3" }
        };
        object call = new { to = TestItem.AddressC.ToString(), gas = "0x186a0" };
        string unlimited = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            call, "latest", new { tracer = "callTracer", stateOverrides });
        string limited = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            call, "latest", new { tracer = "callTracer", limit = JsonSerializer.SerializeToElement(limit), stateOverrides });

        Assert.That(JToken.DeepEquals(JToken.Parse(limited), JToken.Parse(unlimited)), Is.True, limited);
    }

    [TestCase(false, "60006000fd", 21006)]
    [TestCase(true, "60006000fd", 21006)]
    [TestCase(false, "fe", 100000)]
    [TestCase(true, "fe", 100000)]
    public async Task Debug_traceCall_failed_opcode_trace_reports_consumed_gas(bool streamMode, string code, long expectedGas)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        object? stateOverrides = JsonSerializer.Deserialize<object>(
            $$$"""{"{{{TestItem.AddressC}}}":{"code":"0x{{{code}}}"}}""");

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest", new { streamMode, stateOverrides });

        JToken result = JToken.Parse(response)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool?)result["failed"], Is.True);
            Assert.That((long?)result["gas"], Is.EqualTo(expectedGas));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Debug_traceCall_omits_empty_memory(bool streamMode)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        object? stateOverrides = JsonSerializer.Deserialize<object>(
            $$$"""{"{{{TestItem.AddressC}}}":{"code":"0x602a60005200"}}""");

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest",
            new { streamMode, enableMemory = true, stateOverrides });

        JArray entries = (JArray)JToken.Parse(response)["result"]!["structLogs"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries[0]["memory"], Is.Null);
            Assert.That(entries[1]["memory"], Is.Null);
            Assert.That(entries[2]["memory"], Is.Null);
            Assert.That((string?)entries[3]["memory"]?[0], Is.EqualTo("0x" + new string('0', 62) + "2a"));
        }
    }

    [TestCase(false, null)]
    [TestCase(true, null)]
    [TestCase(false, "callTracer")]
    [TestCase(true, "callTracer")]
    public async Task Debug_traceCall_rejects_pending(bool useBlockObject, string? tracer)
    {
        using Context ctx = await Context.Create();
        object blockParameter = useBlockObject ? new { blockNumber = "pending" } : "pending";

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, blockParameter, new { tracer });

        JToken result = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["result"], Is.Null);
            Assert.That((int?)result["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput));
            Assert.That((string?)result["error"]?["message"], Is.EqualTo("tracing on top of pending is not supported"));
        }
    }

    [Test]
    public async Task Debug_traceCall_runs_on_top_of_specified_block()
    {
        using Context ctx = await Context.Create();
        TestRpcBlockchain blockchain = ctx.Blockchain;

        Address address = Build.An.Address.TestObject;
        UInt256 balance = 100.Ether;

        await blockchain.AddFunds(address, balance / 2);
        await blockchain.AddFunds(address, balance / 2);
        Hash256 lastBlockHash = blockchain.BlockTree.Head!.Hash!;

        JsonRpcResponse response = await RpcTest.TestRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { from = $"{address}", to = $"{TestItem.AddressC}", value = balance.ToString("X") },
            $"{lastBlockHash}"
        );

        RpcTest.AssertSuccess(response);
    }

    [Test]
    public async Task Debug_traceCall_validates_requested_chain_id(
        [Values(null, false, true)] bool? mismatch, [Values(null, "callTracer")] string? tracer)
    {
        TestSpecProvider provider = new(Cancun.Instance);
        using Context ctx = await Context.Create(provider);
        ulong requested = mismatch == true ? provider.ChainId + 1 : provider.ChainId;
        Dictionary<string, object> transaction = new() { ["to"] = TestItem.AddressC.ToString(), ["gas"] = "0x186a0" };
        if (mismatch is not null) transaction["chainId"] = "0x" + requested.ToString("x");
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            transaction, "latest", new { tracer });
        JToken json = JToken.Parse(response);
        if (mismatch == true)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"]?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput));
                Assert.That(json["error"]?["message"]?.Value<string>(), Is.EqualTo($"chainId does not match node's (have={requested}, want={provider.ChainId})"));
            }
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null);
                Assert.That(json["result"], Is.Not.Null);
            }
        }
    }

    [TestCase(TxType.SetCode, null, null)]
    [TestCase(TxType.SetCode, null, "0x0")]
    [TestCase(TxType.Blob, "0x0", null)]
    [TestCase(TxType.Blob, "0x0", "0x0")]
    [TestCase(TxType.Blob, "0x1", null)]
    [TestCase(TxType.Blob, "0x1", "0x0")]
    public async Task Debug_traceCall_rejects_transaction_types_before_activation(TxType type, string? blobFeeCap, string? txIndex)
    {
        IReleaseSpec spec = type == TxType.SetCode ? Cancun.Instance : Shanghai.Instance;
        using Context ctx = await Context.Create(new TestSpecProvider(spec));
        Dictionary<string, object> call = new()
        {
            ["to"] = TestItem.AddressC.ToString(),
            ["gas"] = "0x186a0",
            ["type"] = "0x" + ((byte)type).ToString("x")
        };
        if (type == TxType.SetCode)
            call["authorizationList"] = new[] { new { chainId = "0x1", address = TestItem.AddressB.ToString(), nonce = "0x0", yParity = "0x0", r = "0x1", s = "0x1" } };
        else
        {
            call["maxFeePerBlobGas"] = blobFeeCap!;
            call["blobVersionedHashes"] = new[] { "0x01" + new string('0', 62) };
        }

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", call, "latest", new { txIndex });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null, response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo($"tracing failed: transaction type not supported: {(type == TxType.SetCode ? "setcode" : "blob")} tx (sender {Address.Zero})"), response);
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
        }
    }

    private static IEnumerable<TestCaseData> TraceCallFieldInferredForkGatingCases()
    {
        object[] authorizationList = [new { chainId = "0x1", address = TestItem.AddressB.ToString(), nonce = "0x0", yParity = "0x0", r = "0x1", s = "0x1" }];
        string[] blobHashes = ["0x01" + new string('0', 62)];
        string sender = Address.Zero.ToString();
        string Unsupported(string type) => $"tracing failed: transaction type not supported: {type} tx (sender {sender})";
        (string Name, IReleaseSpec Spec, Dictionary<string, object> Fields, string? Error)[] cases =
        [
            ("access_before_berlin", Istanbul.Instance, new() { ["accessList"] = Array.Empty<object>() }, Unsupported("access list")),
            ("access_at_berlin", Berlin.Instance, new() { ["accessList"] = Array.Empty<object>() }, null),
            ("blob_without_access_before_berlin", Istanbul.Instance, new() { ["blobVersionedHashes"] = blobHashes, ["maxFeePerBlobGas"] = "0x0" }, Unsupported("blob")),
            ("access_before_blob_fork", Istanbul.Instance, new() { ["accessList"] = Array.Empty<object>(), ["blobVersionedHashes"] = blobHashes, ["maxFeePerBlobGas"] = "0x0" }, Unsupported("access list")),
            ("authorization_without_access_before_berlin", Istanbul.Instance, new() { ["authorizationList"] = authorizationList }, Unsupported("setcode")),
            ("blob_fork_before_empty_hashes", Shanghai.Instance, new() { ["blobVersionedHashes"] = Array.Empty<string>() }, Unsupported("blob")),
            ("blobs_only_before_cancun_keeps_conversion_error", Shanghai.Instance, new() { ["blobs"] = new[] { "0x00" } }, "need at least 1 blob for a blob transaction"),
            ("blob_before_cancun", Shanghai.Instance, new() { ["blobVersionedHashes"] = blobHashes, ["maxFeePerBlobGas"] = "0x0" }, Unsupported("blob")),
            ("blob_at_cancun", Cancun.Instance, new() { ["blobVersionedHashes"] = blobHashes, ["maxFeePerBlobGas"] = "0x0" }, null),
            ("authorization_before_prague", Cancun.Instance, new() { ["authorizationList"] = authorizationList }, Unsupported("setcode")),
            ("authorization_at_prague", Prague.Instance, new() { ["authorizationList"] = authorizationList }, null),
            ("explicit_type_without_fields", Istanbul.Instance, new() { ["type"] = "0x4" }, null),
            ("dynamic_fees_before_london", Berlin.Instance, new() { ["maxFeePerGas"] = "0x0" }, "maxFeePerGas and maxPriorityFeePerGas are not valid before London is active"),
            ("fee_order_before_authorization_fork", Cancun.Instance, new() { ["authorizationList"] = authorizationList, ["maxFeePerGas"] = "0x1", ["maxPriorityFeePerGas"] = "0x2" },
                $"tracing failed: max priority fee per gas higher than max fee per gas: address {sender}, maxPriorityFeePerGas: 2, maxFeePerGas: 1"),
            ("priority_fee_without_fee_cap", Cancun.Instance, new() { ["maxPriorityFeePerGas"] = "0x3" },
                $"tracing failed: max priority fee per gas higher than max fee per gas: address {sender}, maxPriorityFeePerGas: 3, maxFeePerGas: 0"),
            ("zero_priority_fee_without_fee_cap", Cancun.Instance, new() { ["maxPriorityFeePerGas"] = "0x0" }, null),
            ("blob_recipient_before_empty_hashes", Cancun.Instance, new() { ["to"] = null!, ["input"] = "0x00", ["blobVersionedHashes"] = Array.Empty<string>() }, TxErrorMessages.TxMissingTo),
            ("blob_empty_hashes_at_cancun", Cancun.Instance, new() { ["blobVersionedHashes"] = Array.Empty<string>() }, "tracing failed: blob transaction missing blob hashes"),
            ("fee_order_before_empty_hashes", Cancun.Instance, new() { ["blobVersionedHashes"] = Array.Empty<string>(), ["maxFeePerGas"] = "0x1", ["maxPriorityFeePerGas"] = "0x2" },
                $"tracing failed: max priority fee per gas higher than max fee per gas: address {sender}, maxPriorityFeePerGas: 2, maxFeePerGas: 1"),
            ("authorization_fork_before_empty_list", Cancun.Instance, new() { ["authorizationList"] = Array.Empty<object>() }, Unsupported("setcode")),
            ("blob_recipient_before_london", Berlin.Instance, new() { ["to"] = null!, ["input"] = "0x00", ["blobVersionedHashes"] = blobHashes, ["maxFeePerGas"] = "0x1" }, TxErrorMessages.TxMissingTo),
            ("authorization_recipient_before_london", Berlin.Instance, new() { ["to"] = null!, ["input"] = "0x00", ["authorizationList"] = authorizationList, ["maxFeePerGas"] = "0x1" }, TxErrorMessages.NotAllowedCreateTransaction),
            ("blob_recipient_before_fork", Shanghai.Instance, new() { ["to"] = null!, ["input"] = "0x00", ["blobVersionedHashes"] = blobHashes }, TxErrorMessages.TxMissingTo),
            ("authorization_recipient_before_fork", Cancun.Instance, new() { ["to"] = null!, ["input"] = "0x00", ["authorizationList"] = authorizationList }, TxErrorMessages.NotAllowedCreateTransaction),
            ("unsupported_type_sender_checksum", Cancun.Instance, new() { ["from"] = TestItem.AddressA.ToString(), ["authorizationList"] = authorizationList },
                "tracing failed: transaction type not supported: setcode tx (sender 0xb7705aE4c6F81B66cdB323C65f4E8133690fC099)"),
            ("priority_fee_sender_checksum", Cancun.Instance, new() { ["from"] = TestItem.AddressA.ToString(), ["authorizationList"] = authorizationList, ["maxFeePerGas"] = "0x1", ["maxPriorityFeePerGas"] = "0x2" },
                "tracing failed: max priority fee per gas higher than max fee per gas: address 0xb7705aE4c6F81B66cdB323C65f4E8133690fC099, maxPriorityFeePerGas: 2, maxFeePerGas: 1")
        ];
        foreach ((string name, IReleaseSpec spec, Dictionary<string, object> fields, string? error) in cases)
            foreach (bool streamMode in new[] { false, true })
                yield return new TestCaseData(spec, fields, error, streamMode).SetName($"{{m}}_{name}_{(streamMode ? "streamed" : "buffered")}");
    }

    [TestCaseSource(nameof(TraceCallFieldInferredForkGatingCases))]
    public async Task Debug_traceCall_field_inferred_fork_gating(IReleaseSpec spec, Dictionary<string, object> fields, string? expectedError, bool streamMode)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streamMode })
            .Build(new TestSpecProvider(spec));
        Dictionary<string, object> call = [with(fields)];
        call.TryAdd("from", Address.Zero.ToString());
        call.TryAdd("to", TestItem.AddressC.ToString());
        call.TryAdd("gas", "0x493e0");

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest");

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            if (expectedError is not null)
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo(expectedError), response);
                Assert.That(json["result"], Is.Null, response);
            }
            else
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((bool?)json["result"]?["failed"], Is.False, response);
                Assert.That((long?)json["result"]?["gas"], Is.GreaterThanOrEqualTo(21000), response);
            }
        }
    }

    [Test]
    public async Task Debug_traceCall_field_inferred_fork_gating_uses_effective_block(
        [Values(99UL, 100UL)] ulong number, [Values] bool streamMode)
    {
        CustomSpecProvider specs = new(((ForkActivation)0, Istanbul.Instance), ((ForkActivation)100, Berlin.Instance));
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streamMode })
            .Build(specs);

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = "0x186a0", accessList = Array.Empty<object>() }, "latest",
            new { blockOverrides = new { number = "0x" + number.ToString("x") } });

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            if (number < 100)
            {
                Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That((string?)json["error"]?["message"], Is.EqualTo($"tracing failed: transaction type not supported: access list tx (sender {Address.Zero})"), response);
                Assert.That(json["result"], Is.Null, response);
            }
            else
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((bool?)json["result"]?["failed"], Is.False, response);
            }
        }
    }

    [Test]
    public async Task Debug_traceCall_field_inferred_fork_gating_checks_effective_base_fee([Values] bool streamMode, [Values] bool checksumSender)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streamMode })
            .Build(new TestSpecProvider(Cancun.Instance));

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { from = (checksumSender ? TestItem.AddressA : Address.Zero).ToString(), to = TestItem.AddressC.ToString(), gas = "0x186a0", maxFeePerGas = "0x1", authorizationList = Array.Empty<object>() }, "latest",
            new { blockOverrides = new { baseFeePerGas = "0x2" } });

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo($"tracing failed: max fee per gas less than block base fee: address {(checksumSender ? "0xb7705aE4c6F81B66cdB323C65f4E8133690fC099" : Address.Zero.ToString())}, maxFeePerGas: 1, baseFee: 2"), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    private static IEnumerable<TestCaseData> UnsupportedBlockOverrides()
    {
        (string Json, string? Error, int? Code)[] cases =
        [
            ("{\"beaconRoot\":\"0x0000000000000000000000000000000000000000000000000000000000000000\"}", BlockOverride.BeaconRootNotSupported, ErrorCodes.InvalidParams),
            ("{\"withdrawals\":[]}", BlockOverride.WithdrawalsNotSupported, ErrorCodes.InvalidParams),
            ("{\"beaconRoot\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"withdrawals\":[]}", BlockOverride.BeaconRootNotSupported, ErrorCodes.InvalidParams),
            ("{\"beaconRoot\":null,\"withdrawals\":null}", null, null)
        ];
        foreach ((string json, string? error, int? code) in cases)
            foreach (string? tracer in new string?[] { null, "callTracer" })
                yield return new TestCaseData(json, error, code, tracer);
    }

    [TestCaseSource(nameof(UnsupportedBlockOverrides))]
    public async Task Debug_traceCall_validates_unsupported_block_overrides(string overrides, string? expectedError, int? expectedCode, string? tracer)
    {
        using Context ctx = await Context.Create();
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest",
            new { tracer, blockOverrides = JsonSerializer.Deserialize<JsonElement>(overrides) });
        JToken json = JToken.Parse(response);
        if (expectedError is null)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null);
                Assert.That(json["result"], Is.Not.Null);
            }
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"]?["code"]?.Value<int>(), Is.EqualTo(expectedCode));
                Assert.That(json["error"]?["message"]?.Value<string>(), Is.EqualTo(expectedError));
            }
        }
    }

    [TestCase("0x4a60005260206000f3", "blobBaseFee", "0x9", null)]
    [TestCase("0x4a60005260206000f3", "blobBaseFee", "0x9", "0x0")]
    [TestCase("0x4460005260206000f3", "prevRandao", "0x0000000000000000000000000000000000000000000000000000000000000000", null)]
    [TestCase("0x4460005260206000f3", "prevRandao", "0x0000000000000000000000000000000000000000000000000000000000000000", "0x0")]
    [TestCase("0x4460005260206000f3", "prevRandao", "0x0000000000000000000000000000000000000000000000000000000000000009", null)]
    [TestCase("0x4460005260206000f3", "prevRandao", "0x0000000000000000000000000000000000000000000000000000000000000009", "0x0")]
    public async Task Debug_traceCall_applies_execution_context_override(string code, string field, string value, string? txIndex)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        ctx.Blockchain.BlockTree.Head!.Header.ExcessBlobGas = 0;
        const string address = "0xc200000000000000000000000000000000000000";
        object stateOverrides = JsonSerializer.Deserialize<object>("{\"" + address + "\":{\"code\":\"" + code + "\"}}")!;
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = address, gas = "0x186a0" }, "latest",
            new { stateOverrides, blockOverrides = new Dictionary<string, string> { [field] = value }, txIndex });
        JToken result = JToken.Parse(response)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["failed"]!.Value<bool>(), Is.False);
            Assert.That(ParseReturnValue(response).ToUInt256(), Is.EqualTo(Bytes.FromHexString(value).ToUInt256()));
        }
    }

    [Test]
    public async Task Call_resolves_blockhash_from_the_base_block_under_a_number_override(
        [Values("eth_call", "debug_traceCall", "debug_traceCall at index")] string mode,
        [Values(1, 10)] int offset,
        [Values(0, 1)] int depth)
    {
        using Context ctx = await Context.Create();
        BlockHeader head = ctx.Blockchain.BlockTree.Head!.Header;
        ulong queried = head.Number - (ulong)depth;
        const string address = "0xc200000000000000000000000000000000000000";
        byte[] code = Prepare.EvmCode.PushData(queried).Op(Instruction.BLOCKHASH)
            .PushData(0).Op(Instruction.MSTORE).PushData(32).PushData(0).Op(Instruction.RETURN).Done;
        object stateOverrides = new Dictionary<string, object> { [address] = new { code = code.ToHexString(true) } };
        object blockOverrides = new { number = $"0x{head.Number + (ulong)offset:x}" };
        object call = new { to = address, gas = "0x186a0" };

        string response = mode == "eth_call"
            ? await RpcTest.TestSerializedRequest(ctx.Blockchain.EthRpcModule, "eth_call", call, "latest", stateOverrides, blockOverrides)
            : await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", call, "latest",
                new { stateOverrides, blockOverrides, txIndex = mode == "debug_traceCall" ? null : "0x0" });

        // As in Geth, only debug_traceCall serves the base block's own hash, and only to its immediate successor (go-ethereum#32175).
        byte[] expected = depth == 0 && (offset != 1 || mode == "eth_call") ? new byte[32] : ctx.Blockchain.BlockTree.FindHeader(queried, BlockTreeLookupOptions.None)!.Hash!.BytesToArray();
        byte[] actual = mode == "eth_call" ? Bytes.FromHexString(JToken.Parse(response)["result"]!.Value<string>()!) : ParseReturnValue(response);
        Assert.That(actual, Is.EqualTo(expected), response);
    }

    [Test]
    public async Task Debug_traceCall_mux_accepts_empty_configuration([Values(null, "null", "{}")] string? config)
    {
        using Context ctx = await Context.Create();
        Dictionary<string, object> options = new() { ["tracer"] = "muxTracer" };
        if (config is not null) options["tracerConfig"] = JsonSerializer.Deserialize<JsonElement>(config);

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest", options);

        Assert.That(JToken.Parse(response)["result"], Is.EqualTo(JObject.Parse("{}")).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Debug_traceCall_mux_matches_individual_native_and_nested_tracers([Values(null, "0x0")] string? txIndex)
    {
        using Context ctx = await Context.Create();
        Dictionary<string, object> children = new()
        {
            ["callTracer"] = new { withLog = true },
            ["prestateTracer"] = new { includeEmpty = true },
            ["4byteTracer"] = new { },
            ["muxTracer"] = new { noopTracer = new { } }
        };
        object stateOverrides = new Dictionary<string, object>
        {
            [TestItem.AddressC.ToString()] = new { code = "0x60006000a000" }
        };
        object transaction = new { to = TestItem.AddressC.ToString(), gas = "0x186a0" };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", transaction,
            "latest", new { tracer = "muxTracer", tracerConfig = children, stateOverrides, txIndex });
        JToken result = JToken.Parse(response)["result"]!;

        foreach ((string tracer, object tracerConfig) in children)
        {
            string individual = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", transaction,
                "latest", new { tracer, tracerConfig, stateOverrides, txIndex });
            Assert.That(result[tracer], Is.EqualTo(JToken.Parse(individual)["result"]).Using(JToken.EqualityComparer), tracer);
        }
        Assert.That(result["callTracer"]!["logs"]![0]!["index"]!.Value<string>(), Is.EqualTo("0x0"));
    }

    [Test]
    public async Task Debug_traceCall_mux_keeps_each_javascript_engine_selected()
    {
        using Context ctx = await Context.Create();
        const string first = "{step:function(log){this.address=toHex(log.contract.getAddress());},fault:function(){},result:function(ctx){return {address:this.address,from:toHex(ctx.from),value:ctx.value.toString(10)};}}";
        const string second = "{setup:function(config){this.config=JSON.parse(config);},step:function(log){this.balance=log.stack.length() ? log.stack.peek(0).toString(10) : '0';},fault:function(){},result:function(ctx,db){return {balance:this.balance,from:toHex(ctx.from),nonce:db.getNonce(ctx.from),config:this.config};}}";
        Dictionary<string, object> children = new()
        {
            [first] = new { },
            ["muxTracer"] = new Dictionary<string, object> { [second] = new { enabled = true } },
            ["noopTracer"] = new { }
        };
        object stateOverrides = new Dictionary<string, object>
        {
            [TestItem.AddressC.ToString()] = new { code = "0x600100" }
        };
        object transaction = new { to = TestItem.AddressC.ToString(), gas = "0x186a0" };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", transaction,
            "latest", new { tracer = "muxTracer", tracerConfig = children, stateOverrides });
        JToken result = JToken.Parse(response)["result"]!;
        string batch = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCallMany",
            new[] { new { transactions = new[] { transaction, transaction } } }, "latest",
            new { tracer = "muxTracer", tracerConfig = children, stateOverrides });
        Assert.That(JToken.Parse(batch)["result"]?[0], Is.EqualTo(new JArray(result, result)).Using(JToken.EqualityComparer), batch);

        foreach ((string tracer, object tracerConfig) in children)
        {
            string individual = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", transaction,
                "latest", new { tracer, tracerConfig, stateOverrides });
            Assert.That(result[tracer], Is.EqualTo(JToken.Parse(individual)["result"]).Using(JToken.EqualityComparer), tracer);
        }
    }

    [TestCase("{ ) }", "SyntaxError: Unexpected token ')'", false)]
    [TestCase("{ ) }", "SyntaxError: Unexpected token ')'", true)]
    [TestCase("unknownTracer", "ReferenceError: unknownTracer is not defined at <eval>:1:2(0)", false)]
    [TestCase("unknownTracer", "ReferenceError: unknownTracer is not defined at <eval>:1:2(0)", true)]
    [TestCase("_unknownTracer", "ReferenceError: _unknownTracer is not defined at <eval>:1:2(0)", false)]
    [TestCase("_unknownTracer", "ReferenceError: _unknownTracer is not defined at <eval>:1:2(0)", true)]
    [TestCase("$unknownTracer", "ReferenceError: $unknownTracer is not defined at <eval>:1:2(0)", false)]
    [TestCase("$unknownTracer", "ReferenceError: $unknownTracer is not defined at <eval>:1:2(0)", true)]
    [TestCase(" unknownTracer ", "ReferenceError: unknownTracer is not defined at <eval>:1:3(0)", false)]
    [TestCase(" unknownTracer ", "ReferenceError: unknownTracer is not defined at <eval>:1:3(0)", true)]
    [TestCase("CreateUint8ArrayCode", "ReferenceError: CreateUint8ArrayCode is not defined at <eval>:1:2(0)", false)]
    [TestCase("CreateUint8ArrayCode", "ReferenceError: CreateUint8ArrayCode is not defined at <eval>:1:2(0)", true)]
    [TestCase("tracers.callTracer", "ReferenceError: tracers is not defined", false)]
    [TestCase("tracers.callTracer", "ReferenceError: tracers is not defined", true)]
    [TestCase("tracers['callTracer']", "ReferenceError: tracers is not defined", false)]
    [TestCase("tracers['callTracer']", "ReferenceError: tracers is not defined", true)]
    [TestCase("OpcountTracer", "ReferenceError: OpcountTracer is not defined at <eval>:1:2(0)", false)]
    [TestCase("OpcountTracer", "ReferenceError: OpcountTracer is not defined at <eval>:1:2(0)", true)]
    [TestCase("OpcountTracer.JS", "ReferenceError: OpcountTracer is not defined", false)]
    [TestCase("OpcountTracer.JS", "ReferenceError: OpcountTracer is not defined", true)]
    [TestCase("toHex", "trace object must expose a function result()", false)]
    [TestCase("toHex", "trace object must expose a function result()", true)]
    [TestCase("{}", "trace object must expose a function result()", false)]
    [TestCase("{}", "trace object must expose a function result()", true)]
    [TestCase("{result:1,fault:function(){}}", "trace object must expose a function result()", false)]
    [TestCase("{result:1,fault:function(){}}", "trace object must expose a function result()", true)]
    [TestCase("{result:function(){return 7;}}", "trace object must expose a function fault()", false)]
    [TestCase("{result:function(){return 7;}}", "trace object must expose a function fault()", true)]
    [TestCase("{result:function(){},fault:1}", "trace object must expose a function fault()", false)]
    [TestCase("{result:function(){},fault:1}", "trace object must expose a function fault()", true)]
    [TestCase("{result:function(){},fault:function(){},enter:function(){},exit:1}", "trace object must expose either both or none of enter() and exit()", false)]
    [TestCase("{result:function(){},fault:function(){},enter:function(){},exit:1}", "trace object must expose either both or none of enter() and exit()", true)]
    [TestCase("{result:{},fault:function(){}}", "trace object must expose a function result()", false)]
    [TestCase("{result:{},fault:function(){}}", "trace object must expose a function result()", true)]
    [TestCase("{result:function(){},fault:[]}", "trace object must expose a function fault()", false)]
    [TestCase("{result:function(){},fault:[]}", "trace object must expose a function fault()", true)]
    public async Task Debug_traceCall_javascript_selector_errors(string tracer, string message, bool mux)
    {
        using Context ctx = await Context.Create();
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [tracer] = new { } }) }
            : new { tracer };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest", options);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null);
            Assert.That(json["error"]!["code"]!.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput));
            Assert.That(json["error"]!["message"]!.Value<string>(), Is.EqualTo(message));
            Assert.That(json["error"]!["data"], Is.Null);
        }
    }

    [Test]
    public async Task Debug_traceCall_javascript_builtin_extension_is_case_insensitive(
        [Values("opcountTracer.js", "opcountTracer.JS", " opcountTracer.Js ", "opcountTracer.jS")] string tracer,
        [Values] bool mux)
    {
        using Context ctx = await Context.Create();
        object stateOverrides = new Dictionary<string, object> { [TestItem.AddressC.ToString()] = new { code = "0x600100" } };
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [tracer] = new { } }), stateOverrides }
            : new { tracer, stateOverrides };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest", options);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((mux ? json["result"]?[tracer] : json["result"])?.Value<int>(), Is.EqualTo(2), response);
        }
    }

    [TestCase("({fault:function(){},result:function(){return 7;}})", false)]
    [TestCase("({fault:function(){},result:function(){return 7;}})", true)]
    [TestCase("Object.create({fault:function(){},result:function(){return 7;}})", false)]
    [TestCase("Object.create({fault:function(){},result:function(){return 7;}})", true)]
    [TestCase("{fault:function(){},result:function(){return 7;},step:1,enter:1,exit:1,setup:1}", false)]
    [TestCase("{fault:function(){},result:function(){return 7;},step:1,enter:1,exit:1,setup:1}", true)]
    [TestCase("{fault:function(){},result:function(){return 7;},setup:{}}", false)]
    [TestCase("{fault:function(){},result:function(){return 7;},setup:{}}", true)]
    public async Task Debug_traceCall_javascript_selector_expressions(string tracer, bool mux)
    {
        using Context ctx = await Context.Create();
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [tracer] = new { } }) }
            : new { tracer };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest", options);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null);
            Assert.That((mux ? json["result"]![tracer] : json["result"])!.Value<int>(), Is.EqualTo(7));
        }
    }

    [Test]
    public async Task Debug_traceCall_javascript_retains_selected_callbacks(
        [Values("accessor-order", "selected-result", "function-alias")] string scenario, [Values] bool mux)
    {
        (string tracer, string expected) = scenario switch
        {
            "accessor-order" => ("""
                {events:[],
                 get result(){this.events.push('result');return function(){this.events.push('result-call');return this.events.join(',');};},
                 get fault(){this.events.push('fault');return function(){};},
                 get step(){this.events.push('step');return function(){};},
                 get enter(){this.events.push('enter');return function(){};},
                 get exit(){this.events.push('exit');return function(){};},
                 get setup(){this.events.push('setup');return function(){this.events.push('setup-call');};}}
                """, "result,fault,step,enter,exit,setup,setup-call,result-call"),
            "selected-result" => ("""
                {reads:0,get result(){return ++this.reads===1
                    ? function(){return 'retained';}:function(){return 'reselected';};},fault:function(){}}
                """, "retained"),
            "function-alias" => ("""
                (function(){function tracer(){return 'aliased';}tracer.result=tracer;tracer.fault=tracer;return tracer;})()
                """, "aliased"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        using Context ctx = await Context.Create();
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [tracer] = new { } }) }
            : new { tracer };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest", options);
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((mux ? json["result"]![tracer] : json["result"])!.Value<string>(), Is.EqualTo(expected), response);
        }
    }

    [Test]
    public async Task Debug_trace_runs_javascript_tracer_code_only_when_enabled(
        [Values("debug_traceCall", "debug_traceCallMany", "debug_simulateV1", "debug_traceTransaction",
            "debug_traceTransactionByBlockhashAndIndex", "debug_traceTransactionByBlockAndIndex",
            "debug_traceTransactionInBlockByHash", "debug_traceTransactionInBlockByIndex",
            "debug_traceBlock", "debug_traceBlockByNumber", "debug_traceBlockByHash")] string method,
        [Values] bool muxChild,
        [Values] bool enabled)
    {
        using Context context = await Context.Create();
        context.Blockchain.RpcConfig.EnableInlineJsTracers = enabled;
        Transaction transaction = await AddBlockWithTransfer(context);
        Block block = context.Blockchain.BlockTree.Head!;
        string blockRlp = Nethermind.Serialization.Rlp.Rlp.Encode(block).ToHexString(true);
        const string code = "{fault:function(){},result:function(){return 'ran';}}";
        object options = muxChild
            ? new { tracer = "muxTracer", tracerConfig = new Dictionary<string, object> { [code] = new { } } }
            : new { tracer = code };
        object call = new { to = TestItem.AddressC.ToString() };
        object[] parameters = method switch
        {
            "debug_traceCall" => [call, "latest", options],
            "debug_traceCallMany" => [new[] { new { transactions = new[] { call } } }, "latest", options],
            "debug_simulateV1" => [new { blockStateCalls = new[] { new { calls = new[] { call } } } }, "latest", options],
            "debug_traceTransaction" => [transaction.Hash!, options],
            "debug_traceTransactionByBlockhashAndIndex" => [block.Hash!, "0x0", options],
            "debug_traceTransactionByBlockAndIndex" => ["latest", "0x0", options],
            "debug_traceTransactionInBlockByHash" => [blockRlp, transaction.Hash!, options],
            "debug_traceTransactionInBlockByIndex" => [blockRlp, "0x0", options],
            "debug_traceBlock" => [blockRlp, options],
            "debug_traceBlockByNumber" => ["latest", options],
            _ => [block.Hash!, options]
        };
        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Contains("\"ran\""), Is.EqualTo(enabled), response);
            Assert.That(response.Contains("JsonRpc.EnableInlineJsTracers"), Is.EqualTo(!enabled), response);
            if (!enabled) Assert.That(response, Does.Contain("\"code\":-32602"));
        }
    }

    [Test]
    public async Task Inline_tracer_rejection_precedes_target_validation(
        [Values("debug_traceBadBlock", "debug_traceTransaction", "debug_traceTransactionByBlockhashAndIndex",
            "debug_traceTransactionByBlockAndIndex", "debug_traceTransactionInBlockByHash",
            "debug_traceTransactionInBlockByIndex", "debug_traceCall", "debug_simulateV1")] string method)
    {
        using Context context = await Context.Create();
        context.Blockchain.RpcConfig.EnableInlineJsTracers = false;
        const string source = "{result:function(){return 1;}}";
        object options = new { tracer = source };
        object[] parameters = method switch
        {
            "debug_traceTransactionByBlockhashAndIndex" => [TestItem.KeccakF, "0x0", options],
            "debug_traceTransactionByBlockAndIndex" => ["0x100000", "0x0", options],
            "debug_traceTransactionInBlockByHash" => ["0xc0", TestItem.KeccakF, options],
            "debug_traceTransactionInBlockByIndex" => ["0xc0", "0x0", options],
            "debug_traceCall" => [new { to = TestItem.AddressC.ToString(), chainId = "0x123456" }, "latest", options],
            "debug_simulateV1" => [new { blockStateCalls = new[] { new { calls = new[] { new { to = TestItem.AddressC.ToString() } } } } }, "0x100000", options],
            _ => [TestItem.KeccakF, options]
        };

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, method, parameters);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Does.Contain("JsonRpc.EnableInlineJsTracers"));
            Assert.That(response, Does.Not.Contain(source));
            Assert.That(JToken.Parse(response)["error"]?["code"]?.Value<int>(), Is.EqualTo(-32602), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_identifies_a_mistyped_native_tracer()
    {
        using Context context = await Context.Create();
        context.Blockchain.RpcConfig.EnableInlineJsTracers = false;

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest", new { tracer = "calltracer" });

        Assert.That(response, Does.Contain("calltracer").And.Contain("case-sensitive"));
    }

    [Test]
    public async Task Debug_traceCall_checks_inline_siblings_before_validating_the_call()
    {
        using Context context = await Context.Create();
        context.Blockchain.RpcConfig.EnableInlineJsTracers = false;
        JsonElement config = JsonSerializer.Deserialize<JsonElement>("""{"opcountTracer":{},"{result:function(){return 1;}}":{}}""");

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), chainId = "0x123456" }, "latest", new { tracer = "muxTracer", tracerConfig = config });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Does.Contain("JsonRpc.EnableInlineJsTracers"));
            Assert.That(JToken.Parse(response)["error"]?["code"]?.Value<int>(), Is.EqualTo(-32602), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_uses_the_last_nested_mux_configuration([Values] bool inlineLast)
    {
        using Context context = await Context.Create();
        context.Blockchain.RpcConfig.EnableInlineJsTracers = false;
        const string inline = """{"{result:function(){return 1;}}":{}}""";
        const string shipped = """{"opcountTracer":{}}""";
        JsonElement config = JsonSerializer.Deserialize<JsonElement>(
            $$"""{"muxTracer":{{(inlineLast ? shipped : inline)}},"muxTracer":{{(inlineLast ? inline : shipped)}}}""");

        string response = await RpcTest.TestSerializedRequest(context.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), chainId = inlineLast ? "0x123456" : null }, "latest", new { tracer = "muxTracer", tracerConfig = config });

        if (inlineLast)
            Assert.That(response, Does.Contain("JsonRpc.EnableInlineJsTracers"));
        else
            Assert.That(JToken.Parse(response)["result"]?["muxTracer"]?["opcountTracer"]?.Value<int>(), Is.Zero, response);
    }

    [Test]
    public async Task Debug_traceCall_default_config_rejects_inline_code_and_runs_shipped_tracers()
    {
        using TestRpcBlockchain blockchain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig()).Build();
        object call = new { to = TestItem.AddressC.ToString() };

        string inline = await RpcTest.TestSerializedRequest(blockchain.DebugRpcModule, "debug_traceCall",
            call, "latest", new { tracer = "{result:function(){return 1;}}" });
        string shipped = await RpcTest.TestSerializedRequest(blockchain.DebugRpcModule, "debug_traceCall",
            call, "latest", new { tracer = "opcountTracer" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(inline)["error"]?["code"]?.Value<int>(), Is.EqualTo(-32602), inline);
            Assert.That(inline, Does.Contain("JsonRpc.EnableInlineJsTracers"));
            Assert.That(shipped, Is.EqualTo("""{"jsonrpc":"2.0","result":0,"id":67}"""));
        }
    }

    [TestCase("[]", "json: cannot unmarshal array into Go value of type map[string]jsontext.Value")]
    [TestCase("1", "json: cannot unmarshal number into Go value of type map[string]jsontext.Value")]
    [TestCase("true", "json: cannot unmarshal bool into Go value of type map[string]jsontext.Value")]
    [TestCase("\"x\"", "json: cannot unmarshal string into Go value of type map[string]jsontext.Value")]
    [TestCase("{\"prestateTracer\":{\"diffMode\":true,\"includeEmpty\":true}}", "cannot use diffMode with includeEmpty")]
    [TestCase("{\"\":{}}", "SyntaxError: SyntaxError: (anonymous): Line 1:3 Unexpected token )")]
    public async Task Debug_traceCall_mux_rejects_invalid_configuration(string config, string message)
    {
        using Context ctx = await Context.Create();
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest",
            new { tracer = "muxTracer", tracerConfig = JsonSerializer.Deserialize<JsonElement>(config) });
        JToken json = JToken.Parse(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["result"], Is.Null);
            Assert.That(json["error"]!["code"]!.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput));
            Assert.That(json["error"]!["message"]!.Value<string>(), Is.EqualTo(message));
        }
    }

    [TestCase("invalid-data", false)]
    [TestCase("invalid-data", true)]
    [TestCase("argument", false)]
    [NonParallelizable]
    public async Task Debug_traceCall_native_constructor_failures_are_not_selector_errors(string failureKind, bool serialized)
    {
        using Context ctx = await Context.Create();
        Exception failure = failureKind == "invalid-data"
            ? new InvalidDataException("native constructor sentinel")
            : new ArgumentException("trace object must expose a function result()");
        int constructions = 0;
        string name = $"native-selector-boundary-{Guid.NewGuid():N}";
        System.Collections.IDictionary registrations = (System.Collections.IDictionary)typeof(Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.GethLikeNativeTracerFactory)
            .GetField("_tracers", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.GethLikeNativeTracerFactory.RegisterTracer(name, (_, _, _, _) =>
        {
            constructions++;
            throw failure;
        });
        try
        {
            if (serialized)
            {
                string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
                    new { to = TestItem.AddressC.ToString() }, "latest", new { tracer = name });
                JToken json = JToken.Parse(response);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InternalError), response);
                    Assert.That((string?)json["error"]?["message"], Is.EqualTo("Internal error"), response);
                    Assert.That(json["result"], Is.Null, response);
                }
            }
            else
            {
                Assert.That(() => ctx.DebugRpcModule.debug_traceCall(
                    new Nethermind.Facade.Eth.RpcTransaction.LegacyTransactionForRpc { To = TestItem.AddressC },
                    Nethermind.Blockchain.Find.BlockParameter.Latest, new GethTraceOptions { Tracer = name }), Throws.Exception.SameAs(failure));
            }
            Assert.That(constructions, Is.EqualTo(1));
        }
        finally
        {
            registrations.Remove(name);
        }
        Assert.That(Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.GethLikeNativeTracerFactory.IsNativeTracer(name), Is.False);
    }

    [Test]
    [NonParallelizable]
    public async Task Debug_traceCall_mux_disposes_started_native_children_when_initialization_fails()
    {
        using Context ctx = await Context.Create();
        int disposed = 0;
        string name = "mux_disposal_" + Guid.NewGuid().ToString("N");
        Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.GethLikeNativeTracerFactory.RegisterTracer(name,
            (options, _, _, _) => new MuxDisposalTracer(options, () => disposed++));
        Dictionary<string, object> children = new()
        {
            [name] = new { },
            ["prestateTracer"] = new { diffMode = true, includeEmpty = true }
        };

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest", new { tracer = "muxTracer", tracerConfig = children });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(response)["error"]!["message"]!.Value<string>(), Is.EqualTo("cannot use diffMode with includeEmpty"));
            Assert.That(disposed, Is.EqualTo(1));
        }
    }

    private sealed class MuxDisposalTracer(GethTraceOptions options, Action disposed, bool failResult = false)
        : Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.GethLikeNativeTxTracer(options)
    {
        public override GethLikeTxTrace BuildResult() => failResult
            ? throw new InvalidDataException("mux child result failure")
            : base.BuildResult();

        public override void Dispose() => disposed();
    }

    [Test]
    [NonParallelizable]
    public async Task Debug_traceCall_mux_releases_children_when_a_child_fails([Values] bool resultFailure)
    {
        using Context ctx = await Context.Create();
        int disposed = 0;
        string first = "mux_disposal_first_" + Guid.NewGuid().ToString("N");
        string failing = "mux_disposal_failing_" + Guid.NewGuid().ToString("N");
        Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.GethLikeNativeTracerFactory.RegisterTracer(first,
            (options, _, _, _) => new MuxDisposalTracer(options, () => disposed++));
        Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.GethLikeNativeTracerFactory.RegisterTracer(failing,
            (options, _, _, _) => new MuxDisposalTracer(options, () => disposed++, failResult: true));
        Dictionary<string, object> children = new()
        {
            [first] = new { },
            [resultFailure ? failing : "prestateTracer"] = resultFailure ? new { } : new { diffMode = true, includeEmpty = true }
        };

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString() }, "latest", new { tracer = "muxTracer", tracerConfig = children });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(response)["error"], Is.Not.Null);
            Assert.That(disposed, Is.EqualTo(resultFailure ? 2 : 1));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Debug_traceCall_mux_releases_engines_when_a_child_fails([Values] bool resultFailure)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        const string first = "{step:function(){},fault:function(){},result:function(){return {};}}";
        const string failing = "{step:function(){},fault:function(){},result:function(){throw Error('mux child result failure');}}";
        List<GethLikeBlockJavaScriptTracer> children = [];
        List<Microsoft.ClearScript.V8.V8Runtime> runtimes = [];
        List<Engine> engines = [];
        GethTraceOptions options = new()
        {
            TracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [first] = new { }, [failing] = new { } })
        };
        Func<GethTraceOptions, IBlockTracer<GethLikeTxTrace>> createChild = childOptions =>
        {
            if (!resultFailure && children.Count == 1) throw new ArgumentException("child construction failure");
            GethLikeBlockJavaScriptTracer child = (GethLikeBlockJavaScriptTracer)Nethermind.Consensus.Tracing.GethStyleTracer.CreateOptionsTracer(
                ctx.Blockchain.BlockTree.Head!.Header, childOptions, ctx.Blockchain.MainProcessingContext.WorldState, ctx.Blockchain.SpecProvider);
            children.Add(child);
            runtimes.Add(Field<Microsoft.ClearScript.V8.V8Runtime>(Field<object>(child, "_runtime"), "_runtime"));
            return child;
        };
        Type muxType = typeof(Nethermind.Consensus.Tracing.GethStyleTracer).Assembly.GetType("Nethermind.Consensus.Tracing.GethLikeBlockMuxTracer", throwOnError: true)!;
        IBlockTracer<GethLikeTxTrace>? mux = null;
        try
        {
            if (!resultFailure)
            {
                System.Reflection.TargetInvocationException? failure = Assert.Throws<System.Reflection.TargetInvocationException>(() => CreateMux());
                Assert.That(failure!.InnerException, Is.TypeOf<ArgumentException>().With.Message.EqualTo("child construction failure"));
            }
            else
            {
                mux = CreateMux();
                mux.StartNewBlockTrace(Build.A.Block.TestObject);
                mux.StartNewTxTrace(Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithTo(TestItem.AddressB).TestObject);
                foreach (GethLikeBlockJavaScriptTracer child in children)
                    engines.Add(Field<Engine>(Field<object>(child, "_currentTxTracer"), "_engine"));
                Assert.That(() => mux.EndTxTrace(), Throws.Exception.With.Message.Contains("mux child result failure"));
            }
        }
        finally
        {
            (mux as IDisposable)?.Dispose();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runtimes.Count, Is.EqualTo(resultFailure ? 2 : 1));
            Assert.That(engines.Count, Is.EqualTo(resultFailure ? 2 : 0));
            foreach (Microsoft.ClearScript.V8.V8Runtime runtime in runtimes)
                Assert.That(() => { using Microsoft.ClearScript.V8.V8ScriptEngine engine = runtime.CreateScriptEngine(); }, Throws.TypeOf<ObjectDisposedException>());
            foreach (Engine engine in engines)
                Assert.That(() => engine.CreateTracer(first), Throws.TypeOf<ObjectDisposedException>());
        }

        IBlockTracer<GethLikeTxTrace> CreateMux() => (IBlockTracer<GethLikeTxTrace>)Activator.CreateInstance(muxType,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, [options, createChild], null)!;
        static T Field<T>(object instance, string name) => (T)instance.GetType()
            .GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(instance)!;
    }

    [Test]
    public async Task Debug_traceCall_rejects_prestate_diff_with_include_empty([Values(null, "0x0")] string? txIndex)
    {
        using Context ctx = await Context.Create();
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressB.ToString() }, "latest",
            new { tracer = "prestateTracer", tracerConfig = new { diffMode = true, includeEmpty = true }, txIndex });
        JToken error = JToken.Parse(response)["error"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error["code"]!.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput));
            Assert.That(error["message"]!.Value<string>(), Is.EqualTo("cannot use diffMode with includeEmpty"));
        }
    }

    [Test]
    public async Task Debug_traceCall_rejects_conflicting_storage_overrides([Values(null, "callTracer")] string? tracer)
    {
        using Context ctx = await Context.Create();
        const string address = "0xc200000000000000000000000000000000000000";
        object stateOverrides = JsonSerializer.Deserialize<object>("{\"" + address + "\":{\"state\":{},\"stateDiff\":{}}}")!;
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = address }, "latest", new { stateOverrides, tracer });
        JToken error = JToken.Parse(response)["error"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error["code"]!.Value<int>(), Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(error["message"]!.Value<string>(), Is.EqualTo($"account {address} has both 'state' and 'stateDiff'"));
        }
    }

    [TestCase(false, false, false, TestName = "Debug_traceCall_without_gas_pricing_uses_zero_base_fee")]
    [TestCase(false, false, true, TestName = "Debug_traceCall_without_gas_pricing_ignores_base_fee_override")]
    [TestCase(true, true, false, TestName = "Debug_traceCall_with_max_fee_uses_live_base_fee")]
    [TestCase(true, true, true, TestName = "Debug_traceCall_with_max_fee_uses_base_fee_override")]
    public async Task Debug_traceCall_uses_expected_base_fee(bool includeMaxFeePerGas, bool includeMaxPriorityFeePerGas, bool overrideBaseFee)
    {
        OverridableReleaseSpec releaseSpec = new(London.Instance) { Eip1559TransitionBlock = 1 };
        using Context ctx = await Context.Create(new TestSpecProvider(releaseSpec));

        UInt256 baseFee = ctx.Blockchain.BlockTree.Head!.Header.BaseFeePerGas;
        Assert.That(baseFee, Is.Not.EqualTo(UInt256.Zero));

        Address sender = Build.An.Address.TestObject;
        Dictionary<string, object?> transaction = new()
        {
            ["from"] = $"{sender}",
            ["data"] = "0x4860005260206000f3"
        };
        if (includeMaxFeePerGas)
            transaction["maxFeePerGas"] = "0x100000000";
        if (includeMaxPriorityFeePerGas)
            transaction["maxPriorityFeePerGas"] = "0x1";

        object stateOverride = JsonSerializer.Deserialize<object>(
            "{\"" + sender + "\":{\"balance\":\"0x56BC75E2D63100000\"}}")!;
        object? options = overrideBaseFee
            ? new
            {
                stateOverrides = stateOverride,
                blockOverrides = new { baseFeePerGas = "0x100" }
            }
            : new { stateOverrides = stateOverride };

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            transaction, null, options);

        JToken result = JToken.Parse(response)["result"]!;
        UInt256 expectedBaseFee = !includeMaxFeePerGas && !includeMaxPriorityFeePerGas
            ? UInt256.Zero
            : overrideBaseFee
                ? (UInt256)0x100
                : baseFee;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["failed"]?.Value<bool>(), Is.False);
            Assert.That(ParseReturnValue(response).ToUInt256(), Is.EqualTo(expectedBaseFee));
        }
    }

    [TestCase(100, null, null, 7, 93)]
    [TestCase(null, 100, 2, 7, 2)]
    [TestCase(null, 100, 100, 7, 93)]
    [TestCase(100, null, null, 0, 100)]
    [TestCase(null, 100, 2, 0, 2)]
    [TestCase(100, null, null, null, 100)]
    [TestCase(null, 100, 2, null, 2)]
    [TestCase(null, 100, 100, null, 100)]
    public async Task Debug_traceCall_javascript_gasPrice_is_effective_gas_tip(
        int? gasPrice, int? maxFeePerGas, int? maxPriorityFeePerGas, int? baseFeeOverride, int expectedGasPrice)
    {
        OverridableReleaseSpec releaseSpec = new(London.Instance) { Eip1559TransitionBlock = 1 };
        using Context ctx = await Context.Create(new TestSpecProvider(releaseSpec));
        // Without an override the live base fee applies, so the fee caps are raised by it to keep the expected tips.
        UInt256 feeCapShift = baseFeeOverride is null ? ctx.Blockchain.BlockTree.Head!.Header.BaseFeePerGas : UInt256.Zero;
        Address sender = Build.An.Address.TestObject;
        Dictionary<string, object?> transaction = new() { ["from"] = $"{sender}", ["to"] = $"{TestItem.AddressD}", ["gas"] = "0x186a0" };
        if (gasPrice is not null)
            transaction["gasPrice"] = (feeCapShift + (UInt256)gasPrice.Value).ToHexString(true);
        if (maxFeePerGas is not null)
            transaction["maxFeePerGas"] = (feeCapShift + (UInt256)maxFeePerGas.Value).ToHexString(true);
        if (maxPriorityFeePerGas is not null)
            transaction["maxPriorityFeePerGas"] = ((UInt256)maxPriorityFeePerGas.Value).ToHexString(true);
        Dictionary<string, object> stateOverrides = new()
        {
            [$"{sender}"] = new { balance = "0x56BC75E2D63100000" },
            [$"{TestItem.AddressD}"] = new { code = "0x00" }
        };
        const string tracer = "{step:function(){},fault:function(){},result:function(ctx){return ctx.gasPrice.toString(10);}}";
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", transaction, "latest",
            new
            {
                tracer,
                stateOverrides,
                blockOverrides = baseFeeOverride is null ? null : new { baseFeePerGas = $"0x{baseFeeOverride:x}" }
            });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((string?)json["result"], Is.EqualTo(expectedGasPrice.ToString()), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_rejects_conflicting_storage_before_fee_validation(
        [Values] bool streaming, [Values] bool mixedFees, [Values] bool explicitType)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        const string address = "0x000000000000000000000000000000000000dead";
        Dictionary<string, object> call = new()
        {
            ["from"] = TestItem.AddressB.ToString(),
            ["to"] = address,
            ["gas"] = "0x186a0"
        };
        if (mixedFees)
        {
            call["gasPrice"] = "0x1";
            call["maxFeePerGas"] = "0x2";
        }
        if (explicitType) call["type"] = "0x2";
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest",
            new { stateOverrides = new Dictionary<string, object> { [address] = new { code = "0x00", state = new { }, stateDiff = new { } } } });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(ErrorCodes.InvalidParams), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo("account 0x000000000000000000000000000000000000dEaD has both 'state' and 'stateDiff'"), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    [Test]
    public async Task Debug_traceCall_rejects_precompile_move_collision_before_fee_validation([Values] bool streaming)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        Block block = chain.BlockTree.Head!;
        BlockHeader parent = chain.BlockTree.FindHeader(block.ParentHash!)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.IsGenesis, Is.False);
            Assert.That(parent, Is.Not.Null);
            Assert.That(chain.Bridge.HasStateForBlock(block.Header), Is.True);
            Assert.That(chain.Bridge.HasStateForBlock(parent), Is.True);
        }

        const string source = "0x0000000000000000000000000000000000000001";
        const string destination = "0x0000000000000000000000000000000000000002";
        object options = new
        {
            stateOverrides = new Dictionary<string, object>
            {
                [source] = new { movePrecompileToAddress = destination },
                [destination] = new { }
            }
        };
        Dictionary<string, object> mixedFees = new()
        {
            ["from"] = TestItem.AddressB.ToString(),
            ["to"] = TestItem.AddressD.ToString(),
            ["gas"] = "0x186a0",
            ["gasPrice"] = "0x1",
            ["maxFeePerGas"] = "0x2"
        };
        Dictionary<string, object> validFees = [with(mixedFees)];
        validFees.Remove("maxFeePerGas");
        string selector = block.Hash!.ToString();
        string feeResponse = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", mixedFees, selector);
        AssertTraceCallInputError(feeResponse, "both gasPrice and (maxFeePerGas or maxPriorityFeePerGas) specified");

        string collisionResponse = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", validFees, selector, options);
        string expectedCollision = $"account {destination} is already overridden";
        AssertTraceCallInputError(collisionResponse, expectedCollision);

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", mixedFees, selector, options);
        AssertTraceCallInputError(response, expectedCollision);
    }

    [Test]
    public async Task Debug_traceCall_validates_fees_with_null_account_override(
        [Values] bool streaming, [Values("null", "{}")] string accountOverride, [Values(null, "0x0")] string? txIndex)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        object options = new
        {
            stateOverrides = new Dictionary<string, JsonElement>
            {
                ["0x0000000000000000000000000000000000000010"] = JsonSerializer.Deserialize<JsonElement>(accountOverride)
            },
            txIndex
        };

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressD.ToString(), gasPrice = "0x1", maxFeePerGas = "0x2" }, "latest", options);

        AssertTraceCallInputError(response, "both gasPrice and (maxFeePerGas or maxPriorityFeePerGas) specified");
    }

    [Test]
    public async Task Debug_traceCall_accepts_empty_account_override(
        [Values] bool streaming, [Values("null", "{}")] string accountOverride,
        [Values(null, "0x0")] string? txIndex, [Values("0x0000000000000000000000000000000000000010", "0x0000000000000000000000000000000000000004")] string address)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        object options = new
        {
            stateOverrides = new Dictionary<string, JsonElement>
            {
                [address] = JsonSerializer.Deserialize<JsonElement>(accountOverride)
            },
            txIndex
        };

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = address, data = "0x1234" }, "latest", options);

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((bool?)json["result"]?["failed"], Is.False, response);
            Assert.That((string?)json["result"]?["returnValue"], Is.EqualTo("0x"), response);
            Assert.That(json["result"]?["structLogs"], Is.Empty, response);
        }
    }

    private static void AssertTraceCallInputError(string response, string message, int code = ErrorCodes.InvalidInput)
    {
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(code), response);
            Assert.That((string?)json["error"]?["message"], Is.EqualTo(message), response);
            Assert.That(json["result"], Is.Null, response);
            Assert.That(json["error"]?["data"], Is.Null, response);
            Assert.That((int?)json["id"], Is.EqualTo(67), response);
        }
    }

    /// <summary>An EIP-8141 protocol verifier is no precompile, so moving one is rejected as invalid input, as the eth
    /// namespace rejects it.</summary>
    [Test]
    public async Task Debug_traceCall_rejects_moving_a_protocol_verifier()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(new TestSpecProvider(Eip8141Prototype.Instance));
        Address verifier = Eip8141Constants.Secp256k1VerifierAddress;
        Dictionary<string, object> overrides = new()
        {
            [verifier.ToString()] = new { movePrecompileToAddress = TestItem.AddressF.ToString() }
        };

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest", new { stateOverrides = overrides });

        AssertTraceCallInputError(response, $"account {verifier.ToString(withEip55Checksum: true)} is not a precompile");
    }

    [Test]
    public async Task Debug_traceCall_orders_override_validation(
        [Values] bool streaming, [Values] bool reverse,
        [Values("move-before-storage", "storage-before-move", "source-before-destination", "move-before-own-storage")] string scenario)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        Address source = scenario == "source-before-destination" ? Address.Zero : new("0x0000000000000000000000000000000000000001");
        Address destination = new("0x0000000000000000000000000000000000000002");
        Dictionary<string, object> sourceOverride = new() { ["movePrecompileToAddress"] = destination.ToString() };
        if (scenario == "move-before-own-storage")
        {
            sourceOverride["state"] = new { };
            sourceOverride["stateDiff"] = new { };
        }
        Dictionary<string, object> overrides = new()
        {
            [source.ToString()] = sourceOverride,
            [destination.ToString()] = new { }
        };
        if (scenario is "move-before-storage" or "storage-before-move")
            overrides[(scenario == "move-before-storage" ? new Address("0x0000000000000000000000000000000000000003") : Address.Zero).ToString()] = new { state = new { }, stateDiff = new { } };
        if (reverse)
        {
            KeyValuePair<string, object>[] entries = new KeyValuePair<string, object>[overrides.Count];
            ((ICollection<KeyValuePair<string, object>>)overrides).CopyTo(entries, 0);
            Array.Reverse(entries);
            overrides.Clear();
            foreach (KeyValuePair<string, object> entry in entries) overrides.Add(entry.Key, entry.Value);
        }
        string expected = scenario switch
        {
            "source-before-destination" => "account 0x0000000000000000000000000000000000000000 is not a precompile",
            "storage-before-move" => $"account {Address.Zero} has both 'state' and 'stateDiff'",
            _ => $"account {destination} is already overridden"
        };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gasPrice = "0x1", maxFeePerGas = "0x2" }, "latest",
            new { stateOverrides = overrides });
        AssertTraceCallInputError(response, expected, scenario == "storage-before-move" ? ErrorCodes.InvalidParams : ErrorCodes.InvalidInput);
    }

    private static readonly (string Input, string Expected)[] TraceCallPrecompileSourceCases =
    [
        ("0x0000000000000000000000000000000000010001", "0x0000000000000000000000000000000000010001"),
        ("0x000000000000000000000000000000000000dead", "0x000000000000000000000000000000000000dEaD")
    ];

    [Test]
    public async Task Debug_traceCall_uses_the_trace_repository_for_custom_precompile_preflight(
        [Values] bool streaming, [Values] bool indexed,
        [ValueSource(nameof(TraceCallPrecompileSourceCases))] (string Input, string Expected) sourceCase)
    {
        Address source = new(sourceCase.Input);
        Address destination = new("0x0000000000000000000000000000000000020000");
        TestSpecProvider specs = new(Berlin.Instance)
        {
            ForkOnBlockNumber = 100,
            NextForkSpec = new ExtraPrecompileSpec(source)
        };
        IPrecompileProvider provider = Substitute.For<IPrecompileProvider>();
        Dictionary<AddressAsKey, CodeInfo> precompiles = new(new EthereumPrecompileProvider().GetPrecompiles())
        {
            [source] = new CodeInfo(IdentityPrecompile.Instance)
        };
        provider.GetPrecompiles().Returns(precompiles.ToFrozenDictionary());
        ConcurrentBag<PrecompileRepositoryProbe> repositories = [];
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build(builder => builder
                .AddSingleton<ISpecProvider>(specs)
                .AddSingleton<IPrecompileProvider>(provider)
                .AddDecorator<ICodeInfoRepository>((_, inner) =>
                {
                    PrecompileRepositoryProbe probe = new(inner, source);
                    repositories.Add(probe);
                    return probe;
                })
                .AddDecorator<IOverridableCodeInfoRepository>((_, inner) =>
                {
                    OverridablePrecompileRepositoryProbe probe = new(inner, source);
                    repositories.Add(probe);
                    return probe;
                }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(specs.GetSpec((ForkActivation)100).IsPrecompile(source), Is.True);
            Assert.That(chain.SpecProvider.GetSpec((ForkActivation)100).IsPrecompile(source), Is.True,
                "the test-chain spec wrapper must retain the custom precompile set");
            Assert.That(chain.SpecProvider.GetSpec((ForkActivation)1).IsPrecompile(source), Is.False);
        }
        IDebugRpcModule module = chain.DebugRpcModule;
        Hash256 originalRoot = chain.BlockTree.Head!.StateRoot!;
        Dictionary<string, object> mixedFees = new()
        {
            ["from"] = TestItem.AddressB.ToString(),
            ["to"] = destination.ToString(),
            ["gas"] = "0x186a0",
            ["gasPrice"] = "0x1",
            ["maxFeePerGas"] = "0x2"
        };
        Dictionary<string, object> collision = new()
        {
            [source.ToString()] = new { movePrecompileToAddress = destination.ToString() },
            [destination.ToString()] = new { }
        };
        string inactive = await RpcTest.TestSerializedRequest(module, "debug_traceCall", mixedFees, "latest",
            new { stateOverrides = collision });
        AssertTraceCallInputError(inactive, $"account {sourceCase.Expected} is not a precompile");
        object collisionOptions = new
        {
            txIndex = indexed ? "0x0" : null,
            blockOverrides = new { number = "0x64" },
            stateOverrides = collision
        };
        string rejected = await RpcTest.TestSerializedRequest(module, "debug_traceCall", mixedFees, "latest", collisionOptions);
        AssertTraceCallInputError(rejected, $"account {destination} is already overridden");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CountRepositoryReads(repositories).Precompile, Is.GreaterThan(0));
            Assert.That(CountRepositoryReads(repositories).Code, Is.Zero, "preflight must not use the stateful lookup");
            Assert.That(chain.BlockTree.Head.StateRoot, Is.EqualTo(originalRoot));
        }

        object validMove = new
        {
            txIndex = indexed ? "0x0" : null,
            blockOverrides = new { number = "0x64" },
            stateOverrides = new Dictionary<string, object> { [source.ToString()] = new { movePrecompileToAddress = destination.ToString() } }
        };
        string feeOnly = await RpcTest.TestSerializedRequest(module, "debug_traceCall", mixedFees, "latest", validMove);
        AssertTraceCallInputError(feeOnly, "both gasPrice and (maxFeePerGas or maxPriorityFeePerGas) specified");
        Assert.That(CountRepositoryReads(repositories).Code, Is.Zero);

        string success = await RpcTest.TestSerializedRequest(module, "debug_traceCall",
            new { from = TestItem.AddressB.ToString(), to = destination.ToString(), gas = "0x186a0", data = "0x010203" }, "latest", validMove);
        JToken json = JToken.Parse(success);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, success);
            Assert.That((bool?)json["result"]?["failed"], Is.False, success);
            Assert.That((string?)json["result"]?["returnValue"], Is.EqualTo("0x010203"), success);
            int moves = 0;
            int sourceReads = 0;
            foreach (PrecompileRepositoryProbe probe in repositories)
            {
                if (probe is OverridablePrecompileRepositoryProbe overridable)
                {
                    moves += overridable.Moves;
                    Assert.That(probe.SourceCodeReads, Is.EqualTo(overridable.Moves));
                    if (overridable.Moves != 0)
                        Assert.That(probe.PrecompileReads, Is.GreaterThan(0),
                            "preflight must use the same decorator as override application");
                }
                else
                    sourceReads += probe.SourceCodeReads;
            }
            Assert.That(sourceReads, Is.EqualTo(2),
                "application must retain its source-check and move lookups");
            Assert.That(moves, Is.GreaterThan(0));
            Assert.That(chain.BlockTree.Head.StateRoot, Is.EqualTo(originalRoot));
        }
        int readsAfterMove = CountRepositoryReads(repositories).Code;
        string afterReset = await RpcTest.TestSerializedRequest(module, "debug_traceCall", mixedFees, "latest", collisionOptions);
        AssertTraceCallInputError(afterReset, $"account {destination} is already overridden");
        Assert.That(CountRepositoryReads(repositories).Code, Is.EqualTo(readsAfterMove));
    }

    private static (int Precompile, int Code) CountRepositoryReads(IEnumerable<PrecompileRepositoryProbe> repositories)
    {
        int precompile = 0;
        int code = 0;
        foreach (PrecompileRepositoryProbe probe in repositories)
        {
            precompile += probe.PrecompileReads;
            code += probe.SourceCodeReads;
        }
        return (precompile, code);
    }

    private sealed class ExtraPrecompileSpec(Address source) : ReleaseSpecDecorator(Berlin.Instance), IReleaseSpec
    {
        FrozenSet<AddressAsKey> IReleaseSpec.Precompiles { get; } =
            new HashSet<AddressAsKey>(((IReleaseSpec)Berlin.Instance).Precompiles) { source }.ToFrozenSet();
        bool IReleaseSpec.IsPrecompile(Address address) => address == source || ((IReleaseSpec)Berlin.Instance).IsPrecompile(address);
    }

    private class PrecompileRepositoryProbe(ICodeInfoRepository inner, Address source) : ICodeInfoRepository
    {
        public int PrecompileReads;
        public int SourceCodeReads;
        public bool IsCodeOverridable => inner.IsCodeOverridable;
        public IPrecompile? GetPrecompile(Address address, IReleaseSpec spec)
        {
            if (address == source) Interlocked.Increment(ref PrecompileReads);
            return inner.GetPrecompile(address, spec);
        }
        public CodeInfo GetCachedCodeInfo(Address address, bool followDelegation, IReleaseSpec spec, out Address? delegation)
        {
            if (address == source) Interlocked.Increment(ref SourceCodeReads);
            return inner.GetCachedCodeInfo(address, followDelegation, spec, out delegation);
        }
        public CodeInfo GetDelegatedCodeInfo(Address address, IReleaseSpec spec) => inner.GetDelegatedCodeInfo(address, spec);
        public void InsertCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address address, IReleaseSpec spec) => inner.InsertCode(worldState, code, address, spec);
        public void InsertTransientCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address address, IReleaseSpec spec) => inner.InsertTransientCode(worldState, code, address, spec);
        public void SetDelegation(IWorldState worldState, Address codeSource, Address authority, IReleaseSpec spec) => inner.SetDelegation(worldState, codeSource, authority, spec);
        public bool TryGetDelegation(Address address, IReleaseSpec spec, [NotNullWhen(true)] out Address? delegatedAddress) => inner.TryGetDelegation(address, spec, out delegatedAddress);
    }

    private sealed class OverridablePrecompileRepositoryProbe(IOverridableCodeInfoRepository inner, Address source)
        : PrecompileRepositoryProbe(inner, source), IOverridableCodeInfoRepository
    {
        public int Moves;
        public bool DisablePrecompileOnAccountOverride => inner.DisablePrecompileOnAccountOverride;
        public void SetCodeOverride(IReleaseSpec spec, Address address, CodeInfo code) => inner.SetCodeOverride(spec, address, code);
        public void MovePrecompile(IReleaseSpec spec, Address source, Address destination)
        {
            Interlocked.Increment(ref Moves);
            inner.MovePrecompile(spec, source, destination);
        }
        public void ResetOverrides() => inner.ResetOverrides();
        public void ResetPrecompileOverrides(IReleaseSpec spec) => inner.ResetPrecompileOverrides(spec);
    }

    [Test]
    public async Task Debug_traceCall_selects_block_and_state_before_conflicting_storage(
        [Values("pending", "missing", "unavailable", "unavailable-parent", "unavailable-with-withdrawals", "pending-with-withdrawals", "missing-with-withdrawals", "unavailable-parent-with-withdrawals")] string selection,
        [Values] bool streaming, [Values] bool movePrecompile)
    {
        bool withWithdrawals = selection.EndsWith("-with-withdrawals", StringComparison.Ordinal);
        string blockSelection = withWithdrawals ? selection[..^"-with-withdrawals".Length] : selection;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        if (blockSelection == "unavailable") chain.BlockTree.Head!.Header.StateRoot = TestItem.KeccakA;
        if (blockSelection == "unavailable-parent")
        {
            Block parent = chain.BlockTree.Head!;
            await chain.AddBlock();
            parent.Header.StateRoot = TestItem.KeccakA;
        }
        string selector = blockSelection switch
        {
            "pending" => "pending",
            "missing" => TestItem.KeccakA.ToString(),
            _ => "latest"
        };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { to = TestItem.AddressC.ToString(), gas = "0x186a0" }, selector,
            new
            {
                txIndex = blockSelection == "unavailable-parent" ? "0x0" : null,
                blockOverrides = withWithdrawals ? new { withdrawals = Array.Empty<object>() } : null,
                stateOverrides = new Dictionary<string, object>
                {
                    [TestItem.AddressC.ToString()] = new
                    {
                        state = new { },
                        stateDiff = new { },
                        movePrecompileToAddress = movePrecompile ? TestItem.AddressB.ToString() : null
                    }
                }
            });
        (int code, string message) = blockSelection switch
        {
            "pending" => (ErrorCodes.InvalidInput, "tracing on top of pending is not supported"),
            "missing" => (ErrorCodes.ResourceNotFound, $"block {TestItem.KeccakA} not found"),
            _ => (ErrorCodes.ResourceUnavailable, "No state available")
        };
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)json["error"]?["code"], Is.EqualTo(code), response);
            Assert.That((string?)json["error"]?["message"], Does.StartWith(message), response);
            Assert.That(json["result"], Is.Null, response);
        }
    }

    [Test]
    public async Task Debug_traceCall_accepts_single_storage_override([Values] bool streaming, [Values("state", "stateDiff")] string field)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming }).Build();
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall",
            new { from = TestItem.AddressB.ToString(), to = TestItem.AddressC.ToString(), gas = "0x186a0" }, "latest",
            new { stateOverrides = new Dictionary<string, object> { [TestItem.AddressC.ToString()] = new Dictionary<string, object> { [field] = new { }, ["code"] = "0x00" } } });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((bool?)json["result"]?["failed"], Is.False, response);
        }
    }

    [TestCase(
        "Nonce override doesn't cause failure",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000"}""",
        """{"0x7f554713be84160fdf0178cc8df86f5aabd33397":{"nonce":"0x123"}}"""
    )]
    [TestCase(
        "Uses account balance from state override",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000","value":"0x100"}""",
        """{"0x7f554713be84160fdf0178cc8df86f5aabd33397":{"balance":"0x100"}}"""
    )]
    [TestCase(
        "Executes code from state override",
        """{"from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0xc200000000000000000000000000000000000000","input":"0xf8b2cb4f000000000000000000000000b7705ae4c6f81b66cdb323c65f4e8133690fc099"}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x608060405234801561001057600080fd5b506004361061002b5760003560e01c8063f8b2cb4f14610030575b600080fd5b61004a600480360381019061004591906100e4565b610060565b604051610057919061012a565b60405180910390f35b60008173ffffffffffffffffffffffffffffffffffffffff16319050919050565b600080fd5b600073ffffffffffffffffffffffffffffffffffffffff82169050919050565b60006100b182610086565b9050919050565b6100c1816100a6565b81146100cc57600080fd5b50565b6000813590506100de816100b8565b92915050565b6000602082840312156100fa576100f9610081565b5b6000610108848285016100cf565b91505092915050565b6000819050919050565b61012481610111565b82525050565b600060208201905061013f600083018461011b565b9291505056fea2646970667358221220172c443a163d8a43e018c339d1b749c312c94b6de22835953d960985daf228c764736f6c63430008120033"}}""",
        "00000000000000000000000000000000000000000000003635c9adc5de9f09e5"
    )]
    [TestCase(
        "Executes precompile using overridden address",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000","input":"0xB6E16D27AC5AB427A7F68900AC5559CE272DC6C37C82B3E052246C82244C50E4000000000000000000000000000000000000000000000000000000000000001C7B8B1991EB44757BC688016D27940DF8FB971D7C87F77A6BC4E938E3202C44037E9267B0AEAA82FA765361918F2D8ABD9CDD86E64AA6F2B81D3C4E0B69A7B055"}""",
        """{"0x0000000000000000000000000000000000000001":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000", "code": "0x"}}""",
        "000000000000000000000000b7705ae4c6f81b66cdb323c65f4e8133690fc099"
    )]
    public async Task Debug_traceCall_with_state_override(string name, string transactionJson, string stateOverrideJson, string? expectedValue = null)
    {
        object? transaction = JsonSerializer.Deserialize<object>(transactionJson);
        object? stateOverride = JsonSerializer.Deserialize<object>(stateOverrideJson);

        using Context ctx = await Context.Create();

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            transaction, null, new { stateOverrides = stateOverride }
        );

        JToken result = JToken.Parse(response)["result"]!;
        Assert.That(((bool)result["failed"]!), Is.False, $"trace for case '{name}' must succeed");

        if (expectedValue is not null)
        {
            byte[] returnValueBytes = Bytes.FromHexString((string)result["returnValue"]!);
            Assert.That(returnValueBytes.ToHexString(), Is.EqualTo(expectedValue));
        }
    }

    // EIP-8151: ecRecover reads the recovered account, so the prestate holds it wherever movePrecompileToAddress put
    // ecRecover, and not for a call to 0x01 that runs another precompile.
    [TestCase(
        """{"0x0000000000000000000000000000000000000001":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000", "code": "0x"}}""",
        "0xc200000000000000000000000000000000000000", true,
        TestName = "Debug_traceCall_prestate_follows_a_moved_ecrecover(ecRecover moved away from 0x01)")]
    [TestCase(
        """{"0x0000000000000000000000000000000000000002":{"movePrecompileToAddress":"0x0000000000000000000000000000000000000001"}}""",
        "0x0000000000000000000000000000000000000001", false,
        TestName = "Debug_traceCall_prestate_follows_a_moved_ecrecover(SHA-256 moved onto 0x01)")]
    public async Task Debug_traceCall_prestate_follows_a_moved_ecrecover(string stateOverrideJson, string to, bool includesRecovered)
    {
        const string recovered = "0xb7705ae4c6f81b66cdb323c65f4e8133690fc099";
        using Context ctx = await Context.Create(new TestSpecProvider(new OverridableReleaseSpec(Osaka.Instance) { IsEip8151Enabled = true }));

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new
            {
                from = "0x7f554713be84160fdf0178cc8df86f5aabd33397",
                to,
                input = "0xB6E16D27AC5AB427A7F68900AC5559CE272DC6C37C82B3E052246C82244C50E4000000000000000000000000000000000000000000000000000000000000001C7B8B1991EB44757BC688016D27940DF8FB971D7C87F77A6BC4E938E3202C44037E9267B0AEAA82FA765361918F2D8ABD9CDD86E64AA6F2B81D3C4E0B69A7B055"
            },
            null,
            new { tracer = "prestateTracer", stateOverrides = JsonSerializer.Deserialize<object>(stateOverrideJson) });

        JObject prestate = (JObject)JToken.Parse(response)["result"]!;
        Assert.That(prestate.ContainsKey(recovered), Is.EqualTo(includesRecovered), response);
    }

    // Contract: GAS PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
    // Returns gas available at start of execution as a 32-byte uint256.
    private const string GasReturnContractAddress = "0xc200000000000000000000000000000000000000";
    private static object GasReturnContractStateOverride() => JsonSerializer.Deserialize<object>(
        $$$"""{"{{{GasReturnContractAddress}}}":{"code":"0x5a60005260206000f3"}}""")!;

    [Test]
    public async Task Debug_traceCall_caps_gas_to_gas_cap()
    {
        using Context ctx = await Context.Create();
        ulong gasCap = 50_000;
        IJsonRpcConfig config = ctx.Blockchain.Container.Resolve<IJsonRpcConfig>();
        config.GasCap = gasCap;

        // Request 100K gas — should be capped to 50K by GasCap
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = GasReturnContractAddress, gas = "0x186A0" },
            null,
            new { stateOverrides = GasReturnContractStateOverride() }
        );

        ulong gasAvailable = (ulong)ParseReturnValue(response).ToUInt256();
        Assert.That(gasAvailable, Is.LessThan(gasCap));
        Assert.That(gasAvailable, Is.GreaterThan(0UL));
    }

    [Test]
    public async Task Debug_traceCall_without_gas_defaults_to_gas_cap_not_block_gas_limit()
    {
        using Context ctx = await Context.Create();

        ulong blockGasLimit = ctx.Blockchain.BlockTree.Head!.Header.GasLimit;
        ulong gasCap = blockGasLimit * 10;
        IJsonRpcConfig config = ctx.Blockchain.Container.Resolve<IJsonRpcConfig>();
        config.GasCap = gasCap;

        string omittedGasResponse = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = GasReturnContractAddress },
            null,
            new { stateOverrides = GasReturnContractStateOverride() }
        );

        string explicitGasCapResponse = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = GasReturnContractAddress, gas = $"0x{gasCap:x}" },
            null,
            new { stateOverrides = GasReturnContractStateOverride() }
        );

        UInt256 omittedGasAvailable = ParseReturnValue(omittedGasResponse).ToUInt256();
        UInt256 explicitGasCapAvailable = ParseReturnValue(explicitGasCapResponse).ToUInt256();

        Assert.That(omittedGasAvailable, Is.EqualTo(explicitGasCapAvailable));
        Assert.That(omittedGasAvailable > (UInt256)blockGasLimit, Is.True);
    }

    [Test]
    public async Task Debug_traceCall_with_zero_gas_keeps_literal_zero_gas_semantics()
    {
        using Context ctx = await Context.Create();
        ulong gasCap = 50_000;
        IJsonRpcConfig config = ctx.Blockchain.Container.Resolve<IJsonRpcConfig>();
        config.GasCap = gasCap;

        // No state override needed: tx fails at intrinsic-gas validation before the EVM runs.
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = GasReturnContractAddress, gas = "0x0" }
        );

        JToken result = JToken.Parse(response)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["failed"]?.Value<bool>(), Is.True);
            Assert.That(result["error"]?.Value<string>(), Does.Contain("intrinsic gas too low"));
            Assert.That(result["gas"]?.Value<long>(), Is.EqualTo(0));
        }
    }

    private static byte[] ParseReturnValue(string responseJson)
    {
        JToken result = JToken.Parse(responseJson)["result"]!;
        return Bytes.FromHexString((string)result["returnValue"]!);
    }

    [TestCase(
        "When balance is overridden",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xbe5c953dd0ddb0ce033a98f36c981f1b74d3b33f","value":"0x100"}""",
        """{"0x7f554713be84160fdf0178cc8df86f5aabd33397":{"balance":"0x100"}}"""
    )]
    [TestCase(
        "When address code is overridden",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000","input":"0xf8b2cb4f000000000000000000000000b7705ae4c6f81b66cdb323c65f4e8133690fc099"}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x608060405234801561001057600080fd5b506004361061002b5760003560e01c8063f8b2cb4f14610030575b600080fd5b61004a600480360381019061004591906100e4565b610060565b604051610057919061012a565b60405180910390f35b60008173ffffffffffffffffffffffffffffffffffffffff16319050919050565b600080fd5b600073ffffffffffffffffffffffffffffffffffffffff82169050919050565b60006100b182610086565b9050919050565b6100c1816100a6565b81146100cc57600080fd5b50565b6000813590506100de816100b8565b92915050565b6000602082840312156100fa576100f9610081565b5b6000610108848285016100cf565b91505092915050565b6000819050919050565b61012481610111565b82525050565b600060208201905061013f600083018461011b565b9291505056fea2646970667358221220172c443a163d8a43e018c339d1b749c312c94b6de22835953d960985daf228c764736f6c63430008120033"}}"""
    )]
    [TestCase(
        "When precompile address is changed",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000","input":"0xB6E16D27AC5AB427A7F68900AC5559CE272DC6C37C82B3E052246C82244C50E4000000000000000000000000000000000000000000000000000000000000001C7B8B1991EB44757BC688016D27940DF8FB971D7C87F77A6BC4E938E3202C44037E9267B0AEAA82FA765361918F2D8ABD9CDD86E64AA6F2B81D3C4E0B69A7B055"}""",
        """{"0x0000000000000000000000000000000000000001":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000", "code": "0x"}}"""
    )]
    public async Task Debug_traceCall_with_state_override_does_not_affect_other_calls(string name, string transactionJson, string stateOverrideJson)
    {
        object? transaction = JsonSerializer.Deserialize<object>(transactionJson);
        object? stateOverride = JsonSerializer.Deserialize<object>(stateOverrideJson);

        using Context ctx = await Context.Create();

        string resultOverrideBefore = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", transaction, null, new
        {
            stateOverrides = stateOverride,
            enableMemory = false,
            disableStorage = true,
            disableStack = true,
            tracer = "callTracer",
            tracerConfig = new { withLog = false }
        });

        string resultNoOverride = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", transaction, null, new
        {
            // configuration to minimize number of fields being compared
            enableMemory = false,
            disableStorage = true,
            disableStack = true,
            tracer = "callTracer",
            tracerConfig = new { withLog = false }
        });

        string resultOverrideAfter = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", transaction, null, new
        {
            stateOverrides = stateOverride,
            enableMemory = false,
            disableStorage = true,
            disableStack = true,
            tracer = "callTracer",
            tracerConfig = new { withLog = false }
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(resultOverrideBefore), Is.EqualTo(JToken.Parse(resultOverrideAfter)).Using(JToken.EqualityComparer));
            Assert.That(JToken.Parse(resultNoOverride), Is.Not.EqualTo(JToken.Parse(resultOverrideAfter)).Using(JToken.EqualityComparer));
        }
    }

    private static IEnumerable<TestCaseData> PrestateFieldOptionCases =>
    [
        new TestCaseData(false, false, false, false, false).SetName("Prestate_includes_code_and_storage"),
        new TestCaseData(false, true, false, false, false).SetName("Prestate_disables_code_only"),
        new TestCaseData(false, false, true, false, false).SetName("Prestate_disables_storage_only"),
        new TestCaseData(false, true, true, false, false).SetName("Prestate_disables_code_and_storage"),
        new TestCaseData(false, false, false, false, true).SetName("Prestate_retains_cleared_storage"),
        new TestCaseData(false, true, false, false, true).SetName("Prestate_retains_cleared_storage_without_code"),
        new TestCaseData(false, false, false, true, false).SetName("Prestate_retains_storage_before_reverted_write"),
        new TestCaseData(false, false, false, true, true).SetName("Prestate_retains_storage_before_reverted_clear"),
        new TestCaseData(true, false, false, false, false).SetName("Prestate_diff_includes_storage_write"),
        new TestCaseData(true, true, false, false, false).SetName("Prestate_diff_includes_storage_write_without_code"),
        new TestCaseData(true, false, false, false, true).SetName("Prestate_diff_includes_storage_clear"),
        new TestCaseData(true, true, false, false, true).SetName("Prestate_diff_includes_storage_clear_without_code"),
        new TestCaseData(true, false, true, false, false).SetName("Prestate_diff_omits_disabled_storage_changes"),
        new TestCaseData(true, false, false, true, false).SetName("Prestate_diff_omits_reverted_storage_write"),
        new TestCaseData(true, false, false, true, true).SetName("Prestate_diff_omits_reverted_storage_clear"),
        new TestCaseData(false, false, false, false, false, """{"disableCode":null,"disableStorage":null}""").SetName("Prestate_null_field_options_default_false"),
        new TestCaseData(false, true, true, false, false, """{"disableCode":true,"disableCode":null,"disableStorage":true,"disableStorage":null}""").SetName("Prestate_null_field_options_preserve_true"),
        new TestCaseData(false, false, false, false, false, """{"disableCode":false,"disableCode":null,"disableStorage":false,"disableStorage":null}""").SetName("Prestate_null_field_options_preserve_false"),
        new TestCaseData(false, true, true, false, false, """{"disableCode":false,"disableCode":null,"disableCode":true,"disableStorage":false,"disableStorage":null,"disableStorage":true}""").SetName("Prestate_field_options_last_true_wins"),
        new TestCaseData(false, false, false, false, false, """{"disableCode":true,"disableCode":null,"disableCode":false,"disableStorage":true,"disableStorage":null,"disableStorage":false}""").SetName("Prestate_field_options_last_false_wins"),
        new TestCaseData(false, true, false, false, false, """{"disableCode":"true","disableCode":null,"disableStorage":"false","disableStorage":null}""").SetName("Prestate_null_string_disableCode_preserves_true_with_storage"),
        new TestCaseData(true, true, true, false, false, """{"diffMode":true,"disableCode":"true","disableCode":null,"disableStorage":"true","disableStorage":null}""").SetName("Prestate_diff_null_field_options_preserve_string_true"),
        new TestCaseData(true, false, false, false, false, """{"diffMode":true,"disableCode":"false","disableCode":null,"disableStorage":"false","disableStorage":null}""").SetName("Prestate_diff_null_field_options_preserve_string_false")
    ];

    [TestCaseSource(nameof(PrestateFieldOptionCases))]
    public async Task Debug_traceCall_prestate_respects_field_options(
        bool diffMode, bool disableCode, bool disableStorage, bool revert, bool clearStorage, string? config = null)
    {
        using Context ctx = await Context.Create();
        string sender = TestItem.AddressA.ToString();
        string contract = TestItem.AddressC.ToString();
        string beneficiary = TestItem.AddressD.ToString();
        const string balance = "0x100000000000000000000";
        const string zeroWord = "0x0000000000000000000000000000000000000000000000000000000000000000";
        const string oneWord = "0x0000000000000000000000000000000000000000000000000000000000000001";
        string code = "0x6000545060" + (clearStorage ? "00" : "01") + "600055" + (revert ? "60006000fd" : "00");
        Dictionary<string, object> overrides = new()
        {
            [sender] = new { balance, nonce = "0x1", code = "0x" },
            [contract] = new { balance, nonce = "0x1", code, state = new Dictionary<string, string> { [zeroWord] = clearStorage ? oneWord : zeroWord } },
            [beneficiary] = new { balance, nonce = "0x1", code = "0x" }
        };

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { from = sender, to = contract, gas = "0x186a0" }, "latest",
            new
            {
                tracer = "prestateTracer",
                tracerConfig = JsonSerializer.Deserialize<JsonElement>(config ?? JsonSerializer.Serialize(new { diffMode, disableCode, disableStorage })),
                stateOverrides = overrides,
                blockOverrides = new { feeRecipient = beneficiary }
            });

        JObject contractPre = new()
        {
            ["balance"] = balance,
            ["nonce"] = 1,
            ["codeHash"] = Keccak.Compute(Bytes.FromHexString(code)).ToString()
        };
        if (!disableCode) contractPre["code"] = code;
        JObject expected;
        if (diffMode)
        {
            JObject pre = new() { [sender] = new JObject { ["balance"] = balance, ["nonce"] = 1 } };
            JObject post = new() { [sender] = new JObject { ["nonce"] = 2 } };
            if (!disableStorage && !revert)
            {
                if (clearStorage) contractPre["storage"] = new JObject { [zeroWord] = oneWord };
                pre[contract] = contractPre;
                JObject contractPost = [];
                if (!clearStorage) contractPost["storage"] = new JObject { [zeroWord] = oneWord };
                post[contract] = contractPost;
            }
            expected = new JObject { ["pre"] = pre, ["post"] = post };
        }
        else
        {
            if (!disableStorage) contractPre["storage"] = new JObject { [zeroWord] = clearStorage ? oneWord : zeroWord };
            expected = new JObject
            {
                [sender] = new JObject { ["balance"] = balance, ["nonce"] = 1 },
                [contract] = contractPre,
                [beneficiary] = new JObject { ["balance"] = balance, ["nonce"] = 1 }
            };
        }

        JObject result = JObject.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["error"], Is.Null, response);
            Assert.That(result["result"], Is.EqualTo(expected).Using(JToken.EqualityComparer), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_prestate_missing_account_is_omitted_only_from_diff_pre(
        [Values("balance", "extcodehash", "call", "transaction")] string touch, [Values] bool diffMode)
    {
        using Context ctx = await Context.Create();
        Address missing = new("0x0000000000000000000000000000000badc0ffee");
        string address = missing.ToString();
        string sender = TestItem.AddressA.ToString();
        string contract = TestItem.AddressC.ToString();
        byte[] code = touch switch
        {
            "balance" => Prepare.EvmCode.PushData(missing).Op(Instruction.BALANCE).Done,
            "extcodehash" => Prepare.EvmCode.PushData(missing).Op(Instruction.EXTCODEHASH).Done,
            "call" => Prepare.EvmCode.Call(missing, 50_000).Done,
            _ => [(byte)Instruction.STOP]
        };
        Dictionary<string, object> overrides = new()
        {
            [sender] = new { balance = "0x100000000000000000000", nonce = "0x1", code = "0x" },
            [contract] = new { balance = "0x0", nonce = "0x1", code = code.ToHexString(true) }
        };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { from = sender, to = touch == "transaction" ? address : contract, gas = "0x186a0", value = "0x0" }, "latest",
            new { tracer = "prestateTracer", tracerConfig = new { diffMode, includeEmpty = !diffMode }, stateOverrides = overrides });

        JObject result = JObject.Parse(response);
        Assert.That(result["error"], Is.Null, response);
        if (diffMode)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result["result"]?["pre"]?[address], Is.Null, response);
                Assert.That(result["result"]?["post"]?[address],
                    Is.EqualTo(new JObject { ["codeHash"] = Hash256.Zero.ToString() }).Using(JToken.EqualityComparer), response);
            }
        }
        else
        {
            Assert.That(result["result"]?[address],
                Is.EqualTo(new JObject { ["balance"] = "0x0" }).Using(JToken.EqualityComparer), response);
        }
    }

    [Test]
    public async Task Debug_traceCall_CREATE_replayed_back_to_back_does_not_throw_code_missing()
    {
        using Context ctx = await Context.Create();

        // Minimal CREATE init code that deploys a 1-byte STOP runtime:
        //   PUSH1 1 PUSH1 12 PUSH1 0 CODECOPY  PUSH1 1 PUSH1 0 RETURN  <runtime=0x00>
        // Picking a non-empty runtime is required so its codeHash != keccak("") and the
        // codeDb is actually consulted on GetCode — that's the path that exposes the bug.
        object? transaction = JsonSerializer.Deserialize<object>(
            """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","data":"0x6001600c60003960016000f300","value":"0x0"}""");

        object? stateOverride = JsonSerializer.Deserialize<object>(
            """{"0x7f554713be84160fdf0178cc8df86f5aabd33397":{"balance":"0xffffffffffff"}}""");

        object tracerOptions = new
        {
            tracer = "prestateTracer",
            tracerConfig = new { diffMode = true },
            stateOverrides = stateOverride
        };

        // Run the same CREATE three times against the same pooled IDebugRpcModule. The bug
        // (filter survives overlay reset across pooled-instance reuse) only manifests from
        // the second call onward, so we run a third to make the regression deterministic
        // rather than relying on internal cache ordering.
        for (int i = 1; i <= 3; i++)
        {
            string result = await RpcTest.TestSerializedRequest(
                ctx.DebugRpcModule, "debug_traceCall", transaction, null, tracerOptions);

            Assert.That(result, Does.Contain("\"code\":\"0x00\""),
                $"call #{i} must complete and report the deployed runtime in post.code — " +
                "the persisted-code hint must not survive overlay reset");
        }
    }

    private const string RevertingContractAddress = "0xc300000000000000000000000000000000000000";

    // Error(string) revert payload for "user error", unpadded, as the execution-apis calltree contract emits it.
    private const string RevertPayload =
        "08c379a0" +
        "0000000000000000000000000000000000000000000000000000000000000020" +
        "000000000000000000000000000000000000000000000000000000000000000a" +
        "75736572206572726f72";

    // PUSH1 0x4e PUSH1 0x0c PUSH1 0 CODECOPY PUSH1 0x4e PUSH1 0 REVERT, then the payload as trailing data.
    private const string RevertingContractCode = "0x604e600c600039604e6000fd" + RevertPayload;

    [Test]
    public async Task Debug_traceCall_with_callTracer_reports_revert_in_the_frame()
    {
        using Context ctx = await Context.Create();

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { to = RevertingContractAddress, gas = "0x100000" },
            null,
            new
            {
                tracer = "callTracer",
                stateOverrides = new Dictionary<string, object>
                {
                    [RevertingContractAddress] = new { code = RevertingContractCode }
                }
            });

        JToken parsed = JToken.Parse(response);
        Assert.That(parsed["error"], Is.Null, "a revert is a traced result, not a JSON-RPC error");

        JToken frame = parsed["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)frame["type"], Is.EqualTo("CALL"));
            Assert.That((string?)frame["error"], Is.EqualTo("execution reverted"));
            Assert.That((string?)frame["revertReason"], Is.EqualTo("user error"));
            Assert.That((string?)frame["output"], Is.EqualTo("0x" + RevertPayload));
        }
    }

    [Test]
    public async Task Debug_traceCall_with_callTracer_omits_to_on_failed_top_level_create()
    {
        using Context ctx = await Context.Create();

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { from = TestItem.AddressA.ToString(), data = "0x60006000fd", gas = "0x100000" },
            null,
            new { tracer = "callTracer" });

        JToken parsed = JToken.Parse(response);
        Assert.That(parsed["error"], Is.Null, "a failed deployment is a traced result, not a JSON-RPC error");

        JToken frame = parsed["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)frame["type"], Is.EqualTo("CREATE"));
            Assert.That((string?)frame["error"], Is.EqualTo("execution reverted"));
            Assert.That(frame["to"], Is.Null, "a failed CREATE deploys no contract, so `to` must be omitted");
        }
    }

    /// <summary>A call with the fields and signature of a signed transaction runs as its <c>from</c>, the zero address when omitted.</summary>
    [Test]
    public async Task Debug_traceCall_runs_a_signed_call_as_its_from([Values] bool fromOmitted, [Values] bool streaming)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain
            .ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableTracingStreamMode = streaming })
            .Build(new TestSpecProvider(Cancun.Instance));
        Address from = fromOmitted ? Address.Zero : TestItem.AddressF;
        EIP1559TransactionForRpc call = SignedCallScenario.BuildCall(chain.EthereumEcdsa, chain.SpecProvider.ChainId, fromOmitted ? null : from, unpriced: true);

        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", call, "latest", new { tracer = "callTracer" });

        string? caller = (string?)JToken.Parse(response)["result"]?["from"];
        Assert.That(caller is null ? null : new Address(caller), Is.EqualTo(from), response);
    }
    private const string FlatSender = "0x0000000000000000000000000000000000001000";
    private const string FlatTarget = "0x0000000000000000000000000000000000001001";
    private const string FlatChild = "0x0000000000000000000000000000000000001002";
    private const string FlatPrecompile = "0x0000000000000000000000000000000000000004";

    [Test]
    public async Task Debug_traceCall_flatCallTracer_empty_context_and_schema(
        [Values(null, "0x0")] string? txIndex, [Values] bool overrideBlock, [Values] bool mux)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        object config = new { onlyTopCall = true, withLog = true };
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = (object)new Dictionary<string, object> { ["flatCallTracer"] = config, ["callTracer"] = new { } }, txIndex, stateOverrides = FlatOverrides("00"), blockOverrides = overrideBlock ? new { number = "0x123456", time = "0x123456" } : null }
            : new { tracer = "flatCallTracer", tracerConfig = config, txIndex, stateOverrides = FlatOverrides("00"), blockOverrides = overrideBlock ? new { number = "0x123456", time = "0x123456" } : null };
        JToken response = JToken.Parse(await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", FlatTransaction(), "latest", options));
        Assert.That(response["error"], Is.Null, response.ToString());
        JToken flat = mux ? response["result"]!["flatCallTracer"]! : response["result"]!;
        JToken expected = JToken.Parse($$"""
            [{"action":{"callType":"call","from":"{{FlatSender}}","gas":"0x186a0","input":"0x","to":"{{FlatTarget}}","value":"0x0"},
            "blockHash":null,"blockNumber":0,"result":{"gasUsed":"0x5208","output":"0x"},"subtraces":0,"traceAddress":[],
            "transactionHash":null,"transactionPosition":0,"type":"call"}]
            """);
        Assert.That(JToken.DeepEquals(flat, expected), Is.True, response.ToString());
        if (mux)
            Assert.That(response["result"]!["callTracer"]!["type"]!.Value<string>(), Is.EqualTo("CALL"));
    }

    [TestCase("60006000fd", false, "execution reverted", "0x")]
    [TestCase("60006000fd", true, "Reverted", "0x")]
    [TestCase("602a60005360016000fd", true, "Reverted", "0x2a")]
    [TestCase("fe", false, "invalid opcode: INVALID", null)]
    [TestCase("fe", true, "Bad instruction", null)]
    [TestCase("0c", false, "invalid opcode: opcode 0xc not defined", null)]
    [TestCase("0c", true, "Bad instruction", null)]
    [TestCase("e0", false, "invalid opcode: RJUMP", null)]
    [TestCase("01", true, "Stack underflow", null)]
    [TestCase("600056", true, "Bad jump destination", null)]
    [TestCase("6001600060003e", true, "Out of bounds", null)]
    [TestCase("5b600056", true, "Out of gas", null)]
    public async Task Debug_traceCall_flatCallTracer_error_results(string code, bool convert, string error, string? output)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        JToken rows = await TraceFlatCall(ctx, code, new { convertParityErrors = convert });
        JToken frame = rows[0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame["error"]!.Value<string>(), Is.EqualTo(error));
            Assert.That(frame["result"]?["output"]?.Value<string>(), Is.EqualTo(output));
            if (output is null) Assert.That(frame["result"], Is.Null);
            else Assert.That(frame["result"]!["gasUsed"]!.Type, Is.EqualTo(JTokenType.String));
        }
    }

    [Test]
    public async Task Debug_traceCall_flatCallTracer_filters_and_renumbers_precompiles([Values] bool includePrecompiles)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        string code = FlatCall(FlatPrecompile, "f1", true) + FlatCall(FlatPrecompile, "fa")
            + FlatCall(FlatPrecompile, "f2") + FlatCall(FlatPrecompile, "f4") + FlatCall(FlatChild, "f1") + "00";
        JToken rows = await TraceFlatCall(ctx, code, new { includePrecompiles, onlyTopCall = true, withLog = true });
        string[] expectedTypes = includePrecompiles ? ["call", "staticcall", "callcode", "delegatecall", "call"] : ["callcode", "delegatecall", "call"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows.Count(), Is.EqualTo(expectedTypes.Length + 1));
            Assert.That(rows[0]!["subtraces"]!.Value<int>(), Is.EqualTo(expectedTypes.Length));
            for (int i = 0; i < expectedTypes.Length; i++)
            {
                Assert.That(rows[i + 1]!["action"]!["callType"]!.Value<string>(), Is.EqualTo(expectedTypes[i]));
                Assert.That(rows[i + 1]!["traceAddress"]!.ToObject<int[]>(), Is.EqualTo(new[] { i }));
            }
            if (includePrecompiles)
            {
                Assert.That(rows[1]!["action"]!["value"]!.Value<string>(), Is.EqualTo("0x1"));
                Assert.That(rows[2]!["action"]!["value"]!.Value<string>(), Is.EqualTo("0x0"));
            }
        }
    }

    [Test]
    public async Task Debug_traceCall_flatCallTracer_uses_fork_precompiles([Values] bool cancun)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(cancun ? (IReleaseSpec)Cancun.Instance : Shanghai.Instance));
        const string pointEvaluation = "0x000000000000000000000000000000000000000a";
        JToken rows = await TraceFlatCall(ctx, FlatCall(pointEvaluation, "f1") + "00", new { });
        Assert.That(rows.Count(), Is.EqualTo(cancun ? 1 : 2));
    }

    [Test]
    public async Task Debug_traceCall_flatCallTracer_preserves_precompile_failure_detail(
        [Values("f1", "f4")] string opcode, [Values] bool convert)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        const string pointEvaluation = "0x000000000000000000000000000000000000000a";
        JToken rows = await TraceFlatCall(ctx, FlatCall(pointEvaluation, opcode) + "00",
            new { includePrecompiles = opcode == "f1", convertParityErrors = convert });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows.Count(), Is.EqualTo(2));
            Assert.That(rows[0]!["error"], Is.Null);
            Assert.That(rows[1]!["error"]!.Value<string>(), Is.EqualTo(convert ? "Built-in failed" : "invalid input length"));
            Assert.That(rows[1]!["result"], Is.Null);
        }
    }

    [Test]
    public async Task Debug_traceCall_flatCallTracer_filters_canonical_not_relocated_precompiles()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        Dictionary<string, object> overrides = FlatOverrides(FlatCall(FlatPrecompile, "f1") + FlatCall(FlatChild, "f1") + "00");
        overrides.Remove(FlatChild);
        overrides[FlatPrecompile] = new { movePrecompileToAddress = FlatChild, code = "0x" };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", FlatTransaction(), "latest",
            new { tracer = "flatCallTracer", stateOverrides = overrides });
        JToken rows = JToken.Parse(response)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows.Count(), Is.EqualTo(2));
            Assert.That(rows[1]!["action"]!["to"]!.Value<string>(), Is.EqualTo(FlatChild));
            Assert.That(rows[1]!["traceAddress"]!.ToObject<int[]>(), Is.EqualTo(new[] { 0 }));
        }
    }

    [Test]
    public async Task Debug_traceCall_flatCallTracer_keeps_root_precompile([Values] bool includePrecompiles)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", FlatTransaction(FlatPrecompile), "latest",
            new { tracer = "flatCallTracer", tracerConfig = new { includePrecompiles } });
        JToken rows = JToken.Parse(response)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows.Count(), Is.EqualTo(1));
            Assert.That(rows[0]!["action"]!["to"]!.Value<string>(), Is.EqualTo(FlatPrecompile));
        }
    }

    [TestCase("600060006000f05000", "create")]
    [TestCase("6000600060006000f55000", "create2")]
    public async Task Debug_traceCall_flatCallTracer_creation(string code, string method)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        JToken rows = await TraceFlatCall(ctx, code, new { });
        JToken frame = rows[1]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame["type"]!.Value<string>(), Is.EqualTo("create"));
            Assert.That(frame["action"]!["creationMethod"]!.Value<string>(), Is.EqualTo(method));
            Assert.That(frame["action"]!["init"]!.Value<string>(), Is.EqualTo("0x"));
            Assert.That(frame["action"]!["to"], Is.Null);
            Assert.That(frame["result"]!["code"]!.Value<string>(), Is.EqualTo("0x"));
            Assert.That(frame["result"]!["address"]!.Type, Is.EqualTo(JTokenType.String));
        }
    }

    [TestCase("60006000f3", "0x", false)]
    [TestCase("602a60005360016000fd", "0x2a", true)]
    public async Task Debug_traceCall_flatCallTracer_root_creation(string init, string output, bool reverted)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            new { from = FlatSender, gas = "0x186a0", data = "0x" + init }, "latest",
            new { tracer = "flatCallTracer", stateOverrides = FlatOverrides("00") });
        JToken frame = JToken.Parse(response)["result"]![0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame["type"]!.Value<string>(), Is.EqualTo("create"));
            Assert.That(frame["action"]!["init"]!.Value<string>(), Is.EqualTo("0x" + init));
            Assert.That(frame["result"]!["code"]!.Value<string>(), Is.EqualTo(output));
            Assert.That(frame["traceAddress"]!.ToObject<int[]>(), Is.Empty);
            if (reverted)
            {
                Assert.That(frame["error"]!.Value<string>(), Is.EqualTo("execution reverted"));
                Assert.That(frame["result"]!["address"], Is.Null);
            }
        }
    }

    [Test]
    public async Task Debug_traceCall_flatCallTracer_nested_mux_preserves_call_tree()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        Dictionary<string, object> overrides = FlatOverrides(FlatCall(FlatPrecompile, "f1") + FlatCall(FlatChild, "f1") + "00");
        overrides[FlatChild] = new { code = "0x" + FlatCall(FlatPrecompile, "f2") + "00" };
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", FlatTransaction(), "latest", new
        {
            tracer = "muxTracer",
            tracerConfig = new { muxTracer = new { flatCallTracer = new { }, callTracer = new { } } },
            stateOverrides = overrides
        });
        JToken result = JToken.Parse(response)["result"]!["muxTracer"]!;
        JToken flat = result["flatCallTracer"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(flat.Count(), Is.EqualTo(3));
            Assert.That(flat[1]!["traceAddress"]!.ToObject<int[]>(), Is.EqualTo(new[] { 0 }));
            Assert.That(flat[2]!["traceAddress"]!.ToObject<int[]>(), Is.EqualTo(new[] { 0, 0 }));
            Assert.That(result["callTracer"]!["calls"]!.Count(), Is.EqualTo(2));
            Assert.That(result["callTracer"]!["calls"]![0]!["to"]!.Value<string>(), Is.EqualTo(FlatPrecompile));
        }
    }

    [Test]
    public async Task Debug_flatCallTracer_uses_transaction_context(
        [Values("debug_traceTransaction", "debug_traceBlockByHash")] string method,
        [Values] bool mux, [Values] bool streamMode)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        Block block = await AddTraceCallPrefixTransfers(ctx.Blockchain, 2);
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = (object)new { flatCallTracer = new { }, callTracer = new { } }, streamMode }
            : new { tracer = "flatCallTracer", tracerConfig = (object)new { }, streamMode };
        JToken response = JToken.Parse(await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, method,
            method == "debug_traceTransaction" ? block.Transactions[1].Hash : block.Hash, options));
        Assert.That(response["error"], Is.Null, response.ToString());
        JToken result = response["result"]!;
        int count = method == "debug_traceTransaction" ? 1 : block.Transactions.Length;
        for (int i = 0; i < count; i++)
        {
            int position = method == "debug_traceTransaction" ? 1 : i;
            JToken transaction = method == "debug_traceTransaction" ? result : result[i]!["result"]!;
            JToken frame = (mux ? transaction["flatCallTracer"]! : transaction)[0]!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(frame["blockHash"]!.Value<string>(), Is.EqualTo(block.Hash!.ToString()));
                Assert.That(frame["blockNumber"]!.Value<ulong>(), Is.EqualTo(block.Number));
                Assert.That(frame["transactionHash"]!.Value<string>(), Is.EqualTo(block.Transactions[position].Hash!.ToString()));
                Assert.That(frame["transactionPosition"]!.Value<int>(), Is.EqualTo(position));
            }
        }
    }

    [Test]
    public async Task Debug_traceCall_flatCallTracer_selfdestruct()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        JToken rows = await TraceFlatCall(ctx, "73" + FlatChild[2..] + "ff", new { });
        JToken expected = JToken.Parse($$"""
            {"action":{"address":"{{FlatTarget}}","balance":"0x100000000","refundAddress":"{{FlatChild}}"},
            "blockHash":null,"blockNumber":0,"subtraces":0,"traceAddress":[0],"transactionHash":null,"transactionPosition":0,"type":"suicide"}
            """);
        Assert.That(JToken.DeepEquals(rows[1], expected), Is.True, rows.ToString());
    }

    [TestCase("null")]
    [TestCase("{}")]
    [TestCase("{\"includePrecompiles\":null,\"convertParityErrors\":null}")]
    [TestCase("{\"onlyTopCall\":\"ignored\",\"withLog\":42,\"unknown\":true}")]
    public async Task Debug_traceCall_flatCallTracer_ignores_unknown_and_null_config(string config)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        JToken rows = await TraceFlatCall(ctx, "00", JsonSerializer.Deserialize<JsonElement>(config));
        Assert.That(rows[0]!["result"]!["gasUsed"]!.Value<string>(), Is.EqualTo("0x5208"));
    }

    [Test]
    public async Task Debug_traceCall_flatCallTracer_invalid_config(
        [Values("[]", "1", "true", "\"x\"", "{\"includePrecompiles\":\"x\"}", "{\"convertParityErrors\":1}")] string config,
        [Values] bool mux)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        JsonElement parsed = JsonSerializer.Deserialize<JsonElement>(config);
        object options = mux
            ? new { tracer = "muxTracer", tracerConfig = (object)new Dictionary<string, object> { ["flatCallTracer"] = parsed } }
            : new { tracer = "flatCallTracer", tracerConfig = (object)parsed };
        JToken response = JToken.Parse(await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", FlatTransaction(), "latest", options));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["result"], Is.Null);
            Assert.That(response["error"]?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput));
            Assert.That(response["error"]?["message"]?.Value<string>(), Does.Contain("flatCallTracerConfig"));
        }
    }

    [Test]
    public async Task Debug_traceCall_flatCallTracer_nested_failure_does_not_fail_parent([Values] bool revert)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        Dictionary<string, object> overrides = FlatOverrides(FlatCall(FlatChild, "f1") + "00");
        overrides[FlatChild] = new { code = revert ? "0x602a60005360016000fd" : "0xfe" };
        JToken response = JToken.Parse(await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", FlatTransaction(), "latest",
            new { tracer = "flatCallTracer", stateOverrides = overrides }));
        Assert.That(response["error"], Is.Null, response.ToString());
        JToken rows = response["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows[0]!["error"], Is.Null);
            Assert.That(rows[1]!["traceAddress"]!.ToObject<int[]>(), Is.EqualTo(new[] { 0 }));
            Assert.That(rows[1]!["error"]!.Value<string>(), Is.EqualTo(revert ? "execution reverted" : "invalid opcode: INVALID"));
            Assert.That(rows[1]!["result"]?["output"]?.Value<string>(), Is.EqualTo(revert ? "0x2a" : null));
        }
    }

    private static object FlatTransaction(string? to = FlatTarget) => new { from = FlatSender, to, gas = "0x186a0" };

    private static Dictionary<string, object> FlatOverrides(string code) => new()
    {
        [FlatSender] = new { balance = "0x100000000" },
        [FlatTarget] = new { code = "0x" + code, balance = "0x100000000" },
        [FlatChild] = new { code = "0x00" }
    };

    private static string FlatCall(string to, string opcode, bool value = false) =>
        "6000600060006000" + (opcode is "f1" or "f2" ? value ? "6001" : "6000" : "") + "73" + to[2..] + "61ffff" + opcode + "50";

    private static async Task<JToken> TraceFlatCall(Context ctx, string code, object config)
    {
        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", FlatTransaction(), "latest",
            new { tracer = "flatCallTracer", tracerConfig = config, stateOverrides = FlatOverrides(code) });
        JToken envelope = JToken.Parse(response);
        Assert.That(envelope["error"], Is.Null, response);
        return envelope["result"]!;
    }
}
