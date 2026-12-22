// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#pragma warning disable IDE0290 // Test step classes have unused DI parameters by design

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus.AuRa.InitializationSteps;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Init.Steps;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State.OverridableEnv;
using Nethermind.State.Repositories;
using NSubstitute;
using NUnit.Framework;
using CoreBuild = Nethermind.Core.Test.Builders.Build;

namespace Nethermind.Runner.Test.Ethereum.Steps
{
    [TestFixture, Parallelizable(ParallelScope.All)]
    public class EthereumStepsManagerTests
    {
        [Test]
        public async Task Invalid_kzg_setup_exits_without_logging_exception_traces()
        {
            using TempPath setupPath = TempPath.GetTempFile();

            // Isolate the process-wide setup state from other tests that already loaded it.
            AssemblyLoadContext context = new(nameof(Invalid_kzg_setup_exits_without_logging_exception_traces), isCollectible: true);
            ProcessExitSource exitSource = new(CancellationToken.None);
            try
            {
                context.LoadFromAssemblyPath(typeof(KzgPolynomialCommitments).Assembly.Location);
                Type stepType = context.LoadFromAssemblyPath(typeof(InitializePrecompiles).Assembly.Location)
                    .GetType(typeof(InitializePrecompiles).FullName!, throwOnError: true)!;
                InterfaceLogger logger = Substitute.For<InterfaceLogger>();
                logger.IsError.Returns(true);
                IConsensusPlugin consensusPlugin = Substitute.For<IConsensusPlugin>();
                consensusPlugin.ApiType.Returns(typeof(NethermindApi));
                using IContainer container = CreateCommonBuilder(new StepInfo(typeof(StepObservingCancellation)), new StepInfo(stepType))
                    .AddSingleton(consensusPlugin)
                    .AddSingleton<ISpecProvider>(MainnetSpecProvider.Instance)
                    .AddSingleton<IInitConfig>(new InitConfig { KzgSetupPath = setupPath.Path })
                    .AddSingleton<IProcessExitSource>(exitSource)
                    .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
                    .Build();

                await Assert.ThatAsync(() => container.Resolve<EthereumStepsManager>().InitializeAll(exitSource.Token),
                    Throws.InstanceOf<OperationCanceledException>());

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(exitSource.ExitCode, Is.EqualTo(ExitCodes.MissingPrecompile));
                    Assert.That(exitSource.Token.IsCancellationRequested, Is.True);
                    Assert.That(container.Resolve<StepObservingCancellation>().WasExecuted, Is.True);
                    logger.Received(1).Error(Arg.Is<string>(message => message.Contains(setupPath.Path) && message.Contains("Init.KzgSetupPath") && message.Contains("restart")), null);
                    logger.DidNotReceive().Error(Arg.Any<string>(), Arg.Is<Exception?>(exception => exception != null));
                }
            }
            finally
            {
                exitSource.Exit(ExitCodes.Ok);
                context.Unload();
            }
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Failed_optional_step_does_not_log_errors_for_its_dependents(CancellationToken cancellationToken)
        {
            TestErrorLogManager logs = new();
            using IContainer container = CreateNethermindEnvironment(typeof(FailingOptionalStep), typeof(RequiredDependentStep), typeof(RequiredGrandDependentStep));
            using ILifetimeScope scope = container.BeginLifetimeScope(builder => builder
                .AddSingleton<ILogManager>(logs)
                .AddSingleton<EthereumStepsManager>());

            await scope.Resolve<EthereumStepsManager>().InitializeAll(cancellationToken);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(container.Resolve<RequiredDependentStep>().WasExecuted, Is.False);
                Assert.That(container.Resolve<RequiredGrandDependentStep>().WasExecuted, Is.False);
                Assert.That(logs.Errors, Is.Empty);
            }
        }

        [TestCase(true, true, true, true)]
        [TestCase(true, true, false, true)]
        [TestCase(true, false, false, false)]
        [TestCase(false, true, true, true)]
        [TestCase(false, true, true, false)]
        [TestCase(false, true, false, true)]
        [TestCase(false, true, false, false)]
        [TestCase(false, false, false, false)]
        [TestCase(true, true, true, true, true)]
        [TestCase(true, true, false, true, true)]
        [TestCase(true, false, false, false, true)]
        public async Task Warmup_selects_head_before_pivot(bool hasHead, bool hasPivot, bool storedPivot, bool hasPivotHash, bool genesisOnly = false)
        {
            const ulong headTimestamp = MainnetSpecProvider.PragueBlockTimestamp;
            const ulong pivotTimestamp = MainnetSpecProvider.OsakaBlockTimestamp;
            const ulong now = MainnetSpecProvider.BPO2BlockTimestamp;
            Block pivot = CoreBuild.A.Block.WithNumber(25_000_000).WithTimestamp(pivotTimestamp).TestObject;
            SyncConfig syncConfig = new()
            {
                FastSync = true,
                SnapSync = true,
                PivotNumber = hasPivot ? pivot.Number : 0,
                PivotHash = hasPivotHash ? pivot.Hash!.ToString() : null
            };
            using IContainer container = CreateWarmupEnvironment(syncConfig, now);
            IBlockTree tree = container.Resolve<IBlockTree>();
            if (hasHead)
            {
                Block genesis = CoreBuild.A.Block.Genesis.WithTimestamp(MainnetSpecProvider.GenesisBlockTimestamp).TestObject;
                tree.SuggestBlock(genesis);
                Assert.That(tree.TryUpdateMainChain(genesis.Header, true, preloadedBlocks: [genesis]), Is.True);
                if (!genesisOnly)
                {
                    Block head = CoreBuild.A.Block.WithParent(genesis).WithNumber(1).WithTimestamp(headTimestamp).TestObject;
                    tree.SuggestBlock(head);
                    Assert.That(tree.TryUpdateMainChain(head.Header, true, preloadedBlocks: [genesis, head]), Is.True);
                }
            }
            if (storedPivot)
                tree.Insert(pivot.Header, null, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);

            using ILifetimeScope restartedScope = container.BeginLifetimeScope(builder => builder
                .AddSingleton<IBlockTree, BlockTree>()
                .AddSingleton<EvmWarmer>());
            if (hasHead && genesisOnly)
                Assert.That(restartedScope.Resolve<IBlockTree>().Head?.Timestamp, Is.EqualTo(MainnetSpecProvider.GenesisBlockTimestamp));
            EvmWarmer warmer = restartedScope.Resolve<EvmWarmer>();
            ForkActivation expected = hasHead && !genesisOnly ? (1, headTimestamp)
                : hasPivot ? (pivot.Number, storedPivot ? pivotTimestamp : now)
                : (0, hasHead ? MainnetSpecProvider.GenesisBlockTimestamp : 0);
            Assert.That(warmer.GetWarmupActivation(), Is.EqualTo(expected));
            await warmer.Execute(CancellationToken.None);
        }

