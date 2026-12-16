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
    [Test]
    public async Task Execute_raises_both_minimums_when_the_worker_request_is_above_the_maximum()
    {
        ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
        ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
        using FilterStore filterStore = new(new TimerFactory());
        RegisterRpcModules step = new(
            new Lazy<IRpcModuleProvider>(Substitute.For<IRpcModuleProvider>()),
            new JsonRpcConfig { Enabled = true },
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
            // The step requests minWorkers + ProcessorCount workers, which is above this maximum.
            Assert.That(ThreadPool.SetMaxThreads(minWorkers, maxIo), Is.True, "fixture");

            await step.Execute(CancellationToken.None);

            ThreadPool.GetMinThreads(out int workers, out int io);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(workers, Is.EqualTo(minWorkers));
                Assert.That(io, Is.EqualTo(minIo + Environment.ProcessorCount));
            }
        }
        finally
        {
            ThreadPool.SetMaxThreads(maxWorkers, maxIo);
            ThreadPool.SetMinThreads(minWorkers, minIo);
        }
    }
}
