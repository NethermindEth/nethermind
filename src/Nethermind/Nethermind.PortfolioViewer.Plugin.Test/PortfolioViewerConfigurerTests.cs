// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.Api;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core.Specs;
using Nethermind.Facade.Find;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.PortfolioViewer.Plugin.Test;

[TestFixture]
public class PortfolioViewerConfigurerTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "bv-configurer-" + TestContext.CurrentContext.Test.ID);
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Test]
    public async Task Sibling_probes_skip_engine_port_missing_from_public_host_urls()
    {
        using TcpListener engineListener = new(IPAddress.Loopback, 0);
        engineListener.Start();
        int enginePort = ((IPEndPoint)engineListener.LocalEndpoint).Port;
        const int publicPort = 8545;
        JsonRpcConfig jsonRpcConfig = new() { Enabled = true, Port = publicPort, EnginePort = enginePort };
        PortfolioViewerConfigurer configurer = new(
            new PortfolioViewerConfig { SiblingProbePorts = enginePort.ToString() },
            new InitConfig { BaseDbPath = _dir },
            Substitute.For<IBackgroundTaskScheduler>(),
            Substitute.For<ILogFinder>(),
            Substitute.For<IBlockFinder>(),
            Substitute.For<ISpecProvider>(),
            LimboLogs.Instance,
            jsonRpcConfig);
        PublicHostUrls publicHostUrls = new(new JsonRpcUrl(Uri.UriSchemeHttp, "127.0.0.1", publicPort, RpcEndpoint.Http, false, [ModuleType.Eth]));
        ServiceCollection services = new();
        services.AddSingleton<IJsonRpcUrlCollection>(publicHostUrls);
        configurer.Configure(services, publicHostUrls);
        await using ServiceProvider provider = services.BuildServiceProvider();

        await provider.GetRequiredService<ISiblingNodeRegistry>().GetSiblingsAsync(CancellationToken.None);

        Assert.That(engineListener.Pending(), Is.False);
    }

    private sealed class PublicHostUrls : Dictionary<int, JsonRpcUrl>, IJsonRpcUrlCollection
    {
        public PublicHostUrls(JsonRpcUrl url) => Add(url.Port, url);

        public string[] Urls => [.. Values.Select(static url => url.ToString())];
    }
}
