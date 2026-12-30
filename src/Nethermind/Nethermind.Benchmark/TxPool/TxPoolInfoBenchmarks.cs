// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Autofac;
using BenchmarkDotNet.Attributes;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;

namespace Nethermind.Benchmarks.TxPool;

[MemoryDiagnoser]
public class TxPoolInfoBenchmarks
{
    private const int Senders = 4_000;
    private IContainer _container = null!;
    private ITxPool _pool = null!;
    private IChainHeadInfoProvider _head = null!;
    private TxPoolInfoProvider _provider = null!;

    [Params(false, true)]
    public bool AllQueued { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        TestReadOnlyStateProvider state = new();
        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new TxPoolConfig { Size = Senders, BlobsSupport = BlobsSupportMode.InMemory }))
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Cancun.Instance))
            .AddSingleton<IChainHeadInfoProvider, IChainHeadSpecProvider, IBlockTree, BlockProcessingTracker>((spec, tree, tracker) =>
                new ChainHeadInfoProvider(spec, tree, state, tracker) { HasSynced = true })
            .Build();
        _pool = _container.Resolve<ITxPool>();
        _head = _container.Resolve<IChainHeadInfoProvider>();
        IEthereumEcdsa ecdsa = _container.Resolve<IEthereumEcdsa>();
        byte[] key = new byte[32];
        for (int i = 1; i <= Senders; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(28), i);
            using PrivateKey signer = new(key);
            state.CreateAccount(signer.Address, UInt256.MaxValue);
            bool blob = !AllQueued && i % 250 == 0;
            MempoolTransaction tx = Build.A.Transaction.WithType(blob ? TxType.Blob : TxType.EIP1559)
                .WithShardBlobTxTypeAndFieldsIfBlobTx(spec: Cancun.Instance)
                .WithNonce(AllQueued || (!blob && i % 4 == 0) ? 1UL : 0UL)
                .WithMaxFeePerGas(1.GWei).WithMaxPriorityFeePerGas(1.GWei)
                .SignedAndResolved(ecdsa, signer).MempoolTestObject;
            AcceptTxResult result = _pool.SubmitTx(tx, TxHandlingOptions.None);
            if (!result) throw new InvalidOperationException($"Sender {i}: {result}");
        }
        _provider = new(_head, _pool);
        TxPoolCounts expected = AllQueued ? new(0, Senders) : new(3008, 992);
        if (_provider.GetCounts() != expected) throw new InvalidOperationException("Unexpected pool counts.");
    }

    [Benchmark]
    public TxPoolCounts FirstStatusPoll() => new TxPoolInfoProvider(_head, _pool).GetCounts();

    [Benchmark]
    public TxPoolCounts RepeatedStatusPoll() => _provider.GetCounts();

    [Benchmark]
    public TxPoolInfo Content() => _provider.GetInfo();

    [GlobalCleanup]
    public void Cleanup() => _container.Dispose();
}
