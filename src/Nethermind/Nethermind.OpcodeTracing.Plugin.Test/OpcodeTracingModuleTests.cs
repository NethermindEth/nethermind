// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Core;
using Nethermind.Api;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.OpcodeTracing.Plugin.Tracing;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;
using Module = Autofac.Module;

namespace Nethermind.OpcodeTracing.Plugin.Test;

public class OpcodeTracingModuleTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp() => _tempDir = Path.Combine(Path.GetTempPath(), "opcodetrace-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_tempDir, true); } catch { /* best effort cleanup */ }
    }

    [Test]
    public void RealTime_mode_registers_block_tracer_and_no_step()
    {
        using IContainer container = BuildContainer(new OpcodeTracingConfig
        {
            Enabled = true,
            Mode = "RealTime",
            RecentBlocks = 5,
            OutputDirectory = _tempDir
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.Resolve<IEnumerable<StepInfo>>(), Is.Empty);
            Assert.That(ResolveMainProcessingTracers(container), Has.One.InstanceOf<OpcodeBlockTracer>());
        }
    }

    [Test]
    public void RealTime_mode_builds_the_main_processor_once([Values] bool fastSync)
    {
        OpcodeTracingConfig config = new() { Enabled = true, Mode = "RealTime", RecentBlocks = 5, OutputDirectory = _tempDir };
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new SyncConfig { FastSync = fastSync, SnapSync = fastSync }))
            .AddModule(new OpcodeTracingModule(config))
            // Fails on a circular dependency before it overflows the stack
            .AddSingleton<IMainProcessingModule, SingleUseModule>()
            .Build();

        Assert.That(container.Resolve<IMainProcessingContext>().LifetimeScope.Resolve<IEnumerable<IBlockTracer>>(),
            Has.One.InstanceOf<OpcodeBlockTracer>());
    }

    [Test]
    public void RealTime_mode_logs_when_the_node_starts_waiting_for_blocks()
    {
        TestLogger logger = new();
        ISyncStatusTracker syncStatusTracker = Substitute.For<ISyncStatusTracker>();
        using IContainer container = BuildContainer(new OpcodeTracingConfig
        {
            Enabled = true,
            Mode = "RealTime",
            StartBlock = 7,
            EndBlock = 9,
            OutputDirectory = _tempDir
        }, syncStatusTracker, new OneLoggerLogManager(new ILogger(logger)));

        ResolveMainProcessingTracers(container);
        container.Resolve<ISyncStatusTracker>();
        syncStatusTracker.Changed += Raise.EventWith(new SyncStatusChangedEventArgs(SyncStatus.Full, SyncStatus.WaitingForBlock));

        Assert.That(logger.LogList, Has.One.Contains("waiting for new blocks in range 7-9"));
    }

    [Test]
    public void RealTime_mode_with_invalid_config_throws()
    {
        using IContainer container = BuildContainer(new OpcodeTracingConfig
        {
            Enabled = true,
            Mode = "RealTime",
            StartBlock = 10,
            EndBlock = 1,
            OutputDirectory = _tempDir
        });

        // Invalid config makes PrepareAsync throw while resolving the live tracer, aborting startup by design
        // rather than silently running with tracing off.
        Assert.That(() => ResolveMainProcessingTracers(container), Throws.InstanceOf<DependencyResolutionException>());
    }

    [Test]
    public void Retrospective_mode_registers_step_and_no_block_tracer()
    {
        using IContainer container = BuildContainer(new OpcodeTracingConfig
        {
            Enabled = true,
            Mode = "Retrospective",
            StartBlock = 1,
            EndBlock = 3,
            OutputDirectory = _tempDir
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ResolveMainProcessingTracers(container), Is.Empty);
            Assert.That(container.Resolve<IEnumerable<StepInfo>>().Select(static s => s.StepType),
                Has.Member(typeof(StartOpcodeRetrospectiveTracing)));
        }
    }

    private static IContainer BuildContainer(IOpcodeTracingConfig config, ISyncStatusTracker? syncStatusTracker = null, ILogManager? logManager = null) =>
        new ContainerBuilder()
            .AddSingleton<ILogManager>(logManager ?? LimboLogs.Instance)
            .AddSingleton<IInitConfig>(new InitConfig())
            .AddSingleton(Substitute.For<IBlockTree>())
            .AddSingleton(Substitute.For<ISpecProvider>())
            .AddSingleton(Substitute.For<IEthereumEcdsa>())
            .AddSingleton(syncStatusTracker ?? Substitute.For<ISyncStatusTracker>())
            .AddSingleton(Substitute.For<IReadOnlyTxProcessingEnvFactory>())
            .AddModule(new OpcodeTracingModule(config))
            .Build();

    // Mirrors how MainProcessingContext applies the registered IMainProcessingModules and resolves the tracers.
    private static IBlockTracer[] ResolveMainProcessingTracers(IContainer root)
    {
        IMainProcessingModule[] modules = root.Resolve<IMainProcessingModule[]>();
        ILifetimeScope scope = root.BeginLifetimeScope(builder => builder.AddModule(modules));
        return scope.Resolve<IEnumerable<IBlockTracer>>().ToArray();
    }

    private class SingleUseModule : Module, IMainProcessingModule
    {
        private bool _loaded;

        protected override void Load(ContainerBuilder builder)
        {
            if (_loaded) throw new InvalidOperationException("The main processor depends on itself.");
            _loaded = true;
        }
    }
}
