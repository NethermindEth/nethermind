// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;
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
        PortfolioViewerConfigurer configurer = CreateConfigurer(jsonRpcConfig, LimboLogs.Instance,
            new PortfolioViewerConfig { SiblingProbePorts = enginePort.ToString() });
        TestUrlCollection publicHostUrls = new(new JsonRpcUrl(Uri.UriSchemeHttp, "127.0.0.1", publicPort, RpcEndpoint.Http, false, [ModuleType.Eth]));
        ServiceCollection services = new();
        services.AddSingleton<IJsonRpcUrlCollection>(publicHostUrls);
        configurer.Configure(services, publicHostUrls);
        await using ServiceProvider provider = services.BuildServiceProvider();

        await provider.GetRequiredService<ISiblingNodeRegistry>().GetSiblingsAsync(CancellationToken.None);

        Assert.That(engineListener.Pending(), Is.False);
    }

    [Test]
    public void Authenticated_only_urls_warn_once_without_registering_viewer_services()
    {
        RecordingLogger logger = new();
        JsonRpcConfig jsonRpcConfig = new() { Enabled = true, EnabledModules = [ModuleType.Engine] };
        PortfolioViewerConfigurer configurer = CreateConfigurer(jsonRpcConfig, CreateLogManager(logger));
        TestUrlCollection engineHostUrls = new(new JsonRpcUrl(Uri.UriSchemeHttp, "127.0.0.1", jsonRpcConfig.Port,
            RpcEndpoint.Http, true, [ModuleType.Engine]));
        ServiceCollection services = new();

        configurer.Configure(services, engineHostUrls);
        configurer.Configure(new ServiceCollection(), engineHostUrls);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Warnings, Has.Count.EqualTo(1));
            Assert.That(services.Any(static descriptor => descriptor.ServiceType == typeof(IPinnedCidStore)), Is.False);
            Assert.That(services.Any(static descriptor => descriptor.ServiceType == typeof(IStartupFilter)), Is.False);
        }
    }

    [Test]
    public void Mixed_urls_register_viewer_only_on_public_host_without_warning()
    {
        RecordingLogger logger = new();
        const int publicPort = 18545;
        const int enginePort = 18546;
        JsonRpcConfig jsonRpcConfig = new() { Enabled = true, Port = publicPort, EnginePort = enginePort };
        PortfolioViewerConfigurer configurer = CreateConfigurer(jsonRpcConfig, CreateLogManager(logger));
        TestUrlCollection engineHostUrls = new(new JsonRpcUrl(Uri.UriSchemeHttp, "127.0.0.1", enginePort,
            RpcEndpoint.Http, true, [ModuleType.Engine]));
        TestUrlCollection publicHostUrls = new(new JsonRpcUrl(Uri.UriSchemeHttp, "127.0.0.1", publicPort,
            RpcEndpoint.Http, false, [ModuleType.Eth]));
        ServiceCollection engineServices = new();
        ServiceCollection publicServices = new();

        configurer.Configure(engineServices, engineHostUrls);
        configurer.Configure(publicServices, publicHostUrls);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Warnings, Is.Empty);
            Assert.That(engineServices.Any(static descriptor => descriptor.ServiceType == typeof(IStartupFilter)), Is.False);
            Assert.That(publicServices.Any(static descriptor => descriptor.ServiceType == typeof(IStartupFilter)), Is.True);
        }
    }

    private PortfolioViewerConfigurer CreateConfigurer(JsonRpcConfig jsonRpcConfig, ILogManager logManager,
        PortfolioViewerConfig? config = null) => new(
        config ?? new PortfolioViewerConfig { Enabled = true },
        new InitConfig { BaseDbPath = _dir },
        Substitute.For<IBackgroundTaskScheduler>(),
        Substitute.For<ILogFinder>(),
        Substitute.For<IBlockFinder>(),
        Substitute.For<ISpecProvider>(),
        logManager,
        jsonRpcConfig);

    private static ILogManager CreateLogManager(RecordingLogger logger)
    {
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<PortfolioViewerConfigurer>().Returns(new ILogger(logger));
        return logManager;
    }

    private sealed class TestUrlCollection : Dictionary<int, JsonRpcUrl>, IJsonRpcUrlCollection
    {
        public TestUrlCollection(params JsonRpcUrl[] urls)
        {
            foreach (JsonRpcUrl url in urls) Add(url.Port, url);
        }

        public string[] Urls => [.. Values.Select(static url => url.ToString())];
    }

    private sealed class RecordingLogger : InterfaceLogger
    {
        public List<string> Warnings { get; } = [];

        public bool IsWarn => true;
        public bool IsInfo => false;
        public bool IsDebug => false;
        public bool IsTrace => false;
        public bool IsError => false;

        public void Info(string text) { }

        public void Warn(string text) => Warnings.Add(text);

        public void Debug(string text) { }

        public void Trace(string text) { }

        public void Error(string text, Exception? ex = null) { }
    }
}
