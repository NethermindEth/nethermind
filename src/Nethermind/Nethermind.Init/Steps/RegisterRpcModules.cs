// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Facade.Filters;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Facade.Eth;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Rlpx;
using Nethermind.TxPool;

namespace Nethermind.Init.Steps;

[RunnerStepDependencies(typeof(InitializeNetwork), typeof(SetupKeyStore), typeof(InitializeBlockchain), typeof(InitializeBlockProducer))]
public class RegisterRpcModules(
    Lazy<IRpcModuleProvider> rpcModuleProvider, // Lazy because it could be disabled, in which case don't resolve it.

    IJsonRpcConfig jsonRpcConfig,
    ISubscriptionFactory subscriptionFactory,
    IBlockTree blockTree,
    ISpecProvider specProvider,
    IReceiptMonitor receiptMonitor,
    FilterStore filterStore,
    ITxPool txPool,
    IEthSyncingInfo ethSyncingInfo,
    IPeerPool peerPool,
    IRlpxHost rlpxHost,
    IBlockForRpcFactory blockForRpcFactory,
    IBlockTimestampMsProvider blockTimestampMsProvider,
    IBlocksConfig blocksConfig,
    ILogManager logManager
) : IStep
{
    // Block processing waits on pool work while other pool threads block, and above the minimum the pool adds a thread
    // only about twice a second. A synced node keeps about 40 pool threads, so the floor sits above that.
    private const int MinWorkerThreadsFloor = 64;

    public virtual Task Execute(CancellationToken cancellationToken)
    {
        // lets add threads to support parallel eth_getLogs
        int rpcThreads = jsonRpcConfig.Enabled ? Environment.ProcessorCount : 0;
        ThreadPool.GetMinThreads(out int workerThreads, out int completionPortThreads);
        ThreadPool.GetMaxThreads(out int maxWorkerThreads, out int maxCompletionPortThreads);
        // SetMinThreads changes neither minimum when one value is above its maximum.
        ThreadPool.SetMinThreads(
            Math.Min(Math.Max(workerThreads + rpcThreads, MinWorkerThreadsFloor), maxWorkerThreads),
            Math.Min(completionPortThreads + rpcThreads, maxCompletionPortThreads));

        if (!jsonRpcConfig.Enabled)
        {
            return Task.CompletedTask;
        }

        RpcLimits.Init(jsonRpcConfig.RequestQueueLimit, jsonRpcConfig.MaxConcurrentSharedRequests);

        // Register the standard subscription types in the dictionary
        subscriptionFactory.RegisterStandardSubscriptions(
            blockTree,
            logManager,
            specProvider,
            receiptMonitor,
            filterStore,
            txPool,
            ethSyncingInfo,
            peerPool,
            rlpxHost,
            blockForRpcFactory,
            blocksConfig.SecondsPerSlot,
            blockTimestampMsProvider);

        // the following line needs to be called in order to make sure that the CLI library is referenced from runner and built alongside
        ILogger logger = logManager.GetClassLogger<RegisterRpcModules>();
        if (logger.IsDebug) logger.Debug($"RPC modules  : {string.Join(", ", rpcModuleProvider.Value.Enabled.OrderBy(static x => x))}");
        ThisNodeInfo.AddInfo("RPC modules  :", $"{string.Join(", ", rpcModuleProvider.Value.Enabled.OrderBy(static x => x))}");

        return Task.CompletedTask;
    }
}
