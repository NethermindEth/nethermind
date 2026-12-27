// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Security;
using System.Threading.Tasks;
using Autofac;
using Autofac.Core;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.AuRa;
using Nethermind.Consensus.AuRa.Validators;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Sequencer;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.KeyStore;
using Nethermind.Logging;
using Nethermind.Merge.AuRa;
using Nethermind.Merge.AuRa.Withdrawals;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkContainerCompositionTests
{
    [Test]
    public void Container_AuRaPlusEez_ResolvedTypes()
    {
        using IContainer container = GnosisEezContainer(ForkChainFixture.Rules());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Winner<ITransactionProcessor>(container), Is.EqualTo(typeof(EezTransactionProcessor)), "EEZ: the EEZ transaction rules run above F");
            Assert.That(Winner<ITransactionProcessorFactory>(container), Is.EqualTo(typeof(EezTransactionProcessorFactory)), "EEZ: every processing env runs the EEZ rules");
            Assert.That(Winner<IBlockValidator>(container), Is.EqualTo(typeof(Rollup0NativeBlockValidator)), "EEZ: the Rollup0 block rules under the merge interceptor");
            Assert.That(Winner<IRewardCalculator>(container), Is.EqualTo(typeof(NoBlockRewards)), "fork profile: no POSDAO reward call");
        }
    }

    [Test]
    public void Container_BlockProcessor_PlainBlockProcessor()
    {
        using IContainer container = GnosisEezContainer(ForkChainFixture.Rules());

        Assert.That(Winner<IBlockProcessor>(container), Is.EqualTo(typeof(StandardBlockProcessor)),
            "fork profile: the node processes blocks above F like the stateless executor, not with the AuRa merge processor");
    }

    [Test]
    public void Container_WithdrawalProcessorAndTxSource_Winners()
    {
        using IContainer container = GnosisEezContainer(ForkChainFixture.Rules());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Winner<IWithdrawalProcessor>(container), Is.EqualTo(typeof(WithdrawalProcessor)), "fork profile: no Gnosis withdrawal contract call");
            Assert.That(Winner<IWithdrawalProcessorFactory>(container), Is.EqualTo(typeof(WithdrawalProcessorFactory)),
                "fork profile: witness and prover paths use the plain withdrawal processor too");
            Assert.That(Winner<IBlockProducerTxSourceFactory>(container), Is.EqualTo(typeof(TxPoolTxSourceFactory)),
                "fork profile: the sequencer takes pool transactions without AuRa contract filters");
        }
    }

    [Test]
    public void Container_GnosisWithoutFork_KeepsAuRaWinners()
    {
        using IContainer container = GnosisEezContainer(EezChainRules.Rollup0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Winner<IBlockProcessor>(container), Is.EqualTo(typeof(AuRaMergeBlockProcessor)), "precondition: AuRa merge wins without the fork profile");
            Assert.That(Winner<IWithdrawalProcessor>(container), Is.EqualTo(typeof(AuraWithdrawalProcessor)), "precondition: AuRa withdrawals win without the fork profile");
        }
    }

    [Test]
    public void Container_GnosisFork_InvalidChainTrackerRecordsRefusedEraHeaders()
    {
        using IContainer container = GnosisEezContainer(ForkChainFixture.Rules());
        IHeaderValidator validator = container.Resolve<IHeaderValidator>();
        BlockHeader f = Build.A.BlockHeader.WithNumber(ForkChainFixture.ForkNumber).WithHash(ForkChainFixture.Hash).TestObject;
        BlockHeader n = Build.A.BlockHeader.WithParent(f).WithExtraData(new byte[33]).TestObject;

        bool valid = validator.Validate(n, f, false, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validator, Is.TypeOf<InvalidHeaderInterceptor>(), "the invalid chain tracker stays the outermost header validator");
            Assert.That(valid, Is.False, "precondition: the fork validator refuses the era header");
            Assert.That(container.Resolve<IInvalidChainTracker>().IsOnKnownInvalidChain(n.Hash!, out _), Is.True,
                "the tracker around the fork validator records the refused era header");
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Container_Sequencer_UsesForkHeaderRulesAndEraGrid()
    {
        using TempPath passwordFile = TempPath.GetTempFile();
        File.WriteAllText(passwordFile.Path, "poster");
        EezConfig config = new()
        {
            FollowerEnabled = true,
            SequencerEnabled = true,
            L1RpcUrl = "http://127.0.0.1:8545",
            L1ChainId = 3151908,
            RegistryAddress = "0x5fbdb2315678afecb367f032d93f642f64180aa3",
            RegistryDeployBlock = 1,
            RollupId = 2,
            Provers = ["http://127.0.0.1:50061=0x70997970c51812dc3a010c7d01b50e0d17dc79c8=0xe7f1725e7734ce288f8367e1bb143e90bb3f0512"],
            PosterAddress = TestItem.PrivateKeyA.Address.ToString(),
            PosterPasswordFile = passwordFile.Path,
        };
        IKeyStore keyStore = Substitute.For<IKeyStore>();
        keyStore.GetProtectedKey(TestItem.PrivateKeyA.Address, Arg.Any<SecureString>())
            .Returns((new ProtectedPrivateKey(TestItem.PrivateKeyA, Path.GetTempPath()), Result.Success));
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEezConfig>(config)
            .AddSingleton(Substitute.For<IEngineRpcModule>())
            .AddSingleton(keyStore)
            .AddModule(EezTestProfiles.CreateModule(config, ForkChainFixture.Rules()))
            .Build();
        IBlockTree tree = container.Resolve<IBlockTree>();
        FollowerHeads heads = new(new ChainEngine(tree), tree, Build.A.BlockHeader.TestObject);
        EezL1Block beforeTheEra = new() { Number = 1, Hash = Keccak.Compute("L1 block"), Timestamp = ForkChainFixture.FirstEraTimestamp - 25 };

        DateTimeOffset before = container.Resolve<ITimestamper>().UtcNowOffset;

        DateTimeOffset next = await container.Resolve<IEezSequencer>().Advance(heads, beforeTheEra, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<IDerivedHeaderRules>(), Is.TypeOf<ForkHeaderRules>(), "the producer and derivation build the first era block");
            Assert.That(container.Resolve<IHeaderValidator>(), Is.TypeOf<ForkHeaderValidator>(), "the node validates era headers under the era rules");
            Assert.That(next, Is.GreaterThan(before), "no slot is armed: a slot anchored before S0 would be due at once, and nothing is composed");
            Assert.That(heads.Head.Number, Is.EqualTo(0), "no block is produced before S0");
        }
    }

    private static IContainer GnosisEezContainer(EezChainRules rules)
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile("chainspec/gnosis.json");
        EezConfig config = new() { Enabled = true };
        return new ContainerBuilder()
            .AddModule(new TestNethermindModule(new ConfigProvider(config), chainSpec))
            .AddModule(new AuRaModule(chainSpec))
            .AddModule(new AuRaMergeModule())
            .AddSingleton<IReportingValidator>(NullReportingValidator.Instance)
            .AddSingleton(Substitute.For<IAuRaBlockFinalizationManager>())
            .AddModule(EezTestProfiles.CreateModule(config, rules))
            .Build();
    }

    private static Type Winner<T>(IContainer container) where T : notnull =>
        container.ComponentRegistry.TryGetRegistration(new TypedService(typeof(T)), out IComponentRegistration? registration)
            ? registration.Activator.LimitType
            : throw new AssertionException($"{typeof(T).Name} is not registered");
}
