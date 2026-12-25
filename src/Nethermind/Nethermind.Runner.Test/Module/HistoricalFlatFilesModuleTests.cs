// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.Historical;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.History;
using Nethermind.Init.Steps;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Module;

[Parallelizable(ParallelScope.All)]
public class HistoricalFlatFilesModuleTests
{
    [Test]
    public void Existing_files_need_the_flag([Values] bool enabled, [Values(null, "blocks", "receipts", "blockAccessLists")] string? existing)
    {
        using TempPath databasePath = TempPath.GetTempDirectory();
        if (existing is not null)
        {
            string directory = Directory.CreateDirectory(Path.Combine(databasePath.Path, "history", existing)).FullName;
            File.WriteAllBytes(Path.Combine(directory, "000000" + HistoricalBlobStore.FileExtension), []);
        }

        if (!enabled && existing is not null)
        {
            Assert.That(() => Build(enabled, databasePath), Throws.TypeOf<InvalidConfigurationException>()
                .With.Property(nameof(InvalidConfigurationException.ExitCode)).EqualTo(ExitCodes.ConflictingConfigurations));
            return;
        }

        using IContainer container = Build(enabled, databasePath);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.IsRegistered<StartMovingHistory>(), Is.EqualTo(enabled));
            foreach (string name in new[] { DbNames.Blocks, DbNames.Receipts, DbNames.BlockAccessLists })
            {
                Assert.That(container.ResolveKeyed<IHistoricalBlobStore>(name), enabled ? Is.TypeOf<HistoricalBlobStore>() : Is.TypeOf<NullHistoricalBlobStore>());
                Assert.That(container.ResolveKeyed<TieredBlockDataStore>(name), Is.Not.Null);
            }
        }
    }

    private static IContainer Build(bool flatFiles, TempPath databasePath) =>
        new ContainerBuilder()
            .AddModule(new TestNethermindModule(new HistoryConfig { FlatFiles = flatFiles }, new InitConfig { BaseDbPath = databasePath.Path }))
            .Build();
}
