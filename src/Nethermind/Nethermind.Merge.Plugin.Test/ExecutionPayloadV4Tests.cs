// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text;
using System;
using NUnit.Framework;
using Nethermind.Consensus.Producers;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Core;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Specs;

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
        byte[] wire = (byte[])encoded.Clone();
        // The response buffer can be modified after the producer captures its commitment.
        hash.Bytes[0] ^= 1;
        BlockAccessListDecoder.EncodeToBytes(Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressB).WithStorageReads(1).TestObject).TestObject).CopyTo(encoded, 0);
        if (!match) wire = encoded;
        ExecutionPayloadV4 payload = new() { BlockAccessList = wire, PreparedAccessList = commitment };

        int transactionWorkStarts = 0;
        bool valid = payload.TryDecodeBlockAccessList(enoughGas ? 2 * Eip7928Constants.ItemCost : Eip7928Constants.ItemCost,
            out ReadOnlyBlockAccessList? decoded, out string? error, out bool overLimit, () => transactionWorkStarts++);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(valid, Is.EqualTo(enoughGas), error);
        Assert.That(overLimit, Is.EqualTo(!enoughGas));
        Assert.That(transactionWorkStarts, Is.EqualTo(enoughGas ? 1 : 0));
        if (!valid) return;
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
        Assert.That(payload.TryDecodeBlockAccessList(Eip7928Constants.ItemCost, out _, out string? error, out bool overLimit), Is.False);
        Assert.That(error, Does.StartWith("Error decoding block access list:"));
        Assert.That(overLimit, Is.False);
    }

    [Test]
    public void TryGetBlock_validates_order_and_hash_across_large_bal_chunks([Values] bool ordered, [Values] bool grouped)
    {
        ReadOnlyAccountChanges[] accounts = new ReadOnlyAccountChanges[96];
        for (int i = 0; i < accounts.Length; i++)
        {
            accounts[i] = new(new Address(i.ToString("x40")), [], [], [], [], [new CodeChange(1, new byte[1024])]);
        }
        if (!ordered) (accounts[^2], accounts[^1]) = (accounts[^1], accounts[^2]);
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
    public void TryGetBlock_checks_the_block_access_list_item_limit_before_decoding(ulong itemLimit, bool decoded)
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
            GasLimit = itemLimit * Eip7928Constants.ItemCost,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
        };

        Result<Block> result = payload.TryGetBlock();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsError, Is.EqualTo(!decoded));
            if (!decoded) Assert.That(result.Error, Does.StartWith("BlockAccessListGasLimitExceeded"));
        }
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

        bool deferred = payload.TryDeferBlockAccessListDecode(out string? error);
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

        bool deferred = payload.TryDeferBlockAccessListDecode(out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deferred, Is.False);
            Assert.That(error, Does.StartWith("BlockAccessListGasLimitExceeded"));
        }
    }

    [Test]
    public void TryGetBlock_checks_the_item_limit_of_a_cached_block_access_list()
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
            GasLimit = 6 * Eip7928Constants.ItemCost,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
        };

        Result<Block> withinLimit = payload.TryGetBlock();
        payload.GasLimit = 5 * Eip7928Constants.ItemCost;
        Result<Block> overLimit = payload.TryGetBlock();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withinLimit.IsError, Is.False);
            Assert.That(overLimit.Error, Does.StartWith("BlockAccessListGasLimitExceeded"));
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
    // accepts: inclusion lists move it to V6, EIP-8288 dependency proofs to V7 and ExecutionPayloadV5.
    // ExecutionPayloadV5 extends Amsterdam's payload, so EIP-8288 without Amsterdam takes no version at all.
    [TestCase("bogotaTime", EngineApiVersions.NewPayload.V6, true)]
    [TestCase("eip8141PrototypeTime", EngineApiVersions.NewPayload.V5, true)]
    [TestCase("eip8288PrototypeTime", EngineApiVersions.NewPayload.V7, true)]
    [TestCase("eip8288PrototypeTime", 0, false)]
    public void ValidateForkOnNewPayload_accepts_the_version_the_genesis_fork_label_selects(string label, int accepted, bool amsterdam)
    {
        string genesis = $$"""
            {
              "config": {
                "chainId": 1, "homesteadBlock": 0, "eip150Block": 0, "eip155Block": 0, "eip158Block": 0, "byzantiumBlock": 0,
                "constantinopleBlock": 0, "petersburgBlock": 0, "istanbulBlock": 0, "berlinBlock": 0, "londonBlock": 0,
                "shanghaiTime": 0, {{(amsterdam ? "\"amsterdamTime\": 15, " : "")}}"{{label}}": 15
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
        ExecutionPayloadV5 payloadV5 = new()
        {
            BlockAccessList = [],
            SlotNumber = 0,
            BlockNumber = 1,
            Timestamp = 15,
            GasLimit = 30_000_000,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
            DependencyProof = [],
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.ValidateForkOnNewPayload(specProvider, EngineApiVersions.NewPayload.V5),
                Is.EqualTo(accepted == EngineApiVersions.NewPayload.V5));
            Assert.That(payload.ValidateForkOnNewPayload(specProvider, EngineApiVersions.NewPayload.V6),
                Is.EqualTo(accepted == EngineApiVersions.NewPayload.V6));
            Assert.That(payloadV5.ValidateForkOnNewPayload(specProvider, EngineApiVersions.NewPayload.V7),
                Is.EqualTo(accepted == EngineApiVersions.NewPayload.V7));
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

    [Test]
    public void NewPayloadV4_refuses_a_frame_fork_without_Amsterdam()
    {
        TestSpecProvider specProvider = new(new OverridableReleaseSpec(Osaka.Instance) { IsDependencyProofEnabled = true });
        ExecutionPayloadV3 payload = new() { BlockNumber = 1, Timestamp = 15 };

        Assert.That(payload.ValidateForkOnNewPayload(specProvider, EngineApiVersions.NewPayload.V4), Is.False);
    }

    [Test]
    public void TryGetBlock_commits_the_header_to_the_dependency_proof_and_Create_carries_it_back([Values] bool empty)
    {
        byte[] proof = empty ? [] : [0x01, 0xc1, 0x01];
        ExecutionPayloadV5 payload = new()
        {
            BlockAccessList = BlockAccessListDecoder.EncodeToBytes(Build.A.BlockAccessList.TestObject),
            SlotNumber = 0,
            BlockNumber = 1,
            GasLimit = 30_000_000,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
            DependencyProof = proof,
        };

        Block block = payload.TryGetBlock().Data!;
        ExecutionPayloadV5 roundTripped = ExecutionPayloadV5.Create(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Header.DependencyProofHash, Is.EqualTo(Keccak.Compute(proof)));
            Assert.That(block.DependencyProof, Is.SameAs(proof));
            Assert.That(roundTripped.DependencyProof, Is.EqualTo(proof));
        }
    }

    [Test]
    public void TryGetBlock_refuses_a_dependency_proof_past_its_maximum()
    {
        ExecutionPayloadV5 payload = new()
        {
            BlockAccessList = BlockAccessListDecoder.EncodeToBytes(Build.A.BlockAccessList.TestObject),
            SlotNumber = 0,
            BlockNumber = 1,
            GasLimit = 30_000_000,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            StateRoot = Keccak.EmptyTreeHash,
            DependencyProof = new byte[Eip8141Constants.MaxDependencyProofBytes + 1],
        };

        Assert.That(payload.TryGetBlock().Error, Does.Contain("MAX_DEPENDENCY_PROOF_BYTES"));
    }
}
