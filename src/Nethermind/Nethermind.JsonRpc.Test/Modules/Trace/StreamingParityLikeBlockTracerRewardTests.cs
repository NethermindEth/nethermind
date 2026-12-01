// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.JsonRpc.Modules.Trace;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules.Trace;

/// <summary>
/// Reward placeholders open the replay envelope in <see cref="StreamingParityLikeBlockTracer.OnStart"/> and
/// finish it from <see cref="StreamingParityLikeBlockTracer.ReportReward"/>. With <c>all</c>, that slot must
/// still receive a <c>vmTrace</c> value or the response is not JSON.
/// </summary>
public class StreamingParityLikeBlockTracerRewardTests
{
    [TestCase(ParityTraceTypes.All)]
    [TestCase(ParityTraceTypes.Trace | ParityTraceTypes.Rewards)]
    public void Replay_block_reward_emits_valid_json_with_vmTrace_null(ParityTraceTypes types)
    {
        ArrayBufferWriter<byte> sink = new();
        using Utf8JsonWriter writer = new(sink);
        using StreamingParityLikeBlockTracer tracer = new(
            types, ParityTraceStreamMode.Replay, includeTxHash: true, writer, pipeWriter: null, CancellationToken.None);

        IBlockTracer blockTracer = tracer;
        Block block = Build.A.Block.WithBeneficiary(TestItem.AddressE).TestObject;
        blockTracer.StartNewBlockTrace(block);
        using (ITxTracer txTracer = blockTracer.StartNewTxTrace(null))
        {
            // Reward application only mutates balances; no EVM ops run.
        }
        blockTracer.EndTxTrace();
        blockTracer.ReportReward(TestItem.AddressE, "block", 2.Ether);
        blockTracer.EndBlockTrace();
        writer.Flush();

        string json = Encoding.UTF8.GetString(sink.WrittenSpan);
        using JsonDocument document = JsonDocument.Parse(json);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.GetProperty("vmTrace").ValueKind, Is.EqualTo(JsonValueKind.Null), json);
            Assert.That(document.RootElement.GetProperty("trace")[0].GetProperty("type").GetString(), Is.EqualTo("reward"), json);
            Assert.That(document.RootElement.GetProperty("trace")[0].GetProperty("action").GetProperty("rewardType").GetString(), Is.EqualTo("block"), json);
        }
    }

    [Test]
    public void Replay_filtered_transaction_with_rewards_attaches_reward_action([Values] bool hasOmmer)
    {
        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        ArrayBufferWriter<byte> sink = new();
        using Utf8JsonWriter writer = new(sink);
        using StreamingParityLikeBlockTracer tracer = new(
            tx.Hash!, ParityTraceTypes.Trace | ParityTraceTypes.Rewards, ParityTraceStreamMode.Replay, includeTxHash: true,
            writer, pipeWriter: null, CancellationToken.None);

        IBlockTracer blockTracer = tracer;
        Block block = Build.A.Block.WithTransactions(tx).WithBeneficiary(TestItem.AddressE).TestObject;
        blockTracer.StartNewBlockTrace(block);

        // Nested call so ReportReward must return the prior action tree before attaching the reward.
        using (ITxTracer txTracer = blockTracer.StartNewTxTrace(tx))
        {
            txTracer.ReportAction(21000, 0, TestItem.AddressA, TestItem.AddressC, default, ExecutionType.CALL);
            txTracer.ReportAction(10000, 0, TestItem.AddressC, TestItem.AddressD, default, ExecutionType.CALL);
            txTracer.ReportActionEnd(9000, default);
            txTracer.ReportActionEnd(20000, default);
        }
        blockTracer.EndTxTrace();

        // Filtered replays skip the null reward shell; ReportReward mutates the held tx trace.
        blockTracer.ReportReward(TestItem.AddressE, "block", 2.Ether);
        if (hasOmmer)
            blockTracer.ReportReward(TestItem.AddressB, "uncle", 1.Ether);
        blockTracer.EndBlockTrace();
        writer.Flush();

        string json = Encoding.UTF8.GetString(sink.WrittenSpan);
        using JsonDocument document = JsonDocument.Parse(json);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.GetProperty("vmTrace").ValueKind, Is.EqualTo(JsonValueKind.Null), json);
            Assert.That(document.RootElement.GetProperty("trace")[0].GetProperty("type").GetString(), Is.EqualTo("reward"), json);
            JsonElement reward = document.RootElement.GetProperty("trace")[0].GetProperty("action");
            Assert.That(reward.GetProperty("rewardType").GetString(), Is.EqualTo(hasOmmer ? "uncle" : "block"), json);
            Assert.That(reward.GetProperty("author").GetString(), Is.EqualTo((hasOmmer ? TestItem.AddressB : TestItem.AddressE).ToString()), json);
            Assert.That(document.RootElement.GetProperty("transactionHash").GetString(), Is.EqualTo(tx.Hash!.ToString()), json);
        }
    }

    [Test]
    public void Replay_block_emits_miner_then_ommer_reward_envelopes()
    {
        ArrayBufferWriter<byte> sink = new();
        using Utf8JsonWriter writer = new(sink);
        using StreamingParityLikeBlockTracer tracer = new(
            ParityTraceTypes.Trace | ParityTraceTypes.Rewards, ParityTraceStreamMode.Replay, includeTxHash: true,
            writer, pipeWriter: null, CancellationToken.None);

        IBlockTracer blockTracer = tracer;
        Block block = Build.A.Block.WithBeneficiary(TestItem.AddressE).TestObject;
        writer.WriteStartArray();
        blockTracer.StartNewBlockTrace(block);

        using (ITxTracer _ = blockTracer.StartNewTxTrace(null)) { }
        blockTracer.EndTxTrace();
        blockTracer.ReportReward(TestItem.AddressE, "block", 2.Ether);

        // Next reward shell must flush the miner envelope before opening the ommer one.
        using (ITxTracer _ = blockTracer.StartNewTxTrace(null)) { }
        blockTracer.EndTxTrace();
        blockTracer.ReportReward(TestItem.AddressB, "uncle", 1.Ether);
        blockTracer.EndBlockTrace();
        writer.WriteEndArray();
        writer.Flush();

        string json = Encoding.UTF8.GetString(sink.WrittenSpan);
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.That(document.RootElement.GetArrayLength(), Is.EqualTo(2), json);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement[0].GetProperty("trace")[0].GetProperty("action").GetProperty("rewardType").GetString(), Is.EqualTo("block"), json);
            Assert.That(document.RootElement[1].GetProperty("trace")[0].GetProperty("action").GetProperty("rewardType").GetString(), Is.EqualTo("uncle"), json);
        }
    }
}
