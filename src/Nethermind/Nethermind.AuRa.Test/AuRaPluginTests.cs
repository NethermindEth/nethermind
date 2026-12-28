// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Autofac;
using Nethermind.Api;
using Nethermind.Consensus;
using Nethermind.Consensus.AuRa;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Consensus.AuRa.Validators;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Test.ChainSpecStyle;
using Nethermind.State.OverridableEnv;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.AuRa.Test
{
    public class AuRaPluginTests
    {
        [Test]
        public void Trace_scope_uses_replay_validator()
        {
            ChainSpec chainSpec = CreateChainSpec(useMultiValidator: true);
            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(chainSpec))
                .AddModule(new AuRaModule(chainSpec))
                .AddSingleton<NethermindApi.Dependencies>()
                .AddSingleton<IBlockProcessingQueue>(Substitute.For<IBlockProcessingQueue>())
                .AddSingleton<IAuRaBlockFinalizationManager>(Substitute.For<IAuRaBlockFinalizationManager>())
                .Build();
            IReadOnlyList<IBlockValidationModule> modules = container.Resolve<IReadOnlyList<IBlockValidationModule>>();
            IOverridableEnv env = container.Resolve<ITraceEnvFactory>().CreateForTracing();
            using ILifetimeScope trace = container.BeginLifetimeScope(builder => builder
                .AddModule(modules)
                .AddModule(new TransactionTraceModule(modules))
                .AddModule(env));

            Assert.That(trace.Resolve<IAuRaValidator>(), Is.TypeOf<ReplayAuRaValidator>());
        }

        [Test]
        public void Can_wire_block_producer_from_container()
        {
            ChainSpec chainSpec = CreateChainSpec();

            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(chainSpec))
                .AddModule(new AuRaModule(chainSpec))
                .AddSingleton<NethermindApi.Dependencies>()
                .AddSingleton<IReportingValidator>(NullReportingValidator.Instance)
                .AddSingleton<IBlockProcessingQueue>(Substitute.For<IBlockProcessingQueue>())
                .AddSingleton<IAuRaBlockFinalizationManager>(Substitute.For<IAuRaBlockFinalizationManager>())
                .Build();

            IBlockProducer blockProducer = container.Resolve<IBlockProducerFactory>().InitBlockProducer()!;
            IBlockProducerRunner runner = container.Resolve<IBlockProducerRunnerFactory>().InitBlockProducerRunner(blockProducer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(blockProducer, Is.InstanceOf<AuRaBlockProducer>());
                Assert.That(runner, Is.InstanceOf<StandardBlockProducerRunner>());
            }
        }

        [Test]
        public void Can_resolve_reporting_validator_when_main_block_processor_is_decorated()
        {
            ChainSpec chainSpec = CreateChainSpec(useMultiValidator: true);

            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(chainSpec))
                .AddModule(new AuRaModule(chainSpec))
                .AddSingleton<NethermindApi.Dependencies>()
                .AddSingleton<IMainProcessingModule>(new BlockProcessorDecoratingModule())
                .AddSingleton<IBlockProcessingQueue>(Substitute.For<IBlockProcessingQueue>())
                .AddSingleton<IAuRaBlockFinalizationManager>(Substitute.For<IAuRaBlockFinalizationManager>())
                .Build();

            IReportingValidator reportingValidator = container.Resolve<IReportingValidator>();

            Assert.That(reportingValidator, Is.InstanceOf<MultiValidator>());
        }

        [Test]
        public void Builds_container_when_chainspec_sets_rewrite_bytecode_to_null()
        {
            ChainSpec chainSpec = CreateChainSpec();
            // Mirrors "rewriteBytecode": null in a chainspec JSON, which overwrites the empty default.
            chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<AuRaChainSpecEngineParameters>().RewriteBytecode = null!;

            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(chainSpec))
                .AddModule(new AuRaModule(chainSpec))
                .Build();

            Assert.That(container.IsRegistered<ContractRewriter>(), Is.False);
        }

        [Test]
        public void ApplyToReleaseSpec_sets_Eip158IgnoredAccount()
        {
            AuRaChainSpecEngineParameters parameters = new();
            ReleaseSpec spec = new();

            parameters.ApplyToReleaseSpec(spec, 0, null);

            Assert.That(spec.Eip158IgnoredAccount, Is.EqualTo(Address.SystemUser));
        }

        private static ChainSpec CreateChainSpec(bool useMultiValidator = false) => new()
        {
            SealEngineType = Core.SealEngineType.AuRa,
            Parameters = new ChainParameters(),
            Allocations = [],
            Genesis = Build.A.Block.WithDifficulty(0).WithAura(0, new byte[65]).WithBlobGasUsed(0).TestObject,
            EngineChainSpecParametersProvider = new TestChainSpecParametersProvider(
                new AuRaChainSpecEngineParameters
                {
                    StepDuration = { { 0, 3 } },
                    ValidatorsJson = useMultiValidator
                        ? new AuRaChainSpecEngineParameters.AuRaValidatorJson
                        {
                            Multi =
                            {
                                [0] = new AuRaChainSpecEngineParameters.AuRaValidatorJson { List = [Address.Zero] }
                            }
                        }
                        : new AuRaChainSpecEngineParameters.AuRaValidatorJson { List = [Address.Zero] }
                })
        };

        private sealed class BlockProcessorDecoratingModule : Module, IMainProcessingModule
        {
            protected override void Load(ContainerBuilder builder) =>
                builder.AddDecorator<IBlockProcessor>((_, _) => Substitute.For<IBlockProcessor>());
        }

    }
}
