// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Specs.ChainSpecStyle;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

[TestFixture]
public class ExecutionPayloadV4Tests
{
    [Test]
    public void Local_access_list_commitment_requires_exact_wire_bytes_and_sufficient_gas([Values] bool match, [Values] bool enoughGas)
    {
        ReadOnlyBlockAccessList local = Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithStorageReads(1).TestObject).TestObject;
        byte[] encoded = BlockAccessListDecoder.EncodeToBytes(local);
        Hash256 hash = Keccak.Compute(encoded);
        PayloadBlockAccessList commitment = new(encoded, hash, local.ItemCount);
        Assert.That(ExecutionPayloadV4.TryDecodeBlockAccessList(encoded, out ReadOnlyBlockAccessList? prepared, out _), Is.True);
        commitment.TryClaimPreparation();
        commitment.Publish(prepared!);
        byte[] wire = (byte[])encoded.Clone();
        // The response buffer can be modified after the producer captures its commitment.
        hash.Bytes[0] ^= 1;
        BlockAccessListDecoder.EncodeToBytes(Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressB).WithStorageReads(1).TestObject).TestObject).CopyTo(encoded, 0);
        if (!match) wire = encoded;
        ExecutionPayloadV4 payload = new() { BlockAccessList = wire, PreparedAccessList = commitment };

        int transactionWorkStarts = 0;
        bool valid = payload.TryDecodeBlockAccessList(enoughGas ? 2UL : 1UL,
            out ReadOnlyBlockAccessList? decoded, out string? error, out bool overLimit, () => transactionWorkStarts++);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(valid, Is.EqualTo(enoughGas), error);
        Assert.That(overLimit, Is.EqualTo(!enoughGas));
        Assert.That(transactionWorkStarts, Is.EqualTo(enoughGas ? 1 : 0));
        Assert.That(commitment.TakeDecoded(), match && enoughGas ? Is.Null : Is.SameAs(prepared));
        // A background decode that finishes after the list was taken must not keep a copy alive.
        commitment.Publish(prepared!);
        Assert.That(commitment.IsDecoded, Is.False);
        Assert.That(commitment.TryClaimPreparation(), Is.False);
        if (!valid) return;
        Assert.That(decoded, match ? Is.SameAs(prepared) : Is.Not.SameAs(prepared));
        Assert.That(decoded!.WireHash, Is.EqualTo(Keccak.Compute(wire)));
    }

    [Test]
    public void TryDecodeBlockAccessList_propagates_a_missing_decoder_buffer() =>
        Assert.Throws<ArgumentNullException>(() => ExecutionPayloadV4.TryDecodeBlockAccessList(null!, out _, out _));

    [TestCaseSource(nameof(MalformedBlockAccessLists))]
    public void TryGetBlock_returns_decoding_error_for_malformed_block_access_list(byte[] blockAccessList)
    {
        ExecutionPayloadV4 payload = new()
        {
            BlockAccessList = blockAccessList,
            SlotNumber = 0,
            BlockNumber = 1,
            GasLimit = 30_000_000,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
        };

        Result<Block> result = payload.TryGetBlock();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data, Is.Null);
            Assert.That(result.Error, Does.StartWith("Error decoding block access list:"));
        }
        Assert.That(result.Error, Does.Not.Contain(Environment.NewLine));
    }

    [Test]
    public void Matching_local_bytes_still_require_canonical_encoding()
    {
        byte[] malformed = [0xc1, 0xc0];
        ExecutionPayloadV4 payload = new()
        {
            BlockAccessList = malformed,
            PreparedAccessList = new(malformed, Keccak.Compute(malformed), 1)
        };

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(payload.TryDecodeBlockAccessList(1, out _, out string? error, out bool overLimit), Is.False);
        Assert.That(error, Does.StartWith("Error decoding block access list:"));
        Assert.That(overLimit, Is.False);
    }

    [Test]
    public void TryGetBlock_validates_order_and_hash_across_large_bal_chunks([Values] SwappedAccounts swapped, [Values] bool grouped, [Values(24, 96)] int count)
    {
        ReadOnlyAccountChanges[] accounts = new ReadOnlyAccountChanges[count];
        for (int i = 0; i < accounts.Length; i++)
        {
            accounts[i] = new(new Address(i.ToString("x40")), [], [], [], [], [new CodeChange(1, new byte[1024])]);
        }
        // A swap in the middle keeps both halves sorted, so only the check across the chunk boundary can reject the list.
        int swapAt = swapped switch { SwappedAccounts.Middle => count / 2, SwappedAccounts.Last => count - 1, _ => 0 };
        if (swapAt > 0) (accounts[swapAt - 1], accounts[swapAt]) = (accounts[swapAt], accounts[swapAt - 1]);
        bool ordered = swapAt == 0;
        ReadOnlyBlockAccessList original = new(accounts, accounts.Length);
        byte[] encoded = BlockAccessListDecoder.EncodeToBytes(original);
        using ParallelUnbalancedWork.WorkerScope? scope = grouped ? new ParallelUnbalancedWork.WorkerGroup(2).Enter() : null;
        bool decoded = ExecutionPayloadV4.TryDecodeBlockAccessList(encoded, out ReadOnlyBlockAccessList? result, out string? error);
        Assert.That(decoded, Is.EqualTo(ordered), error);
        if (ordered)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(original));
                Assert.That(result!.WireHash, Is.EqualTo(Keccak.Compute(encoded)));
            }
        }
    }

    public enum SwappedAccounts { None, Middle, Last }

    [Test]
    [NonParallelizable]
    public void Payload_uses_the_registered_bal_decoder([Values(32, 65536)] int codeLength)
    {
        using ParallelUnbalancedWork.WorkerScope workers = new ParallelUnbalancedWork.WorkerGroup(2).Enter();
        ReadOnlyAccountChanges account = new(TestItem.AddressA, [], [], [], [], [new CodeChange(1, new byte[codeLength])]);
        byte[] encoded = BlockAccessListDecoder.EncodeToBytes(new ReadOnlyBlockAccessList([account], 1));
        RlpDecoderKey key = new(typeof(ReadOnlyBlockAccessList));
        IRlpDecoder<ReadOnlyBlockAccessList> original = Rlp.GetDecoder<ReadOnlyBlockAccessList>()!;
        RecordingBalDecoder recording = new();
        try
        {
            Rlp.RegisterDecoder(key, recording);
            bool decoded = ExecutionPayloadV4.TryDecodeBlockAccessList(encoded, out _, out string? error);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded, Is.True, error);
                Assert.That(recording.Calls, Is.EqualTo(1));
            }
        }
        finally
        {
            Rlp.RegisterDecoder(key, original);
        }
    }

    private sealed class RecordingBalDecoder : BlockAccessListDecoder
    {
        public int Calls { get; private set; }

        protected override ReadOnlyBlockAccessList DecodeInternal(ref RlpReader reader, RlpBehaviors rlpBehaviors)
        {
            Calls++;
            return base.DecodeInternal(ref reader, rlpBehaviors);
        }
    }

    [TestCase(5UL, false)]
    [TestCase(6UL, true)]
    public void TryDecodeBlockAccessList_checks_the_item_limit_before_decoding(ulong itemLimit, bool decoded)
    {
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithStorageReads(0, 1, 2).TestObject,
                Build.An.AccountChanges.WithAddress(TestItem.AddressB).WithStorageReads(0).TestObject)
            .TestObject;
        ExecutionPayloadV4 payload = new() { BlockAccessList = BlockAccessListDecoder.EncodeToBytes(bal) };

        bool valid = payload.TryDecodeBlockAccessList(itemLimit, out _, out string? error, out bool overLimit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.EqualTo(decoded));
            Assert.That(overLimit, Is.EqualTo(!decoded));
            if (!decoded) Assert.That(error, Does.StartWith("BlockAccessListGasLimitExceeded"));
        }
    }

    [Test]
    public void TryGetBlock_allows_the_eip8483_system_items_on_top_of_the_gas_limit_items()
    {
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithStorageReads(0, 1, 2).TestObject,
                Build.An.AccountChanges.WithAddress(TestItem.AddressB).WithStorageReads(0).TestObject)
            .TestObject;
        ExecutionPayloadV4 payload = new()
        {
            BlockAccessList = BlockAccessListDecoder.EncodeToBytes(bal),
            SlotNumber = 0,
            BlockNumber = 1,
            GasLimit = Eip7928Constants.ItemCost,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
        };

        Result<Block> result = payload.TryGetBlock();

        Assert.That(result.IsError, Is.False, result.Error);
    }

    [Test]
    public void TryGetBlock_keeps_a_deferred_block_access_list_encoded()
    {
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithStorageReads(0, 1, 2).TestObject)
            .TestObject;
        byte[] encoded = BlockAccessListDecoder.EncodeToBytes(bal);
        ExecutionPayloadV4 payload = new()
        {
            BlockAccessList = encoded,
            SlotNumber = 0,
            BlockNumber = 1,
            GasLimit = 30_000_000,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
        };

        bool deferred = payload.TryDeferBlockAccessListDecode(Eip7928Constants.MaxItems(payload.GasLimit, systemItemAllowance: false), out string? error);
        Block block = payload.TryGetBlock().Data!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deferred, Is.True, error);
            Assert.That(block.BlockAccessList, Is.Null);
            Assert.That(block.EncodedBlockAccessList, Is.SameAs(encoded));
            Assert.That(block.Header.BlockAccessListHash, Is.EqualTo(Keccak.Compute(encoded)));
        }
    }

    [Test]
    public void TryDeferBlockAccessListDecode_checks_the_item_limit()
    {
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithStorageReads(0, 1, 2).TestObject)
            .TestObject;
        ExecutionPayloadV4 payload = new()
        {
            BlockAccessList = BlockAccessListDecoder.EncodeToBytes(bal),
            GasLimit = 3 * Eip7928Constants.ItemCost,
        };

        bool deferred = payload.TryDeferBlockAccessListDecode(Eip7928Constants.MaxItems(payload.GasLimit, systemItemAllowance: false), out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deferred, Is.False);
            Assert.That(error, Does.StartWith("BlockAccessListGasLimitExceeded"));
        }
    }

    [Test]
    public void TryDecodeBlockAccessList_checks_the_item_limit_of_a_cached_block_access_list()
    {
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithStorageReads(0, 1, 2).TestObject,
                Build.An.AccountChanges.WithAddress(TestItem.AddressB).WithStorageReads(0).TestObject)
            .TestObject;
        ExecutionPayloadV4 payload = new() { BlockAccessList = BlockAccessListDecoder.EncodeToBytes(bal) };

        bool withinLimit = payload.TryDecodeBlockAccessList(6, out _, out _, out _);
        bool overLimit = payload.TryDecodeBlockAccessList(5, out _, out string? error, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withinLimit, Is.True);
            Assert.That(overLimit, Is.False);
            Assert.That(error, Does.StartWith("BlockAccessListGasLimitExceeded"));
        }
    }

    [Test]
    public void TryGetBlock_reuses_cached_block_access_list_for_wire_hash()
    {
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithStorageReads(0, 1, 2).TestObject,
                Build.An.AccountChanges.WithAddress(TestItem.AddressB).WithStorageReads(0).TestObject)
            .TestObject;
        byte[] encoded = BlockAccessListDecoder.EncodeToBytes(bal);

        ExecutionPayloadV4 payload = new()
        {
            BlockAccessList = encoded,
            SlotNumber = 0,
            BlockNumber = 1,
            GasLimit = 30_000_000,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
        };

        Result<Block> result = payload.TryGetBlock();
        Result<Block> cachedResult = payload.TryGetBlock();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data, Is.Not.Null);
            Assert.That(cachedResult.Data, Is.Not.Null);
        }
        Block block = result.Data!;
        Assert.That(cachedResult.Data!.BlockAccessList, Is.SameAs(block.BlockAccessList));
        Hash256 expected = new(ValueKeccak.Compute(encoded).Bytes);
        Assert.That(block.Header.BlockAccessListHash, Is.EqualTo(expected));
        Assert.That(block.Header.BlockAccessListHash, Is.EqualTo(block.BlockAccessList!.WireHash));
    }

    // Two devnet fixture lines both call their Amsterdam successor Bogota while meaning different
    // things by it, so the label a genesis carries has to decide which newPayload version the node
    // accepts: inclusion lists move it to V6, frame transactions leave it on Amsterdam's V5.
    [TestCase("bogotaTime", EngineApiVersions.NewPayload.V6)]
    [TestCase("eip8141PrototypeTime", EngineApiVersions.NewPayload.V5)]
    public void ValidateForkOnNewPayload_accepts_the_version_the_genesis_fork_label_selects(string label, int accepted)
    {
        string genesis = $$"""
            {
              "config": {
                "chainId": 1, "homesteadBlock": 0, "eip150Block": 0, "eip155Block": 0, "eip158Block": 0, "byzantiumBlock": 0,
                "constantinopleBlock": 0, "petersburgBlock": 0, "istanbulBlock": 0, "berlinBlock": 0, "londonBlock": 0,
                "shanghaiTime": 0, "amsterdamTime": 15, "{{label}}": 15
              },
              "difficulty": "0x1",
              "gasLimit": "0x8000000",
              "alloc": {}
            }
            """;
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(genesis));
        ChainSpec chainSpec = new GethGenesisLoader(new EthereumJsonSerializer()).Load(stream);
        ChainSpecBasedSpecProvider specProvider = new(chainSpec);

        ExecutionPayloadV4 payload = new()
        {
            BlockAccessList = [],
            SlotNumber = 0,
            BlockNumber = 1,
            Timestamp = 15,
            GasLimit = 30_000_000,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.ValidateForkOnNewPayload(specProvider, EngineApiVersions.NewPayload.V5),
                Is.EqualTo(accepted == EngineApiVersions.NewPayload.V5));
            Assert.That(payload.ValidateForkOnNewPayload(specProvider, EngineApiVersions.NewPayload.V6),
                Is.EqualTo(accepted == EngineApiVersions.NewPayload.V6));
        }
    }

    [TestCase(typeof(ExecutionPayloadV4), null, null)]
    [TestCase(typeof(ExecutionPayloadV4), "withdrawals", "withdrawals")]
    [TestCase(typeof(ExecutionPayloadV4), "blobGasUsed", "blobGasUsed")]
    [TestCase(typeof(ExecutionPayloadV4), "blockAccessList", "blockAccessList")]
    [TestCase(typeof(ExecutionPayloadV4), "slotNumber", "slotNumber")]
    [TestCase(typeof(ExecutionPayloadV3), "excessBlobGas", "excessBlobGas")]
    [TestCase(typeof(ExecutionPayloadV3), "blockAccessList", null)]
    [TestCase(typeof(ExecutionPayloadV3), "slotNumber", null)]
    public void Deserialization_tracks_the_required_fields_of_the_payload_version(Type payloadType, string? omittedField, string? expectedUnboundField)
    {
        ExecutionPayloadV4 complete = new() { Withdrawals = [], BlobGasUsed = 0, ExcessBlobGas = 0, BlockAccessList = [0xc0], SlotNumber = 1 };
        JsonObject json = JsonSerializer.SerializeToNode(complete, EthereumJsonSerializer.JsonOptions)!.AsObject();
        if (omittedField is not null) json.Remove(omittedField);

        ExecutionPayload payload = (ExecutionPayload)json.Deserialize(payloadType, EthereumJsonSerializer.JsonOptions)!;

        Assert.That(payload.HasUnboundField ? payload.UnboundFieldName : null, Is.EqualTo(expectedUnboundField));
    }

    private static IEnumerable<TestCaseData> MalformedBlockAccessLists()
    {
        yield return new TestCaseData(Array.Empty<byte>())
            .SetName("Empty_bytes");
        yield return new TestCaseData(new byte[] { 0xc1, 0xc0 })
            .SetName("Wrapped_empty_list");
        yield return new TestCaseData(new byte[] { 0xc0, 0xc0 })
            .SetName("Trailing_list");
    }
}
