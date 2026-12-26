// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Api.Steps;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Init.Steps;
using Nethermind.KeyStore.Config;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using NUnit.Framework.Constraints;

namespace Nethermind.Eez.Test;

public class EezProfileIsolationTests
{
    [TestCase("{}", typeof(EezRollup0Plugin))]
    [TestCase("""{"eezProfile":"custom"}""", typeof(CustomPlugin))]
    public void Genesis_selects_one_plugin_without_changing_shared_registration(string configJson, Type expected)
    {
        string path = Genesis($"{{\"config\":{configJson}}}");
        try
        {
            IInitConfig init = new InitConfig { ChainSpecPath = path };
            IEezConfig config = new EezConfig { Enabled = true };
            using IContainer container = Load(Plugins(Eezl2Genesis(), config, init));
            Run(container);
            EezChainRules rules = container.Resolve<EezChainRules>();
            Assert.That(rules.Profile.Id == "custom", Is.EqualTo(expected == typeof(CustomPlugin)));
        }
        finally { File.Delete(path); }
    }

    [Test]
    public void Startup_EveryPluginEnabled_RegistersOneStartupCheckBeforeTransactionTypes()
    {
        IEezConfig config = new EezConfig { Enabled = true };
        using IContainer container = Load(Plugins(new ChainSpec(), config, new InitConfig { ChainSpecPath = "missing-genesis.json" }));
        StepInfo[] steps = [.. Steps(container)];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(steps.Select(static step => step.StepType), Is.EqualTo(new[] { typeof(InitializeEezPlugin) }),
            "an unreadable genesis enables every plugin, and the steps loader still takes one startup check");
        Assert.That(steps[0].Dependents, Does.Contain(typeof(InitTxTypesAndRlp)), "the check runs before the node registers transaction types");
    }

    [TestCase(true, "{}", true, false, false, TestName = "Enabled_GenesisOfABuiltInProfile_EnablesOnlyItsPlugin")]
    [TestCase(true, """{"eezProfile":"custom"}""", true, true, true, TestName = "Enabled_GenesisOfAnotherProfile_KeepsTheBuiltInPluginsToCheckIt")]
    [TestCase(false, "{}", false, false, false, TestName = "Enabled_EezDisabled_EnablesNoPlugin")]
    public void Enabled_FollowsTheGenesisProfile(bool eez, string configJson, bool rollup0, bool rollupX, bool custom)
    {
        string path = Genesis($"{{\"config\":{configJson}}}");
        try
        {
            INethermindPlugin[] plugins = Plugins(new ChainSpec(), new EezConfig { Enabled = eez }, new InitConfig { ChainSpecPath = path });
            Assert.That(plugins.Select(static plugin => plugin.Enabled), Is.EqualTo(new[] { rollup0, rollupX, custom }));
        }
        finally { File.Delete(path); }
    }

    [Test]
    public void Enabled_GenesisReadThrowsUnexpectedly_KeepsThePluginToRejectTheStart()
    {
        string path = Genesis("""{"config":{"eezProfile":"custom"}}""");
        try
        {
            CustomPlugin plugin = new(new ChainSpec(), new EezConfig { Enabled = true }, new InitConfig { ChainSpecPath = path }, genesisFails: true);
            Assert.That(plugin.Enabled, Is.True, "the plugin loader drops a plugin whose Enabled throws, so the node would start without EEZ");
        }
        finally { File.Delete(path); }
    }

    [Test]
    public void InitTxTypesAndRlpDecoders_GenesisOfACustomProfile_OnlyItsPluginRegisters()
    {
        string path = Genesis("""{"config":{"eezProfile":"custom"}}""");
        try
        {
            IEezConfig config = new EezConfig { Enabled = true };
            IInitConfig init = new InitConfig { ChainSpecPath = path };
            INethermindApi api = Substitute.For<INethermindApi>();
            CustomPlugin custom = new(new ChainSpec(), config, init);

            Assert.That(() => new EezRollup0Plugin(new ChainSpec(), config, init).InitTxTypesAndRlpDecoders(api), Throws.Nothing,
                "a plugin of another profile skips the registration");
            Assert.That(() => new EezRollupXPlugin(new ChainSpec(), config, init).InitTxTypesAndRlpDecoders(api), Throws.Nothing,
                "a plugin of another profile skips the registration");
            custom.InitTxTypesAndRlpDecoders(api);

            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(api.ReceivedCalls(), Is.Empty, "the built-in plugins registered no transaction type");
            Assert.That(custom.Registrations, Is.EqualTo(1), "the plugin of the genesis profile registers its transaction types");
        }
        finally { File.Delete(path); }
    }

