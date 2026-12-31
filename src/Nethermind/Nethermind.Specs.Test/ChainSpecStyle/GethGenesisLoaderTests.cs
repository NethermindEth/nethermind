// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Ethash;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.ChainSpecStyle.Json;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Specs.Test.ChainSpecStyle;

[Parallelizable(ParallelScope.All)]
public class GethGenesisLoaderTests
{
    /// <param name="TransitionSuffix">"TransitionTimestamp" for timestamp forks, "Transition" for block forks.</param>
    private readonly record struct ForkActivationInfo(NamedReleaseSpec Fork, NamedReleaseSpec Parent, string GethConfigName, long ActivationValue, string TransitionSuffix);

    // EIPs handled by Ethash engine params, precompiles, or non-standard property names
    private static readonly HashSet<string> EipsWithNonStandardMapping =
    [
        "2",    // Homestead — Ethash engine params
        "100",  // Byzantium — Ethash Eip100bTransition
        "158",  // SpuriousDragon — mapped via Eip161abcTransition/Eip161dTransition
        "170",  // SpuriousDragon — mapped via MaxCodeSizeTransition
        "196",  // Byzantium — precompile, no separate transition
        "197",  // Byzantium — precompile, no separate transition
        "198",  // Byzantium — precompile, no separate transition
        "649",  // Byzantium — difficulty bomb, Ethash engine
        "1234", // Constantinople — difficulty bomb, Ethash engine
    ];

    // Config properties whose name doesn't match any fork class (legacy aliases or special transitions)
    private static readonly HashSet<string> ConfigPropsWithoutForkClass =
    [
        "Eip150Block",        // alias for TangerineWhistleBlock
        "Eip155Block",        // alias for SpuriousDragonBlock
        "Eip158Block",        // alias for SpuriousDragonBlock
    ];

    // Fork classes that are not real Geth fork names and therefore have no genesis config property
    private static readonly HashSet<string> ForkClassesWithoutConfigProp = [nameof(FramesDevnet1)];

    private const string ForksThroughShanghaiAtGenesis =
        "\"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 0, \"berlinBlock\": 0, \"londonBlock\": 0, \"shanghaiTime\": 0";

    private static readonly string[] AmsterdamEipNumbers = ["7708", "7778", "7843", "7928", "7954", "8024", "8037"];

    private static ChainSpec LoadChainSpec(string path) =>
        new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(path);

