// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Historical;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.History;
using Nethermind.Init.Steps;
using Nethermind.Specs.Forks;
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
            Assert.That(() => Build(enabled, databasePath, DiagnosticMode.None), Throws.TypeOf<InvalidConfigurationException>()
                .With.Property(nameof(InvalidConfigurationException.ExitCode)).EqualTo(ExitCodes.ConflictingConfigurations));
            return;
        }

        using IContainer container = Build(enabled, databasePath, DiagnosticMode.None);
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

    [Test]
    public void Only_reads_the_files_over_a_read_only_database()
    {
        using TempPath databasePath = TempPath.GetTempDirectory();
        using IContainer container = Build(flatFiles: true, databasePath, DiagnosticMode.ReadOnlyDb);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.IsRegistered<StartMovingHistory>(), Is.False);
            foreach (string name in new[] { DbNames.Blocks, DbNames.Receipts, DbNames.BlockAccessLists })
            {
                Assert.That(container.ResolveKeyed<IHistoricalBlobStore>(name), Is.TypeOf<ReadOnlyHistoricalBlobStore>());
            }
        }
    }

    [Test]
    public void Writes_what_is_still_deferred_to_the_files_on_shutdown()
    {
        using TempPath databasePath = TempPath.GetTempDirectory();
        Block block = Core.Test.Builders.Build.A.Block.WithNumber(3).WithTransactions(1, London.Instance).WithEncodedBlockAccessList([0xc0]).TestObject;
        Hash256 blockHash = block.Hash!;
        using (IContainer container = Build(flatFiles: true, databasePath, DiagnosticMode.None))
        {
            // First, so that the writer is created before the other stores.
            container.Resolve<IBlockStore>().InsertDeferred(block);
            container.Resolve<IReceiptStorage>().InsertDeferred(block, [Core.Test.Builders.Build.A.Receipt.TestObject], London.Instance);
            container.Resolve<IBlockAccessListStore>().InsertFromBlockDeferred(block);
        }

        using IContainer reopened = Build(flatFiles: true, databasePath, DiagnosticMode.None);
        using (Assert.EnterMultipleScope())
        {
            foreach (string name in new[] { DbNames.Blocks, DbNames.Receipts, DbNames.BlockAccessLists })
            {
                Assert.That(reopened.ResolveKeyed<IHistoricalBlobStore>(name).Contains(block.Number, blockHash), Is.True, name);
            }
        }
    }

    private static IContainer Build(bool flatFiles, TempPath databasePath, DiagnosticMode diagnosticMode) =>
        new ContainerBuilder()
            .AddModule(new TestNethermindModule(new HistoryConfig { FlatFiles = flatFiles }, new InitConfig { BaseDbPath = databasePath.Path, DiagnosticMode = diagnosticMode }))
            .Build();
}