    [TestCase("""{"config":{"eezProfile":"unknown"}}""", "exactly one installed plugin", TestName = "Startup_GenesisOfNoInstalledProfile_RefusesToStart")]
    [TestCase("not json", "needs a valid EEZ genesis", TestName = "Startup_UnreadableGenesis_RefusesToStart")]
    [TestCase(null, "needs a valid EEZ genesis", TestName = "Startup_MissingGenesis_RefusesToStart")]
    public void Startup_WithoutAMatchingProfile_RefusesToStart(string? content, string message)
    {
        string path = content is null ? Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()) : Genesis(content);
        try
        {
            IEezConfig config = new EezConfig { Enabled = true };
            INethermindPlugin[] plugins = [new EezRollup0Plugin(Eezl2Genesis(), config, new InitConfig { ChainSpecPath = path }),
                new EezRollupXPlugin(Eezl2Genesis(), config, new InitConfig { ChainSpecPath = path })];
            using IContainer container = Load(plugins);
            Assert.That(() => Run(container), Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(message));
        }
        finally { File.Delete(path); }
    }

    [TestCase(2, "exactly one installed plugin", TestName = "Startup_TwoPluginsOfTheGenesisProfile_RefusesToStart")]
    [TestCase(1, "EEZL2 predeploy", TestName = "Startup_GenesisWithoutEezl2Predeploy_RefusesToStart")]
    public void Startup_MatchingProfileItCannotRun_RefusesToStart(int matching, string message)
    {
        string path = Genesis("""{"config":{"eezProfile":"custom"}}""");
        try
        {
            IEezConfig config = new EezConfig { Enabled = true };
            INethermindPlugin[] plugins = new INethermindPlugin[matching];
            for (int i = 0; i < matching; i++) plugins[i] = new CustomPlugin(new ChainSpec(), config, new InitConfig { ChainSpecPath = path });
            Assert.That(() => EezPlugin.EnsureSingleProfile(plugins).EnsureConfig(new KeyStoreConfig(), new SyncConfig()),
                Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(message));
        }
        finally { File.Delete(path); }
    }

    [TestCase(false, TestName = "Startup_ValidGenesisAndConfiguration_Starts")]
    [TestCase(true, TestName = "Startup_ValidGenesisWithAnInvalidFollowerRule_RefusesToStart")]
    public void Startup_ValidGenesis_ChecksTheConfiguration(bool invalidRule)
    {
        string path = Genesis("""{"config":{"eezProfile":"custom"}}""");
        try
        {
            IEezConfig config = new EezConfig { Enabled = true, FollowerEnabled = invalidRule };
            using IContainer container = Load(Plugins(Eezl2Genesis(), config, new InitConfig { ChainSpecPath = path }));
            IResolveConstraint expected = invalidRule
                ? Throws.TypeOf<InvalidConfigurationException>().With.Message.Contains(nameof(IEezConfig.L1RpcUrl))
                : Throws.Nothing;
            Assert.That(() => Run(container), expected);
        }
        finally { File.Delete(path); }
    }

    private static INethermindPlugin[] Plugins(ChainSpec chain, IEezConfig config, IInitConfig init) =>
        [new EezRollup0Plugin(chain, config, init), new EezRollupXPlugin(chain, config, init), new CustomPlugin(chain, config, init)];

    /// <summary>Loads the enabled plugins as the runner does: each module, then each plugin.</summary>
    private static IContainer Load(INethermindPlugin[] installed)
    {
        ContainerBuilder builder = new ContainerBuilder().AddSingleton<IKeyStoreConfig>(new KeyStoreConfig()).AddSingleton<ISyncConfig>(new SyncConfig());
        foreach (INethermindPlugin plugin in installed.Where(static plugin => plugin.Enabled))
        {
            if (plugin.Module is { } module) builder.AddModule(module);
            builder.AddSingleton<INethermindPlugin>(plugin);
        }
        return builder.Build();
    }

    private static IEnumerable<StepInfo> Steps(IContainer container)
    {
        IConsensusPlugin consensus = Substitute.For<IConsensusPlugin>();
        consensus.ApiType.Returns(typeof(NethermindApi));
        return new EthereumStepsLoader(consensus, container.Resolve<IEnumerable<StepInfo>>()).ResolveStepsImplementations();
    }

    private static void Run(IContainer container)
    {
        foreach (StepInfo step in Steps(container))
            ((IStep)container.Resolve(step.StepType)).Execute(CancellationToken.None).GetAwaiter().GetResult();
    }

    private static ChainSpec Eezl2Genesis() =>
        new()
        {
            Genesis = Build.A.Block.WithGasLimit(29_000_000).TestObject,
            Allocations = new Dictionary<Address, ChainSpecAllocation> { [EezConstants.Eezl2Address] = new() { Code = [0x00] } },
        };

    private static string Genesis(string content)
    {
        string path = Path.GetTempFileName();
        File.WriteAllText(path, content);
        return path;
    }

    [Test]
    [NonParallelizable]
    public void Registered_native_profile_codec_encodes_decodes_and_hashes_its_transactions()
    {
        EezChainRules rollup0 = EezChainRules.Rollup0;
        EezChainRules rollupX = EezChainRules.NativeRollupX(new(2, 6, new(1, 0, TestItem.KeccakA, 0, TestItem.KeccakB), 0), TestItem.AddressA);
        Transaction[] txs = [NativeTransaction(rollup0), NativeTransaction(rollupX)];
        EezChainRules[] rules = [rollup0, rollupX];
        BlockDecoder blockDecoder = new();
        for (int i = 0; i < rules.Length; i++)
        {
            EezChainRules selected = rules[i];
            Block block = new(Build.A.BlockHeader.TestObject, new BlockBody([txs[i]], [], null));
            byte[] encoded;
            using (new NativeDecoderScope(selected))
            {
                encoded = blockDecoder.Encode(block);
                Block decoded = blockDecoder.Decode(encoded)!;
                byte[] envelope = TxDecoder.Instance.Encode(txs[i], RlpBehaviors.SkipTypedWrapping);
                using IDisposable scope = Assert.EnterMultipleScope();
                Assert.That(decoded.Transactions[0].To, Is.EqualTo(selected.Eezl2Address));
                ReceiptRecoveryBlock recovered = blockDecoder.DecodeToReceiptRecoveryBlock(null, encoded, RlpBehaviors.None)!.Value;
                Assert.That(recovered.GetTransaction(0).To, Is.EqualTo(selected.Eezl2Address));
                Assert.That(recovered.GetNextTransaction().To, Is.EqualTo(selected.Eezl2Address));
                byte[] padded = [.. encoded, Rlp.EmptyListByte];
                Assert.That(() => blockDecoder.DecodeComplete(padded), Throws.TypeOf<RlpReaderException>());
                Transaction[] largeBlock = new Transaction[65];
                Array.Fill(largeBlock, txs[i]);
                byte[][] envelopes = new byte[largeBlock.Length][];
                Array.Fill(envelopes, envelope);
                Assert.That(TxTrie.CalculateRoot(largeBlock), Is.EqualTo(TxTrie.CalculateRoot(envelopes)));
                Assert.That(TxTrie.CalculateRoot(block.Transactions), Is.EqualTo(TxTrie.CalculateRoot(new byte[][] { envelope })));
            }

            using (new NativeDecoderScope(rules[1 - i]))
            {
                Assert.That(() => blockDecoder.Decode(encoded), Throws.TypeOf<RlpReaderException>());
            }
        }
    }

    [Test]
    [NonParallelizable]
    public void RollupX_registration_lets_the_block_body_reader_read_native_transaction_gas()
    {
        EezChainRules rules = EezChainRules.NativeRollupX(new(2, 6, new(1, 0, TestItem.KeccakA, 0, TestItem.KeccakB), 0), TestItem.AddressA);
        INethermindApi api = Substitute.For<INethermindApi>();
        api.TxValidator.Returns(new TxValidator(123));
        api.SpecProvider!.ChainId.Returns(123UL);
        Transaction system = NativeTransaction(rules);
        Transaction history = new NativeHistoryTransaction(NativeHistoryEnvelope.CreateBlocks(1, [new NativeHistoryBlock(1, TestItem.KeccakA.ValueHash256)]));
        try
        {
            new RollupXModule(new EezConfig { Enabled = true }, rules).RegisterTransactionTypes(api);
            byte[] encoded = new BlockDecoder().Encode(new Block(Build.A.BlockHeader.TestObject, new BlockBody([system, history], [], null)));

            Assert.That(BlockBodyDecoder.ReadTransactionGasLimits(encoded, Osaka.Instance), Is.EqualTo(new[] { system.GasLimit, history.GasLimit }));
        }
        finally { EezTestSetup.RegisterRollupXDecoders(); }
    }

    [Test]
    public void Rollup0_native_block_validator_groups_transactions_to_the_eezl2_address_of_the_rules()
    {
        Address otherEezl2 = new("0x00000000000000000000000000000000000Ee702");
        EezChainRules rules = Rollup0ExecutionProfile.Instance.Create(eezl2Address: otherEezl2);
        using NativeDecoderScope decoders = new(rules);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(NativeGroupError(rules, otherEezl2), Is.Null.Or.Not.Contain("destination"));
        Assert.That(NativeGroupError(rules, EezConstants.Eezl2Address), Does.Contain("destination"));
    }

    private static string? NativeGroupError(EezChainRules rules, Address target)
    {
        byte[] selector = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(selector, EezCalldata.ExecuteIncomingCrossChainCallSelector);
        Transaction delivery = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = 123,
            ExtensionData = TestItem.KeccakA,
            To = target,
            GasLimit = 200_000,
            Data = selector,
            SenderAddress = Address.SystemUser,
        };
        IBlockValidator validator = rules.Profile.BindBlockValidator(MainnetSpecProvider.Instance, rules, LimboLogs.Instance)(
            Always.Valid, Substitute.For<IHeaderValidator>(), Always.Valid);
        validator.ValidateBodyAgainstHeader(Build.A.BlockHeader.TestObject, new BlockBody([delivery], [], null), out string? error);
        return error;
    }

    private static Transaction NativeTransaction(EezChainRules rules) =>
        new() { Type = EezConstants.NativeSystemTxType, ChainId = 123, ExtensionData = TestItem.KeccakA, To = rules.Eezl2Address, GasLimit = 200_000 };

    private sealed class CustomPlugin(ChainSpec chain, IEezConfig config, IInitConfig init, bool genesisFails = false)
        : EezPlugin(chain, config, init), INethermindPlugin
    {
        private readonly CustomModule _module = new();
        public int Registrations => _module.Registrations;
        protected override EezExecutionProfile ExecutionProfile { get; } = new CustomProfile(genesisFails);
        protected override EezRollupModule CreateProfileModule(IEezConfig config, EezChainRules rules) => _module;
    }

    private sealed class CustomModule : EezRollupModule
    {
        public int Registrations { get; private set; }
        public override void ValidateRoles() { }
        public override void RegisterTransactionTypes(INethermindApi api) => Registrations++;
    }

    private sealed class CustomProfile(bool genesisFails) : EezExecutionProfile
    {
        public override string Id => "custom";
        protected internal override EezChainRules ReadGenesis(in JsonElement genesis, in JsonElement config) => genesisFails
            ? throw new InvalidOperationException("The genesis reader failed.")
            : CreateRules(EezConstants.Eezl2Address, null, [], null, callsConsensusContracts: true,
                checkDisabledConsensusFields: false);
        protected internal override Func<ITxValidator, IHeaderValidator, IUnclesValidator, IBlockValidator> BindBlockValidator(
            ISpecProvider specs, EezChainRules rules, ILogManager logs) =>
            (tx, header, uncles) => new EezBlockValidator(tx, header, uncles, specs, logs, rules);
    }
}