    private static ChainSpec LoadFromString(string json)
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        return new GethGenesisLoader(new EthereumJsonSerializer()).Load(stream);
    }

    private static ChainSpec LoadAutoDetecting(string json, ILogManager? logManager = null)
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        return new AutoDetectingChainSpecLoader(new EthereumJsonSerializer(), logManager ?? LimboLogs.Instance).Load(stream);
    }

    private static ChainSpec LoadAutoDetectingNonSeekable(string json)
    {
        using NonSeekableStream stream = new(Encoding.UTF8.GetBytes(json));
        return new AutoDetectingChainSpecLoader(new EthereumJsonSerializer(), LimboLogs.Instance).Load(stream);
    }

    private static ChainSpec LoadHoodiChainSpec() => LoadChainSpec(
        Path.Combine(TestContext.CurrentContext.WorkDirectory, "../../../../", "Chains/hoodi.json"));

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Builds a standard geth genesis JSON with homesteadBlock/eip150Block/eip155Block/eip158Block all set to 0.
    /// </summary>
    private static string BuildStandardGethGenesisJson(
        int chainId = 1,
        string configExtra = "",
        string allocJson = "{}",
        ulong? timestamp = null,
        string genesisExtra = "")
    {
        string configSuffix = configExtra.Length > 0 ? ", " + configExtra : "";
        string timestampField = timestamp.HasValue ? $"\"timestamp\": {timestamp.Value}, " : "";
        return $$"""
            {
              "config": {
                "chainId": {{chainId}},
                "homesteadBlock": 0,
                "eip150Block": 0,
                "eip155Block": 0,
                "eip158Block": 0{{configSuffix}}
              },
              {{timestampField}}"difficulty": "0x1",
              "gasLimit": "0x8000000",
              {{genesisExtra}}
              "alloc": {{allocJson}}
            }
            """;
    }

    private static ChainSpec LoadStandardGethGenesis(
        int chainId = 1,
        string configExtra = "",
        string allocJson = "{}",
        ulong? timestamp = null,
        string genesisExtra = "") =>
        LoadFromString(BuildStandardGethGenesisJson(chainId, configExtra, allocJson, timestamp, genesisExtra));

    private static void AssertAmsterdamEipsEnabled(IReleaseSpec spec, bool expected)
    {
        foreach (string eip in AmsterdamEipNumbers)
        {
            bool value = (bool)spec.GetType().GetProperty($"IsEip{eip}Enabled")!.GetValue(spec)!;
            Assert.That(value, Is.EqualTo(expected), $"IsEip{eip}Enabled");
        }
    }

    private static void AssertAmsterdamTransitionTimestamps(ChainSpec chainSpec, ulong expectedTimestamp)
    {
        foreach (string eip in AmsterdamEipNumbers)
        {
            PropertyInfo property = chainSpec.Parameters.GetType().GetProperty($"Eip{eip}TransitionTimestamp")!;
            ulong? value = (ulong?)property.GetValue(chainSpec.Parameters);
            Assert.That(value, Is.EqualTo(expectedTimestamp), $"Eip{eip}TransitionTimestamp");
        }
    }

    [Test]
    public void Can_load_hoodi_eip7949()
    {
        ChainSpec chainSpec = LoadHoodiChainSpec();

        // Null/empty preconditions must fail fast — subsequent asserts deref these and would NRE
        // if they were inside the same EnterMultipleScope (which records failure but keeps going).
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Genesis, Is.Not.Null);
            Assert.That(chainSpec.Allocations, Is.Not.Empty);
            Assert.That(chainSpec.Parameters.BlobSchedule, Is.Not.Empty);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.ChainId, Is.EqualTo(560048));
            Assert.That(chainSpec.NetworkId, Is.EqualTo(560048));

            Assert.That(chainSpec.TangerineWhistleBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.SpuriousDragonBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.ByzantiumBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.ConstantinopleBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.ConstantinopleFixBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.IstanbulBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.BerlinBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.LondonBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.ShanghaiTimestamp, Is.EqualTo(0));
            Assert.That(chainSpec.CancunTimestamp, Is.EqualTo(0));
            Assert.That(chainSpec.PragueTimestamp, Is.EqualTo(1742999832));
            Assert.That(chainSpec.OsakaTimestamp, Is.EqualTo(1761677592));

            Assert.That(chainSpec.Genesis.Header.GasLimit, Is.EqualTo(0x2255100));

            Assert.That(chainSpec.Allocations[Address.Zero].Balance, Is.EqualTo(UInt256.One));

            Assert.That(chainSpec.Parameters.BlobSchedule!.Count, Is.EqualTo(3));

            Assert.That(chainSpec.Parameters.DepositContractAddress, Is.EqualTo(new Address("0x00000000219ab540356cBB839Cbe05303d7705Fa")));
        }
    }

    [Test]
    public void Can_load_plataberget_eip7949()
    {
        ChainSpec chainSpec = LoadChainSpec(
            Path.Combine(TestContext.CurrentContext.WorkDirectory, "../../../../", "Chains/plataberget.json"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Genesis, Is.Not.Null);
            Assert.That(chainSpec.Allocations, Is.Not.Empty);
            Assert.That(chainSpec.Parameters.BlobSchedule, Is.Not.Empty);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.ChainId, Is.EqualTo(7091047534));
            Assert.That(chainSpec.NetworkId, Is.EqualTo(7091047534));

            Assert.That(chainSpec.TangerineWhistleBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.SpuriousDragonBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.ByzantiumBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.ConstantinopleBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.ConstantinopleFixBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.IstanbulBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.BerlinBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.LondonBlockNumber, Is.EqualTo(0));
            Assert.That(chainSpec.ShanghaiTimestamp, Is.EqualTo(0));
            Assert.That(chainSpec.CancunTimestamp, Is.EqualTo(0));
            Assert.That(chainSpec.PragueTimestamp, Is.EqualTo(0));
            Assert.That(chainSpec.OsakaTimestamp, Is.EqualTo(0));
            Assert.That(chainSpec.AmsterdamTimestamp, Is.EqualTo(1787212224));

            Assert.That(chainSpec.Genesis.Header.GasLimit, Is.EqualTo(60000000));

            Assert.That(chainSpec.Allocations[Address.Zero].Balance, Is.EqualTo(UInt256.One));

            // All blob schedule forks activate at genesis, so they collapse to the latest one (bpo2).
            Assert.That(chainSpec.Parameters.BlobSchedule!.Count, Is.EqualTo(1));
            Assert.That(chainSpec.Parameters.BlobSchedule!.First().Max, Is.EqualTo(21));

            Assert.That(chainSpec.Parameters.DepositContractAddress, Is.EqualTo(new Address("0x00000000219ab540356cBB839Cbe05303d7705Fa")));
        }
    }

    [Test]
    public void Can_load_minimal_geth_genesis()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(
            chainId: 12345,
            allocJson: """{ "0x0000000000000000000000000000000000000001": { "balance": "0x1" } }""");
        Block genesis = chainSpec.Genesis ?? throw new AssertionException("Genesis was not loaded.");
        Dictionary<Address, ChainSpecAllocation> allocations = chainSpec.Allocations ?? throw new AssertionException("Allocations were not loaded.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.ChainId, Is.EqualTo(12345));
            Assert.That(chainSpec.NetworkId, Is.EqualTo(12345));
            Assert.That(chainSpec.SealEngineType, Is.EqualTo(SealEngineType.Ethash));
            Assert.That(genesis.Header.GasLimit, Is.EqualTo(0x8000000));
            Assert.That(genesis.Header.Difficulty, Is.EqualTo(UInt256.One));
            Assert.That(allocations.Count, Is.EqualTo(1));
            Assert.That(allocations[new Address("0x0000000000000000000000000000000000000001")].Balance, Is.EqualTo(UInt256.One));
        }

        EthashChainSpecEngineParameters ethashParameters = chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<EthashChainSpecEngineParameters>();
        Assert.That(ethashParameters, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ethashParameters.DifficultyBoundDivisor, Is.EqualTo(0x800));
            Assert.That(ethashParameters.BlockReward!.ContainsKey(0), Is.True);
        }

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        IReleaseSpec genesisSpec = provider.GetSpec(new ForkActivation(0));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(genesisSpec.DifficultyBoundDivisor, Is.EqualTo(0x800));
            Assert.That(genesisSpec.BlockReward, Is.EqualTo(new UInt256(5_000_000_000_000_000_000ul)));
        }
    }

    [TestCase("", 4_712_388UL)]
    [TestCase("\"gasLimit\": null,", 4_712_388UL)]
    [TestCase("\"gasLimit\": \"0x0\",", 4_712_388UL)]
    [TestCase("\"gasLimit\": \"0x1000\",", 0x1000UL)]
    public void Defaults_zero_or_missing_gas_limit_to_geth_genesis_gas_limit(string genesisExtra, ulong expectedGasLimit)
    {
        string json = $$"""{ "config": { "chainId": 1 }, {{genesisExtra}} "difficulty": "0x1", "alloc": {} }""";

        Assert.That(LoadFromString(json).Genesis!.Header.GasLimit, Is.EqualTo(expectedGasLimit));
    }

    [TestCase("", null)]
    [TestCase("\"daoForkBlock\": null", null)]
    [TestCase("\"daoForkBlock\": 0", 0UL)]
    [TestCase("\"daoForkBlock\": 1234", 1234UL)]
    [TestCase("\"daoForkSupport\": null", null)]
    [TestCase("\"daoForkBlock\": 1234, \"daoForkSupport\": null", 1234UL)]
    [TestCase("\"daoForkSupport\": false", null)]
    [TestCase("\"daoForkBlock\": 1234, \"daoForkSupport\": false", 1234UL)]
    [TestCase("\"daoForkSupport\": true", null)]
    [TestCase("\"daoForkBlock\": 1234, \"daoForkSupport\": true", 1234UL)]
    public void Dao_fork_is_enabled_by_block(string configExtra, ulong? expectedBlock)
    {
        string configSuffix = configExtra.Length > 0 ? ", " + configExtra : "";
        ChainSpec chainSpec = LoadFromString($$"""{ "config": { "chainId": 1, "homesteadBlock": 0{{configSuffix}} }, "difficulty": "0x1", "gasLimit": "0x8000000", "alloc": {} }""");
        EthashChainSpecEngineParameters ethashParameters = chainSpec.EngineChainSpecParametersProvider
            .GetChainSpecParameters<EthashChainSpecEngineParameters>();
        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ethashParameters.DaoHardforkTransition, Is.EqualTo(expectedBlock));
            Assert.That(chainSpec.DaoForkBlockNumber, Is.EqualTo(expectedBlock));
            Assert.That(provider.DaoBlockNumber, Is.EqualTo(expectedBlock));
        }
    }

    private static readonly (ulong Block, ulong Delay)[] GlacierForkCases =
    [
        (9, 9_000_000),
        (10, 9_700_000),
        (11, 9_700_000),
        (19, 9_700_000),
        (20, 10_700_000),
        (21, 10_700_000),
        (29, 10_700_000),
        (30, 11_400_000),
        (31, 11_400_000)
    ];

    [Test]
    public void Glacier_forks_add_difficulty_bomb_delays(
        [ValueSource(nameof(GlacierForkCases))] (ulong Block, ulong Delay) fork,
        [Values] bool mergedAtGenesis,
        [Values] bool activateMuirGlacier)
    {
        string configExtra = "\"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 0, \"berlinBlock\": 10, \"londonBlock\": 10, \"arrowGlacierBlock\": 20, \"grayGlacierBlock\": 30";
        if (activateMuirGlacier) configExtra += ", \"muirGlacierBlock\": 0";
        if (mergedAtGenesis) configExtra += ", \"terminalTotalDifficulty\": \"0x0\"";
        ChainSpecBasedSpecProvider provider = new(LoadStandardGethGenesis(configExtra: configExtra));

        ulong expectedDelay = mergedAtGenesis ? 0 : fork.Block < 10 && !activateMuirGlacier ? 5_000_000 : fork.Delay;
        Assert.That(provider.GetSpec(new ForkActivation(fork.Block)).DifficultyBombDelay, Is.EqualTo(expectedDelay));
    }

    [Test]
    public void Historical_forks_keep_validation_enabled([Values(0UL, 9UL, 10UL, 19UL, 20UL, 29UL, 30UL)] ulong blockNumber)
    {
        ChainSpecBasedSpecProvider provider = new(LoadStandardGethGenesis(configExtra:
            "\"eip155Block\": 10, \"eip158Block\": 10, \"byzantiumBlock\": 20, \"constantinopleBlock\": 20, \"petersburgBlock\": 20, \"istanbulBlock\": 20, \"berlinBlock\": 30, \"londonBlock\": 30"));
        IReleaseSpec spec = provider.GetSpec(new ForkActivation(blockNumber));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.ValidateChainId, Is.True);
            Assert.That(spec.ValidateReceipts, Is.True);
            Assert.That(spec.IsEip3607Enabled, Is.True);
        }
    }

    [Test]
    public void Spurious_dragon_eips_follow_geth_fork_blocks([Values(0UL, 9UL, 10UL)] ulong blockNumber)
    {
        ChainSpecBasedSpecProvider provider = new(LoadStandardGethGenesis(configExtra: "\"eip158Block\": 10"));
        IReleaseSpec spec = provider.GetSpec(new ForkActivation(blockNumber));
        bool eip158Active = blockNumber >= 10;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.IsEip155Enabled, Is.True);
            Assert.That(spec.IsEip158Enabled, Is.EqualTo(eip158Active));
            Assert.That(spec.IsEip160Enabled, Is.EqualTo(eip158Active));
            Assert.That(spec.IsEip170Enabled, Is.EqualTo(eip158Active));
        }
    }

    [Test]
    public void Absent_pre_merge_forks_never_activate([Values] bool spuriousDragon, [Values(0UL, 1_000_000UL)] ulong blockNumber)
    {
        string json = spuriousDragon
            ? BuildStandardGethGenesisJson()
            : """{ "config": { "chainId": 1 }, "difficulty": "0x1", "gasLimit": "0x8000000", "alloc": {} }""";
        ChainSpecBasedSpecProvider provider = new(LoadFromString(json));
        IReleaseSpec spec = provider.GetSpec(new ForkActivation(blockNumber));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.TransitionActivations, Is.Empty);
            Assert.That(spec.IsEip2Enabled, Is.EqualTo(spuriousDragon));
            Assert.That(spec.IsEip7Enabled, Is.EqualTo(spuriousDragon));
            Assert.That(spec.IsEip150Enabled, Is.EqualTo(spuriousDragon));
            Assert.That(spec.IsEip155Enabled, Is.EqualTo(spuriousDragon));
            Assert.That(spec.IsEip158Enabled, Is.EqualTo(spuriousDragon));
            Assert.That(spec.IsEip160Enabled, Is.EqualTo(spuriousDragon));
            Assert.That(spec.IsEip170Enabled, Is.EqualTo(spuriousDragon));
            Assert.That(spec.IsEip100Enabled, Is.False);
            Assert.That(spec.IsEip140Enabled, Is.False);
            Assert.That(spec.IsEip196Enabled, Is.False);
            Assert.That(spec.IsEip197Enabled, Is.False);
            Assert.That(spec.IsEip198Enabled, Is.False);
            Assert.That(spec.IsEip211Enabled, Is.False);
            Assert.That(spec.IsEip214Enabled, Is.False);
            Assert.That(spec.IsEip649Enabled, Is.False);
            Assert.That(spec.IsEip658Enabled, Is.False);
            Assert.That(spec.IsEip145Enabled, Is.False);
            Assert.That(spec.IsEip1014Enabled, Is.False);
            Assert.That(spec.IsEip1052Enabled, Is.False);
            Assert.That(spec.IsEip1234Enabled, Is.False);
        }
    }

    [Test]
    public void Copied_ethash_parameters_keep_absent_forks_off([Values] bool forksSet, [Values(0UL, 1_000_000UL)] ulong blockNumber)
    {
        string json = forksSet
            ? BuildStandardGethGenesisJson(configExtra: "\"byzantiumBlock\": 0")
            : """{ "config": { "chainId": 1 }, "difficulty": "0x1", "gasLimit": "0x8000000", "alloc": {} }""";
        EthashChainSpecEngineParameters ethashParameters = LoadFromString(json).EngineChainSpecParametersProvider
            .GetChainSpecParameters<EthashChainSpecEngineParameters>();
        ReleaseSpec spec = new();
        ethashParameters.ApplyToReleaseSpec(spec, blockNumber, null);
        ulong? expectedTransition = forksSet ? 0 : null;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ethashParameters.HomesteadTransition, Is.EqualTo(expectedTransition));
            Assert.That(ethashParameters.Eip100bTransition, Is.EqualTo(expectedTransition));
            Assert.That(spec.IsEip2Enabled, Is.EqualTo(forksSet));
            Assert.That(spec.IsEip7Enabled, Is.EqualTo(forksSet));
            Assert.That(spec.IsEip100Enabled, Is.EqualTo(forksSet));
        }
    }

    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"byzantiumBlock\": 0", "eip158Block not enabled, but byzantiumBlock enabled at block 0")]
    [TestCase("\"istanbulBlock\": 0, \"berlinBlock\": 0, \"londonBlock\": 0, \"shanghaiTime\": 0", "petersburgBlock not enabled, but istanbulBlock enabled at block 0")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, \"londonBlock\": 5", "berlinBlock not enabled, but londonBlock enabled at block 5")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, \"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 0, \"berlinBlock\": 0, \"londonBlock\": 0, \"cancunTime\": 10", "shanghaiTime not enabled, but cancunTime enabled at timestamp 10")]
    [TestCase("\"eip8141PrototypeTime\": 15", "shanghaiTime not enabled, but eip8141PrototypeTime enabled at timestamp 15")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, \"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 0, \"berlinBlock\": 0, \"londonBlock\": 0, \"bogotaDevnet2Time\": 10", "shanghaiTime not enabled, but bogotaDevnet2Time enabled at timestamp 10")]
    [TestCase("\"homesteadBlock\": 0, \"tangerineWhistleBlock\": 0, \"spuriousDragonBlock\": 0, \"byzantiumBlock\": 0", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"pragueTime\": 10, \"amsterdamTime\": 20", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"eip4758PrototypeTime\": 15", null)]
    [TestCase("\"homesteadBlock\": 0, \"daoForkBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, \"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 0, \"muirGlacierBlock\": 0, \"berlinBlock\": 0, \"londonBlock\": 0, \"grayGlacierBlock\": 0, \"mergeNetsplitBlock\": 0", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, \"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 0, \"berlinBlock\": 20, \"londonBlock\": 10", "berlinBlock enabled at block 20, but londonBlock enabled at block 10")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, \"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 0, \"berlinBlock\": 0, \"londonBlock\": 0, \"shanghaiTime\": 100, \"cancunTime\": 50", "shanghaiTime enabled at timestamp 100, but cancunTime enabled at timestamp 50")]
    [TestCase("\"homesteadBlock\": 10, \"daoForkBlock\": 5", "homesteadBlock enabled at block 10, but daoForkBlock enabled at block 5")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 10, \"eip158Block\": 5", "eip155Block enabled at block 10, but eip158Block enabled at block 5")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, \"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 10, \"berlinBlock\": 5", "istanbulBlock enabled at block 10, but berlinBlock enabled at block 5")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"cancunTime\": 10, \"osakaTime\": 5", "cancunTime enabled at timestamp 10, but osakaTime enabled at timestamp 5")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"cancunTime\": 10, \"pragueTime\": 10, \"osakaTime\": 10", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, \"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 0, \"berlinBlock\": 100, \"londonBlock\": 100, \"shanghaiTime\": 5", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"amsterdamTime\": 20, \"eip8141PrototypeTime\": 10", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"eip8483PrototypeTime\": 10", "Cancun (EIP-4844) not enabled, but EIP-8483 enabled at timestamp 10")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"cancunTime\": 20, \"eip8483PrototypeTime\": 10", "Cancun (EIP-4844) enabled at timestamp 20, but EIP-8483 enabled at timestamp 10")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, \"byzantiumBlock\": 0, \"constantinopleBlock\": 0, \"petersburgBlock\": 0, \"istanbulBlock\": 0, \"berlinBlock\": 0, \"londonBlock\": 0, \"shanghaiTime\": 20, \"cancunTime\": 20, \"eip8483PrototypeTime\": 10", "Shanghai (EIP-3855) enabled at timestamp 20, but EIP-8483 enabled at timestamp 10")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"cancunTime\": 10, \"eip8483PrototypeTime\": 10", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"bpo2Time\": 20, \"amsterdamTime\": 10", "bpo2Time enabled at timestamp 20, but amsterdamTime enabled at timestamp 10")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"cancunTime\": 0, \"amsterdamTime\": 20, \"hezeTime\": 10", "amsterdamTime enabled at timestamp 20, but hezeTime enabled at timestamp 10")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"cancunTime\": 0, \"hezeTime\": 20, \"bogotaTime\": 10", "hezeTime enabled at timestamp 20, but bogotaTime enabled at timestamp 10")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"cancunTime\": 0, \"amsterdamTime\": 10, \"hezeTime\": 15, \"bogotaTime\": 20", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"amsterdamTime\": 0, \"eip7805PrototypeTime\": 10, \"bpo3Time\": 20", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"amsterdamTime\": 20, \"eip7805PrototypeTime\": 10", "eip7805PrototypeTime enabled at timestamp 10, but amsterdamTime enabled at timestamp 20")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"eip7805PrototypeTime\": 10", "eip7805PrototypeTime enabled, but amsterdamTime is not enabled")]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"amsterdamTime\": 20, \"eip7805PrototypeTime\": 20", null)]
    [TestCase("\"homesteadBlock\": 0, \"eip150Block\": 0, \"eip155Block\": 0, \"eip158Block\": 0, " + ForksThroughShanghaiAtGenesis + ", \"amsterdamTime\": 20, \"eip7805PrototypeTime\": 30", null)]
    public void Fork_schedule_must_follow_geth_order(string config, string? expectedError)
    {
        string json = $$"""{ "config": { "chainId": 1, {{config}} }, "difficulty": "0x1", "gasLimit": "0x8000000", "alloc": {} }""";

        Assert.That(() => LoadFromString(json), expectedError is null
            ? Throws.Nothing
            : Throws.InstanceOf<InvalidDataException>().With.Message.Contains($"Unsupported fork ordering: {expectedError}"));
    }

    private static readonly string[] RequiredForks =
    [
        "homesteadBlock", "eip150Block", "eip155Block", "eip158Block", "byzantiumBlock", "constantinopleBlock",
        "petersburgBlock", "istanbulBlock", "berlinBlock", "londonBlock", "shanghaiTime"
    ];

    [TestCaseSource(nameof(RequiredForks))]
    public void Fork_schedule_must_set_every_required_fork(string skippedFork)
    {
        // Fork i is set at i + 1, with cancunTime after shanghaiTime so that every required fork has a later set fork.
        string[] schedule = [.. RequiredForks, "cancunTime"];
        string config = string.Join(", ", schedule
            .Select(static (fork, i) => $"\"{fork}\": {i + 1}")
            .Where(entry => !entry.StartsWith($"\"{skippedFork}\"", StringComparison.Ordinal)));
        int next = Array.IndexOf(schedule, skippedFork) + 1;
        string nextKind = schedule[next].EndsWith("Time", StringComparison.Ordinal) ? "timestamp" : "block";

        Fork_schedule_must_follow_geth_order(config, $"{skippedFork} not enabled, but {schedule[next]} enabled at {nextKind} {next + 1}");
    }

    [Test]
    public void Petersburg_defaults_to_constantinople_block([Values] bool explicitPetersburg)
    {
        string configExtra = "\"byzantiumBlock\": 0, \"constantinopleBlock\": 5";
        if (explicitPetersburg) configExtra += ", \"petersburgBlock\": 5";
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: configExtra);
        ChainSpecBasedSpecProvider provider = new(chainSpec);
        IReleaseSpec spec = provider.GetSpec(new ForkActivation(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.IsEip145Enabled, Is.True);
            Assert.That(spec.IsEip1283Enabled, Is.False);
            Assert.That(chainSpec.ConstantinopleFixBlockNumber, Is.EqualTo(5));
            Assert.That(provider.TransitionActivations, Is.EqualTo(new[] { new ForkActivation(5) }));
        }
    }
    [Test]
    public void Loads_bootnodes_with_enode_and_enr([Values] bool includeInvalid)
    {
        const string enode = "enode://2112dd3839dd752813d4df7f40936f06829fc54c0e051a93967c26e5f5d27d99d886b57b4ffcc3c475e930ec9e79c56ef1dbb7d86ca5ee83a9d2ccf36e5c240c@134.209.138.84:30303";
        const string enr = "enr:-KG4QHn1Os72NN5Z44Ehf9CHPmN490GBphTFirfk33pFuWnkY9UNrQMfHkuCw6a-ykeRhGKrPL5ppMXiZQchgPrCDJQBgmlkgnY0gmlwhNRj2kKDaXA2kCoAHKALAA0CAAAAAAAAAF6Jc2VjcDI1NmsxoQJK_ye9jx9mela-ME_Kt5e017Ywv3hYH_5rwNhIUrtzNoN1ZHCCTriEdWRwNoJOuA";
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsError.Returns(true);
        ILogger classLogger = new(logger);
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<GethGenesisLoader>().Returns(classLogger);
        string invalidRecord = includeInvalid ? "\"invalid\", " : "";
        ChainSpec chainSpec = LoadAutoDetecting(BuildStandardGethGenesisJson(genesisExtra: $$"""
            "bootnodes": [" {{enode}} ", {{invalidRecord}}"{{enr}}"],
            """), logManager);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Bootnodes.Select(static node => node.ToString()), Is.EqualTo(new[] { enode, enr }));
            Assert.That(chainSpec.Bootnodes.Select(static node => node.NodeId),
                Is.EqualTo(new[] { new NetworkNode(enode).NodeId, new NetworkNode(enr).NodeId }));
        }

        // Other tests flip the global sensitive-data masking, which hides the record, so match the text it keeps.
        logger.Received(includeInvalid ? 1 : 0).Error(Arg.Is<string>(static message => message.StartsWith("Could not parse enode data from ")), Arg.Any<Exception?>());
    }

    [TestCase("", null)]
    [TestCase("\"name\": null,", null)]
    [TestCase("\"name\": \"\",", "")]
    [TestCase("\"name\": \"Custom Testnet\",", "Custom Testnet")]
    public void Loads_optional_chain_name(string genesisExtra, string? expectedName)
    {
        ChainSpec chainSpec = LoadAutoDetecting(BuildStandardGethGenesisJson(genesisExtra: genesisExtra));

        Assert.That(chainSpec.Name, Is.EqualTo(expectedName));
    }

    [Test]
    public void Defaults_bootnodes_to_empty([Values("", "\"bootnodes\": null,", "\"bootnodes\": [],")] string genesisExtra)
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(genesisExtra: genesisExtra);

        Assert.That(chainSpec.Bootnodes, Is.Empty);
    }

    [Test]
    public void Maps_zero_nonce_storage_accounts()
    {
        Address[] accounts = [new("0x00000000000000000000000000000000000000a1"), new("0x00000000000000000000000000000000000000b2")];
        string list = string.Join(", ", accounts.Select(static a => $"\"{a}\""));

        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"\"zeroNonceStorageAccounts\": [{list}]");

        Assert.That(chainSpec.Parameters.ZeroNonceStorageAccounts, Is.EqualTo(accounts));
    }

    [Test]
    public void Eip8483_contract_addresses_come_from_the_config_or_default_to_the_predeploys([Values] bool configured)
    {
        Address validatorContract = new("0x1000000000000000000000000000000000008483");
        Address builderContract = new("0x2000000000000000000000000000000000008483");
        string addresses = configured ? $", \"eip8483ValidatorContractAddress\": \"{validatorContract}\", \"eip8483BuilderContractAddress\": \"{builderContract}\"" : string.Empty;

        IReleaseSpec spec = new ChainSpecBasedSpecProvider(LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}, \"cancunTime\": 0, \"eip8483PrototypeTime\": 0{addresses}", timestamp: 0)).GenesisSpec;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.Eip8483ValidatorContractAddress, Is.EqualTo(configured ? validatorContract : Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress));
            Assert.That(spec.Eip8483BuilderContractAddress, Is.EqualTo(configured ? builderContract : Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress));
        }
    }

    [Test]
    public void Rejects_invalid_extension_types([Values(
        "\"bootnodes\": \"enr:invalid\",", "\"bootnodes\": [1],",
        "\"name\": 1,", "\"name\": true,", "\"name\": [],", "\"name\": {},")] string genesisExtra) =>
        Assert.That(() => LoadStandardGethGenesis(genesisExtra: genesisExtra), Throws.TypeOf<InvalidDataException>());

    [Test]
    public void Can_load_genesis_with_timestamp_forks()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: """
            "byzantiumBlock": 0,
            "constantinopleBlock": 0,
            "petersburgBlock": 0,
            "istanbulBlock": 0,
            "berlinBlock": 0,
            "londonBlock": 0,
            "terminalTotalDifficulty": "0x0",
            "shanghaiTime": 1681338455,
            "cancunTime": 1710338135,
            "pragueTime": 1800000000
            """);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.ChainId, Is.EqualTo(1));
            Assert.That(chainSpec.ShanghaiTimestamp, Is.EqualTo(1681338455));
            Assert.That(chainSpec.CancunTimestamp, Is.EqualTo(1710338135));
            Assert.That(chainSpec.PragueTimestamp, Is.EqualTo(1800000000));
            Assert.That(chainSpec.TerminalTotalDifficulty, Is.EqualTo(UInt256.Zero));
        }
    }

    // Bogota is the ordinary Amsterdam-compatible consensus fork. Prototype labels activate their
    // additional EIPs independently.
    [TestCase("bogotaTime", false, false)]
    [TestCase("eip7805PrototypeTime", true, false)]
    [TestCase("eip8141PrototypeTime", false, true)]
    public void Genesis_fork_label_picks_one_of_the_two_amsterdam_successors(string label, bool eip7805, bool eip8141)
    {
        string amsterdam = eip7805 || eip8141 ? ", \"cancunTime\": 15, \"amsterdamTime\": 15" : string.Empty;
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}{amsterdam}, \"{label}\": 15");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.Eip7805TransitionTimestamp, Is.EqualTo(eip7805 ? (ulong?)15 : null));
            Assert.That(chainSpec.Parameters.Eip8141TransitionTimestamp, Is.EqualTo(eip8141 ? (ulong?)15 : null));
        }

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        IReleaseSpec before = provider.GetSpec(ForkActivation.TimestampOnly(14));
        IReleaseSpec after = provider.GetSpec(ForkActivation.TimestampOnly(15));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.IsEip7805Enabled, Is.False);
            Assert.That(before.IsEip8141Enabled, Is.False);
            Assert.That(after.IsEip7805Enabled, Is.EqualTo(eip7805));
            Assert.That(after.IsEip8141Enabled, Is.EqualTo(eip8141));
        }
    }

    [Test]
    public void Eip8141PrototypeTime_schedules_frame_transactions_independently_of_eip4758([Values(null, 15UL, 20UL)] ulong? eip4758Time)
    {
        string eip4758 = eip4758Time is null ? string.Empty : $", \"eip4758PrototypeTime\": {eip4758Time}";
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}, \"eip8141PrototypeTime\": 15{eip4758}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.Eip8141TransitionTimestamp, Is.EqualTo(15));
            Assert.That(chainSpec.Parameters.Eip4758TransitionTimestamp, Is.EqualTo(eip4758Time));
            Assert.That(() => new ChainSpecBasedSpecProvider(chainSpec), eip4758Time == 15 ? Throws.Nothing : Throws.InvalidOperationException);
        }
    }

    [Test]
    public void Eip8141PrototypeTime_with_amsterdam_and_without_eip4758_requires_cancun([Values] bool cancun)
    {
        string cancunTime = cancun ? ", \"cancunTime\": 15" : string.Empty;
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}{cancunTime}, \"amsterdamTime\": 15, \"eip8141PrototypeTime\": 15");

        Assert.That(() => new ChainSpecBasedSpecProvider(chainSpec), cancun ? Throws.Nothing : Throws.InvalidOperationException);
    }

    [TestCase("eip8250PrototypeTime", true, false, false)]
    [TestCase("eip8272PrototypeTime", false, true, false)]
    [TestCase("eip7906PrototypeTime", false, false, true)]
    public void Genesis_frame_transaction_extension_label_schedules_only_its_own_eip(string label, bool eip8250, bool eip8272, bool eip7906)
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}, \"{label}\": 15");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.Eip8141TransitionTimestamp, Is.Null);
            Assert.That(chainSpec.Parameters.Eip7805TransitionTimestamp, Is.Null);
            Assert.That(chainSpec.Parameters.Eip8250TransitionTimestamp, Is.EqualTo(eip8250 ? (ulong?)15 : null));
            Assert.That(chainSpec.Parameters.Eip8272TransitionTimestamp, Is.EqualTo(eip8272 ? (ulong?)15 : null));
            Assert.That(chainSpec.Parameters.Eip7906TransitionTimestamp, Is.EqualTo(eip7906 ? (ulong?)15 : null));
        }

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        IReleaseSpec before = provider.GetSpec(ForkActivation.TimestampOnly(14));
        IReleaseSpec after = provider.GetSpec(ForkActivation.TimestampOnly(15));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.IsEip8250Enabled, Is.False);
            Assert.That(before.IsEip8272Enabled, Is.False);
            Assert.That(before.IsEip7906Enabled, Is.False);
            Assert.That(after.IsEip8141Enabled, Is.False);
            Assert.That(after.IsEip8250Enabled, Is.EqualTo(eip8250));
            Assert.That(after.IsEip8272Enabled, Is.EqualTo(eip8272));
            Assert.That(after.IsEip7906Enabled, Is.EqualTo(eip7906));
        }
    }

    [Test]
    public void Genesis_can_schedule_the_whole_frame_transaction_family_without_inclusion_lists()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $$"""
            {{ForksThroughShanghaiAtGenesis}},
            "cancunTime": 0,
            "amsterdamTime": 0,
            "eip8141PrototypeTime": 15,
            "eip8250PrototypeTime": 15,
            "eip8272PrototypeTime": 15,
            "eip7906PrototypeTime": 15
            """);

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        IReleaseSpec before = provider.GetSpec(ForkActivation.TimestampOnly(14));
        IReleaseSpec after = provider.GetSpec(ForkActivation.TimestampOnly(15));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.IsEip7928Enabled, Is.True);
            Assert.That(before.IsEip8141Enabled, Is.False);
            Assert.That(before.IsEip8250Enabled, Is.False);
            Assert.That(before.IsEip8272Enabled, Is.False);
            Assert.That(before.IsEip7906Enabled, Is.False);
            Assert.That(after.IsEip8141Enabled, Is.True);
            Assert.That(after.IsEip8250Enabled, Is.True);
            Assert.That(after.IsEip8272Enabled, Is.True);
            Assert.That(after.IsEip7906Enabled, Is.True);
            Assert.That(after.IsEip7805Enabled, Is.False);
        }
    }

    [Test]
    public void Can_load_genesis_with_amsterdam_time()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}, \"amsterdamTime\": 15");

        Assert.That(chainSpec.AmsterdamTimestamp, Is.EqualTo(15));
        AssertAmsterdamTransitionTimestamps(chainSpec, 15);

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        AssertAmsterdamEipsEnabled(provider.GetSpec(ForkActivation.TimestampOnly(14)), false);

        IReleaseSpec amsterdam = provider.GetSpec(ForkActivation.TimestampOnly(15));
        AssertAmsterdamEipsEnabled(amsterdam, true);
        Assert.That(amsterdam.MaxCodeSize, Is.EqualTo(CodeSizeConstants.MaxCodeSizeEip7954));

        // When genesis timestamp matches amsterdamTime, genesis header fields are set
        ChainSpec genesisAtAmsterdam = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}, \"amsterdamTime\": 15", timestamp: 15);
        ChainSpecBasedSpecProvider genesisProvider = new(genesisAtAmsterdam);
        Block amsterdamGenesis = genesisAtAmsterdam.Genesis ?? throw new AssertionException("Genesis was not loaded.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(amsterdamGenesis.BlockAccessListHash, Is.EqualTo(Keccak.OfAnEmptySequenceRlp));
            Assert.That(amsterdamGenesis.SlotNumber, Is.EqualTo(0));
        }
        AssertAmsterdamEipsEnabled(genesisProvider.GenesisSpec, true);
        Assert.That(genesisProvider.GenesisSpec.MaxCodeSize, Is.EqualTo(CodeSizeConstants.MaxCodeSizeEip7954));
    }

    [Test]
    public void Can_load_genesis_with_blob_schedule()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $$"""
            {{ForksThroughShanghaiAtGenesis}},
            "cancunTime": 1710338135,
            "pragueTime": 1800000000,
            "blobSchedule": {
                "cancun": { "target": 3, "max": 6, "baseFeeUpdateFraction": 3338477 },
                "prague": { "target": 6, "max": 9, "baseFeeUpdateFraction": 5007716 }
            }
            """);

        Assert.That(chainSpec.Parameters.BlobSchedule!.Count, Is.EqualTo(2));

        List<BlobScheduleSettings> blobScheduleList = [.. chainSpec.Parameters.BlobSchedule];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blobScheduleList[0].Timestamp, Is.EqualTo(1710338135));
            Assert.That(blobScheduleList[0].Target, Is.EqualTo(3));
            Assert.That(blobScheduleList[0].Max, Is.EqualTo(6));

            Assert.That(blobScheduleList[1].Timestamp, Is.EqualTo(1800000000));
            Assert.That(blobScheduleList[1].Target, Is.EqualTo(6));
            Assert.That(blobScheduleList[1].Max, Is.EqualTo(9));
        }
    }

    [Test]
    public void Can_load_genesis_with_account_storage_and_code()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(allocJson: """
            {
                "0x0000000000000000000000000000000000000100": {
                    "balance": "0xde0b6b3a7640000",
                    "nonce": "0x1",
                    "code": "0x6080604052",
                    "storage": {
                        "0x0000000000000000000000000000000000000000000000000000000000000001": "0x00000000000000000000000000000000000000000000000000000000000000ff"
                    }
                }
            }
            """);

        Address address = new("0x0000000000000000000000000000000000000100");
        Dictionary<Address, ChainSpecAllocation> allocations = chainSpec.Allocations ?? throw new AssertionException("Allocations were not loaded.");
        Assert.That(allocations.ContainsKey(address), Is.True);

        ChainSpecAllocation allocation = allocations[address];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocation.Balance, Is.EqualTo(UInt256.Parse("1000000000000000000"))); // 1 ETH in wei
            Assert.That(allocation.Nonce, Is.EqualTo(1UL));
            Assert.That(allocation.Code, Is.EqualTo(new byte[] { 0x60, 0x80, 0x60, 0x40, 0x52 }));
            Assert.That(allocation.Storage!.Count, Is.EqualTo(1));
        }
    }

    [Test]
    public void Can_load_genesis_without_0x_prefix_in_addresses()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(allocJson: """
            {
                "0000000000000000000000000000000000000001": { "balance": "0x1" },
                "0x0000000000000000000000000000000000000002": { "balance": "0x2" }
            }
            """);
        Dictionary<Address, ChainSpecAllocation> allocations = chainSpec.Allocations ?? throw new AssertionException("Allocations were not loaded.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocations.Count, Is.EqualTo(2));
            Assert.That(allocations[new Address("0x0000000000000000000000000000000000000001")].Balance, Is.EqualTo(UInt256.One));
            Assert.That(allocations[new Address("0x0000000000000000000000000000000000000002")].Balance, Is.EqualTo((UInt256)2));
        }
    }

    [Test]
    public void Reads_unprefixed_storage_keys_as_hex()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(allocJson: """
            {
                "0x0000000000000000000000000000000000000001": {
                    "balance": "0x1",
                    "storage": {
                        "10": "0x01",
                        "0000000000000000000000000000000000000000000000000000000000000002": "02",
                        "0x0000000000000000000000000000000000000000000000000000000000000003": "0x03",
                        "f0": "0x04",
                        "20": "10",
                        "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff": "0x05",
                        "f": "0x06",
                        "0x123": "0x07"
                    }
                }
            }
            """);
        Dictionary<UInt256, byte[]> storage = chainSpec.Allocations![new Address("0x0000000000000000000000000000000000000001")].Storage!;

        Assert.That(storage.ToDictionary(static s => s.Key, static s => s.Value.ToHexString()), Is.EquivalentTo(new Dictionary<UInt256, string>
        {
            [0x10] = "01",
            [2] = "02",
            [3] = "03",
            [0xf0] = "04",
            [0x20] = "10",
            [UInt256.MaxValue] = "05",
            [0xf] = "06",
            [0x123] = "07"
        }));
    }

    [TestCase("")]
    [TestCase("0x")]
    public void Reads_empty_storage_key_as_slot_zero(string key)
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(allocJson: $$"""
            { "0x0000000000000000000000000000000000000001": { "balance": "0x1", "storage": { "{{key}}": "0x01" } } }
            """);

        Assert.That(chainSpec.Allocations![new Address("0x0000000000000000000000000000000000000001")].Storage!.Keys, Is.EqualTo(new[] { UInt256.Zero }));
    }

    [TestCase("111111111111111111111111111111111111111111111111111111111111111111")]
    [TestCase("0xzz")]
    [TestCase("g")]
    public void Rejects_invalid_storage_key(string key) =>
        Assert.That(() => LoadStandardGethGenesis(allocJson: $$"""
            { "0x0000000000000000000000000000000000000001": { "balance": "0x1", "storage": { "{{key}}": "0x01" } } }
            """), Throws.TypeOf<InvalidDataException>().With.InnerException.TypeOf<JsonException>());

    [Test]
    [NonParallelizable]
    public void Reads_unprefixed_alloc_keys_under_strict_hex_format()
    {
        bool strictHexFormat = EthereumJsonSerializer.StrictHexFormat;
        EthereumJsonSerializer.StrictHexFormat = true;
        try
        {
            ChainSpec chainSpec = LoadStandardGethGenesis(allocJson: """
                {
                    "000d836201318ec6899a67540690382780743280": { "balance": "0x1" },
                    "0x0000000000000000000000000000000000000002": { "balance": "0x2" }
                }
                """);

            Assert.That(chainSpec.Allocations!.ToDictionary(static a => a.Key, static a => a.Value.Balance), Is.EquivalentTo(new Dictionary<Address, UInt256>
            {
                [new Address("0x000d836201318ec6899a67540690382780743280")] = 1,
                [new Address("0x0000000000000000000000000000000000000002")] = 2
            }));
        }
        finally
        {
            EthereumJsonSerializer.StrictHexFormat = strictHexFormat;
        }
    }

    [Test]
    [NonParallelizable]
    public void Keeps_the_last_alloc_entry_when_an_address_is_spelled_twice()
    {
        bool strictHexFormat = EthereumJsonSerializer.StrictHexFormat;
        EthereumJsonSerializer.StrictHexFormat = true;
        try
        {
            ChainSpec chainSpec = LoadStandardGethGenesis(allocJson: """
                {
                    "0x000d836201318ec6899a67540690382780743280": { "balance": "0x1" },
                    "000d836201318ec6899a67540690382780743280": { "balance": "0x2" }
                }
                """);

            Assert.That(chainSpec.Allocations!.ToDictionary(static a => a.Key, static a => a.Value.Balance), Is.EquivalentTo(new Dictionary<Address, UInt256>
            {
                [new Address("0x000d836201318ec6899a67540690382780743280")] = 2
            }));
        }
        finally
        {
            EthereumJsonSerializer.StrictHexFormat = strictHexFormat;
        }
    }

    [TestCase("00000000000000000000000000000000000000001")]
    [TestCase("000000000000000000000000000000000000001")]
    [TestCase("000000000000000000000000000000000000000001")]
    [TestCase("0x01")]
    public void Rejects_alloc_key_that_is_not_an_address(string key) =>
        Assert.That(() => LoadStandardGethGenesis(allocJson: $$"""
            { "{{key}}": { "balance": "0x1" } }
            """), Throws.TypeOf<InvalidDataException>());

    [Test]
    public void Rejects_null_alloc_entry() =>
        Assert.That(() => LoadStandardGethGenesis(allocJson: """
            { "0x0000000000000000000000000000000000000001": null }
            """), Throws.TypeOf<InvalidDataException>().With.InnerException.TypeOf<JsonException>());

    public static IEnumerable<TestCaseData> GethGenesisDetectionCases
    {
        get
        {
            yield return new TestCaseData(BuildStandardGethGenesisJson(chainId: 12345))
                .SetName("Geth_config_is_first");

            yield return new TestCaseData("""
                {
                  "nonce": "0x0",
                  "config": {
                    "chainId": 12345,
                    "homesteadBlock": 0,
                    "eip150Block": 0,
                    "eip155Block": 0,
                    "eip158Block": 0
                  },
                  "difficulty": "0x1",
                  "gasLimit": "0x8000000",
                  "alloc": {}
                }
                """)
                .SetName("Geth_config_follows_nonce");

            string padding = new('a', 8192);
            yield return new TestCaseData($$"""
                {
                  "nonce": "0x0",
                  "padding": "{{padding}}",
                  "config": {
                    "chainId": 12345,
                    "homesteadBlock": 0,
                    "eip150Block": 0,
                    "eip155Block": 0,
                    "eip158Block": 0
                  },
                  "difficulty": "0x1",
                  "gasLimit": "0x8000000",
                  "alloc": {}
                }
                """)
                .SetName("Geth_config_follows_large_value");
        }
    }

    [TestCaseSource(nameof(GethGenesisDetectionCases))]
    public void AutoDetectingLoader_detects_geth_format_regardless_of_config_position(string gethGenesis)
    {
        ChainSpec chainSpec = LoadAutoDetecting(gethGenesis);
        Assert.That(chainSpec.ChainId, Is.EqualTo(12345));
    }

    [Test]
    public void AutoDetectingLoader_loads_geth_format_from_non_seekable_stream()
    {
        ChainSpec chainSpec = LoadAutoDetectingNonSeekable(BuildStandardGethGenesisJson(chainId: 12345));

        Assert.That(chainSpec.ChainId, Is.EqualTo(12345));
    }

    [Test]
    public void AutoDetectingLoader_uses_serializer_maximum_json_depth()
    {
        StringBuilder nestedValue = new();
        nestedValue.Append('[', 70);
        nestedValue.Append('0');
        nestedValue.Append(']', 70);

        string gethGenesis = $$"""
            {
              "config": {
                "chainId": 12345,
                "homesteadBlock": 0,
                "eip150Block": 0,
                "eip155Block": 0,
                "eip158Block": 0
              },
              "nested": {{nestedValue}},
              "difficulty": "0x1",
              "gasLimit": "0x8000000",
              "alloc": {}
            }
            """;

        ChainSpec chainSpec = LoadAutoDetecting(gethGenesis);

        Assert.That(chainSpec.ChainId, Is.EqualTo(12345));
    }

    [Test]
    public void AutoDetectingLoader_preserves_parity_format_with_top_level_config()
    {
        const string parityChainspec = """
        {
          "config": { "chainId": 12345 },
          "engine": { "Ethash": {} },
          "params": {
            "chainID": "0x1",
            "terminalPoWBlockNumber": "0x64",
            "terminalTotalDifficulty": "0xA"
          },
          "genesis": {
            "difficulty": "0x1",
            "gasLimit": "0x1388"
          },
          "accounts": {}
        }
        """;

        ChainSpec chainSpec = LoadAutoDetecting(parityChainspec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.ChainId, Is.EqualTo(1));
            Assert.That(chainSpec.TerminalPoWBlockNumber, Is.EqualTo(100));
            Assert.That(chainSpec.TerminalTotalDifficulty, Is.EqualTo((UInt256)10));
        }
    }

    [Test]
    public void AutoDetectingLoader_detects_parity_format()
    {
        const string parityChainspec = """
        {
          "name": "TestNet",
          "engine": { "Ethash": {} },
          "params": {
            "chainID": "0x1",
            "eip150Transition": "0x0"
          },
          "genesis": {
            "difficulty": "0x1",
            "gasLimit": "0x1388"
          },
          "accounts": {}
        }
        """;

        ChainSpec chainSpec = LoadAutoDetecting(parityChainspec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Name, Is.EqualTo("TestNet"));
            Assert.That(chainSpec.ChainId, Is.EqualTo(1));
        }
    }

    [Test]
    public void Can_load_genesis_with_deposit_contract()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra:
            $"{ForksThroughShanghaiAtGenesis}, \"pragueTime\": 1800000000, " +
            "\"depositContractAddress\": \"0x00000000219ab540356cBB839Cbe05303d7705Fa\"");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.DepositContractAddress, Is.EqualTo(new Address("0x00000000219ab540356cBB839Cbe05303d7705Fa")));
            Assert.That(chainSpec.Parameters.Eip6110TransitionTimestamp, Is.EqualTo(1800000000));
        }
    }

    [Test]
    public void Defaults_deposit_contract_to_zero_when_unspecified()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(chainId: 12345, configExtra: $"{ForksThroughShanghaiAtGenesis}, \"pragueTime\": 1800000000");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.DepositContractAddress, Is.EqualTo(Address.Zero));
            Assert.That(chainSpec.Parameters.Eip6110TransitionTimestamp, Is.EqualTo(1800000000));
        }
    }

    [TestCase("\"beaconChainGenesisTimestamp\": 1742213400", 1742213400UL)]
    [TestCase("", null)]
    public void Loads_beacon_chain_genesis_timestamp(string configExtra, ulong? expected)
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: configExtra);

        Assert.That(chainSpec.Parameters.BeaconChainGenesisTimestamp, Is.EqualTo(expected));
    }

    [TestCase("", HistoryRetentionConstants.MinEpochsForBlockRequests)]
    [TestCase("\"minHistoryRetentionEpochs\": null", HistoryRetentionConstants.MinEpochsForBlockRequests)]
    [TestCase("\"minHistoryRetentionEpochs\": 14299", HistoryRetentionConstants.HistoryPruneEpochs)]
    [TestCase("\"minHistoryRetentionEpochs\": \"0x37db\"", HistoryRetentionConstants.HistoryPruneEpochs)]
    [TestCase("\"minHistoryRetentionEpochs\": 0", 0UL)]
    [TestCase("\"minHistoryRetentionEpochs\": 4294967295", (ulong)uint.MaxValue)]
    [TestCase("\"minHistoryRetentionEpochs\": \"0xffffffff\"", (ulong)uint.MaxValue)]
    public void Loads_minimum_history_retention(string configExtra, ulong expected)
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: configExtra);
        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.MinHistoryRetentionEpochs, Is.EqualTo(expected));
            Assert.That(provider.GenesisSpec.MinHistoryRetentionEpochs, Is.EqualTo(expected));
        }
    }

    [Test]
    public void Rejects_invalid_minimum_history_retention([Values("-1", "1.5", "true", "[]", "{}", "\"invalid\"", "4294967296", "\"0x100000000\"", "18446744073709551615")] string value) =>
        Assert.That(() => LoadStandardGethGenesis(configExtra: $"\"minHistoryRetentionEpochs\": {value}"), Throws.TypeOf<InvalidDataException>());

    /// <summary>
    /// Returns EIP numbers newly enabled by <paramref name="fork"/> compared to its <paramref name="parent"/>.
    /// </summary>
    private static IEnumerable<string> GetNewlyEnabledEips(NamedReleaseSpec fork, NamedReleaseSpec parent)
    {
        foreach (PropertyInfo prop in fork.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            bool isEipActivation = prop.PropertyType == typeof(bool) && prop.Name.StartsWith("IsEip") && prop.Name.EndsWith("Enabled");
            if (isEipActivation)
            {
                bool value = (bool)prop.GetValue(fork)!;
                bool parentValue = (bool)prop.GetValue(parent)!;
                if (value && !parentValue)
                {
                    yield return prop.Name["IsEip".Length..^"Enabled".Length];
                }
            }
        }
    }

    /// <summary>
    /// Returns all concrete <see cref="NamedReleaseSpec"/> instances with their parents.
    /// </summary>
    private static IEnumerable<(Type type, NamedReleaseSpec instance)> GetAllForkInstances()
    {
        static IEnumerable<Type> GetNameReleaseSpecs() => typeof(NamedReleaseSpec).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(NamedReleaseSpec))
                        && t is { IsAbstract: false, IsGenericType: false }
                        && t.Namespace == typeof(NamedReleaseSpec).Namespace);

        // Only mainnet forks — exclude network-specific variants (e.g. GnosisForks)
        foreach (Type type in GetNameReleaseSpecs())
        {
            PropertyInfo? instanceProp = type.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            if (instanceProp is not null)
            {
                NamedReleaseSpec instance = (NamedReleaseSpec)instanceProp.GetValue(null)!;
                yield return (type, instance);
            }
        }
    }

    /// <summary>Whether <paramref name="prop"/> has the shape of a <c>{Name}{suffix}</c> fork label.</summary>
    private static bool IsForkLabel(PropertyInfo prop, string suffix) =>
        prop.PropertyType == typeof(ulong?) && prop.Name.EndsWith(suffix, StringComparison.Ordinal);

    /// <summary>Returns the fork class <paramref name="prop"/> actually labels, or <c>null</c> for none.</summary>
    /// <remarks>Read back from the key the property writes, because a property may route to a fork class
    /// its own name doesn't spell (<c>petersburgBlock</c>, <c>daoForkBlock</c>).</remarks>
    private static string? RoutedForkName(PropertyInfo prop, bool isTime)
    {
        GethGenesisConfigJson probe = new();
        prop.SetValue(probe, (ulong?)1);
        IHasNamedForks named = probe;
        IReadOnlyDictionary<string, ulong>? written = isTime ? named.NamedForkTimestamps : named.NamedForkBlocks;
        return written?.Keys.SingleOrDefault();
    }

    /// <summary>
    /// Discovers all forks with matching activation properties on <see cref="GethGenesisConfigJson"/>:
    /// <c>{Name}Time</c> for timestamp forks, <c>{Name}Block</c> for block forks, both <c>ulong?</c>.
    /// </summary>
    /// <remarks>
    /// A property may route to a fork class its own name doesn't spell, so the fork is read back from the
    /// key the property writes rather than from its name.
    /// </remarks>
    private static List<ForkActivationInfo> DiscoverGethForks()
    {
        static (Type type, NamedReleaseSpec instance) FindFork((Type type, NamedReleaseSpec instance)[] forks, string name) =>
            forks.FirstOrDefault(f => f.type.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        Type configType = typeof(GethGenesisConfigJson);
        (Type type, NamedReleaseSpec instance)[] allForks = GetAllForkInstances().ToArray();
        List<ForkActivationInfo> result = [];
        long value = 1;

        foreach (PropertyInfo prop in configType.GetProperties())
        {
            bool isTime = IsForkLabel(prop, "Time");

            if (isTime || IsForkLabel(prop, "Block"))
            {
                string transitionSuffix = isTime ? "TransitionTimestamp" : "Transition";
                string? forkName = RoutedForkName(prop, isTime);
                (Type type, NamedReleaseSpec instance) match = forkName is null ? default : FindFork(allForks, forkName);
                if (match.instance?.Parent is not null)
                {
                    string gethConfigName = char.ToLowerInvariant(prop.Name[0]) + prop.Name[1..];
                    result.Add(new(match.instance, match.instance.Parent, gethConfigName, value, transitionSuffix));
                    value++;
                }
            }
        }

        return result;
    }

    [Test]
    public void GethGenesisConfigJson_and_fork_classes_are_in_sync()
    {
        Type configType = typeof(GethGenesisConfigJson);
        (Type type, NamedReleaseSpec instance)[] allForks = GetAllForkInstances().ToArray();
        List<string> mismatches = [];
        int configPropsChecked = 0;
        int forkClassesChecked = 0;

        // Every *Time and *Block property must label a fork class
        HashSet<string> forksWithLabel = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (PropertyInfo prop in configType.GetProperties())
        {
            bool isTime = IsForkLabel(prop, "Time");
            if (!isTime && !IsForkLabel(prop, "Block")) continue;

            configPropsChecked++;
            if (ConfigPropsWithoutForkClass.Contains(prop.Name)) continue;

            string? forkName = RoutedForkName(prop, isTime);
            if (forkName is not null && allForks.Any(f => f.type.Name.Equals(forkName, StringComparison.OrdinalIgnoreCase)))
            {
                forksWithLabel.Add(forkName);
            }
            else
            {
                mismatches.Add($"GethGenesisConfigJson.{prop.Name} has no matching fork class");
            }
        }

        // Every fork class that introduces EIPs must carry one of those labels
        foreach ((Type type, NamedReleaseSpec instance) in allForks)
        {
            if (instance.Parent is not null && !ForkClassesWithoutConfigProp.Contains(type.Name) && GetNewlyEnabledEips(instance, instance.Parent).Any())
            {
                forkClassesChecked++;
                if (!forksWithLabel.Contains(type.Name))
                {
                    mismatches.Add($"Fork class {type.Name} introduces EIPs but no GethGenesisConfigJson property labels it");
                }
            }
        }

        TestContext.Out.WriteLine($"Checked {configPropsChecked} config properties and {forkClassesChecked} fork classes with EIPs");
        Assert.That(mismatches, Is.Empty, string.Join("\n", mismatches));
    }

    [Test]
    public void LoadParameters_maps_all_fork_eips()
    {
        static bool SharesNoEipWithAnotherLabel(ForkActivationInfo fork) => fork.Fork is not (Eip4758Prototype or Eip8483Prototype);
        List<ForkActivationInfo> forks = [.. DiscoverGethForks().Where(SharesNoEipWithAnotherLabel)];
        Assert.That(forks, Is.Not.Empty);

        // Build genesis with distinct activation values — bypass LoadStandardGethGenesis
        // to avoid hardcoded eip150Block/eip155Block/eip158Block that would shadow fork-named properties
        string configEntries = string.Join(", ", forks.Select(f => $"\"{f.GethConfigName}\": {f.ActivationValue}"));
        ChainSpec chainSpec = LoadFromString($$"""
            {
              "config": {
                "chainId": 1,
                {{configEntries}},
                "terminalTotalDifficulty": "0x0"
              },
              "difficulty": "0x1",
              "gasLimit": "0x8000000",
              "alloc": {}
            }
            """);

        List<string> mismatches = [];
        Type paramsType = chainSpec.Parameters.GetType();
        int eipCount = 0;

        foreach (ForkActivationInfo forkInfo in forks)
        {
            int forkEipCount = 0;
            foreach (string eipNumber in GetNewlyEnabledEips(forkInfo.Fork, forkInfo.Parent))
            {
                if (!EipsWithNonStandardMapping.Contains(eipNumber))
                {
                    forkEipCount++;
                    string transitionProp = $"Eip{eipNumber}{forkInfo.TransitionSuffix}";
                    PropertyInfo? paramProp = paramsType.GetProperty(transitionProp);

                    if (paramProp is not null)
                    {
                        object? actual = paramProp.GetValue(chainSpec.Parameters);
                        long? actualValue = actual is ulong u ? (long)u : (long?)actual;
                        if (actualValue != forkInfo.ActivationValue)
                        {
                            mismatches.Add($"{forkInfo.GethConfigName}: {transitionProp} expected {forkInfo.ActivationValue}, got {actualValue}");
                        }
                    }
                    else
                    {
                        mismatches.Add($"{forkInfo.GethConfigName}: IsEip{eipNumber}Enabled has no matching {transitionProp} in ChainParameters");
                    }
                }
            }

            eipCount += forkEipCount;
            TestContext.Out.WriteLine($"{forkInfo.GethConfigName}: {forkEipCount} EIPs verified");
        }

        TestContext.Out.WriteLine($"Total: {forks.Count} forks, {eipCount} EIP mappings verified");

        Assert.That(mismatches, Is.Empty, "GethGenesisLoader.LoadParameters must map every EIP from Fork classes.\n" +
            "If a new EIP was added to a Fork class, update LoadParameters to set its transition timestamp.\n" +
            string.Join("\n", mismatches));
    }

    // Each label turns on a request EIP: Prague through EIP-6110/7002/7251, Heze/EIP-8483 itself, and EIP-8282 with Amsterdam.
    [Test]
    public void Genesis_requests_hash_follows_request_activation(
        [Values("pragueTime", "hezeTime", "eip8483PrototypeTime", "amsterdamTime")] string label,
        [Values(0UL, 1UL)] ulong transitionTimestamp)
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}, \"cancunTime\": 0, \"{label}\": {transitionTimestamp}", timestamp: 0);
        bool activeAtGenesis = transitionTimestamp == 0;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ChainSpecBasedSpecProvider(chainSpec).GenesisSpec.RequestsEnabled, Is.EqualTo(activeAtGenesis));
            Assert.That(chainSpec.Genesis?.Header.RequestsHash, Is.EqualTo(activeAtGenesis ? ExecutionRequestExtensions.EmptyRequestsHash : null));
            Assert.That(DecodedGenesisHeaderIsValid(chainSpec, out string? error), Is.True, error);
        }
    }

    /// <summary>Validates the genesis header of <paramref name="chainSpec"/> as a peer gets it: RLP-encoded, decoded, then checked against the chain's spec.</summary>
    internal static bool DecodedGenesisHeaderIsValid(ChainSpec chainSpec, out string? error)
    {
        BlockHeader genesis = chainSpec.Genesis?.Header ?? throw new AssertionException("The chain spec has no genesis.");
        BlockHeader decoded = Rlp.Decode<BlockHeader>(Rlp.Encode(genesis)) ?? throw new AssertionException("The genesis header did not decode.");
        HeaderValidator validator = new(Substitute.For<IBlockTree>(), Substitute.For<ISealValidator>(), new ChainSpecBasedSpecProvider(chainSpec), LimboLogs.Instance);
        return validator.ValidateOrphaned(decoded, out error);
    }

    [Test]
    public void BogotaDevnet2Time_schedules_the_eips_bogota_devnet_2_adds()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}, \"bogotaDevnet2Time\": 26, \"terminalTotalDifficulty\": \"0x0\"");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.Eip8253TransitionTimestamp, Is.EqualTo(26));
            Assert.That(chainSpec.Parameters.Eip4758TransitionTimestamp, Is.EqualTo(26));
            Assert.That(chainSpec.Parameters.Eip8298TransitionTimestamp, Is.EqualTo(26));
            Assert.That(chainSpec.Parameters.Eip8151TransitionTimestamp, Is.EqualTo(26));
            Assert.That(chainSpec.Parameters.Eip8141TransitionTimestamp, Is.Null);
        }
    }

    [Test]
    public void HezeTime_schedules_pq_registration_requests_before_bogotaTime()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}, \"cancunTime\": 0, \"amsterdamTime\": 10, \"hezeTime\": 15, \"bogotaTime\": 20, \"terminalTotalDifficulty\": \"0x0\"");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.Eip8483TransitionTimestamp, Is.EqualTo(15));
            Assert.That(chainSpec.HezeTimestamp, Is.EqualTo(15));
            Assert.That(chainSpec.BogotaTimestamp, Is.EqualTo(20));
            Assert.That(chainSpec.Parameters.Eip7805TransitionTimestamp, Is.Null);
            Assert.That(chainSpec.Parameters.Eip8141TransitionTimestamp, Is.Null);
        }

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        IReleaseSpec before = provider.GetSpec(ForkActivation.TimestampOnly(14));
        IReleaseSpec heze = provider.GetSpec(ForkActivation.TimestampOnly(15));
        IReleaseSpec bogota = provider.GetSpec(ForkActivation.TimestampOnly(20));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.IsEip8483Enabled, Is.False);
            Assert.That(before.Name, Is.EqualTo("Amsterdam"));
            Assert.That(heze.IsEip8483Enabled, Is.True);
            Assert.That(heze.Name, Is.EqualTo("Heze"));
            Assert.That(heze.Eip8483ValidatorContractAddress, Is.EqualTo(Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress));
            Assert.That(heze.Eip8483BuilderContractAddress, Is.EqualTo(Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress));
            Assert.That(heze.InclusionListsEnabled, Is.False);
            Assert.That(bogota.IsEip8483Enabled, Is.True);
            Assert.That(bogota.Name, Is.EqualTo("Bogota"));
            Assert.That(bogota.InclusionListsEnabled, Is.False);
        }
    }

    private const string HezeOverrideForks = ForksThroughShanghaiAtGenesis + ", \"cancunTime\": 0, \"amsterdamTime\": 10";

    [TestCase(HezeOverrideForks)]
    [TestCase(HezeOverrideForks + ", \"hezeTime\": 30")]
    public void Heze_override_replaces_the_geth_genesis_time(string configExtra)
    {
        ChainSpec chainSpec = LoadWithHezeOverride(BuildStandardGethGenesisJson(configExtra: configExtra), 20);

        AssertHezeActivatesAt20(chainSpec);
    }

    [TestCase(HezeOverrideForks, 5UL, "amsterdamTime enabled at timestamp 10, but hezeTime enabled at timestamp 5")]
    [TestCase(HezeOverrideForks + ", \"bogotaTime\": 15", 20UL, "hezeTime enabled at timestamp 20, but bogotaTime enabled at timestamp 15")]
    public void Heze_override_out_of_order_is_rejected(string configExtra, ulong overrideTimestamp, string expectedError) =>
        Assert.That(() => LoadWithHezeOverride(BuildStandardGethGenesisJson(configExtra: configExtra), overrideTimestamp),
            Throws.InstanceOf<InvalidDataException>().With.Message.Contains(expectedError));

    [TestCase("")]
    [TestCase(", \"heze\": \"0x1e\"")]
    public void Heze_override_replaces_the_parity_label(string extraParams)
    {
        string json = $$"""
            {
                "name": "Test",
                "engine": { "NethDev": {} },
                "params": { "networkID": "1", "shanghai": "0x0", "cancun": "0x0"{{extraParams}} },
                "genesis": {
                    "seal": { "ethereum": { "nonce": "0x0", "mixHash": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
                    "difficulty": "0x1",
                    "gasLimit": "0x1000000",
                    "timestamp": "0x0"
                }
            }
            """;

        AssertHezeActivatesAt20(LoadWithHezeOverride(json, 20));
    }

    private static ChainSpec LoadWithHezeOverride(string json, ulong timestamp)
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        return new AutoDetectingChainSpecLoader(new EthereumJsonSerializer(), LimboLogs.Instance, timestamp).Load(stream);
    }

    private static void AssertHezeActivatesAt20(ChainSpec chainSpec)
    {
        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(19)).IsEip8483Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(20)).IsEip8483Enabled, Is.True);
        }
    }

    [Test]
    public void BogotaTime_schedules_a_timestamp_without_enabling_Eip7805()
    {
        ChainSpec chainSpec = LoadStandardGethGenesis(configExtra: $"{ForksThroughShanghaiAtGenesis}, \"bogotaTime\": 26, \"terminalTotalDifficulty\": \"0x0\"");
        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.BogotaTransitionTimestamp, Is.EqualTo(26));
            Assert.That(chainSpec.BogotaTimestamp, Is.EqualTo(26));
            Assert.That(provider.TransitionActivations, Does.Contain(new ForkActivation(0, 26)));
            Assert.That(provider.TransitionActivations.Count(static activation => activation.Timestamp == 26), Is.EqualTo(1));
            Assert.That(provider.GetSpec(new ForkActivation(0, 26)).IsEip7805Enabled, Is.False);
            Assert.That(provider.GetSpec(new ForkActivation(0, 26)).Name, Is.EqualTo("Bogota"));
        }
    }

    public static IEnumerable<TestCaseData> HoodiEip7949Activations
    {
        get
        {
            // Genesis
            yield return new TestCaseData(new ForkActivation(0, HoodiSpecProvider.GenesisTimestamp)) { TestName = "EIP7949_Genesis" };

            // Each transition + a "before" case for transitions with distinct timestamps
            ForkActivation[] transitions = HoodiSpecProvider.Instance.TransitionActivations;
            for (int i = 0; i < transitions.Length; i++)
            {
                ForkActivation activation = transitions[i];
                ulong? prevTimestamp = i > 0 ? transitions[i - 1].Timestamp : HoodiSpecProvider.GenesisTimestamp;

                if (activation.Timestamp > prevTimestamp)
                {
                    yield return new TestCaseData(new ForkActivation(activation.BlockNumber, activation.Timestamp!.Value - 1)) { TestName = $"EIP7949_Before_{activation.BlockNumber}" };
                }

                yield return new TestCaseData(activation) { TestName = $"EIP7949_At_{activation.BlockNumber}" };
            }

            // Future — well past the last transition
            ForkActivation last = transitions[^1];
            yield return new TestCaseData(new ForkActivation(last.BlockNumber + 1, last.Timestamp!.Value + 100_000_000)) { TestName = "EIP7949_Future" };
        }
    }

    [TestCaseSource(nameof(HoodiEip7949Activations))]
    public void Hoodi_eip7949_matches_HoodiSpecProvider(ForkActivation forkActivation)
    {
        ChainSpec chainSpec = LoadHoodiChainSpec();
        ChainSpecBasedSpecProvider provider = new(chainSpec);
        ISpecProvider hardCodedSpec = HoodiSpecProvider.Instance;

        IReleaseSpec expectedSpec = hardCodedSpec.GetSpec(forkActivation);
        IReleaseSpec actualSpec = provider.GetSpec(forkActivation);

        PropertyInfo[] properties = typeof(IReleaseSpec).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        List<string> differences = [];

        foreach (PropertyInfo property in properties)
        {
            // Skip collection types (reference equality would always differ)
            bool propertyTypeIsValueType = property.PropertyType.IsValueType || property.PropertyType == typeof(Address);

            // These are mainnet-specific constants baked into fork classes (e.g. Shanghai sets
            // WithdrawalTimestamp = MainnetSpecProvider.ShanghaiBlockTimestamp) that the
            // chainspec-based provider doesn't replicate — expected divergence, not a bug.
            bool skippedProperties = property.Name is nameof(IReleaseSpec.DifficultyBombDelay) or nameof(IReleaseSpec.WithdrawalTimestamp) or nameof(IReleaseSpec.Eip4844TransitionTimestamp);

            if (propertyTypeIsValueType && !skippedProperties)
            {
                object? expectedValue = property.GetValue(expectedSpec);
                object? actualValue = property.GetValue(actualSpec);
                if (!Equals(expectedValue, actualValue))
                {
                    differences.Add($"{property.Name}: expected {expectedValue}, actual {actualValue}");
                }
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(differences, Is.Empty, $"at activation {forkActivation}, the following properties differ:\n{string.Join("\n", differences)}");

            Assert.That(provider.ChainId, Is.EqualTo(hardCodedSpec.ChainId));
            Assert.That(provider.NetworkId, Is.EqualTo(hardCodedSpec.NetworkId));
            Assert.That(provider.TerminalTotalDifficulty, Is.EqualTo(hardCodedSpec.TerminalTotalDifficulty));
        }
    }
}
