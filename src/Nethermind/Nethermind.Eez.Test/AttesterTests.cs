// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Logging;
using NUnit.Framework;
using SettlementBatch = Nethermind.Eez.Execution.Settlement.PostBatch;
using WirePostBatch = Nethermind.Eez.Prove.PostBatch;

namespace Nethermind.Eez.Test;

/// <summary>Attester settings, keys, failure statuses and the recorded devnet windows as a composer streams them.</summary>
public class AttesterTests
{
    private const string EffectWindow = "captured-devnet-window-468";


    internal static List<ProveChunk> LiveWindow(string fixture, int from, int to)
    {
        List<ProveChunk> chunks = Window(fixture, from, to);
        JsonElement context = StatelessFixtures.ReadJson(fixture, "live-context-vector.json");
        SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(chunks[0].Header.PostBatch.AbiCalldata.Span);
        chunks[0].Header.PostBatch.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch with { BlockNumber = ulong.MaxValue }));
        chunks[0].Header.PostBatch.L1BlockHash = ByteString.CopyFrom(Bytes.FromHexString(context.GetProperty("l1_parent_hash").GetString()!));
        return chunks;
    }

    [TestCase(EezSettlementFailure.InvalidPostBatch, StatusCode.InvalidArgument, "invalid PostBatch calldata")]
    [TestCase(EezSettlementFailure.InvalidDaPayload, StatusCode.InvalidArgument, "invalid batch callData")]
    [TestCase(EezSettlementFailure.InternalInvariant, StatusCode.Internal, "validation backend returned invalid output")]
    [TestCase(EezSettlementFailure.Rejected, StatusCode.FailedPrecondition, "settlement validation rejected")]
    public void ToStatus_SettlementFailure_IsTheReferenceStatus(EezSettlementFailure failure, StatusCode code, string message)
    {
        RpcException e = AttestationPipeline.ToStatus(new EezSettlementException(failure, "detail"), [], Nethermind.Core.Test.Builders.Build.A.Block.TestObject);

        Assert.That((e.StatusCode, e.Status.Detail, e.Trailers.Count), Is.EqualTo((code, message, 0)), "the detailed reason is logged, never sent");
    }

    [Test]
    public void ToStatus_RevertedDelivery_CarriesTheEntryToEvict()
    {
        byte[] calldata = StatelessFixtures.ReadPostBatch(EffectWindow);
        SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(calldata);

        RpcException e = AttestationPipeline.ToStatus(new EezSettlementException("reverted") { PoisonedEntryIndex = 2 }, calldata,
            Nethermind.Core.Test.Builders.Build.A.Block.TestObject);

        ProveFailure details = ProveFailure.Parser.ParseFrom(e.Trailers.GetValueBytes("grpc-status-details-bin"));
        Assert.That((details.Inbound.EntryIndex, details.Inbound.EntryHash.ToByteArray()), Is.EqualTo(((uint)2, EezCalldata.EntryHash(batch.Entries[2]).ToByteArray())),
            "raw ProveFailure bytes, the entry hashed as abi.encode(entry)");
    }

    [Test]
    public void ToStatus_UnloadableOutboundCall_CarriesTheUserTransactionToEvict()
    {
        Transaction user = Nethermind.Core.Test.Builders.Build.A.Transaction.SignedAndResolved(Nethermind.Core.Test.Builders.TestItem.PrivateKeyA).TestObject;
        Block settling = Nethermind.Core.Test.Builders.Build.A.Block.WithTransactions(user).TestObject;

        RpcException e = AttestationPipeline.ToStatus(new EezSettlementException("missing event") { PoisonedTransactionIndex = 0 }, [], settling);

        ProveFailure details = ProveFailure.Parser.ParseFrom(e.Trailers.GetValueBytes("grpc-status-details-bin"));
        Assert.That((details.Outbound.TransactionIndex, details.Outbound.TransactionHash.ToByteArray()), Is.EqualTo(((uint)0, user.Hash!.BytesToArray())));
    }

    [Test]
    public void KeyStore_ImportedKey_UnlocksAsTheAttester()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"eez-keystore-{Guid.NewGuid():N}");
        string password = Path.Combine(directory, "password.txt");
        Directory.CreateDirectory(directory);
        File.WriteAllText(password, "devnet\n");
        try
        {
            Address imported = AttestationKeyStore.Import(directory, password, "0x59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d\n", LimboLogs.Instance);

            Assert.That(AttestationKeyStore.Unlock(directory, password, imported, LimboLogs.Instance).Address, Is.EqualTo(AttesterServer.AttesterKey.Address));
            Assert.Throws<InvalidOperationException>(() => AttestationKeyStore.Unlock(directory, password, Address.Zero, LimboLogs.Instance));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public void ChainConfigLoader_ConfiguredCollector_ReachesAttesterSpecs()
    {
        string path = Path.Combine(Path.GetTempPath(), $"eez-collector-{Guid.NewGuid():N}.json");
        JsonNode config = JsonNode.Parse(File.ReadAllText(StatelessFixtures.PathOf(EffectWindow, "chain-config.json")))!;
        config["feeCollector"] = Nethermind.Core.Test.Builders.TestItem.AddressD.ToString();
        JsonNode document = new JsonObject
        {
            ["config"] = config,
            ["alloc"] = new JsonObject(),
            ["gasLimit"] = "0x1c9c380",
            ["difficulty"] = "0x0",
            ["nonce"] = "0x0",
            ["timestamp"] = "0x0",
            ["extraData"] = "0x",
            ["coinbase"] = Address.Zero.ToString(),
            ["mixHash"] = Keccak.Zero.ToString(),
        };
        File.WriteAllText(path, document.ToJsonString());
        try
        {
            ISpecProvider provider = ChainConfigLoader.LoadProfile(path).Specs;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.GenesisSpec.FeeCollector, Is.EqualTo(Nethermind.Core.Test.Builders.TestItem.AddressD));
                Assert.That(provider.GetSpec(new ForkActivation(1, 1)).FeeCollector, Is.EqualTo(Nethermind.Core.Test.Builders.TestItem.AddressD));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task StopAndDrain_HeldBackendLease_WaitsForWorkerCleanupAfterAppDisposal()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        WebApplication app = builder.Build();
        BackendAdmission admission = new(NullLogger<BackendAdmission>.Instance);
        using BackendAdmission.BackendLease slot = admission.TryAcquire()!;
        TaskCompletionSource worker = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cleaned = false;
        Task release = slot.ReleaseAfter(worker.Task, () => cleaned = true);
        Task stop = Program.StopAndDrain(app, admission);
        try
        {
            Assert.That(() => app.Services.GetService<object>(), Throws.TypeOf<ObjectDisposedException>(), "app disposal must precede the final backend drain");
            Assert.That(stop.IsCompleted, Is.False, "shutdown cannot complete while the controlled worker still holds admission");
            worker.SetResult();
            await stop;
            Assert.That(cleaned, Is.True, "runtime disposal is permitted only after worker cleanup releases admission");
        }
        finally
        {
            worker.TrySetResult();
            await release;
            await stop;
        }
    }

    [Test]
    public async Task InitializeAsync_RollupXProfile_LoadsKzg()
    {
        await StreamingProfile.Select(ChainConfigLoader.LoadProfile(StatelessFixtures.PathOf("rollupx/native-offline-v7", "l2-genesis.json")).Rules).InitializeAsync();
        Assert.That(KzgPolynomialCommitments.IsInitialized, Is.True, "startup must load KZG before accepting blob-backed finalization");
    }

    [TestCaseSource(nameof(InvalidSettings))]
    public void Parse_InvalidSetting_Throws(string[] args, string error)
    {
        System.CommandLine.RootCommand root = [];
        AttesterCommandLine.AddTo(root);

        Assert.That(Assert.Throws<FormatException>(() => AttesterCommandLine.Parse(root.Parse([.. ValidArgs().Where(valid => !args.Any(arg => arg.Split('=')[0] == valid.Split('=')[0])), .. args])))!.Message,
            Does.Contain(error));
    }

    [Test]
    public void Parse_ValidSettings_ReadsEverySetting()
    {
        System.CommandLine.RootCommand root = [];
        AttesterCommandLine.AddTo(root);

        AttesterOptions options = AttesterCommandLine.Parse(root.Parse(ValidArgs()));

        Assert.That((options.ListenAddress, options.RollupId, options.BlockTimeSeconds, options.GasLimit, options.Limits),
            Is.EqualTo((IPEndPoint.Parse("0.0.0.0:50061"), 1UL, 2UL, 30_000_000UL, WindowLimits.Default)));
    }

    [Test]
    public void Parse_UpstreamProverFlags_ReachTheOptions([Values] bool present)
    {
        System.CommandLine.RootCommand root = [];
        AttesterCommandLine.AddTo(root);
        string[] args = present
            ? [.. ValidArgs(), "--tls-dir=/etc/eez/tls", "--l1-chain-config=chiado", "--registry-address=" + TestItem.AddressA,
                "--manager-address=" + TestItem.AddressB]
            : ValidArgs();
        AttesterOptions options = AttesterCommandLine.Parse(root.Parse(args));
        Assert.That((options.TlsDirectory, options.L1ChainConfigPath, options.Registry, options.Manager), Is.EqualTo(present
            ? ("/etc/eez/tls", "chiado", TestItem.AddressA, TestItem.AddressB)
            : ((string?)null, (string?)null, (Address?)null, (Address?)null)));
    }

    [TestCase(null, false)]
    [TestCase("true", true)]
    [TestCase("false", false)]
    public void Parse_ConsensusSystemCalls_RequiresExplicitSelection(string? selection, bool expected)
    {
        System.CommandLine.RootCommand root = [];
        AttesterCommandLine.AddTo(root);
        string[] args = selection is null ? ValidArgs() : [.. ValidArgs(), "--skip-consensus-layer-calls=" + selection];
        Assert.That(AttesterCommandLine.Parse(root.Parse(args)).SkipConsensusLayerCalls, Is.EqualTo(expected));
    }

    [Test]
    public void Parse_SystemIdentity_MatchesTheSelectedGenesis([Values] bool native,
        [Values("default", "matching", "other", "zero")] string selection)
    {
        string path = native ? StatelessFixtures.PathOf("rollupx/native-offline-v6", "l2-genesis.json")
            : "genesis.json";
        EezChainRules rules = native ? ChainConfigLoader.LoadProfile(path).Rules : EezChainRules.Rollup0;
        System.CommandLine.RootCommand root = [];
        AttesterCommandLine.AddTo(root);
        string[] args = [.. ValidArgs().Where(arg => !arg.StartsWith("--chain-config=", StringComparison.Ordinal)), "--chain-config=" + path];
        Address address = selection switch
        {
            "matching" => rules.SystemAddress,
            "other" => native ? EezConstants.SystemAddress : Address.SystemUser,
            _ => Address.Zero,
        };
        if (selection != "default") args = [.. args, "--l2-system-address=" + address];
        if (selection is "other" or "zero")
            Assert.That(() => AttesterCommandLine.Parse(root.Parse(args), rules), Throws.TypeOf<FormatException>());
        else
            Assert.That(AttesterCommandLine.Parse(root.Parse(args), rules).RollupId, Is.EqualTo(1UL));
    }

    private static string[] ValidArgs() =>
    [
        "--listen-addr=0.0.0.0:50061", "--chain-config=genesis.json", "--rollup-id=1", $"--vkey=0x{new string('0', 24)}70997970c51812dc3a010c7d01b50e0d17dc79c8",
        "--attester-address=0x70997970C51812dc3A010C7d01b50e0d17dc79C8", "--proof-system=0xe7f1725e7734ce288f8367e1bb143e90bb3f0512", "--password-file=password.txt",
        "--l2-block-time-secs=2",
    ];

    private static TestCaseData[] InvalidSettings() =>
    [
        new(new[] { "--skip-consensus-layer-calls=auto" }, "must be true or false") { TestName = "InvalidConsensusSystemCalls" },
        new(new[] { "--rollup-id=0" }, "--rollup-id must be a positive integer") { TestName = "ZeroRollupId" },
        new(new[] { $"--vkey=0x{new string('0', 64)}" }, "vkey must be non-zero") { TestName = "ZeroVerificationKey" },
        new(new[] { $"--proof-system=0x{new string('0', 40)}" }, "proof-system address must be non-zero") { TestName = "ZeroProofSystem" },
        new(new[] { $"--l2-system-address=0x{new string('0', 40)}" }, "reserved EEZ system address") { TestName = "OtherSystemAddress" },
        new(new[] { "--l2-block-time-secs=0" }, "--l2-block-time-secs must be a positive integer") { TestName = "ZeroBlockTime" },
        new(new[] { "--registry-address=0x1234" }, "--registry-address must be a 20-byte hex address") { TestName = "MalformedRegistryAddress" },
        new(new[] { "--manager-address=0xzz" }, "invalid hex string") { TestName = "MalformedManagerAddress" },
    ];

    /// <summary>The window as the composer streams it: the header, then each block with its witness.</summary>
    internal static List<ProveChunk> Window(string fixture, int from, int to)
    {
        JsonElement oracle = StatelessFixtures.ReadJson(fixture, "oracle.json");
        List<ProveChunk> chunks =
        [
            new ProveChunk
            {
                Header = new ProveHeader
                {
                    RollupId = oracle.GetProperty("rollup_id").GetUInt64(),
                    FromBlock = (ulong)from,
                    ToBlock = (ulong)to,
                    PostBatch = new WirePostBatch { AbiCalldata = ByteString.CopyFrom(StatelessFixtures.ReadPostBatch(fixture)) },
                },
            },
        ];
        foreach (JsonElement block in StatelessFixtures.ReadJson(fixture, "blocks.json").EnumerateArray())
        {
            int number = block.GetProperty("number").GetInt32();
            JsonElement witness = StatelessFixtures.ReadJson(fixture, $"witness-{number}.json");
            chunks.Add(new ProveChunk
            {
                Block = new BlockWitness
                {
                    Number = (ulong)number,
                    Hash = Bytes32(block.GetProperty("hash").GetString()!),
                    ParentHash = Bytes32(block.GetProperty("parent_hash").GetString()!),
                    Rlp = ByteString.CopyFrom(StatelessFixtures.ReadBlock(fixture, $"block-{number}.rlp.hex")),
                    Witness = new ExecutionWitness
                    {
                        State = { Items(witness, "state") },
                        Codes = { Items(witness, "codes") },
                        Keys = { Items(witness, "keys") },
                        Headers = { Items(witness, "headers") },
                    },
                },
            });
        }

        return chunks;
    }

    private static ByteString Bytes32(string hex) => ByteString.CopyFrom(Bytes.FromHexString(hex));

    private static IEnumerable<ByteString> Items(JsonElement witness, string property) =>
        witness.GetProperty(property).EnumerateArray().Select(static item => ByteString.CopyFrom(Bytes.FromHexString(item.GetString()!)));
}
