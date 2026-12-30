// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.FlatFiles;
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
public class FlatFilesModuleTests
{
    [Test]
    public void Existing_files_need_the_flag([Values] bool enabled, [Values(null, "blocks", "receipts", "blockAccessLists")] string? existing)
    {
        using TempPath databasePath = TempPath.GetTempDirectory();
        if (existing is not null)
        {
            string directory = Directory.CreateDirectory(Path.Combine(databasePath.Path, "history", existing)).FullName;
            File.WriteAllBytes(Path.Combine(directory, "000000" + FlatFileStore.FileExtension), []);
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
                Assert.That(container.ResolveKeyed<IFlatFileStore>(name), enabled ? Is.TypeOf<FlatFileStore>() : Is.TypeOf<NullFlatFileStore>());
                Assert.That(container.ResolveKeyed<TieredBlockDataStore>(name), Is.Not.Null);
            }
        }
    }

    [Test]
    public void Only_reads_the_files_over_a_read_only_database()
    {
        using TempPath databasePath = TempPath.GetTempDirectory();
        string directory = Directory.CreateDirectory(Path.Combine(databasePath.Path, "history", "blocks")).FullName;
        // As a crash leaves them: a file without its magic, and a log with a torn record.
        string file = Path.Combine(directory, "000000" + FlatFileStore.FileExtension);
        string reorgLog = Path.Combine(directory, "reorg.log");
        File.WriteAllBytes(file, [0]);
        File.WriteAllBytes(reorgLog, new byte[70]);
        using IContainer container = Build(flatFiles: true, databasePath, DiagnosticMode.ReadOnlyDb);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(container.IsRegistered<StartMovingHistory>(), Is.False);
            foreach (string name in new[] { DbNames.Blocks, DbNames.Receipts, DbNames.BlockAccessLists })
            {
                Assert.That(container.ResolveKeyed<IFlatFileStore>(name), Is.TypeOf<ReadOnlyFlatFileStore>());
            }

            Assert.That(container.ResolveKeyed<IFlatFileStore>(DbNames.Blocks).Contains(0, Keccak.Zero), Is.False);
            Assert.That(new FileInfo(file).Length, Is.EqualTo(1));
            Assert.That(new FileInfo(reorgLog).Length, Is.EqualTo(70));
        }
    }

    [Test]
    public void Closes_the_files_with_the_container([Values(DiagnosticMode.None, DiagnosticMode.ReadOnlyDb)] DiagnosticMode diagnosticMode)
    {
        using TempPath databasePath = TempPath.GetTempDirectory();
        using (FlatFileStore written = new(Path.Combine(databasePath.Path, "history", "blocks"), FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite))
        {
            written.TryWrite(3, Keccak.Zero, [1], WriteFlags.None);
        }

        IFlatFileStore flatFiles;
        using (IContainer container = Build(flatFiles: true, databasePath, diagnosticMode))
        {
            flatFiles = container.ResolveKeyed<IFlatFileStore>(DbNames.Blocks);
            Assert.That(flatFiles.Contains(3, Keccak.Zero), Is.True);
        }

        Assert.That(flatFiles.Contains(3, Keccak.Zero), Is.False, "a closed store finds nothing");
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
                Assert.That(reopened.ResolveKeyed<IFlatFileStore>(name).Contains(block.Number, blockHash), Is.True, name);
            }
        }
    }

    private static IContainer Build(bool flatFiles, TempPath databasePath, DiagnosticMode diagnosticMode) =>
        new ContainerBuilder()
            .AddModule(new TestNethermindModule(new HistoryConfig { FlatFiles = flatFiles }, new InitConfig { BaseDbPath = databasePath.Path, DiagnosticMode = diagnosticMode }))
            .Build();
}
