// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Test.Threading;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Find;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Eth.Query;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NUnit.Framework;
using NSubstitute;
using Nethermind.Core.Test;
using Nethermind.Core.Test.IO;
using Nethermind.Db.LogIndex;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using Nethermind.State.Repositories;
using Testably.Abstractions;

namespace Nethermind.JsonRpc.TraceStore.Test;

public class OtsRpcModuleTests
{
    [TestCase(true, 0ul, new[] { 3, 3 }, true, false)]
    [TestCase(true, 3ul, new[] { 1, 1 }, false, true)]
    [TestCase(true, 1ul, new int[0], false, true)]
    [TestCase(false, 0ul, new[] { 1, 1 }, false, true)]
    [TestCase(false, 1ul, new[] { 3, 3 }, true, false)]
    [TestCase(false, 3ul, new int[0], true, false)]
    [TestCase(false, ulong.MaxValue, new int[0], true, false)]
    [TestCase(true, 4ul, new[] { 3, 3 }, true, false)]
    [TestCase(true, ulong.MaxValue, new[] { 3, 3 }, true, false)]
    public void Search_preserves_exclusive_cursor_whole_blocks_order_and_flags(bool backwards, ulong cursor, int[] numbers, bool first, bool last)
    {
        using Fixture f = new();
        using ResultWrapper<OtsSearchResult> response = f.Search(backwards, cursor, 1);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        OtsSearchResult page = response.Data;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.Txs.Select(t => t.BlockNumber), Is.EqualTo(numbers.Select(n => (ulong?)n)));
            Assert.That(page.Txs.Select(t => t.TransactionIndex), Is.EqualTo(numbers.Length == 0 ? [] : new long?[] { 1, 0 }));
            Assert.That(page.Receipts.Select(r => r.TransactionHash), Is.EqualTo(page.Txs.Select(t => t.Hash)));
            Assert.That(page.FirstPage, Is.EqualTo(first));
            Assert.That(page.LastPage, Is.EqualTo(last));
        }
    }

    [Test]
    public void Both_directions_return_the_same_complete_history([Values] bool backwards)
    {
        using Fixture f = new();
        using ResultWrapper<OtsSearchResult> response = f.Search(backwards, 0, 25);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Txs.Select(t => t.BlockNumber), Is.EqualTo(new ulong?[] { 3, 3, 1, 1 }));
            Assert.That(response.Data.FirstPage && response.Data.LastPage, Is.True);
        }
    }

    [Test]
    public void Search_matches_sender_only_involvement([Values] bool backwards)
    {
        using Fixture f = new();
        using ResultWrapper<OtsSearchResult> response = backwards
            ? f.Module.ots_searchTransactionsBefore(TestItem.PrivateKeyB.Address, 0, 25)
            : f.Module.ots_searchTransactionsAfter(TestItem.PrivateKeyB.Address, 0, 25);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        OtsSearchResult page = response.Data;
        Assert.That(page.Txs.Select(t => t.Hash), Is.EqualTo(f.Blocks
            .SelectMany(b => b.Transactions).Reverse().Select(t => t.Hash)));
    }

    [Test]
    public void Search_includes_zero_value_reverted_internal_calls_and_deduplicates()
    {
        using Fixture f = new();
        ParityLikeTxTrace trace = f.Traces[3][0];
        trace.Action!.To = TestItem.AddressC;
        trace.Action.Error = "Reverted";
        trace.Action.Subtraces = [Call(TestItem.AddressA), Call(TestItem.AddressA)];
        f.Save(3);
        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 25);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        OtsSearchResult page = response.Data;
        Assert.That(page.Txs.Count(t => t.Hash == trace.TransactionHash), Is.EqualTo(1));
    }

    [Test]
    public void Search_clears_pending_actions_after_an_early_match([Values] bool backwards)
    {
        using Fixture f = new();
        f.AddBlock(Call(TestItem.AddressC), Call(TestItem.AddressC));
        ParityTraceAction root = f.Traces[4][0].Action!;
        root.Subtraces = [Call(TestItem.AddressA), Call(TestItem.AddressA)];
        f.Save(4);
        using ResultWrapper<OtsSearchResult> response = f.Search(backwards, backwards ? 0ul : 3ul, 1);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        OtsSearchResult page = response.Data;
        Assert.That(page.Txs.Select(t => t.Hash), Is.EqualTo(new[] { f.Blocks[4].Transactions[0].Hash }));
    }

    [TestCase(1, true)]
    [TestCase(1, false)]
    [TestCase(17, true)]
    [TestCase(17, false)]
    public void Search_does_not_treat_validated_positions_as_address_matches(int transactionCount, bool backwards)
    {
        using Fixture f = new();
        ParityTraceAction[] actions = new ParityTraceAction[transactionCount];
        for (int i = 0; i < actions.Length; i++) actions[i] = Call(TestItem.AddressC);
        actions[^1] = Call(TestItem.AddressA);
        f.AddBlock(actions);
        f.AddBlock(Call(TestItem.AddressC));

        using ResultWrapper<OtsSearchResult> response = f.Search(backwards, backwards ? 0ul : 3ul, 1);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Txs.Select(t => t.Hash), Is.EqualTo(new[] { f.Blocks[4].Transactions[^1].Hash }));
            Assert.That(response.Data.Receipts.Select(r => r.TransactionHash), Is.EqualTo(response.Data.Txs.Select(t => t.Hash)));
            Assert.That(response.Data.FirstPage, Is.True);
            Assert.That(response.Data.LastPage, Is.False);
        }
    }

    [Test]
    public void Search_uses_each_scanned_blocks_precompile_spec([Values] bool backwards)
    {
        TestSpecProvider specs = new(Shanghai.Instance) { NextForkSpec = Cancun.Instance, ForkOnBlockNumber = 3 };
        using Fixture f = new(specProvider: specs);
        using ResultWrapper<OtsSearchResult> beforeFork = backwards
            ? f.Module.ots_searchTransactionsBefore(PrecompiledAddresses.PointEvaluation, 3, 25)
            : f.Module.ots_searchTransactionsAfter(PrecompiledAddresses.PointEvaluation, 0, 25);
        Assert.That(beforeFork.Result.ResultType, Is.EqualTo(backwards ? ResultType.Success : ResultType.Failure));
        if (backwards) Assert.That(beforeFork.Data.Txs, Is.Empty);
        else Assert.That(beforeFork.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));

        using ResultWrapper<OtsSearchResult> atFork = backwards
            ? f.Module.ots_searchTransactionsBefore(PrecompiledAddresses.PointEvaluation, 0, 25)
            : f.Module.ots_searchTransactionsAfter(PrecompiledAddresses.PointEvaluation, 2, 25);
        Assert.That(atFork.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
    }

    [Test]
    public void Search_reports_a_frame_tx_gas_price_matching_its_receipt([Values] bool backwards, [Values] bool carriesBlobs)
    {
        UInt256 baseFee = 1_000_000_000ul;
        const ulong excessBlobGas = 50_000_000;
        IReleaseSpec spec = Eip8141Prototype.Instance;
        using Fixture f = new(specProvider: new TestSpecProvider(spec));
        Assert.That(BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas, spec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas), Is.True);
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressE, FrameTxTestFrames.Secp256k1Proof(TestItem.AddressE),
            FrameTxTestFrames.SelfVerify(FrameTxTestFrames.PrefixFrameGas), FrameTxTestFrames.Execution());
        if (carriesBlobs) tx.BlobVersionedHashes = [new byte[32]];
        Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, spec, out _, out _, out ulong maxGas), Is.True);
        tx.MaxFee = (UInt256)maxGas * baseFee + (UInt256)maxGas * 3 + maxGas / 2 + (UInt256)tx.GetBlobGas() * feePerBlobGas;
        tx.GasPrice = 100;
        tx.Hash = TestItem.KeccakB;
        f.AddBlock([tx], baseFee, excessBlobGas, Call(TestItem.AddressE));
        Assert.That(tx.CalculateEffectiveGasPrice(true, baseFee), Is.Not.EqualTo(baseFee + 3));

        using ResultWrapper<OtsSearchResult> response = backwards
            ? f.Module.ots_searchTransactionsBefore(TestItem.AddressE, 0, 25)
            : f.Module.ots_searchTransactionsAfter(TestItem.AddressE, 0, 25);

        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((FrameTransactionForRpc)response.Data.Txs.Single()).GasPrice, Is.EqualTo(baseFee + 3));
            Assert.That(response.Data.Receipts.Single().EffectiveGasPrice, Is.EqualTo(baseFee + 3));
        }
    }

    [Test]
    public void Log_only_involvement_and_rewards_are_not_transaction_call_involvement()
    {
        using Fixture f = new();
        f.Traces[3].Add(new() { Action = new() { Type = "reward", Author = TestItem.AddressF } });
        f.Save(3);
        using ResultWrapper<OtsSearchResult> response = f.Module.ots_searchTransactionsBefore(TestItem.AddressF, 0, 25);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        OtsSearchResult page = response.Data;
        Assert.That(page.Txs, Is.Empty);
    }

    [Test]
    public void Search_stops_after_one_more_matching_block()
    {
        using Fixture f = new();
        f.AddBlock(Call(TestItem.AddressA));
        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 1);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Serializer.Reads, Is.EqualTo(2));
            Assert.That(response.Data.LastPage, Is.False);
        }
    }

    [Test]
    public void Missing_history_is_an_error_even_after_a_full_page([Values] bool backwards)
    {
        using Fixture f = new();
        f.Store.Delete(f.Blocks[2].Hash!);
        using ResultWrapper<OtsSearchResult> response = f.Search(backwards, 0, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
            Assert.That(response.Result.Error, Does.Contain("block 2"));
            Assert.That(response.Data, Is.Null);
        }
    }

    [Test]
    public void Incomplete_or_mismatched_traces_are_not_silent_omissions(
        [Values("missing", "duplicate", "wrong-hash", "wrong-block", "no-action", "null-position", "negative-position", "position", "number")] string corruption,
        [Values] bool backwards)
    {
        using Fixture f = new();
        switch (corruption)
        {
            case "missing": f.Traces[3].RemoveAt(0); break;
            case "duplicate": f.Traces[3].Add(f.Traces[3][0]); break;
            case "wrong-hash": f.Traces[3][0].TransactionHash = TestItem.KeccakH; break;
            case "wrong-block": f.Traces[3][0].BlockHash = TestItem.KeccakH; break;
            case "no-action": f.Traces[3][0].Action = null; break;
            case "null-position": f.Traces[3][0].TransactionPosition = null; break;
            case "negative-position": f.Traces[3][0].TransactionPosition = -1; break;
            case "position": f.Traces[3][0].TransactionPosition = 2; break;
            case "number": f.Traces[3][0].BlockNumber = 1; break;
        }
        f.Save(3);
        Assert.Throws<InvalidDataException>(() => TracePositionRecord.Create(f.Blocks[3], f.Traces[3], f.Store.Get(f.Blocks[3].Hash!)!, CancellationToken.None));
        using ResultWrapper<OtsSearchResult> response = f.Search(backwards, 0, 25);
        Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
    }

    [Test]
    public void Missing_receipts_are_an_error()
    {
        using Fixture f = new();
        f.Receipts.RemoveReceipts(f.Blocks[3]);
        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 1);
        Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
    }

    [Test]
    public void Invalid_page_sizes_are_rejected_before_reading_traces([Values(-1, 0, 26, int.MaxValue)] int pageSize)
    {
        using Fixture f = new();
        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, pageSize);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(f.Serializer.Reads, Is.Zero);
        }
    }

    [Test]
    public void Reorg_during_search_does_not_return_a_mixed_page()
    {
        using Fixture f = new();
        Block replacement = Build.A.Block.WithParent(f.Blocks[2]).WithExtraData([1]).TestObject;
        f.Serializer.BeforeRead = () =>
        {
            f.Serializer.BeforeRead = null;
            f.Tree.SuggestBlock(replacement);
            f.Tree.TryUpdateMainChain(replacement.Header, true, true, replacement);
        };
        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 25);
        Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
    }

    [TestCase(true, 1)]
    [TestCase(false, 3)]
    public void Search_rejects_switch_and_back_reorgs_at_scan_boundaries(bool backwards, int expectedReads)
    {
        using Fixture f = new();
        if (backwards)
        {
            f.Traces[2][0].Action = Call(TestItem.AddressA);
            f.Save(2);
        }
        Block sibling = StoreNonmatchingSibling(f, backwards ? f.Blocks[1] : f.Blocks[2]);
        Block tip = backwards ? Build.A.Block.WithParent(sibling).WithExtraData([1]).TestObject : sibling;
        if (backwards) f.Tree.SuggestBlock(tip);
        Block[] replacementBranch = backwards ? [sibling, tip] : [sibling];
        Block[] originalBranch = backwards ? [f.Blocks[2], f.Blocks[3]] : [f.Blocks[3]];
        int reads = 0;
        int switchRead = backwards ? 1 : 2;
        f.Serializer.BeforeRead = () =>
        {
            reads++;
            if (reads == switchRead)
                f.Tree.TryUpdateMainChain(tip.Header, true, true, replacementBranch);
            else if (reads == switchRead + 1)
                f.Tree.TryUpdateMainChain(f.Blocks[3].Header, true, true, originalBranch);
        };

        using ResultWrapper<OtsSearchResult> response = f.Search(backwards, 0, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
            Assert.That(response.Result.Error, Is.EqualTo("Canonical chain changed during OTS search; retry the request."));
            Assert.That(response.Data, Is.Null);
            Assert.That(f.Serializer.Reads, Is.EqualTo(expectedReads));
        }
    }

    [Test]
    public void Trace_types_must_include_calls()
    {
        using Fixture f = new();
        f.TraceConfig.TraceTypes = ParityTraceTypes.Rewards;
        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 1);
        Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
    }

    [Test]
    public void Requests_return_timeout_sources([Values("search", "trace", "missing-trace")] string request)
    {
        using Fixture f = new();
        using CancellationTokenSource timeout = new();
        f.RpcConfig.Timeout = Timeout.Infinite;
        JsonRpcConfigExtension.UseForNextTimeoutInFlow(timeout);
        try
        {
            if (request == "search")
            {
                using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 25);
                Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
            }
            else
            {
                using ResultWrapper<List<OtsTraceEntry>> response = f.Module.ots_traceTransaction(
                    request == "trace" ? f.Blocks[3].Transactions[0].Hash! : TestItem.KeccakF);
                Assert.That(response.Result.ResultType, Is.EqualTo(request == "trace" ? ResultType.Success : ResultType.Failure));
            }
            bool returned = JsonRpcConfigExtension.EndTimeoutInFlow(timeout);
            Assert.That(returned, Is.True);
        }
        finally
        {
            JsonRpcConfigExtension.EndTimeoutInFlow(timeout);
        }
    }

    [Test]
    public void Search_honors_timeout()
    {
        using Fixture f = new();
        using CancellationTokenSource timeout = new();
        f.RpcConfig.Timeout = Timeout.Infinite;
        JsonRpcConfigExtension.UseForNextTimeoutInFlow(timeout);
        try
        {
            f.Serializer.BeforeRead = timeout.Cancel;
            Assert.Throws<OperationCanceledException>(() => f.Search(true, 0, 25));
        }
        finally
        {
            JsonRpcConfigExtension.EndTimeoutInFlow(timeout);
        }
    }

    [Test]
    public void Trace_maps_depth_types_nullable_values_and_revert_output()
    {
        using Fixture f = new();
        ParityTraceAction root = f.Traces[3][0].Action!;
        ParityTraceAction reverted = Call(TestItem.AddressD);
        reverted.Error = "Reverted";
        reverted.Result!.Output = [0xde, 0xad];
        reverted.Subtraces.Add(new() { Type = "suicide", From = TestItem.AddressD, To = TestItem.AddressA, Value = 7, Result = null });
        root.Subtraces =
        [
            new() { Type = "call", CallType = "staticcall", From = TestItem.AddressC, To = TestItem.AddressD },
            new() { Type = "call", CallType = "delegatecall", From = TestItem.AddressC, To = TestItem.AddressD, Value = 9 },
            new() { Type = "create", CreationMethod = "create2", From = TestItem.AddressC, To = TestItem.AddressD, Input = new byte[] { 1 }, Result = new() { Address = TestItem.AddressD, Code = [2] } },
            new() { Type = "call", CallType = "call", From = TestItem.AddressC, To = TestItem.AddressD, IsPrecompiled = true, Value = 1 },
            reverted
        ];
        f.Save(3);
        using ResultWrapper<List<OtsTraceEntry>> response = f.Module.ots_traceTransaction(f.Blocks[3].Transactions[0].Hash!);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        using JsonDocument json = Serialize(response);
        JsonElement entries = json.RootElement.GetProperty("result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Select(e => e.Type), Is.EqualTo(new[] { "CALL", "STATICCALL", "DELEGATECALL", "CREATE2", "CALL", "SELFDESTRUCT" }));
            Assert.That(response.Data.Select(e => e.Depth), Is.EqualTo(new[] { 0, 1, 1, 1, 1, 2 }));
            Assert.That(entries[1].GetProperty("value").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(entries[2].GetProperty("value").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(entries[3].GetProperty("output").GetString(), Is.EqualTo("0x02"));
            Assert.That(entries[4].GetProperty("output").GetString(), Is.EqualTo("0xdead"));
            Assert.That(entries[5].GetProperty("input").GetString(), Is.EqualTo("0x"));
            Assert.That(entries[0].GetProperty("depth").ValueKind, Is.EqualTo(JsonValueKind.Number));
        }
    }

    [Test]
    public void Trace_maps_root_failures_without_an_entered_frame([Values] bool creation)
    {
        using Fixture f = new();
        f.AddBlock(new ParityTraceAction { From = TestItem.AddressB, To = creation ? null : TestItem.AddressC });
        Block block = f.Blocks[^1];
        Transaction tx = block.Transactions[0];
        Address recipient = creation ? ContractAddress.From(tx.SenderAddress, tx.Nonce) : tx.To!;
        ParityLikeTxTracer tracer = new(block, tx, ParityTraceTypes.Trace);
        tracer.MarkAsFailed(recipient, default, [], creation ? nameof(EvmExceptionType.TransactionCollision) : nameof(EvmExceptionType.OutOfGas));
        f.Traces[(int)block.Number][0] = tracer.BuildResult();
        f.Save((int)block.Number);

        using ResultWrapper<List<OtsTraceEntry>> response = f.Module.ots_traceTransaction(tx.Hash!);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        List<OtsTraceEntry> entries = response.Data;
        Assert.That(entries, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries[0].Type, Is.EqualTo(creation ? "CREATE" : "CALL"));
            Assert.That(entries[0].Depth, Is.Zero);
            Assert.That(entries[0].From, Is.EqualTo(tx.SenderAddress));
            Assert.That(entries[0].To, Is.EqualTo(recipient));
            Assert.That(entries[0].Output, Is.Empty);
        }

        foreach (bool backwards in new[] { true, false })
        {
            using ResultWrapper<OtsSearchResult> history = backwards
                ? f.Module.ots_searchTransactionsBefore(recipient, 0, 25)
                : f.Module.ots_searchTransactionsAfter(recipient, 0, 25);
            Assert.That(history.Result.ResultType, Is.EqualTo(ResultType.Success), history.Result.Error);
            OtsSearchResult page = history.Data;
            Assert.That(page.Txs.Select(t => t.Hash), Does.Contain(tx.Hash));
        }
    }

    [Test]
    public void Unknown_transaction_is_an_error()
    {
        using Fixture f = new();
        using ResultWrapper<List<OtsTraceEntry>> response = f.Module.ots_traceTransaction(TestItem.KeccakH);
        Assert.That(response.ErrorCode, Is.EqualTo(ErrorCodes.ResourceNotFound));
    }

    [Test]
    public void Search_wire_format_includes_full_receipts_decimal_timestamp_and_block_log_indexes()
    {
        using Fixture f = new();
        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 1);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        using JsonDocument json = Serialize(response);
        JsonElement receipt = json.RootElement.GetProperty("result").GetProperty("receipts")[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.GetProperty("timestamp").GetUInt64(), Is.EqualTo(f.Blocks[3].Timestamp));
            Assert.That(receipt.GetProperty("logs")[0].GetProperty("logIndex").GetString(), Is.EqualTo("0x1"));
            Assert.That(receipt.GetProperty("transactionHash").GetString(), Is.EqualTo(f.Blocks[3].Transactions[1].Hash!.ToString()));
        }
    }

    [Test]
    public void Search_log_indexes_include_logs_of_unmatched_preceding_transactions([Values] bool backwards)
    {
        using Fixture f = new();
        f.AddBlock(Call(TestItem.AddressC), Call(TestItem.AddressA));
        using ResultWrapper<OtsSearchResult> response = f.Search(backwards, backwards ? 0ul : 3ul, 1);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        OtsSearchResult page = response.Data;
        Assert.That(page.Txs, Has.Count.EqualTo(1));
        using JsonDocument json = Serialize(response);
        JsonElement receipt = json.RootElement.GetProperty("result").GetProperty("receipts")[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Data.Txs[0].Hash, Is.EqualTo(f.Blocks[4].Transactions[1].Hash));
            Assert.That(receipt.GetProperty("logs")[0].GetProperty("logIndex").GetString(), Is.EqualTo("0x1"));
        }
    }

    [Test]
    public void Production_module_registration_exposes_only_the_requested_subset()
    {
        using Fixture f = new();
        IRpcModuleProvider provider = f.Container.Resolve<IRpcModuleProvider>();
        using ResultWrapper<int> response = f.Module.ots_getApiLevel();
        using JsonDocument json = Serialize(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Enabled, Does.Contain(ModuleType.Ots));
            foreach (string method in new[] { "ots_getApiLevel", "ots_searchTransactionsBefore", "ots_searchTransactionsAfter", "ots_traceTransaction" })
                Assert.That(provider.Resolve(method)?.ReadOnly, Is.EqualTo(method == "ots_getApiLevel"), method);
            Assert.That(provider.Resolve("ots_getBlockDetails"), Is.Null);
            Assert.That(json.RootElement.GetProperty("result").GetInt32(), Is.Zero);
        }
    }

    [Test]
    public void Search_recovers_transaction_senders_from_cached_receipts()
    {
        using Fixture f = new();
        _ = f.Receipts.Get(f.Blocks[3]);
        foreach (Transaction transaction in f.Tree.FindBlock(3)!.Transactions) transaction.SenderAddress = null;
        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 1);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        OtsSearchResult page = response.Data;
        Assert.That(page.Txs.Cast<LegacyTransactionForRpc>().Select(tx => tx.From), Is.All.EqualTo(TestItem.AddressB));
    }

    [Test]
    public void Empty_blocks_do_not_require_stored_transaction_traces()
    {
        using Fixture f = new();
        f.AddBlock();
        f.Store.Delete(f.Blocks[4].Hash!);
        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 1);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
        OtsSearchResult page = response.Data;
        Assert.That(page.Txs.Select(tx => tx.BlockNumber), Is.EqualTo(new ulong?[] { 3, 3 }));
    }

    [Test]
    public void Orphaned_transaction_traces_are_not_returned()
    {
        using Fixture f = new();
        Hash256 transactionHash = f.Blocks[3].Transactions[0].Hash!;
        Block replacement = Build.A.Block.WithParent(f.Blocks[2]).WithExtraData([1]).TestObject;
        f.Tree.SuggestBlock(replacement);
        f.Tree.TryUpdateMainChain(replacement.Header, true, true, replacement);
        using ResultWrapper<List<OtsTraceEntry>> response = f.Module.ots_traceTransaction(transactionHash);
        Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Failure));
    }

    [Test]
    public async Task Ots_requires_explicit_rpc_enablement()
    {
        using Fixture f = new();
        f.RpcConfig.EnabledModules = [];
        using JsonDocument args = JsonDocument.Parse("[]");
        JsonRpcContext context = new(RpcEndpoint.Http);
        using JsonRpcResponse response = await f.Container.Resolve<IJsonRpcService>().SendRequestAsync(
            new JsonRpcRequest { JsonRpc = "2.0", Id = 1, Method = "ots_getApiLevel", Params = args.RootElement }, context);
        using JsonDocument json = Serialize(response);
        Assert.That(json.RootElement.TryGetProperty("error", out _), Is.True);
    }

    [Test]
    public async Task Requests_bind_through_the_real_rpc_dispatcher(
        [Values("ots_getApiLevel", "ots_searchTransactionsBefore", "ots_searchTransactionsAfter", "ots_traceTransaction")] string method)
    {
        using Fixture f = new();
        string parameters = method switch
        {
            "ots_getApiLevel" => "[]",
            "ots_traceTransaction" => $"[\"{f.Blocks[3].Transactions[0].Hash}\"]",
            _ => $"[\"{TestItem.AddressA}\",0,25]"
        };
        using JsonDocument args = JsonDocument.Parse(parameters);
        JsonRpcContext context = new(RpcEndpoint.Http);
        using JsonRpcResponse response = await f.Container.Resolve<IJsonRpcService>().SendRequestAsync(
            new JsonRpcRequest { JsonRpc = "2.0", Id = 1, Method = method, Params = args.RootElement }, context);
        using JsonDocument json = Serialize(response);
        Assert.That(json.RootElement.TryGetProperty("result", out _), Is.True, json.RootElement.ToString());
    }

    public static IReleaseSpec[] ExecutionSpecs => [Shanghai.Instance, Osaka.Instance];

    [Test]
    public async Task Production_execution_persists_internal_call_history_including_failed_ancestors(
        [ValueSource(nameof(ExecutionSpecs))] IReleaseSpec spec, [Values] bool revert)
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(spec);
        Prepare init = Prepare.EvmCode.CallWithValue(TestItem.AddressD, 50_000, 1);
        if (revert) init.PushData(0).PushData(0).Op(Instruction.REVERT);
        else init.Op(Instruction.STOP);
        Transaction tx = Build.A.Transaction.WithTo(null).WithNonce(0).WithGasLimit(200_000).WithGasPrice(2_000_000_000).WithValue(10)
            .WithData(init.Done).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = await chain.AddBlock(tx);
        Assert.That(block.Transactions, Has.Length.EqualTo(1));
        IOtsRpcModule module = chain.Container.Resolve<IRpcModuleFactory<IOtsRpcModule>>().Create();
        using ResultWrapper<OtsSearchResult> history = module.ots_searchTransactionsBefore(TestItem.AddressD, 0, 25);
        using ResultWrapper<List<OtsTraceEntry>> trace = module.ots_traceTransaction(tx.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.Result.ResultType, Is.EqualTo(ResultType.Success), history.Result.Error);
            Assert.That(trace.Result.ResultType, Is.EqualTo(ResultType.Success), trace.Result.Error);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.Data.Txs.Select(t => t.Hash), Is.EqualTo(new[] { tx.Hash }));
            Assert.That(history.Data.Receipts[0].Status, Is.EqualTo(revert ? 0 : 1));
            Assert.That(trace.Data.Select(t => t.Type), Is.EqualTo(new[] { "CREATE", "CALL" }));
            Assert.That(trace.Data[1].To, Is.EqualTo(TestItem.AddressD));
            Assert.That(trace.Data[1].Value, Is.EqualTo((Nethermind.Int256.UInt256)1));
        }
    }

    [Test]
    public void Walking_pages_has_no_duplicates_or_omissions([Values] bool backwards, [Values(1, 2, 3, 25)] int pageSize)
    {
        using Fixture f = new();
        f.AddBlock();
        f.AddBlock(Call(TestItem.AddressC));
        f.AddBlock(Call(TestItem.AddressA), Call(TestItem.AddressA), Call(TestItem.AddressA));
        f.AddBlock(Call(TestItem.AddressC));
        f.AddBlock(Call(TestItem.AddressA));
        Hash256[] expected = f.Blocks.SelectMany(b => b.Transactions)
            .Where(t => t.To == TestItem.AddressA).Select(t => t.Hash!).ToArray();
        List<Hash256> actual = [];
        ulong cursor = 0;
        for (int pageNumber = 0; ; pageNumber++)
        {
            Assert.That(pageNumber, Is.LessThan(f.Blocks.Count));
            using ResultWrapper<OtsSearchResult> response = f.Search(backwards, cursor, pageSize);
            Assert.That(response.Result.ResultType, Is.EqualTo(ResultType.Success), response.Result.Error);
            OtsSearchResult page = response.Data;
            Assert.That(page.Txs.Select(t => (t.BlockNumber, t.TransactionIndex)), Is.Ordered.Descending);
            IEnumerable<Hash256> hashes = page.Txs.Select(t => t.Hash!);
            actual.AddRange(backwards ? hashes : hashes.Reverse());
            if (backwards ? page.LastPage : page.FirstPage) break;
            Assert.That(page.Txs, Is.Not.Empty);
            cursor = (backwards ? page.Txs[^1].BlockNumber : page.Txs[0].BlockNumber)!.Value;
        }
        Assert.That(actual, Is.EqualTo(backwards ? expected.Reverse() : expected));
    }

    [Test]
    public async Task Successful_outer_transaction_preserves_failed_child_involvement_but_not_its_balance_change(
        [ValueSource(nameof(ExecutionSpecs))] IReleaseSpec spec, [Values] bool childReverts)
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(spec);
        Prepare childCode = Prepare.EvmCode.CallWithValue(TestItem.AddressF, 50_000, 1);
        if (childReverts) childCode.PushData(0).PushData(0).Op(Instruction.REVERT);
        else childCode.Op(Instruction.STOP);
        Transaction deployment = ExecutionTransaction(0, null, Prepare.EvmCode.ForInitOf(childCode.Done).Done, 0);
        Block deploymentBlock = await chain.AddBlock(deployment);
        Address child = chain.ReceiptStorage.Get(deploymentBlock)[0].ContractAddress!;
        Transaction outer = ExecutionTransaction(1, null, Prepare.EvmCode.CallWithValue(child, 150_000, 2).Op(Instruction.STOP).Done, 10);
        Block block = await chain.AddBlock(outer);
        IOtsRpcModule module = chain.Container.Resolve<IRpcModuleFactory<IOtsRpcModule>>().Create();
        using ResultWrapper<OtsSearchResult> history = module.ots_searchTransactionsBefore(TestItem.AddressF, 0, 25);
        using ResultWrapper<List<OtsTraceEntry>> trace = module.ots_traceTransaction(outer.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.Result.ResultType, Is.EqualTo(ResultType.Success), history.Result.Error);
            Assert.That(trace.Result.ResultType, Is.EqualTo(ResultType.Success), trace.Result.Error);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.Data.Txs.Select(t => t.Hash), Is.EqualTo(new[] { outer.Hash }));
            Assert.That(history.Data.Receipts[0].Status, Is.EqualTo(1));
            Assert.That(trace.Data.Select(t => t.Type), Is.EqualTo(new[] { "CREATE", "CALL", "CALL" }));
            Assert.That(trace.Data.Select(t => t.Depth), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(trace.Data[2].From, Is.EqualTo(child));
            Assert.That(trace.Data[2].To, Is.EqualTo(TestItem.AddressF));
            Assert.That(trace.Data[2].Value, Is.EqualTo((UInt256)1));
            Assert.That(chain.StateReader.GetBalance(block.Header, TestItem.AddressF), Is.EqualTo(childReverts ? UInt256.Zero : UInt256.One));
        }
    }

    [Test]
    public async Task Executed_creations_are_searchable_and_return_deployed_code(
        [ValueSource(nameof(ExecutionSpecs))] IReleaseSpec spec, [Values] bool create2)
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(spec);
        byte[] runtime = [(byte)Instruction.STOP];
        byte[] init = Prepare.EvmCode.ForInitOf(runtime).Done;
        Prepare root = create2 ? Prepare.EvmCode.Create2(init, [1], 1) : Prepare.EvmCode.Create(init, 1);
        Transaction tx = ExecutionTransaction(0, null, root.Op(Instruction.STOP).Done, 10);
        Block block = await chain.AddBlock(tx);
        IOtsRpcModule module = chain.Container.Resolve<IRpcModuleFactory<IOtsRpcModule>>().Create();
        using ResultWrapper<List<OtsTraceEntry>> trace = module.ots_traceTransaction(tx.Hash!);
        Assert.That(trace.Result.ResultType, Is.EqualTo(ResultType.Success), trace.Result.Error);
        Address created = trace.Data[1].To;
        using ResultWrapper<OtsSearchResult> history = module.ots_searchTransactionsBefore(created, 0, 25);
        Assert.That(history.Result.ResultType, Is.EqualTo(ResultType.Success), history.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.Data.Txs.Select(t => t.Hash), Is.EqualTo(new[] { tx.Hash }));
            Assert.That(trace.Data.Select(t => t.Type), Is.EqualTo(new[] { "CREATE", create2 ? "CREATE2" : "CREATE" }));
            Assert.That(trace.Data[1].Depth, Is.EqualTo(1));
            Assert.That(trace.Data[1].Output, Is.EqualTo(runtime));
            Assert.That(chain.StateReader.GetCode(block.Header, created), Is.EqualTo(runtime));
            Assert.That(chain.StateReader.GetBalance(block.Header, created), Is.EqualTo(UInt256.One));
        }
    }

    [Test]
    public async Task Executed_rejected_creations_without_destinations_do_not_fail_the_trace(
        [ValueSource(nameof(ExecutionSpecs))] IReleaseSpec spec, [Values] bool create2)
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(spec);
        byte[] init = [(byte)Instruction.STOP];
        Prepare root = create2 ? Prepare.EvmCode.Create2(init, [1], 1) : Prepare.EvmCode.Create(init, 1);
        root.Call(TestItem.AddressD, 50_000).Op(Instruction.STOP);
        Transaction tx = ExecutionTransaction(0, null, root.Done, 0);
        Block block = await chain.AddBlock(tx);
        Assert.That(block.Transactions, Has.Length.EqualTo(1));
        ParityTraceAction action = ReadExecutionTrace(chain, block).Action!;
        Assert.That(action.Subtraces, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(action.Subtraces[0].Type, Is.EqualTo("create"));
            Assert.That(action.Subtraces[0].CreationMethod, Is.EqualTo(create2 ? "create2" : "create"));
            Assert.That(action.Subtraces[0].Error, Is.EqualTo("Insufficient balance for transfer"));
            Assert.That(action.Subtraces[0].To, Is.Null);
            Assert.That(action.Subtraces[0].Result, Is.Null);
            Assert.That(chain.ReceiptStorage.Get(block)[0].StatusCode, Is.EqualTo(1));
        }
        IOtsRpcModule module = chain.Container.Resolve<IRpcModuleFactory<IOtsRpcModule>>().Create();
        using ResultWrapper<List<OtsTraceEntry>> trace = module.ots_traceTransaction(tx.Hash!);
        Assert.That(trace.Result.ResultType, Is.EqualTo(ResultType.Success), trace.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Data.Select(e => e.Type), Is.EqualTo(new[] { "CREATE", "CALL" }));
            Assert.That(trace.Data.Select(e => e.Depth), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(trace.Data.Select(e => e.To), Is.EqualTo(new[] { ContractAddress.From(tx.SenderAddress, tx.Nonce), TestItem.AddressD }));
        }
    }

    private static IEnumerable<TestCaseData> PrecompileHistoryCases()
    {
        yield return new(Shanghai.Instance, PrecompiledAddresses.Identity, true);
        yield return new(Osaka.Instance, PrecompiledAddresses.Identity, true);
        yield return new(Shanghai.Instance, PrecompiledAddresses.PointEvaluation, false);
        yield return new(Cancun.Instance, PrecompiledAddresses.PointEvaluation, true);
    }

    [TestCaseSource(nameof(PrecompileHistoryCases))]
    public async Task Executed_zero_value_precompile_calls_cannot_certify_history(IReleaseSpec spec, Address destination, bool active)
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(spec);
        Transaction tx = ExecutionTransaction(0, null, Prepare.EvmCode.Call(destination, 50_000).Op(Instruction.STOP).Done, 0);
        Block block = await chain.AddBlock(tx);
        Assert.That(block.Transactions, Has.Length.EqualTo(1));
        ParityTraceAction root = ReadExecutionTrace(chain, block).Action!;
        Assert.That(root.Subtraces, Has.Count.EqualTo(active ? 0 : 1));
        IOtsRpcModule module = chain.Container.Resolve<IRpcModuleFactory<IOtsRpcModule>>().Create();
        foreach (bool backwards in new[] { true, false })
        {
            using ResultWrapper<OtsSearchResult> history = backwards
                ? module.ots_searchTransactionsBefore(destination, 0, 25)
                : module.ots_searchTransactionsAfter(destination, 0, 25);
            if (active)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(history.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
                    Assert.That(history.Result.Error, Does.Contain("precompile history"));
                    Assert.That(history.Data, Is.Null);
                }
            }
            else
            {
                Assert.That(history.Result.ResultType, Is.EqualTo(ResultType.Success), history.Result.Error);
                OtsSearchResult page = history.Data;
                Assert.That(page.Txs.Select(t => t.Hash), Is.EqualTo(new[] { tx.Hash }));
            }
        }
    }

    [Test]
    public async Task Executed_selfdestruct_records_beneficiary_even_when_code_is_retained(
        [ValueSource(nameof(ExecutionSpecs))] IReleaseSpec spec, [Values] bool createdInSameTransaction)
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(spec);
        byte[] code = Prepare.EvmCode.PushData(TestItem.AddressF).Op(Instruction.SELFDESTRUCT).Done;
        Transaction tx = ExecutionTransaction(0, null, createdInSameTransaction ? code : Prepare.EvmCode.ForInitOf(code).Done, 10);
        Block block = await chain.AddBlock(tx);
        Address contract = chain.ReceiptStorage.Get(block)[0].ContractAddress!;
        if (!createdInSameTransaction)
        {
            tx = ExecutionTransaction(1, contract, [], 0);
            block = await chain.AddBlock(tx);
        }
        IOtsRpcModule module = chain.Container.Resolve<IRpcModuleFactory<IOtsRpcModule>>().Create();
        using ResultWrapper<OtsSearchResult> history = module.ots_searchTransactionsBefore(TestItem.AddressF, 0, 25);
        using ResultWrapper<List<OtsTraceEntry>> trace = module.ots_traceTransaction(tx.Hash!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.Result.ResultType, Is.EqualTo(ResultType.Success), history.Result.Error);
            Assert.That(trace.Result.ResultType, Is.EqualTo(ResultType.Success), trace.Result.Error);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.Data.Txs.Select(t => t.Hash), Is.EqualTo(new[] { tx.Hash }));
            Assert.That(trace.Data.Select(t => t.Type), Is.EqualTo(new[] { createdInSameTransaction ? "CREATE" : "CALL", "SELFDESTRUCT" }));
            Assert.That(trace.Data[1].From, Is.EqualTo(contract));
            Assert.That(trace.Data[1].To, Is.EqualTo(TestItem.AddressF));
            Assert.That(trace.Data[1].Value, Is.EqualTo((UInt256)10));
            Assert.That(chain.StateReader.GetBalance(block.Header, TestItem.AddressF), Is.EqualTo((UInt256)10));
            Assert.That(chain.StateReader.GetCode(block.Header, contract), Is.EqualTo(!createdInSameTransaction && spec.IsEip6780Enabled ? code : []));
        }
    }

    private static ParityLikeTxTrace ReadExecutionTrace(BasicTestBlockchain chain, Block block)
    {
        IDb store = chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName);
        Span<byte> bytes = store.GetSpan(block.Hash!);
        try
        {
            Assert.That(bytes.IsEmpty, Is.False);
            List<ParityLikeTxTrace>? traces = chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>().Deserialize(bytes);
            Assert.That(traces, Is.Not.Null);
            ParityLikeTxTrace trace = traces!.Single(t => t.TransactionHash == block.Transactions[0].Hash);
            Assert.That(trace.Action, Is.Not.Null);
            return trace;
        }
        finally
        {
            store.DangerousReleaseMemory(bytes);
        }
    }

    private static Block StoreNonmatchingSibling(Fixture f, Block parent)
    {
        Transaction tx = Build.A.Transaction.WithNonce(parent.Number * 10 + 1).WithTo(TestItem.AddressC)
            .SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = Build.A.Block.WithParent(parent).WithTransactions([tx]).WithExtraData([1]).TestObject;
        f.Tree.SuggestBlock(block);
        ParityLikeTxTrace trace = new()
        {
            BlockHash = block.Hash,
            BlockNumber = block.Number,
            TransactionHash = tx.Hash,
            TransactionPosition = 0,
            Action = Call(TestItem.AddressC)
        };
        f.Store.Set(block.Hash!, f.Serializer.Serialize(new[] { trace }));
        return block;
    }

    [Test]
    public void Search_reports_frame_tx_gas_from_the_including_block_spec()
    {
        using Fixture f = new(specProvider: new TestSpecProvider(Eip8141Prototype.Instance));
        Transaction tx = FrameTxTestFrames.FrameTx(FrameTxTestFrames.SelfVerify(FrameTxTestFrames.PrefixFrameGas));
        tx.ChainId = f.Container.Resolve<ISpecProvider>().ChainId;
        tx.MaxFee = 1_000;
        tx.Hash = TestItem.KeccakH;
        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames!);
        Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, Eip8141Prototype.Instance, out ulong intrinsicGas, out _, out _), Is.True);
        f.AddBlock([tx], [Call(TestItem.AddressA)]);

        using ResultWrapper<OtsSearchResult> response = f.Search(true, 0, 25);

        TransactionForRpc frameTx = response.Data.Txs.Single(t => t.Hash == tx.Hash);
        Assert.That(frameTx.Gas, Is.EqualTo(intrinsicGas + tx.GasLimit));
    }

    private static Transaction ExecutionTransaction(ulong nonce, Address? to, byte[] data, UInt256 value) =>
        Build.A.Transaction.WithTo(to).WithNonce(nonce).WithGasLimit(500_000).WithGasPrice(2_000_000_000)
            .WithValue(value).WithData(data).SignedAndResolved(TestItem.PrivateKeyB).TestObject;

    private static Task<BasicTestBlockchain> CreateExecutionChain(IReleaseSpec spec, bool capturePrecompiles = false)
    {
        TraceStoreConfig traceConfig = new() { Enabled = true, BlocksToKeep = 0, CapturePrecompiles = capturePrecompiles };
        JsonRpcConfig rpcConfig = new();
        return BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(spec))
            .AddSingleton<ITraceStoreConfig>(traceConfig)
            .AddSingleton<IJsonRpcConfig>(rpcConfig)
            .AddModule(new TraceStorePlugin(traceConfig, rpcConfig).Module));
    }

    private static JsonDocument Serialize(JsonRpcResponse response)
    {
        ArrayBufferWriter<byte> buffer = new();
        JsonRpcResponseWriter.Write(buffer, response, EthereumJsonSerializer.JsonOptions);
        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    private static ParityTraceAction Call(Address to) => new()
    {
        Type = "call",
        CallType = "call",
        From = TestItem.PrivateKeyB.Address,
        To = to
    };

    [Test]
    public async Task Stored_trace_source_reads_index_candidates_or_every_block([Values] bool indexed, [Values] bool descending)
    {
        using IndexEnvironment? env = indexed ? new() : null;
        await using Fixture f = new(env);
        if (indexed) await BuildIndex(f);
        IStoredTraceSource source = f.Container.Resolve<IStoredTraceSource>();
        ulong[] Read(params Address[] addresses) => [.. source.Read(1, 3, descending, addresses, CancellationToken.None).Select(static b => b.Header.Number)];
        ulong[] Ordered(params ulong[] blocks) => descending ? [.. Enumerable.Reverse(blocks)] : blocks;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(), Is.EqualTo(Ordered(1, 2, 3)));
            Assert.That(Read(TestItem.AddressA), Is.EqualTo(indexed ? Ordered(1, 3) : Ordered(1, 2, 3)));
            Assert.That(Read(TestItem.AddressA, TestItem.AddressC), Is.EqualTo(Ordered(1, 2, 3)));
            Assert.That(source.Read(1, 3, descending, [], CancellationToken.None).First().Traces, Is.EqualTo(f.Traces[descending ? 3 : 1]).Using<ParityLikeTxTrace>(static (a, b) => a.TransactionHash == b.TransactionHash));
        }

        f.Store.Remove(f.Blocks[2].Hash!.Bytes);
        Assert.That(() => source.Read(1, 3, descending, [], CancellationToken.None).ToList(), Throws.InstanceOf<ResourceNotFoundException>());
    }

    [Test]
    public async Task Stored_trace_source_scans_outside_the_index_and_reads_no_traces_of_blocks_without_transactions([Values] bool indexed, [Values] bool descending)
    {
        using IndexEnvironment? env = indexed ? new() : null;
        await using Fixture f = new(env, lag: 1);
        f.AddBlock();
        f.Store.Remove(f.Blocks[4].Hash!.Bytes);
        if (indexed) await BuildIndex(f);
        IStoredTraceSource source = f.Container.Resolve<IStoredTraceSource>();
        Address precompile = new("0x0000000000000000000000000000000000000001");
        (ulong, int)[] Read(ulong low, ulong high, params Address[] addresses) =>
            [.. source.Read(low, high, descending, addresses, CancellationToken.None).Select(static b => (b.Header.Number, b.Traces.Count))];
        (ulong, int)[] Ordered(params (ulong, int)[] blocks) => descending ? [.. Enumerable.Reverse(blocks)] : blocks;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(0, 4, TestItem.AddressA), Is.EqualTo(indexed ? Ordered((0, 0), (1, 2), (3, 2), (4, 0)) : Ordered((0, 0), (1, 2), (2, 1), (3, 2), (4, 0))));
            Assert.That(Read(1, 3, precompile), Is.EqualTo(Ordered((1, 2), (2, 1), (3, 2))));
        }
    }

    [Test]
    public async Task Stored_trace_source_preserves_creation_revert_data([ValueSource(nameof(ExecutionSpecs))] IReleaseSpec spec)
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(spec, capturePrecompiles: true);
        byte[] init = Prepare.EvmCode.PushData(0xab).PushData(0).Op(Instruction.MSTORE8)
            .PushData(1).PushData(0).Op(Instruction.REVERT).Done;
        Block block = await chain.AddBlock(ExecutionTransaction(0, null, init, 0));
        QueryTraceFilter filter = new(null, null, null, true, false, null);
        IStoredTraceSource source = chain.Container.Resolve<IStoredTraceSource>();
        QueryFrame direct = source.ReadFrames(block.Number, block.Number, false, filter, CancellationToken.None).Single().Frames.Single();
        List<QueryFrame> frames = [];
        QueryFrame.CollectFromTraces(block.Header, [ReadExecutionTrace(chain, block)], false, filter, frames);
        QueryFrame decoded = frames.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(direct.Output, Is.EqualTo("0xab"));
            Assert.That(decoded.Output, Is.EqualTo("0xab"));
            Assert.That(JsonSerializer.Serialize(direct, EthereumJsonSerializer.JsonOptions), Is.EqualTo(JsonSerializer.Serialize(decoded, EthereumJsonSerializer.JsonOptions)));
        }
    }

    [Test]
    public async Task Stored_trace_source_read_frames_matches_deserialized_traces([Values] bool descending, [Values] bool includeReverted, [Values] bool transfersOnly)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        ParityTraceAction nested = new()
        {
            Type = "call",
            CallType = "call",
            From = TestItem.AddressA,
            To = TestItem.AddressB,
            Value = 10,
            Gas = 50_000,
            Input = new byte[] { 0xa9, 0x05, 0x9c, 0xbb, 0x01 },
            TraceAddress = new[] { 0 },
            Result = new ParityTraceResult { GasUsed = 12_000, Output = [0x01] },
            Subtraces =
            [
                new ParityTraceAction
                {
                    Type = "call",
                    CallType = "delegatecall",
                    From = TestItem.AddressB,
                    To = TestItem.AddressC,
                    Value = 10,
                    Gas = 20_000,
                    Input = Array.Empty<byte>(),
                    TraceAddress = new[] { 0, 0 },
                    Result = new ParityTraceResult { GasUsed = 1_000, Output = [] },
                },
                new ParityTraceAction
                {
                    Type = "create",
                    CreationMethod = "create2",
                    From = TestItem.AddressB,
                    Value = 5,
                    Gas = 30_000,
                    Input = new byte[] { 0x60, 0x00 },
                    TraceAddress = new[] { 0, 1 },
                    Result = new ParityTraceResult { Address = TestItem.AddressD, Code = [0xfe], GasUsed = 2_000 },
                },
                new ParityTraceAction
                {
                    Type = "suicide",
                    From = TestItem.AddressD,
                    To = TestItem.AddressE,
                    Value = 5,
                    TraceAddress = new[] { 0, 2 },
                    Result = null,
                },
            ],
            Error = "Reverted",
        };
        ParityTraceAction okRoot = new()
        {
            Type = "call",
            CallType = "call",
            From = TestItem.AddressA,
            To = TestItem.AddressC,
            Value = 1,
            Gas = 100_000,
            Input = new byte[] { 0xa9, 0x05, 0x9c, 0xbb },
            TraceAddress = Array.Empty<int>(),
            Result = new ParityTraceResult { GasUsed = 21_000, Output = [] },
            Subtraces = [nested],
        };
        ParityTraceAction hiddenParent = new()
        {
            Type = "call",
            CallType = "call",
            IncludeInTrace = false,
            From = TestItem.AddressA,
            To = TestItem.AddressB,
            Value = 0,
            TraceAddress = Array.Empty<int>(),
            Subtraces =
            [
                new ParityTraceAction
                {
                    Type = "call",
                    CallType = "call",
                    From = TestItem.AddressB,
                    To = TestItem.AddressD,
                    Value = 7,
                    Gas = 10_000,
                    TraceAddress = new[] { 0 },
                    Result = new ParityTraceResult { GasUsed = 500, Output = [0xaa] },
                }
            ],
        };
        Transaction tx1 = Build.A.Transaction.WithNonce(100).WithTo(TestItem.AddressC).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction tx2 = Build.A.Transaction.WithNonce(101).WithTo(TestItem.AddressB).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        f.AddBlock([tx1, tx2], [okRoot, hiddenParent]);
        await BuildIndex(f);

        IStoredTraceSource source = f.Container.Resolve<IStoredTraceSource>();
        QueryTraceFilter[] filters =
        [
            new(null, null, null, includeReverted, transfersOnly, null),
            new([TestItem.AddressA], null, null, includeReverted, transfersOnly, null),
            new(null, [TestItem.AddressD], null, includeReverted, transfersOnly, null),
            new(null, [TestItem.AddressE], null, includeReverted, transfersOnly, null),
            new(null, [TestItem.AddressA], null, includeReverted, transfersOnly, null), // SIMD negative: AddressA only in "from"
            new(null, null, [[0xa9, 0x05, 0x9c, 0xbb]], includeReverted, transfersOnly, null),
        ];

        ulong high = f.Blocks[^1].Number;
        foreach (QueryTraceFilter filter in filters)
        {
            List<string> fast = [];
            foreach ((BlockHeader _, List<QueryFrame> frames) in source.ReadFrames(1, high, descending, filter, CancellationToken.None))
            {
                foreach (QueryFrame frame in frames)
                    fast.Add(System.Text.Json.JsonSerializer.Serialize(frame, Serialization.Json.EthereumJsonSerializer.JsonOptions));
            }

            List<string> slow = [];
            IReadOnlyList<Address> addrs = filter.From is { Count: > 0 } fa ? [.. fa] : filter.To is { Count: > 0 } ta ? [.. ta] : [];
            foreach ((BlockHeader hdr, IReadOnlyList<ParityLikeTxTrace> traces) in source.Read(1, high, descending, addrs, CancellationToken.None))
            {
                List<QueryFrame> frames = [];
                QueryFrame.CollectFromTraces(hdr, traces, descending, filter, frames);
                foreach (QueryFrame frame in frames)
                    slow.Add(System.Text.Json.JsonSerializer.Serialize(frame, Serialization.Json.EthereumJsonSerializer.JsonOptions));
            }

            Assert.That(fast, Is.EqualTo(slow));
        }
    }

    [TestCase("pruned")]
    [TestCase("gap")]
    [TestCase("partial")]
    [TestCase("wrong-block")]
    [TestCase("missing-action")]
    [TestCase("empty")]
    public async Task Query_requires_complete_stored_history(string fault)
    {
        await using Fixture f = new(positions: true);
        switch (fault)
        {
            case "pruned": f.Store.Delete(f.Blocks[1].Hash!); break;
            case "gap": f.Store.Delete(f.Blocks[2].Hash!); break;
            case "partial": f.Traces[3].RemoveAt(1); f.Save(3); break;
            case "wrong-block": f.Store.Set(f.Blocks[3].Hash!, f.Serializer.Serialize(f.Traces[1])); break;
            case "missing-action": f.Traces[3][0].Action = null; f.Save(3); break;
            case "empty": f.Traces[3].Clear(); f.Save(3); break;
        }

        IQueryRpcModule module = f.Container.Resolve<IRpcModuleFactory<IQueryRpcModule>>().Create();
        using JsonDocument doc = JsonDocument.Parse("""{"order":"desc","fromBlock":"0x3","toBlock":"0x1","target":"0x1","fields":{"traces":["type"],"transactions":["hash"]}}""");
        using ResultWrapper<QueryResponse> result = module.eth_queryTraces(doc.RootElement);
        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.StandardResourceNotFound));
    }

    [Test]
    public async Task Query_requires_call_tracing()
    {
        await using Fixture f = new(traceTypes: ParityTraceTypes.Rewards);
        IQueryRpcModule module = f.Container.Resolve<IRpcModuleFactory<IQueryRpcModule>>().Create();
        using JsonDocument doc = JsonDocument.Parse("{}");
        using ResultWrapper<QueryResponse> traces = module.eth_queryTraces(doc.RootElement);
        using ResultWrapper<QueryResponse> transfers = module.eth_queryTransfers(doc.RootElement);
        Assert.That((traces.ErrorCode, transfers.ErrorCode), Is.EqualTo((ErrorCodes.MethodNotSupported, ErrorCodes.MethodNotSupported)));
    }

    [Test]
    public async Task Query_preserves_precompiles_and_sibling_positions([Values] bool legacy)
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(Osaka.Instance, capturePrecompiles: true);
        Address identity = PrecompiledAddresses.Identity;
        byte[] code = Prepare.EvmCode.Call(identity, 50_000).Call(TestItem.AddressF, 50_000).Op(Instruction.STOP).Done;
        Block deployment = await chain.AddBlock(ExecutionTransaction(0, null, Prepare.EvmCode.ForInitOf(code).Done, 0));
        Address child = chain.ReceiptStorage.Get(deployment)[0].ContractAddress!;
        byte[] init = Prepare.EvmCode.Call(identity, 50_000).Call(identity, 50_000)
            .Call(child, 100_000).Call(identity, 50_000).Op(Instruction.STOP).Done;
        Block block = await chain.AddBlock(ExecutionTransaction(1, null, init, 0));
        ParityLikeTxTrace trace = ReadExecutionTrace(chain, block);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Action!.Subtraces.Select(a => a.To), Is.EqualTo(new[] { child }));
            Assert.That(trace.Precompiles!.Select(a => a.To), Is.EqualTo(Enumerable.Repeat(identity, 4)));
        }
        QueryTraceFilter filter = new(null, null, null, true, false, null);
        if (legacy)
        {
            ParityLikeTxTrace old = new()
            {
                Action = trace.Action,
                BlockHash = trace.BlockHash,
                BlockNumber = trace.BlockNumber,
                TransactionHash = trace.TransactionHash,
                TransactionPosition = trace.TransactionPosition
            };
            byte[] data = chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>().Serialize([old]);
            chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName).Set(block.Hash!, data);
            StoredTraceSource unavailable = new(chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName),
                chain.Container.Resolve<IBlockFinder>(), chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>(), chain.Container.Resolve<ISpecProvider>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => unavailable.Read(block.Number, block.Number, false, [], CancellationToken.None).ToList(),
                    Throws.InstanceOf<ResourceNotFoundException>());
                Assert.That(() => unavailable.ReadFrames(block.Number, block.Number, false, filter, CancellationToken.None).ToList(),
                    Throws.InstanceOf<ResourceNotFoundException>());
            }
        }
        IStoredTraceSource source = chain.Container.Resolve<IStoredTraceSource>();
        List<QueryFrame> frames = source.ReadFrames(block.Number, block.Number, false, filter, CancellationToken.None).Single().Frames;
        List<QueryFrame> decoded = [];
        QueryFrame.CollectFromTraces(block.Header, source.Read(block.Number, block.Number, false, [], CancellationToken.None).Single().Traces, false, filter, decoded);
        using (Assert.EnterMultipleScope())
        {
            Address[] expected = [identity, identity, child, identity, TestItem.AddressF, identity];
            Assert.That(frames.Skip(1).Select(a => a.To), Is.EqualTo(expected.Select(a => a.ToString())));
            Assert.That(frames.Select(a => a.TraceAddress), Is.EqualTo(new int[][] { [], [0], [1], [2], [2, 0], [2, 1], [3] }));
            static string Encode(QueryFrame frame) => JsonSerializer.Serialize(frame, EthereumJsonSerializer.JsonOptions);
            Assert.That(frames.Select(Encode), Is.EqualTo(decoded.Select(Encode)));
        }
    }

    [Test]
    public async Task TraceStore_capture_precompiles_is_opt_in_and_preserves_legacy_persistence_by_default([Values] bool capturePrecompiles)
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(Osaka.Instance, capturePrecompiles: capturePrecompiles);
        Address identity = PrecompiledAddresses.Identity;
        byte[] payload = [0xde, 0xad, 0xbe, 0xef, 0xca, 0xfe, 0xba, 0xbe];
        byte[] runtime = Prepare.EvmCode
            .PushData(payload)
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(payload.Length)
            .PushData(0)
            .PushData(payload.Length)
            .PushData(32 - payload.Length)
            .PushData(0)
            .PushData(identity)
            .PushData(50_000)
            .Op(Instruction.CALL)
            .Op(Instruction.STOP)
            .Done;
        Block deployment = await chain.AddBlock(ExecutionTransaction(0, null, Prepare.EvmCode.ForInitOf(runtime).Done, 0));
        Address caller = chain.ReceiptStorage.Get(deployment)[0].ContractAddress!;
        Block block = await chain.AddBlock(ExecutionTransaction(1, caller, [], 0));

        IDb store = chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName);
        ITraceSerializer<ParityLikeTxTrace> serializer = chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>();
        ParityLikeTxTrace trace = ReadExecutionTrace(chain, block);

        string persistedJson;
        Span<byte> compressed = store.GetSpan(block.Hash!);
        try
        {
            using MemoryStream ms = new(compressed.ToArray());
            using System.IO.Compression.GZipStream gzip = new(ms, System.IO.Compression.CompressionMode.Decompress);
            using StreamReader sr = new(gzip);
            persistedJson = sr.ReadToEnd();
        }
        finally
        {
            store.DangerousReleaseMemory(compressed);
        }

        QueryTraceFilter filter = new(null, null, null, true, false, null);
        StoredTraceSource noReplay = new(store, chain.BlockFinder, serializer, chain.SpecProvider);
        IStoredTraceSource liveSource = chain.Container.Resolve<IStoredTraceSource>();

        if (!capturePrecompiles)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trace.Precompiles, Is.Null);
                Assert.That(trace.Action!.Subtraces, Is.Empty);
                Assert.That(persistedJson, Does.Not.Contain("\"precompiles\""));
                Assert.That(persistedJson, Does.Not.Contain("deadbeefcafebabe"));
                Assert.That(() => noReplay.ReadFrames(block.Number, block.Number, false, filter, CancellationToken.None).ToList(),
                    Throws.InstanceOf<ResourceNotFoundException>());
            }

            List<QueryFrame> replayed = liveSource.ReadFrames(block.Number, block.Number, false, filter, CancellationToken.None).Single().Frames;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(replayed, Has.Count.EqualTo(2));
                Assert.That(replayed[1].To, Is.EqualTo(identity.ToString()));
                Assert.That(replayed[1].Input, Is.EqualTo("0xdeadbeefcafebabe"));
                Assert.That(replayed[1].Output, Is.EqualTo("0xdeadbeefcafebabe"));
            }
        }
        else
        {
            List<QueryFrame> direct = noReplay.ReadFrames(block.Number, block.Number, false, filter, CancellationToken.None).Single().Frames;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trace.Precompiles, Has.Count.EqualTo(1));
                Assert.That(trace.Precompiles![0].To, Is.EqualTo(identity));
                Assert.That(persistedJson, Does.Contain("\"precompiles\""));
                Assert.That(direct, Has.Count.EqualTo(2));
                Assert.That(direct[1].To, Is.EqualTo(identity.ToString()));
                Assert.That(direct[1].Input, Is.EqualTo("0xdeadbeefcafebabe"));
                Assert.That(direct[1].Output, Is.EqualTo("0xdeadbeefcafebabe"));
            }
        }
    }

    [Test]
    public async Task Stored_trace_source_replays_legacy_block_despite_extra_trace_rpc_module_decorator()
    {
        TraceStoreConfig traceConfig = new() { Enabled = true, BlocksToKeep = 0, CapturePrecompiles = false };
        JsonRpcConfig rpcConfig = new();
        ITraceRpcModule? extraDecorator = null;
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder =>
        {
            builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Osaka.Instance))
                .AddSingleton<ITraceStoreConfig>(traceConfig)
                .AddSingleton<IJsonRpcConfig>(rpcConfig)
                .AddDecorator<ITraceRpcModule>((_, inner) => extraDecorator = Substitute.For<ITraceRpcModule>())
                .AddModule(new TraceStorePlugin(traceConfig, rpcConfig).Module);
        });

        Address identity = PrecompiledAddresses.Identity;
        byte[] payload = [0xde, 0xad, 0xbe, 0xef];
        byte[] runtime = Prepare.EvmCode
            .PushData(payload)
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(payload.Length)
            .PushData(0)
            .PushData(payload.Length)
            .PushData(32 - payload.Length)
            .PushData(0)
            .PushData(identity)
            .PushData(50_000)
            .Op(Instruction.CALL)
            .Op(Instruction.STOP)
            .Done;
        Block deployment = await chain.AddBlock(ExecutionTransaction(0, null, Prepare.EvmCode.ForInitOf(runtime).Done, 0));
        Address caller = chain.ReceiptStorage.Get(deployment)[0].ContractAddress!;
        Block block = await chain.AddBlock(ExecutionTransaction(1, caller, [], 0));

        // Confirm the extra decorator wraps ITraceRpcModule before TraceStoreRpcModule does.
        ITraceRpcModule decoratedRpc = chain.Container.Resolve<IRpcModuleFactory<ITraceRpcModule>>().Create();
        IStoredTraceSource source = chain.Container.Resolve<IStoredTraceSource>();
        QueryTraceFilter filter = new(null, null, null, true, false, null);

        source.EnsureRangeAvailable(block.Number, block.Number, CancellationToken.None);
        List<QueryFrame> frames = source.ReadFrames(block.Number, block.Number, false, filter, CancellationToken.None).Single().Frames;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoratedRpc, Is.InstanceOf<TraceStoreRpcModule>());
            Assert.That(extraDecorator, Is.Not.Null);
            Assert.That(ReadExecutionTrace(chain, block).HasCapturedPrecompiles(), Is.False);
            Assert.That(frames, Has.Count.EqualTo(2));
            Assert.That(frames[1].To, Is.EqualTo(identity.ToString()));
            Assert.That(frames[1].Input, Is.EqualTo("0xdeadbeef"));
            Assert.That(frames[1].Output, Is.EqualTo("0xdeadbeef"));
        }
    }

    [Test]
    public async Task Query_pre_byzantium_transaction_status_uses_real_trace_store_without_capture_precompiles_or_replay()
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(SpuriousDragon.Instance, capturePrecompiles: false);

        byte[] deployBad = Prepare.EvmCode
            .PushData(new byte[] { 0xfe }).PushData(0).Op(Instruction.MSTORE8)
            .PushData(1).PushData(0).Op(Instruction.RETURN).Done;
        Block deployment = await chain.AddBlock(ExecutionTransaction(0, null, deployBad, 0));
        Address badContract = chain.ReceiptStorage.Get(deployment)[0].ContractAddress!;

        Transaction okZeroLogTx = ExecutionTransaction(1, TestItem.AddressC, [], 1);
        Transaction failedTx = ExecutionTransaction(2, badContract, [], 0);
        Block block = await chain.AddBlock(okZeroLogTx, failedTx);

        TxReceipt[] receipts = chain.ReceiptStorage.Get(block);
        IDb traceDb = chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName);
        ITraceSerializer<ParityLikeTxTrace> serializer = chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>();

        // Simulate pruned parent state by omitting any replayerFactory on the real StoredTraceSource.
        StoredTraceSource noReplaySource = new(
            traceDb,
            chain.BlockFinder,
            serializer,
            chain.SpecProvider,
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, CapturePrecompiles = false });

        JsonRpcConfig rpcConfig = new() { Timeout = -1 };
        IQueryRpcModule queryModule = new QueryRpcModule(
            chain.BlockFinder,
            chain.Container.Resolve<IBlockchainBridge>(),
            chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey),
            chain.Container.Resolve<ILogFinder>(),
            chain.Container.Resolve<FilterStore>(),
            chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            rpcConfig,
            chain.Container.Resolve<ILogIndexStorage>(),
            noReplaySource);

        using ResultWrapper<QueryResponse> txResult = queryModule.eth_queryTransactions(JsonSerializer.SerializeToElement(new
        {
            fromBlock = block.Number.ToHexString(true),
            toBlock = block.Number.ToHexString(true),
            fields = new { transactions = new[] { "transactionIndex", "status" } },
        }, EthereumJsonSerializer.JsonOptions));

        using JsonDocument txJson = Serialize(new JsonRpcSuccessResponse { Id = 1, Result = txResult.Data });
        JsonElement txs = txJson.RootElement.GetProperty("result").GetProperty("data").GetProperty("transactions");

        // Frame queries on the same block must still fail -32001 because CapturePrecompiles=false and no replay is available.
        using ResultWrapper<QueryResponse> traceResult = queryModule.eth_queryTraces(JsonSerializer.SerializeToElement(new
        {
            fromBlock = block.Number.ToHexString(true),
            toBlock = block.Number.ToHexString(true),
            fields = new { traces = new[] { "type" } },
        }, EthereumJsonSerializer.JsonOptions));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipts, Has.Length.EqualTo(2));
            Assert.That(receipts[0].PostTransactionState, Is.Not.Null);
            Assert.That(ReadExecutionTrace(chain, block).HasCapturedPrecompiles(), Is.False);
            Assert.That(txResult.Result.ResultType, Is.EqualTo(ResultType.Success), txResult.Result.Error);
            Assert.That(txs.GetArrayLength(), Is.EqualTo(2));
            Assert.That(txs[0].GetProperty("status").GetString(), Is.EqualTo("0x1"));
            Assert.That(txs[1].GetProperty("status").GetString(), Is.EqualTo("0x0"));
            Assert.That(traceResult.ErrorCode, Is.EqualTo(ErrorCodes.StandardResourceNotFound));
        }
    }

    [Test]
    public async Task Query_traces_indexed_empty_candidates_canceled_during_seek_returns_limit_exceeded([Values] bool descending)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env);
        await BuildIndex(f);

        StoredTraceSource source = (StoredTraceSource)f.Container.Resolve<IStoredTraceSource>();
        QueryRpcModule queryModule = (QueryRpcModule)f.Container.Resolve<IRpcModuleFactory<IQueryRpcModule>>().Create();

        CancellationTokenSource? scanBudget = null;
        int seekCalls = 0;
        queryModule.ScanBudgetFactory = () =>
        {
            scanBudget = new CancellationTokenSource();
            return scanBudget;
        };
        source.OnAfterFindCandidates = () =>
        {
            seekCalls++;
            scanBudget?.Cancel();
        };

        using ResultWrapper<QueryResponse> result = queryModule.eth_queryTraces(JsonSerializer.SerializeToElement(new
        {
            order = descending ? "desc" : "asc",
            fromBlock = descending ? "0x3" : "0x1",
            toBlock = descending ? "0x1" : "0x3",
            filter = new { from = new[] { TestItem.AddressF.ToString() } },
            fields = new { traces = new[] { "type" } },
        }, EthereumJsonSerializer.JsonOptions));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seekCalls, Is.EqualTo(1));
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.LimitExceeded));
        }
    }

    [Test]
    public async Task Query_preserves_exceptional_gas([Values] bool compressed)
    {
        await using Fixture f = new(positions: compressed);
        Block block = f.Blocks[2];
        Transaction tx = block.Transactions[0];
        ParityLikeTxTracer tracer = new(block, tx, ParityTraceTypes.Trace) { CapturePrecompiles = true };
        tracer.ReportAction(79_000, UInt256.Zero, tx.SenderAddress!, tx.To!, ReadOnlyMemory<byte>.Empty, ExecutionType.TRANSACTION);
        tracer.ReportActionError(EvmExceptionType.BadInstruction);
        f.Traces[2] = [tracer.BuildResult()];
        f.Save(2);
        IStoredTraceSource source = f.Container.Resolve<IStoredTraceSource>();
        QueryTraceFilter filter = new(null, null, null, true, false, ["gasUsed"]);
        QueryFrame frame = source.ReadFrames(2, 2, false, filter, CancellationToken.None).Single().Frames.Single();
        Assert.That(frame.GasUsed, Is.EqualTo("0x13498"));
    }

    [Test]
    public async Task Stored_trace_source_short_descending_page_rejects_unreplayable_legacy_block([Values] bool indexed)
    {
        using IndexEnvironment? env = indexed ? new() : null;
        await using Fixture f = new(env);
        // Add a parent block (4) whose state root has been pruned (not in state store),
        // a legacy block (5) whose trace key exists without Precompiles, and a post-upgrade block (6).
        Block parentPruned = Build.A.Block.WithParent(f.Blocks[^1]).WithStateRoot(TestItem.KeccakF)
            .WithReceiptsRoot(TestItem.KeccakA).WithTimestamp(48).TestObject;
        f.Tree.SuggestBlock(parentPruned);
        f.Tree.TryUpdateMainChain(parentPruned.Header, true, true, parentPruned);
        f.Blocks.Add(parentPruned);
        f.Traces[4] = [];

        f.AddBlock(Call(TestItem.AddressA)); // block 5 (parent is pruned block 4)
        f.AddBlock(Call(TestItem.AddressA)); // block 6 (post-upgrade)
        f.Traces[5][0].Precompiles = null;
        f.Save(5);
        if (indexed) await BuildIndex(f);

        IStoredTraceSource source = f.Container.Resolve<IStoredTraceSource>();
        QueryTraceFilter filter = new(null, null, null, false, false, null);

        // Even though block 6 is valid and would satisfy target=1 on a descending page, block 5 is legacy without parent state.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => source.ReadFrames(5, 6, descending: true, filter, CancellationToken.None).Take(1).ToList(),
                Throws.InstanceOf<ResourceNotFoundException>());
            Assert.That(() => source.EnsureRangeAvailable(5, 6, CancellationToken.None),
                Throws.InstanceOf<ResourceNotFoundException>());
        }
    }

    [Test]
    public async Task Query_traces_and_transfers_eip8141_independent_frame_failure_and_rollback([Values] bool rolledBack)
    {
        await using Fixture f = new(positions: true);
        Block block = f.Blocks[2];
        Transaction tx = block.Transactions[0];

        // Frame 0 (verify) succeeds; Frame 1 transfers 5 wei and succeeds; Frame 2 reverts.
        // Root carries aggregate "frame failed" status.
        // When rolledBack == false: Frame 1 is an independent sibling whose transfer committed (reverted=false).
        // When rolledBack == true: Frame 1 was rolled back along with Frame 2 via ReportFramesRolledBack(1, 2) (reverted=true).
        ParityTraceAction frame0 = new()
        {
            Type = "call", CallType = "call", From = Eip8141Constants.EntryPointAddress, To = TestItem.AddressA,
            Gas = 50_000, Value = 0, TraceAddress = new([0]), Result = new ParityTraceResult { GasUsed = 10_000, Output = [] }
        };
        ParityTraceAction frame1Child = new()
        {
            Type = "call", CallType = "call", From = TestItem.AddressB, To = TestItem.AddressD,
            Gas = 30_000, Value = 2, TraceAddress = new([1, 0]), Result = new ParityTraceResult { GasUsed = 5_000, Output = [] }
        };
        ParityTraceAction frame1 = new()
        {
            Type = "call", CallType = "call", From = TestItem.AddressA, To = TestItem.AddressB,
            Gas = 60_000, Value = 5, TraceAddress = new([1]), Result = new ParityTraceResult { GasUsed = 20_000, Output = [] },
            Subtraces = [frame1Child]
        };
        ParityTraceAction frame2 = new()
        {
            Type = "call", CallType = "call", From = TestItem.AddressA, To = TestItem.AddressC,
            Gas = 40_000, Value = 7, TraceAddress = new([2]), Error = "Reverted",
            Result = new ParityTraceResult { GasUsed = 15_000, Output = [] }
        };
        ParityTraceAction root = new()
        {
            Type = "call", CallType = "call", From = TestItem.AddressA, To = Eip8141Constants.EntryPointAddress,
            Gas = 200_000, Value = 0, TraceAddress = CappedArray<int>.Empty, Error = ParityLikeTxTracer.FrameTxFailedError,
            Result = new ParityTraceResult { GasUsed = 50_000, Output = [] },
            Subtraces = [frame0, frame1, frame2]
        };

        ParityLikeTxTrace trace = new()
        {
            BlockHash = block.Hash,
            BlockNumber = block.Number,
            TransactionHash = tx.Hash,
            TransactionPosition = 0,
            Precompiles = [],
            RolledBackFrames = rolledBack ? [1, 2] : null,
            Action = root
        };
        f.Traces[2] = [trace];
        f.Save(2);

        IStoredTraceSource source = f.Container.Resolve<IStoredTraceSource>();
        QueryTraceFilter committedTransfers = new(null, null, null, IncludeReverted: false, TransfersOnly: true, SelectedFields: null);
        QueryTraceFilter allFrames = new(null, null, null, IncludeReverted: true, TransfersOnly: false, SelectedFields: null);

        List<QueryFrame> directTransfers = source.ReadFrames(2, 2, false, committedTransfers, CancellationToken.None).Single().Frames;
        List<QueryFrame> decodedTransfers = [];
        QueryFrame.CollectFromTraces(block.Header, source.Read(2, 2, false, [], CancellationToken.None).Single().Traces, false, committedTransfers, decodedTransfers);

        List<QueryFrame> directAll = source.ReadFrames(2, 2, false, allFrames, CancellationToken.None).Single().Frames;
        List<QueryFrame> decodedAll = [];
        QueryFrame.CollectFromTraces(block.Header, source.Read(2, 2, false, [], CancellationToken.None).Single().Traces, false, allFrames, decodedAll);

        using (Assert.EnterMultipleScope())
        {
            if (rolledBack)
            {
                Assert.That(directTransfers, Is.Empty);
                Assert.That(decodedTransfers, Is.Empty);
                Assert.That(directAll.Single(x => x.TraceAddress.SequenceEqual([1])).Reverted, Is.True);
                Assert.That(directAll.Single(x => x.TraceAddress.SequenceEqual([1, 0])).Reverted, Is.True);
                Assert.That(directAll.Single(x => x.TraceAddress.SequenceEqual([0])).Reverted, Is.False);
            }
            else
            {
                Assert.That(directTransfers.Select(static x => x.TraceAddress), Is.EqualTo(new int[][] { [1], [1, 0] }));
                Assert.That(decodedTransfers.Select(static x => x.TraceAddress), Is.EqualTo(new int[][] { [1], [1, 0] }));
                Assert.That(directAll.Single(x => x.TraceAddress.SequenceEqual([1])).Reverted, Is.False);
                Assert.That(directAll.Single(x => x.TraceAddress.SequenceEqual([1, 0])).Reverted, Is.False);
                Assert.That(directAll.Single(x => x.TraceAddress.SequenceEqual([2])).Reverted, Is.True);
            }

            static string Encode(QueryFrame frame) => JsonSerializer.Serialize(frame, EthereumJsonSerializer.JsonOptions);
            Assert.That(directAll.Select(Encode), Is.EqualTo(decodedAll.Select(Encode)));
        }
    }

    [Test]
    public async Task Parity_frame_tx_remaps_detached_precompile_when_earlier_frame_undispatched()
    {
        await using Fixture f = new(positions: true);
        Block block = f.Blocks[2];
        Address identity = new("0x0000000000000000000000000000000000000004");
        Transaction frameTx = new()
        {
            Type = TxType.FrameTx,
            SenderAddress = TestItem.AddressA,
            GasLimit = 300_000,
            Hash = block.Transactions[0].Hash,
            Frames =
            [
                new TxFrame(FrameMode.Verify, FrameFlags.None, TestItem.AddressB, 50_000, 0, UInt256.Zero, ReadOnlyMemory<byte>.Empty),
                new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressC, 50_000, 0, UInt256.Zero, ReadOnlyMemory<byte>.Empty),
                new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressD, 50_000, 0, UInt256.Zero, ReadOnlyMemory<byte>.Empty),
            ]
        };
        Block frameBlock = block.WithReplacedBody(new BlockBody([frameTx], []));

        ParityLikeTxTracer tracer = new(frameBlock, frameTx, ParityTraceTypes.Trace) { CapturePrecompiles = true };
        IFrameTxReceiptTracer frameTracer = tracer;

        // Frame 0 dispatched at provisional [0]
        tracer.ReportAction(50_000, 0, Eip8141Constants.EntryPointAddress, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportActionEnd(40_000, ReadOnlyMemory<byte>.Empty);
        frameTracer.ReportFrameEnd(0, null);

        // Frame 1 was never dispatched!
        frameTracer.ReportFrameEnd(1, EvmExceptionType.NotEnoughBalance);

        // Frame 2 (Observer) dispatched at provisional [1], makes a nested zero-value precompile call (provisionally [1, 0]).
        tracer.ReportAction(50_000, 0, TestItem.AddressA, TestItem.AddressD, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportAction(10_000, 0, TestItem.AddressD, identity, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL, isPrecompileCall: true);
        tracer.ReportActionEnd(9_900, ReadOnlyMemory<byte>.Empty);
        tracer.ReportActionEnd(35_000, ReadOnlyMemory<byte>.Empty);
        frameTracer.ReportFrameEnd(2, null);

        frameTracer.ReportFrameTxReceipt(TestItem.AddressA,
        [
            new TxFrameReceipt(TxFrameReceipt.StatusSuccess, 10_000, 0, []),
            new TxFrameReceipt(TxFrameReceipt.StatusFailure, 0, 0, []),
            new TxFrameReceipt(TxFrameReceipt.StatusSuccess, 15_000, 0, []),
        ]);
        tracer.MarkAsSuccess(Eip8141Constants.EntryPointAddress, new GasConsumed(25_000, 25_000), [], []);

        ParityLikeTxTrace built = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(built.Precompiles, Has.Count.EqualTo(1));
            Assert.That(built.Precompiles![0].TraceAddress.AsSpan().ToArray(), Is.EqualTo(new[] { 2, 0 }));
        }

        // Persist and verify StoredTraceSource merges the precompile under Frame 2 (Observer), not undispatched Frame 1.
        f.Traces[2] = [built];
        f.Save(2);
        IStoredTraceSource source = f.Container.Resolve<IStoredTraceSource>();
        QueryTraceFilter filter = new(null, null, null, IncludeReverted: true, TransfersOnly: false, SelectedFields: null);
        List<QueryFrame> frames = source.ReadFrames(2, 2, false, filter, CancellationToken.None).Single().Frames;
        QueryFrame precompileFrame = frames.Single(x => x.To == identity.ToString());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(precompileFrame.TraceAddress, Is.EqualTo(new[] { 2, 0 }));
            Assert.That(precompileFrame.From, Is.EqualTo(TestItem.AddressD.ToString()));
            Assert.That(precompileFrame.Reverted, Is.False);
        }
    }

    [Test]
    public async Task Query_traces_legacy_replay_byte_limit_paginates_and_returns_limit_exceeded([Values] bool parallel)
    {
        TraceStoreConfig traceConfig = new()
        {
            Enabled = true,
            BlocksToKeep = 0,
            CapturePrecompiles = true,
            DeserializationParallelization = parallel ? 2 : 1,
        };
        // MaxBufferedTraceLogSize below RetainedActionBytes (192) triggers TraceDataLimitExceededException on legacy replay.
        JsonRpcConfig rpcConfig = new() { MaxBufferedTraceLogSize = 100, Timeout = -1 };
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Osaka.Instance))
            .AddSingleton<ITraceStoreConfig>(traceConfig)
            .AddSingleton<IJsonRpcConfig>(rpcConfig)
            .AddModule(new TraceStorePlugin(traceConfig, rpcConfig).Module));

        Block block1 = await chain.AddBlock(ExecutionTransaction(0, TestItem.AddressC, [], 1));
        Block block2 = await chain.AddBlock(ExecutionTransaction(1, TestItem.AddressD, [], 2));
        Block block3 = await chain.AddBlock(ExecutionTransaction(2, TestItem.AddressC, [], 3));

        // Rewrite block 3 as a legacy trace (Precompiles = null) while blocks 1 and 2 stay post-upgrade,
        // so batch 1 reads block 1 synchronously and batch 2 runs [block 2, block 3] in parallel across >=2 workers.
        ParityLikeTxTrace trace3 = ReadExecutionTrace(chain, block3);
        ParityLikeTxTrace legacy3 = new()
        {
            Action = trace3.Action,
            BlockHash = trace3.BlockHash,
            BlockNumber = trace3.BlockNumber,
            TransactionHash = trace3.TransactionHash,
            TransactionPosition = trace3.TransactionPosition
        };
        byte[] legacyBytes = chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>().Serialize([legacy3]);
        chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName).Set(block3.Hash!, legacyBytes);

        IStoredTraceSource source = chain.Container.Resolve<IStoredTraceSource>();
        ((StoredTraceSource)source).MaxWorkersOverride = parallel ? 2 : 1;
        IQueryRpcModule queryModule = new QueryRpcModule(
            chain.BlockFinder,
            chain.Container.Resolve<IBlockchainBridge>(),
            chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey),
            chain.Container.Resolve<ILogFinder>(),
            chain.Container.Resolve<FilterStore>(),
            chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            rpcConfig,
            chain.Container.Resolve<ILogIndexStorage>(),
            source);

        // Querying 1..3 must yield blocks 1..2 as a completed page instead of failing or exposing -38026.
        using ResultWrapper<QueryResponse> page1Result = queryModule.eth_queryTraces(JsonSerializer.SerializeToElement(new
        {
            fromBlock = block1.Number.ToHexString(true),
            toBlock = block3.Number.ToHexString(true),
        }, EthereumJsonSerializer.JsonOptions));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(page1Result.Result.ResultType, Is.EqualTo(ResultType.Success), page1Result.Result.Error);
            Assert.That(page1Result.Data.CursorBlock.Number, Is.EqualTo(block2.Number));
            Assert.That(page1Result.Data.Data["traces"], Has.Count.EqualTo(2));
            if (parallel)
                Assert.That(((StoredTraceSource)source).LastParallelWorkerCount, Is.GreaterThanOrEqualTo(2), "batch 2 must run with multiple workers");
        }

        // Starting directly at the unaffordable legacy block 3 must return MIP-16 -32005 (LimitExceeded), not -38026.
        using ResultWrapper<QueryResponse> page2Result = queryModule.eth_queryTraces(JsonSerializer.SerializeToElement(new
        {
            fromBlock = block3.Number.ToHexString(true),
            toBlock = block3.Number.ToHexString(true),
        }, EthereumJsonSerializer.JsonOptions));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(page2Result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(page2Result.ErrorCode, Is.EqualTo(ErrorCodes.LimitExceeded));
        }
    }

    [Test]
    public async Task Query_traces_emits_top_level_creation_collision_as_reverted_create()
    {
        await using Fixture f = new(positions: true);
        Block block = f.Blocks[2];
        Transaction createTx = Build.A.Transaction.WithTo(null).WithData([0x60, 0x00]).WithValue(0).WithGasLimit(100_000)
            .WithNonce(1).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block createBlock = block.WithReplacedBody(new BlockBody([createTx], []));

        // ParityLikeTxTracer.MarkAsFailed with no entered frame produces CallType="init" and Type=null (EIP-684 collision).
        ParityLikeTxTracer tracer = new(createBlock, createTx, ParityTraceTypes.Trace) { CapturePrecompiles = true };
        tracer.MarkAsFailed(Address.Zero, new GasConsumed(100_000, 100_000), [], EvmExceptionType.TransactionCollision.FastToString());
        ParityLikeTxTrace built = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(built.Action!.Type, Is.Null);
            Assert.That(built.Action.CallType, Is.EqualTo("init"));
            Assert.That(built.Action.Error, Is.EqualTo("Contract address collision"));
        }

        f.Tree.DeleteChainSlice(2);
        f.Tree.SuggestBlock(createBlock);
        f.Tree.TryUpdateMainChain(createBlock.Header, true, true, createBlock);
        f.Blocks[2] = createBlock;
        f.Traces[2] = [built];
        f.Save(2);

        IStoredTraceSource source = f.Container.Resolve<IStoredTraceSource>();
        QueryTraceFilter includeReverted = new(null, null, null, IncludeReverted: true, TransfersOnly: false, SelectedFields: null);
        QueryTraceFilter excludeReverted = new(null, null, null, IncludeReverted: false, TransfersOnly: false, SelectedFields: null);

        QueryFrame direct = source.ReadFrames(2, 2, false, includeReverted, CancellationToken.None).Single().Frames.Single();
        List<QueryFrame> decoded = [];
        QueryFrame.CollectFromTraces(createBlock.Header, source.Read(2, 2, false, [], CancellationToken.None).Single().Traces, false, includeReverted, decoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.ReadFrames(2, 2, false, excludeReverted, CancellationToken.None).Single().Frames, Is.Empty);
            Assert.That(direct.Type, Is.EqualTo("CREATE"));
            Assert.That(direct.To, Is.Null);
            Assert.That(direct.Reverted, Is.True);
            Assert.That(direct.Error, Is.EqualTo("Contract address collision"));
            Assert.That(direct.GasUsed, Is.EqualTo(createTx.GasLimit.ToHexString(true)));
            Assert.That(JsonSerializer.Serialize(direct, EthereumJsonSerializer.JsonOptions),
                Is.EqualTo(JsonSerializer.Serialize(decoded.Single(), EthereumJsonSerializer.JsonOptions)));
        }
    }

    [Test]
    public async Task Stored_trace_source_caches_certified_coverage_and_respects_retention()
    {
        await using Fixture f = new(positions: true);
        for (int i = 0; i < 12; i++) f.AddBlock(Call(TestItem.AddressA));
        ulong tip = f.Tree.Head!.Number;

        CountingSpanDb countingDb = new(f.Store);
        StoredTraceSource uncapped = new(
            countingDb,
            f.Tree,
            f.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
            f.Container.Resolve<ISpecProvider>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, DeserializationParallelization = 1 });

        // Paginate 1..tip one block at a time outside any TraceAddressIndex: each block should be certified once (linear, not quadratic).
        for (ulong start = 1; start <= tip; start++)
        {
            uncapped.EnsureRangeAvailable(start, tip, CancellationToken.None);
        }
        int preflightReads = countingDb.SpanReads;
        Assert.That(preflightReads, Is.EqualTo((int)tip),
            $"Expected exactly {tip} preflight probes across {tip} pages, got {preflightReads}");

        QueryTraceFilter filter = new(null, null, null, IncludeReverted: false, TransfersOnly: false, SelectedFields: null);
        for (ulong start = 1; start <= tip; start++)
        {
            _ = uncapped.ReadFrames(start, tip, descending: false, filter, CancellationToken.None).Take(1).ToList();
        }

        // First preflight certified all `tip` blocks (tip reads) + 1 read per yielded block across `tip` pages = 2 * tip (not tip*(tip+1)/2).
        Assert.That(countingDb.SpanReads, Is.EqualTo((int)(tip * 2)),
            $"Expected linear O(N) trace reads across {tip} single-block pages, got {countingDb.SpanReads}");

        // With finite BlocksToKeep, blocks outside retention are not trusted from stale cache once removed.
        StoredTraceSource windowed = new(
            f.Store,
            f.Tree,
            f.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
            f.Container.Resolve<ISpecProvider>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 3 });
        windowed.EnsureRangeAvailable(1, tip, CancellationToken.None);
        f.Store.Remove(f.Blocks[1].Hash!.Bytes);
        Assert.That(() => windowed.EnsureRangeAvailable(1, tip, CancellationToken.None),
            Throws.InstanceOf<ResourceNotFoundException>());
    }

    [Test]
    public void Parity_frame_tx_public_tracer_omits_rolled_back_frames_from_json()
    {
        Transaction frameTx = new()
        {
            Type = TxType.FrameTx,
            SenderAddress = TestItem.AddressA,
            GasLimit = 300_000,
            Hash = TestItem.KeccakA,
            Frames =
            [
                new TxFrame(FrameMode.Verify, FrameFlags.None, TestItem.AddressB, 50_000, 0, UInt256.Zero, ReadOnlyMemory<byte>.Empty),
                new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressC, 50_000, 0, UInt256.Zero, ReadOnlyMemory<byte>.Empty),
                new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressD, 50_000, 0, UInt256.Zero, ReadOnlyMemory<byte>.Empty),
            ]
        };
        Block block = Build.A.Block.WithNumber(1).WithTransactions(frameTx).TestObject;

        // Public tracer (e.g. trace_simulateV1, CapturePrecompiles=false) must not populate or serialize rolledBackFrames.
        ParityLikeTxTracer publicTracer = new(block, frameTx, ParityTraceTypes.Trace);
        ((IFrameTxReceiptTracer)publicTracer).ReportFramesRolledBack(1, 2);
        ParityLikeTxTrace publicTrace = publicTracer.BuildResult();
        EthereumJsonSerializer serializer = new();
        string publicJson = serializer.Serialize(publicTrace);

        // TraceStore/query tracer (CapturePrecompiles=true) must retain rolledBackFrames for internal persistence.
        ParityLikeTxTracer storeTracer = new(block, frameTx, ParityTraceTypes.Trace) { CapturePrecompiles = true };
        ((IFrameTxReceiptTracer)storeTracer).ReportFramesRolledBack(1, 2);
        ParityLikeTxTrace storeTrace = storeTracer.BuildResult();
        string storeJson = serializer.Serialize(storeTrace);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(publicTrace.RolledBackFrames, Is.Null);
            Assert.That(publicJson, Does.Not.Contain("rolledBackFrames"));
            Assert.That(storeTrace.RolledBackFrames, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(storeJson, Does.Contain("rolledBackFrames"));
        }
    }

    [Test]
    public void Stored_trace_source_coverage_cache_is_bounded_for_disjoint_ranges()
    {
        int totalBlocks = StoredTraceSource.MaxCertifiedRanges * 2 + 200;
        BlockHeader[] headers = new BlockHeader[totalBlocks + 1];
        for (int i = 0; i <= totalBlocks; i++)
        {
            headers[i] = Build.A.BlockHeader
                .WithNumber((ulong)i)
                .WithTransactionsRoot(Keccak.EmptyTreeHash)
                .WithHash(new Hash256(Keccak.Compute(BitConverter.GetBytes(i)).Bytes))
                .TestObject;
        }

        IBlockFinder finder = Substitute.For<IBlockFinder>();
        finder.CanonicalChainVersion.Returns(1L);
        finder.Head.Returns(new Block(headers[totalBlocks]));
        finder.FindHeader(Arg.Any<ulong>())
            .Returns(call => headers[call.ArgAt<ulong>(0)]);
        finder.FindHeader(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>())
            .Returns(call => headers[call.ArgAt<ulong>(0)]);
        finder.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(true);

        StoredTraceSource source = new(
            new MemDb(),
            finder,
            Substitute.For<ITraceSerializer<ParityLikeTxTrace>>(),
            MainnetSpecProvider.Instance,
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0 });

        // Query more than MaxCertifiedRanges disjoint single-block ranges (even block numbers only).
        int queried = StoredTraceSource.MaxCertifiedRanges + 64;
        for (int i = 1; i <= queried; i++)
        {
            ulong bn = (ulong)(i * 2);
            source.EnsureRangeAvailable(bn, bn, CancellationToken.None);
        }

        Assert.That(source.CertifiedRangeCount, Is.LessThanOrEqualTo(StoredTraceSource.MaxCertifiedRanges));
    }

    private sealed class RewindBlockFinder(IBlockFinder inner, Func<Block?> getHead, Func<long> getVersion) : IBlockFinder
    {
        public Hash256? HeadHash => getHead()?.Hash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => getHead();
        public long CanonicalChainVersion => getVersion();
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindBlock(blockNumber, options);
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(ReadOnlyMemory<ulong> blockNumbers, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => 0UL;
    }

    [Test]
    public async Task Stored_trace_source_invalidates_finite_retention_cache_on_rewind_and_pruner_watermark()
    {
        await using Fixture f = new(positions: false);
        for (int i = 0; i < 4; i++) f.AddBlock(Call(TestItem.AddressA));
        // Blocks 1..4 are now stored; simulate head at 3, certify 1..3, advance to 4, delete block 1 + rewind head back to 3.
        ulong tip = f.Tree.Head!.Number;
        ulong b1 = tip - 3;
        ulong b2 = tip - 2;
        ulong b3 = tip - 1;
        ulong currentHeadNum = b3;
        long version = 10;

        RewindBlockFinder rewindFinder = new(f.Tree, () => f.Tree.FindBlock(currentHeadNum), () => version);
        CountingSpanDb countingStore = new(f.Store);

        StoredTraceSource source = new(
            countingStore,
            rewindFinder,
            f.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
            f.Container.Resolve<ISpecProvider>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 3 });

        source.EnsureRangeAvailable(b1, b3, CancellationToken.None);

        // Advance head to tip (b3 + 1), observe tip so _highestHeadNumber rises to tip, delete b1 trace,
        // then rewind head back to b3 (canonical version bumps).
        currentHeadNum = tip;
        version++;
        source.EnsureRangeAvailable(b2, tip, CancellationToken.None);
        f.Store.Remove(f.Tree.FindHeader(b1)!.Hash!.Bytes);
        currentHeadNum = b3;
        version++;

        Assert.That(() => source.EnsureRangeAvailable(b1, b3, CancellationToken.None),
            Throws.InstanceOf<ResourceNotFoundException>());

        // After rewinding to b3, checking the retained range b2..b3 twice must cache at the rewound height
        // instead of clearing the cache on every call until head catches up to the old high-water mark.
        source.EnsureRangeAvailable(b2, b3, CancellationToken.None);
        int readsAfterFirst = countingStore.TraceReads;
        source.EnsureRangeAvailable(b2, b3, CancellationToken.None);
        int readsAfterSecond = countingStore.TraceReads;
        Assert.That(readsAfterSecond, Is.EqualTo(readsAfterFirst), "second check at rewound head must add zero block trace reads");
    }

    private sealed class DelayingBlockSpanDb(IDb inner, Hash256 slowBlockHash, int delayMs) : IDb
    {
        public string Name => inner.Name;
        public byte[]? this[ReadOnlySpan<byte> key] { get => inner[key]; set => inner[key] = value; }
        public byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.Get(key, flags);

        public Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            if (key.SequenceEqual(slowBlockHash.Bytes))
            {
                Thread.Sleep(delayMs);
            }
            return inner.GetSpan(key, flags);
        }

        public void DangerousReleaseMemory(in ReadOnlySpan<byte> span) => inner.DangerousReleaseMemory(in span);
        public bool KeyExists(ReadOnlySpan<byte> key) => inner.KeyExists(key);
        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => inner.Set(key, value, flags);
        public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.PutSpan(key, value, flags);
        public void Remove(ReadOnlySpan<byte> key) => inner.Remove(key);
        public IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false) => inner.GetAll(ordered);
        public IEnumerable<byte[]> GetAllKeys(bool ordered = false) => inner.GetAllKeys(ordered);
        public IEnumerable<byte[]> GetAllValues(bool ordered = false) => inner.GetAllValues(ordered);
        public IWriteBatch StartWriteBatch() => inner.StartWriteBatch();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void Clear() => inner.Clear();
        public void Dispose() { }
    }

    [Test]
    public async Task Stored_trace_source_parallel_read_delivers_first_block_before_slow_second_block_cancels()
    {
        await using Fixture f = new(positions: false);
        f.AddBlock(Call(TestItem.AddressA));
        f.AddBlock(Call(TestItem.AddressA));
        ulong b2 = f.Tree.Head!.Number;
        ulong b1 = b2 - 1;
        Hash256 slowHash = f.Tree.FindHeader(b2)!.Hash!;

        // Use a small delay only during ReadFrames (after warming coverage on f.Store).
        DelayingBlockSpanDb slowDb = new(f.Store, slowHash, delayMs: 250);
        StoredTraceSource source = new(
            slowDb,
            f.Tree,
            f.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
            f.Container.Resolve<ISpecProvider>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, DeserializationParallelization = 2 });

        // Warm coverage certificate first (slowDb runs once during certification with no timeout).
        source.EnsureRangeAvailable(b1, b2, CancellationToken.None);

        // Now read b1..b2 with target=0x1 and a tight budget (100ms < 250ms delay on b2).
        // The completed first block MUST be yielded before b2's slow read cancels the budget.
        using CancellationTokenSource cts = new(100);
        QueryTraceFilter filter = new(null, null, null, IncludeReverted: false, TransfersOnly: false, SelectedFields: null);
        (BlockHeader Header, List<QueryFrame> Frames) first = source.ReadFrames(b1, b2, descending: false, filter, cts.Token).First();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Header.Number, Is.EqualTo(b1));
            Assert.That(first.Frames, Is.Not.Empty);
            Assert.That(cts.IsCancellationRequested, Is.False);
        }
    }

    [Test]
    public async Task Frontier_top_level_create_with_skipped_code_deposit_reports_empty_output()
    {
        // Pre-Homestead (Frontier): PUSH1 100, PUSH1 0, RETURN (5 bytes; intrinsic gas = 21_276).
        // Deposit cost for 100 bytes is 20_000 gas, exceeding the ~3_700 remaining gas.
        // TryChargeCodeDeposit returns true without inserting code; MIP-16 output must be "0x" in both decoded and streaming paths.
        byte[] initCode = [0x60, 0x64, 0x60, 0x00, 0xf3];
        using BasicTestBlockchain chain = await CreateExecutionChain(Frontier.Instance, capturePrecompiles: true);

        Transaction createTx = Build.A.Transaction
            .WithTo(null)
            .WithData(initCode)
            .WithNonce(0)
            .WithGasLimit(25_000)
            .WithGasPrice(2_000_000_000)
            .SignedAndResolved(TestItem.PrivateKeyB, isEip155Enabled: false)
            .TestObject;

        Block block = await chain.AddBlock(createTx);
        ParityLikeTxTrace storedTrace = ReadExecutionTrace(chain, block);
        IStoredTraceSource source = chain.Container.Resolve<IStoredTraceSource>();
        QueryTraceFilter all = new(null, null, null, IncludeReverted: true, TransfersOnly: false, SelectedFields: null);

        List<QueryFrame> decoded = [];
        QueryFrame.CollectFromTraces(block.Header, [storedTrace], descending: false, all, decoded);
        List<QueryFrame> streamed = source.ReadFrames(block.Number, block.Number, descending: false, all, CancellationToken.None).Single().Frames;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.StateReader.GetCode(block.Header, ContractAddress.From(TestItem.AddressB, 0)), Is.Empty);
            Assert.That(storedTrace.Action!.CodeDepositSkipped, Is.True);
            Assert.That(decoded, Has.Count.EqualTo(1));
            Assert.That(decoded[0].Type, Is.EqualTo("CREATE"));
            Assert.That(decoded[0].Reverted, Is.False);
            Assert.That(decoded[0].Output, Is.EqualTo("0x"));
            Assert.That(streamed, Has.Count.EqualTo(1));
            Assert.That(streamed[0].Type, Is.EqualTo("CREATE"));
            Assert.That(streamed[0].Reverted, Is.False);
            Assert.That(streamed[0].Output, Is.EqualTo("0x"));
        }
    }

    [Test]
    public async Task Query_traces_rejected_action_preserves_gas_used_for_nonce_overflow_vs_create2_collision()
    {
        // positions: true uses ParityLikeTraceSerializer so ReadFrames exercises StoredTraceSource.ScanBlockJson.
        await using Fixture f = new(positions: true);
        Block block = f.Blocks[2];
        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(1).WithGasLimit(300_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block txBlock = block.WithReplacedBody(new BlockBody([tx], []));

        ParityLikeTxTracer tracer = new(txBlock, tx, ParityTraceTypes.Trace) { CapturePrecompiles = true };
        tracer.ReportAction(200_000, 0, TestItem.AddressB, TestItem.AddressC, ReadOnlyMemory<byte>.Empty, ExecutionType.TRANSACTION);
        // CreateNonceOverflow: VM passes EvmExceptionType.Other ("Error") with gasLeft == gas -> 0 gas consumed.
        tracer.ReportRejectedAction(100_000, 100_000, 0, TestItem.AddressC, TestItem.AddressD, new byte[] { 0x60, 0x00 }, ExecutionType.CREATE, EvmExceptionType.Other);
        // CREATE2 collision: VM passes gasLeft == 0 -> full forwarded gas consumed.
        tracer.ReportRejectedAction(50_000, 0, 0, TestItem.AddressC, TestItem.AddressE, new byte[] { 0x60, 0x00 }, ExecutionType.CREATE2, EvmExceptionType.TransactionCollision);
        tracer.ReportActionEnd(120_000, ReadOnlyMemory<byte>.Empty);
        ParityLikeTxTrace built = tracer.BuildResult();

        f.Tree.DeleteChainSlice(2);
        f.Tree.SuggestBlock(txBlock);
        f.Tree.TryUpdateMainChain(txBlock.Header, true, true, txBlock);
        f.Blocks[2] = txBlock;
        f.Traces[2] = [built];
        f.Save(2);

        IStoredTraceSource source = f.Container.Resolve<IStoredTraceSource>();
        QueryTraceFilter includeReverted = new(null, null, null, IncludeReverted: true, TransfersOnly: false, SelectedFields: null);
        List<QueryFrame> streamed = source.ReadFrames(2, 2, false, includeReverted, CancellationToken.None).Single().Frames;
        List<QueryFrame> decoded = [];
        QueryFrame.CollectFromTraces(txBlock.Header, [built], false, includeReverted, decoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamed, Has.Count.EqualTo(3));
            Assert.That(decoded, Has.Count.EqualTo(3));
            // Frame 1: CreateNonceOverflow -> 0 gas used
            Assert.That(streamed[1].Type, Is.EqualTo("CREATE"));
            Assert.That(streamed[1].Reverted, Is.True);
            Assert.That(streamed[1].GasUsed, Is.EqualTo("0x0"));
            Assert.That(decoded[1].GasUsed, Is.EqualTo("0x0"));
            // Frame 2: CREATE2 collision -> full 50_000 (0xc350) gas used
            Assert.That(streamed[2].Type, Is.EqualTo("CREATE2"));
            Assert.That(streamed[2].Reverted, Is.True);
            Assert.That(streamed[2].GasUsed, Is.EqualTo(50_000UL.ToHexString(true)));
            Assert.That(decoded[2].GasUsed, Is.EqualTo(50_000UL.ToHexString(true)));
        }
    }

    [Test]
    public async Task Stored_trace_source_keeps_modern_suffix_cached_after_legacy_prefix_state_prunes()
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(Osaka.Instance, capturePrecompiles: true);
        Block b1 = await chain.AddBlock(ExecutionTransaction(0, TestItem.AddressC, [], 1));
        await chain.AddBlock(ExecutionTransaction(1, TestItem.AddressC, [], 1));
        await chain.AddBlock(ExecutionTransaction(2, TestItem.AddressC, [], 1));
        await chain.AddBlock(ExecutionTransaction(3, TestItem.AddressC, [], 1));
        Block tipBlock = await chain.AddBlock(ExecutionTransaction(4, TestItem.AddressC, [], 1));
        ulong legacyBlock = b1.Number;
        ulong modernStart = legacyBlock + 1;
        ulong tip = tipBlock.Number;

        // Rewrite legacyBlock as a legacy trace (Precompiles = null) while modernStart..tip stay modern.
        ParityLikeTxTrace trace1 = ReadExecutionTrace(chain, b1);
        ParityLikeTxTrace strippedLegacy = new()
        {
            Action = trace1.Action,
            BlockHash = trace1.BlockHash,
            BlockNumber = trace1.BlockNumber,
            TransactionHash = trace1.TransactionHash,
            TransactionPosition = trace1.TransactionPosition,
            Precompiles = null
        };
        IDb traceDb = chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName);
        ITraceSerializer<ParityLikeTxTrace> serializer = chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>();
        traceDb.Set(b1.Hash!, serializer.Serialize([strippedLegacy]));

        ulong stateOldest = 0;
        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(_ => new EthCapabilities(
            new ChainHead(tip, tipBlock.Hash!),
            new ResourceAvailability(false, stateOldest),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, stateOldest)));

        CountingSpanDb countingDb = new(traceDb);
        StoredTraceSource source = new(
            countingDb,
            chain.BlockFinder,
            serializer,
            chain.SpecProvider,
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, DeserializationParallelization = 1 },
            replayerFactory: chain.Container.Resolve<IQueryTraceReplayerFactory>(),
            capabilitiesProvider: caps);

        // 1. Certify legacyBlock..tip while parent state (legacyBlock - 1) is available.
        source.EnsureRangeAvailable(legacyBlock, tip, CancellationToken.None);

        // 2. State floor advances to legacyBlock (making legacyBlock's parent state unavailable).
        stateOldest = legacyBlock;

        // Checking modernStart..tip twice must NOT re-poison the modern suffix with RequiresReplay.
        source.EnsureRangeAvailable(modernStart, tip, CancellationToken.None);
        int readsAfterFirst = countingDb.SpanReads;
        source.EnsureRangeAvailable(modernStart, tip, CancellationToken.None);
        int readsAfterSecond = countingDb.SpanReads;

        Assert.That(readsAfterSecond, Is.EqualTo(readsAfterFirst), "second availability check of modern suffix must add zero trace reads");
    }

    [Test]
    public async Task Stored_trace_source_clips_all_legacy_run_when_state_floor_advances()
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(Osaka.Instance);
        Block b1 = await chain.AddBlock(ExecutionTransaction(0, TestItem.AddressC, [], 1));
        Block b2 = await chain.AddBlock(ExecutionTransaction(1, TestItem.AddressC, [], 1));
        Block b3 = await chain.AddBlock(ExecutionTransaction(2, TestItem.AddressC, [], 1));
        Block b4 = await chain.AddBlock(ExecutionTransaction(3, TestItem.AddressC, [], 1));

        IDb traceDb = chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName);
        ITraceSerializer<ParityLikeTxTrace> serializer = chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>();
        foreach (Block blk in new[] { b1, b2, b3, b4 })
        {
            ParityLikeTxTrace orig = ReadExecutionTrace(chain, blk);
            traceDb.Set(blk.Hash!, serializer.Serialize([new ParityLikeTxTrace
            {
                Action = orig.Action,
                BlockHash = orig.BlockHash,
                BlockNumber = orig.BlockNumber,
                TransactionHash = orig.TransactionHash,
                TransactionPosition = orig.TransactionPosition,
                Precompiles = null,
            }]));
        }

        ulong stateOldest = 0;
        ulong replayableFrom = 0;
        IQueryTraceReplayer realReplayer = chain.Container.Resolve<IQueryTraceReplayerFactory>().Create();
        IQueryTraceReplayer gatedReplayer = Substitute.For<IQueryTraceReplayer>();
        gatedReplayer.CanReplayForQuery(Arg.Any<BlockHeader>()).Returns(ci =>
        {
            BlockHeader hdr = ci.Arg<BlockHeader>();
            return hdr.Number >= replayableFrom && realReplayer.CanReplayForQuery(hdr);
        });
        gatedReplayer.ReplayForQuery(Arg.Any<Block>(), Arg.Any<CancellationToken>())
            .Returns(ci => realReplayer.ReplayForQuery(ci.ArgAt<Block>(0), ci.ArgAt<CancellationToken>(1)));
        IQueryTraceReplayerFactory gatedFactory = Substitute.For<IQueryTraceReplayerFactory>();
        gatedFactory.Create().Returns(gatedReplayer);

        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(_ => new EthCapabilities(
            new ChainHead(b4.Number, b4.Hash!),
            new ResourceAvailability(false, stateOldest),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, 0),
            new ResourceAvailability(false, stateOldest)));

        CountingSpanDb countingDb = new(traceDb);
        StoredTraceSource source = new(
            countingDb,
            chain.BlockFinder,
            serializer,
            chain.SpecProvider,
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, DeserializationParallelization = 1 },
            replayerFactory: gatedFactory,
            capabilitiesProvider: caps);

        // Certify all-legacy run b1..b4 while state 0 is available.
        source.EnsureRangeAvailable(b1.Number, b4.Number, CancellationToken.None);

        // 1. Move state floor to b1 so b1's parent is pruned while b2..b4 still have retained parents.
        stateOldest = b1.Number;
        replayableFrom = b2.Number;
        int readsBeforeClip = countingDb.SpanReads;
        source.EnsureRangeAvailable(b2.Number, b4.Number, CancellationToken.None);
        source.EnsureRangeAvailable(b2.Number, b4.Number, CancellationToken.None);
        int readsAfterClip = countingDb.SpanReads;

        // 2. FlatDb history case: capabilities reports stateOldest = b4.Number (persisted tip) while
        // all parents 0..b3 remain replayable; cached legacy range must still be reused with zero trace re-reads.
        stateOldest = b4.Number;
        replayableFrom = b1.Number;
        int readsBeforeFlatDb = countingDb.SpanReads;
        source.EnsureRangeAvailable(b1.Number, b4.Number, CancellationToken.None);
        source.EnsureRangeAvailable(b1.Number, b4.Number, CancellationToken.None);
        source.EnsureRangeAvailable(b2.Number, b4.Number, CancellationToken.None);
        int readsAfterFlatDb = countingDb.SpanReads;

        // 3. When b1's parent actually stops being replayable while stateOldest = b4.Number, b1..b4 must fail
        // with -32001 while b2..b4 still reuses the cached legacy range with zero trace re-reads.
        replayableFrom = b2.Number;
        int readsBeforePrunedSuffix = countingDb.SpanReads;
        source.EnsureRangeAvailable(b2.Number, b4.Number, CancellationToken.None);
        int readsAfterPrunedSuffix = countingDb.SpanReads;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(readsAfterClip, Is.EqualTo(readsBeforeClip), "clipped legacy suffix must stay cached with zero trace re-reads");
            Assert.That(readsAfterFlatDb, Is.EqualTo(readsBeforeFlatDb), "legacy range below persisted state floor must stay cached when CanReplay still succeeds");
            Assert.That(readsAfterPrunedSuffix, Is.EqualTo(readsBeforePrunedSuffix), "replayable suffix below persisted state floor must stay cached with zero trace re-reads");
            Assert.That(() => source.EnsureRangeAvailable(b1.Number, b4.Number, CancellationToken.None),
                Throws.InstanceOf<ResourceNotFoundException>());
        }
    }

    [Test]
    public async Task Stored_trace_source_respects_configured_max_depth()
    {
        await using Fixture f = new(positions: true);
        // Build a nested trace of depth 8 (more than MaxDepth = 4, less than MaxDepth = 32).
        ParityTraceAction leaf = new()
        {
            Type = "call",
            CallType = "call",
            From = TestItem.AddressA,
            To = TestItem.AddressB,
            Gas = 10_000,
            Input = Array.Empty<byte>(),
            TraceAddress = new[] { 0, 0, 0, 0 },
            Result = new ParityTraceResult { GasUsed = 1_000, Output = [] },
        };
        ParityTraceAction cur = leaf;
        for (int depth = 3; depth >= 0; depth--)
        {
            cur = new ParityTraceAction
            {
                Type = "call",
                CallType = "call",
                From = TestItem.AddressA,
                To = TestItem.AddressB,
                Gas = 50_000,
                Input = Array.Empty<byte>(),
                TraceAddress = new int[depth],
                Result = new ParityTraceResult { GasUsed = 2_000, Output = [] },
                Subtraces = [cur],
            };
        }

        f.AddBlock(cur);
        Block block = f.Tree.Head!;
        ITraceSerializer<ParityLikeTxTrace> serializer = f.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>();

        StoredTraceSource shallowSource = new(
            f.Store,
            f.Tree,
            serializer,
            f.Container.Resolve<ISpecProvider>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, MaxDepth = 4, DeserializationParallelization = 1 });

        StoredTraceSource deepSource = new(
            f.Store,
            f.Tree,
            serializer,
            f.Container.Resolve<ISpecProvider>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, MaxDepth = 64, DeserializationParallelization = 1 });

        QueryTraceFilter filter = new(null, null, null, true, false, null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => shallowSource.EnsureRangeAvailable(block.Number, block.Number, CancellationToken.None),
                Throws.InstanceOf<ResourceNotFoundException>());
            Assert.That(() => shallowSource.ReadFrames(block.Number, block.Number, false, filter, CancellationToken.None).ToList(),
                Throws.InstanceOf<ResourceNotFoundException>());
            Assert.That(() => deepSource.EnsureRangeAvailable(block.Number, block.Number, CancellationToken.None), Throws.Nothing);
            Assert.That(deepSource.ReadFrames(block.Number, block.Number, false, filter, CancellationToken.None).Single().Frames, Has.Count.EqualTo(5));
        }
    }

    [Test]
    public async Task Stored_trace_source_parallel_read_bounds_outstanding_decoded_bytes()
    {
        await using Fixture f = new(positions: true);
        byte[] payload = new byte[4096];
        Array.Fill(payload, (byte)0xab);
        ulong first = 0;
        ulong last = 0;
        for (int i = 0; i < 16; i++)
        {
            ParityTraceAction action = new()
            {
                Type = "call",
                CallType = "call",
                From = TestItem.AddressA,
                To = TestItem.AddressB,
                Gas = 50_000,
                Input = payload,
                TraceAddress = Array.Empty<int>(),
                Result = new ParityTraceResult { GasUsed = 1_000, Output = [] },
            };
            f.AddBlock(action);
            Block blk = f.Tree.Head!;
            if (i == 0) first = blk.Number;
            last = blk.Number;
        }

        CountingSpanDb countingStore = new(f.Store);
        using ManualResetEventSlim bothWorkersBlocked = new(false);
        bool watchBatch3 = false;
        StoredTraceSource source = new(
            countingStore,
            f.Tree,
            f.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
            f.Container.Resolve<ISpecProvider>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, DeserializationParallelization = 2 })
        {
            MaxWorkersOverride = 2,
            OnBudgetGateWait = blockedCount =>
            {
                if (Volatile.Read(ref watchBatch3) && blockedCount >= 2)
                    bothWorkersBlocked.Set();
            }
        };

        // Warm availability cache so subsequent ReadFrames only counts decode reads.
        source.EnsureRangeAvailable(first, last, CancellationToken.None);
        int readsBefore = countingStore.SpanReads;

        // Each block decodes ~8.4 KiB of hex input; with MaxResponseBytes = 8 KiB, both parallel workers in the
        // 8-block batch must block at the budget gate once outstanding decoded bytes reach 8 KiB.
        QueryTraceFilter tightFilter = new(null, null, null, true, false, null, MaxResponseBytes: 8_192);
        using IEnumerator<(BlockHeader Header, List<QueryFrame> Frames)> enumerator =
            source.ReadFrames(first, last, descending: false, tightFilter, CancellationToken.None).GetEnumerator();

        // Batch 1 (1 block) + Batch 2 (4 blocks): pull first 5 blocks, then arm budget-gate watcher for Batch 3 (8 blocks).
        for (int k = 0; k < 5; k++)
            Assert.That(enumerator.MoveNext(), Is.True);

        Volatile.Write(ref watchBatch3, true);
        Assert.That(enumerator.MoveNext(), Is.True);

        bool pausedAtGate = bothWorkersBlocked.Wait(TimeSpan.FromSeconds(5));
        int decodeReads = countingStore.SpanReads - readsBefore;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.LastParallelWorkerCount, Is.EqualTo(2), "batch must run with two parallel workers");
            Assert.That(pausedAtGate, Is.True, "both workers must deterministically block at the budget gate");
            // Without backpressure, batch 3 would eagerly decode all 8 blocks (1+4+8 = 13 reads).
            Assert.That(decodeReads, Is.LessThan(13), "parallel workers must pause claiming slots once outstanding decoded bytes exceed the page budget");
        }
    }

    [Test]
    public async Task Stored_trace_source_rejects_legacy_block_when_parent_has_only_slice_restricted_state()
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(Osaka.Instance, capturePrecompiles: true);
        Block legacyBlock = await chain.AddBlock(ExecutionTransaction(0, TestItem.AddressC, [], 1));
        Block completeBlock = await chain.AddBlock(ExecutionTransaction(1, TestItem.AddressC, [], 1));

        // Rewrite legacyBlock as a legacy trace (Precompiles = null) while completeBlock stays modern.
        ParityLikeTxTrace trace1 = ReadExecutionTrace(chain, legacyBlock);
        ParityLikeTxTrace strippedLegacy = new()
        {
            Action = trace1.Action,
            BlockHash = trace1.BlockHash,
            BlockNumber = trace1.BlockNumber,
            TransactionHash = trace1.TransactionHash,
            TransactionPosition = trace1.TransactionPosition,
            Precompiles = null
        };
        IDb traceDb = chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName);
        ITraceSerializer<ParityLikeTxTrace> serializer = chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>();
        traceDb.Set(legacyBlock.Hash!, serializer.Serialize([strippedLegacy]));

        // Simulate slice-restricted flat history at legacyBlock's parent: HasStateForBlock is true, HasFullStateForBlock is false.
        IBlockchainBridge restrictedBridge = Substitute.For<IBlockchainBridge>();
        restrictedBridge.HasStateForBlock(Arg.Any<BlockHeader?>()).Returns(true);
        restrictedBridge.HasFullStateForBlock(Arg.Any<BlockHeader?>()).Returns(false);
        using ILifetimeScope restrictedScope = chain.Container.BeginLifetimeScope(b =>
        {
            b.RegisterInstance(restrictedBridge).As<IBlockchainBridge>();
            b.RegisterInstance(Substitute.For<Nethermind.State.OverridableEnv.IOverridableEnv<TraceRpcModule.BlockProcessingComponents>>())
                .As<Nethermind.State.OverridableEnv.IOverridableEnv<TraceRpcModule.BlockProcessingComponents>>();
            b.RegisterType<TraceRpcModule>().AsSelf();
        });
        TraceRpcModule restrictedTraceRpc = restrictedScope.Resolve<TraceRpcModule>();
        IQueryTraceReplayerFactory factory = Substitute.For<IQueryTraceReplayerFactory>();
        factory.Create().Returns(restrictedTraceRpc);

        StoredTraceSource source = new(
            traceDb,
            chain.BlockFinder,
            serializer,
            chain.SpecProvider,
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, DeserializationParallelization = 1 },
            replayerFactory: factory);

        // Even though completeBlock has modern traces, certifying legacyBlock..completeBlock MUST fail with -32001.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restrictedTraceRpc.CanReplayForQuery(legacyBlock.Header), Is.False);
            Assert.That(() => source.EnsureRangeAvailable(legacyBlock.Number, completeBlock.Number, CancellationToken.None),
                Throws.InstanceOf<ResourceNotFoundException>());
        }
    }

    [Test]
    public async Task Stored_trace_source_returns_not_found_when_replay_scope_throws_state_not_retained()
    {
        using BasicTestBlockchain chain = await CreateExecutionChain(Osaka.Instance, capturePrecompiles: false);
        Block legacyBlock = await chain.AddBlock(ExecutionTransaction(0, TestItem.AddressC, [], 1));

        IDb traceDb = chain.Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName);
        ITraceSerializer<ParityLikeTxTrace> serializer = chain.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>();

        // Simulate history pruning between HasFullStateForBlock (true) and BuildAndOverrideAtTarget (StateNotRetainedException).
        IBlockchainBridge racingBridge = Substitute.For<IBlockchainBridge>();
        racingBridge.HasFullStateForBlock(Arg.Any<BlockHeader?>()).Returns(true);
        Nethermind.State.OverridableEnv.IOverridableEnv<TraceRpcModule.BlockProcessingComponents> prunedEnv =
            Substitute.For<Nethermind.State.OverridableEnv.IOverridableEnv<TraceRpcModule.BlockProcessingComponents>>();
        prunedEnv.TryBuildAndOverrideAtTarget(
                Arg.Any<BlockHeader>(),
                Arg.Any<Dictionary<Address, AccountOverride>?>(),
                Arg.Any<IReleaseSpec?>(),
                out Arg.Any<Nethermind.State.OverridableEnv.Scope<TraceRpcModule.BlockProcessingComponents>?>())
            .Returns(false);
        using ILifetimeScope scope = chain.Container.BeginLifetimeScope(b =>
        {
            b.RegisterInstance(racingBridge).As<IBlockchainBridge>();
            b.RegisterInstance(prunedEnv).As<Nethermind.State.OverridableEnv.IOverridableEnv<TraceRpcModule.BlockProcessingComponents>>();
            b.RegisterType<TraceRpcModule>().AsSelf();
        });
        TraceRpcModule racingTraceRpc = scope.Resolve<TraceRpcModule>();
        IQueryTraceReplayerFactory factory = Substitute.For<IQueryTraceReplayerFactory>();
        factory.Create().Returns(racingTraceRpc);

        StoredTraceSource source = new(
            traceDb,
            chain.BlockFinder,
            serializer,
            chain.SpecProvider,
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, DeserializationParallelization = 1 },
            replayerFactory: factory);

        JsonRpcConfig rpcConfig = new() { Timeout = -1 };
        IQueryRpcModule queryModule = new QueryRpcModule(
            chain.BlockFinder,
            racingBridge,
            chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey),
            chain.Container.Resolve<ILogFinder>(),
            chain.Container.Resolve<FilterStore>(),
            chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
            chain.SpecProvider,
            rpcConfig,
            chain.Container.Resolve<ILogIndexStorage>(),
            source);

        QueryTraceFilter filter = new(null, null, null, true, false, null);
        using ResultWrapper<QueryResponse> rpcResult = queryModule.eth_queryTraces(JsonSerializer.SerializeToElement(new
        {
            fromBlock = legacyBlock.Number.ToHexString(true),
            toBlock = legacyBlock.Number.ToHexString(true),
            fields = new { traces = new[] { "type" } },
        }, EthereumJsonSerializer.JsonOptions));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(racingTraceRpc.CanReplayForQuery(legacyBlock.Header), Is.True);
            Assert.That(racingTraceRpc.ReplayForQuery(legacyBlock, CancellationToken.None), Is.Null);
            Assert.That(() => source.ReadFrames(legacyBlock.Number, legacyBlock.Number, false, filter, CancellationToken.None).ToList(),
                Throws.InstanceOf<ResourceNotFoundException>());
            Assert.That(rpcResult.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(rpcResult.ErrorCode, Is.EqualTo(ErrorCodes.StandardResourceNotFound));
        }
    }

    [Test]
    public void Query_frame_collect_from_traces_applies_selected_fields_projection()
    {
        byte[] bigInput = new byte[16_384];
        byte[] bigOutput = new byte[16_384];
        Array.Fill(bigInput, (byte)0x11);
        Array.Fill(bigOutput, (byte)0x22);

        BlockHeader header = Build.A.BlockHeader.WithNumber(5).WithHash(TestItem.KeccakA).TestObject;
        ParityLikeTxTrace trace = new()
        {
            BlockHash = header.Hash!,
            BlockNumber = header.Number,
            TransactionHash = TestItem.KeccakB,
            TransactionPosition = 0,
            Action = new ParityTraceAction
            {
                Type = "call",
                CallType = "call",
                From = TestItem.AddressA,
                To = TestItem.AddressB,
                Value = 0,
                Gas = 100_000,
                Input = bigInput,
                TraceAddress = new([0, 1]),
                Result = new ParityTraceResult { GasUsed = 21_000, Output = bigOutput },
            }
        };

        QueryTraceFilter typeOnly = new(null, null, null, IncludeReverted: false, TransfersOnly: false, SelectedFields: ["type"]);
        List<QueryFrame> found = [];
        QueryFrame.CollectFromTraces(header, [trace], descending: false, typeOnly, found);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Has.Count.EqualTo(1));
            Assert.That(found[0].Type, Is.EqualTo("CALL"));
            Assert.That(found[0].Input, Is.EqualTo("0x"));
            Assert.That(found[0].Output, Is.EqualTo("0x"));
            Assert.That(found[0].TraceAddress, Is.Empty);
            Assert.That(found[0].From, Is.Null);
            Assert.That(found[0].To, Is.Null);
            Assert.That(found[0].TxPosition, Is.EqualTo(0));
        }
    }

    [Test]
    public async Task Stored_trace_source_preserves_lower_cache_entries_across_tip_reorg()
    {
        await using Fixture f = new(positions: true);
        for (int i = 0; i < 6; i++) f.AddBlock(Call(TestItem.AddressA));
        ulong tip = f.Tree.Head!.Number;

        CountingSpanDb countingDb = new(f.Store);
        StoredTraceSource source = new(
            countingDb,
            f.Tree,
            f.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
            f.Container.Resolve<ISpecProvider>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0 });

        // Certify blocks 1..4 as one range and block 6 (tip) as a separate range.
        source.EnsureRangeAvailable(1, 4, CancellationToken.None);
        source.EnsureRangeAvailable(tip, tip, CancellationToken.None);
        int readsBeforeReorg = countingDb.SpanReads;

        // Reorg ONLY the tip block (height 6): blocks 1..4 must remain cached and NOT be re-read.
        Block parent = f.Blocks[^2];
        Block replacement = Build.A.Block.WithParent(parent).WithTimestamp(parent.Timestamp + 99).WithReceiptsRoot(TestItem.KeccakA).TestObject;
        f.Tree.SuggestBlock(replacement);
        f.Tree.TryUpdateMainChain(replacement.Header, true, true, replacement);

        source.EnsureRangeAvailable(1, 4, CancellationToken.None);
        Assert.That(countingDb.SpanReads, Is.EqualTo(readsBeforeReorg), "Tip reorg must not invalidate lower cached ranges");
    }

    [Test]
    public async Task Query_traces_eip7906_assert_revert_preserves_prefix_frame_gas_and_frontier_empty_deposit()
    {
        await using Fixture f = new(positions: true);
        f.AddBlock(Call(TestItem.AddressB));
        int blockIdx = f.Blocks.Count - 1;
        Block block = f.Blocks[blockIdx];
        ulong bn = block.Number;
        Hash256 txHash = block.Transactions[0].Hash!;

        // 1. EIP-7906 ASSERT frame revert: root error "ASSERT frame reverted" with RolledBackFrames=[2, 3].
        //    Frame 0 (DEFAULT/VERIFY prefix): committed (reverted=false).
        //    Frame 1 (unfundable SENDER): Result=null, Error="Reverted", ExecutionGasUsed=3000 -> gasUsed=0xbb8.
        //    Frame 2 (ASSERT): failed -> reverted=true.
        //    Frame 3 (skipped): Result=null, Error="frame skipped" -> gasUsed=0x0.
        ParityTraceAction prefixFrame = new()
        {
            Type = "call", CallType = "call", From = TestItem.AddressA, To = TestItem.AddressB, Value = 100,
            Gas = 50_000, TraceAddress = new([0]), Result = new ParityTraceResult { GasUsed = 12_000, Output = [] }
        };
        ParityTraceAction unfundableFrame = new()
        {
            Type = "call", CallType = "call", From = TestItem.AddressA, To = TestItem.AddressC, Value = 100,
            Gas = 50_000, TraceAddress = new([1]), Error = "Reverted", Result = null, ExecutionGasUsed = 3_000
        };
        ParityTraceAction assertFrame = new()
        {
            Type = "call", CallType = "call", From = TestItem.AddressA, To = TestItem.AddressD, Value = 0,
            Gas = 50_000, TraceAddress = new([2]), Error = "Reverted", Result = null
        };
        ParityTraceAction skippedFrame = new()
        {
            Type = "call", CallType = "call", From = TestItem.AddressA, To = TestItem.AddressE, Value = 0,
            Gas = 50_000, TraceAddress = new([3]), Error = ParityLikeTxTracer.SkippedFrameError, Result = null
        };
        ParityTraceAction frontierCreate = new()
        {
            Type = "create", CreationMethod = "create", From = TestItem.AddressA, Value = 0,
            Gas = 100_000, TraceAddress = new([0, 0]), CodeDepositSkipped = true,
            Result = new ParityTraceResult { Address = TestItem.AddressF, Code = [0xaa, 0xbb, 0xcc], GasUsed = 10_000 }
        };
        prefixFrame.Subtraces.Add(frontierCreate);

        ParityTraceAction root = new()
        {
            Type = "call", CallType = "call", From = TestItem.AddressA, To = Eip8141Constants.EntryPointAddress,
            Gas = 200_000, TraceAddress = new([]), Error = ParityLikeTxTracer.AssertFrameRevertedError, Result = null,
            Subtraces = [prefixFrame, unfundableFrame, assertFrame, skippedFrame]
        };
        ParityLikeTxTrace trace = new()
        {
            BlockHash = block.Hash, BlockNumber = block.Number, TransactionHash = txHash, TransactionPosition = 0,
            RolledBackFrames = [2, 3], Precompiles = [], Action = root
        };

        f.Traces[blockIdx] = [trace];
        f.Save(blockIdx);

        StoredTraceSource source = new(
            f.Store,
            f.Tree,
            f.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
            f.Container.Resolve<ISpecProvider>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, DeserializationParallelization = 1 });

        QueryTraceFilter includeAll = new(null, null, null, IncludeReverted: true, TransfersOnly: false, SelectedFields: null);
        List<QueryFrame> streamingFrames = source.ReadFrames(bn, bn, descending: false, includeAll, CancellationToken.None).Single().Frames;
        List<QueryFrame> decodedFrames = [];
        QueryFrame.CollectFromTraces(block.Header, [trace], descending: false, includeAll, decodedFrames);

        foreach (List<QueryFrame> frames in new[] { streamingFrames, decodedFrames })
        {
            QueryFrame f0 = frames.Single(fr => fr.TraceAddress.SequenceEqual([0]));
            QueryFrame f00 = frames.Single(fr => fr.TraceAddress.SequenceEqual([0, 0]));
            QueryFrame f1 = frames.Single(fr => fr.TraceAddress.SequenceEqual([1]));
            QueryFrame f2 = frames.Single(fr => fr.TraceAddress.SequenceEqual([2]));
            QueryFrame f3 = frames.Single(fr => fr.TraceAddress.SequenceEqual([3]));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(f0.Reverted, Is.False, "Committed validation prefix must not be marked reverted on ASSERT failure");
                Assert.That(f00.Output, Is.EqualTo("0x"), "Frontier CREATE with skipped code deposit must report empty output");
                Assert.That(f1.GasUsed, Is.EqualTo("0xbb8"), "Undispatched unfundable frame must report captured execution gas (3000)");
                Assert.That(f2.Reverted, Is.True);
                Assert.That(f3.Reverted, Is.True);
                Assert.That(f3.GasUsed, Is.EqualTo("0x0"), "Skipped frame must report zero gasUsed");
            }
        }
    }

    [Test]
    public async Task Stored_trace_source_emits_index_proven_empty_prefix_before_candidate_cancel()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        f.AddBlock(Call(TestItem.AddressC)); // no AddressA
        f.AddBlock(Call(TestItem.AddressA)); // has AddressA
        await BuildIndex(f);
        ulong emptyBn = f.Blocks[^2].Number;
        ulong matchBn = f.Blocks[^1].Number;

        using CancellationTokenSource cts = new();
        ObservedDb observed = new(f.Store, disposeInner: false);
        byte[] matchHash = f.Blocks[^1].Hash!.Bytes.ToArray();
        int matchReads = 0;
        observed.OnSpanKey = key =>
        {
            // First read of matchBn is CheckCoverage (preflight); second read is ReadFrames -> cancel during ReadFrames!
            if (key.AsSpan().SequenceEqual(matchHash) && Interlocked.Increment(ref matchReads) >= 2)
            {
                cts.Cancel();
            }
        };

        StoredTraceSource source = new(
            observed,
            f.Tree,
            f.Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
            f.Container.Resolve<ISpecProvider>(),
            addressIndex: f.Container.Resolve<TraceAddressIndex>(),
            traceStoreConfig: new TraceStoreConfig { Enabled = true, BlocksToKeep = 0, DeserializationParallelization = 1 });

        QueryTraceFilter filter = new([TestItem.AddressA], null, null, IncludeReverted: false, TransfersOnly: false, SelectedFields: null);
        List<ulong> yieldedBlocks = [];
        Assert.Throws<OperationCanceledException>(() =>
        {
            foreach ((BlockHeader hdr, _) in source.ReadFrames(emptyBn, matchBn, descending: false, filter, cts.Token))
            {
                yieldedBlocks.Add(hdr.Number);
            }
        });

        Assert.That(yieldedBlocks, Is.EqualTo(new[] { emptyBn }), "Index-proven empty prefix must be yielded before reading candidate block");
    }

    private sealed class CountingSpanDb(IDb inner) : IDb
    {
        private int _spanReads;
        private int _traceReads;
        public int SpanReads => Volatile.Read(ref _spanReads);
        public int TraceReads => Volatile.Read(ref _traceReads);
        public string Name => inner.Name;
        public byte[]? this[ReadOnlySpan<byte> key] { get => inner[key]; set => inner[key] = value; }
        public byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.Get(key, flags);
        public Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            Interlocked.Increment(ref _spanReads);
            if (!key.SequenceEqual(TraceStorePruner.CheckpointKey)) Interlocked.Increment(ref _traceReads);
            return inner.GetSpan(key, flags);
        }
        public void DangerousReleaseMemory(in ReadOnlySpan<byte> span) => inner.DangerousReleaseMemory(in span);
        public bool KeyExists(ReadOnlySpan<byte> key) => inner.KeyExists(key);
        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => inner.Set(key, value, flags);
        public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.PutSpan(key, value, flags);
        public void Remove(ReadOnlySpan<byte> key) => inner.Remove(key);
        public IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false) => inner.GetAll(ordered);
        public IEnumerable<byte[]> GetAllKeys(bool ordered = false) => inner.GetAllKeys(ordered);
        public IEnumerable<byte[]> GetAllValues(bool ordered = false) => inner.GetAllValues(ordered);
        public IWriteBatch StartWriteBatch() => inner.StartWriteBatch();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void Clear() => inner.Clear();
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable, IAsyncDisposable
    {
        public IContainer Container { get; }
        public IBlockTree Tree { get; }
        public IReceiptStorage Receipts { get; }
        public IDb Store { get; }
        public IOtsRpcModule Module { get; }
        public RecordingSerializer Serializer { get; }
        public TraceStoreConfig TraceConfig { get; } = new() { Enabled = true, BlocksToKeep = 0 };
        public JsonRpcConfig RpcConfig { get; } = new() { EnabledModules = [ModuleType.Ots] };
        public List<Block> Blocks { get; } = [];
        public Dictionary<int, List<ParityLikeTxTrace>> Traces { get; } = [];

        public bool PositionsEnabled { get; }

        public Fixture(IDbFactory? indexFactory = null, int fromBlock = 1, int lag = 0, bool resetIndex = false, bool positions = false,
            ILogManager? logManager = null, bool observeTraces = false, ISpecProvider? specProvider = null, TimeProvider? timeProvider = null,
            ParityTraceTypes? traceTypes = null)
        {
            if (traceTypes is not null) TraceConfig.TraceTypes = traceTypes.Value;
            PositionsEnabled = positions;
            TraceConfig.AddressIndexEnabled = indexFactory is not null;
            TraceConfig.AddressIndexFromBlock = fromBlock;
            TraceConfig.AddressIndexLag = lag;
            TraceConfig.AddressIndexReset = resetIndex;
            ContainerBuilder builder = new ContainerBuilder()
                .AddModule(new TestNethermindModule(TraceConfig, RpcConfig, new ReceiptConfig { StoreReceipts = true, TxLookupLimit = 0 }))
                .AddModule(new TraceStorePlugin(TraceConfig, RpcConfig).Module)
                .AddDecorator<IDbFactory>((_, inner) => indexFactory is null ? inner : new IndexOnlyDbFactory(inner, indexFactory, observeTraces))
                .AddDecorator<ITraceSerializer<ParityLikeTxTrace>>((_, inner) => positions ? inner : new RecordingSerializer(inner))
                .AddSingleton<IJsonRpcService, JsonRpcService>();
            if (logManager is not null) builder.AddSingleton<ILogManager>(logManager);
            if (positions || timeProvider is not null)
                builder.AddSingleton<TraceAddressIndex>(ctx => new(ctx.Resolve<IDbFactory>(),
                    ctx.ResolveKeyed<IDb>(TraceStorePlugin.DbName), ctx.Resolve<ITraceSerializer<ParityLikeTxTrace>>(),
                    ctx.Resolve<IBlockTree>(), TraceConfig, ctx.Resolve<ILogManager>(), positions, timeProvider));
            if (specProvider is not null) builder.AddSingleton<ISpecProvider>(specProvider);
            Container = builder.Build();
            Tree = Container.Resolve<IBlockTree>();
            Receipts = Container.Resolve<IReceiptStorage>();
            Store = Container.ResolveKeyed<IDb>(TraceStorePlugin.DbName);
            ITraceSerializer<ParityLikeTxTrace> serializer = Container.Resolve<ITraceSerializer<ParityLikeTxTrace>>();
            Serializer = serializer as RecordingSerializer ?? new RecordingSerializer(serializer);
            Module = Container.Resolve<IRpcModuleFactory<IOtsRpcModule>>().Create();
            Block genesis = Build.A.Block.Genesis.TestObject;
            Tree.SuggestBlock(genesis);
            Tree.TryUpdateMainChain(genesis.Header, true, true, genesis);
            Blocks.Add(genesis);
            AddBlock(Call(TestItem.AddressA), Call(TestItem.AddressA));
            AddBlock(Call(TestItem.AddressC));
            AddBlock(Call(TestItem.AddressA), Call(TestItem.AddressA));
        }

        public ResultWrapper<OtsSearchResult> Search(bool backwards, ulong cursor, int pageSize) => backwards
            ? Module.ots_searchTransactionsBefore(TestItem.AddressA, cursor, pageSize)
            : Module.ots_searchTransactionsAfter(TestItem.AddressA, cursor, pageSize);

        public void AddBlock(params ParityTraceAction[] actions) =>
            AddBlock(actions.Select((a, i) => Build.A.Transaction
                .WithNonce(Blocks.Count * 10 + i).WithTo(a.To).SignedAndResolved(TestItem.PrivateKeyB).TestObject).ToArray(), actions);

        public void AddBlock(Transaction[] transactions, ParityTraceAction[] actions) =>
            AddBlock(transactions, UInt256.Zero, null, actions);

        public void AddBlock(Transaction[] transactions, UInt256 baseFee, ulong? excessBlobGas, params ParityTraceAction[] actions)
        {
            int number = Blocks.Count;
            Block block = Build.A.Block.WithParent(Blocks[^1]).WithTransactions(transactions).WithBaseFeePerGas(baseFee).WithExcessBlobGas(excessBlobGas)
                .WithReceiptsRoot(TestItem.KeccakA).WithTimestamp((ulong)number * 12).TestObject;
            Tree.SuggestBlock(block);
            Tree.TryUpdateMainChain(block.Header, true, true, block);
            Blocks.Add(block);
            TxReceipt[] receipts = transactions.Select((tx, i) => new TxReceipt
            {
                TxHash = tx.Hash,
                Index = i,
                BlockHash = block.Hash,
                BlockNumber = block.Number,
                Sender = tx.SenderAddress,
                Recipient = tx.To,
                StatusCode = 1,
                GasUsed = 21000,
                GasUsedTotal = (ulong)(i + 1) * 21000,
                Logs = [new LogEntry(TestItem.AddressF, [], [TestItem.KeccakA])]
            }).ToArray();
            Receipts.Insert(block, receipts);
            Traces[number] = actions.Select((a, i) => new ParityLikeTxTrace
            {
                BlockHash = block.Hash,
                BlockNumber = block.Number,
                TransactionHash = transactions[i].Hash,
                TransactionPosition = i,
                Precompiles = [],
                Action = a
            }).ToList();
            Save(number);
        }

        public void Save(int number) => Store.Set(Blocks[number].Hash!, Serializer.Serialize(Traces[number]));
        public void Dispose() => Container.Dispose();
        public ValueTask DisposeAsync() => Container.DisposeAsync();
    }

    private sealed class RecordingSerializer(ITraceSerializer<ParityLikeTxTrace> inner) : ITraceSerializer<ParityLikeTxTrace>
    {
        public int Reads { get; private set; }
        public Action? BeforeRead { get; set; }
        public List<ParityLikeTxTrace>? Deserialize(Span<byte> serialized)
        {
            Reads++;
            BeforeRead?.Invoke();
            return inner.Deserialize(serialized);
        }
        public List<ParityLikeTxTrace>? Deserialize(Stream serialized) => inner.Deserialize(serialized);
        public byte[] Serialize(IReadOnlyCollection<ParityLikeTxTrace> traces) => inner.Serialize(traces);
    }

    [Test]
    public async Task Index_matches_scan_and_skips_unrelated_traces(
        [Values] bool backwards, [Values(1, 3, 25)] int pageSize, [Values] bool reverseViews, [Values] bool positions)
    {
        using IndexEnvironment env = new(reverseViews);
        await using Fixture indexed = new(env, positions: positions);
        await using Fixture scanned = new();
        foreach (Fixture f in new[] { indexed, scanned })
        {
            for (int i = 0; i < 10; i++) f.AddBlock(Call(TestItem.AddressC));
            f.AddBlock(Call(TestItem.AddressA));
            f.AddBlock();
        }
        await BuildIndex(indexed);
        int before = indexed.Serializer.Reads;
        ulong cursor = 0;
        do
        {
            using ResultWrapper<OtsSearchResult> expected = scanned.Search(backwards, cursor, pageSize);
            using ResultWrapper<OtsSearchResult> actual = indexed.Search(backwards, cursor, pageSize);
            Assert.That(actual.Result.ResultType, Is.EqualTo(ResultType.Success), actual.Result.Error);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual.Data.Txs.Select(t => t.Hash), Is.EqualTo(expected.Data.Txs.Select(t => t.Hash)));
                Assert.That(actual.Data.FirstPage, Is.EqualTo(expected.Data.FirstPage));
                Assert.That(actual.Data.LastPage, Is.EqualTo(expected.Data.LastPage));
            }
            if (backwards ? actual.Data.LastPage : actual.Data.FirstPage) break;
            cursor = (backwards ? actual.Data.Txs[^1].BlockNumber : actual.Data.Txs[0].BlockNumber)!.Value;
        } while (true);
        Assert.That(indexed.Serializer.Reads - before, Is.LessThan(scanned.Serializer.Reads));
    }

    [Test]
    public async Task Index_includes_failed_root_creation_destinations([Values] bool backwards, [Values] bool positions)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: positions);
        f.AddBlock(new ParityTraceAction
        {
            CallType = "init",
            From = TestItem.PrivateKeyB.Address,
            Error = "Address collision",
            Result = null
        });
        Transaction tx = f.Blocks[4].Transactions[0];
        Address destination = ContractAddress.From(tx.SenderAddress, tx.Nonce);
        await BuildIndex(f);
        if (positions)
        {
            SearchResult<bool[]>? proof = f.Container.Resolve<TraceAddressIndex>()
                .TryMatchPositions(f.Blocks[4], destination, CancellationToken.None);
            Assert.That(proof.HasValue && !proof.Value.IsError, Is.True);
            bool[] matches = proof!.Value.Object!;
            Assert.That(matches, Is.EqualTo(new[] { true }));
        }
        using ResultWrapper<OtsSearchResult> result = backwards
            ? f.Module.ots_searchTransactionsBefore(destination, 0, 25)
            : f.Module.ots_searchTransactionsAfter(destination, 0, 25);
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        OtsSearchResult page = result.Data;
        Assert.That(page.Txs.Select(t => t.Hash), Is.EqualTo(new[] { tx.Hash }));
    }

    [Test]
    public async Task Index_does_not_certify_precompile_history([Values] bool backwards, [Values] bool positions)
    {
        TestSpecProvider specs = new(Shanghai.Instance)
        {
            NextForkSpec = Cancun.Instance,
            ForkOnBlockNumber = 3,
            TransitionActivations = [(ForkActivation)0, (ForkActivation)3]
        };
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: positions, specProvider: specs);
        await BuildIndex(f);
        if (backwards)
        {
            using ResultWrapper<OtsSearchResult> beforeFork = f.Module.ots_searchTransactionsBefore(PrecompiledAddresses.PointEvaluation, 3, 25);
            Assert.That(beforeFork.Result.ResultType, Is.EqualTo(ResultType.Success), beforeFork.Result.Error);
            OtsSearchResult page = beforeFork.Data;
            Assert.That(page.Txs, Is.Empty);
        }
        using ResultWrapper<OtsSearchResult> result = backwards
            ? f.Module.ots_searchTransactionsBefore(PrecompiledAddresses.PointEvaluation, 0, 25)
            : f.Module.ots_searchTransactionsAfter(PrecompiledAddresses.PointEvaluation, 0, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
            Assert.That(result.Result.Error, Does.Contain("precompile history"));
            Assert.That(result.Data, Is.Null);
        }
    }

    [Test]
    public async Task Index_certifies_absent_address_without_deserializing([Values] bool backwards)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env);
        await BuildIndex(f);
        int before = f.Serializer.Reads;
        using ResultWrapper<OtsSearchResult> result = backwards
            ? f.Module.ots_searchTransactionsBefore(TestItem.AddressF, 0, 25)
            : f.Module.ots_searchTransactionsAfter(TestItem.AddressF, 0, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
            Assert.That(result.Data.Txs, Is.Empty);
            Assert.That(f.Serializer.Reads, Is.EqualTo(before));
        }
    }

    [Test]
    public async Task Index_includes_all_call_participants_and_excludes_rewards(
        [Values("from", "to", "create", "suicide", "precompile", "reverted", "excluded-flag", "reward", "empty-reward")] string kind, [Values] bool positions)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: positions);
        ParityTraceAction child = Call(TestItem.AddressF);
        switch (kind)
        {
            case "from": child.From = TestItem.AddressF; child.To = TestItem.AddressE; break;
            case "create": child.Type = "create"; child.To = null; child.Result!.Address = TestItem.AddressF; break;
            case "suicide": child.Type = "suicide"; break;
            case "precompile": child.IsPrecompiled = true; break;
            case "reverted": child.Error = "Reverted"; break;
            case "excluded-flag": child.IncludeInTrace = false; break;
        }
        if (kind == "empty-reward")
        {
            f.AddBlock();
            f.Traces[4].Add(new() { Action = new() { Type = "reward", Author = TestItem.AddressF } });
            f.Save(4);
        }
        else
        {
            if (kind == "reward") f.Traces[3].Add(new() { Action = new() { Type = "reward", Author = TestItem.AddressF } });
            else f.Traces[3][0].Action!.Subtraces.Add(child);
            f.Save(3);
        }
        await BuildIndex(f);
        using ResultWrapper<OtsSearchResult> result = f.Module.ots_searchTransactionsBefore(TestItem.AddressF, 0, 25);
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        OtsSearchResult page = result.Data;
        Assert.That(page.Txs.Count, Is.EqualTo(kind is "reward" or "empty-reward" ? 0 : 1));
    }

    [Test]
    public async Task Index_stops_at_missing_or_inconsistent_trace_and_resumes([Values("missing", "hash", "position", "duplicate", "action")] string corruption)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env);
        byte[] original = f.Store.Get(f.Blocks[2].Hash!)!;
        if (corruption == "missing") f.Store.Delete(f.Blocks[2].Hash!);
        else
        {
            switch (corruption)
            {
                case "hash": f.Traces[2][0].TransactionHash = TestItem.KeccakH; break;
                case "position": f.Traces[2][0].TransactionPosition = 8; break;
                case "duplicate": f.Traces[2].Add(f.Traces[2][0]); break;
                case "action": f.Traces[2][0].Action = null; break;
            }
            f.Save(2);
        }
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        await BuildIndex(f);
        Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Coverage.To, Is.EqualTo(1));
        using (ResultWrapper<OtsSearchResult> failed = f.Search(true, 0, 25))
            Assert.That(failed.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
        f.Store.Set(f.Blocks[2].Hash!, original);
        await BuildIndex(f);
        Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Coverage.To, Is.EqualTo(3));
    }

    [Test]
    public async Task Index_partial_coverage_scans_both_sides([Values] bool backwards)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, fromBlock: 2, lag: 1);
        await BuildIndex(f);
        int before = f.Serializer.Reads;
        using ResultWrapper<OtsSearchResult> result = f.Search(backwards, 0, 25);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
            Assert.That(result.Data.Txs.Count, Is.EqualTo(4));
            Assert.That(f.Serializer.Reads - before, Is.EqualTo(2));
        }
        f.Store.Delete(f.Blocks[1].Hash!);
        using ResultWrapper<OtsSearchResult> missing = f.Search(backwards, 0, 25);
        Assert.That(missing.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
    }

    [Test]
    public async Task Index_selected_missing_data_remains_an_error([Values] bool receipts, [Values] bool positions)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: positions);
        await BuildIndex(f);
        if (receipts) f.Receipts.RemoveReceipts(f.Blocks[3]);
        else f.Store.Delete(f.Blocks[3].Hash!);
        using ResultWrapper<OtsSearchResult> result = f.Search(true, 0, 1);
        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
    }

    [Test]
    public async Task Index_reorg_falls_back_or_rejects_active_query([Values] bool duringQuery, [Values] bool positions)
    {
        using IndexEnvironment env = new(observe: positions);
        await using Fixture f = new(env, positions: positions);
        await BuildIndex(f);
        void Reorg()
        {
            f.Serializer.BeforeRead = null;
            if (env.Controlled is not null) env.Controlled.Meta.BeforeSpan = null;
            Block replacement = Build.A.Block.WithParent(f.Blocks[2]).WithExtraData([1]).TestObject;
            f.Tree.SuggestBlock(replacement);
            f.Tree.TryUpdateMainChain(replacement.Header, true, true, replacement);
        }
        if (duringQuery)
        {
            if (positions) env.Controlled!.Meta.BeforeSpan = Reorg;
            else f.Serializer.BeforeRead = Reorg;
        }
        else Reorg();
        using ResultWrapper<OtsSearchResult> result = f.Search(true, 0, 25);
        if (duringQuery) Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
        else
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Data.Txs.Select(t => t.BlockNumber), Is.EqualTo(new ulong?[] { 1, 1 }));
                Assert.That(f.Container.Resolve<TraceAddressIndex>().FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None), Is.Null);
            }
        }
    }

    [Test]
    public async Task Index_rejects_progressively_published_reorg_levels(
        [Values] bool backwards, [Values("candidate", "lower-boundary", "upper-boundary")] string changed, [Values] bool positions)
    {
        using IndexEnvironment env = new();
        bool upper = changed == "upper-boundary";
        bool lower = changed == "lower-boundary";
        await using Fixture f = new(env, fromBlock: lower ? 2 : 1, lag: upper ? 2 : lower ? 1 : 0, positions: positions);
        if (upper) f.AddBlock();
        await BuildIndex(f);
        int height = upper ? 3 : 1;
        Block original = f.Blocks[height];
        Block parent = f.Blocks[height - 1];
        if (upper)
        {
            parent = Build.A.Block.WithParent(f.Blocks[1]).WithExtraData([8]).TestObject;
            f.Tree.SuggestBlock(parent);
        }
        Block replacement = Build.A.Block.WithParent(parent).WithTransactions(original.Transactions)
            .WithReceiptsRoot(TestItem.KeccakA).WithExtraData([9]).TestObject;
        f.Tree.SuggestBlock(replacement);
        List<ParityLikeTxTrace> traces = f.Serializer.Deserialize(f.Store.Get(original.Hash!)!)!;
        foreach (ParityLikeTxTrace trace in traces) trace.BlockHash = replacement.Hash;
        f.Store.Set(replacement.Hash!, f.Serializer.Serialize(traces));
        TxReceipt[] receipts = f.Receipts.Get(original);
        foreach (TxReceipt receipt in receipts) receipt.BlockHash = replacement.Hash;
        f.Receipts.Insert(replacement, receipts);

        IChainLevelInfoRepository levels = f.Container.Resolve<IChainLevelInfoRepository>();
        // PersistLevel publishes its cache entry before the batch is committed or Head changes.
        using BatchWrite batch = levels.StartBatch();
        levels.PersistLevel((ulong)height, new ChainLevelInfo(true, new BlockInfo(replacement.Hash!, 1)), batch);
        TraceAddressIndex.Candidates snapshot = f.Container.Resolve<TraceAddressIndex>()
            .FindCandidates(TestItem.AddressA, 1, (ulong)f.Blocks.Count - 1, backwards, 26, CancellationToken.None)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Tree.Head!.Hash, Is.EqualTo(f.Blocks[^1].Hash));
            Assert.That(f.Tree.IsMainChain(f.Tree.Head.Header), Is.True);
            Assert.That(f.Tree.IsMainChain(replacement.Header), Is.True);
            Assert.That(f.Container.Resolve<TraceAddressIndex>().IsCanonical(snapshot.Coverage), Is.True);
        }
        using ResultWrapper<OtsSearchResult> result = f.Search(backwards, upper && backwards ? 4ul : 0, 1);
        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
    }

    [Test]
    public async Task Index_restart_validates_checkpoint_and_namespace([Values("valid", "missing", "v3", "range", "flags", "hash", "config", "repair")] string state)
    {
        using IndexEnvironment env = new();
        await using (Fixture f = new(env))
        {
            await BuildIndex(f);
            byte[] checkpoint = env.Database!.GetColumnDb(LogIndexColumns.Meta).Get(TraceAddressIndex.CheckpointKey)!;
            if (state is "missing" or "v3")
            {
                env.Database.GetColumnDb(LogIndexColumns.Meta).Remove(TraceAddressIndex.CheckpointKey);
                if (state == "v3") env.Database.GetColumnDb(LogIndexColumns.Meta).Set("trace-address-checkpoint-v3"u8, checkpoint[..72]);
            }
            if (state is "range" or "flags" or "hash")
            {
                int index = state switch
                {
                    "range" => 4,
                    "flags" => 8,
                    _ => checkpoint.Length - 1,
                };
                checkpoint[index] ^= 1;
                env.Database.GetColumnDb(LogIndexColumns.Meta).Set(TraceAddressIndex.CheckpointKey, checkpoint);
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(env.Settings!.DbName, Is.EqualTo("TraceAddressIndex"));
                Assert.That(env.Settings.DbPath, Is.EqualTo("traceAddressIndex"));
                Assert.That(env.Settings.ColumnsMergeOperators, Has.Count.EqualTo(5));
            }
        }
        if (state == "repair") File.WriteAllText(Path.Combine(env.Path, "traceAddressIndex", "repaired.marker"), "test");
        await using Fixture reopened = new(env, fromBlock: state == "config" ? 2 : 1);
        TraceAddressIndex.Candidates? candidates = reopened.Container.Resolve<TraceAddressIndex>()
            .FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None);
        if (state == "valid")
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(candidates!.Blocks, Is.EqualTo(new[] { 3, 1 }));
                Assert.That(reopened.Serializer.Reads, Is.Zero);
            }
        }
        else Assert.That(candidates, Is.Null);
        using ResultWrapper<OtsSearchResult> result = reopened.Search(true, 0, 25);
        Assert.That(result.Data.Txs.Count, Is.EqualTo(4));
    }

    [Test]
    public async Task Index_reset_rebuilds_invalid_checkpoint()
    {
        using IndexEnvironment env = new();
        await using (Fixture original = new(env))
        {
            await BuildIndex(original);
            env.Database!.GetColumnDb(LogIndexColumns.Meta).Remove(TraceAddressIndex.CheckpointKey);
        }
        await using Fixture reset = new(env, resetIndex: true);
        TraceAddressIndex index = reset.Container.Resolve<TraceAddressIndex>();
        Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None), Is.Null);
        await BuildIndex(reset);
        Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Blocks, Is.EqualTo(new[] { 3, 1 }));
    }

    [Test]
    public async Task Index_cancellation_and_stop_are_safe()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env);
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await index.BuildNextAsync(cancellation.Token));
        await BuildIndex(f);
        Assert.Throws<OperationCanceledException>(() => index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, cancellation.Token));
        index.Start();
        await Task.WhenAll(index.StopAsync(), index.StopAsync());
        await index.DisposeAsync();
        await index.DisposeAsync();
        Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None), Is.Null);
    }

    [Test]
    public void Index_rejects_unsupported_configuration([Values("pruning", "trace-type", "from", "lag")] string invalid)
    {
        using Fixture f = new();
        switch (invalid)
        {
            case "pruning": f.TraceConfig.BlocksToKeep = 1; break;
            case "trace-type": f.TraceConfig.TraceTypes = ParityTraceTypes.Rewards; break;
            case "from": f.TraceConfig.AddressIndexFromBlock = 0; break;
            case "lag": f.TraceConfig.AddressIndexLag = -1; break;
        }
        Assert.Throws<ArgumentException>(() => new TraceAddressIndex(new MemDbFactory(), f.Store, f.Serializer, f.Tree, f.TraceConfig, LimboLogs.Instance));
    }

    [Test]
    public async Task Index_backward_tail_is_bounded_without_losing_later_pages([Values] bool backwards, [Values] bool reverseViews)
    {
        using IndexEnvironment env = new(reverseViews);
        await using Fixture f = new(env);
        for (int i = 0; i < 40; i++) f.AddBlock(Call(TestItem.AddressA));
        await BuildIndex(f);
        TraceAddressIndex.Candidates candidates = f.Container.Resolve<TraceAddressIndex>()
            .FindCandidates(TestItem.AddressA, 1, 43, backwards, 26, CancellationToken.None)!;
        IEnumerable<int> expectedBlocks = Enumerable.Range(1, 43).Where(block => block != 2);
        Assert.That(candidates.Blocks, Is.EqualTo((backwards ? expectedBlocks.Reverse() : expectedBlocks).Take(26)));
        List<Hash256> actual = [];
        ulong cursor = 0;
        for (int page = 0; ; page++)
        {
            Assert.That(page, Is.LessThan(3));
            using ResultWrapper<OtsSearchResult> result = f.Search(backwards, cursor, 25);
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
            actual.AddRange(result.Data.Txs.Select(t => t.Hash!));
            if (backwards ? result.Data.LastPage : result.Data.FirstPage) break;
            cursor = (backwards ? result.Data.Txs[^1].BlockNumber : result.Data.Txs[0].BlockNumber)!.Value;
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.Distinct().Count(), Is.EqualTo(44));
            Assert.That(actual.Count, Is.EqualTo(44));
        }
    }

    [Test]
    public async Task Index_and_event_index_have_independent_postings_and_metadata()
    {
        using IndexEnvironment env = new();
        await using ILogIndexStorage events = new LogIndexStorage(env, LimboLogs.Instance,
            new LogIndexConfig { Enabled = true, MaxReorgDepth = 0, CompressionDistance = 0, CompactionDistance = 0 });
        LogIndexAggregate logs = new(100, 100, false);
        logs.Address.Add(TestItem.AddressF, [100]);
        await events.AddReceiptsAsync(logs);
        await using Fixture f = new(env);
        await BuildIndex(f);
        using IEnumerator<int> found = events.GetEnumerator(TestItem.AddressF, 0, 200);
        Assert.That(found.MoveNext(), Is.True);
        int foundBlock = found.Current;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundBlock, Is.EqualTo(100));
            Assert.That(events.MinBlockNumber, Is.EqualTo(100));
        }
        TraceAddressIndex.Candidates candidates = f.Container.Resolve<TraceAddressIndex>()
            .FindCandidates(TestItem.AddressF, 1, 3, true, 26, CancellationToken.None)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(candidates.Blocks, Is.Empty);
            Assert.That(candidates.Coverage.To, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task Index_disposal_awaits_active_worker_before_closing_storage()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        f.Serializer.BeforeRead = () =>
        {
            entered.Set();
            Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
        };
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        await f.Container.Resolve<StartTraceAddressIndex>().Execute(CancellationToken.None);
        Assert.That(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10))), Is.True);
        Task disposing = index.DisposeAsync().AsTask();
        try { Assert.That(disposing.IsCompleted, Is.False); }
        finally { release.Set(); }
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task Index_cancellation_during_action_walk_does_not_publish_coverage()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env);
        using CancellationTokenSource cancellation = new();
        f.Serializer.BeforeRead = cancellation.Cancel;
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await index.BuildNextAsync(cancellation.Token));
        Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None), Is.Null);
        f.Serializer.BeforeRead = null;
        await BuildIndex(f);
        Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Coverage.To, Is.EqualTo(3));
    }

    [Test]
    public async Task Index_corrupt_compressed_trace_never_advances_coverage()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env);
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        Assert.That(await index.BuildNextAsync(CancellationToken.None), Is.True);
        f.Store.Set(f.Blocks[2].Hash!, new byte[] { 1, 2, 3, 4 });
        Assert.That(async () => await index.BuildNextAsync(CancellationToken.None), Throws.Exception);
        Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Coverage.To, Is.EqualTo(1));
    }

    [Test]
    public async Task Position_sidecar_rejects_selected_mutations(
        [Values("missing", "corrupt", "changed", "transaction", "count", "order", "gzip-header", "unmatched-transaction")] string mutation)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        if (mutation == "unmatched-transaction")
        {
            f.Traces[3][1].Action!.To = TestItem.AddressC;
            f.Save(3);
        }
        await BuildIndex(f);
        Block block = f.Blocks[3];
        switch (mutation)
        {
            case "missing": f.Store.Delete(block.Hash!); break;
            case "corrupt": f.Store.Set(block.Hash!, new byte[] { 1, 2, 3 }); break;
            case "changed": f.Traces[3][0].Action!.Result!.GasUsed++; f.Save(3); break;
            case "transaction": block.Transactions[0].Hash = TestItem.KeccakH; break;
            case "unmatched-transaction": block.Transactions[1].Hash = TestItem.KeccakH; break;
            case "count": block = block.WithReplacedBody(block.Body.WithChangedTransactions([])); break;
            case "order": Array.Reverse(block.Transactions); break;
            case "gzip-header":
                byte[] blob = f.Store.Get(block.Hash!)!;
                blob[4] ^= 1;
                Assert.That(f.Serializer.Deserialize(blob)!.Count, Is.EqualTo(2));
                f.Store.Set(block.Hash!, blob);
                break;
        }
        SearchResult<bool[]>? result = f.Container.Resolve<TraceAddressIndex>()
            .TryMatchPositions(block, TestItem.AddressA, CancellationToken.None);
        Assert.That(result.HasValue && result.Value.IsError, Is.True);
    }

    [Test]
    public async Task Position_missing_or_old_record_uses_authoritative_path([Values] bool oldVersion)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        await BuildIndex(f);
        IDb meta = env.Database!.GetColumnDb(LogIndexColumns.Meta);
        byte[] key = TracePositionSidecar.Key(2, f.Blocks[3].Hash!);
        byte[]? record = meta.Get(key);
        if (oldVersion) BinaryPrimitives.WriteInt32LittleEndian(record!.AsSpan(4), 0);
        else record = null;
        meta.Set(key, record);
        using ResultWrapper<OtsSearchResult> result = f.Search(true, 0, 25);
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
        OtsSearchResult page = result.Data;
        Assert.That(page.Txs.Count, Is.EqualTo(4));
    }

    [Test]
    public async Task Position_preserves_existing_negative_routing_trust([Values] bool positions)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: positions);
        await BuildIndex(f);
        f.Traces[2][0].Action!.To = TestItem.AddressF;
        f.Save(2);
        using ResultWrapper<OtsSearchResult> result = f.Module.ots_searchTransactionsBefore(TestItem.AddressF, 0, 25);
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
        OtsSearchResult page = result.Data;
        Assert.That(page.Txs, Is.Empty, "Covered negative routing does not inspect a changed unselected blob.");
    }

    [Test, NonParallelizable]
    public async Task Position_registry_refresh_changes_options_identity_and_disables_proofs()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        await BuildIndex(f);
        JsonSerializerOptions before = EthereumJsonSerializer.JsonOptions;
        EthereumJsonSerializer.AddTypeInfoResolver(new EmptyPositionResolver());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(EthereumJsonSerializer.JsonOptions, Is.Not.SameAs(before));
            Assert.That(f.Container.Resolve<TraceAddressIndex>().TryMatchPositions(f.Blocks[1], TestItem.AddressA, CancellationToken.None), Is.Null);
        }
        using ResultWrapper<OtsSearchResult> result = f.Search(true, 0, 25);
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
    }

    private sealed class EmptyPositionResolver : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) => null;
    }

    [Test, NonParallelizable]
    public async Task Position_observability_reports_only_first_supported_match(
        [Values("success", "missing", "old", "invalid", "options")] string outcome)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        await BuildIndex(f);
        TraceAddressIndex.Checkpoint coverage = f.Container.Resolve<TraceAddressIndex>()
            .FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Coverage;
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsInfo.Returns(true);
        using TracePositionSidecar sidecar = new(env.Database!, f.Store, new ParityLikeTraceSerializer(LimboLogs.Instance),
            f.Tree, f.TraceConfig, new ILogger(logger));
        Assert.That(sidecar.BuildNext(coverage, CancellationToken.None), Is.False, "Load also runs when already caught up.");
        Assert.That(sidecar.BuildNext(coverage, CancellationToken.None), Is.False);
        logger.Received(1).Info(Arg.Is<string>(line => line.StartsWith("Position sidecar ready: next=4, eligible=True, schema=")));
        Block block = f.Blocks[1];
        IDb meta = env.Database!.GetColumnDb(LogIndexColumns.Meta);
        byte[] key = TracePositionSidecar.Key(2, block.Hash!);
        if (outcome == "missing") meta.Set(key, null);
        if (outcome == "invalid") meta.Set(key, new byte[] { 1 });
        if (outcome == "old")
        {
            byte[] record = meta.Get(key)!;
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), 0);
            meta.Set(key, record);
        }
        if (outcome == "options") EthereumJsonSerializer.AddTypeInfoResolver(new EmptyPositionResolver());
        for (int i = 0; i < 2; i++)
        {
            SearchResult<bool[]>? match = sidecar.TryMatch(block, TestItem.AddressA, CancellationToken.None);
            Assert.That(match.HasValue && !match.Value.IsError, Is.EqualTo(outcome == "success"));
        }
        logger.Received(outcome == "success" ? 1 : 0).Info(Arg.Is<string>(line =>
            line == $"Position sidecar first proof match: {block.Number} ({block.Hash})."));
    }

    [Test]
    public async Task Position_publication_preserves_v2_values_and_default_off([Values] bool positions)
    {
        using IndexEnvironment env = new();
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsInfo.Returns(true);
        await using Fixture f = new(env, positions: positions, logManager: new OneLoggerLogManager(new ILogger(logger)));
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        while (await index.BuildNextAsync(CancellationToken.None)) { }
        IDb meta = env.Database!.GetColumnDb(LogIndexColumns.Meta);
        KeyValuePair<byte[], byte[]>[] original = meta.GetAll().ToArray();
        while (index.BuildPositionsNext(CancellationToken.None)) { }
        using (Assert.EnterMultipleScope())
        {
            foreach (KeyValuePair<byte[], byte[]> item in original) Assert.That(meta.Get(item.Key), Is.EqualTo(item.Value));
            Assert.That(meta.Get(TracePositionSidecar.SchemaKey) is not null, Is.EqualTo(positions));
        }
        logger.Received(positions ? 1 : 0).Info(Arg.Is<string>(line => line.StartsWith("Position sidecar ready:")));
        logger.DidNotReceive().Info(Arg.Is<string>(line => line.StartsWith("Position sidecar first proof match:")));
    }

    [Test]
    public void Position_codec_rejects_malformed_records(
        [Values("empty", "truncated", "checksum", "count", "negative", "zero-group", "duplicate", "position", "trailing", "identity", "version-match", "negative-transactions", "negative-addresses", "transaction-overflow", "position-overflow", "record-limit", "record-over-limit")] string corruption)
    {
        using Fixture f = new();
        Block block = f.Blocks[1];
        byte[] blob = f.Store.Get(block.Hash!)!;
        byte[] record = TracePositionRecord.Create(block, f.Traces[1], blob, CancellationToken.None)!;
        switch (corruption)
        {
            case "empty": record = []; break;
            case "truncated": record = record[..^1]; break;
            case "checksum": record[^1] ^= 1; break;
            case "count": BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(60), int.MaxValue); break;
            case "negative": BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(64), -1); break;
            case "zero-group": BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(152), 0); break;
            case "duplicate": record.AsSpan(156, 4).CopyTo(record.AsSpan(160, 4)); break;
            case "position": BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(156), 2); break;
            case "trailing": record = [.. record, 0]; break;
            case "identity": record[20] ^= 1; break;
            case "version-match": BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(8), TracePositionRecord.Version + 1); break;
            case "negative-transactions": BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(52), -1); break;
            case "negative-addresses": BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(60), -1); break;
            case "transaction-overflow": BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(52), int.MaxValue); break;
            case "position-overflow": BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(64), int.MaxValue); break;
            case "record-limit": Array.Resize(ref record, TracePositionRecord.MaxRecordBytes); break;
            case "record-over-limit": Array.Resize(ref record, TracePositionRecord.MaxRecordBytes + 1); break;
        }
        if (corruption is "zero-group" or "duplicate" or "position")
            SHA256.HashData(record.AsSpan(0, record.Length - 32), record.AsSpan(record.Length - 32));
        if (corruption == "version-match")
            Assert.That(TracePositionRecord.Match(record, block, TestItem.AddressA, blob, CancellationToken.None), Is.Null);
        else
            Assert.Throws<InvalidDataException>(() => TracePositionRecord.Match(record, block, TestItem.AddressA, blob, CancellationToken.None));
    }

    [Test]
    public void Position_codec_preserves_all_positions_and_cancellation()
    {
        using Fixture f = new();
        Block block = f.Blocks[1];
        byte[] blob = f.Store.Get(block.Hash!)!;
        byte[] record = TracePositionRecord.Create(block, f.Traces[1], blob, CancellationToken.None)!;
        Assert.That(TracePositionRecord.Match(record, block, TestItem.AddressA, blob, CancellationToken.None), Is.EqualTo(new[] { true, true }));
        Assert.Throws<OperationCanceledException>(() => TracePositionRecord.Match(record, block, TestItem.AddressA, blob, new CancellationToken(true)));
    }

    [Test]
    public async Task Position_leases_are_released([Values("success", "cancel", "record", "source-io")] string outcome)
    {
        using IndexEnvironment env = new(observe: true);
        await using Fixture f = new(env, positions: true);
        await BuildIndex(f);
        ObservedDb source = new(f.Store);
        using TracePositionSidecar sidecar = new(env.Database!, source, new ParityLikeTraceSerializer(LimboLogs.Instance),
            f.Tree, f.TraceConfig, LimboLogs.Instance.GetClassLogger<TracePositionSidecar>());
        TraceAddressIndex.Checkpoint coverage = f.Container.Resolve<TraceAddressIndex>()
            .FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Coverage;
        Assert.That(sidecar.BuildNext(coverage, CancellationToken.None), Is.False);
        using CancellationTokenSource cancellation = new();
        if (outcome == "cancel") source.BeforeSpan = cancellation.Cancel;
        if (outcome == "source-io") source.BeforeSpan = () => throw new IOException("Injected read failure");
        if (outcome == "record") env.Controlled!.Meta.Set(TracePositionSidecar.Key(2, f.Blocks[1].Hash!), new byte[] { 1 });
        if (outcome == "cancel")
            Assert.Throws<OperationCanceledException>(() => sidecar.TryMatch(f.Blocks[1], TestItem.AddressA, cancellation.Token));
        else if (outcome == "source-io")
            Assert.Throws<IOException>(() => sidecar.TryMatch(f.Blocks[1], TestItem.AddressA, cancellation.Token));
        else
            Assert.That(sidecar.TryMatch(f.Blocks[1], TestItem.AddressA, cancellation.Token)!.Value.IsError, Is.EqualTo(outcome == "record"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.Leases, Is.Zero);
            Assert.That(env.Controlled!.Meta.Leases, Is.Zero);
        }
    }

    [Test]
    public async Task Index_concurrent_lookups_hold_storage_until_shutdown([Values] bool positions, [Values] bool dispose)
    {
        using IndexEnvironment env = new(observe: true);
        await using Fixture f = new(env, positions: positions);
        await BuildIndex(f);
        using CountdownEvent entered = new(2);
        using ManualResetEventSlim release = new();
        int reads = 0;
        void BlockRead()
        {
            if (Interlocked.Increment(ref reads) > 2) return;
            entered.Signal();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        }
        if (positions) env.Controlled!.Meta.BeforeSpan = BlockRead;
        else env.Controlled!.Meta.BeforeGet = BlockRead;
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        void Read()
        {
            if (positions) index.TryMatchPositions(f.Blocks[1], TestItem.AddressA, CancellationToken.None);
            else index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None);
        }
        Task first = Task.Run(Read);
        Task second = Task.Run(Read);
        Task? shutdown = null;
        try
        {
            Assert.That(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10))), Is.True,
                "both queries must enter storage before either is released");
            shutdown = dispose ? index.DisposeAsync().AsTask() : index.StopAsync();
            Assert.That(shutdown.IsCompleted, Is.False);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
            if (shutdown is not null) await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(env.Controlled!.Meta.Leases, Is.Zero);
            Assert.That(index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None), Is.Null);
            Assert.That(index.TryMatchPositions(f.Blocks[1], TestItem.AddressA, CancellationToken.None), Is.Null);
        }
    }

    [Test]
    public async Task Position_simulated_sync_failure_keeps_record_and_hint_together()
    {
        using IndexEnvironment env = new(observe: true);
        await using (Fixture f = new(env, positions: true))
        {
            TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
            while (await index.BuildNextAsync(CancellationToken.None)) { }
            Assert.That(index.BuildPositionsNext(CancellationToken.None), Is.True);
            env.Controlled!.BeforeSync = () => throw new IOException("Injected pre-fsync failure");
            Assert.Throws<IOException>(() => index.BuildPositionsNext(CancellationToken.None));
            env.Controlled.BeforeSync = null;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(env.Controlled.Meta.Get(TracePositionSidecar.Key(2, f.Blocks[2].Hash!)), Is.Not.Null);
                Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(env.Controlled.Meta.Get(TracePositionSidecar.ProgressKey)!), Is.EqualTo(3));
            }
        }
        // Clean close flushes the database: this tests injection/restart, not power-loss durability.
        await using Fixture restarted = new(env, positions: true);
        await BuildIndex(restarted);
    }

    [Test]
    public async Task Position_schema_has_explicit_stable_format_versions()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        await BuildIndex(f);
        byte[] expected = new byte[52];
        "OTP1"u8.CopyTo(expected);
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(8), 1);
        f.Tree.GenesisHash!.Bytes.CopyTo(expected.AsSpan(12, 32));
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(44), 1);
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(48), f.TraceConfig.MaxDepth);
        Assert.That(env.Database!.GetColumnDb(LogIndexColumns.Meta).Get(TracePositionSidecar.SchemaKey),
            Is.EqualTo(expected));
    }

    [TestCase("below", true, true)]
    [TestCase("exact", true, true)]
    [TestCase("over", true, false)]
    [TestCase("compressed-over", true, false)]
    [TestCase("gzip", false, false)]
    [TestCase("json", false, false)]
    [TestCase("concat", true, true)]
    [TestCase("truncated", false, false)]
    [TestCase("cancel", false, false)]
    public async Task Position_builder_bounds_and_failures_release_source(
        string state, bool advances, bool hasProof)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        while (await index.BuildNextAsync(CancellationToken.None)) { }
        TraceAddressIndex.Checkpoint coverage = index.FindCandidates(
            TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Coverage;
        byte[] blob = f.Store.Get(f.Blocks[1].Hash!)!;
        if (state is "below" or "exact" or "over" or "json" or "concat")
        {
            using MemoryStream compressed = new(blob, writable: false);
            using System.IO.Compression.GZipStream inflater = new(compressed, System.IO.Compression.CompressionMode.Decompress);
            using MemoryStream json = new();
            inflater.CopyTo(json);
            byte[] payload = json.ToArray();
            if (state == "json") payload = "not-json"u8.ToArray();
            else if (state != "concat")
            {
                int length = TracePositionRecord.MaxBlobBytes + (state == "over" ? 1 : state == "below" ? -1 : 0);
                int originalLength = payload.Length;
                Array.Resize(ref payload, length);
                payload.AsSpan(originalLength).Fill((byte)' ');
            }
            using MemoryStream output = new();
            if (state == "concat")
            {
                int split = payload.Length / 2;
                using (System.IO.Compression.GZipStream first = new(output, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
                    first.Write(payload.AsSpan(0, split));
                using System.IO.Compression.GZipStream second = new(output, System.IO.Compression.CompressionMode.Compress, leaveOpen: true);
                second.Write(payload.AsSpan(split));
            }
            else
            {
                using System.IO.Compression.GZipStream deflater = new(output, System.IO.Compression.CompressionMode.Compress, leaveOpen: true);
                deflater.Write(payload);
            }
            blob = output.ToArray();
        }
        if (state == "gzip") blob = new byte[] { 1, 2, 3, 4 };
        if (state == "truncated") blob = blob[..^4];
        if (state == "compressed-over") blob = new byte[TracePositionRecord.MaxBlobBytes + 1];
        f.Store.Set(f.Blocks[1].Hash!, blob);
        ObservedDb source = new(f.Store);
        using TracePositionSidecar sidecar = new(env.Database!, source, new ParityLikeTraceSerializer(LimboLogs.Instance),
            f.Tree, f.TraceConfig, LimboLogs.Instance.GetClassLogger<TracePositionSidecar>());
        using CancellationTokenSource cancellation = new();
        if (state == "cancel") source.BeforeSpan = cancellation.Cancel;
        bool built = false;
        if (state == "cancel")
            Assert.Throws<OperationCanceledException>(() => sidecar.BuildNext(coverage, cancellation.Token));
        else
            built = sidecar.BuildNext(coverage, cancellation.Token);
        IDb meta = env.Database!.GetColumnDb(LogIndexColumns.Meta);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(built, Is.EqualTo(advances));
            Assert.That(meta.Get(TracePositionSidecar.Key(2, f.Blocks[1].Hash!)) is not null, Is.EqualTo(hasProof));
            Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(meta.Get(TracePositionSidecar.ProgressKey)!),
                Is.EqualTo(advances ? 2ul : 1ul));
            Assert.That(source.Leases, Is.Zero);
        }
    }

    [Test]
    public async Task Position_restart_handles_schema_and_resume_hint([Values("valid", "hint", "schema", "orphan", "record-version", "serializer-version", "genesis", "from-block", "max-depth", "old-fingerprint")] string state)
    {
        using IndexEnvironment env = new();
        byte[]? originalSchema;
        await using (Fixture f = new(env, positions: true))
        {
            await BuildIndex(f);
            IDb meta = env.Database!.GetColumnDb(LogIndexColumns.Meta);
            if (state == "hint") meta.Set(TracePositionSidecar.ProgressKey, new byte[] { 1 });
            if (state == "schema") meta.Set(TracePositionSidecar.SchemaKey, new byte[] { 1 });
            if (state == "orphan") meta.Set(TracePositionSidecar.SchemaKey, null);
            if (state is "record-version" or "serializer-version" or "genesis" or "from-block" or "max-depth" or "old-fingerprint")
            {
                byte[] schema = meta.Get(TracePositionSidecar.SchemaKey)!;
                int offset = state switch
                {
                    "record-version" => 4,
                    "serializer-version" => 8,
                    "genesis" => 12,
                    "from-block" => 44,
                    "max-depth" => 48,
                    _ => -1
                };
                if (offset >= 0) schema[offset] ^= 1;
                else Array.Resize(ref schema, 84);
                meta.Set(TracePositionSidecar.SchemaKey, schema);
            }
            originalSchema = meta.Get(TracePositionSidecar.SchemaKey);
            env.Database.SyncWal();
        }
        await using Fixture restarted = new(env, positions: true);
        TraceAddressIndex index = restarted.Container.Resolve<TraceAddressIndex>();
        while (index.BuildPositionsNext(CancellationToken.None)) { }
        Assert.That(index.TryMatchPositions(restarted.Blocks[1], TestItem.AddressA, CancellationToken.None) is not null,
            Is.EqualTo(state is "valid" or "hint"));
        using ResultWrapper<OtsSearchResult> result = restarted.Search(true, 0, 25);
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
        OtsSearchResult page = result.Data;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.Txs.Count, Is.EqualTo(4));
            Assert.That(env.Database!.GetColumnDb(LogIndexColumns.Meta).Get(TracePositionSidecar.SchemaKey), Is.EqualTo(originalSchema));
        }
    }

    [Test]
    public async Task Position_oversized_inflation_skips_proof_without_limiting_rpc()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        f.Traces[2][0].Action!.Input = new byte[TracePositionRecord.MaxBlobBytes];
        f.Save(2);
        await BuildIndex(f);
        Assert.That(f.Container.Resolve<TraceAddressIndex>().TryMatchPositions(f.Blocks[2], TestItem.AddressC, CancellationToken.None), Is.Null);
        using ResultWrapper<OtsSearchResult> result = f.Module.ots_searchTransactionsBefore(TestItem.AddressC, 0, 25);
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
        OtsSearchResult page = result.Data;
        Assert.That(page.Txs.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Position_builder_rejects_reentrancy_without_leaking_source_lease()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: true);
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        while (await index.BuildNextAsync(CancellationToken.None)) { }
        TraceAddressIndex.Checkpoint coverage = index.FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Coverage;
        ObservedDb source = new(f.Store);
        using TracePositionSidecar sidecar = new(env.Database!, source, new ParityLikeTraceSerializer(LimboLogs.Instance),
            f.Tree, f.TraceConfig, LimboLogs.Instance.GetClassLogger<TracePositionSidecar>());
        source.BeforeSpan = () => Assert.Throws<InvalidOperationException>(() => sidecar.BuildNext(coverage, CancellationToken.None));
        bool built = sidecar.BuildNext(coverage, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(built, Is.True);
            Assert.That(source.Leases, Is.Zero);
        }
    }

    [Test]
    public void Position_codec_skips_unsafe_or_excessive_shapes([Values("null-child", "null-list", "nodes")] string shape)
    {
        using Fixture f = new();
        ParityTraceAction root = f.Traces[1][0].Action!;
        if (shape == "null-child") root.Subtraces.Add(null!);
        if (shape == "null-list") root.Subtraces = null!;
        if (shape == "nodes") root.Subtraces = Enumerable.Repeat(new ParityTraceAction(), TracePositionRecord.MaxNodes).ToList();
        Assert.That(TracePositionRecord.Create(f.Blocks[1], f.Traces[1], f.Store.Get(f.Blocks[1].Hash!)!, CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task Position_partial_coverage_preserves_complete_response([Values] bool backwards)
    {
        using IndexEnvironment env = new();
        await using Fixture indexed = new(env, fromBlock: 2, positions: true);
        await using Fixture scanned = new();
        await BuildIndex(indexed);
        using ResultWrapper<OtsSearchResult> expected = scanned.Search(backwards, 0, 25);
        using ResultWrapper<OtsSearchResult> actual = indexed.Search(backwards, 0, 25);
        EthereumJsonSerializer json = new();
        Assert.That(json.Serialize(actual.Data), Is.EqualTo(json.Serialize(expected.Data)));
    }

    [Test]
    public async Task Position_custom_serializer_does_not_create_a_namespace()
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env);
        await BuildIndex(f);
        TraceAddressIndex.Checkpoint coverage = f.Container.Resolve<TraceAddressIndex>()
            .FindCandidates(TestItem.AddressA, 1, 3, true, 26, CancellationToken.None)!.Coverage;
        using TracePositionSidecar sidecar = new(env.Database!, f.Store, f.Serializer, f.Tree, f.TraceConfig,
            LimboLogs.Instance.GetClassLogger<TracePositionSidecar>());
        bool built = sidecar.BuildNext(coverage, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(built, Is.False);
            Assert.That(env.Database!.GetColumnDb(LogIndexColumns.Meta).Get(TracePositionSidecar.SchemaKey), Is.Null);
        }
    }

    [Test]
    public async Task Position_adapter_read_failure_uses_existing_rpc_exception_contract()
    {
        using IndexEnvironment env = new(observe: true);
        await using Fixture f = new(env, positions: true);
        await BuildIndex(f);
        int proofReads = 0;
        env.Controlled!.Meta.OnSpanKey = key =>
        {
            if (key.AsSpan().StartsWith(TracePositionSidecar.Prefix) && key[TracePositionSidecar.Prefix.Length] == 2)
            {
                proofReads++;
                throw new IOException("Injected adapter read failure");
            }
        };
        using JsonDocument args = JsonDocument.Parse($"[\"{TestItem.AddressA}\",0,25]");
        JsonRpcContext context = new(RpcEndpoint.Http);
        using JsonRpcResponse response = await f.Container.Resolve<IJsonRpcService>().SendRequestAsync(
            new JsonRpcRequest { JsonRpc = "2.0", Id = 1, Method = "ots_searchTransactionsBefore", Params = args.RootElement }, context);
        using JsonDocument json = Serialize(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InternalError));
            Assert.That(proofReads, Is.EqualTo(1));
            Assert.That(env.Controlled.Meta.Leases, Is.Zero);
        }
        env.Controlled.Meta.OnSpanKey = null;
        using ResultWrapper<OtsSearchResult> recovered = f.Search(true, 0, 25);
        Assert.That(recovered.Result.ResultType, Is.EqualTo(ResultType.Success));
    }

    [Test]
    public void Position_record_count_boundaries([Values("transactions", "addresses", "positions")] string limit, [Values(0, 1)] int over)
    {
        using Fixture f = new();
        int count = limit == "addresses" ? 1 : TracePositionRecord.MaxTransactions + (limit == "transactions" ? over : 0);
        Block block = f.Blocks[1].WithReplacedBody(f.Blocks[1].Body.WithChangedTransactions(
            Enumerable.Repeat(f.Blocks[1].Transactions[0], count).ToArray()));
        List<ParityLikeTxTrace> traces = Enumerable.Range(0, count).Select(position => new ParityLikeTxTrace
        {
            BlockHash = block.Hash,
            BlockNumber = block.Number,
            TransactionPosition = position,
            TransactionHash = block.Transactions[position].Hash,
            Action = Call(TestItem.AddressA)
        }).ToList();
        if (limit == "addresses")
        {
            traces[0].Action = new() { Result = null };
            for (int i = 0; i < TracePositionRecord.MaxAddresses + over; i++)
            {
                byte[] bytes = new byte[20];
                BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), i);
                traces[0].Action!.Subtraces.Add(new() { To = new Address(bytes) });
            }
        }
        if (limit == "positions")
        {
            foreach (ParityLikeTxTrace trace in traces)
            {
                trace.Action!.Result!.Address = TestItem.AddressC;
                trace.Action.Subtraces.Add(Call(TestItem.AddressD));
            }
            if (over != 0) traces[0].Action!.From = TestItem.AddressF;
        }
        byte[] blob = f.Store.Get(f.Blocks[1].Hash!)!;
        byte[]? record = TracePositionRecord.Create(block, traces, blob, CancellationToken.None);
        if (over != 0) Assert.That(record, Is.Null);
        else Assert.That(TracePositionRecord.Match(record!, block, TestItem.AddressA, blob, CancellationToken.None)!.Length, Is.EqualTo(count));
    }

    [Test]
    public async Task Position_failed_hint_staging_does_not_commit_partial_batch([Values] bool schema)
    {
        using IndexEnvironment env = new(observe: true);
        await using Fixture f = new(env, positions: true);
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        while (await index.BuildNextAsync(CancellationToken.None)) { }
        if (!schema) Assert.That(index.BuildPositionsNext(CancellationToken.None), Is.True);
        byte[] key = schema ? TracePositionSidecar.SchemaKey : TracePositionSidecar.Key(2, f.Blocks[2].Hash!);
        byte[]? hint = env.Controlled!.Meta.Get(TracePositionSidecar.ProgressKey);
        env.Controlled.FailHintWrite = true;
        Assert.Throws<IOException>(() => index.BuildPositionsNext(CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(env.Controlled.Meta.Get(key), Is.Null);
            Assert.That(env.Controlled.Meta.Get(TracePositionSidecar.ProgressKey), Is.EqualTo(hint));
        }
        env.Controlled.FailHintWrite = false;
        Assert.That(index.BuildPositionsNext(CancellationToken.None), Is.True);
    }

    private static async Task BuildIndex(Fixture fixture)
    {
        TraceAddressIndex index = fixture.Container.Resolve<TraceAddressIndex>();
        int count = 0;
        while (await index.BuildNextAsync(CancellationToken.None))
            Assert.That(++count, Is.LessThan(fixture.Blocks.Count));
        if (fixture.PositionsEnabled)
        {
            count = 0;
            while (index.BuildPositionsNext(CancellationToken.None))
                Assert.That(++count, Is.LessThan(fixture.Blocks.Count));
            Assert.That(index.TryMatchPositions(fixture.Blocks[fixture.TraceConfig.AddressIndexFromBlock], TestItem.AddressA, CancellationToken.None), Is.Not.Null);
        }
    }

    [Test, NonParallelizable]
    public async Task Index_worker_yields_without_throttling_productive_batches([Values] bool positions, [Values] bool backwards)
    {
        using IndexEnvironment env = new();
        ManualTimeProvider clock = new();
        bool? timerArmedWhenCaughtUp = null;
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsInfo.Returns(true);
        await using Fixture indexed = new(env, positions: positions, logManager: new OneLoggerLogManager(new ILogger(logger)), timeProvider: clock);
        await using Fixture scanned = new();
        for (int i = 0; i < 67; i++)
        {
            indexed.AddBlock(Call(TestItem.AddressA));
            scanned.AddBlock(Call(TestItem.AddressA));
        }
        string message = positions ? $"Position sidecar caught up through {indexed.Blocks.Count - 1} "
            : $"Trace address index coverage: 1-{indexed.Blocks.Count - 1} ";
        logger.When(x => x.Info(Arg.Is<string>(line => line.StartsWith(message))))
            .Do(_ => timerArmedWhenCaughtUp = clock.TimerCreated.IsCompleted);
        TraceAddressIndex index = indexed.Container.Resolve<TraceAddressIndex>();
        IDb meta = env.Database!.GetColumnDb(LogIndexColumns.Meta);
        KeyValuePair<byte[], byte[]>[] original = [];
        if (positions)
        {
            while (await index.BuildNextAsync(CancellationToken.None)) { }
            original = meta.GetAll().ToArray();
        }
        index.Start();
        // The worker logs the catch-up line and arms the idle timer in sequence, so the order is recorded in the logger callback.
        await clock.TimerCreated.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(timerArmedWhenCaughtUp, Is.False, "productive batches must not wait for the idle timer");
        if (positions) Assert.That(index.TryMatchPositions(indexed.Blocks[1], TestItem.AddressA, CancellationToken.None), Is.Not.Null);
        using ResultWrapper<OtsSearchResult> expected = scanned.Search(backwards, 0, 25);
        using ResultWrapper<OtsSearchResult> actual = indexed.Search(backwards, 0, 25);
        EthereumJsonSerializer json = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json.Serialize(actual.Data), Is.EqualTo(json.Serialize(expected.Data)));
            if (positions)
                Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(meta.Get(TracePositionSidecar.ProgressKey)!), Is.EqualTo((ulong)indexed.Blocks.Count));
            foreach (KeyValuePair<byte[], byte[]> item in original) Assert.That(meta.Get(item.Key), Is.EqualTo(item.Value));
        }
        await index.StopAsync();
    }

    [Test, NonParallelizable]
    public async Task Index_disposal_waits_for_work_and_releases_source([Values] bool positions)
    {
        using IndexEnvironment env = new();
        await using Fixture f = new(env, positions: positions, observeTraces: true);
        ObservedDb source = (ObservedDb)f.Store;
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        source.BeforeSpan = () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        index.Start();
        Assert.That(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10))), Is.True);
        Task disposing = index.DisposeAsync().AsTask();
        try { Assert.That(disposing.IsCompleted, Is.False); }
        finally { release.Set(); }
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        await index.StopAsync();
        await index.DisposeAsync();
        Assert.That(source.Leases, Is.Zero);
    }

    [Test, NonParallelizable]
    public async Task Position_idle_worker_does_not_spin_on_missing_source()
    {
        using IndexEnvironment env = new();
        ManualTimeProvider clock = new();
        await using Fixture f = new(env, positions: true, observeTraces: true, timeProvider: clock);
        TraceAddressIndex index = f.Container.Resolve<TraceAddressIndex>();
        while (await index.BuildNextAsync(CancellationToken.None)) { }
        f.Store.Delete(f.Blocks[1].Hash!);
        ObservedDb source = (ObservedDb)f.Store;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        source.BeforeSpan = () =>
        {
            Interlocked.Increment(ref reads);
            entered.TrySetResult();
        };
        index.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await clock.TimerCreated.WaitAsync(TimeSpan.FromSeconds(10));
        await index.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Volatile.Read(ref reads), Is.EqualTo(1));
            Assert.That(source.Leases, Is.Zero);
        }
    }

    private sealed class IndexOnlyDbFactory(IDbFactory inner, IDbFactory index, bool observeTraces = false) : IDbFactory
    {
        public IDb CreateDb(DbSettings settings)
        {
            IDb db = inner.CreateDb(settings);
            return observeTraces && settings.DbName == TraceStorePlugin.DbName ? new ObservedDb(db, disposeInner: true) : db;
        }
        public IColumnsDb<T> CreateColumnsDb<T>(DbSettings settings) where T : struct, Enum =>
            (settings.DbName == TraceAddressIndex.DbName ? index : inner).CreateColumnsDb<T>(settings);
    }

    private sealed class ForwardOnlyColumns<T>(IColumnsDb<T> inner) : IColumnsDb<T> where T : struct, Enum
    {
        public IDb GetColumnDb(T key) => new ForwardOnlyDb(inner.GetColumnDb(key));
        public IColumnsWriteBatch<T> StartWriteBatch() => inner.StartWriteBatch();
        public IEnumerable<T> ColumnKeys => inner.ColumnKeys;
        public IColumnDbSnapshot<T> CreateSnapshot() => inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void SyncWal() => inner.SyncWal();
        public void Dispose() => inner.Dispose();
    }

    private sealed class ForwardOnlyDb(IDb inner) : IDb, ISortedKeyValueStore
    {
        private ISortedKeyValueStore Sorted => (ISortedKeyValueStore)inner;
        public byte[]? FirstKey => Sorted.FirstKey;
        public byte[]? LastKey => Sorted.LastKey;
        public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None) =>
            new ForwardOnlyView(Sorted.GetViewBetween(firstKeyInclusive, lastKeyExclusive, flags));
        public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.Get(key, flags);
        public void Set(scoped ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => inner.Set(key, value, flags);
        public string Name => inner.Name;
        public IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false) => inner.GetAll(ordered);
        public IEnumerable<byte[]> GetAllKeys(bool ordered = false) => inner.GetAllKeys(ordered);
        public IEnumerable<byte[]> GetAllValues(bool ordered = false) => inner.GetAllValues(ordered);
        public IWriteBatch StartWriteBatch() => inner.StartWriteBatch();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void Dispose() { }
    }

    private sealed class ForwardOnlyView(ISortedView inner) : ISortedView
    {
        public bool StartBefore(ReadOnlySpan<byte> value) => inner.StartBefore(value);
        public bool MoveNext() => inner.MoveNext();
        public ReadOnlySpan<byte> CurrentKey => inner.CurrentKey;
        public ReadOnlySpan<byte> CurrentValue => inner.CurrentValue;
        public void Dispose() => inner.Dispose();
    }

    private sealed class ObservedDb(IDb inner, bool disposeInner = false) : IDb
    {
        private int _leases;
        public int Leases => Volatile.Read(ref _leases);
        public Action? BeforeSpan { get; set; }
        public Action? BeforeGet { get; set; }
        public Action<byte[]>? OnSpanKey { get; set; }
        public Span<byte> GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            Span<byte> value = inner.GetSpan(key, flags);
            Interlocked.Increment(ref _leases);
            try { OnSpanKey?.Invoke(key.ToArray()); BeforeSpan?.Invoke(); return value; }
            catch { ((IReadOnlyKeyValueStore)this).DangerousReleaseMemory(value); throw; }
        }
        void IReadOnlyKeyValueStore.DangerousReleaseMemory(in ReadOnlySpan<byte> value)
        {
            try { inner.DangerousReleaseMemory(value); }
            finally { Interlocked.Decrement(ref _leases); }
        }
        public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            BeforeGet?.Invoke();
            return inner.Get(key, flags);
        }
        public void Set(scoped ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => inner.Set(key, value, flags);
        public string Name => inner.Name;
        public IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false) => inner.GetAll(ordered);
        public IEnumerable<byte[]> GetAllKeys(bool ordered = false) => inner.GetAllKeys(ordered);
        public IEnumerable<byte[]> GetAllValues(bool ordered = false) => inner.GetAllValues(ordered);
        public IWriteBatch StartWriteBatch() => inner.StartWriteBatch();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void Dispose() { if (disposeInner) inner.Dispose(); }
    }

    private sealed class ControlledColumns(IColumnsDb<LogIndexColumns> inner) : IColumnsDb<LogIndexColumns>
    {
        public ObservedDb Meta { get; } = new(inner.GetColumnDb(LogIndexColumns.Meta));
        public Action? BeforeSync { get; set; }
        public bool FailHintWrite { get; set; }
        public IDb GetColumnDb(LogIndexColumns key) => key == LogIndexColumns.Meta ? Meta : inner.GetColumnDb(key);
        public IColumnsWriteBatch<LogIndexColumns> StartWriteBatch() => new ControlledBatch(inner.StartWriteBatch(), () => FailHintWrite);
        public IEnumerable<LogIndexColumns> ColumnKeys => inner.ColumnKeys;
        public IColumnDbSnapshot<LogIndexColumns> CreateSnapshot() => inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void SyncWal() { BeforeSync?.Invoke(); inner.SyncWal(); }
        public void Dispose() => inner.Dispose();
    }

    private sealed class ControlledBatch(IColumnsWriteBatch<LogIndexColumns> inner, Func<bool> failHint) : IColumnsWriteBatch<LogIndexColumns>
    {
        public IWriteBatch GetColumnBatch(LogIndexColumns key) => key == LogIndexColumns.Meta
            ? new HintBatch(inner.GetColumnBatch(key), failHint) : inner.GetColumnBatch(key);
        public void Clear() => inner.Clear();
        public void Dispose() => inner.Dispose();
    }

    private sealed class HintBatch(IWriteBatch inner, Func<bool> failHint) : IWriteBatch
    {
        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (failHint() && key.SequenceEqual(TracePositionSidecar.ProgressKey)) throw new IOException("Injected hint staging failure");
            inner.Set(key, value, flags);
        }
        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.Merge(key, value, flags);
        public void Clear() => inner.Clear();
        public void Dispose() => inner.Dispose();
    }

    private sealed class IndexEnvironment : IDbFactory, IDisposable
    {
        private readonly TempPath _path = TempPath.GetTempDirectory();
        private readonly HyperClockCacheWrapper _cache = new(4_000_000);
        private readonly RocksDbFactory _factory;
        private readonly bool _reverseViews;
        private readonly bool _observe;
        public ControlledColumns? Controlled { get; private set; }
        public string Path => _path.Path;
        public IColumnsDb<LogIndexColumns>? Database { get; private set; }
        public DbSettings? Settings { get; private set; }
        public IndexEnvironment(bool reverseViews = true, bool observe = false)
        {
            _reverseViews = reverseViews;
            _observe = observe;
            DbConfig config = new();
            RocksDbConfigFactory rocksConfig = new(config, new PruningConfig(), new TestHardwareInfo(0), LimboLogs.Instance);
            _factory = new(rocksConfig, config, _cache, new RealFileSystem(), LimboLogs.Instance, _path.Path);
        }
        public IDb CreateDb(DbSettings settings) => _factory.CreateDb(settings);
        public IColumnsDb<T> CreateColumnsDb<T>(DbSettings settings) where T : struct, Enum
        {
            Settings = settings;
            IColumnsDb<T> db = _factory.CreateColumnsDb<T>(settings);
            if (_observe)
            {
                Controlled = new((IColumnsDb<LogIndexColumns>)(object)db);
                db = (IColumnsDb<T>)(object)Controlled;
            }
            if (!_reverseViews) db = new ForwardOnlyColumns<T>(db);
            Database = (IColumnsDb<LogIndexColumns>)(object)db;
            return db;
        }
        public void Dispose()
        {
            _cache.Dispose();
            _path.Dispose();
        }
    }
}
