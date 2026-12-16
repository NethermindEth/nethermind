// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using Autofac;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Toolchains.InProcess.NoEmit;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;

namespace Nethermind.Evm.Benchmark;

/// <summary>
/// Block import time of value transfers from distinct senders: an EIP-1559 transfer, an EIP-8141 frame transfer
/// signed by a secp256k1 proof frame, and the cheapest frame transaction, whose sender's code approves without a
/// signature. Comparing block sizes isolates the per-transaction cost from the per-block cost.
/// </summary>
/// <remarks>Every operation imports blocks freshly decoded from RLP through <see cref="RecoverSignatures"/> and
/// <see cref="IBranchProcessor.Process"/>, so no recovered sender or signer is reused. <see cref="SerialRecovery"/>
/// recovers one transaction at a time instead of across all cores, which prices recovery as sequential work the way
/// gas does. <see cref="ColdSenderCache"/> empties the process-wide signer cache before each block, as for transactions
/// the node never saw on ingress. <see cref="Eip1559SenderRecovery"/> times the recovery alone.</remarks>
[Config(typeof(FrameTxBaseCostConfig))]
[MemoryDiagnoser]
[JsonExporterAttribute.FullCompressed]
public class FrameTxBaseCostBenchmark
{
    private const int MaxTxCount = 400;
    private const int BlocksPerInvoke = 10;
    private const long BlockGasLimit = 100_000_000;

    private class FrameTxBaseCostConfig : ManualConfig
    {
        public FrameTxBaseCostConfig()
        {
            AddJob(Job.Default
                .WithToolchain(InProcessNoEmitToolchain.Instance)
                .WithInvocationCount(1)
                .WithUnrollFactor(1)
                .WithLaunchCount(3)
                .WithWarmupCount(15)
                .WithIterationCount(40)
                .WithGcForce(true));
            AddColumn(StatisticColumn.Min);
            AddColumn(StatisticColumn.Median);
            AddColumn(StatisticColumn.P95);
        }
    }

    [Params(50, 400)]
    public int TxCount { get; set; }

    [Params(false, true)]
    public bool SerialRecovery { get; set; }

    [Params(false, true)]
    public bool ColdSenderCache { get; set; }

    private static readonly Address Recipient = new("0x00000000000000000000000000000000000000ba");
    private static readonly byte[] StopCode = [(byte)Instruction.STOP];
    private static readonly byte[] ApproveCode =
        Prepare.EvmCode.PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;

    private IReleaseSpec _spec = null!;
    private IContainer _container = null!;
    private ILifetimeScope _scope = null!;
    private IBranchProcessor _branchProcessor = null!;
    private RecoverSignatures _recoverSignatures = null!;
    private BlockHeader _parentHeader = null!;
    private BlockHeader _header = null!;
    private PrivateKey[] _legacyKeys = null!;
    private PrivateKey[] _frameKeys = null!;
    private Address[] _bareSenders = null!;
    private readonly Dictionary<string, byte[]> _blockRlp = [];
    private Block[] _fresh = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _spec = Eip8141Prototype.Instance;
        _container = new ContainerBuilder().AddModule(new TestNethermindModule(_spec)).Build();
        _scope = BlockProcessingBenchmarkSetup.BeginProcessingScope(_container, out TestStateHeaderProvider stateHeaderProvider);

        _legacyKeys = Keys(0x10_0000);
        _frameKeys = Keys(0x20_0000);
        _bareSenders = new Address[MaxTxCount];
        for (int i = 0; i < MaxTxCount; i++) _bareSenders[i] = new Address(Keccak.Compute(BitConverter.GetBytes(0x30_0000 + i)).Bytes[..20]);

        IWorldState state = _scope.Resolve<IWorldState>();
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            for (int i = 0; i < MaxTxCount; i++)
            {
                state.CreateAccount(_legacyKeys[i].Address, 1_000_000.Ether);
                state.CreateAccount(_frameKeys[i].Address, 1_000_000.Ether);
                state.CreateAccount(_bareSenders[i], 1_000_000.Ether);
                state.InsertCode(_bareSenders[i], ApproveCode, _spec);
            }

            state.CreateAccount(Recipient, UInt256.One);
            BlockProcessingBenchmarkSetup.SeedSystemContracts(state, _spec);
            state.Commit(_spec);
            state.CommitTree(0);

