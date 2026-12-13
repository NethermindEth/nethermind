// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using Autofac;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Toolchains.CsProj;
using BenchmarkDotNet.Toolchains.DotNetCli;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Perfolizer.Mathematics.OutlierDetection;

namespace Nethermind.Evm.Benchmark;

/// <summary>Validate a fixed Osaka block against the same parent on every replay.</summary>
[Config(typeof(ValidationConfig))]
[MemoryDiagnoser]
public class ReceiptValidationBenchmark
{
    private sealed class ValidationConfig : ManualConfig
    {
        public ValidationConfig() => AddJob(Job.Default
            // BenchmarkDotNet 0.15.8 needs a known runtime identifier for the net11.0 toolchain.
            .WithRuntime(CoreRuntime.Core10_0)
            .WithToolchain(CsProjCoreToolchain.From(new NetCoreAppSettings("net11.0", null, ".NET 11.0")))
            .WithGcServer(true)
            .WithEnvironmentVariable("DOTNET_GCDynamicAdaptationMode", "0")
            .WithGcForce(false)
            .WithInvocationCount(1)
            .WithUnrollFactor(1)
            .WithLaunchCount(3)
            .WithMinWarmupCount(16)
            .WithMaxWarmupCount(32)
            .WithIterationCount(20)
            .WithOutlierMode(OutlierMode.DontRemove));
    }

    private const int Transactions = 200;
    private const int BlocksPerIteration = 200;
    private IContainer _container = null!;
    private ILifetimeScope _scope = null!;
    private IBranchProcessor _processor = null!;
    private BlockHeader _parent = null!;
    private Block[] _branch = null!;

    [Params(false, true)]
    public bool WithLogs { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        if (Environment.ProcessorCount < 2)
            throw new InvalidOperationException("Receipt validation needs multiple processors.");

        _container = new ContainerBuilder().AddModule(new TestNethermindModule(Osaka.Instance)).Build();
        _scope = BlockProcessingBenchmarkSetup.BeginProcessingScope(_container, out TestStateHeaderProvider headers);
        IWorldState state = _scope.Resolve<IWorldState>();
        Address recipient = WithLogs ? TestItem.AddressB : new Address("0x00000000000000000000000000000000000000ba");
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            state.CreateAccount(TestItem.PrivateKeyA.Address, 1_000_000.Ether);
            state.CreateAccount(recipient, WithLogs ? UInt256.Zero : UInt256.One);
            if (WithLogs)
                state.InsertCode(recipient, Prepare.EvmCode.Log(32, 0, [TestItem.KeccakA]).Op(Instruction.STOP).Done, Osaka.Instance);

            BlockProcessingBenchmarkSetup.SeedSystemContracts(state, Osaka.Instance);
            state.Commit(Osaka.Instance);
            state.CommitTree(0);
            _parent = Build.A.BlockHeader.WithNumber(0).WithStateRoot(state.StateRoot).WithGasLimit(30_000_000).TestObject;
            headers.Parent = _parent;
        }

        Transaction[] transactions = new Transaction[Transactions];
        for (int i = 0; i < transactions.Length; i++)
        {
            transactions[i] = Build.A.Transaction.WithNonce(i).WithTo(recipient)
                .WithValue(WithLogs ? 0 : 1).WithGasLimit(WithLogs ? 50_000UL : 21_000UL)
                .WithGasPrice(2.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        }

        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(30_000_000)
            .WithBaseFee(1.GWei).WithTimestamp(1).TestObject;
        header.ParentHash = _parent.Hash;
        header.Hash = header.CalculateHash();
        Block source = Build.A.Block.WithHeader(header).WithTransactions(transactions).TestObject;
        _processor = _scope.Resolve<IBranchProcessor>();

        using BlockReceiptsTracer tracer = new();
        _branch = _processor.Process(_parent, [source], ProcessingOptions.NoValidation, tracer);
        BlockProcessingBenchmarkSetup.EnsureAllSucceeded(tracer, nameof(ReceiptValidationBenchmark));
        if (tracer.TxReceipts.Length != Transactions)
            throw new InvalidOperationException("Unexpected receipt count.");
        foreach (TxReceipt receipt in tracer.TxReceipts)
        {
            if ((receipt.Logs?.Length ?? 0) != (WithLogs ? 1 : 0))
                throw new InvalidOperationException("Unexpected log count.");
        }

        Block expected = _branch[0];
        Block replay = Validate();
        if (expected.Hash is null || replay.Hash != expected.Hash ||
            expected.ReceiptsRoot is null || replay.ReceiptsRoot != expected.ReceiptsRoot)
            throw new InvalidOperationException("Validation replay did not reproduce the prepared block.");
    }

    private Block Validate() =>
        _processor.Process(_parent, _branch, ProcessingOptions.ReadOnlyChain, NullBlockTracer.Instance)[0];

    [Benchmark(OperationsPerInvoke = BlocksPerIteration)]
    public Block ValidateReceipts()
    {
        Block result = Validate();
        for (int i = 1; i < BlocksPerIteration; i++)
            result = Validate();
        return result;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        using (_container)
        using (_scope)
            ReportLatency();
    }

    private void ReportLatency()
    {
        // Sample single-block latency and process-wide allocations outside the timed iterations.
        Span<long> ticks = stackalloc long[1000];
        long startBytes = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < ticks.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Validate();
            ticks[i] = Stopwatch.GetTimestamp() - start;
        }
        long bytes = GC.GetTotalAllocatedBytes(precise: true) - startBytes;
        ticks.Sort();
        long p25 = ticks[ticks.Length / 4 - 1];
        long p50 = ticks[ticks.Length / 2 - 1];
        long p75 = ticks[ticks.Length * 3 / 4 - 1];
        long p95 = ticks[ticks.Length * 95 / 100 - 1];
        Console.WriteLine($"Receipt replay logs={WithLogs} n={ticks.Length} p25={p25} p50={p50} p75={p75} p95={p95} frequency={Stopwatch.Frequency} bytes={bytes / ticks.Length}");
    }
}
