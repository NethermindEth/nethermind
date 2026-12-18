// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Core.Specs;
using Nethermind.Core.Timers;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Filters;
using Nethermind.Init.Steps;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Rlpx;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Init.Test;

[TestFixture, NonParallelizable]
public class RegisterRpcModulesTests
{
    [TestCase(true, 8, false, false, Description = "The floor applies after the RPC share")]
    [TestCase(true, 100, false, true, Description = "Both shares are added; the I/O request is capped")]
    [TestCase(true, 100, true, false, Description = "The worker request is capped and the I/O minimum is still raised")]
    [TestCase(false, 8, false, false, Description = "Without RPC only the floor applies")]
    public async Task Execute_sets_thread_pool_minimums(bool rpcEnabled, int startWorkers, bool capWorkers, bool capIo)
    {
        ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
        ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
        using FilterStore filterStore = new(new TimerFactory());
        RegisterRpcModules step = new(
            new Lazy<IRpcModuleProvider>(Substitute.For<IRpcModuleProvider>()),
            new JsonRpcConfig { Enabled = rpcEnabled },
            Substitute.For<ISubscriptionFactory>(),
            Substitute.For<IBlockTree>(),
            Substitute.For<ISpecProvider>(),
            Substitute.For<IReceiptMonitor>(),
            filterStore,
            Substitute.For<ITxPool>(),
            Substitute.For<IEthSyncingInfo>(),
            Substitute.For<IPeerPool>(),
            Substitute.For<IRlpxHost>(),
            Substitute.For<IBlockForRpcFactory>(),
            Substitute.For<IBlockTimestampMsProvider>(),
            new BlocksConfig(),
            LimboLogs.Instance);
        try
        {
            bool fixture = ThreadPool.SetMinThreads(startWorkers, minIo)
                && ThreadPool.SetMaxThreads(capWorkers ? startWorkers : maxWorkers, capIo ? minIo : maxIo);
            Assert.That(fixture, Is.True, "fixture");

            await step.Execute(CancellationToken.None);

            int rpcThreads = rpcEnabled ? Environment.ProcessorCount : 0;
            ThreadPool.GetMinThreads(out int workers, out int io);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(workers, Is.EqualTo(capWorkers ? startWorkers : Math.Min(Math.Max(startWorkers + rpcThreads, 64), maxWorkers)));
                Assert.That(io, Is.EqualTo(capIo ? minIo : Math.Min(minIo + rpcThreads, maxIo)));
            }
        }
        finally
        {
            ThreadPool.SetMaxThreads(maxWorkers, maxIo);
            ThreadPool.SetMinThreads(minWorkers, minIo);
        }
    }
}
