// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Monitoring;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Init.Modules;
using Nethermind.Init.Snapshot;
using Nethermind.Logging;
using Nethermind.Monitoring;
using Nethermind.Monitoring.Metrics;
using Nethermind.Specs;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Runner.Test.Module;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class MonitoringSnapshotStartupTests
{
    [Test, NonParallelizable]
    public async Task Monitoring_initialization_does_not_claim_flat_layout_before_snapshot_startup()
    {
        string network = ProductInfo.Network;
        string instance = ProductInfo.Instance;
        string syncType = ProductInfo.SyncType;
        string pruningMode = ProductInfo.PruningMode;
        long metricsVersion = Nethermind.Init.Metrics.Version;
        using TempPath basePath = TempPath.GetTempDirectory();
        try
        {
            string databasePath = Path.Combine(basePath.Path, "db");
            string snapshotDirectory = Path.Combine(basePath.Path, "snapshot");
            Directory.CreateDirectory(snapshotDirectory);
            string snapshotFileName = "snapshot.tar";
            string snapshotPath = Path.Combine(snapshotDirectory, snapshotFileName);
            File.WriteAllBytes(snapshotPath, BuildSnapshotTar());
            File.WriteAllText(Path.Combine(snapshotDirectory, $"checkpoint_{snapshotFileName}"), "Verified");

            FlatDbConfig flatDbConfig = new() { Layout = FlatLayout.Auto };
            InitConfig initConfig = new() { BaseDbPath = databasePath };
            SnapshotConfig snapshotConfig = new()
            {
                Enabled = true,
                DownloadUrl = "http://127.0.0.1:1/snapshot.tar",
                SnapshotDirectory = snapshotDirectory,
                SnapshotFileName = snapshotFileName,
                StripComponents = 1
            };
            ConfigProvider configProvider = new(flatDbConfig, initConfig, snapshotConfig);

            using IContainer container = new ContainerBuilder()
                .AddSingleton<IConfigProvider>(configProvider)
                .AddSingleton<IInitConfig>(initConfig)
                .AddSingleton<IHardwareInfo>(new TestHardwareInfo(32L * 1024 * 1024 * 1024))
                .AddSingleton<IFileSystem>(new RealFileSystem())
                .AddSingleton<IMetricsConfig>(new MetricsConfig { Enabled = true })
                .AddSingleton<ISyncConfig>(new SyncConfig())
                .AddSingleton<ISpecProvider>(MainnetSpecProvider.Instance)
                .AddSingleton<ILogManager>(LimboLogs.Instance)
                .AddModule(new FlatWorldStateModule(flatDbConfig))
                .AddModule(new MonitoringModule())
                .AddSource(new ConfigRegistrationSource())
                .Build();

            _ = container.Resolve<IMetricsController>();

            string layoutMarker = Path.Combine(databasePath, DbNames.Flat, "layout.marker");
            Assert.That(File.Exists(layoutMarker), Is.False);

            INethermindApi api = Substitute.For<INethermindApi>();
            api.ConfigProvider.Returns(configProvider);
            api.Config<IInitConfig>().Returns(initConfig);
            api.Config<ISnapshotConfig>().Returns(snapshotConfig);
            api.FileSystem.Returns(new RealFileSystem());
            api.LogManager.Returns(LimboLogs.Instance);
            IDriveInfo databaseDrive = Substitute.For<IDriveInfo>();
            databaseDrive.AvailableFreeSpace.Returns(long.MaxValue);
            string root = Path.GetPathRoot(basePath.Path)!;
            databaseDrive.RootDirectory.FullName.Returns(root);

            await new InitDatabaseSnapshot(api, [databaseDrive]).Execute(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(File.Exists(Path.Combine(databasePath, "state.bin")), Is.True);
                Assert.That(File.Exists(layoutMarker), Is.False);
            }
        }
        finally
        {
            ProductInfo.Network = network;
            ProductInfo.Instance = instance;
            ProductInfo.SyncType = syncType;
            ProductInfo.PruningMode = pruningMode;
            Nethermind.Init.Metrics.Version = metricsVersion;
        }
    }

    private static byte[] BuildSnapshotTar()
    {
        using MemoryStream tarBuffer = new();
        using (TarWriter writer = new(tarBuffer, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "db"));
            using MemoryStream data = new([1]);
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "db/state.bin")
            {
                DataStream = data
            });
        }

        return tarBuffer.ToArray();
    }
}
