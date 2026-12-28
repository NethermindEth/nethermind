// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.Tracing.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State;
using Nethermind.State.OverridableEnv;
using NUnit.Framework;

namespace Nethermind.Evm.Test.OverridableEnv;

[Parallelizable(ParallelScope.All)]
public class DisposableScopeOverridableEnvTests
{
    [Test]
    public void Code_override_remains_available_to_execution_and_state([Values(0, 32, 1024)] int length)
    {
        using TestContext ctx = new();
        byte[] code = new byte[length];
        new Random(42).NextBytes(code);
        using Scope<Components> scope = ctx.Env.BuildAndOverride(
            Build.A.BlockHeader.TestObject,
            new Dictionary<Address, AccountOverride>
            {
                { TestItem.AddressA, new AccountOverride { Code = code } }
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.Component.WorldState.GetCodeHash(TestItem.AddressA), Is.EqualTo(Keccak.Compute(code)));
            Assert.That(scope.Component.CodeInfoRepository.GetCachedCodeInfo(TestItem.AddressA, false, Prague.Instance, out _).Code, Is.SequenceEqualTo(code));
        }
    }

    [Test]
    public void Create_ReturnsEnvWithOverriddenComponents()
    {
        using TestContext ctx = new();

#pragma warning disable NUnit2045 // The type assertion must pass before casting the result.
        Assert.That(ctx.ChildComponents.WorldState, Is.Not.EqualTo(ctx.WorldStateManager.GlobalWorldState));
#pragma warning restore NUnit2045
        Assert.That(ctx.ChildComponents.StateReader, Is.Not.EqualTo(ctx.WorldStateManager.GlobalStateReader));
        Assert.That(ctx.ChildComponents.CodeInfoRepository, Is.AssignableTo<OverridableCodeInfoRepository>());
        Assert.That(ctx.ChildComponents.TransactionProcessor, Is.AssignableTo<TestTransactionProcessor>());
        Assert.That(((TestTransactionProcessor)ctx.ChildComponents.TransactionProcessor).WorldState, Is.EqualTo(ctx.ChildComponents.WorldState));
    }

