// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.ChainSpecStyle.Json;
using Nethermind.Specs.Forks;
using Nethermind.Specs.GnosisForks;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace Nethermind.Specs.Test.ChainSpecStyle;

[NonParallelizable]
[TestFixture]
public class ChainSpecBasedSpecProviderTests
{
    private const double GnosisBlockTime = 5;

    [SetUp]
    public void Setup() => Eip4844Constants.OverrideIfAny(1);

    private static ChainSpec LoadGethGenesisFromString(string json)
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        return new GethGenesisLoader(new EthereumJsonSerializer()).Load(stream);
    }

    private static ChainSpec LoadChainSpecFromString(string json)
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        return new ChainSpecLoader(new EthereumJsonSerializer(), LimboLogs.Instance).Load(stream);
    }

    [Test]
    public void Named_release_name_is_not_reset_by_later_BPO_or_EIP_transitions()
    {
        ChainSpec chainSpec = new()
        {
            BogotaTimestamp = 10,
            AmsterdamTimestamp = 40,
            Parameters = new ChainParameters
            {
                Eip4844TransitionTimestamp = 1,
                BogotaTransitionTimestamp = 10,
                Eip7805TransitionTimestamp = 20,
                Eip7928TransitionTimestamp = 40,
                BlobSchedule = [new BlobScheduleSettings { Timestamp = 30, Target = 3, Max = 6 }],
            },
        };
        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(10)).Name, Is.EqualTo("Bogota"));
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(30)).Name, Is.EqualTo("Bogota"));
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(30)).IsEip7805Enabled, Is.True);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(40)).Name, Is.EqualTo("Amsterdam"));
        }
    }

    private static ChainSpec LoadGethGenesisWithBlobSchedule(string forkTimestamps, string blobSchedule)
    {
        string genesisJson = $$"""
        {
          "config": {
            "chainId": 3151908,
            "homesteadBlock": 0,
            "eip150Block": 0,
            "eip155Block": 0,
            "eip158Block": 0,
            "byzantiumBlock": 0,
            "constantinopleBlock": 0,
            "petersburgBlock": 0,
            "istanbulBlock": 0,
            "berlinBlock": 0,
            "londonBlock": 0,
            "terminalTotalDifficulty": 0,
            "terminalTotalDifficultyPassed": true,
        {{forkTimestamps}},
            "blobSchedule": {
        {{blobSchedule}}
            }
          },
          "difficulty": "0x0",
          "gasLimit": "0x3938700",
          "timestamp": "0x6a0c6040",
          "alloc": {}
        }
        """;

        return LoadGethGenesisFromString(genesisJson);
    }

    [TestCase(0ul, null, false)]
    [TestCase(0ul, 0ul, false)]
    [TestCase(0ul, 4660ul, false)]
    [TestCase(1ul, 4660ul, false)]
    [TestCase(1ul, 4661ul, false)]
    [TestCase(4ul, 4672ul, true)]
    [TestCase(4ul, 4673ul, true)]
    [TestCase(5ul, 4680ul, true)]
    [NonParallelizable]
    public void Timestamp_activation_equal_to_genesis_timestamp_loads_correctly(ulong blockNumber, ulong? timestamp, bool isEip3855Enabled)
    {
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory,
            $"../../../../{Assembly.GetExecutingAssembly().GetName().Name}/Specs/Timestamp_activation_equal_to_genesis_timestamp_test.json");
        ChainSpec chainSpec = loader.LoadEmbeddedOrFromFile(path);
        Assert.That(chainSpec.Parameters.Eip2537Transition, Is.Null);
        ILogger logger = new(Substitute.ForPartsOf<LimboTraceLogger>());
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<ChainSpecBasedSpecProvider>().Returns(logger);
        ChainSpecBasedSpecProvider provider = new(chainSpec);
        ReleaseSpec expectedSpec = ((ReleaseSpec)MainnetSpecProvider.Instance.GetSpec((MainnetSpecProvider.GrayGlacierBlockNumber, null))).Clone();
        expectedSpec.Name = "Genesis_with_non_zero_timestamp";
        expectedSpec.IsEip3651Enabled = true;
        expectedSpec.IsEip3198Enabled = false;
        expectedSpec.Eip1559TransitionBlock = 0;
        expectedSpec.DifficultyBombDelay = 0;
        expectedSpec.IsEip3855Enabled = isEip3855Enabled;
        TestSpecProvider testProvider = TestSpecProvider.Instance;
        testProvider.NextForkSpec = expectedSpec;
        testProvider.TerminalTotalDifficulty = 0;
        testProvider.GenesisSpec = expectedSpec;

        CompareSpecs(testProvider, provider, (blockNumber, timestamp));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GenesisSpec.Eip1559TransitionBlock, Is.EqualTo(testProvider.GenesisSpec.Eip1559TransitionBlock));
            Assert.That(provider.GenesisSpec.DifficultyBombDelay, Is.EqualTo(testProvider.GenesisSpec.DifficultyBombDelay));
        }
    }

    [Test]
    public void Missing_dependent_property()
    {
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory,
            $"../../../../{Assembly.GetExecutingAssembly().GetName().Name}/Specs/hoodi_no_deposit_contract.json");
        InvalidDataException? exception = Assert.Throws<InvalidDataException>(() => loader.LoadEmbeddedOrFromFile(path));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception, Is.Not.Null);
            Assert.That(exception.InnerException, Is.TypeOf<InvalidConfigurationException>());
            Assert.That(((InvalidConfigurationException?)exception.InnerException)?.ExitCode, Is.EqualTo(ExitCodes.MissingChainspecEipConfiguration));
        }
    }


    // A chainspec is either misconfigured or it is not, so a verdict that changes with the activation being
    // queried was never a verdict about the file: (2, 4673) and (3, 4680) - which the predecessor of this test
    // required the warning for - are a node whose head is below the block-4 fork asking what applies at the
    // current time, i.e. an ordinary syncing node (#13202).
    [TestCase(0ul, null)]
    [TestCase(0ul, 0ul)]
    [TestCase(0ul, 4660ul)]
    [TestCase(1ul, 4660ul)]
    [TestCase(1ul, 4661ul)]
    [TestCase(1ul, 4672ul)]
    [TestCase(2ul, 4673ul)]
    [TestCase(3ul, 4680ul)]
    [TestCase(4ul, 4672ul)]
    [TestCase(5ul, 4672ul)]
    [TestCase(5ul, 4673ul)]
    [TestCase(6ul, 4680ul)]
    public void Never_warns_that_the_chainspec_is_misconfigured(ulong blockNumber, ulong? timestamp)
    {
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory,
            $"../../../../{Assembly.GetExecutingAssembly().GetName().Name}/Specs/Logs_warning_when_timestampActivation_happens_before_blockActivation_test.json");
        ChainSpec chainSpec = loader.LoadEmbeddedOrFromFile(path);
        InterfaceLogger iLogger = Substitute.For<InterfaceLogger>();
        iLogger.IsWarn.Returns(true);
        ILogger logger = new(iLogger);
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<ChainSpecBasedSpecProvider>().Returns(logger);
        ChainSpecBasedSpecProvider provider = new(chainSpec, logManager);

        provider.GetSpec(new ForkActivation(blockNumber, timestamp));

        iLogger.DidNotReceive().Warn(Arg.Is<string>(static text => text.Contains("misconfigured")));
    }

    public static IEnumerable<TestCaseData> SepoliaActivations
    {
        get
        {
            yield return new TestCaseData(new ForkActivation(0)) { TestName = "Genesis" };
            yield return new TestCaseData(new ForkActivation(SepoliaSpecProvider.MergeForkIdBlockNumber - 1)) { TestName = "Before merge netsplit" };
            yield return new TestCaseData(new ForkActivation(SepoliaSpecProvider.MergeForkIdBlockNumber)) { TestName = "Merge netsplit" };
            yield return new TestCaseData(new ForkActivation(SepoliaSpecProvider.MergeForkIdBlockNumber + 1)) { TestName = "After merge netsplit" };
            yield return new TestCaseData((ForkActivation)(2, 0)) { TestName = "First" };
            yield return new TestCaseData((ForkActivation)(120_000_000, 0)) { TestName = "Block number" };
            yield return new TestCaseData((ForkActivation)(1735372, 3)) { TestName = "Low timestamp" };
            yield return new TestCaseData((ForkActivation)(1735372, 1677557088)) { TestName = "1677557088" };
            yield return new TestCaseData((ForkActivation)(1735372, 1677557087)) { TestName = "1677557087" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.CancunTimestamp - 1)) { TestName = "Before Cancun" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.CancunTimestamp)) { TestName = "First Cancun" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.CancunTimestamp + 1000)) { TestName = "Cancun" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.PragueTimestamp - 1)) { TestName = "Before Prague" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.PragueTimestamp)) { TestName = "First Prague" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.PragueTimestamp + 1000)) { TestName = "Prague" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.OsakaTimestamp - 1)) { TestName = "Before Osaka" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.OsakaTimestamp)) { TestName = "First Osaka" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.OsakaTimestamp + 1000)) { TestName = "Osaka" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.BPO1Timestamp - 1)) { TestName = "Before BPO1" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.BPO1Timestamp)) { TestName = "First BPO1" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.BPO1Timestamp + 1000)) { TestName = "BPO1" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.BPO2Timestamp - 1)) { TestName = "Before BPO2" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.BPO2Timestamp)) { TestName = "First BPO2" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.BPO2Timestamp + 1000)) { TestName = "BPO2" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.AmsterdamTimestamp - 1)) { TestName = "Before Amsterdam" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.AmsterdamTimestamp)) { TestName = "First Amsterdam" };
            yield return new TestCaseData(new ForkActivation(1735372, SepoliaSpecProvider.AmsterdamTimestamp + 1000)) { TestName = "Amsterdam" };
        }
    }

    [TestCaseSource(nameof(SepoliaActivations))]
    public void Sepolia_loads_properly(ForkActivation forkActivation)
    {
        ChainSpec chainSpec = LoadChainSpecFromChainFolder("sepolia");
        ChainSpecBasedSpecProvider provider = new(chainSpec);
        SepoliaSpecProvider sepolia = SepoliaSpecProvider.Instance;

        CompareSpecs(sepolia, provider, forkActivation);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.TerminalTotalDifficulty, Is.EqualTo(SepoliaSpecProvider.Instance.TerminalTotalDifficulty));
            Assert.That(provider.GenesisSpec.Eip1559TransitionBlock, Is.Zero);
            Assert.That(provider.GenesisSpec.DifficultyBombDelay, Is.EqualTo(9_700_000UL));
            Assert.That(provider.ChainId, Is.EqualTo(BlockchainIds.Sepolia));
            Assert.That(provider.NetworkId, Is.EqualTo(BlockchainIds.Sepolia));

            IEnumerable<ulong> timestamps = GetTransitionTimestamps(chainSpec.Parameters);
            foreach (ulong t in timestamps)
            {
                Assert.That(ValidateSlotByTimestamp(t, SepoliaSpecProvider.BeaconChainGenesisTimestampConst), Is.True);
            }
        }

        IReleaseSpec postCancunSpec = provider.GetSpec((2, SepoliaSpecProvider.CancunTimestamp));
        VerifyCancunSpecificsForMainnetAndSepolia(postCancunSpec);

        IReleaseSpec postPragueSpec = provider.GetSpec((2, SepoliaSpecProvider.PragueTimestamp));
        VerifyPragueSpecificsForMainnetHoodiAndSepolia(provider.ChainId, postPragueSpec);

        IReleaseSpec postOsakaSpec = provider.GetSpec((2, SepoliaSpecProvider.OsakaTimestamp));
        IReleaseSpec postBPO1Spec = provider.GetSpec((2, SepoliaSpecProvider.BPO1Timestamp));
        IReleaseSpec postBPO2Spec = provider.GetSpec((2, SepoliaSpecProvider.BPO2Timestamp));
        VerifyOsakaSpecificsForMainnetHoleskyHoodiAndSepolia(provider.ChainId, postOsakaSpec, postBPO1Spec, postBPO2Spec);
    }

    private static void VerifyCancunSpecificsForMainnetAndSepolia(IReleaseSpec spec)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.BlobBaseFeeUpdateFraction, Is.EqualTo(3338477UL));
            Assert.That(spec.GasCosts.MaxBlobGasPerBlock, Is.EqualTo(786432));
            Assert.That(Eip4844Constants.MinBlobGasPrice, Is.EqualTo(1.Wei));
            Assert.That(spec.GasCosts.TargetBlobGasPerBlock, Is.EqualTo(393216));
        }
    }

    private static void VerifyPragueSpecificsForMainnetHoodiAndSepolia(ulong chainId, IReleaseSpec spec)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.BlobBaseFeeUpdateFraction, Is.EqualTo(5007716UL));
            Assert.That(spec.MaxBlobCount, Is.EqualTo(9));
            Assert.That(spec.TargetBlobCount, Is.EqualTo(6));
            Assert.That(spec.Eip2935ContractAddress, Is.EqualTo(Eip2935Constants.BlockHashHistoryAddress));
        }

        Address expectedDepositContractAddress;
        switch (chainId)
        {
            case BlockchainIds.Mainnet:
                expectedDepositContractAddress = Eip6110Constants.MainnetDepositContractAddress;
                break;
            case BlockchainIds.Holesky:
                expectedDepositContractAddress = Eip6110Constants.HoleskyDepositContractAddress;
                break;
            case BlockchainIds.Hoodi:
                expectedDepositContractAddress = Eip6110Constants.HoodiDepositContractAddress;
                break;
            case BlockchainIds.Sepolia:
                expectedDepositContractAddress = Eip6110Constants.SepoliaDepositContractAddress;
                break;
            default:
                Assert.Fail("Unrecognized chain id when verifying Prague specifics.");
                return;
        }

        Assert.That(spec.DepositContractAddress, Is.EqualTo(expectedDepositContractAddress));
    }

    private static void VerifyOsakaSpecificsForMainnetHoleskyHoodiAndSepolia(ulong chainId, IReleaseSpec postOsakaSpec, IReleaseSpec postBPO1Spec, IReleaseSpec postBPO2Spec)
    {
        VerifyPragueSpecificsForMainnetHoodiAndSepolia(chainId, postOsakaSpec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(postBPO1Spec.BlobBaseFeeUpdateFraction, Is.EqualTo(8346193UL));
            Assert.That(postBPO1Spec.MaxBlobCount, Is.EqualTo(15));
            Assert.That(postBPO1Spec.TargetBlobCount, Is.EqualTo(10));
            Assert.That(postBPO2Spec.BlobBaseFeeUpdateFraction, Is.EqualTo(11684671UL));
            Assert.That(postBPO2Spec.MaxBlobCount, Is.EqualTo(21));
            Assert.That(postBPO2Spec.TargetBlobCount, Is.EqualTo(14));
        }
    }

    public static IEnumerable<TestCaseData> HoodiActivations
    {
        get
        {
            yield return new TestCaseData(new ForkActivation(0, HoodiSpecProvider.GenesisTimestamp)) { TestName = "Genesis" };
            yield return new TestCaseData(new ForkActivation(1, HoodiSpecProvider.ShanghaiTimestamp)) { TestName = "Shanghai" };
            yield return new TestCaseData(new ForkActivation(3, HoodiSpecProvider.ShanghaiTimestamp)) { TestName = "Post Shanghai" };
            yield return new TestCaseData(new ForkActivation(4, HoodiSpecProvider.CancunTimestamp)) { TestName = "Before Cancun" };
            yield return new TestCaseData(new ForkActivation(5, HoodiSpecProvider.CancunTimestamp)) { TestName = "Cancun" };
            yield return new TestCaseData(new ForkActivation(6, HoodiSpecProvider.CancunTimestamp)) { TestName = "Post Cancun" };
            yield return new TestCaseData(new ForkActivation(7, HoodiSpecProvider.PragueTimestamp - 1)) { TestName = "Before Prague" };
            yield return new TestCaseData(new ForkActivation(8, HoodiSpecProvider.PragueTimestamp)) { TestName = "Prague" };
            yield return new TestCaseData(new ForkActivation(9, HoodiSpecProvider.OsakaTimestamp - 1)) { TestName = "Before Osaka" };
            yield return new TestCaseData(new ForkActivation(10, HoodiSpecProvider.OsakaTimestamp)) { TestName = "Osaka" };
            yield return new TestCaseData(new ForkActivation(11, HoodiSpecProvider.BPO1Timestamp - 1)) { TestName = "Before BPO1" };
            yield return new TestCaseData(new ForkActivation(12, HoodiSpecProvider.BPO1Timestamp)) { TestName = "BPO1" };
            yield return new TestCaseData(new ForkActivation(13, HoodiSpecProvider.BPO2Timestamp - 1)) { TestName = "Before BPO2" };
            yield return new TestCaseData(new ForkActivation(14, HoodiSpecProvider.BPO2Timestamp)) { TestName = "BPO2" };
            yield return new TestCaseData(new ForkActivation(15, HoodiSpecProvider.AmsterdamTimestamp - 1)) { TestName = "Before Amsterdam" };
            yield return new TestCaseData(new ForkActivation(16, HoodiSpecProvider.AmsterdamTimestamp)) { TestName = "Amsterdam" };
            yield return new TestCaseData(new ForkActivation(17, HoodiSpecProvider.AmsterdamTimestamp + 100000000)) { TestName = "Future Amsterdam" };
        }
    }

    [TestCaseSource(nameof(HoodiActivations))]
    public void Hoodi_loads_properly(ForkActivation forkActivation)
    {
        ChainSpec chainSpec = LoadChainSpecFromChainFolder("hoodi");
        ChainSpecBasedSpecProvider provider = new(chainSpec);
        ISpecProvider hardCodedSpec = HoodiSpecProvider.Instance;

        CompareSpecs(hardCodedSpec, provider, forkActivation);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.TerminalTotalDifficulty, Is.EqualTo(hardCodedSpec.TerminalTotalDifficulty));
            Assert.That(provider.GenesisSpec.Eip1559TransitionBlock, Is.Zero);
            Assert.That(provider.GenesisSpec.DifficultyBombDelay, Is.Zero);
            Assert.That(provider.ChainId, Is.EqualTo(BlockchainIds.Hoodi));
            Assert.That(provider.NetworkId, Is.EqualTo(BlockchainIds.Hoodi));

            // Shanghai and Cancun are active from the execution genesis, which predates the beacon chain.
            IEnumerable<ulong> timestamps = GetTransitionTimestamps(chainSpec.Parameters).Where(static t => t > HoodiSpecProvider.GenesisTimestamp);
            foreach (ulong t in timestamps)
            {
                Assert.That(ValidateSlotByTimestamp(t, HoodiSpecProvider.BeaconChainGenesisTimestampConst), Is.True);
            }
        }

        IReleaseSpec postCancunSpec = provider.GetSpec((2, HoodiSpecProvider.CancunTimestamp));
        VerifyCancunSpecificsForMainnetAndSepolia(postCancunSpec);

        IReleaseSpec postPragueSpec = provider.GetSpec((2, HoodiSpecProvider.PragueTimestamp));
        VerifyPragueSpecificsForMainnetHoodiAndSepolia(provider.ChainId, postPragueSpec);

        IReleaseSpec postOsakaSpec = provider.GetSpec((2, HoodiSpecProvider.OsakaTimestamp));
        IReleaseSpec postBPO1Spec = provider.GetSpec((2, HoodiSpecProvider.BPO1Timestamp));
        IReleaseSpec postBPO2Spec = provider.GetSpec((2, HoodiSpecProvider.BPO2Timestamp));
        VerifyOsakaSpecificsForMainnetHoleskyHoodiAndSepolia(provider.ChainId, postOsakaSpec, postBPO1Spec, postBPO2Spec);

    }

    public static IEnumerable<TestCaseData> ChiadoActivations
    {
        get
        {
            yield return new TestCaseData((ForkActivation)0) { TestName = "Genesis" };
            yield return new TestCaseData((ForkActivation)(1, 20)) { TestName = "(1, 20)" };
            yield return new TestCaseData((ForkActivation)(1, ChiadoSpecProvider.ShanghaiTimestamp - 1)) { TestName = "Before Shanghai" };
            yield return new TestCaseData((ForkActivation)(1, ChiadoSpecProvider.ShanghaiTimestamp)) { TestName = "Shanghai" };
            yield return new TestCaseData((ForkActivation)(1, ChiadoSpecProvider.CancunTimestamp - 1)) { TestName = "Before Cancun" };
            yield return new TestCaseData((ForkActivation)(1, ChiadoSpecProvider.CancunTimestamp)) { TestName = "Cancun" };
            yield return new TestCaseData((ForkActivation)(1, ChiadoSpecProvider.PragueTimestamp - 1)) { TestName = "Before Prague" };
            yield return new TestCaseData((ForkActivation)(1, ChiadoSpecProvider.PragueTimestamp)) { TestName = "Prague" };
            yield return new TestCaseData((ForkActivation)(1, ChiadoSpecProvider.OsakaTimestamp - 1)) { TestName = "Before Osaka" };
            yield return new TestCaseData((ForkActivation)(1, ChiadoSpecProvider.OsakaTimestamp)) { TestName = "Osaka" };
            yield return new TestCaseData((ForkActivation)(1, ChiadoSpecProvider.OsakaTimestamp + 100000000)) { TestName = "Future" };
        }
    }

    [TestCaseSource(nameof(ChiadoActivations))]
    public void Chiado_loads_properly(ForkActivation forkActivation)
    {
        // We need this to discover AuthorityRoundEngineParams
        _ = new AuRaConfig();
        ChainSpec chainSpec = LoadChainSpecFromChainFolder("chiado");
        ChainSpecBasedSpecProvider provider = new(chainSpec);
        ChiadoSpecProvider chiado = ChiadoSpecProvider.Instance;

        CompareSpecs(chiado, provider, forkActivation, CompareSpecsOptions.IsGnosis);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.TerminalTotalDifficulty, Is.EqualTo(ChiadoSpecProvider.Instance.TerminalTotalDifficulty));
            Assert.That(provider.ChainId, Is.EqualTo(BlockchainIds.Chiado));
            Assert.That(provider.NetworkId, Is.EqualTo(BlockchainIds.Chiado));
            Assert.That(chiado.TransitionActivations, Is.EqualTo(provider.TransitionActivations));
        }

        IReleaseSpec? preShanghaiSpec = provider.GetSpec((1, ChiadoSpecProvider.ShanghaiTimestamp - 1));
        IReleaseSpec? postShanghaiSpec = provider.GetSpec((1, ChiadoSpecProvider.ShanghaiTimestamp));
        IReleaseSpec? postCancunSpec = provider.GetSpec((1, ChiadoSpecProvider.CancunTimestamp));
        IReleaseSpec? prePragueSpec = provider.GetSpec((1, ChiadoSpecProvider.PragueTimestamp - 1));
        IReleaseSpec? postPragueSpec = provider.GetSpec((1, ChiadoSpecProvider.PragueTimestamp));
        IReleaseSpec? postOsakaSpec = provider.GetSpec((1, ChiadoSpecProvider.OsakaTimestamp));

        VerifyGnosisShanghaiSpecifics(preShanghaiSpec, postShanghaiSpec);
        VerifyGnosisCancunSpecifics(postCancunSpec);
        VerifyGnosisPragueSpecifics(prePragueSpec, postPragueSpec, ChiadoSpecProvider.FeeCollector);
        VerifyGnosisOsakaSpecifics(postOsakaSpec, ChiadoSpecProvider.FeeCollector);

        using (Assert.EnterMultipleScope())
        {
            IEnumerable<ulong> timestamps = GetTransitionTimestamps(chainSpec.Parameters);
            foreach (ulong t in timestamps)
            {
                Assert.That(ValidateSlotByTimestamp(t, ChiadoSpecProvider.BeaconChainGenesisTimestampConst, GnosisBlockTime), Is.True);
            }

            Assert.That(postPragueSpec.DepositContractAddress, Is.EqualTo(new Address("0xb97036A26259B7147018913bD58a774cf91acf25")));
        }
    }

    public static IEnumerable<TestCaseData> GnosisActivations
    {
        get
        {
            yield return new TestCaseData((ForkActivation)0) { TestName = "Genesis" };
            yield return new TestCaseData((ForkActivation)1) { TestName = "Genesis + 1" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.ConstantinopleBlockNumber - 1)) { TestName = "Before Constantinople" };
            yield return new TestCaseData((ForkActivation)GnosisSpecProvider.ConstantinopleBlockNumber) { TestName = "Constantinople" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.ConstantinopleFixBlockNumber - 1)) { TestName = "Before ConstantinopleFix" };
            yield return new TestCaseData((ForkActivation)GnosisSpecProvider.ConstantinopleFixBlockNumber) { TestName = "ConstantinopleFix" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.IstanbulBlockNumber - 1)) { TestName = "Before Istanbul" };
            yield return new TestCaseData((ForkActivation)GnosisSpecProvider.IstanbulBlockNumber) { TestName = "Istanbul" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.BerlinBlockNumber - 1)) { TestName = "Before Berlin" };
            yield return new TestCaseData((ForkActivation)GnosisSpecProvider.BerlinBlockNumber) { TestName = "Berlin" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.LondonBlockNumber - 1)) { TestName = "Before London" };
            yield return new TestCaseData((ForkActivation)GnosisSpecProvider.LondonBlockNumber) { TestName = "London" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.LondonBlockNumber + 1, GnosisSpecProvider.ShanghaiTimestamp - 1))
            { TestName = "Before Shanghai" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.LondonBlockNumber + 1, GnosisSpecProvider.ShanghaiTimestamp))
            { TestName = "Shanghai" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.LondonBlockNumber + 2, GnosisSpecProvider.CancunTimestamp - 1))
            { TestName = "Before Cancun" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.LondonBlockNumber + 2, GnosisSpecProvider.CancunTimestamp))
            { TestName = "Cancun" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.LondonBlockNumber + 2, GnosisSpecProvider.CancunTimestamp + 100000000))
            { TestName = "Future" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.LondonBlockNumber + 2, GnosisSpecProvider.PragueTimestamp - 1))
            { TestName = "Before Prague" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.LondonBlockNumber + 2, GnosisSpecProvider.PragueTimestamp))
            { TestName = "Prague" };
            yield return new TestCaseData((ForkActivation)(GnosisSpecProvider.LondonBlockNumber + 2, GnosisSpecProvider.PragueTimestamp + 100000000))
            { TestName = "Future" };
        }
    }

    [TestCaseSource(nameof(GnosisActivations))]
    public void Gnosis_loads_properly(ForkActivation forkActivation)
    {
        ChainSpec chainSpec = LoadChainSpecFromChainFolder("gnosis");
        ChainSpecBasedSpecProvider provider = new(chainSpec);
        GnosisSpecProvider gnosisSpecProvider = GnosisSpecProvider.Instance;

        CompareSpecs(gnosisSpecProvider, provider, forkActivation, CompareSpecsOptions.IsGnosis);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.TerminalTotalDifficulty, Is.EqualTo(GnosisSpecProvider.Instance.TerminalTotalDifficulty));
            Assert.That(provider.ChainId, Is.EqualTo(BlockchainIds.Gnosis));
            Assert.That(provider.NetworkId, Is.EqualTo(BlockchainIds.Gnosis));
            Assert.That(gnosisSpecProvider.TransitionActivations, Is.EqualTo(provider.TransitionActivations));
        }

        VerifyGnosisPreShanghaiSpecifics(provider);

        IReleaseSpec? preShanghaiSpec = provider.GetSpec((1, GnosisSpecProvider.ShanghaiTimestamp - 1));
        IReleaseSpec? postShanghaiSpec = provider.GetSpec((1, GnosisSpecProvider.ShanghaiTimestamp));
        IReleaseSpec? postCancunSpec = provider.GetSpec((1, GnosisSpecProvider.CancunTimestamp));
        IReleaseSpec? prePragueSpec = provider.GetSpec((1, GnosisSpecProvider.PragueTimestamp - 1));
        IReleaseSpec? postPragueSpec = provider.GetSpec((1, GnosisSpecProvider.PragueTimestamp));
        IReleaseSpec? postOsakaSpec = provider.GetSpec((1, GnosisSpecProvider.OsakaTimestamp));

        VerifyGnosisShanghaiSpecifics(preShanghaiSpec, postShanghaiSpec);
        VerifyGnosisCancunSpecifics(postCancunSpec);
        VerifyGnosisPragueSpecifics(prePragueSpec, postPragueSpec, GnosisSpecProvider.FeeCollector);
        VerifyGnosisOsakaSpecifics(postOsakaSpec, GnosisSpecProvider.FeeCollector);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(postPragueSpec.DepositContractAddress, Is.EqualTo(new Address("0x0B98057eA310F4d31F2a452B414647007d1645d9")));

            IEnumerable<ulong> timestamps = GetTransitionTimestamps(chainSpec.Parameters);
            foreach (ulong t in timestamps)
            {
                Assert.That(ValidateSlotByTimestamp(t, GnosisSpecProvider.BeaconChainGenesisTimestampConst, GnosisBlockTime), Is.True);
            }
        }
    }

    private static void VerifyGnosisOsakaSpecifics(IReleaseSpec spec, Address feeCollector)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.FeeCollector, Is.EqualTo(feeCollector));
            Assert.That(spec.IsEip4844FeeCollectorEnabled, Is.True);
        }

        VerifyGnosisCancunSpecifics(spec);
    }

    private static void VerifyGnosisPragueSpecifics(IReleaseSpec prePragueSpec, IReleaseSpec postPragueSpec, Address feeCollector)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(prePragueSpec.FeeCollector, Is.EqualTo(feeCollector));
            Assert.That(postPragueSpec.FeeCollector, Is.EqualTo(feeCollector));
            Assert.That(prePragueSpec.IsEip4844FeeCollectorEnabled, Is.False);
            Assert.That(postPragueSpec.IsEip4844FeeCollectorEnabled, Is.True);
            Assert.That(postPragueSpec.Eip2935ContractAddress, Is.EqualTo(Eip2935Constants.BlockHashHistoryAddress));
        }

        // should be unchanged
        VerifyGnosisCancunSpecifics(postPragueSpec);
    }

    private static void VerifyGnosisCancunSpecifics(IReleaseSpec spec)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.BlobBaseFeeUpdateFraction, Is.EqualTo(1112826UL));
            Assert.That(spec.GasCosts.MaxBlobGasPerBlock, Is.EqualTo(262144));
            Assert.That(Eip4844Constants.MinBlobGasPrice, Is.EqualTo(1.GWei));
            Assert.That(spec.GasCosts.TargetBlobGasPerBlock, Is.EqualTo(131072));
        }
    }

    private static void VerifyGnosisShanghaiSpecifics(IReleaseSpec preShanghaiSpec, IReleaseSpec postShanghaiSpec)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preShanghaiSpec.MaxCodeSize, Is.EqualTo(long.MaxValue));
            Assert.That(postShanghaiSpec.MaxCodeSize, Is.EqualTo(CodeSizeConstants.MaxCodeSizeEip170));

            Assert.That(preShanghaiSpec.MaxInitCodeSize, Is.EqualTo(-2L)); // doesn't have meaningful value before EIP3860
            Assert.That(postShanghaiSpec.MaxInitCodeSize, Is.EqualTo(2 * CodeSizeConstants.MaxCodeSizeEip170));

            Assert.That(preShanghaiSpec.LimitCodeSize, Is.False);
            Assert.That(postShanghaiSpec.LimitCodeSize, Is.True);

            Assert.That(preShanghaiSpec.IsEip170Enabled, Is.False);
            Assert.That(postShanghaiSpec.IsEip170Enabled, Is.True);
        }
    }

    private static void VerifyGnosisPreShanghaiSpecifics(ISpecProvider specProvider)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(specProvider.GenesisSpec.MaximumUncleCount, Is.Zero);
            Assert.That(specProvider.GetSpec((ForkActivation)(GnosisSpecProvider.ConstantinopleBlockNumber - 1)).IsEip1283Enabled, Is.False);
            Assert.That(specProvider.GetSpec((ForkActivation)(GnosisSpecProvider.ConstantinopleBlockNumber)).IsEip1283Enabled, Is.True);
            Assert.That(specProvider.GetSpec((ForkActivation)(GnosisSpecProvider.ConstantinopleBlockNumber - 1)).UseConstantinopleNetGasMetering, Is.False);
            Assert.That(specProvider.GetSpec((ForkActivation)(GnosisSpecProvider.ConstantinopleBlockNumber)).UseConstantinopleNetGasMetering, Is.True);
        }
    }

    public static IEnumerable<TestCaseData> MainnetActivations
    {
        get
        {
            yield return new TestCaseData((ForkActivation)0) { TestName = "Genesis" };
            yield return new TestCaseData((ForkActivation)(0, null)) { TestName = "Genesis null" };
            yield return new TestCaseData((ForkActivation)(0, 0)) { TestName = "Genesis timestamp" };
            yield return new TestCaseData((ForkActivation)1) { TestName = "Genesis + 1" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.HomesteadBlockNumber - 1)) { TestName = "Before Homestead" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.HomesteadBlockNumber) { TestName = "Homestead" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.DaoForkBlockNumber - 1)) { TestName = "Before DAO" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.DaoForkBlockNumber) { TestName = "DAO" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.DaoForkBlockNumber + 1)) { TestName = "After DAO" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.TangerineWhistleBlockNumber - 1)) { TestName = "Before TangerineWhistle" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.TangerineWhistleBlockNumber) { TestName = "TangerineWhistle" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.SpuriousDragonBlockNumber - 1)) { TestName = "Before SpuriousDragon" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.SpuriousDragonBlockNumber) { TestName = "SpuriousDragon" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.ByzantiumBlockNumber - 1)) { TestName = "Before Byzantium" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.ByzantiumBlockNumber) { TestName = "Byzantium" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.ConstantinopleFixBlockNumber - 1)) { TestName = "Before Constantinople" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.ConstantinopleFixBlockNumber) { TestName = "Constantinople" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.IstanbulBlockNumber - 1)) { TestName = "Before Istanbul" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.IstanbulBlockNumber) { TestName = "Istanbul" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.MuirGlacierBlockNumber - 1)) { TestName = "Before MuirGlacier" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.MuirGlacierBlockNumber) { TestName = "MuirGlacier" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.BerlinBlockNumber - 1)) { TestName = "Before Berlin" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.BerlinBlockNumber) { TestName = "Berlin" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.LondonBlockNumber - 1)) { TestName = "Before London" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.LondonBlockNumber) { TestName = "London" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.ArrowGlacierBlockNumber - 1)) { TestName = "Before ArrowGlacier" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.ArrowGlacierBlockNumber) { TestName = "ArrowGlacier" };
            yield return new TestCaseData((ForkActivation)(MainnetSpecProvider.GrayGlacierBlockNumber - 1)) { TestName = "Before GrayGlacier" };
            yield return new TestCaseData((ForkActivation)MainnetSpecProvider.GrayGlacierBlockNumber) { TestName = "GrayGlacier" };
            yield return new TestCaseData(MainnetSpecProvider.ShanghaiActivation) { TestName = "Shanghai" };
            yield return new TestCaseData(new ForkActivation(MainnetSpecProvider.ParisBlockNumber, MainnetSpecProvider.CancunBlockTimestamp - 1)) { TestName = "Before Cancun" };
            yield return new TestCaseData(MainnetSpecProvider.CancunActivation) { TestName = "Cancun" };
            yield return new TestCaseData(new ForkActivation(MainnetSpecProvider.ParisBlockNumber, MainnetSpecProvider.PragueBlockTimestamp - 1)) { TestName = "Before Prague" };
            yield return new TestCaseData(MainnetSpecProvider.PragueActivation) { TestName = "Prague" };
            yield return new TestCaseData(new ForkActivation(MainnetSpecProvider.ParisBlockNumber, MainnetSpecProvider.OsakaBlockTimestamp - 1)) { TestName = "Before Osaka" };
            yield return new TestCaseData(MainnetSpecProvider.OsakaActivation) { TestName = "Osaka" };
            yield return new TestCaseData(new ForkActivation(MainnetSpecProvider.ParisBlockNumber, MainnetSpecProvider.BPO1BlockTimestamp - 1)) { TestName = "Before BPO1" };
            yield return new TestCaseData(MainnetSpecProvider.BPO1Activation) { TestName = "BPO1" };
            yield return new TestCaseData(new ForkActivation(MainnetSpecProvider.ParisBlockNumber, MainnetSpecProvider.BPO2BlockTimestamp - 1)) { TestName = "Before BPO2" };
            yield return new TestCaseData(MainnetSpecProvider.BPO2Activation) { TestName = "BPO2" };
            yield return new TestCaseData(new ForkActivation(MainnetSpecProvider.ParisBlockNumber, MainnetSpecProvider.AmsterdamBlockTimestamp - 1)) { TestName = "Before Amsterdam" };
            yield return new TestCaseData(MainnetSpecProvider.AmsterdamActivation) { TestName = "Amsterdam" };
            yield return new TestCaseData(new ForkActivation(MainnetSpecProvider.ParisBlockNumber, MainnetSpecProvider.AmsterdamBlockTimestamp + 100000000)) { TestName = "Future" };
        }
    }

    [TestCaseSource(nameof(MainnetActivations))]
    public void Mainnet_loads_properly(ForkActivation forkActivation)
    {
        ChainSpec chainSpec = LoadChainSpecFromChainFolder("foundation");
        ChainSpecBasedSpecProvider provider = new(chainSpec);
        MainnetSpecProvider mainnet = MainnetSpecProvider.Instance;

        CompareSpecs(mainnet, provider, forkActivation, CompareSpecsOptions.CheckDifficultyBomb);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec((MainnetSpecProvider.SpuriousDragonBlockNumber, null)).MaxCodeSize, Is.EqualTo(CodeSizeConstants.MaxCodeSizeEip170));
            Assert.That(provider.GetSpec((MainnetSpecProvider.SpuriousDragonBlockNumber, null)).MaxInitCodeSize, Is.EqualTo(2 * CodeSizeConstants.MaxCodeSizeEip170));
            Assert.That(provider.GetSpec((ForkActivation)(long.MaxValue - 1)).IsEip2537Enabled, Is.False);
            Assert.That(provider.GenesisSpec.Eip1559TransitionBlock, Is.EqualTo(MainnetSpecProvider.LondonBlockNumber));
            Assert.That(provider.GetSpec((ForkActivation)4_369_999).DifficultyBombDelay, Is.EqualTo(0_000_000));
            Assert.That(provider.GetSpec((ForkActivation)4_370_000).DifficultyBombDelay, Is.EqualTo(3_000_000));
            Assert.That(provider.GetSpec((ForkActivation)7_279_999).DifficultyBombDelay, Is.EqualTo(3_000_000));
            Assert.That(provider.GetSpec((ForkActivation)7_279_999).DifficultyBombDelay, Is.EqualTo(3_000_000));
            Assert.That(provider.GetSpec((ForkActivation)7_280_000).DifficultyBombDelay, Is.EqualTo(5_000_000));
            Assert.That(provider.GetSpec((ForkActivation)9_199_999).DifficultyBombDelay, Is.EqualTo(5_000_000));
            Assert.That(provider.GetSpec((ForkActivation)9_200_000).DifficultyBombDelay, Is.EqualTo(9_000_000));
            Assert.That(provider.GetSpec((ForkActivation)12_000_000).DifficultyBombDelay, Is.EqualTo(9_000_000));
            Assert.That(provider.GetSpec((ForkActivation)12_964_999).DifficultyBombDelay, Is.EqualTo(9_000_000));
            Assert.That(provider.GetSpec((ForkActivation)12_965_000).DifficultyBombDelay, Is.EqualTo(9_700_000));
            Assert.That(provider.GetSpec((ForkActivation)13_772_999).DifficultyBombDelay, Is.EqualTo(9_700_000));
            Assert.That(provider.GetSpec((ForkActivation)13_773_000).DifficultyBombDelay, Is.EqualTo(10_700_000));
            Assert.That(provider.GetSpec((ForkActivation)15_049_999).DifficultyBombDelay, Is.EqualTo(10_700_000));
            Assert.That(provider.GetSpec((ForkActivation)15_050_000).DifficultyBombDelay, Is.EqualTo(11_400_000));
            Assert.That(provider.GetSpec((ForkActivation)99_414_000).DifficultyBombDelay, Is.EqualTo(11_400_000));
            Assert.That(provider.TerminalTotalDifficulty, Is.EqualTo(MainnetSpecProvider.Instance.TerminalTotalDifficulty));
            Assert.That(provider.ChainId, Is.EqualTo(BlockchainIds.Mainnet));
            Assert.That(provider.NetworkId, Is.EqualTo(BlockchainIds.Mainnet));
            Assert.That(provider.DaoBlockNumber, Is.EqualTo(MainnetSpecProvider.DaoForkBlockNumber));

            IEnumerable<ulong> timestamps = GetTransitionTimestamps(chainSpec.Parameters);
            foreach (ulong t in timestamps)
            {
                Assert.That(ValidateSlotByTimestamp(t, MainnetSpecProvider.BeaconChainGenesisTimestampConst), Is.True);
            }
        }

        IReleaseSpec postCancunSpec = provider.GetSpec(MainnetSpecProvider.CancunActivation);
        IReleaseSpec postPragueSpec = provider.GetSpec(MainnetSpecProvider.PragueActivation);
        IReleaseSpec postOsakaSpec = provider.GetSpec(MainnetSpecProvider.OsakaActivation);
        IReleaseSpec postBPO1Spec = provider.GetSpec(MainnetSpecProvider.BPO1Activation);
        IReleaseSpec postBPO2Spec = provider.GetSpec(MainnetSpecProvider.BPO2Activation);

        VerifyCancunSpecificsForMainnetAndSepolia(postCancunSpec);
        VerifyPragueSpecificsForMainnetHoodiAndSepolia(provider.ChainId, postPragueSpec);
        VerifyOsakaSpecificsForMainnetHoleskyHoodiAndSepolia(provider.ChainId, postOsakaSpec, postBPO1Spec, postBPO2Spec);
    }

    [Flags]
    enum CompareSpecsOptions
    {
        None = 0,
        IsMainnet = 1,
        CheckDifficultyBomb = 2,
        IsGnosis = 4 // for Gnosis and Chiado testnets
    }

    private static void CompareSpecs(
        ISpecProvider oldSpecProvider,
        ISpecProvider newSpecProvider,
        ForkActivation activation,
        CompareSpecsOptions compareSpecsOptions = CompareSpecsOptions.None)
    {
        IReleaseSpec oldSpec = oldSpecProvider.GetSpec(activation);
        IReleaseSpec newSpec = newSpecProvider.GetSpec(activation);
        ulong? daoBlockNumber = newSpecProvider.DaoBlockNumber;

        bool isMainnet = daoBlockNumber is not null;
        if (isMainnet)
            compareSpecsOptions |= CompareSpecsOptions.IsMainnet;

        CompareSpecs(oldSpec, newSpec, activation, compareSpecsOptions);
    }

    private static void CompareSpecs(IReleaseSpec expectedSpec, IReleaseSpec actualSpec, ForkActivation activation, CompareSpecsOptions compareSpecsOptions)
    {
        bool isMainnet = (compareSpecsOptions & CompareSpecsOptions.IsMainnet) != 0;
        bool checkDifficultyBomb = (compareSpecsOptions & CompareSpecsOptions.CheckDifficultyBomb) != 0;
        bool isGnosis = (compareSpecsOptions & CompareSpecsOptions.IsGnosis) != 0;

        IEnumerable<PropertyInfo> propertyInfos = typeof(IReleaseSpec).GetInterfaces()
            .Prepend(typeof(IReleaseSpec))
            .SelectMany(static type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance));
        foreach (PropertyInfo propertyInfo in propertyInfos
                     .Where(p => p.Name != nameof(IReleaseSpec.Name))

                     // handle mainnet specific exceptions
                     .Where(p => isMainnet || p.Name != nameof(IReleaseSpec.MaximumExtraDataSize))
                     .Where(p => isMainnet || p.Name != nameof(IReleaseSpec.BlockReward))
                     .Where(p => isMainnet || checkDifficultyBomb || p.Name != nameof(IReleaseSpec.DifficultyBombDelay))
                     .Where(p => isMainnet || checkDifficultyBomb || p.Name != nameof(IReleaseSpec.DifficultyBoundDivisor))

                     // handle RLP decoders
                     .Where(p => p.Name != nameof(IReleaseSpec.Eip1559TransitionBlock))
                     .Where(p => p.Name != nameof(IReleaseSpec.WithdrawalTimestamp))
                     .Where(p => p.Name != nameof(IReleaseSpec.Eip4844TransitionTimestamp))

                     // handle gnosis specific exceptions
                     .Where(p => !isGnosis || p.Name != nameof(IReleaseSpec.MaxCodeSize))
                     .Where(p => !isGnosis || p.Name != nameof(IReleaseSpec.MaximumUncleCount))
                     .Where(p => !isGnosis || p.Name != nameof(IReleaseSpec.Eip158IgnoredAccount))
                     .Where(p => !isGnosis || p.Name != nameof(IReleaseSpec.IsEip170Enabled))
                     .Where(p => !isGnosis || p.Name != nameof(IReleaseSpec.IsEip1283Enabled)))
        {
            object? actual = propertyInfo.GetValue(actualSpec);
            object? expected = propertyInfo.GetValue(expectedSpec);
            if (propertyInfo.Name == nameof(IReleaseSpec.BaseFeeCalculator))
            {
                actual = actual?.GetType();
                expected = expected?.GetType();
            }

            Assert.That(actual, Is.EqualTo(expected), activation + "." + propertyInfo.Name);
        }
    }

    // GetFinalSpec skips everything above SpecProviderExtensions.LastScheduledForkTimestamp so undated forks
    // stay out of it. Widening that band must not swallow a fork a chain has actually scheduled — it would
    // do so silently, by landing the probe in an earlier bucket.
    [Test]
    public void Final_spec_skips_only_the_unscheduled_fork_band([Values("foundation", "sepolia", "hoodi", "gnosis", "chiado")] string chain)
    {
        ChainSpecBasedSpecProvider provider = new(LoadChainSpecFromChainFolder(chain));

        foreach (ForkActivation activation in provider.TransitionActivations)
        {
            Assert.That(activation.Timestamp, Is.Null.Or.LessThanOrEqualTo(Nethermind.Core.Specs.SpecProviderExtensions.LastScheduledForkTimestamp),
                $"{chain} schedules a fork above the unscheduled-fork band, which GetFinalSpec would skip");
        }
    }

    public static IEnumerable<TestCaseData> BeaconChainGenesisTimestampCases
    {
        get
        {
            yield return new TestCaseData("foundation", MainnetSpecProvider.Instance, MainnetSpecProvider.BeaconChainGenesisTimestampConst).SetArgDisplayNames("foundation");
            yield return new TestCaseData("sepolia", SepoliaSpecProvider.Instance, SepoliaSpecProvider.BeaconChainGenesisTimestampConst).SetArgDisplayNames("sepolia");
            yield return new TestCaseData("hoodi", HoodiSpecProvider.Instance, HoodiSpecProvider.BeaconChainGenesisTimestampConst).SetArgDisplayNames("hoodi");
            yield return new TestCaseData("gnosis", GnosisSpecProvider.Instance, GnosisSpecProvider.BeaconChainGenesisTimestampConst).SetArgDisplayNames("gnosis");
            yield return new TestCaseData("chiado", ChiadoSpecProvider.Instance, ChiadoSpecProvider.BeaconChainGenesisTimestampConst).SetArgDisplayNames("chiado");
        }
    }

    [TestCaseSource(nameof(BeaconChainGenesisTimestampCases))]
    public void Beacon_chain_genesis_timestamp_matches_hard_coded_provider(string chain, ISpecProvider hardCodedProvider, ulong expected)
    {
        ChainSpecBasedSpecProvider provider = new(LoadChainSpecFromChainFolder(chain));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.BeaconChainGenesisTimestamp, Is.EqualTo(expected), $"{chain} chainspec");
            Assert.That(hardCodedProvider.BeaconChainGenesisTimestamp, Is.EqualTo(expected), $"{chain} hard-coded provider");
        }
    }

    // #13202: "Chainspec file is misconfigured!" was emitted once per eth_estimateGas call on a syncing mainnet
    // node running the chainspec we ship. eth_estimateGas asked for the spec at (head + 1, wall-clock now), so
    // while the head was below the chain's largest block transition and the clock was past the first timestamp
    // fork, the old per-call check was always true.
    [TestCase("foundation")]
    [TestCase("gnosis")]
    public void No_misconfiguration_warning_for_a_shipped_chainspec_below_its_last_block_transition(string chain)
    {
        ChainSpec chainSpec = LoadChainSpecFromChainFolder(chain);
        CapturingLogger logger = new();
        ChainSpecBasedSpecProvider provider = new(chainSpec, new OneLoggerLogManager(new(logger)));

        ulong lastBlockTransition = provider.TransitionActivations
            .Where(static a => a.Timestamp is null)
            .Select(static a => a.BlockNumber)
            .DefaultIfEmpty(0UL)
            .Max();
        ulong firstTimestampTransition = provider.TransitionActivations
            .Where(static a => a.Timestamp is not null)
            .Select(static a => a.Timestamp!.Value)
            .Min();

        // A node halfway to the last block-number fork, asked "what spec applies right now?".
        ulong staleHead = lastBlockTransition / 2;
        ulong now = firstTimestampTransition + 1;
        provider.GetSpec(new ForkActivation(staleHead + 1, now));

        Assert.That(
            logger.Lines.Where(static l => l.Contains("misconfigured")),
            Is.Empty,
            $"{chain} is correctly configured; a node below block {lastBlockTransition} is behind, not misconfigured");
    }

    // The replacement check, which the old one could not express: a block-number transition placed after a timestamp
    // transition ends up compared by timestamp and can never activate, so it must not load silently.
    [Test]
    public void Block_transition_after_a_timestamp_transition_is_rejected_at_load()
    {
        (ForkActivation, IReleaseSpec)[] transitions =
        [
            (new ForkActivation(0UL), Frontier.Instance),
            (new ForkActivation(100UL, 1_000UL), Shanghai.Instance),
            (new ForkActivation(200UL), London.Instance),
        ];

        Assert.That(
            () => new TransitionsOnlySpecProvider(transitions),
            Throws.InstanceOf<ArgumentException>().With.Message.Contains("can never activate"));
    }

    private sealed class CapturingLogger : InterfaceLogger
    {
        public List<string> Lines { get; } = [];

        public bool IsInfo => true;
        public bool IsWarn => true;
        public bool IsDebug => true;
        public bool IsTrace => true;
        public bool IsError => true;

        public void Info(string text) => Lines.Add(text);
        public void Warn(string text) => Lines.Add(text);
        public void Debug(string text) => Lines.Add(text);
        public void Trace(string text) => Lines.Add(text);
        public void Error(string text, Exception? ex = null) => Lines.Add(text);
    }

    private sealed class TransitionsOnlySpecProvider : SpecProviderBase
    {
        public TransitionsOnlySpecProvider((ForkActivation Activation, IReleaseSpec Spec)[] transitions) =>
            LoadTransitions(transitions);
    }

    private ChainSpec LoadChainSpecFromChainFolder(string chain)
    {
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"../../../../Chains/{chain}.json");
        ChainSpec chainSpec = loader.LoadEmbeddedOrFromFile(path);
        return chainSpec;
    }

    [Test]
    public void Chain_id_is_set_correctly()
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters(),
            NetworkId = 2,
            ChainId = 5,
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.NetworkId, Is.EqualTo(2));
            Assert.That(provider.ChainId, Is.EqualTo(5));
        }
    }

    [Test]
    public void Dao_block_number_is_set_correctly()
    {
        ChainSpec chainSpec = new()
        {
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev,
            Parameters = new ChainParameters(),
            DaoForkBlockNumber = 23
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        Assert.That(provider.DaoBlockNumber, Is.EqualTo(23));
    }

    [TestCase(nameof(Berlin), BlockchainIds.Mainnet, typeof(Berlin))]
    [TestCase(nameof(Prague), BlockchainIds.Mainnet, typeof(Prague))]
    [TestCase(nameof(Osaka), BlockchainIds.Gnosis, typeof(OsakaGnosis))]
    [TestCase(nameof(Osaka), BlockchainIds.Chiado, typeof(OsakaGnosis))]
    [TestCase(nameof(Cancun), BlockchainIds.Sepolia, typeof(Cancun))]
    [TestCase(nameof(Prague), BlockchainIds.Sepolia, typeof(Prague))]
    [TestCase(nameof(Osaka), BlockchainIds.Hoodi, typeof(Osaka))]
    public void Named_forks_are_available_for_chain_spec_based_provider(string forkName, ulong chainId, Type expectedSpecType)
    {
        ChainSpec chainSpec = new()
        {
            ChainId = chainId,
            Parameters = new ChainParameters(),
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider, Is.InstanceOf<IForkAwareSpecProvider>());
            Assert.That(provider.AvailableForks, Does.Contain(forkName));
            Assert.That(provider.TryGetForkSpec(forkName.ToLowerInvariant(), out IReleaseSpec? spec), Is.True);
            Assert.That(spec, Is.InstanceOf(expectedSpecType));
        }
    }

    [Test]
    public void Max_code_transition_loaded_correctly()
    {
        const long maxCodeTransition = 13;
        const long maxCodeSize = 100;

        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters
            {
                MaxCodeSizeTransition = maxCodeTransition,
                MaxCodeSize = maxCodeSize
            },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec((ForkActivation)(maxCodeTransition - 1)).MaxCodeSize, Is.EqualTo(long.MaxValue), "one before");
            Assert.That(provider.GetSpec((ForkActivation)maxCodeTransition).MaxCodeSize, Is.EqualTo(maxCodeSize), "at transition");
            Assert.That(provider.GetSpec((ForkActivation)(maxCodeTransition + 1)).MaxCodeSize, Is.EqualTo(maxCodeSize), "one after");
        }
    }

    [Test]
    public void Amsterdam_timestamp_enables_bundled_floor_pricing_eips_when_individual_transitions_are_missing()
    {
        const ulong amsterdamTimestamp = 15;
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters
            {
                Eip7623TransitionTimestamp = 0,
                Eip7928TransitionTimestamp = amsterdamTimestamp,
            },
            AmsterdamTimestamp = amsterdamTimestamp,
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        IReleaseSpec preAmsterdam = provider.GetSpec(ForkActivation.TimestampOnly(amsterdamTimestamp - 1));
        IReleaseSpec amsterdam = provider.GetSpec(ForkActivation.TimestampOnly(amsterdamTimestamp));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preAmsterdam.IsEip7976Enabled, Is.False);
            Assert.That(preAmsterdam.IsEip7981Enabled, Is.False);
            Assert.That(amsterdam.IsEip7976Enabled, Is.True);
            Assert.That(amsterdam.IsEip7981Enabled, Is.True);
        }
    }

    private static IEnumerable<TestCaseData> FloorEipTransitions()
    {
        yield return new TestCaseData(new ChainParameters { Eip8131TransitionTimestamp = 20 }, (Func<IReleaseSpec, bool>)(static s => s.IsEip8131Enabled))
            .SetName("Eip8131_activates_only_at_its_own_transition_timestamp");
        yield return new TestCaseData(new ChainParameters { Eip7805TransitionTimestamp = 10, Eip8279TransitionTimestamp = 20 }, (Func<IReleaseSpec, bool>)(static s => s.IsEip8279Enabled))
            .SetName("Eip8279_activates_only_at_its_own_transition_timestamp");
    }

    [TestCaseSource(nameof(FloorEipTransitions))]
    public void Floor_eip_activates_only_at_its_own_transition_timestamp(ChainParameters parameters, Func<IReleaseSpec, bool> isEnabled)
    {
        const ulong transitionTimestamp = 20;
        ChainSpec chainSpec = new()
        {
            Parameters = parameters,
            AmsterdamTimestamp = 10,
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isEnabled(provider.GetSpec(ForkActivation.TimestampOnly(transitionTimestamp - 1))), Is.False);
            Assert.That(isEnabled(provider.GetSpec(ForkActivation.TimestampOnly(transitionTimestamp))), Is.True);
        }
    }

    [Test]
    public void Eip8131_activates_only_at_its_own_transition_timestamp()
    {
        const ulong eip8131Timestamp = 20;
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip8131TransitionTimestamp = eip8131Timestamp },
            AmsterdamTimestamp = 10,
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8131Timestamp - 1)).IsEip8131Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8131Timestamp)).IsEip8131Enabled, Is.True);
        }
    }

    [Test]
    public void Frame_family_eips_activate_only_at_their_own_transition_timestamp()
    {
        const ulong eip8141Timestamp = 10;
        const ulong eip8250Timestamp = 20;
        const ulong eip8272Timestamp = 30;
        const ulong eip7906Timestamp = 40;
        const ulong eip7805Timestamp = 50;
        const ulong eip8037Timestamp = 60;
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters
            {
                Eip8141TransitionTimestamp = eip8141Timestamp,
                Eip6780TransitionTimestamp = eip8141Timestamp,
                Eip8246TransitionTimestamp = eip8141Timestamp,
                Eip7843TransitionTimestamp = eip8141Timestamp,
                Eip8250TransitionTimestamp = eip8250Timestamp,
                Eip8272TransitionTimestamp = eip8272Timestamp,
                Eip7906TransitionTimestamp = eip7906Timestamp,
                Eip7805TransitionTimestamp = eip7805Timestamp,
                Eip8037TransitionTimestamp = eip8037Timestamp,
            },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8141Timestamp - 1)).IsEip8141Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8141Timestamp)).IsEip8141Enabled, Is.True);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8250Timestamp - 1)).IsEip8250Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8250Timestamp)).IsEip8250Enabled, Is.True);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8272Timestamp - 1)).IsEip8272Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8272Timestamp)).IsEip8272Enabled, Is.True);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip7906Timestamp - 1)).IsEip7906Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip7906Timestamp)).IsEip7906Enabled, Is.True);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip7805Timestamp - 1)).IsEip7805Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip7805Timestamp)).IsEip7805Enabled, Is.True);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8037Timestamp - 1)).IsEip8037Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8037Timestamp)).IsEip8037Enabled, Is.True);
        }
    }

    [TestCase(null, null, null, true)]
    [TestCase(null, 10ul, null, true)]
    [TestCase(null, null, 10ul, true)]
    [TestCase(null, 10ul, 10ul, false)]
    [TestCase(10ul, null, null, false)]
    [TestCase(10ul, null, 10ul, false)]
    [TestCase(null, 20ul, 10ul, true)]
    public void Eip8141_without_eip4758_or_both_eip6780_and_eip8246_is_rejected(ulong? eip4758, ulong? eip6780, ulong? eip8246, bool rejected)
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters
            {
                Eip8141TransitionTimestamp = 10,
                Eip4758TransitionTimestamp = eip4758,
                Eip6780TransitionTimestamp = eip6780,
                Eip8246TransitionTimestamp = eip8246,
            },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        Action build = () => _ = new ChainSpecBasedSpecProvider(chainSpec);

        if (rejected) Assert.That(build, Throws.InvalidOperationException);
        else Assert.That(build, Throws.Nothing);
    }

    [TestCase(99ul, false)]
    [TestCase(100ul, true)]
    public void Eip8253_activates_at_its_transition_timestamp(ulong timestamp, bool expected)
    {
        Address listed = new("0x0000000000000000000000000000000000008253");
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip8253TransitionTimestamp = 100, ZeroNonceStorageAccounts = [listed] },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        IReleaseSpec spec = new ChainSpecBasedSpecProvider(chainSpec).GetSpec(ForkActivation.TimestampOnly(timestamp));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.IsEip8253Enabled, Is.EqualTo(expected));
            Assert.That(spec.Eip8253Accounts, Is.EqualTo(expected ? new[] { listed } : Array.Empty<Address>()));
        }
    }

    [TestCase(99ul, false)]
    [TestCase(100ul, true)]
    public void Eip7709_activates_at_its_transition_timestamp(ulong timestamp, bool expected)
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip7709TransitionTimestamp = 100 },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        Assert.That(new ChainSpecBasedSpecProvider(chainSpec).GetSpec(ForkActivation.TimestampOnly(timestamp)).IsEip7709Enabled, Is.EqualTo(expected));
    }

    [Test]
    public void Eip7979_activates_at_its_transition_timestamp()
    {
        const ulong eip7979Timestamp = 10;
        (ChainSpecBasedSpecProvider provider, _) = TestSpecHelper.LoadChainSpec(new ChainSpecJson
        {
            Params = new ChainSpecParamsJson { Eip7979TransitionTimestamp = eip7979Timestamp }
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip7979Timestamp - 1)).IsEip7979Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip7979Timestamp)).IsEip7979Enabled, Is.True);
        }
    }

    [Test]
    public void Eip4758_activates_only_at_its_transition_timestamp()
    {
        const ulong eip4758Timestamp = 70;
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip4758TransitionTimestamp = eip4758Timestamp },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip4758Timestamp - 1)).IsEip4758Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip4758Timestamp)).IsEip4758Enabled, Is.True);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip4758Timestamp)).GasCosts.DestroyRefund, Is.Zero);
        }
    }

    [Test]
    public void Eip8563_activates_only_at_its_transition_timestamp()
    {
        const ulong eip8563Timestamp = 70;
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip8563TransitionTimestamp = eip8563Timestamp },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8563Timestamp - 1)).IsEip8563Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8563Timestamp)).IsEip8563Enabled, Is.True);
        }
    }

    [Test]
    public void Eip8483_activates_only_at_its_transition_timestamp()
    {
        const ulong eip8483Timestamp = 70;
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip8483TransitionTimestamp = eip8483Timestamp },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8483Timestamp - 1)).IsEip8483Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8483Timestamp)).IsEip8483Enabled, Is.True);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8483Timestamp)).RequestsEnabled, Is.True);
        }
    }

    [Test]
    public void Eip8565_activates_only_at_its_transition_timestamp()
    {
        const ulong eip8565Timestamp = 70;
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip8565TransitionTimestamp = eip8565Timestamp },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8565Timestamp - 1)).IsEip8565Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8565Timestamp)).IsEip8565Enabled, Is.True);
        }
    }

    [Test]
    public void Eip8360_activates_only_at_its_transition_timestamp()
    {
        const ulong eip8360Timestamp = 70;
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip8360TransitionTimestamp = eip8360Timestamp },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8360Timestamp - 1)).IsEip8360Enabled, Is.False);
            Assert.That(provider.GetSpec(ForkActivation.TimestampOnly(eip8360Timestamp)).IsEip8360Enabled, Is.True);
        }
    }

    [Test]
    public void Eip2200_is_set_correctly_directly()
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip2200Transition = 5 },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        Assert.That(provider.GetSpec((ForkActivation)5).IsEip2200Enabled, Is.True);
    }

    [Test]
    public void Eip2200_is_set_correctly_indirectly()
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters { Eip1706Transition = 5, Eip1283Transition = 5 },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        Assert.That(provider.GetSpec((ForkActivation)5).IsEip2200Enabled, Is.True);
    }

    [Test]
    public void Eip2200_is_set_correctly_indirectly_after_disabling_eip1283_and_reenabling()
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters
            {
                Eip1706Transition = 5,
                Eip1283Transition = 1,
                Eip1283DisableTransition = 4,
                Eip1283ReenableTransition = 5
            },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        Assert.That(provider.GetSpec((ForkActivation)5).IsEip2200Enabled, Is.True);
    }

    [Test]
    public void Eip2200_is_not_set_correctly_indirectly_after_disabling_eip1283()
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters
            {
                Eip1706Transition = 5,
                Eip1283Transition = 1,
                Eip1283DisableTransition = 4
            },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);
        Assert.That(provider.GetSpec((ForkActivation)5).IsEip2200Enabled, Is.False);
    }

    [Test]
    public void Max_code_size_forks_by_block_number()
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters
            {
                MaxCodeSizeTransition = 10,
                Eip2537Transition = 20,
                MaxCodeSize = 1
            },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec((ForkActivation)9).IsEip170Enabled, Is.False);
            Assert.That(provider.GetSpec((ForkActivation)10).IsEip170Enabled, Is.True);
            Assert.That(provider.GetSpec((ForkActivation)11).IsEip170Enabled, Is.True);
            Assert.That(provider.GetSpec((ForkActivation)11).MaxCodeSize, Is.EqualTo(1));
            Assert.That(provider.GetSpec((ForkActivation)9).MaxCodeSize, Is.EqualTo(long.MaxValue));
            Assert.That(provider.GetSpec((ForkActivation)19).IsEip2537Enabled, Is.False);
            Assert.That(provider.GetSpec((ForkActivation)20).IsEip2537Enabled, Is.True);
            Assert.That(provider.GetSpec((ForkActivation)21).IsEip2537Enabled, Is.True);
        }
    }

    [Test]
    public void Max_code_size_forks_by_timestamp()
    {
        ChainSpec chainSpec = new()
        {
            Parameters = new ChainParameters
            {
                MaxCodeSizeTransitionTimestamp = 10,
                Eip2537TransitionTimestamp = 20,
                Eip7954TransitionTimestamp = 30,
                MaxCodeSize = 1
            },
            EngineChainSpecParametersProvider = TestChainSpecParametersProvider.NethDev
        };

        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetSpec((100, 9)).IsEip170Enabled, Is.False);
            Assert.That(provider.GetSpec((100, 10)).IsEip170Enabled, Is.True);
            Assert.That(provider.GetSpec((100, 11)).IsEip170Enabled, Is.True);
            Assert.That(provider.GetSpec((100, 11)).MaxCodeSize, Is.EqualTo(1));
            Assert.That(provider.GetSpec((100, 9)).MaxCodeSize, Is.EqualTo(long.MaxValue));
            Assert.That(provider.GetSpec((100, 19)).IsEip2537Enabled, Is.False);
            Assert.That(provider.GetSpec((100, 20)).IsEip2537Enabled, Is.True);
            Assert.That(provider.GetSpec((100, 21)).IsEip2537Enabled, Is.True);
            Assert.That(provider.GetSpec((100, 29)).IsEip7954Enabled, Is.False);
            Assert.That(provider.GetSpec((100, 29)).MaxCodeSize, Is.EqualTo(1));
            Assert.That(provider.GetSpec((100, 30)).IsEip7954Enabled, Is.True);
            Assert.That(provider.GetSpec((100, 30)).MaxCodeSize, Is.EqualTo(CodeSizeConstants.MaxCodeSizeEip7954));
            Assert.That(provider.GetSpec((100, 30)).MaxInitCodeSize, Is.EqualTo(2L * CodeSizeConstants.MaxCodeSizeEip7954));
        }
    }

    [TestCaseSource(nameof(BlockNumbersAndTimestampsNearForkActivations))]
    public void Forks_should_be_selected_properly_for_exact_matches(ForkActivation forkActivation, bool isEip3651Enabled, bool isEip3198Enabled, bool isEip3855Enabled)
    {
        ISpecProvider provider = new CustomSpecProvider(
            (new ForkActivation(0), new ReleaseSpec() { IsEip3651Enabled = true }),
            (new ForkActivation(2, 10), new ReleaseSpec() { IsEip3651Enabled = true, IsEip3198Enabled = true, }),
            (new ForkActivation(2, 20), new ReleaseSpec() { IsEip3651Enabled = true, IsEip3198Enabled = true, IsEip3855Enabled = true })
            );

        IReleaseSpec spec = provider.GetSpec(forkActivation);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.IsEip3651Enabled, Is.EqualTo(isEip3651Enabled));
            Assert.That(spec.IsEip3198Enabled, Is.EqualTo(isEip3198Enabled));
            Assert.That(spec.IsEip3855Enabled, Is.EqualTo(isEip3855Enabled));
        }
    }

    public static IEnumerable BlockNumbersAndTimestampsNearForkActivations
    {
        get
        {
            yield return new TestCaseData(new ForkActivation(1), true, false, false);
            yield return new TestCaseData(new ForkActivation(2), true, false, false);
            yield return new TestCaseData(new ForkActivation(3), true, false, false);
            yield return new TestCaseData(new ForkActivation(1, 9), true, false, false);
            yield return new TestCaseData(new ForkActivation(2, 9), true, false, false);
            yield return new TestCaseData(new ForkActivation(2, 10), true, true, false);
            yield return new TestCaseData(new ForkActivation(2, 11), true, true, false);
            yield return new TestCaseData(new ForkActivation(2, 19), true, true, false);
            yield return new TestCaseData(new ForkActivation(2, 20), true, true, true);
            yield return new TestCaseData(new ForkActivation(2, 21), true, true, true);
            yield return new TestCaseData(new ForkActivation(3, 10), true, true, false);
            yield return new TestCaseData(new ForkActivation(3, 11), true, true, false);
            yield return new TestCaseData(new ForkActivation(3, 19), true, true, false);
            yield return new TestCaseData(new ForkActivation(3, 20), true, true, true);
            yield return new TestCaseData(new ForkActivation(3, 21), true, true, true);
        }
    }

    [TestCase(null, 0ul, TestName = "Nethermind chainspec genesis slot number: absent defaults to zero")]
    [TestCase(123ul, 123ul, TestName = "Nethermind chainspec genesis slot number: configured value")]
    public void Nethermind_chainspec_genesis_uses_slot_number_when_eip7843_is_active_at_genesis(
        ulong? slotNumber,
        ulong expectedSlotNumber)
    {
        string slotNumberJson = slotNumber is null ? "" : $"""
        ,
            "slotNumber": {slotNumber}
        """;
        string chainSpecJson = $$"""
        {
          "name": "Test",
          "engine": { "NethDev": {} },
          "params": {
            "chainID": "0x1",
            "eip7843TransitionTimestamp": "0x0"
          },
          "genesis": {
            "seal": { "ethereum": { "nonce": "0x0", "mixHash": "0x0000000000000000000000000000000000000000000000000000000000000000" } },
            "difficulty": "0x1",
            "gasLimit": "0x1000000",
            "timestamp": "0x0"{{slotNumberJson}}
          },
          "accounts": {}
        }
        """;

        ChainSpec chainSpec = LoadChainSpecFromString(chainSpecJson);
        Block genesis = chainSpec.Genesis ?? throw new AssertionException("Genesis was not loaded.");

        Assert.That(genesis.SlotNumber, Is.EqualTo(expectedSlotNumber));
    }

    [Test]
    public void Geth_genesis_base_fee_per_gas_supports_uint256_quantity()
    {
        const string genesisJson = """
        {
          "config": {
            "chainId": 3151908,
            "homesteadBlock": 0,
            "eip150Block": 0,
            "eip155Block": 0,
            "eip158Block": 0,
            "byzantiumBlock": 0,
            "constantinopleBlock": 0,
            "petersburgBlock": 0,
            "istanbulBlock": 0,
            "berlinBlock": 0,
            "londonBlock": 0
          },
          "difficulty": "0x1",
          "gasLimit": "0x3938700",
          "baseFeePerGas": "0x10000000000000000",
          "alloc": {}
        }
        """;

        ChainSpec chainSpec = LoadGethGenesisFromString(genesisJson);
        Block genesis = chainSpec.Genesis ?? throw new AssertionException("Genesis was not loaded.");

        Assert.That(genesis.BaseFeePerGas, Is.EqualTo(UInt256.Parse("18446744073709551616")));
    }

    [TestCase(null, 0ul, TestName = "Geth genesis Amsterdam slot number: absent defaults to zero")]
    [TestCase(123ul, 123ul, TestName = "Geth genesis Amsterdam slot number: configured value")]
    public void Geth_genesis_amsterdam_uses_slot_number_from_genesis(
        ulong? slotNumber,
        ulong expectedSlotNumber)
    {
        string slotNumberJson = slotNumber is null ? "" : $"""
        ,
          "slotNumber": {slotNumber}
        """;
        string genesisJson = $$"""
        {
          "config": {
            "chainId": 3151908,
            "homesteadBlock": 0,
            "eip150Block": 0,
            "eip155Block": 0,
            "eip158Block": 0,
            "byzantiumBlock": 0,
            "constantinopleBlock": 0,
            "petersburgBlock": 0,
            "istanbulBlock": 0,
            "berlinBlock": 0,
            "londonBlock": 0,
            "shanghaiTime": 0,
            "amsterdamTime": 15
          },
          "difficulty": "0x1",
          "gasLimit": "0x3938700",
          "timestamp": 15{{slotNumberJson}},
          "alloc": {}
        }
        """;

        ChainSpec chainSpec = LoadGethGenesisFromString(genesisJson);
        Block genesis = chainSpec.Genesis ?? throw new AssertionException("Genesis was not loaded.");

        Assert.That(genesis.SlotNumber, Is.EqualTo(expectedSlotNumber));
    }

    [Test]
    public void Geth_genesis_defaults_deposit_contract_address_when_prague_is_active([Values(1ul, 3151908ul)] ulong chainId)
    {
        string genesisJson = $$"""
        {
          "config": {
            "chainId": {{chainId}},
            "homesteadBlock": 0,
            "eip150Block": 0,
            "eip155Block": 0,
            "eip158Block": 0,
            "byzantiumBlock": 0,
            "constantinopleBlock": 0,
            "petersburgBlock": 0,
            "istanbulBlock": 0,
            "berlinBlock": 0,
            "londonBlock": 0,
            "terminalTotalDifficulty": 0,
            "shanghaiTime": 0,
            "cancunTime": 0,
            "pragueTime": 0
          },
          "difficulty": "0x0",
          "gasLimit": "0x3938700",
          "timestamp": 0,
          "alloc": {}
        }
        """;

        ChainSpec chainSpec = LoadGethGenesisFromString(genesisJson);
        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GenesisSpec.IsEip6110Enabled, Is.True);
            Assert.That(provider.GenesisSpec.DepositContractAddress, Is.EqualTo(Address.Zero));
        }
    }

    [TestCaseSource(nameof(GethGenesisBlobScheduleForkCollisionTestCaseSource))]
    public void Geth_genesis_blob_schedule_uses_latest_fork_settings_when_multiple_forks_activate_at_genesis(
        string forkTimestamps,
        string blobSchedule,
        ulong expectedTargetBlobs,
        ulong expectedMaxBlobs,
        ulong expectedBlobBaseFeeUpdateFraction)
    {
        ChainSpec chainSpec = LoadGethGenesisWithBlobSchedule(forkTimestamps, blobSchedule);
        ChainSpecBasedSpecProvider provider = new(chainSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GenesisSpec.TargetBlobCount, Is.EqualTo(expectedTargetBlobs));
            Assert.That(provider.GenesisSpec.MaxBlobCount, Is.EqualTo(expectedMaxBlobs));
            Assert.That(provider.GenesisSpec.BlobBaseFeeUpdateFraction, Is.EqualTo(expectedBlobBaseFeeUpdateFraction));
        }
    }

    public static IEnumerable GethGenesisBlobScheduleForkCollisionTestCaseSource
    {
        get
        {
            yield return new TestCaseData(
                """
                "shanghaiTime": 0,
                "cancunTime": 0,
                "pragueTime": 0,
                "osakaTime": 0,
                "bpo1Time": 0
                """,
                """
                "cancun": { "target": 3, "max": 6, "baseFeeUpdateFraction": 3338477 },
                "prague": { "target": 6, "max": 9, "baseFeeUpdateFraction": 5007716 },
                "osaka": { "target": 6, "max": 9, "baseFeeUpdateFraction": 5007716 },
                "bpo1": { "target": 10, "max": 15, "baseFeeUpdateFraction": 8346193 }
                """,
                10ul,
                15ul,
                8346193ul)
            { TestName = "Geth genesis blob schedule fork collisions: BPO1 at genesis" };

            yield return new TestCaseData(
                """
                "shanghaiTime": 0,
                "cancunTime": 0,
                "pragueTime": 0,
                "osakaTime": 0,
                "bpo1Time": 0,
                "bpo2Time": 0,
                "amsterdamTime": 0,
                "bpo3Time": 0,
                "bpo4Time": 0,
                "bpo5Time": 0
                """,
                """
                "cancun": { "target": 3, "max": 6, "baseFeeUpdateFraction": 3338477 },
                "prague": { "target": 6, "max": 9, "baseFeeUpdateFraction": 5007716 },
                "osaka": { "target": 6, "max": 9, "baseFeeUpdateFraction": 5007716 },
                "bpo1": { "target": 10, "max": 15, "baseFeeUpdateFraction": 8346193 },
                "bpo2": { "target": 14, "max": 21, "baseFeeUpdateFraction": 11684671 },
                "amsterdam": { "target": 14, "max": 21, "baseFeeUpdateFraction": 11684671 },
                "bpo3": { "target": 21, "max": 32, "baseFeeUpdateFraction": 17805213 },
                "bpo4": { "target": 32, "max": 48, "baseFeeUpdateFraction": 26707819 },
                "bpo5": { "target": 48, "max": 72, "baseFeeUpdateFraction": 40061729 }
                """,
                48ul,
                72ul,
                40061729ul)
            { TestName = "Geth genesis blob schedule fork collisions: BPO5 at genesis" };
        }
    }

    [TestCaseSource(nameof(BlobScheduleActivationsTestCaseSource))]
    public void Test_BlobSchedule_IsApplied_AlongWithForkSchedule(
        ulong eip4844Timestamp,
        ulong eip7002Timestamp,
        BlobScheduleSettings[] blobScheduleSettings,
        ulong[] expectedActivationSettings)
    {
        (ChainSpecBasedSpecProvider provider, _) = TestSpecHelper.LoadChainSpec(new ChainSpecJson
        {
            Params = new ChainSpecParamsJson
            {
                Eip4844TransitionTimestamp = eip4844Timestamp,
                Eip7002TransitionTimestamp = eip7002Timestamp,
                BlobSchedule = [.. blobScheduleSettings]
            },
        });

        IReleaseSpec spec = provider.GenesisSpec;
        Assert.That(spec.MaxBlobCount, Is.EqualTo(expectedActivationSettings[0]));

        expectedActivationSettings = expectedActivationSettings[1..];
        Assert.That(expectedActivationSettings, Has.Length.EqualTo(provider.TransitionActivations.Length));

        for (int i = 0; i < expectedActivationSettings.Length; i++)
        {
            spec = provider.GetSpec(ForkActivation.TimestampOnly(provider.TransitionActivations[i].Timestamp!.Value));
            Assert.That(spec.MaxBlobCount, Is.EqualTo(expectedActivationSettings[i]));
        }
    }

    public static IEnumerable BlobScheduleActivationsTestCaseSource
    {
        get
        {
            const int NoneAllowed = 0;
            const int Default = 6;
            static TestCaseData MakeTestCase(string testName, ulong eip4844Timestamp, ulong eip7002Timestamp, (ulong timestamp, ulong max)[] settings, ulong[] expectedActivationSettings)
                => new([
                    eip4844Timestamp,
                    eip7002Timestamp,
                    settings.Select(s => new BlobScheduleSettings { Timestamp = s.timestamp, Max = s.max }).ToArray(),
                    expectedActivationSettings])
                { TestName = $"BlobScheduleActivations: {testName}" };

            yield return MakeTestCase("Default", 1, 2, [], [NoneAllowed, Default, Default]);

            yield return MakeTestCase("Both activate not at genesis", 1, 1, [], [NoneAllowed, Default]);

            yield return MakeTestCase("Named only from genesis", 0, 0, [], [Default]);

            yield return MakeTestCase("Default from genesis + BPO", 0, 0, [(1, 7)], [Default, 7]);

            yield return MakeTestCase("BPO from genesis", 0, 0, [(0, 7)], [7]);

            yield return MakeTestCase("A named fork has no change in settings", 1, 2, [(3, 10)], [NoneAllowed, Default, Default, 10]);

            yield return MakeTestCase("Cancun and Prague have default settings, but a between bpo changes it", 0, 2, [(1, 10)], [Default, 10, 10]);

            yield return MakeTestCase("Multiple BPOs", 0, 0, [
                (1, 5),
                (2, 6),
                (3, 10),
                (4, 12),
                (5, 10),
                (6, 10)],
                [Default, 5, 6, 10, 12, 10, 10]);

            yield return MakeTestCase("BPOs match named forks", 1, 2, [(1, 10), (2, 3)], [NoneAllowed, 10, 3]);

            yield return MakeTestCase("BPO timestamp matches genesis, but not any other fork", 0, 2, [(0, 10), (1, 11)], [10, 11, 11]);

            yield return MakeTestCase("Unordered", 0, 2, [(4, 10), (3, 11)], [Default, Default, 11, 10]);

            yield return MakeTestCase("Unordered between named forks", 0, 2, [(4, 10), (1, 11)], [Default, 11, 11, 10]);

            // Several forks scheduled at the same timestamp (devnets launch with every fork at genesis): the
            // last listed entry wins, as the geth genesis loader does for fork-name keyed schedules.
            yield return MakeTestCase("Same timestamp collapses to the last entry", 0, 0, [(0, 6), (0, 9), (0, 21)], [21]);

            yield return MakeTestCase("Same later timestamp collapses to the last entry", 0, 0, [(1, 15), (1, 21)], [Default, 21]);
        }
    }

    private static IEnumerable<ulong> GetTransitionTimestamps(ChainParameters parameters) => parameters.GetType()
        .GetProperties()
        .Where(p => p.Name.EndsWith("TransitionTimestamp", StringComparison.Ordinal))
        .Select(p => (ulong?)p.GetValue(parameters))
        .Where(t => t is not null)
        .Select(t => t!.Value);

    /// <summary>
    /// Validates the timestamp specified by making sure the resulting slot is a multiple of 8192.
    /// </summary>
    /// <param name="timestamp">The timestamp to validate</param>
    /// <param name="genesisTimestamp">The network's genesis timestamp</param>
    /// <param name="blockTime">The network's block time in seconds</param>
    /// <returns><c>true</c> if the timestamp is valid; otherwise, <c>false</c>.</returns>
    private static bool ValidateSlotByTimestamp(ulong timestamp, ulong genesisTimestamp, double blockTime = 12) =>
        timestamp > genesisTimestamp &&
        Math.Round((timestamp - genesisTimestamp) / blockTime) % 0x2000 == 0 &&
        Math.Ceiling((timestamp - genesisTimestamp) / blockTime) % 0x2000 == 0;
}
