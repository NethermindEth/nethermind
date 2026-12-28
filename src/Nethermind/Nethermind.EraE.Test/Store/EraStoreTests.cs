// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.EraE.Config;
using EraException = Nethermind.Era1.Exceptions.EraException;
using EraVerificationException = Nethermind.Era1.Exceptions.EraVerificationException;
using Nethermind.EraE.Export;
using Nethermind.EraE.Store;
using NUnit.Framework;

namespace Nethermind.EraE.Test.Store;

public class EraStoreTests
{
    [TestCase(100, 16UL, 32UL)]
    [TestCase(100, 16UL, 64UL)]
    [TestCase(200, 50UL, 100UL)]
    public async Task FirstAndLastBlock_AfterExport_MatchSpecifiedRange(int chainLength, ulong from, ulong to)
    {
        await using IContainer ctx = await EraETestModule.CreateExportedEraEnv(chainLength, from, to);
        string tmpDirectory = ctx.ResolveTempDirPath();

        using IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, null);

        Assert.That(eraStore.BlockRange, Is.EqualTo((from, to)));
    }

    [Test]
    public async Task Create_WhenBothEreAndCorruptLegacyEraeExist_PrefersCanonicalEre()
    {
        await using IContainer ctx = await EraETestModule.CreateExportedEraEnv(16, 0, 0);
        string tmpDirectory = ctx.ResolveTempDirPath();

        string ereFile = Directory.GetFiles(tmpDirectory, $"*{EraPathUtils.FileExtension}").Single();
        File.WriteAllText(Path.ChangeExtension(ereFile, EraPathUtils.LegacyFileExtension), "not a valid era file");

        using IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, null);

        Assert.That(eraStore.BlockRange, Is.EqualTo((0L, 15L)),
            "store must read the canonical .ere and ignore the corrupt legacy .erae for the same epoch");
    }

    [Test]
    public async Task Create_WhenManifestNamesNoneOfTwoFilesOfAnEpoch_ThrowsNamingThem()
    {
        await using IContainer ctx = await EraETestModule.CreateExportedEraEnv(32, 0, 31);
        string directory = ctx.ResolveTempDirPath();
        string file = Directory.GetFiles(directory, $"{EraETestModule.TestNetwork}-00000-*{EraPathUtils.FileExtension}").Single();
        string duplicate = $"{EraETestModule.TestNetwork}-00000-12345678-noproofs{EraPathUtils.FileExtension}";
        File.Copy(file, Path.Combine(directory, duplicate));
        string checksums = Path.Combine(directory, EraExporter.ChecksumsSHA256FileName);
        await File.WriteAllLinesAsync(checksums, (await File.ReadAllLinesAsync(checksums)).Where(static line => !line.Contains("-00000-")));

        Assert.That(() => ctx.Resolve<IEraStoreFactory>().Create(directory, null), Throws.TypeOf<EraException>()
            .With.Message.Contains("Epoch 0").And.Message.Contains(Path.GetFileName(file)).And.Message.Contains(duplicate));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Create_WhenEpochWithoutEntryHasAPlaceholder_ReadsTheFinishedOrFirstFile(bool withFinishedFile)
    {
        await using IContainer ctx = await EraETestModule.CreateExportedEraEnv(32, 0, 31);
        string directory = ctx.ResolveTempDirPath();
        string file = Directory.GetFiles(directory, $"{EraETestModule.TestNetwork}-00000-*{EraPathUtils.FileExtension}").Single();
        string placeholder = Path.Combine(directory, EraPathUtils.Filename(EraETestModule.TestNetwork, 0, Keccak.Zero));
        if (withFinishedFile)
        {
            // An interrupted rewrite: a truncated placeholder beside the finished file.
            await File.WriteAllBytesAsync(placeholder, (await File.ReadAllBytesAsync(file))[..1024]);
        }
        else
        {
            // Only placeholders: the complete .ere one is read, not the truncated .erae one.
            await File.WriteAllBytesAsync(Path.Combine(directory, $"{EraETestModule.TestNetwork}-00000-00000000{EraPathUtils.LegacyFileExtension}"), (await File.ReadAllBytesAsync(file))[..1024]);
            File.Move(file, placeholder);
        }

        string checksums = Path.Combine(directory, EraExporter.ChecksumsSHA256FileName);
        await File.WriteAllLinesAsync(checksums, (await File.ReadAllLinesAsync(checksums)).Where(static line => !line.Contains("-00000-")));

        using IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(directory, null);

        (Block? block, _) = await eraStore.FindBlockAndReceipts(5, ensureValidated: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block?.Hash, Is.EqualTo(ctx.Resolve<IBlockTree>().FindBlock(5, BlockTreeLookupOptions.None)!.Hash));
            Assert.That(async () => await eraStore.FindBlockAndReceipts(20), Throws.Nothing, "an epoch with an entry still validates");
            Assert.That(async () => await eraStore.FindBlockAndReceipts(5), Throws.TypeOf<EraVerificationException>(), "an epoch without an entry cannot validate");
        }
    }

    [Test]
    public async Task FindBlockAndReceipts_WithKnownBlockNumber_ReturnsBlock()
    {
        await using EraStoreEnv env = await CreateDefaultEraStoreEnv();

        (Block? block, TxReceipt[]? receipts) = await env.EraStore.FindBlockAndReceipts(
            env.EraStore.BlockRange.First, ensureValidated: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block, Is.Not.Null);
            Assert.That(receipts, Is.Not.Null);
        }
    }

    [Test]
    public async Task FindBlockAndReceipts_WithOutOfRangeNumber_ReturnsNull()
    {
        await using EraStoreEnv env = await CreateDefaultEraStoreEnv();

        (Block? block, TxReceipt[]? receipts) = await env.EraStore.FindBlockAndReceipts(99999, ensureValidated: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block, Is.Null);
            Assert.That(receipts, Is.Null);
        }
    }

    [Test]
    public async Task FindBlockAndReceipts_WithValidBlockNumber_ReturnsCorrectBlock()
    {
        await using EraStoreEnv env = await CreateDefaultEraStoreEnv();

        ulong targetBlock = env.EraStore.BlockRange.First + 5;
        (Block? block, _) = await env.EraStore.FindBlockAndReceipts(targetBlock, ensureValidated: false);

        Assert.That(block!.Number, Is.EqualTo(targetBlock));
    }

    [Test]
    public async Task FindBlockAndReceipts_WithHugeBlockNumber_ReturnsNull()
    {
        await using EraStoreEnv env = await CreateDefaultEraStoreEnv();

        (Block? block, TxReceipt[]? receipts) = await env.EraStore.FindBlockAndReceipts(ulong.MaxValue, ensureValidated: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block, Is.Null);
            Assert.That(receipts, Is.Null);
        }
    }

    [Test]
    public async Task NextEraStart_WhenCalled_ReturnsCorrectBoundary()
    {
        const int eraSize = 16;
        const int chainLength = 50;
        await using IContainer ctx = await EraETestModule
            .BuildContainerBuilderWithBlockTreeOfLength(chainLength)
            .AddSingleton<IEraEConfig>(new EraEConfig { MaxEraSize = eraSize, NetworkName = EraETestModule.TestNetwork })
            .Build()
            .AsTask();

        IEraExporter exporter = ctx.Resolve<IEraExporter>();
        await exporter.Export(ctx.ResolveTempDirPath(), 0, 0);
        string tmpDirectory = ctx.ResolveTempDirPath();

        using IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, null);
        ulong nextStart = eraStore.NextEraStart(eraStore.BlockRange.First);

        Assert.That(nextStart, Is.EqualTo(eraSize), "first era covers blocks 0..eraSize-1");
    }

    [Test]
    public void Constructor_WithDirectoryContainingNoEraFiles_ThrowsEraException()
    {
        using IContainer ctx = EraETestModule.BuildContainerBuilder().Build();
        string tmpDirectory = ctx.ResolveTempDirPath();
        Directory.CreateDirectory(tmpDirectory);

        File.WriteAllText(Path.Combine(tmpDirectory, EraExporter.ChecksumsSHA256FileName), "");

        Assert.That(
            () => ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, null),
            Throws.TypeOf<EraException>());
    }

    [Test]
    public async Task FindBlockAndReceipts_WithValidTrustedAccumulators_Succeeds()
    {
        const int chainLength = 32;
        await using IContainer ctx = await EraETestModule.CreateExportedEraEnv(chainLength, from: 0, to: 0);
        string tmpDirectory = ctx.ResolveTempDirPath();

        string accPath = Path.Combine(tmpDirectory, EraExporter.AccumulatorFileName);
        Dictionary<long, ValueHash256> trusted = [];
        foreach (string line in await File.ReadAllLinesAsync(accPath))
        {
            (long epoch, ValueHash256 accumulator) = EraPathUtils.ParseChecksumEntry(line);
            trusted.Add(epoch, accumulator);
        }

        using IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, trusted);

        Assert.That(
            async () => await eraStore.FindBlockAndReceipts(eraStore.BlockRange.First, ensureValidated: true),
            Throws.Nothing);
    }

    [Test]
    public async Task FindBlockAndReceipts_WithRootPinnedForAnotherEpoch_Throws()
    {
        await using IContainer ctx = await EraETestModule.CreateExportedEraEnv(32, from: 0, to: 0);
        string tmpDirectory = ctx.ResolveTempDirPath();

        Dictionary<long, ValueHash256> pinned = [];
        foreach (string line in await File.ReadAllLinesAsync(Path.Combine(tmpDirectory, EraExporter.AccumulatorFileName)))
        {
            (long epoch, ValueHash256 accumulator) = EraPathUtils.ParseChecksumEntry(line);
            pinned.Add(epoch, accumulator);
        }
        Dictionary<long, ValueHash256> swapped = new() { [0] = pinned[1], [1] = pinned[0] };

        using IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, swapped);

        Assert.That(
            async () => await eraStore.FindBlockAndReceipts(eraStore.BlockRange.First, ensureValidated: true),
            Throws.TypeOf<EraVerificationException>().With.Message.Contains("is not trusted"));
    }

    [Test]
    public async Task FindBlockAndReceipts_WithEpochMissingFromPins_Throws()
    {
        await using IContainer ctx = await EraETestModule.CreateExportedEraEnv(32, from: 0, to: 0);
        string tmpDirectory = ctx.ResolveTempDirPath();

        Dictionary<long, ValueHash256> pinned = [];
        foreach (string line in await File.ReadAllLinesAsync(Path.Combine(tmpDirectory, EraExporter.AccumulatorFileName)))
        {
            (long epoch, ValueHash256 accumulator) = EraPathUtils.ParseChecksumEntry(line);
            pinned.Add(epoch, accumulator);
        }
        pinned.Remove(0);

        using IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, pinned);

        Assert.That(
            async () => await eraStore.FindBlockAndReceipts(eraStore.BlockRange.First, ensureValidated: true),
            Throws.TypeOf<EraVerificationException>().With.Message.Contains("is not trusted"));
    }

    [Test]
    public async Task FindBlockAndReceipts_WithFileOfAnotherEpoch_Throws()
    {
        await using IContainer ctx = await EraETestModule.CreateExportedEraEnv(32, from: 0, to: 0);
        string tmpDirectory = ctx.ResolveTempDirPath();
        string[] files = [.. EraPathUtils.GetAllEraFiles(tmpDirectory, EraETestModule.TestNetwork).Order()];
        string checksumPath = Path.Combine(tmpDirectory, EraExporter.ChecksumsSHA256FileName);
        string[] checksums = await File.ReadAllLinesAsync(checksumPath);
        string firstHash = checksums.Single(l => l.EndsWith(Path.GetFileName(files[0]))).Split(' ')[0];
        for (int i = 0; i < checksums.Length; i++)
        {
            if (checksums[i].EndsWith(Path.GetFileName(files[1]))) checksums[i] = $"{firstHash} {Path.GetFileName(files[1])}";
        }
        await File.WriteAllLinesAsync(checksumPath, checksums);
        File.Copy(files[0], files[1], overwrite: true);

        using IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, null);

        Assert.That(
            async () => await eraStore.FindBlockAndReceipts(16, ensureValidated: true),
            Throws.TypeOf<EraVerificationException>().With.Message.Contains("Era file of epoch 1 holds blocks 0 to 15, outside the epoch"));
    }

    [Test]
    public async Task FindBlockAndReceipts_WithoutAccumulatorInPinnedEpoch_Throws()
    {
        await using IContainer ctx = await EraETestModule.CreateExportedPostMergeEraEnv();
        string tmpDirectory = ctx.ResolveTempDirPath();

        using IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, new Dictionary<long, ValueHash256> { [0] = TestItem.KeccakA.ValueHash256 });

        Assert.That(
            async () => await eraStore.FindBlockAndReceipts(eraStore.BlockRange.First, ensureValidated: true),
            Throws.TypeOf<EraVerificationException>().With.Message.Contains("is not trusted"));
    }

    private static async Task<EraStoreEnv> CreateDefaultEraStoreEnv(int chainLength = 32)
    {
        IContainer ctx = await EraETestModule.CreateExportedEraEnv(chainLength, from: 0, to: 0);
        string tmpDirectory = ctx.ResolveTempDirPath();
        IEraStore eraStore = ctx.Resolve<IEraStoreFactory>().Create(tmpDirectory, null);
        return new EraStoreEnv(ctx, eraStore);
    }
}

file static class ContainerAsyncExtension
{
    public static Task<IContainer> AsTask(this IContainer container) => Task.FromResult(container);
}

internal sealed record EraStoreEnv(IContainer Ctx, IEraStore EraStore) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        EraStore.Dispose();
        await Ctx.DisposeAsync();
    }
}

