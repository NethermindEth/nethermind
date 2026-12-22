// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.JsonRpc.Test.Modules;
using Nethermind.Specs;
using Nethermind.State;
using Nethermind.State.OverridableEnv;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Ethereum;

public class OverridableEnvLifetimeTests
{
    [Test]
    public void Dispose_releases_the_child_world_scope([Values] bool registeredScope)
    {
        IOverridableWorldScope worldScope = Substitute.For<IOverridableWorldScope>();
        worldScope.WorldState.Returns(Substitute.For<IWorldStateScopeProvider>());
        IWorldStateManager manager = Substitute.For<IWorldStateManager>();
        manager.CreateOverridableWorldScope().Returns(worldScope);
        ContainerBuilder builder = new();
        builder.RegisterInstance(Substitute.For<IWorldState>()).As<IWorldState>();
        builder.RegisterInstance(Substitute.For<ICodeInfoRepository>()).As<ICodeInfoRepository>();
        if (registeredScope)
            builder.Register(_ => worldScope).As<IOverridableWorldScope>().InstancePerLifetimeScope();
        using IContainer container = builder.Build();
        OverridableEnvFactory factory = new(manager, container, MainnetSpecProvider.Instance);

        ((IDisposable)factory.CreateForTracing()).Dispose();

        worldScope.Received(1).Dispose();
    }

    [Test]
    public async Task Request_world_scope_opens_the_head_state_of_the_active_backend([Values] bool flatDb)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithFlatDb(flatDb).Build();
        BlockHeader head = (await chain.AddBlock()).Header;

        await using ILifetimeScope requestScope = chain.Container.BeginLifetimeScope();
        IOverridableWorldScope worldScope = requestScope.Resolve<IOverridableWorldScope>();

        Assert.That(worldScope.WorldState.HasRoot(head), Is.True);
    }
}
