// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.JsonRpc.Modules;

public static class IContainerBuilderExtensions
{
    /// <summary>Offers the built-in runner to read-only call environments when enabled and no plugin supplies one.</summary>
    public static ContainerBuilder RegisterBasicBlockRunner(this ContainerBuilder builder, IJsonRpcConfig config)
    {
#if !ZK_EVM
        if (config.EnableBasicBlockRunner)
            builder.AddSingleton<IReadOnlyQueryModule>(new CallRunnerModule(new BasicBlockRunner()));
#endif
        return builder;
    }

    private sealed class CallRunnerModule(FrameCodeRunner<EthereumGasPolicy> runner) : Module, IReadOnlyQueryModule
    {
        protected override void Load(ContainerBuilder builder) =>
            builder.RegisterInstance(runner).As<FrameCodeRunner<EthereumGasPolicy>>().ExternallyOwned().PreserveExistingDefaults();
    }

    public static ContainerBuilder RegisterSingletonJsonRpcModule<T, TImpl>(this ContainerBuilder builder) where T : IRpcModule where TImpl : T => builder
            .AddSingleton<T, TImpl>()
            .RegisterSingletonJsonRpcModule<T>();

    public static ContainerBuilder RegisterSingletonJsonRpcModule<T>(this ContainerBuilder builder) where T : IRpcModule => builder
            .AddLast<RpcModuleInfo>((ctx) =>
            {
                Lazy<T> instance = ctx.Resolve<Lazy<T>>();
                return new RpcModuleInfo(typeof(T), new LazyModulePool<T>(new Lazy<IRpcModulePool<T>>(() =>
                {
                    return new SingletonModulePool<T>(instance.Value, true);
                })));
            });

    public static ContainerBuilder RegisterBoundedJsonRpcModule<T, TFactory>(
        this ContainerBuilder builder,
        int maxCount,
        int timeout)
        where T : IRpcModule
        where TFactory : IRpcModuleFactory<T> => builder
            .AddSingleton<TFactory>()
            .AddSingleton<IRpcModuleFactory<T>, TFactory>()
            .AddLast<RpcModuleInfo>((ctx) =>
            {
                Lazy<IRpcModuleFactory<T>> factory = ctx.Resolve<Lazy<IRpcModuleFactory<T>>>();
                return new RpcModuleInfo(typeof(T), new LazyModulePool<T>(new Lazy<IRpcModulePool<T>>(() =>
                {
                    return new BoundedModulePool<T>(factory.Value, maxCount, timeout);
                })));
            });
}