    [Test]
    public void BuildAndOverride_WithBalanceOverride_AppliesStateCorrectly([Values] bool forTracing)
    {
        using TestContext ctx = new(forTracing: forTracing);
        BlockHeader header = Build.A.BlockHeader.WithStateRoot(Keccak.EmptyTreeHash).TestObject;

        using Scope<Components> scope = ctx.Env.BuildAndOverride(
            header,
            new Dictionary<Address, AccountOverride>
            {
                { TestItem.AddressA, new AccountOverride { Balance = 123 } }
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(header.StateRoot == Keccak.EmptyTreeHash, Is.EqualTo(forTracing));
            Assert.That(ctx.CommitRoots, Is.EqualTo(new[] { !forTracing }));
            Assert.That(ctx.TreeCommits, Is.EqualTo(forTracing ? 0 : 1));
            Assert.That(ctx.RootCalculations, Is.EqualTo(forTracing ? 0 : 1));
            Assert.That(scope.Component.WorldState.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)123));
        }
    }

    [Test]
    public void BuildAndOverride_WithOnlyBlockOverride_AppliesNumber([Values] bool forTracing)
    {
        using TestContext ctx = new(forTracing: forTracing);
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithStateRoot(Keccak.EmptyTreeHash).TestObject;
        using Scope<Components> scope = ctx.Env.BuildAndOverride(header, blockOverride: new BlockOverride { Number = 42 });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(header.Number, Is.EqualTo(42));
            Assert.That(ctx.TreeCommits, Is.EqualTo(forTracing ? 0 : 1));
            Assert.That(ctx.RootCalculations, Is.EqualTo(forTracing ? 0 : 1));
        }
    }

    // The processor records the EIP-7906 ASSERT diff itself, so eth_call, eth_estimateGas and eth_simulateV1
    // run on the plain world state the scope hands out. Checked on a chain that schedules the fork, where a
    // scope-level recorder used to be wired in.
    [Test]
    public void BuildAndOverride_CarriesNoDiffRecorder()
    {
        using TestContext ctx = new(new OverridableReleaseSpec(Cancun.Instance) { IsEip7906Enabled = true, IsEip7928Enabled = true });

        using Scope<Components> scope = ctx.Env.BuildAndOverride(
            Build.A.BlockHeader.TestObject,
            new Dictionary<Address, AccountOverride>
            {
                { TestItem.AddressA, new AccountOverride { Balance = 123 } }
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.Component.WorldState, Is.Not.InstanceOf<IBlockAccessListSource>());
            Assert.That(((TestTransactionProcessor)scope.Component.TransactionProcessor).WorldState,
                Is.SameAs(scope.Component.WorldState));
        }
    }

    [Test]
    public void TryBuildAndOverrideAtTarget_OpensParentStateAndAppliesOverride([Values] bool forTracing)
    {
        using TestContext ctx = new(forTracing: forTracing);
        IWorldState mainState = new WorldState(ctx.WorldStateManager.GlobalWorldState, LimboLogs.Instance);
        Hash256 parentRoot;
        using (mainState.BeginScope(IWorldState.PreGenesis))
        {
            mainState.CreateAccount(TestItem.AddressB, 50);
            mainState.Commit(Prague.Instance);
            mainState.CommitTree(0);
            parentRoot = mainState.StateRoot;
        }
        BlockHeader parent = Build.A.BlockHeader.WithNumber(0).WithStateRoot(parentRoot).TestObject;
        BlockHeader target = Build.A.BlockHeader.WithParent(parent).TestObject;
        Dictionary<Address, AccountOverride> stateOverride = new() { { TestItem.AddressA, new AccountOverride { Balance = 123 } } };

        ctx.StateHeaderProvider.Parent = null;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Env.TryBuildAndOverrideAtTarget(target, stateOverride, null, out Scope<Components>? unavailable), Is.False);
            Assert.That(unavailable, Is.Null);
            Assert.That(() => ctx.Env.BuildAndOverrideAtTarget(target, stateOverride), Throws.TypeOf<StateNotRetainedException>());
        }

        ctx.StateHeaderProvider.Parent = parent;
        Assert.That(ctx.Env.TryBuildAndOverrideAtTarget(target, stateOverride, null, out Scope<Components>? scope), Is.True);
        using IDisposable _ = scope!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.TreeCommits, Is.EqualTo(forTracing ? 0 : 1));
            Assert.That(ctx.RootCalculations, Is.EqualTo(forTracing ? 0 : 1));
            Assert.That(ctx.CommitRoots, Is.EqualTo(new[] { !forTracing }));
            Assert.That(scope!.Component.WorldState.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)123));
            Assert.That(scope.Component.WorldState.GetBalance(TestItem.AddressB), Is.EqualTo((UInt256)50));
            Assert.That(parent.StateRoot, Is.EqualTo(parentRoot), "the tree's parent header is never mutated");
        }
    }

    [Test]
    public void BuildAndOverride_AfterExceptionFromInvalidStateOverride_CanBeCalledAgain()
    {
        using TestContext ctx = new();

        Action invalidOverride = () => ctx.Env.BuildAndOverride(
            Build.A.BlockHeader.TestObject,
            new Dictionary<Address, AccountOverride>
            {
                { TestItem.AddressA, new AccountOverride { MovePrecompileToAddress = TestItem.AddressB } }
            });

        Assert.That(invalidOverride, Throws.TypeOf<ArgumentException>().With.Message.Contains($"account {TestItem.AddressA.ToString(withEip55Checksum: true)} is not a precompile"));

        using Scope<Components> scope = ctx.Env.BuildAndOverride(
            Build.A.BlockHeader.TestObject,
            new Dictionary<Address, AccountOverride>
            {
                { TestItem.AddressA, new AccountOverride { Balance = 456 } }
            });

        Assert.That(scope.Component.WorldState.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)456));
    }

    [Test]
    public void BuildAndOverride_ResetsOverridesOncePerScope()
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IStateHeaderProvider>(new TestStateHeaderProvider())
            .AddScoped<ITransactionProcessor, TestTransactionProcessor>()
            .Add<Components>()
            .Build();
        IWorldStateManager worldStateManager = container.Resolve<IWorldStateManager>();
        ResetCountingScope overridableScope = new(worldStateManager.CreateOverridableWorldScope());
        // The env takes the world scope the state backend registers, so the counting scope replaces that registration.
        using ILifetimeScope backendLifetime = container.BeginLifetimeScope(builder => builder.AddScoped<IOverridableWorldScope>(_ => overridableScope));
        IOverridableEnv envModule = new OverridableEnvFactory(worldStateManager, backendLifetime, container.Resolve<ISpecProvider>()).Create();
        using ILifetimeScope envLifetime = backendLifetime.BeginLifetimeScope(builder => builder.AddModule(envModule));
        IOverridableEnv<Components> env = envLifetime.Resolve<IOverridableEnv<Components>>();

        foreach ((Address overridden, Address untouched) in new[] { (TestItem.AddressA, TestItem.AddressB), (TestItem.AddressB, TestItem.AddressA) })
        {
            using Scope<Components> scope = env.BuildAndOverride(
                Build.A.BlockHeader.TestObject,
                new Dictionary<Address, AccountOverride> { { overridden, new AccountOverride { Balance = 123 } } });

            using (Assert.EnterMultipleScope())
            {
                Assert.That(scope.Component.WorldState.GetBalance(overridden), Is.EqualTo((UInt256)123));
                Assert.That(scope.Component.WorldState.GetBalance(untouched), Is.EqualTo(UInt256.Zero), "the previous scope's override is gone");
            }
        }

        Assert.That(overridableScope.Resets, Is.EqualTo(2), "each scope's dispose resets the env, and the next open does not again");
    }

    [Test]
    public void PrecompileMoveError_ChecksSourceBeforeDestination([Values] bool isPrecompile, [Values] bool destinationOverridden)
    {
        Address source = new("0x000000000000000000000000000000000000dead");
        Dictionary<Address, AccountOverride> overrides = [];
        if (destinationOverridden) overrides.Add(TestItem.AddressB, new());
        string? expected = !isPrecompile ? "account 0x000000000000000000000000000000000000dEaD is not a precompile"
            : destinationOverridden ? $"account {TestItem.AddressB} is already overridden" : null;

        string? actual = StateOverridesExtensions.GetPrecompileMoveError(
            source, TestItem.AddressB, isPrecompile, overrides);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(overrides.Count, Is.EqualTo(destinationOverridden ? 1 : 0));
        }
    }

    private sealed class TestContext : IDisposable
    {
        private readonly IContainer _container;
        private readonly ILifetimeScope _childLifetime;

        public IWorldStateManager WorldStateManager { get; }
        public Components ChildComponents { get; }
        public IOverridableEnv<Components> Env { get; }
        public TestStateHeaderProvider StateHeaderProvider { get; } = new();
        public List<bool> CommitRoots { get; } = [];
        public int TreeCommits;
        public int RootCalculations;

        public TestContext(IReleaseSpec? releaseSpec = null, bool forTracing = false)
        {
            _container = new ContainerBuilder()
                .AddModule(new TestNethermindModule(releaseSpec))
                .AddSingleton<IStateHeaderProvider>(StateHeaderProvider)
                .AddScoped<ITransactionProcessor, TestTransactionProcessor>()
                .AddDecorator<IWorldState>((_, state) => new RootCountingState(state, this))
                .Add<Components>()
                .Build();

            WorldStateManager = _container.Resolve<IWorldStateManager>();
            ILifetimeScope rootLifetime = _container.Resolve<ILifetimeScope>();
            IOverridableEnv envModule = forTracing
                ? _container.Resolve<ITraceEnvFactory>().CreateForTracing()
                : _container.Resolve<IOverridableEnvFactory>().Create();

            _childLifetime = rootLifetime.BeginLifetimeScope(builder => builder.AddModule(envModule));
            ChildComponents = _childLifetime.Resolve<Components>();
            Env = _childLifetime.Resolve<IOverridableEnv<Components>>();
        }

        public void Dispose()
        {
            _childLifetime.Dispose();
            _container.Dispose();
        }
    }

    private sealed class RootCountingState(IWorldState state, TestContext context) : WorldStateDecorator(state), IWorldState
    {
        public override void Commit(IReleaseSpec releaseSpec, IWorldStateTracer tracer, bool isGenesis = false, bool commitRoots = true)
        {
            context.CommitRoots.Add(commitRoots);
            base.Commit(releaseSpec, tracer, isGenesis, commitRoots);
        }

        void IWorldState.CommitTree(ulong number)
        {
            context.TreeCommits++;
            State.CommitTree(number);
        }

        public override void RecalculateStateRoot()
        {
            context.RootCalculations++;
            base.RecalculateStateRoot();
        }
    }

    private sealed class ResetCountingScope(IOverridableWorldScope inner) : IOverridableWorldScope
    {
        public int Resets { get; private set; }
        public IWorldStateScopeProvider WorldState => inner.WorldState;
        public IStateReader GlobalStateReader => inner.GlobalStateReader;

        public void ResetOverrides()
        {
            Resets++;
            inner.ResetOverrides();
        }

        public void Dispose() => inner.Dispose();
    }

    private record Components(
        IWorldState WorldState,
        ICodeInfoRepository CodeInfoRepository,
        IStateReader StateReader,
        ITransactionProcessor TransactionProcessor
    );

    private class TestTransactionProcessor(IWorldState worldState) : ITransactionProcessor
    {
        public IWorldState WorldState => worldState;

        public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options) =>
            throw new NotImplementedException();

        public void SetBlockExecutionContext(BlockHeader blockHeader) =>
            throw new NotImplementedException();

        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) =>
            throw new NotImplementedException();
    }
}
