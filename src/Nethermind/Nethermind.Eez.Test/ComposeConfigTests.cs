// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Compose;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class ComposeConfigTests
{
    private static readonly ComposeConfig Ours = new(1, 2, Hash(3), Address(4), Address(5), 6, 7, Hash(8), 9, Core.Address.Zero);

    [Test]
    public void Digest_hashes_the_genesis_hash_and_the_sorted_fork_lines_as_reth_reads_them()
    {
        using JsonDocument config = JsonDocument.Parse("""
            {
              "chainId": 1337, "homesteadBlock": 0, "eip150Block": 0, "eip155Block": "0x0", "byzantiumBlock": 0, "londonBlock": 0,
              "terminalTotalDifficulty": 0, "shanghaiTime": 0, "cancunTime": "0x10", "pragueTime": 1700000000, "osakaTime": null
            }
            """);
        string lines = "Byzantium: block 0\nCancun: timestamp 16\nFrontier: block 0\nHomestead: block 0\nLondon: block 0\n" +
            "Paris: total difficulty 0 from block 0, fork block None\nPrague: timestamp 1700000000\nShanghai: timestamp 0\n" +
            "SpuriousDragon: block 0\nTangerine: block 0\n";
        byte[] preimage = [.. Hash(1).Bytes, .. Encoding.UTF8.GetBytes(lines)];
        Assert.That(ComposeConfig.Digest(Hash(1), config.RootElement), Is.EqualTo(Keccak.Compute(preimage)));
    }

    [Test]
    public void Digest_covers_every_scheduled_fork_and_the_merge_netsplit()
    {
        static Hash256 Digest(string config)
        {
            using JsonDocument document = JsonDocument.Parse(config);
            return ComposeConfig.Digest(Hash(1), document.RootElement);
        }

        Hash256 ours = Digest("""{ "terminalTotalDifficulty": 0, "pragueTime": 10, "osakaTime": 20 }""");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Digest("""{ "osakaTime": 20, "pragueTime": 10, "terminalTotalDifficulty": 0 }"""), Is.EqualTo(ours), "the order of the keys");
            Assert.That(Digest("""{ "terminalTotalDifficulty": 0, "pragueTime": 10, "osakaTime": 21 }"""), Is.Not.EqualTo(ours), "a later fork");
            Assert.That(Digest("""{ "terminalTotalDifficulty": 0, "pragueTime": 10 }"""), Is.Not.EqualTo(ours), "an unscheduled fork");
            Assert.That(Digest("""{ "terminalTotalDifficulty": 0, "mergeNetsplitBlock": 0, "pragueTime": 10, "osakaTime": 20 }"""), Is.Not.EqualTo(ours),
                "reth names the netsplit block of Paris");
        }
    }

    [Test]
    public void Load_reads_the_fee_collector_and_rejects_a_genesis_without_config()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{ "config": { "chainId": 1, "feeCollector": "0x00000000000000000000000000000000000000fe" } }""");
            ComposeConfig config = ComposeConfig.Load(path, 1, 2, Hash(3), Address(4), Address(5), 12_000, 2_000);
            Assert.That(config.FeeCollector, Is.EqualTo(Address(0xfe, last: true)));

            File.WriteAllText(path, """{ "alloc": {} }""");
            Assert.That(() => ComposeConfig.Load(path, 1, 2, Hash(3), Address(4), Address(5), 12_000, 2_000), Throws.InstanceOf<InvalidDataException>());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void Each_field_mismatches_by_its_own_name_and_a_missing_fee_collector_is_none()
    {
        static IReadOnlyList<string> Mismatches(ComposeConfig theirs) => Ours.Mismatches(ComposeConfig.FromRequest(theirs.ToRequest(new byte[32], "a")));

        (string Field, ComposeConfig Theirs)[] rows =
        [
            ("rollup_id", Ours with { RollupId = 11 }),
            ("l2_chain_id", Ours with { L2ChainId = 12 }),
            ("genesis_hash", Ours with { GenesisHash = Keccak.Zero }),
            ("registry", Ours with { Registry = Core.Address.Zero }),
            ("eezl2", Ours with { Eezl2 = Core.Address.Zero }),
            ("l1_block_time_ms", Ours with { L1BlockTimeMs = 16 }),
            ("l2_block_time_ms", Ours with { L2BlockTimeMs = 17 }),
            ("chain_spec_digest", Ours with { ChainSpecDigest = Keccak.Zero }),
            ("block_rules_version", Ours with { BlockRulesVersion = 19 }),
            ("fee_collector", Ours with { FeeCollector = Address(10) }),
            ("fee_collector", Ours with { FeeCollector = null }),
        ];
        Assert.That(Mismatches(Ours), Is.Empty);
        using (Assert.EnterMultipleScope())
        {
            foreach ((string field, ComposeConfig theirs) in rows)
                Assert.That(Mismatches(theirs).Select(static m => m.Split(':')[0]), Is.EqualTo(new[] { field }), field);
        }

        Assert.That(ComposeConfig.Refused(Mismatches(Ours with { FeeCollector = null })).Status.Detail,
            Is.EqualTo($"config mismatch: fee_collector: composer has none, sequencer has {Core.Address.Zero}"));
    }

    [Test]
    public void Another_version_is_refused_before_its_fields_are_read_and_an_absent_field_is_malformed()
    {
        RpcException version = Assert.Throws<RpcException>(() => ComposeConfig.FromRequest(new SubscribeRequest { Version = ComposeConfig.Version + 1 }))!;
        SubscribeRequest missing = Ours.ToRequest(new byte[32], "a");
        missing.ClearL2ChainId();
        RpcException malformed = Assert.Throws<RpcException>(() => ComposeConfig.FromRequest(missing))!;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(version.StatusCode, Is.EqualTo(StatusCode.FailedPrecondition));
        Assert.That(version.Status.Detail, Does.Contain($"composer has {ComposeConfig.Version + 1}, sequencer has {ComposeConfig.Version}"));
        Assert.That(malformed.StatusCode, Is.EqualTo(StatusCode.InvalidArgument));
        Assert.That(malformed.Status.Detail, Does.Contain("l2_chain_id"));
    }

    [Test]
    public void Ticket_round_trips_and_rejects_a_parent_without_a_child()
    {
        ComposeTicket ticket = new(Google.Protobuf.ByteString.CopyFrom(new byte[16]), 7, ComposeTicketKind.Future, 41, Hash(9), 1_700_000_002);
        (ComposeTicket read, ulong timeLeft) = ComposeTicket.FromWire(ticket.SequencerInstance, ticket.ToWire(300));
        Ticket last = ticket.ToWire(300);
        last.Parent.Number = ulong.MaxValue;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(read, Is.EqualTo(ticket));
        Assert.That(timeLeft, Is.EqualTo(300));
        Assert.That(() => ComposeTicket.FromWire(ticket.SequencerInstance, last), Throws.InstanceOf<RpcException>());
    }

    private static Hash256 Hash(byte value) => new(Enumerable.Repeat(value, Hash256.Size).ToArray());

    private static Address Address(byte value, bool last = false)
    {
        byte[] bytes = last ? new byte[Core.Address.Size] : Enumerable.Repeat(value, Core.Address.Size).ToArray();
        if (last) bytes[^1] = value;
        return new Address(bytes);
    }
}
