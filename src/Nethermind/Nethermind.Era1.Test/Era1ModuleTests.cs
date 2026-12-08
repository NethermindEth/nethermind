// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Autofac;
using Microsoft.Win32.SafeHandles;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Test.Encoding;
using Nethermind.Core.Test.IO;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Evm.State;
using Nethermind.Int256;
using NSubstitute;

namespace Nethermind.Era1.Test;

public class Era1ModuleTests
{
    [Test]
    public async Task ExportAndImportTwoBlocksAndReceipts()
    {
        using TempPath tmpFile = TempPath.GetTempFile();
        Block block0 = Build.A.Block
            .WithNumber(0)
            .WithTransactions(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA)
                .WithSenderAddress(null)
                .To(TestItem.GetRandomAddress()).TestObject)
            .TestObject;
        Block block1 = Build.A.Block
            .WithNumber(1)
            .WithTransactions(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyB)
                .WithSenderAddress(null)
                .To(TestItem.GetRandomAddress()).TestObject).TestObject;
        TxReceipt receipt0 = Build.A.Receipt
            .WithAllFieldsFilled
            .TestObject;
        TxReceipt receipt1 = Build.A.Receipt
            .WithAllFieldsFilled
            .TestObject;

        using (EraWriter builder = new(tmpFile.Path, Substitute.For<ISpecProvider>()))
        {
            await builder.Add(block0, BlockHeaderBuilder.DefaultDifficulty, new[] { receipt0 });
            await builder.Add(block1, BlockHeaderBuilder.DefaultDifficulty, new[] { receipt1 });
            await builder.Finalize();
        }

        using EraReader reader = new(tmpFile.Path);

        IAsyncEnumerator<(Block, TxReceipt[])> enumerator = reader.GetAsyncEnumerator();
        await enumerator.MoveNextAsync();
        (Block importedBlock0, TxReceipt[] ImportedReceipts0) = enumerator.Current;
        await enumerator.MoveNextAsync();
        (Block importedBlock1, TxReceipt[] ImportedReceipts1) = enumerator.Current;
        await enumerator.DisposeAsync();

        AssertBlockEquivalent(importedBlock0, block0);
        AssertBlockEquivalent(importedBlock1, block1);

        AssertReceiptMessagesEquivalent(ImportedReceipts0, [receipt0]);
        AssertReceiptMessagesEquivalent(ImportedReceipts1, [receipt1]);
    }

    [TestCase("mainnet")]
    public async Task ImportAndExportGethFiles(string network)
    {
        IEnumerable<string> eraFiles = EraPathUtils.GetAllEraFiles($"testdata/{network}", network);

        Assert.That(eraFiles.Count(), Is.GreaterThan(0));

        ChainSpecBasedSpecProvider specProvider = new(new ChainSpec
        {
            SealEngineType = SealEngineType.BeaconChain,
            Parameters = new ChainParameters(),
            EngineChainSpecParametersProvider = Substitute.For<IChainSpecParametersProvider>()
        });

        UInt256 totalDifficulty = UInt256.Zero;
        foreach (string era in eraFiles)
        {
            List<(Block b, TxReceipt[] r)> readFromFile = [];

            using TempPath tmpFile = TempPath.GetTempFile();
            {
                using EraWriter builder = new(tmpFile.Path, specProvider);

                using EraReader eraEnumerator = new(era);
                await foreach ((Block b, TxReceipt[] r) in eraEnumerator)
                {
                    totalDifficulty += b.Difficulty;
                    await builder.Add(b, totalDifficulty, r);
                    readFromFile.Add((b, r));
                }
                await builder.Finalize();
            }

            using EraReader exportedToImported = new(tmpFile.Path);
            int i = 0;
            await foreach ((Block b, TxReceipt[] r) in exportedToImported)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(i, Is.LessThan(readFromFile.Count), "Exceeded the block count read from the file.");
                    Assert.That(b.ToString(Block.Format.Full), Is.EqualTo(readFromFile[i].b.ToString(Block.Format.Full)));
                }
                AssertReceiptMessagesEquivalent(r, readFromFile[i].r);
                i++;
            }
        }
    }

    [Test]
    public async Task CreateEraAndVerifyAccumulators()
    {
        TestBlockchain testBlockchain = await BasicTestBlockchain.Create(
            configurer: (builder) => builder.WithGenesisPostProcessor((block, state, specProvider) =>
            {
                state.AddToBalance(TestItem.AddressA, 10.Ether, specProvider.GenesisSpec);
            })
        );

        using TempPath tmpFile = TempPath.GetTempFile();
        Block genesis = testBlockchain.BlockFinder.FindBlock(0)!;

        int numOfBlocks = 12;
        int numOfTx = 2;
        ulong nonce = 0;

        List<Block> blocks = [];
        blocks.Add(genesis);

        BlockHeader uncle = Build.A.BlockHeader.TestObject;

        for (int i = 0; i < numOfBlocks; i++)
        {
            Transaction[] transactions = new Transaction[numOfTx];
            for (int y = 0; y < numOfTx; y++)
            {
                transactions[y] = Build.A.Transaction.WithTo(TestItem.GetRandomAddress())
                    .WithNonce(nonce)
                    .WithValue(TestContext.CurrentContext.Random.NextUInt(10))
                    .SignedAndResolved(TestItem.PrivateKeyA)
                    .TestObject;
                nonce++;
            }
            blocks.Add(Build.A.Block.WithUncles(uncle)
                .WithBaseFeePerGas(1)
                .WithTransactions(transactions)
                .WithParent(blocks[i]).TestObject);
        }

        blocks = [genesis, .. testBlockchain.BranchProcessor.Process(genesis.Header!, blocks.GetRange(1, numOfBlocks), ProcessingOptions.NoValidation | ProcessingOptions.StoreReceipts, new BlockReceiptsTracer())];
        {
            using EraWriter builder = new(tmpFile.Path, testBlockchain.SpecProvider);

            UInt256 totalDifficulty = UInt256.Zero;
            foreach (Block block in blocks)
            {
                totalDifficulty += block.Difficulty;
                await builder.Add(block, totalDifficulty, testBlockchain.ReceiptStorage.Get(block));
            }

            await builder.Finalize();
        }

        using EraReader eraReader = new(tmpFile.Path);

        Func<Task> verifyTask = () => eraReader.VerifyContent(testBlockchain.SpecProvider, Always.Valid, default);
        Assert.That(async () => await verifyTask(), Throws.Nothing);
    }

    [Test]
    public async Task TestEraBuilderCreatesCorrectIndex()
    {
        BasicTestBlockchain testBlockchain = await BasicTestBlockchain.Create();
        using TempPath tmpFile = TempPath.GetTempFile();
        List<(Block, TxReceipt[])> toAddBlocks = [];
        testBlockchain.BranchProcessor.BlockProcessed += (sender, blockArgs) =>
        {
            toAddBlocks.Add((blockArgs.Block, blockArgs.TxReceipts));
        };

        int numOfBlocks = 12;
        await testBlockchain.BuildSomeBlocks(numOfBlocks);

        {
            using EraWriter builder = new(tmpFile.Path, Substitute.For<ISpecProvider>());
            foreach ((Block, TxReceipt[]) blockAndReceipt in toAddBlocks)
            {
                await builder.Add(blockAndReceipt.Item1, testBlockchain.BlockInfoSkipList.GetTotalDifficulty(blockAndReceipt.Item1.Header)!.Value, blockAndReceipt.Item2);
            }
            await builder.Finalize();
        }

        using SafeFileHandle file = File.OpenHandle(tmpFile.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using E2StoreReader fileReader = new(tmpFile.Path);
        Assert.That(fileReader.BlockCount, Is.EqualTo(numOfBlocks));
        byte[] buf = new byte[2];

        for (ulong i = 0; i < fileReader.BlockCount; i++)
        {
            long blockOffset = fileReader.BlockOffset(fileReader.First + i);

            RandomAccess.Read(file, buf, blockOffset);
            ushort entryType = BinaryPrimitives.ReadUInt16LittleEndian(buf);

            // We expect to find a compressed header in this position
            Assert.That(entryType, Is.EqualTo(EntryTypes.CompressedHeader));
        }
    }

    [Test]
    public async Task TestBigBlocksExportImportHistory()
    {
        TestBlockchain testBlockchain = await BasicTestBlockchain.Create(configurer: builder =>
        {
            builder.AddScoped<IGenesisPostProcessor, IWorldState, ISpecProvider>((worldState, specProvider) =>
                new FunctionalGenesisPostProcessor((block) =>
                {
                    worldState.AddToBalance(TestItem.AddressA, 10.Ether, specProvider.GenesisSpec);
                    worldState.RecalculateStateRoot();
                }));
        });

        using TempPath tmpFile = TempPath.GetTempFile();

        Block genesis = testBlockchain.BlockFinder.FindBlock(0)!;

        int numOfBlocks = 16;
        int numOfTx = 1000;
        ulong nonce = 0;
        List<Block> blocks =
        [
            genesis
        ];
        for (int i = 0; i < numOfBlocks; i++)
        {
            Transaction[] transactions = new Transaction[numOfTx];
            for (int y = 0; y < numOfTx; y++)
            {
                transactions[y] = Build.A.Transaction.WithTo(TestItem.GetRandomAddress())
                    .WithNonce(nonce)
                    .WithValue(1)
                    .SignedAndResolved(TestItem.PrivateKeyA)
                    .TestObject;
                nonce++;
            }
            blocks.Add(Build.A.Block.WithUncles(Build.A.Block.TestObject)
                .WithBaseFeePerGas(1)
                .WithWithdrawals(100)
                .WithTransactions(transactions)
                .WithParent(blocks[i])
                .WithGasLimit(30_000_000).TestObject);
        }

        testBlockchain.BranchProcessor.Process(genesis.Header!, blocks.GetRange(1, blocks.Count - 1), ProcessingOptions.NoValidation, new BlockReceiptsTracer());

        {
            using EraWriter builder = new(tmpFile.Path, Substitute.For<ISpecProvider>());
            UInt256 totalDifficulty = UInt256.Zero;
            foreach (Block block in blocks)
            {
                foreach (Transaction item in block.Transactions)
                {
                    item.SenderAddress = null;
                    item.SpentGas = 0;
                    item.BlockGasUsed = 0;
                }
                totalDifficulty += block.Difficulty;
                await builder.Add(block, totalDifficulty, testBlockchain.ReceiptStorage.Get(block));
            }

            await builder.Finalize();
        }

        using EraReader iterator = new(tmpFile.Path);

        await using IAsyncEnumerator<(Block, TxReceipt[])> enu = iterator.GetAsyncEnumerator();
        for (int i = 0; i < numOfBlocks; i++)
        {
            Assert.That(await enu.MoveNextAsync(), Is.True, $"Expected block {i} from the iterator, but it returned false.");
            (Block b, TxReceipt[] r) = enu.Current;

            Block expectedBlock = blocks[i] ?? throw new ArgumentException("Could not find required block?");

            TxReceipt[] expectedReceipts = testBlockchain.ReceiptStorage.Get(expectedBlock);

            AssertBlockEquivalent(b, expectedBlock);
            AssertReceiptMessagesEquivalent(r, expectedReceipts);
        }
    }

    [TestCase(true, 0UL, 0UL, 1000UL, 1001UL, 9999UL)]
    [TestCase(true, 0UL, 2000UL, 1000UL, 1001UL, 2000UL)]
    [TestCase(true, 3000UL, 0UL, 5000UL, 5001UL, 9999UL)]
    [TestCase(true, 0UL, 0UL, 0UL, null, 0UL)]
    [TestCase(false, 0UL, 0UL, 0UL, 1UL, 9999UL)]
    [TestCase(false, 0UL, 0UL, 2000UL, 2001UL, 9999UL)]
    [CancelAfter(120_000)] // macOS ARM runners need more time for 10k-block chain
    public async Task EraExportAndImport(bool fastSync, ulong start, ulong end, ulong headBlockNumber, ulong? expectedMinSuggestedBlock, ulong expectedMaxSuggestedBlock, CancellationToken cancellationToken)
    {
        const int ChainLength = 10000;
        await using IContainer outCtx = await EraTestModule.CreateExportedEraEnvWithCompleteBlockBuilder(ChainLength, cancellationToken: cancellationToken);
        string tmpDir = outCtx.ResolveTempDirPath();
        IBlockTree outTree = outCtx.Resolve<IBlockTree>();

        Block headBlock = outTree.FindBlock(headBlockNumber)!;
        BlockTreeBuilder inTreeBuilder = Build.A.BlockTree();
        // The head is stored without its ancestors, as a sync pivot is, so its total difficulty is an anchor.
        inTreeBuilder.TotalDifficultyStrategy = new FixedTotalDifficultyStrategy(
            new CumulativeTotalDifficultyStrategy(inTreeBuilder.SyncConfig), headBlockNumber, outCtx.Resolve<IBlockInfoSkipList>().GetTotalDifficulty(headBlock.Header)!.Value);
        BlockTree inTree = inTreeBuilder
            .WithBlocks(outTree.FindBlock(0, BlockTreeLookupOptions.None)!)
            .TestObject;

        if (headBlockNumber != 0)
        {
            inTree.Insert(headBlock.Header);
            inTree.Insert(headBlock, BlockTreeInsertBlockOptions.None);
            inTree.ForceMainChainForTest(new[] { headBlock });
        }

        await using IContainer inCtx = new ContainerBuilder()
            .AddModule(new EraTestModule(useRealValidator: true))
            .AddSingleton<IBlockTree>(inTree)
            .AddSingleton<ISyncConfig>(new SyncConfig()
            {
                FastSync = fastSync
            })
            .AddSingleton<IEraConfig>(new EraConfig()
            {
                From = start,
                To = end,
                ImportDirectory = tmpDir,
                TrustedAccumulatorFile = Path.Join(tmpDir, EraExporter.AccumulatorFileName),
                MaxEra1Size = 16,
                NetworkName = EraTestModule.TestNetwork
            })
            .Build();

        ulong? minSuggestedNumber = null;
        ulong maxSuggestedBlock = 0;
        inTree.NewBestSuggestedBlock += (sender, args) =>
        {
            minSuggestedNumber ??= args.Block.Number;
            maxSuggestedBlock = args.Block.Number;
            inTree.TryUpdateMainChain(args.Block.Header, true, preloadedBlocks: new[] { args.Block });
        };

        EraCliRunner cliRunner = inCtx.Resolve<EraCliRunner>();
        await cliRunner.Run(default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(minSuggestedNumber, Is.EqualTo(expectedMinSuggestedBlock));
            Assert.That(maxSuggestedBlock, Is.EqualTo(expectedMaxSuggestedBlock));
        }
    }

    private static void AssertBlockEquivalent(Block actual, Block expected) =>
        Assert.That(actual.ToString(Block.Format.Full), Is.EqualTo(expected.ToString(Block.Format.Full)));

    private static void AssertReceiptMessagesEquivalent(TxReceipt[] actual, TxReceipt[] expected)
    {
        Assert.That(actual, Has.Length.EqualTo(expected.Length));

        for (int i = 0; i < expected.Length; i++)
        {
            AssertReceiptMessageEquivalent(actual[i], expected[i]);
        }
    }

    private static void AssertReceiptMessageEquivalent(TxReceipt actual, TxReceipt expected)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.TxType, Is.EqualTo(expected.TxType));
            Assert.That(actual.GasUsedTotal, Is.EqualTo(expected.GasUsedTotal));
            Assert.That(actual.Bloom, Is.EqualTo(expected.Bloom));
        }

        if (expected.PostTransactionState is null)
        {
            Assert.That(actual.StatusCode, Is.EqualTo(expected.StatusCode));
        }
        else
        {
            Assert.That(actual.PostTransactionState, Is.EqualTo(expected.PostTransactionState));
        }

        actual.Logs.AssertEquivalentTo(expected.Logs);
    }
}
