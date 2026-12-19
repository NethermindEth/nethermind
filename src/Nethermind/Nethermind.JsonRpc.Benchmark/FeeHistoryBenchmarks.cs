// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using BenchmarkDotNet.Attributes;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Eth.FeeHistory;
using Nethermind.Logging;
using Nethermind.Specs;
using Testably.Abstractions;

namespace Nethermind.JsonRpc.Benchmark;

[MemoryDiagnoser]
public class FeeHistoryBenchmarks
{
    private const int Blocks = 1024;
    private readonly BlockParameter _newest = new((ulong)Blocks);
    private TempPath _directory = null!;
    private HyperClockCacheWrapper _cache = null!;
    private IDb _blocks = null!;
    private IDb _headers = null!;
    private IDb _levels = null!;
    private FeeHistoryOracle _oracle = null!;

    [GlobalSetup]
    public void Setup()
    {
        _directory = TempPath.GetTempDirectory();
        _cache = new HyperClockCacheWrapper();
        using IContainer configs = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        RocksDbFactory factory = new(configs.Resolve<IRocksDbConfigFactory>(), configs.Resolve<IDbConfig>(),
            _cache, new RealFileSystem(), LimboLogs.Instance, _directory.Path);
        _blocks = factory.CreateDb(new DbSettings(DbNames.Blocks, "blocks"));
        _headers = factory.CreateDb(new DbSettings(DbNames.Headers, "headers"));
        _levels = factory.CreateDb(new DbSettings(DbNames.BlockInfos, "levels"));
        ((ITunableDb)_blocks).Tune(ITunableDb.TuneType.EnableBlobFiles);
        BlockTree tree = Build.A.BlockTree().WithBlocksDb(_blocks).WithHeadersDb(_headers).WithBlockInfoDb(_levels).TestObject;
        Block parent = Build.A.Block.Genesis.TestObject;
        BlockTreeBuilder.AddBlock(tree, parent);

        Transaction[] transactions = new Transaction[300];
        Random random = new(42);
        for (int i = 0; i < transactions.Length; i++)
        {
            byte[] data = new byte[512];
            random.NextBytes(data);
            transactions[i] = Build.A.Transaction.WithNonce((ulong)i).WithData(data).Signed().TestObject;
        }

        Block template = Build.A.Block.WithTransactions(transactions).TestObject;
        // Keep the measured range below the block tree's head caches.
        for (int i = 1; i <= Blocks + 600; i++)
        {
            BlockBuilder builder = Build.A.Block.WithParent(parent);
            parent = i <= Blocks ? new Block(builder.WithTxRoot(template.TxRoot!).TestObject.Header, template.Body) : builder.TestObject;
            BlockTreeBuilder.AddBlock(tree, parent);
        }

        _blocks.Flush();
        _headers.Flush();
        _levels.Flush();
        _oracle = new FeeHistoryOracle(tree, NullReceiptStorage.Instance, MainnetSpecProvider.Instance, new JsonRpcConfig(), maxDistanceFromHead: 0);
        if (HistoricalRange() != Blocks) throw new InvalidOperationException("Incomplete fee history.");
    }

    [Benchmark]
    public int HistoricalRange()
    {
        using ResultWrapper<FeeHistoryResults> result = _oracle.GetFeeHistory(Blocks, _newest, []);
        return result.Data.GasUsedRatio.Count;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _oracle.Dispose();
        _levels.Dispose();
        _headers.Dispose();
        _blocks.Dispose();
        _cache.Dispose();
        _directory.Dispose();
    }
}