        [Test]
        public void Warmup_reads_pivot_timestamp_without_creating_a_chain_level()
        {
            BlockHeader pivot = CoreBuild.A.BlockHeader.WithNumber(25_000_000)
                .WithTimestamp(MainnetSpecProvider.OsakaBlockTimestamp).TestObject;
            SyncConfig syncConfig = new() { FastSync = true, SnapSync = true, PivotNumber = pivot.Number, PivotHash = pivot.Hash!.ToString() };
            using IContainer container = CreateWarmupEnvironment(syncConfig, MainnetSpecProvider.BPO2BlockTimestamp);
            EvmWarmer warmer = container.Resolve<EvmWarmer>();
            container.Resolve<IHeaderStore>().Insert(pivot);
            IChainLevelInfoRepository levels = container.Resolve<IChainLevelInfoRepository>();
            Assert.That(levels.LoadLevel(pivot.Number), Is.Null);

            ForkActivation activation = warmer.GetWarmupActivation();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(activation, Is.EqualTo(new ForkActivation(pivot.Number, pivot.Timestamp)));
                Assert.That(levels.LoadLevel(pivot.Number), Is.Null);
            }
        }

        [Test]
        public async Task Warmup_does_nothing_when_disabled()
        {
            IOverridableEnvFactory envFactory = Substitute.For<IOverridableEnvFactory>();
            using IContainer container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(new SyncConfig(), new InitConfig { EvmWarmupEnabled = false }))
                .AddSingleton(envFactory)
                .AddSingleton<EvmWarmer>()
                .Build();

            await container.Resolve<EvmWarmer>().Execute(CancellationToken.None);

            envFactory.DidNotReceive().Create();
        }

        private static IContainer CreateWarmupEnvironment(SyncConfig syncConfig, ulong now) => new ContainerBuilder()
            .AddModule(new TestNethermindModule(syncConfig))
            .AddSingleton<ITimestamper>(new ManualTimestamper(DateTimeOffset.FromUnixTimeSeconds((long)now).UtcDateTime))
            .AddSingleton<EvmWarmer>()
            .Build();

        [Test]
        public async Task When_no_assemblies_defined()
        {
            await using IContainer container = CreateNethermindEnvironment();
            EthereumStepsManager stepsManager = container.Resolve<EthereumStepsManager>();

            using CancellationTokenSource source = new(TimeSpan.FromSeconds(30));
            await stepsManager.InitializeAll(source.Token);
        }

        [Test]
        public async Task With_steps_from_here_AuRa()
        {
            await using IContainer container = CreateAuraApi(
                typeof(StepCStandard),
                typeof(StepCAuRa)
            );

            EthereumStepsManager stepsManager = container.Resolve<EthereumStepsManager>();

            Assert.That(async () => await stepsManager.InitializeAll(CancellationToken.None),
                Throws.TypeOf<TestException>());
        }

        [Test]
        public async Task With_failing_steps()
        {
            await using IContainer container = CreateNethermindEnvironment(
                new StepInfo(typeof(StepForever))
            );

            EthereumStepsManager stepsManager = container.Resolve<EthereumStepsManager>();
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(1));
            try
            {
                await stepsManager.InitializeAll(source.Token);
            }
            catch (Exception e)
            {
                if (!(e is OperationCanceledException))
                {
                    Assert.Fail($"Exception should be {nameof(OperationCanceledException)}. Received {e}");
                }
            }
        }

        [Test]
        public async Task Should_Unwrap_InvalidConfigurationException()
        {
            await using IContainer container = CreateNethermindEnvironment(
                new StepInfo(typeof(FailedConstructorWithInvalidConfigurationStep))
            );

            EthereumStepsManager stepsManager = container.Resolve<EthereumStepsManager>();
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(30));

            Func<Task> act = () => stepsManager.InitializeAll(source.Token);
            Assert.That(async () => await act(), Throws.TypeOf<InvalidConfigurationException>());
        }

        [TestCase(typeof(ThrowingConstructorStep))]
        [TestCase(typeof(OptionalStepThrowingOnFirstConstruction))]
        public async Task Step_whose_constructor_throws_is_constructed_once_and_fails_the_run(Type stepType)
        {
            ConstructorAttempts attempts = new();
            TestErrorLogManager logs = new();
            IConsensusPlugin consensusPlugin = Substitute.For<IConsensusPlugin>();
            consensusPlugin.ApiType.Returns(typeof(NethermindApi));
            await using IContainer container = CreateCommonBuilder(new StepInfo(stepType))
                .AddSingleton(consensusPlugin)
                .AddSingleton(attempts)
                .AddSingleton<ILogManager>(logs)
                .Build();
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(30));

            StepDependencyException? exception = await Assert.ThrowsAsync<StepDependencyException>(() => container.Resolve<EthereumStepsManager>().InitializeAll(source.Token));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(attempts.Count, Is.EqualTo(1));
                Assert.That(exception?.GetBaseException().Message, Is.EqualTo("attempt 1"));
                Assert.That(logs.Errors.Count(static error => error.Text.Contains("failed after")), Is.EqualTo(1));
            }
        }

        [TestCase(false, "SelfDependentStep", typeof(SelfDependentStep))]
        [TestCase(true, "SelfDependentStep", typeof(SelfDependentStep))]
        [TestCase(false, "CycleStepA, CycleStepB", typeof(CycleStepA), typeof(CycleStepB), typeof(StepAfterCycle))]
        [TestCase(true, "CycleStepA, CycleStepB", typeof(CycleStepA), typeof(CycleStepB), typeof(StepAfterCycle))]
        public async Task Dependency_cycle_fails_the_run_naming_the_steps_on_it(bool debugLogging, string cycle, params Type[] steps)
        {
            await using IContainer container = CreateNethermindEnvironment(steps.Select(static step => new StepInfo(step)));
            using ILifetimeScope scope = container.BeginLifetimeScope(builder => builder
                .AddSingleton<ILogManager>(debugLogging ? LimboLogs.Instance : NullLogManager.Instance)
                .AddSingleton<EthereumStepsManager>());
            // Without the check the steps wait for each other until the run is cancelled.
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(5));

            Assert.That(async () => await scope.Resolve<EthereumStepsManager>().InitializeAll(source.Token),
                Throws.TypeOf<StepDependencyException>().With.Message.EqualTo($"Steps depend on each other in a cycle: {cycle}."));
        }

        [Test]
        public async Task Dependency_cycle_with_a_two_step_tail_names_only_the_cycle()
        {
            await using IContainer container = CreateNethermindEnvironment(
                typeof(StepBehindStepAfterCycle), typeof(StepAfterCycle), typeof(CycleStepA), typeof(CycleStepB));
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(5));

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(source.Token),
                Throws.TypeOf<StepDependencyException>().With.Message.EqualTo("Steps depend on each other in a cycle: CycleStepA, CycleStepB."));
        }

        [Test]
        public async Task Dependency_cycles_joined_by_a_step_name_only_the_cycles()
        {
            await using IContainer container = CreateNethermindEnvironment(
                typeof(CycleStepA), typeof(CycleStepB), typeof(StepAfterCycle), typeof(SecondCycleStepA), typeof(SecondCycleStepB));
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(5));

            // StepAfterCycle waits for the first cycle and the second waits for it, but it is on neither cycle.
            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(source.Token),
                Throws.TypeOf<StepDependencyException>().With.Message.EqualTo(
                    "Steps depend on each other in a cycle: CycleStepA, CycleStepB, SecondCycleStepA, SecondCycleStepB."));
        }

        // The cycle check runs on the graph that will execute: after target pruning and after skipped steps are cleared.
        [Test]
        [CancelAfter(5000)]
        public async Task Target_outside_a_dependency_cycle_runs(CancellationToken cancellationToken)
        {
            await using IContainer container = CreateNethermindEnvironment(
                typeof(StepA), command: null, [typeof(StepA), typeof(CycleStepA), typeof(CycleStepB)]);

            await container.Resolve<EthereumStepsManager>().InitializeAll(cancellationToken);

            Assert.That(container.Resolve<StepA>().WasExecuted, Is.True);
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Dependency_cycle_broken_by_a_skipped_step_runs(CancellationToken cancellationToken)
        {
            await using IContainer container = CreateNethermindEnvironment(typeof(CycleStepA), typeof(CycleStepB));

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeThrough(typeof(CycleStepA), cancellationToken, typeof(CycleStepB)),
                Throws.Nothing);
        }

        [Test]
        public async Task Dependency_cycle_behind_a_target_fails_the_run([Values] bool through)
        {
            await using IContainer container = through
                ? CreateNethermindEnvironment(typeof(CycleStepA), typeof(CycleStepB), typeof(StepAfterCycle))
                : CreateNethermindEnvironment(typeof(StepAfterCycle), command: null, [typeof(CycleStepA), typeof(CycleStepB), typeof(StepAfterCycle)]);
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(5));
            EthereumStepsManager manager = container.Resolve<EthereumStepsManager>();

            Assert.That(async () => await (through ? manager.InitializeThrough(typeof(StepAfterCycle), source.Token) : manager.InitializeAll(source.Token)),
                Throws.TypeOf<StepDependencyException>().With.Message.EqualTo("Steps depend on each other in a cycle: CycleStepA, CycleStepB."));
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Dependency_tree_names_steps_sharing_a_name_in_full(CancellationToken cancellationToken)
        {
            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsDebug.Returns(true);
            ConcurrentQueue<string> debugMessages = new();
            logger.When(static l => l.Debug(Arg.Any<string>())).Do(call => debugMessages.Enqueue(call.ArgAt<string>(0)));
            await using IContainer container = CreateNethermindEnvironment(
                typeof(PluginOne.SharedNameStep), typeof(PluginTwo.SharedNameStep), typeof(StepA));
            using ILifetimeScope scope = container.BeginLifetimeScope(builder => builder
                .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
                .AddSingleton<EthereumStepsManager>());

            await scope.Resolve<EthereumStepsManager>().InitializeAll(cancellationToken);

            string first = typeof(PluginOne.SharedNameStep).FullName!;
            string second = typeof(PluginTwo.SharedNameStep).FullName!;
            string nl = Environment.NewLine;
            Assert.That(debugMessages, Has.One.EqualTo(
                $"Ethereum steps dependency tree:\n● {nameof(StepA)}{nl}○ {first}{nl}  ● {second} (depends on {first}){nl}"));
        }

        /// <summary>Holds a step named like the one in <see cref="PluginTwo"/>, as two plugins' steps may be.</summary>
        private static class PluginOne
        {
            internal class SharedNameStep : IStep
            {
                public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
            }
        }

        private static class PluginTwo
        {
            [RunnerStepDependencies(typeof(PluginOne.SharedNameStep))]
            internal class SharedNameStep : IStep
            {
                public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
            }
        }

        [Test]
        public async Task With_constructor_without_nethermind_api()
        {
            await using IContainer container = CreateNethermindEnvironment(
                new StepInfo(typeof(StepWithLogManagerInConstructor))
            );

            EthereumStepsManager stepsManager = container.Resolve<EthereumStepsManager>();
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(30));
            await stepsManager.InitializeAll(source.Token);

            Assert.That(container.Resolve<StepWithLogManagerInConstructor>().WasExecuted, Is.True);
        }

        [Test]
        public async Task With_ambiguous_steps()
        {
            await using IContainer container = CreateNethermindEnvironment(
                new StepInfo(typeof(StepWithLogManagerInConstructor)),
                new StepInfo(typeof(StepWithSameBaseStep))
            );

            EthereumStepsManager stepsManager = container.Resolve<EthereumStepsManager>();
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(30));
            Func<Task> act = async () => await stepsManager.InitializeAll(source.Token);
            Assert.That(async () => await act(), Throws.TypeOf<StepDependencyException>());
        }

        // InitializeAll throws on a cancelled token after its steps finish, so the budget must cover the whole run on a
        // slow runner, not only the steps.
        [Test]
        [CancelAfter(30_000)]
        public async Task With_dependent_step(CancellationToken cancellationToken)
        {
            await using IContainer container = CreateNethermindEnvironment(
                new StepInfo(typeof(StepB)),
                new StepInfo(typeof(StepCStandard)),
                new StepInfo(typeof(StepE))
            );

            EthereumStepsManager stepsManager = container.Resolve<EthereumStepsManager>();
            Task initTask = stepsManager.InitializeAll(cancellationToken);
            await Task.Delay(100, cancellationToken);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(initTask.IsCompleted, Is.False);

                Assert.That(container.Resolve<StepB>().WasExecuted, Is.False);
            }
            container.Resolve<StepE>().Waiter.SetResult();
            await initTask;

            Assert.That(container.Resolve<StepB>().WasExecuted, Is.True);
        }

        private static readonly StepInfo[] _targetGraph =
            [typeof(StepA), typeof(StepB), typeof(StepCStandard), typeof(StepE), typeof(CommandStep)];

        private static IEnumerable<TestCaseData> TargetCases()
        {
            yield return new TestCaseData(typeof(StepB), null, new[] { typeof(StepB), typeof(StepC), typeof(StepE) })
                .SetName("Target pulls in its declared dependency and an inverted dependents edge");
            yield return new TestCaseData(typeof(StepCStandard), null, new[] { typeof(StepC) })
                .SetName("Target given as the concrete implementation resolves to its base slot");
            yield return new TestCaseData(typeof(StepA), null, new[] { typeof(StepA) })
                .SetName("Dependency-free target runs alone");
            yield return new TestCaseData(null, null, new[] { typeof(StepA), typeof(StepB), typeof(StepC), typeof(StepE) })
                .SetName("Without a target every step but the command step runs");
            yield return new TestCaseData(null, CommandStep.CommandName, new[] { typeof(CommandStep) })
                .SetName("Command name selects the command step");
        }

        [TestCaseSource(nameof(TargetCases))]
        [CancelAfter(5000)]
        public async Task Only_the_target_closure_runs(Type? target, string? command, Type[] expectedExecuted)
        {
            await using IContainer container = CreateNethermindEnvironment(target, command, _targetGraph);

            // StepE blocks until released; it is in the graph to prove an inverted `dependents:` edge is followed.
            container.Resolve<StepE>().Waiter.SetResult();

            await container.Resolve<EthereumStepsManager>().InitializeAll(CancellationToken.None);

            Type[] executed = [.. _targetGraph
                .Where(step => ((IRecordingStep)container.Resolve(step.StepType)).WasExecuted)
                .Select(step => step.StepBaseType)];

            Assert.That(executed, Is.EquivalentTo(expectedExecuted));
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Target_that_completes_leaves_the_run_successful([Values] bool hasTarget, CancellationToken cancellationToken)
        {
            await using IContainer container = CreateNethermindEnvironment(
                hasTarget ? typeof(StepA) : null, command: null, [typeof(StepA)]);

            await container.Resolve<EthereumStepsManager>().InitializeAll(cancellationToken);

            Assert.That(container.Resolve<StepA>().WasExecuted, Is.True);
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Step_cancelled_without_shutdown_fails_the_run([Values] bool selected, [Values] bool withDependents, CancellationToken cancellationToken)
        {
            // A TaskCanceledException raised inside a step is not a shutdown, so it must fail the run rather than
            // read as a clean cancellation, and the dependents waiting on the step must finish rather than hang.
            StepInfo[] steps = withDependents
                ? [typeof(SelfCancellingStep), typeof(SelfCancellingStepDependent), typeof(SelfCancellingStepGrandDependent)]
                : [typeof(SelfCancellingStep)];
            await using IContainer container = CreateNethermindEnvironment(
                selected ? steps[^1].StepBaseType : null, command: null, steps);

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(cancellationToken),
                Throws.TypeOf<StepDependencyException>().With.InnerException.TypeOf<TaskCanceledException>());
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Failing_optional_step_fails_the_run_only_when_selected([Values] bool selected, CancellationToken cancellationToken)
        {
            await using IContainer container = CreateNethermindEnvironment(
                selected ? typeof(FailingOptionalStep) : null, command: null, [typeof(FailingOptionalStep)]);

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(cancellationToken),
                selected ? Throws.TypeOf<TestException>() : Throws.Nothing);
        }

        // Masking is a process-wide flag, so these cases must not run alongside other tests.
        [TestCase(typeof(FailingStepWithDetails), false, false)]
        [TestCase(typeof(FailingStepWithDetails), false, true)]
        [TestCase(typeof(FailingOptionalStepWithDetails), false, false)]
        [TestCase(typeof(FailingOptionalStepWithDetails), false, true)]
        [TestCase(typeof(FailingOptionalStepWithDetails), true, false)]
        [TestCase(typeof(FailingOptionalStepWithDetails), true, true)]
        // A step cancelled without a shutdown request is logged by the same two lines.
        [TestCase(typeof(FailingStepWithDetails), false, true, true)]
        [TestCase(typeof(FailingOptionalStepWithDetails), false, true, true)]
        [NonParallelizable]
        public async Task Failed_step_is_logged_without_exception_details_when_masking(Type stepType, bool selected, bool masked, bool cancelled = false)
        {
            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsError.Returns(true);
            logger.IsWarn.Returns(true);
            ConcurrentQueue<(string Text, Exception? Exception)> errors = new();
            ConcurrentQueue<string> warnings = new();
            logger.When(static l => l.Error(Arg.Any<string>(), Arg.Any<Exception?>()))
                .Do(call => errors.Enqueue((call.ArgAt<string>(0), call.ArgAt<Exception?>(1))));
            logger.When(static l => l.Warn(Arg.Any<string>())).Do(call => warnings.Enqueue(call.ArgAt<string>(0)));
            await using IContainer container = CreateNethermindEnvironment(selected ? stepType : null, command: null, [stepType]);
            using ILifetimeScope scope = container.BeginLifetimeScope(builder => builder
                .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(logger)))
                .AddSingleton<EthereumStepsManager>());
            FailingStepWithDetails step = (FailingStepWithDetails)container.Resolve(stepType);
            if (cancelled)
                step.Thrown = new OperationCanceledException(FailingStepWithDetails.OuterDetail, new InvalidOperationException(FailingStepWithDetails.InnerDetail));
            Exception thrown = step.Thrown;
            bool fatal = selected || stepType == typeof(FailingStepWithDetails);

            bool previous = SensitiveLogMasking.Enabled;
            SensitiveLogMasking.Enabled = masked;
            try
            {
                using CancellationTokenSource source = new(TimeSpan.FromSeconds(5));
                // A cancellation that nobody requested fails the run wrapped, so it does not read as a shutdown.
                Assert.That(async () => await scope.Resolve<EthereumStepsManager>().InitializeAll(source.Token),
                    !fatal ? Throws.Nothing
                    : cancelled ? Throws.TypeOf<StepDependencyException>().With.InnerException.SameAs(thrown)
                    : Throws.Exception.SameAs(thrown));
            }
            finally
            {
                SensitiveLogMasking.Enabled = previous;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(errors, Has.Count.EqualTo(fatal ? 1 : 0));
                Assert.That(warnings, Has.Count.EqualTo(fatal ? 0 : 1));
                foreach ((string text, Exception? exception) in errors)
                {
                    Assert.That(text, Does.Contain("failed after").And.Not.Contain(FailingStepWithDetails.OuterDetail).And.Not.Contain(FailingStepWithDetails.InnerDetail));
                    Assert.That(exception, masked ? Is.Null : Is.SameAs(thrown));
                }

                foreach (string text in warnings)
                {
                    Assert.That(text, masked
                        ? Does.EndWith($"ms {thrown.GetType().Name}").And.Not.Contain(FailingStepWithDetails.OuterDetail).And.Not.Contain(FailingStepWithDetails.InnerDetail)
                        : Does.EndWith($"ms {thrown}").And.Contain(FailingStepWithDetails.InnerDetail));
                }
            }
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Optional_step_cancelled_without_shutdown_fails_the_run_only_when_selected([Values] bool selected, CancellationToken cancellationToken)
        {
            await using IContainer container = CreateNethermindEnvironment(
                selected ? typeof(SelfCancellingOptionalStep) : null, command: null, [typeof(SelfCancellingOptionalStep)]);

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(cancellationToken),
                selected
                    ? Throws.TypeOf<StepDependencyException>().With.InnerException.TypeOf<OperationCanceledException>()
                    : Throws.Nothing);
        }

        [Test]
        public async Task Run_interrupted_by_shutdown_does_not_report_success([Values] bool hasTarget)
        {
            await using IContainer container = CreateNethermindEnvironment(
                hasTarget ? typeof(StepForever) : null, command: null, [typeof(StepForever)]);
            using CancellationTokenSource cancellation = new(TimeSpan.FromMilliseconds(200));

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(cancellation.Token),
                Throws.InstanceOf<OperationCanceledException>());
        }

        [Test]
        public async Task A_failing_ancestor_fails_the_run_with_its_own_error()
        {
            // StepCAuRa throws; StepB depends on StepC, so the target is cancelled by the ancestor rather than
            // faulting itself. The ancestor's exception is the useful one to surface.
            await using IContainer container = CreateAuraApi(
                typeof(StepB), command: null, [typeof(StepB), typeof(StepCAuRa)]);
            EthereumStepsManager manager = container.Resolve<EthereumStepsManager>();
            using CancellationTokenSource source = new(TimeSpan.FromSeconds(5));

            Assert.That(async () => await manager.InitializeAll(source.Token),
                Throws.TypeOf<TestException>());
        }

        [Test]
        public async Task Unknown_command_reports_the_available_ones()
        {
            await using IContainer container = CreateNethermindEnvironment(target: null, command: "no-such-command", _targetGraph);

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(CancellationToken.None),
                Throws.TypeOf<InvalidConfigurationException>()
                    .With.Message.Contains(CommandStep.CommandName)
                    .And.Property(nameof(InvalidConfigurationException.ExitCode)).EqualTo(ExitCodes.UnrecognizedOption));
        }

        [Test]
        public async Task Arguments_to_a_command_that_takes_none_are_rejected()
        {
            await using IContainer container = CreateNethermindEnvironment(target: null, CommandStep.CommandName, _targetGraph, ["extra"]);

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(CancellationToken.None),
                Throws.TypeOf<InvalidConfigurationException>()
                    .With.Message.Contains("extra")
                    .And.Property(nameof(InvalidConfigurationException.ExitCode)).EqualTo(ExitCodes.UnrecognizedOption));
        }

        [Test]
        public async Task Unregistered_target_names_the_registered_steps()
        {
            await using IContainer container = CreateNethermindEnvironment(typeof(StepA), command: null, [typeof(StepB), typeof(StepCStandard)]);

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(CancellationToken.None),
                Throws.TypeOf<StepDependencyException>().With.Message.Contains(nameof(StepB)));
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Config_and_command_selecting_the_same_step_is_not_a_conflict(CancellationToken cancellationToken)
        {
            // The production path for a config-backed command: the command names the step and the configuration
            // that the job needs selects the very same one.
            await using IContainer container = CreateNethermindEnvironment(
                typeof(CommandStep), CommandStep.CommandName, _targetGraph);

            container.Resolve<StepE>().Waiter.SetResult();
            await container.Resolve<EthereumStepsManager>().InitializeAll(cancellationToken);

            Assert.That(container.Resolve<CommandStep>().WasExecuted, Is.True);
        }

        [Test]
        public async Task Two_distinct_targets_are_rejected()
        {
            await using IContainer container = CreateNethermindEnvironment(typeof(StepA), CommandStep.CommandName, _targetGraph);

            Assert.That(async () => await container.Resolve<EthereumStepsManager>().InitializeAll(CancellationToken.None),
                Throws.TypeOf<InvalidConfigurationException>()
                    .With.Property(nameof(InvalidConfigurationException.ExitCode)).EqualTo(ExitCodes.ConflictingConfigurations));
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Pruned_steps_are_never_started(CancellationToken cancellationToken)
        {
            // StepForever would never complete, so reaching the end proves it was not merely side-effect free.
            await using IContainer container = CreateNethermindEnvironment(
                typeof(StepA), command: null, [typeof(StepA), typeof(StepForever)]);

            await container.Resolve<EthereumStepsManager>().InitializeAll(cancellationToken);

            Assert.That(container.Resolve<StepA>().WasExecuted, Is.True);
        }

        [Test]
        [CancelAfter(5000)]
        public async Task Target_initialization_follows_dependencies_and_plugin_dependents([Values] bool alreadyInitialized, CancellationToken cancellationToken)
        {
            await using IContainer container = CreateNethermindEnvironment(
                new StepInfo(typeof(StepB)),
                new StepInfo(typeof(StepCStandard)),
                new StepInfo(typeof(StepE)),
                new StepInfo(typeof(FailedConstructorWithInvalidConfigurationStep)));
            Task initialization = container.Resolve<EthereumStepsManager>().InitializeThrough(typeof(StepB), cancellationToken,
                alreadyInitialized ? [typeof(StepE)] : []);
            if (!alreadyInitialized)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(initialization.IsCompleted, Is.False);
                    Assert.That(container.Resolve<StepB>().WasExecuted, Is.False);
                }
                container.Resolve<StepE>().Waiter.SetResult();
            }
            await initialization.WaitAsync(cancellationToken);
            Assert.That(container.Resolve<StepB>().WasExecuted, Is.True);
        }

        private static IContainer CreateNethermindEnvironment(params IEnumerable<StepInfo> stepInfos) =>
            CreateNethermindEnvironment(target: null, command: null, stepInfos);

        private static IContainer CreateNethermindEnvironment(Type? target, string? command, IEnumerable<StepInfo> stepInfos, string[]? arguments = null)
        {
            IConsensusPlugin consensusPlugin = Substitute.For<IConsensusPlugin>();
            consensusPlugin.ApiType.ReturnsForAnyArgs(typeof(NethermindApi));

            ContainerBuilder builder = CreateCommonBuilder(stepInfos)
                .AddSingleton<IConsensusPlugin>(consensusPlugin)
                .Bind<INethermindApi, NethermindApi>();

            if (target is not null) builder.SelectStepTarget(target);
            if (command is not null) builder.AddSingleton(new StepCommandSelection(command, arguments ?? []));

            return builder.Build();
        }

        private static IContainer CreateAuraApi(params IEnumerable<StepInfo> stepInfos) =>
            CreateAuraApi(target: null, command: null, stepInfos);

        private static IContainer CreateAuraApi(Type? target, string? command, IEnumerable<StepInfo> stepInfos)
        {
            IConsensusPlugin consensusPlugin = Substitute.For<IConsensusPlugin>();
            consensusPlugin.ApiType.ReturnsForAnyArgs(typeof(AuRaNethermindApi));

            ContainerBuilder builder = CreateCommonBuilder(stepInfos)
                .AddSingleton<AuRaNethermindApi>()
                .AddSingleton<IConsensusPlugin>(consensusPlugin)
                .Bind<INethermindApi, AuRaNethermindApi>();

            if (target is not null) builder.SelectStepTarget(target);
            if (command is not null) builder.AddSingleton(new StepCommandSelection(command, []));

            return builder.Build();
        }

        private static ContainerBuilder CreateCommonBuilder(params IEnumerable<StepInfo> stepInfos)
        {
            ContainerBuilder builder = new ContainerBuilder()
                .AddSingleton<INethermindApi, NethermindApi>()
                .AddSingleton<NethermindApi.Dependencies>()
                .AddSingleton<IConfigProvider>(new ConfigProvider())
                .AddSingleton(new EthereumJsonSerializer())
                .Bind<IJsonSerializer, EthereumJsonSerializer>()
                .AddSingleton<ILogManager>(LimboLogs.Instance)
                .AddSingleton<ChainSpec>(new ChainSpec())
                .AddSingleton<ISpecProvider>(Substitute.For<ISpecProvider>())
                .AddSingleton<IProcessExitSource>(Substitute.For<IProcessExitSource>())
                .AddSingleton<IDisposableStack, AutofacDisposableStack>()
                .AddSingleton<IEthereumStepsLoader, EthereumStepsLoader>()
                .AddSingleton<EthereumStepsManager>()
                .AddSingleton<ILogManager>(LimboLogs.Instance);

            foreach (StepInfo stepInfo in stepInfos)
            {
                builder.AddStep(stepInfo);
            }

            return builder;
        }
    }

    public class FailingOptionalStep : IStep
    {
        public bool MustInitialize => false;

        public Task Execute(CancellationToken cancellationToken) => throw new TestException();
    }

    /// <summary>Fails with a message and an inner exception that masked logs must not show.</summary>
    /// <remarks>Internal, so <c>EthereumStepsLoaderTests.LoadStepsFromHere</c> does not list it.</remarks>
    internal class FailingStepWithDetails : IStep
    {
        public const string OuterDetail = "outer-detail-7d1f";
        public const string InnerDetail = "inner-detail-3b9e";

        public Exception Thrown { get; set; } = new InvalidOperationException(OuterDetail, new InvalidOperationException(InnerDetail));

        public virtual bool MustInitialize => true;

        public Task Execute(CancellationToken cancellationToken) => throw Thrown;
    }

    internal class FailingOptionalStepWithDetails : FailingStepWithDetails
    {
        public override bool MustInitialize => false;
    }

    /// <summary>An optional step that ends Canceled without anyone requesting cancellation, e.g. its own timeout.</summary>
    public class SelfCancellingOptionalStep : IStep
    {
        public bool MustInitialize => false;

        public Task Execute(CancellationToken cancellationToken) => throw new OperationCanceledException();
    }

    [RunnerStepDependencies(typeof(FailingOptionalStep))]
    public class RequiredDependentStep : IStep, IRecordingStep
    {
        public bool WasExecuted { get; private set; }

        public Task Execute(CancellationToken cancellationToken)
        {
            WasExecuted = true;
            return Task.CompletedTask;
        }
    }

    [RunnerStepDependencies(typeof(RequiredDependentStep))]
    public class RequiredGrandDependentStep : IStep, IRecordingStep
    {
        public bool WasExecuted { get; private set; }

        public Task Execute(CancellationToken cancellationToken)
        {
            WasExecuted = true;
            return Task.CompletedTask;
        }
    }

    public class StepObservingCancellation : IStep, IRecordingStep
    {
        public bool WasExecuted { get; private set; }

        public async Task Execute(CancellationToken cancellationToken)
        {
            WasExecuted = true;
            TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = cancellationToken.Register(() => cancelled.TrySetResult());
            await cancelled.Task;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    public class StepLong : IStep
    {
        public async Task Execute(CancellationToken cancellationToken) => await Task.Delay(100000, cancellationToken);

        public StepLong(NethermindApi runnerContext)
        {
        }
    }


    public abstract class BaseStep : IStep
    {
        public abstract Task Execute(CancellationToken cancellationToken);
    }

#pragma warning disable CS9113 // Parameter is unread.
    public class StepWithLogManagerInConstructor(ILogManager _) : BaseStep
#pragma warning restore CS9113 // Parameter is unread.
    {
        public bool WasExecuted { get; set; }

        public override Task Execute(CancellationToken cancellationToken)
        {
            WasExecuted = true;
            return Task.CompletedTask;
        }
    }

    public class StepWithSameBaseStep() : BaseStep
    {
        public override Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Ends Canceled without anyone requesting cancellation, e.g. an HTTP timeout inside a step.</summary>
    public class SelfCancellingStep : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => throw new TaskCanceledException();
    }

    [RunnerStepDependencies(typeof(SelfCancellingStep))]
    public class SelfCancellingStepDependent : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [RunnerStepDependencies(typeof(SelfCancellingStepDependent))]
    public class SelfCancellingStepGrandDependent : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public class StepForever : IStep
    {
        public async Task Execute(CancellationToken cancellationToken) => await Task.Delay(100000, cancellationToken);

        public StepForever(NethermindApi runnerContext)
        {
        }
    }

    /// <summary>Lets a test assert which steps of a graph actually ran.</summary>
    public interface IRecordingStep
    {
        bool WasExecuted { get; }
    }

    public class StepA : IStep, IRecordingStep
    {
        public bool WasExecuted { get; private set; }

        public Task Execute(CancellationToken cancellationToken)
        {
            WasExecuted = true;
            return Task.CompletedTask;
        }

        public StepA(NethermindApi runnerContext)
        {
        }
    }

    [RunnerStepDependencies(typeof(StepC))]
    public class StepB : IStep, IRecordingStep
    {
        public bool WasExecuted { get; private set; }

        public Task Execute(CancellationToken cancellationToken)
        {
            WasExecuted = true;
            return Task.CompletedTask;
        }

        public StepB(NethermindApi runnerContext)
        {
        }
    }

    public abstract class StepC : IStep, IRecordingStep
    {
        public bool WasExecuted { get; private set; }

        public virtual Task Execute(CancellationToken cancellationToken)
        {
            WasExecuted = true;
            return Task.CompletedTask;
        }
    }

    [StepCommand(CommandStep.CommandName, "A step that only runs when it is the target.")]
    public class CommandStep : IStep, IRecordingStep
    {
        public const string CommandName = "test-command";

        public bool WasExecuted { get; private set; }

        public Task Execute(CancellationToken cancellationToken)
        {
            WasExecuted = true;
            return Task.CompletedTask;
        }
    }

    public abstract class StepD : IStep
    {
        public virtual Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [RunnerStepDependencies(dependencies: [], dependents: [typeof(StepB)])]
    public class StepE : IStep, IRecordingStep
    {
        public TaskCompletionSource Waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool WasExecuted { get; private set; }

        public virtual async Task Execute(CancellationToken cancellationToken)
        {
            WasExecuted = true;
            await Waiter.Task;
        }
    }

    /// <summary>
    /// Designed to fail
    /// </summary>
    public class StepCAuRa : StepC
    {
        public StepCAuRa(AuRaNethermindApi runnerContext)
        {
        }

        public override async Task Execute(CancellationToken cancellationToken) => await Task.Run(static () => throw new TestException(), CancellationToken.None);
    }

    public class StepCStandard : StepC
    {
        public StepCStandard(NethermindApi runnerContext)
        {
        }
    }

    public class FailedConstructorWithInvalidConfigurationStep : StepC
    {
        public FailedConstructorWithInvalidConfigurationStep() => throw new InvalidConfigurationException("Invalid config", -1);
    }

    /// <summary>Counts the constructor calls of the steps that receive it.</summary>
    public class ConstructorAttempts
    {
        public int Count { get; set; }
    }

    public class ThrowingConstructorStep : IStep
    {
        public ThrowingConstructorStep(ConstructorAttempts attempts) => throw new InvalidOperationException($"attempt {++attempts.Count}");

        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>An optional step whose constructor throws only the first time it runs.</summary>
    public class OptionalStepThrowingOnFirstConstruction : IStep
    {
        public OptionalStepThrowingOnFirstConstruction(ConstructorAttempts attempts)
        {
            if (++attempts.Count == 1) throw new InvalidOperationException("attempt 1");
        }

        public bool MustInitialize => false;

        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [RunnerStepDependencies(typeof(SelfDependentStep))]
    public class SelfDependentStep : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [RunnerStepDependencies(typeof(CycleStepB))]
    public class CycleStepA : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [RunnerStepDependencies(typeof(CycleStepA))]
    public class CycleStepB : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [RunnerStepDependencies(typeof(CycleStepA))]
    public class StepAfterCycle : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [RunnerStepDependencies(typeof(StepAfterCycle))]
    public class StepBehindStepAfterCycle : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [RunnerStepDependencies(typeof(StepAfterCycle), typeof(SecondCycleStepB))]
    public class SecondCycleStepA : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [RunnerStepDependencies(typeof(SecondCycleStepA))]
    public class SecondCycleStepB : IStep
    {
        public Task Execute(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    class TestException : Exception
    {
    }
}
