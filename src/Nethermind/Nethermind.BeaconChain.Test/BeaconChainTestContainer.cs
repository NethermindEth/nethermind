// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Autofac;
using Autofac.Core.Resolving.Pipeline;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Memory;
using Nethermind.BeaconChain.Api;
using Nethermind.BeaconChain.Test.Spec;
using Nethermind.Core.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Network;
using NSubstitute;

namespace Nethermind.BeaconChain.Test;

internal static class BeaconChainTestContainer
{
    internal static IContainer BuildTrackingDependencies(ContainerBuilder builder,
        List<(Type Consumer, Type Dependency, object? Instance)> resolved, params Type[] dependencies)
    {
        Stack<Type> activating = new();
        builder.ComponentRegistryBuilder.Registered += (_, registered) => registered.ComponentRegistration.PipelineBuilding += (_, pipeline) =>
            pipeline.Use(PipelinePhase.RegistrationPipelineStart, (context, next) =>
            {
                activating.Push(context.Registration.Activator.LimitType);
                try
                {
                    next(context);
                }
                finally
                {
                    activating.Pop();
                }
            });
        IContainer container = builder.Build();
        container.ResolveOperationBeginning += (_, operation) => operation.ResolveOperation.ResolveRequestBeginning += (_, request) =>
        {
            Type dependency = request.RequestContext.Registration.Activator.LimitType;
            if (dependencies.Contains(dependency) && activating.TryPeek(out Type? consumer))
                request.RequestContext.RequestCompleting += (_, completing) => resolved.Add((consumer, dependency, completing.RequestContext.Instance));
        };
        return container;
    }

    public static ContainerBuilder Builder(
        ulong chainId = BlockchainIds.Mainnet,
        ILogManager? logManager = null,
        IEngineRpcModule? engine = null,
        IBeaconChainConfig? config = null,
        ISpecProvider? execution = null,
        ChainSpec? chainSpec = null)
    {
        IIPResolver ipResolver = Substitute.For<IIPResolver>(); // registered by NetworkModule in production
        ipResolver.Resolve(Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IIPResolver.NethermindIp>(new IIPResolver.NethermindIp(IPAddress.Loopback, IPAddress.Loopback)));
        // Registered by NethermindModule in production; an unsupported chain id fails where production fails: resolving BeaconChainSpec.
        ISpecProvider specProvider = execution ?? ExecutionSchedules.ForChainId(chainId);
        return new ContainerBuilder()
            .AddModule(new BeaconChainModule())
            .AddSingleton<IBeaconApiConfig>(new BeaconApiConfig())
            .AddSingleton(config ?? new BeaconChainConfig())
            .AddSingleton(logManager ?? LimboLogs.Instance)
            .AddSingleton(engine ?? Substitute.For<IEngineRpcModule>()) // registered by MergePlugin in production
            .AddSingleton<ITimestamper>(Timestamper.Default) // registered by NethermindModule in production
            .AddSingleton(ipResolver)
            .AddSingleton(specProvider)
            .AddSingleton(chainSpec ?? new ChainSpec())
            .AddSingleton<IDbFactory, MemDbFactory>()
            .AddSingleton<IInitConfig>(new InitConfig { DiagnosticMode = DiagnosticMode.MemDb }) // registered by NethermindModule in production
            .AddSingleton(Substitute.For<IBlockTree>()) // registered by BlockTreeModule in production
            .AddSingleton(new GCKeeper(NoGCStrategy.Instance, LimboLogs.Instance)); // registered by NethermindModule in production
    }
}
