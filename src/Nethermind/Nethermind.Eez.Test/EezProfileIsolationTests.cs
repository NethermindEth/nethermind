// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.KeyStore.Config;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State.Proofs;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezProfileIsolationTests
{
    [TestCase("{}", typeof(EezRollup0Plugin))]
    [TestCase("""{"eezProfile":"custom"}""", typeof(CustomPlugin))]
    public void Genesis_selects_one_plugin_without_changing_shared_registration(string configJson, Type expected)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $"{{\"config\":{configJson}}}");
            IInitConfig init = new InitConfig { ChainSpecPath = path };
            IEezConfig config = new EezConfig { Enabled = true };
            ChainSpec chain = new();
            INethermindPlugin[] plugins = [new EezRollup0Plugin(chain, config, init), new EezRollupXPlugin(chain, config, init), new CustomPlugin(chain, config, init)];
            INethermindPlugin? enabled = null;
            foreach (INethermindPlugin plugin in plugins)
            {
                if (!plugin.Enabled) continue;
                Assert.That(enabled, Is.Null);
                enabled = plugin;
            }
            Assert.That(enabled, Is.TypeOf(expected));
            using IContainer container = new ContainerBuilder().AddModule(enabled!.Module!).Build();
            EezChainRules rules = container.Resolve<EezChainRules>();
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(rules.Profile.Id == "custom", Is.EqualTo(expected == typeof(CustomPlugin)));
            Assert.That(container.Resolve<TxDecoder>(), Is.SameAs(rules.TransactionDecoder));
        }
        finally { File.Delete(path); }
    }

    [TestCase(0)]
    [TestCase(2)]
    public void Eez_startup_requires_exactly_one_matching_profile(int count)
    {
        IEezConfig config = new EezConfig { Enabled = true };
        INethermindPlugin[] plugins = new INethermindPlugin[count];
        Array.Fill(plugins, new CustomPlugin(new ChainSpec(), config, new InitConfig()));
        Assert.That(() => EezPlugin.EnsureSingleProfile(plugins), Throws.TypeOf<InvalidConfigurationException>());
    }

    [TestCase(false, TestName = "InitializeEezPlugin_WithoutEezPlugin_RefusesToStart")]
    [TestCase(true, TestName = "InitializeEezPlugin_GenesisWithoutEezl2Predeploy_RefusesToStart")]
    public void InitializeEezPlugin_InvalidSetup_RefusesToStart(bool withPlugin)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"config":{"eezProfile":"custom"}}""");
            IEezConfig config = new EezConfig { Enabled = true };
            INethermindPlugin[] plugins = withPlugin ? [new CustomPlugin(new ChainSpec(), config, new InitConfig { ChainSpecPath = path })] : [];
            InitializeEezPlugin step = new(plugins, new KeyStoreConfig());
            Assert.That(() => step.Execute(CancellationToken.None), Throws.TypeOf<InvalidConfigurationException>()
                .With.Message.Contains(withPlugin ? "EEZL2 predeploy" : "exactly one installed plugin"));
        }
        finally { File.Delete(path); }
    }

    [Test]
    public void Native_profiles_keep_different_codecs_for_the_same_transaction_type()
    {
        EezChainRules rollup0 = EezChainRules.Rollup0;
        EezChainRules rollupX = EezChainRules.NativeRollupX(new(2, 6, new(1, 0, TestItem.KeccakA, 0, TestItem.KeccakB), 0), TestItem.AddressA);
        Transaction[] txs = [NativeTransaction(rollup0), NativeTransaction(rollupX)];
        EezChainRules[] rules = [rollup0, rollupX];
        for (int i = 0; i < rules.Length; i++)
        {
            EezChainRules selected = rules[i];
            Block block = new(Build.A.BlockHeader.TestObject, new BlockBody([txs[i]], [], null));
            byte[] encoded = selected.BlockDecoder.Encode(block);
            Block decoded = selected.BlockDecoder.Decode(encoded)!;
            byte[] envelope = selected.TransactionDecoder.Encode(txs[i], RlpBehaviors.SkipTypedWrapping);
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(decoded.Transactions[0].To, Is.EqualTo(selected.Eezl2Address));
            ReceiptRecoveryBlock recovered = selected.BlockDecoder.DecodeToReceiptRecoveryBlock(null, encoded, RlpBehaviors.None)!.Value;
            Assert.That(recovered.GetTransaction(0).To, Is.EqualTo(selected.Eezl2Address));
            Assert.That(recovered.GetNextTransaction().To, Is.EqualTo(selected.Eezl2Address));
            byte[] padded = [.. encoded, Rlp.EmptyListByte];
            Assert.That(() => selected.BlockDecoder.DecodeComplete(padded), Throws.TypeOf<RlpReaderException>());
            Transaction[] largeBlock = new Transaction[65];
            Array.Fill(largeBlock, txs[i]);
            byte[][] envelopes = new byte[largeBlock.Length][];
            Array.Fill(envelopes, envelope);
            Assert.That(TxTrie.CalculateRoot(largeBlock, selected.TransactionDecoder), Is.EqualTo(TxTrie.CalculateRoot(envelopes)));
            Assert.That(TxTrie.CalculateRoot(block.Transactions, selected.TransactionDecoder),
                Is.EqualTo(TxTrie.CalculateRoot(new byte[][] { envelope })));
            Assert.That(() => rules[1 - i].BlockDecoder.Decode(encoded), Throws.TypeOf<RlpReaderException>());
        }
    }

    private static Transaction NativeTransaction(EezChainRules rules) =>
        new() { Type = EezConstants.NativeSystemTxType, ChainId = 123, ExtensionData = TestItem.KeccakA, To = rules.Eezl2Address, GasLimit = 200_000 };

    private sealed class CustomPlugin(ChainSpec chain, IEezConfig config, IInitConfig init) : EezPlugin(chain, config, init), INethermindPlugin
    {
        protected override EezExecutionProfile ExecutionProfile { get; } = new CustomProfile();
        protected override EezRollupModule CreateProfileModule(IEezConfig config, EezChainRules rules) => new CustomModule();
    }

    private sealed class CustomModule : EezRollupModule
    {
        public override void ValidateRoles() { }
        public override void RegisterTransactionTypes(INethermindApi api) { }
    }

    private sealed class CustomProfile : EezExecutionProfile
    {
        public override string Id => "custom";
        protected internal override EezChainRules ReadGenesis(in JsonElement genesis, in JsonElement config) =>
            CreateRules(EezConstants.Eezl2Address, null, [], null, callsConsensusContracts: true,
                checkDisabledConsensusFields: false);
        protected internal override Func<ITxValidator, IHeaderValidator, IUnclesValidator, IBlockValidator> BindBlockValidator(
            ISpecProvider specs, EezChainRules rules, ILogManager logs) =>
            (tx, header, uncles) => new EezBlockValidator(tx, header, uncles, specs, logs, rules);
    }
}
