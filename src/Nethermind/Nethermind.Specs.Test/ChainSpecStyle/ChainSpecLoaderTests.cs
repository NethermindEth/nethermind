// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Nethermind.Consensus.Ethash;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.ChainSpecStyle.Json;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Specs.Test.ChainSpecStyle;

[Parallelizable(ParallelScope.All)]
public class ChainSpecLoaderTests
{
    [TestCase("foundation.json")]
    public void Built_in_chain_spec_resource_is_embedded_in_specs_assembly(string fileName)
    {
        using Stream? resource = typeof(ChainSpecFileLoader).Assembly.GetManifestResourceStream($"Nethermind.Specs.chainspec.{fileName}");

        Assert.That(resource, Is.Not.Null);
    }

    private static ChainSpec LoadChainSpec(string path)
    {
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        ChainSpec chainSpec = loader.LoadEmbeddedOrFromFile(path);
        return chainSpec;
    }

    [Test]
    public void Can_load_mainnet()
    {
        new EthashChainSpecEngineParameters();
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "../../../../", "Chains/foundation.json");
        ChainSpec chainSpec = LoadChainSpec(path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ChainSpecBasedSpecProvider(chainSpec).GenesisSpec.ForkBaseFee, Is.EqualTo(1.GWei), $"fork base fee");
            Assert.That(chainSpec.Parameters.MinHistoryRetentionEpochs, Is.EqualTo(HistoryRetentionConstants.MinEpochsForBlockRequests));
            Assert.That(chainSpec.NetworkId, Is.EqualTo(1), $"{nameof(chainSpec.NetworkId)}");
            Assert.That(chainSpec.Name, Is.EqualTo("Ethereum"), nameof(chainSpec.Name));
            Assert.That(chainSpec.SealEngineType, Is.EqualTo(SealEngineType.Ethash), "engine");

