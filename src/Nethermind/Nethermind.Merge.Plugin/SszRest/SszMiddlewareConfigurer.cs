// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Autofac;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.Api.Extensions;
using Nethermind.Config;
using Nethermind.Core.Authentication;
using Nethermind.Logging;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.SszRest.Handlers;

namespace Nethermind.Merge.Plugin.SszRest;

/// <summary>
/// Bridges the Autofac container (where Engine API domain handlers live) to ASP.NET
/// Core's MS DI container so that <see cref="SszMiddleware"/> and its
/// <see cref="ISszEndpointHandler"/> implementations can be resolved by Kestrel.
/// </summary>
/// <remarks>
/// Registered in Autofac by <c>BaseMergePluginModule</c>; called by
/// <c>JsonRpcRunner</c> during web-host startup via <see cref="IJsonRpcServiceConfigurer"/>.
/// </remarks>
public sealed class SszMiddlewareConfigurer(IComponentContext ctx) : IJsonRpcServiceConfigurer, IJsonRpcServiceConfigurerWithUrlCollection
{

    public void Configure(IServiceCollection services) => ConfigureCore(services);

    public void Configure(IServiceCollection services, IJsonRpcUrlCollection urlCollection)
    {
        if (!urlCollection.Values.Any(static url => url.IsAuthenticated && url.RpcEndpoint.HasFlag(RpcEndpoint.Http))) return;

        ConfigureCore(services);
    }

    private void ConfigureCore(IServiceCollection services)
    {
        // IJsonRpcUrlCollection is registered by JsonRpcRunner.Start; we bridge only what isn't.
        services.AddTransient<IStartupFilter, SszMiddlewareStartupFilter>();

        services.Bridge<ILogManager>(ctx);
        services.Bridge<IRpcAuthentication>(ctx);
        services.Bridge<IEngineRpcModule>(ctx);
        services.Bridge<ISpecProvider>(ctx);
        services.Bridge<IProcessExitSource>(ctx);
        services.Bridge<Nethermind.Blockchain.Find.IBlockFinder>(ctx);
        services.Bridge<BlockWitnessGenerator>(ctx);

        services.AddSingleton<ISszEndpointHandler, NewPayloadSszHandler<NewPayloadDescriptorV1, NewPayloadV1RequestWire>>();
        services.AddSingleton<ISszEndpointHandler, NewPayloadSszHandler<NewPayloadDescriptorV2, NewPayloadV2RequestWire>>();
        services.AddSingleton<ISszEndpointHandler, NewPayloadSszHandler<NewPayloadDescriptorV3, NewPayloadV3RequestWire>>();
        services.AddSingleton<ISszEndpointHandler, NewPayloadSszHandler<NewPayloadDescriptorV4, NewPayloadV4RequestWire>>();
        services.AddSingleton<ISszEndpointHandler, NewPayloadSszHandler<NewPayloadDescriptorV5, NewPayloadV5RequestWire>>();
        services.AddSingleton<ISszEndpointHandler, NewPayloadV6SszHandler>();

        services.AddSingleton<ISszEndpointHandler, ForkchoiceUpdatedSszHandler<ForkchoiceUpdatedDescriptorV1, ForkchoiceUpdatedV1RequestWire>>();
        services.AddSingleton<ISszEndpointHandler, ForkchoiceUpdatedSszHandler<ForkchoiceUpdatedDescriptorV2, ForkchoiceUpdatedV2RequestWire>>();
        services.AddSingleton<ISszEndpointHandler, ForkchoiceUpdatedSszHandler<ForkchoiceUpdatedDescriptorV3, ForkchoiceUpdatedV3RequestWire>>();
        services.AddSingleton<ISszEndpointHandler, ForkchoiceUpdatedSszHandler<ForkchoiceUpdatedDescriptorV4, ForkchoiceUpdatedRequestWire>>();
        services.AddSingleton<ISszEndpointHandler, ForkchoiceUpdatedV5SszHandler>();

        services.AddSingleton<ISszEndpointHandler, GetPayloadSszHandler<GetPayloadDescriptorV1, GetPayloadV2Result>>();
        services.AddSingleton<ISszEndpointHandler, GetPayloadSszHandler<GetPayloadDescriptorV2, GetPayloadV2Result>>();
        services.AddSingleton<ISszEndpointHandler, GetPayloadSszHandler<GetPayloadDescriptorV3, GetPayloadV3Result>>();
        services.AddSingleton<ISszEndpointHandler, GetPayloadSszHandler<GetPayloadDescriptorV4, GetPayloadV4Result>>();
        services.AddSingleton<ISszEndpointHandler, GetPayloadSszHandler<GetPayloadDescriptorV5, GetPayloadV5Result>>();
        services.AddSingleton<ISszEndpointHandler, GetPayloadSszHandler<GetPayloadDescriptorV6, GetPayloadV6Result>>();
        services.AddSingleton<ISszEndpointHandler, GetPayloadSszHandler<GetPayloadDescriptorV7, GetPayloadV7Result>>();

        services.AddSingleton<ISszEndpointHandler, GetInclusionListSszHandler>();

        services.AddSingleton<ISszEndpointHandler, GetBlobsV1SszHandler>();

        services.AddSingleton<ISszEndpointHandler, GetBlobsV2SszHandler<GetBlobsDescriptorV2>>();
        services.AddSingleton<ISszEndpointHandler, GetBlobsV2SszHandler<GetBlobsDescriptorV3>>();
        services.AddSingleton<ISszEndpointHandler, GetBlobsV4SszHandler>();

        services.AddSingleton<ISszEndpointHandler,
            GetPayloadBodiesByHashSszHandler<PayloadBodiesByHashDescriptorV1, ExecutionPayloadBodyV1Result>>();
        services.AddSingleton<ISszEndpointHandler,
            GetPayloadBodiesByHashSszHandler<PayloadBodiesByHashDescriptorV2, ExecutionPayloadBodyV2Result>>();

        services.AddSingleton<ISszEndpointHandler,
            GetPayloadBodiesByRangeSszHandler<PayloadBodiesByRangeDescriptorV1, ExecutionPayloadBodyV1Result>>();
        services.AddSingleton<ISszEndpointHandler,
            GetPayloadBodiesByRangeSszHandler<PayloadBodiesByRangeDescriptorV2, ExecutionPayloadBodyV2Result>>();

        services.AddSingleton<ISszEndpointHandler, ClientVersionSszHandler>();
        services.AddSingleton<ISszEndpointHandler, CapabilitiesSszHandler>();

        services.AddSingleton<ISszEndpointHandler, NewPayloadWithWitnessSszHandler<NewPayloadWithWitnessDescriptorV5, NewPayloadV5RequestWire>>();
        services.AddSingleton<ISszEndpointHandler, NewPayloadWithWitnessV6SszHandler>();
        services.AddSingleton<ISszEndpointHandler, GetPayloadWithWitnessSszHandler>();
    }
}

file static class ServiceCollectionExtensions
{
    public static void Bridge<T>(this IServiceCollection services, IComponentContext ctx) where T : class
        => services.AddSingleton<T>(_ => ctx.Resolve<T>());
}

internal sealed class SszMiddlewareStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
        app =>
        {
            app.UseMiddleware<SszMiddleware>();
            next(app);
        };
}