            _parentHeader = Build.A.BlockHeader.WithNumber(0).WithStateRoot(state.StateRoot).WithGasLimit(BlockGasLimit).TestObject;
            stateHeaderProvider.Parent = _parentHeader;
        }

        _header = Build.A.BlockHeader
            .WithParent(_parentHeader)
            .WithNumber(1)
            .WithGasLimit(BlockGasLimit)
            .WithBaseFee(1)
            .WithTimestamp(1)
            .TestObject;

        _branchProcessor = _scope.Resolve<IBranchProcessor>();
        _recoverSignatures = new RecoverSignatures(new EthereumEcdsa(TestBlockchainIds.ChainId), _container.Resolve<ISpecProvider>(), NullLogManager.Instance);

        Register(nameof(Eip1559Transfer), i => SignedEip1559Transfer(_legacyKeys[i]));
        Register(nameof(Secp256k1FrameTransfer), i => SignedSecp256k1FrameTransfer(_frameKeys[i]));
        Register(nameof(UnsignedFrame), i => ApprovingFrame(_bareSenders[i]));
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _scope.Dispose();
        _container.Dispose();
    }

    private static PrivateKey[] Keys(int seed)
    {
        PrivateKey[] keys = new PrivateKey[MaxTxCount];
        for (int i = 0; i < MaxTxCount; i++) keys[i] = new PrivateKey(Keccak.Compute(BitConverter.GetBytes(seed + i)).Bytes.ToArray());
        return keys;
    }

    private void Register(string scenario, Func<int, Transaction> build)
    {
        Transaction[] txs = new Transaction[TxCount];
        for (int i = 0; i < TxCount; i++) txs[i] = build(i);

        Block block = Build.A.Block.WithHeader(_header).WithTransactions(txs).TestObject;
        byte[] rlp = new BlockDecoder().Encode(block);
        _blockRlp[scenario] = rlp;

        Block decoded = Rlp.Decode<Block>(rlp)!;
        _recoverSignatures.RecoverData(decoded);
        BlockReceiptsTracer tracer = new();
        _branchProcessor.Process(_parentHeader, [decoded], ProcessingOptions.NoValidation, tracer);
        if (tracer.TxReceipts.Length != TxCount)
            throw new InvalidOperationException($"{scenario}: {tracer.TxReceipts.Length} of {TxCount} transactions were included");
        BlockProcessingBenchmarkSetup.EnsureAllSucceeded(tracer, scenario);

        ulong gas = (ulong)tracer.TxReceipts[0].GasUsed;
        Console.WriteLine($"// GAS {scenario} TxCount={TxCount} gasUsedPerTx={gas} blockBytes={rlp.Length}");
    }

    private static Transaction SignedEip1559Transfer(PrivateKey key) =>
        Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithChainId(TestBlockchainIds.ChainId)
            .WithNonce(0)
            .WithTo(Recipient)
            .WithValue(1)
            .WithGasLimit(21_000)
            .WithMaxFeePerGas(2)
            .WithMaxPriorityFeePerGas(1)
            .SignedAndResolved(key)
            .TestObject;

    private static Transaction FrameTx(Address sender, params TxFrame[] frames) => new()
    {
        Type = TxType.FrameTx,
        ChainId = TestBlockchainIds.ChainId,
        Nonce = 0,
        SenderAddress = sender,
        Frames = frames,
        GasPrice = 1,
        MaxFee = 1.Ether,
    };

    private static Transaction SignedSecp256k1FrameTransfer(PrivateKey key)
    {
        Transaction tx = FrameTx(key.Address,
            FrameTxTestFrames.Secp256k1Proof(key.Address),
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, 20_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Sender, FrameFlags.None, Recipient, 20_000, UInt256.One, default));
        FrameTxTestFrames.SignSecp256k1(tx, key);
        return tx;
    }

    private static Transaction ApprovingFrame(Address sender) =>
        FrameTx(sender, new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, 5_000, UInt256.Zero, default));

    private void Fresh(string scenario)
    {
        byte[] rlp = _blockRlp[scenario];
        _fresh = new Block[BlocksPerInvoke];
        for (int i = 0; i < BlocksPerInvoke; i++) _fresh[i] = Rlp.Decode<Block>(rlp)!;
    }

    private void Recover(Block block)
    {
        if (ColdSenderCache) EthereumEcdsaExtensions.ClearSenderCache();

        if (!SerialRecovery)
        {
            _recoverSignatures.RecoverData(block);
            return;
        }

        for (int i = 0; i < block.Transactions.Length; i++) _recoverSignatures.RecoverData(block, i, i + 1);
    }

    private Block[] Import()
    {
        Block[] result = null!;
        foreach (Block block in _fresh)
        {
            Recover(block);
            result = _branchProcessor.Process(_parentHeader, [block], ProcessingOptions.NoValidation, NullBlockTracer.Instance);
        }
        return result;
    }

    [IterationSetup(Target = nameof(Eip1559Transfer))]
    public void FreshEip1559Transfer() => Fresh(nameof(Eip1559Transfer));

    [IterationSetup(Target = nameof(Secp256k1FrameTransfer))]
    public void FreshSecp256k1FrameTransfer() => Fresh(nameof(Secp256k1FrameTransfer));

    [IterationSetup(Target = nameof(UnsignedFrame))]
    public void FreshUnsignedFrame() => Fresh(nameof(UnsignedFrame));

    [IterationSetup(Target = nameof(Eip1559SenderRecovery))]
    public void FreshEip1559SenderRecovery() => Fresh(nameof(Eip1559Transfer));

    [Benchmark(Baseline = true, OperationsPerInvoke = BlocksPerInvoke)]
    public Block[] Eip1559Transfer() => Import();

    [Benchmark(OperationsPerInvoke = BlocksPerInvoke)]
    public Block[] Secp256k1FrameTransfer() => Import();

    [Benchmark(OperationsPerInvoke = BlocksPerInvoke)]
    public Block[] UnsignedFrame() => Import();

    [Benchmark(OperationsPerInvoke = BlocksPerInvoke)]
    public Block[] Eip1559SenderRecovery()
    {
        foreach (Block block in _fresh) Recover(block);
        return _fresh;
    }
}