            Assert.That(chainSpec.HomesteadBlockNumber, Is.EqualTo(MainnetSpecProvider.HomesteadBlockNumber));
            Assert.That(chainSpec.DaoForkBlockNumber, Is.EqualTo(1920000));
            Assert.That(chainSpec.TangerineWhistleBlockNumber, Is.EqualTo(MainnetSpecProvider.TangerineWhistleBlockNumber));
            Assert.That(chainSpec.SpuriousDragonBlockNumber, Is.EqualTo(MainnetSpecProvider.SpuriousDragonBlockNumber));
            Assert.That(chainSpec.ByzantiumBlockNumber, Is.EqualTo(MainnetSpecProvider.ByzantiumBlockNumber));
            Assert.That(chainSpec.ConstantinopleBlockNumber, Is.EqualTo(MainnetSpecProvider.ConstantinopleFixBlockNumber));
            Assert.That(chainSpec.ConstantinopleFixBlockNumber, Is.EqualTo(MainnetSpecProvider.ConstantinopleFixBlockNumber));
            Assert.That(chainSpec.IstanbulBlockNumber, Is.EqualTo(MainnetSpecProvider.IstanbulBlockNumber));
            Assert.That(chainSpec.MuirGlacierNumber, Is.EqualTo(MainnetSpecProvider.MuirGlacierBlockNumber));
            Assert.That(chainSpec.BerlinBlockNumber, Is.EqualTo(MainnetSpecProvider.BerlinBlockNumber));
            Assert.That(chainSpec.LondonBlockNumber, Is.EqualTo(MainnetSpecProvider.LondonBlockNumber));
            Assert.That(chainSpec.ArrowGlacierBlockNumber, Is.EqualTo(MainnetSpecProvider.ArrowGlacierBlockNumber));
            Assert.That(chainSpec.GrayGlacierBlockNumber, Is.EqualTo(MainnetSpecProvider.GrayGlacierBlockNumber));
            Assert.That(chainSpec.ShanghaiTimestamp, Is.EqualTo(MainnetSpecProvider.ShanghaiBlockTimestamp));
            Assert.That(chainSpec.ShanghaiTimestamp, Is.EqualTo(MainnetSpecProvider.Instance.TimestampFork));
            Assert.That(chainSpec.Parameters.ZeroNonceStorageAccounts, Is.EqualTo(Eip8253TestData.MainnetAccounts.ToArray()), "EIP-8253 accounts");
        }
    }

    [Test]
    public void Can_load_spaceneth()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "../../../../", "Chains/spaceneth.json");
        ChainSpec chainSpec = LoadChainSpec(path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.NetworkId, Is.EqualTo(99), $"{nameof(chainSpec.NetworkId)}");
            Assert.That(chainSpec.Name, Is.EqualTo("Spaceneth"), $"{nameof(chainSpec.Name)}");
            Assert.That(chainSpec.DataDir, Is.EqualTo("spaceneth"), $"{nameof(chainSpec.Name)}");
            Assert.That(chainSpec.SealEngineType, Is.EqualTo(SealEngineType.NethDev), "engine");

            Assert.That(chainSpec.HomesteadBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.DaoForkBlockNumber, Is.EqualTo(null));
            Assert.That(chainSpec.TangerineWhistleBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.SpuriousDragonBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.ByzantiumBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.ConstantinopleBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.ConstantinopleFixBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.IstanbulBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.MuirGlacierNumber, Is.EqualTo(null));
            Assert.That(chainSpec.BerlinBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.LondonBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.ArrowGlacierBlockNumber, Is.EqualTo(null));
            Assert.That(chainSpec.GrayGlacierBlockNumber, Is.EqualTo(null));
        }
    }

    [Test]
    public void Can_load_sepolia()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "../../../../", "Chains/sepolia.json");
        ChainSpec chainSpec = LoadChainSpec(path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.NetworkId, Is.EqualTo(11155111), $"{nameof(chainSpec.NetworkId)}");
            Assert.That(chainSpec.Name, Is.EqualTo("Sepolia Testnet"), nameof(chainSpec.Name));
            Assert.That(chainSpec.SealEngineType, Is.EqualTo(SealEngineType.Ethash), "engine");
            Assert.That(chainSpec.Bootnodes, Has.Length.EqualTo(5), nameof(chainSpec.Bootnodes));

            Assert.That(chainSpec.LondonBlockNumber, Is.EqualTo(0L));
            Assert.That(chainSpec.ShanghaiTimestamp, Is.EqualTo(1677557088));
            Assert.That(chainSpec.Parameters.MinHistoryRetentionEpochs, Is.EqualTo(HistoryRetentionConstants.HistoryPruneEpochs), "Glamsterdam is live");
        }
    }

    [Test]
    public void Can_load_hoodi()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "../../../../", "Chains/hoodi.json");
        ChainSpec chainSpec = LoadChainSpec(path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.NetworkId, Is.EqualTo(560048), $"{nameof(chainSpec.NetworkId)}");
            Assert.That(chainSpec.SealEngineType, Is.EqualTo(SealEngineType.Ethash), "engine");

            Assert.That(chainSpec.DaoForkBlockNumber, Is.EqualTo(null));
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
            Assert.That(chainSpec.PragueTimestamp, Is.EqualTo(HoodiSpecProvider.PragueTimestamp));
        }
    }

    [Test]
    public void Can_load_posdao_with_openethereum_pricing_transitions()
    {
        // TODO: modexp 2565
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "Specs/posdao.json");
        ChainSpec chainSpec = LoadChainSpec(path);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chainSpec.Parameters.Eip152Transition, Is.EqualTo(15));
            Assert.That(chainSpec.Parameters.Eip1108Transition, Is.EqualTo(10));
        }
    }

    [Test]
    public void Can_load_builtin_without_pricing()
    {
        const string json = """
            {
                "name": "Test",
                "engine": { "NethDev": {} },
                "params": { "networkID": "1" },
                "genesis": {
                    "seal": { "ethereum": { "nonce": "0x0", "mixHash": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
                    "difficulty": "0x1",
                    "gasLimit": "0x1000000",
                    "timestamp": "0x0"
                },
                "accounts": {
                    "0000000000000000000000000000000000000005": {
                        "builtin": { "name": "modexp" }
                    }
                }
            }
            """;

        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        ChainSpec chainSpec = new ChainSpecLoader(new EthereumJsonSerializer(), LimboLogs.Instance).Load(stream);

        Assert.That(chainSpec.Parameters.Eip2565Transition, Is.Null);
    }

    [Test]
    public void Can_load_explicit_null_blob_schedule()
    {
        const string json = """
            {
                "name": "Test",
                "engine": { "NethDev": {} },
                "params": { "networkID": "1", "blobSchedule": null },
                "genesis": {
                    "seal": { "ethereum": { "nonce": "0x0", "mixHash": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
                    "difficulty": "0x1",
                    "gasLimit": "0x1000000",
                    "timestamp": "0x0"
                }
            }
            """;

        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        ChainSpec chainSpec = new ChainSpecLoader(new EthereumJsonSerializer(), LimboLogs.Instance).Load(stream);

        Assert.That(chainSpec.Parameters.BlobSchedule, Is.Empty);
    }

    [Test]
    public void Bal_retention_floor_defaults_to_history_prune_epochs()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "../../../../", "Chains/spaceneth.json");
        using MemoryStream gethGenesis = new(Encoding.UTF8.GetBytes("""{ "config": { "chainId": 1 }, "difficulty": "0x1", "gasLimit": "0x8000000", "alloc": {} }"""));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(LoadChainSpec(path).Parameters.MinBalRetentionEpochs, Is.EqualTo(HistoryRetentionConstants.HistoryPruneEpochs), "chainspec");
            Assert.That(new GethGenesisLoader(new EthereumJsonSerializer()).Load(gethGenesis).Parameters.MinBalRetentionEpochs, Is.EqualTo(HistoryRetentionConstants.HistoryPruneEpochs), "geth genesis");
            Assert.That(Olympic.Instance.MinBalRetentionEpochs, Is.EqualTo(HistoryRetentionConstants.HistoryPruneEpochs), "built-in forks");
        }
    }

    /// <summary>Shanghai's PUSH0 and withdrawals and Cancun's header fields at genesis, which EIP-8483 needs at or before it.</summary>
    private const string Eip8483PrerequisitesAtGenesis = "\"eip3855TransitionTimestamp\": \"0x0\", \"eip4895TransitionTimestamp\": \"0x0\", \"eip4844TransitionTimestamp\": \"0x0\", \"eip4788TransitionTimestamp\": \"0x0\",";

    private const string Push0At16 = "\"eip3855TransitionTimestamp\": \"0x10\",";
    private const string WithdrawalsAt16 = "\"eip4895TransitionTimestamp\": \"0x10\",";
    private const string BlobGasAt16 = "\"eip4844TransitionTimestamp\": \"0x10\",";
    private const string BeaconRootAt16 = "\"eip4788TransitionTimestamp\": \"0x10\",";

    [TestCase(10UL, 10UL, 10UL, null)]
    [TestCase(10UL, 10UL, 5UL, null)]
    [TestCase(10UL, 10UL, 20UL, "eip7805Prototype enabled at timestamp 10, but EIP-7843 enabled at timestamp 20")]
    [TestCase(10UL, 10UL, null, "eip7805Prototype enabled, but EIP-7843 is not enabled")]
    [TestCase(10UL, 20UL, 10UL, "eip7805Prototype enabled at timestamp 10, but amsterdam enabled at timestamp 20")]
    [TestCase(10UL, null, 10UL, "eip7805Prototype enabled, but amsterdam is not enabled")]
    [TestCase(null, 20UL, null, null)]
    public void Eip7805_prototype_must_follow_amsterdam_in_named_fork_labels(
        ulong? eip7805Timestamp, ulong? amsterdamTimestamp, ulong? eip7843Timestamp, string? expectedError)
    {
        string eip7805 = eip7805Timestamp is { } eip7805Value ? $", \"eip7805Prototype\": \"0x{eip7805Value:x}\"" : "";
        string eip7928 = amsterdamTimestamp is { } amsterdamValue ? $", \"eip7928TransitionTimestamp\": \"0x{amsterdamValue:x}\"" : "";
        string eip7843 = eip7843Timestamp is { } eip7843Value ? $", \"eip7843TransitionTimestamp\": \"0x{eip7843Value:x}\"" : "";
        string json = $$"""
            {
                "name": "Test",
                "engine": { "NethDev": {} },
                "params": { "networkID": "1"{{eip7805}}{{eip7928}}{{eip7843}} },
                "genesis": {
                    "seal": { "ethereum": { "nonce": "0x0", "mixHash": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
                    "difficulty": "0x1",
                    "gasLimit": "0x1000000",
                    "timestamp": "0x0"
                }
            }
            """;

        Assert.That(() => LoadChainSpecFromString(json), expectedError is null
            ? Throws.Nothing
            : Throws.InstanceOf<InvalidDataException>().With.Message.Contains($"Unsupported fork ordering: {expectedError}"));
    }

    private static ChainSpec LoadChainSpecFromString(string json)
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        return new ChainSpecLoader(new EthereumJsonSerializer(), LimboLogs.Instance).Load(stream);
    }

    /// <summary>Loads a chain spec whose genesis, at timestamp 0, follows <paramref name="transitionParam"/> set to <paramref name="transitionTimestamp"/>.</summary>
    private static ChainSpec LoadChainSpecWithTransition(string transitionParam, ulong transitionTimestamp, string extraParams = "")
    {
        string json = $$"""
            {
                "name": "Test",
                "engine": { "NethDev": {} },
                "params": { "networkID": "1", {{extraParams}} "{{transitionParam}}": "0x{{transitionTimestamp:x}}" },
                "genesis": {
                    "seal": { "ethereum": { "nonce": "0x0", "mixHash": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
                    "difficulty": "0x1",
                    "gasLimit": "0x1000000",
                    "timestamp": "0x0"
                }
            }
            """;
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        return new ChainSpecLoader(new EthereumJsonSerializer(), LimboLogs.Instance).Load(stream);
    }

    [Test]
    public void Genesis_requests_hash_matches_builder_request_activation([Values(0ul, 1ul)] ulong transitionTimestamp)
    {
        ChainSpec chainSpec = LoadChainSpecWithTransition("eip8282TransitionTimestamp", transitionTimestamp);
        bool activeAtGenesis = transitionTimestamp == 0;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ChainSpecBasedSpecProvider(chainSpec).GenesisSpec.IsEip8282Enabled, Is.EqualTo(activeAtGenesis));
            Assert.That(chainSpec.Genesis!.Header.RequestsHash, Is.EqualTo(activeAtGenesis ? ExecutionRequestExtensions.EmptyRequestsHash : null));
        }
    }

    [Test]
    public void Genesis_requests_hash_matches_pq_registration_request_activation([Values(0ul, 1ul)] ulong transitionTimestamp)
    {
        ChainSpec chainSpec = LoadChainSpecWithTransition("eip8483TransitionTimestamp", transitionTimestamp, Eip8483PrerequisitesAtGenesis);
        bool activeAtGenesis = transitionTimestamp == 0;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ChainSpecBasedSpecProvider(chainSpec).GenesisSpec.IsEip8483Enabled, Is.EqualTo(activeAtGenesis));
            Assert.That(chainSpec.Genesis?.Header.RequestsHash, Is.EqualTo(activeAtGenesis ? ExecutionRequestExtensions.EmptyRequestsHash : null));
            Assert.That(GethGenesisLoaderTests.DecodedGenesisHeaderIsValid(chainSpec, out string? error), Is.True, error);
        }
    }

    [TestCase("eip8483Prototype", "")]
    [TestCase("EIP8483Prototype", "\"bogota\": \"0x10\",")]
    public void Rejects_retired_eip8483_prototype(string label, string extraParams) =>
        Assert.That(() => LoadChainSpecWithTransition(label, 16, extraParams),
            Throws.InstanceOf<InvalidDataException>().With.Message.Contains("eip8483Prototype is no longer supported, use bogota; if both are set, check which timestamp is correct"));

    [TestCase("eip8483TransitionTimestamp", "", "Shanghai (EIP-3855) not enabled, but EIP-8483 enabled at timestamp 16")]
    [TestCase("bogota", "", "Shanghai (EIP-3855) not enabled, but EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", WithdrawalsAt16 + BlobGasAt16 + BeaconRootAt16, "Shanghai (EIP-3855) not enabled, but EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", Push0At16 + BlobGasAt16 + BeaconRootAt16, "Shanghai (EIP-4895) not enabled, but EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", Push0At16 + WithdrawalsAt16 + BeaconRootAt16, "Cancun (EIP-4844) not enabled, but EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", Push0At16 + WithdrawalsAt16 + BlobGasAt16, "Cancun (EIP-4788) not enabled, but EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", "\"eip3855TransitionTimestamp\": \"0x20\"," + WithdrawalsAt16 + BlobGasAt16 + BeaconRootAt16, "Shanghai (EIP-3855) enabled at timestamp 32, but EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", Push0At16 + "\"eip4895TransitionTimestamp\": \"0x20\"," + BlobGasAt16 + BeaconRootAt16, "Shanghai (EIP-4895) enabled at timestamp 32, but EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", Push0At16 + WithdrawalsAt16 + "\"eip4844TransitionTimestamp\": \"0x20\"," + BeaconRootAt16, "Cancun (EIP-4844) enabled at timestamp 32, but EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", Push0At16 + WithdrawalsAt16 + BlobGasAt16 + "\"eip4788TransitionTimestamp\": \"0x20\",", "Cancun (EIP-4788) enabled at timestamp 32, but EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", "\"eip3855Transition\": \"0x5\"," + WithdrawalsAt16 + BlobGasAt16 + BeaconRootAt16, "Shanghai (EIP-3855) enabled at block 5, which cannot be ordered against EIP-8483 enabled at timestamp 16")]
    [TestCase("eip8483TransitionTimestamp", "\"eip3855Transition\": \"0x0\"," + WithdrawalsAt16 + BlobGasAt16 + BeaconRootAt16, null)]
    [TestCase("eip8483TransitionTimestamp", Push0At16 + WithdrawalsAt16 + "\"eip4844Transition\": \"0x0\"," + BeaconRootAt16, null)]
    [TestCase("eip8483TransitionTimestamp", Push0At16 + WithdrawalsAt16 + BlobGasAt16 + BeaconRootAt16, null)]
    public void Eip8483_needs_its_prerequisites_at_or_before_it(string transitionParam, string prerequisiteParams, string? expectedError) =>
        Assert.That(() => LoadChainSpecWithTransition(transitionParam, 0x10, prerequisiteParams), expectedError is null
            ? Throws.Nothing
            : Throws.InstanceOf<InvalidDataException>().With.Message.Contains($"Unsupported fork ordering: {expectedError}"));

    [Test]
    public void Eip8483_contract_addresses_come_from_the_chainspec_or_default_to_the_predeploys([Values] bool configured)
    {
        const ulong transitionTimestamp = 0x10;
        const string validatorContract = "0x1000000000000000000000000000000000008483";
        const string builderContract = "0x2000000000000000000000000000000000008483";
        string addresses = configured
            ? $$"""
                "eip8483ValidatorContractAddress": "{{validatorContract}}", "eip8483BuilderContractAddress": "{{builderContract}}",
                """
            : string.Empty;
        ChainSpecBasedSpecProvider provider = new(LoadChainSpecWithTransition("eip8483TransitionTimestamp", transitionTimestamp, Eip8483PrerequisitesAtGenesis + addresses));
        Address expectedValidator = configured ? new Address(validatorContract) : Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress;
        Address expectedBuilder = configured ? new Address(builderContract) : Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec((1, transitionTimestamp)).Eip8483ValidatorContractAddress, Is.EqualTo(expectedValidator));
            Assert.That(provider.GetSpec((1, transitionTimestamp)).Eip8483BuilderContractAddress, Is.EqualTo(expectedBuilder));
            Assert.That(provider.GetSpec((1, transitionTimestamp - 1)).Eip8483ValidatorContractAddress, Is.Null);
            Assert.That(provider.GetSpec((1, transitionTimestamp - 1)).Eip8483BuilderContractAddress, Is.Null);
        }
    }

    [Test]
    public void Eip8116_activates_at_its_transition_timestamp()
    {
        const ulong transitionTimestamp = 0x10;
        string json = $$"""
            {
                "name": "Test",
                "engine": { "NethDev": {} },
                "params": { "networkID": "1", "eip8116TransitionTimestamp": "0x{{transitionTimestamp:x}}" },
                "genesis": {
                    "seal": { "ethereum": { "nonce": "0x0", "mixHash": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
                    "difficulty": "0x1",
                    "gasLimit": "0x1000000",
                    "timestamp": "0x0"
                }
            }
            """;
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        ChainSpecBasedSpecProvider provider = new(new ChainSpecLoader(new EthereumJsonSerializer(), LimboLogs.Instance).Load(stream));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec((1, transitionTimestamp - 1)).IsEip8116Enabled, Is.False);
            Assert.That(provider.GetSpec((1, transitionTimestamp)).IsEip8116Enabled, Is.True);
        }
    }

    [Test]
    public void Genesis_logs_bloom_is_zero_length_when_eip7668_is_active([Values(0ul, 1ul)] ulong transitionTimestamp)
    {
        ChainSpec chainSpec = LoadChainSpecWithTransition("eip7668TransitionTimestamp", transitionTimestamp);
        bool activeAtGenesis = transitionTimestamp == 0;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ChainSpecBasedSpecProvider(chainSpec).GenesisSpec.IsEip7668Enabled, Is.EqualTo(activeAtGenesis));
            Assert.That(chainSpec.Genesis!.Header.Bloom, Is.SameAs(activeAtGenesis ? Bloom.ZeroLength : Bloom.Empty));
        }
    }

    [Test]
    public void Unrecognized_engine_is_named_in_the_error()
    {
        string json = """
            {
                "name": "Test",
                "engine": { "clique": { "params": { "period": 15, "epoch": 30000 } } },
                "params": { "networkID": "1" },
                "genesis": {
                    "seal": { "ethereum": { "nonce": "0x0", "mixHash": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
                    "difficulty": "0x1",
                    "gasLimit": "0x1000000",
                    "timestamp": "0x0"
                }
            }
            """;
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        ChainSpecLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);

        Assert.That(() => loader.Load(stream),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("No loaded plugin handles the chain spec engine sections clique; the plugin for this chain is probably missing."));
    }

    [Test]
    public void All_ChainSpecParamsJson_properties_should_be_mapped_in_loader()
    {
        // Properties excluded due to ChainSpecLoader.ValidateParams constraints:
        // - Eip1706Transition: throws when set together with Eip2200Transition
        // - Eip1283ReenableTransition: must equal Eip1706Transition when Eip1283DisableTransition is set
        HashSet<string> excludedProperties = ["Eip1706Transition", "Eip1283ReenableTransition"];

        // Set all ChainSpecParamsJson properties to non-default test values
        ChainSpecParamsJson paramsJson = new();
        foreach (PropertyInfo prop in typeof(ChainSpecParamsJson).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (excludedProperties.Contains(prop.Name)) continue;
            object? testValue = CreateTestValue(prop.PropertyType);
            if (testValue is not null)
                prop.SetValue(paramsJson, testValue);
        }

        // Serialize and wrap in a minimal valid chain spec JSON
        EthereumJsonSerializer serializer = new();
        string paramsStr = serializer.Serialize(paramsJson);
        string json = $$"""
            {
                "name": "Test",
                "engine": { "NethDev": {} },
                "params": {{paramsStr}},
                "genesis": {
                    "seal": { "ethereum": { "nonce": "0x0", "mixHash": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
                    "difficulty": "0x1",
                    "gasLimit": "0x1000000",
                    "timestamp": "0x0"
                }
            }
            """;

        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        ChainSpecLoader loader = new(serializer, LimboLogs.Instance);
        ChainSpec chainSpec = loader.Load(stream);

        // Compare against a baseline to detect unmapped properties,
        // including those with non-zero field initializers (e.g. Eip2935RingBufferSize)
        ChainParameters baseline = new();
        foreach (PropertyInfo prop in typeof(ChainParameters).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (excludedProperties.Contains(prop.Name)) continue;
            object? loadedValue = prop.GetValue(chainSpec.Parameters);
            object? baselineValue = prop.GetValue(baseline);
            Assert.That(ValuesMatch(loadedValue, baselineValue), Is.False, $"ChainParameters.{prop.Name} still has its default value ({baselineValue}) after loading. " +
                "Ensure it is mapped in ChainSpecLoader.LoadParameters.");
        }
    }

    private static object? CreateTestValue(Type type)
    {
        Type underlyingType = Nullable.GetUnderlyingType(type) ?? type;
        if (underlyingType == typeof(long)) return 12345L;
        if (underlyingType == typeof(ulong)) return 98765UL;
        if (underlyingType == typeof(int)) return 54321;
        if (underlyingType == typeof(UInt256)) return (UInt256)77777;
        if (underlyingType == typeof(Address)) return new Address("0x1111111111111111111111111111111111111111");
        if (underlyingType == typeof(Hash256)) return new Hash256("0x1111111111111111111111111111111111111111111111111111111111111111");
        if (type == typeof(Address[])) return new[] { new Address("0x1111111111111111111111111111111111111111") };
        if (type == typeof(List<BlobScheduleSettings>))
            return new List<BlobScheduleSettings> { new() { Timestamp = 100, Target = 3, Max = 6, BaseFeeUpdateFraction = 3338477 } };
        return null;
    }

    private static bool ValuesMatch(object? loaded, object? baseline)
    {
        if (loaded is null && baseline is null) return true;
        if (loaded is null || baseline is null) return false;
        if (loaded is System.Collections.ICollection cl && baseline is System.Collections.ICollection cb)
            return cl.Count == cb.Count;
        return loaded.Equals(baseline);
    }
}
