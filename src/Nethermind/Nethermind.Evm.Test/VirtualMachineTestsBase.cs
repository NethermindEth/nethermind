// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Evm.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core.Test.Db;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Evm.State;
using Nethermind.Evm.GasPolicy;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public abstract class VirtualMachineTestsBase
{
    protected const string SampleHexData1 = "a01234";
    protected const string SampleHexData2 = "b15678";
    protected const string HexZero = "00";
    protected const ulong DefaultBlockGasLimit = 8000000;
    protected const ulong DefaultBlockNumber = MainnetSpecProvider.ByzantiumBlockNumber;
    protected const ulong DefaultTimestamp = 0UL;

    private IEthereumEcdsa _ethereumEcdsa = null!;
    protected ITransactionProcessor _processor = null!;
    private IDb _stateDb = null!;
    private IDisposable _worldStateCloser = null!;

    protected EthereumVirtualMachine Machine { get; private set; } = null!;
    protected CacheCodeInfoRepository CodeInfoRepository { get; private set; } = null!;
    protected IWorldState TestState { get; private set; } = null!;
    protected IDbProvider DbProvider { get; private set; } = null!;
    protected static Address Contract { get; } = new("0xd75a3a95360e44a3874e691fb48d77855f127069");
    protected static Address Sender { get; } = TestItem.AddressA;
    protected static Address Recipient { get; } = TestItem.AddressB;
    protected static Address Miner { get; } = TestItem.AddressD;

    protected static PrivateKey SenderKey { get; } = TestItem.PrivateKeyA;
    protected static PrivateKey RecipientKey { get; } = TestItem.PrivateKeyB;
    protected static PrivateKey MinerKey { get; } = TestItem.PrivateKeyD;

    protected virtual ForkActivation Activation => (BlockNumber, Timestamp);
    protected virtual ulong BlockNumber => DefaultBlockNumber;
    protected virtual ulong Timestamp => DefaultTimestamp;

    /// <summary>Whether test transactions carry an EIP-155 <c>v</c>; there is none for chain ids above <c>(2^64 - 37) / 2</c>.</summary>
    protected virtual bool SignWithEip155 => true;

    /// <summary>Applies a signed <paramref name="adjustment"/> to a block number, e.g. to target just before/after a fork.</summary>
    protected static ulong AdjustBlockNumber(ulong blockNumber, long adjustment) => (ulong)((long)blockNumber + adjustment);
    protected virtual ISpecProvider SpecProvider => MainnetSpecProvider.Instance;
    protected IReleaseSpec Spec => SpecProvider.GetSpec(Activation);

    protected virtual ILogManager GetLogManager() => LimboLogs.Instance;

    /// <summary>The frame code runner this fixture's machine is constructed with; none by default.</summary>
    protected virtual FrameCodeRunner<EthereumGasPolicy>? CreateFrameCodeRunner() => null;

    /// <summary>Storage-read registrations this fixture's machine is constructed with; none by default.</summary>
    protected virtual StorageReadCallRegistry? CreateStorageReadCallRegistry() => null;

    [SetUp]
    public virtual void Setup()
    {
        ILogManager logManager = GetLogManager();

        _stateDb = new MemDb();
        DbProvider = TestMemDbProvider.Init();
        TestState = TestWorldStateFactory.CreateForTest(DbProvider, logManager);
        _worldStateCloser = TestState.BeginScope(IWorldState.PreGenesis);
        _ethereumEcdsa = new EthereumEcdsa(SpecProvider.ChainId);
        IBlockhashProvider blockhashProvider = new TestBlockhashProvider(SpecProvider);
        CodeInfoRepository = new EthereumCodeInfoRepository(TestState);
        Machine = new EthereumVirtualMachine(blockhashProvider, SpecProvider, logManager, CreateFrameCodeRunner(), CreateStorageReadCallRegistry());
        _processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, SpecProvider, TestState, Machine, CodeInfoRepository, logManager);
    }

    [TearDown]
    public virtual void TearDown()
    {
        _stateDb?.Dispose();
        _worldStateCloser?.Dispose();
        DbProvider?.Dispose();
        Machine?.Dispose();
    }

    protected GethLikeTxTrace ExecuteAndTrace(params byte[] code)
    {
        (Block block, Transaction transaction) = PrepareTx(Activation, 100000UL, code);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default with { EnableMemory = true });
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer.BuildResult();
    }

    protected GethLikeTxTrace ExecuteAndTrace(GethTraceOptions options, params byte[] code)
    {
        (Block block, Transaction transaction) = PrepareTx(Activation, 100000UL, code);
        GethLikeTxMemoryTracer tracer = new(transaction, options);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer.BuildResult();
    }

    protected GethLikeTxTrace ExecuteAndTrace(ulong blockNumber, ulong gasLimit, params byte[] code)
    {
        (Block block, Transaction transaction) = PrepareTx((blockNumber, Timestamp), gasLimit, code);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer.BuildResult();
    }

    protected GethLikeTxTrace ExecuteAndTrace(ulong gasLimit, params byte[] code)
    {
        (Block block, Transaction transaction) = PrepareTx(Activation, gasLimit, code);
        GethLikeTxMemoryTracer tracer = new(transaction, GethTraceOptions.Default);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer.BuildResult();
    }

    protected GethLikeTxTrace ExecuteAndTraceToFile(Action<GethTxFileTraceEntry> dumpCallback, byte[] code, GethTraceOptions options)
    {
        (Block block, Transaction transaction) = PrepareTx(Activation, 100000UL, code);
        IReleaseSpec spec = SpecProvider.GetSpec(block.Header);
        GethLikeTxFileTracer tracer = new(
            dumpCallback,
            options,
            (long)spec.GasCosts.DestroyRefund,
            IntrinsicGasCalculator.Calculate(transaction, spec, block.Header.GasLimit).Standard);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, spec), tracer);
        return tracer.BuildResult();
    }

    /// <summary>Runs <paramref name="code"/> under a <c>trace_*</c> vmTrace, buffered or streamed, and returns each top-level operation.</summary>
    protected IReadOnlyList<(ulong Cost, bool HasSubtrace, int Pushes)> TraceVmOperations(byte[] code, bool streaming)
    {
        (Block block, Transaction transaction) = PrepareTx(Activation, 100000UL, code);
        BlockExecutionContext context = new(block.Header, Spec);
        List<(ulong, bool, int)> operations = [];
        if (!streaming)
        {
            ParityLikeTxTracer tracer = new(block, transaction, ParityTraceTypes.Trace | ParityTraceTypes.StateDiff | ParityTraceTypes.VmTrace);
            _processor.Execute(transaction, context, tracer);
            foreach (ParityVmOperationTrace operation in tracer.BuildResult().VmTrace!.Operations!)
            {
                operations.Add((operation!.Cost, operation.Sub is not null, operation.Push?.Length ?? 0));
            }

            return operations;
        }

        ArrayBufferWriter<byte> sink = new();
        using Utf8JsonWriter writer = new(sink, new JsonWriterOptions { SkipValidation = true });
        StreamingParityLikeTxTracer streamingTracer = new(
            block, transaction, ParityTraceTypes.Trace | ParityTraceTypes.VmTrace,
            writer, pipeWriter: null, CancellationToken.None, fillVmTraceSlot: true);
        try
        {
            _processor.Execute(transaction, context, streamingTracer);
            streamingTracer.BuildResult();
        }
        finally
        {
            streamingTracer.ReleaseResources();
        }

        writer.Flush();
        using JsonDocument document = JsonDocument.Parse(sink.WrittenMemory);
        foreach (JsonElement operation in document.RootElement.GetProperty("ops").EnumerateArray())
        {
            JsonElement push = operation.GetProperty("ex").GetProperty("push");
            operations.Add((operation.GetProperty("cost").GetUInt64(),
                operation.GetProperty("sub").ValueKind is not JsonValueKind.Null,
                push.ValueKind is JsonValueKind.Array ? push.GetArrayLength() : 0));
        }

        return operations;
    }

    /// <summary>
    /// deprecated. Please use activation instead of blockNumber.
    /// </summary>
    protected TestAllTracerWithOutput Execute(ulong blockNumber, params byte[] code) => Execute((blockNumber, Timestamp), code);

    protected TestAllTracerWithOutput Execute(ForkActivation activation, params byte[] code) => Execute(activation, 100000UL, code);

    protected TestAllTracerWithOutput Execute(ForkActivation activation, ulong gasLimit, params byte[] code) => Execute(activation, gasLimit, 0UL, code);

    protected TestAllTracerWithOutput Execute(ForkActivation activation, ulong gasLimit, ulong slotNumber, params byte[] code)
    {
        (Block block, Transaction transaction) = PrepareTx(activation, gasLimit, code, slotNumber: slotNumber);
        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer;
    }

    protected TestAllTracerWithOutput Execute(ForkActivation activation, Transaction tx)
    {
        (Block block, _) = PrepareTx(activation, 100000UL, null);
        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer;
    }

    protected TestAllTracerWithOutput Execute(params byte[] code) => Execute(Activation, code);

    protected TestAllTracerWithOutput Execute(Transaction tx) => Execute(Activation, tx);

    protected virtual TestAllTracerWithOutput CreateTracer() => new();


    protected T ExecuteBlock<T>(T tracer, byte[] code, ForkActivation? forkActivation = null) where T : IBlockTracer
    {
        (Block block, Transaction transaction) = PrepareTx(forkActivation ?? Activation, 100000UL, code);
        tracer.StartNewBlockTrace(block);
        ITxTracer txTracer = tracer.StartNewTxTrace(transaction);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), txTracer);
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        return tracer;
    }

    protected T Execute<T>(T tracer, byte[] code, ForkActivation? forkActivation = null) where T : ITxTracer
    {
        (Block block, Transaction transaction) = PrepareTx(forkActivation ?? Activation, 100000UL, code);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer;
    }

    /// <summary>
    /// deprecated. Please use activation instead of blockNumber.
    /// </summary>
    protected TestAllTracerWithOutput Execute(ulong blockNumber, ulong gasLimit, byte[] code,
        ulong blockGasLimit = DefaultBlockGasLimit, byte[][]? blobVersionedHashes = null)
    {
        (Block block, Transaction transaction) = PrepareTx((blockNumber, Timestamp), gasLimit, code,
            blockGasLimit: blockGasLimit, blobVersionedHashes: blobVersionedHashes);
        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer;
    }

    protected TestAllTracerWithOutput Execute(ForkActivation activation, ulong gasLimit, byte[] code,
        ulong blockGasLimit = DefaultBlockGasLimit, byte[][]? blobVersionedHashes = null)
    {
        (Block block, Transaction transaction) = PrepareTx(activation, gasLimit, code,
            blockGasLimit: blockGasLimit, blobVersionedHashes: blobVersionedHashes);
        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), tracer);
        return tracer;
    }

    /// <summary>
    /// deprecated. Please use activation instead of blockNumber.
    /// </summary>
    protected (Block block, Transaction transaction) PrepareTx(
        ulong blockNumber,
        ulong gasLimit,
        byte[]? code = null,
        SenderRecipientAndMiner? senderRecipientAndMiner = null,
        int value = 1,
        ulong blockGasLimit = DefaultBlockGasLimit,
        byte[][]? blobVersionedHashes = null,
        ulong excessBlobGas = 0,
        ulong gasPrice = 1) => PrepareTx((blockNumber, Timestamp), gasLimit, code, senderRecipientAndMiner, value, blockGasLimit, blobVersionedHashes, excessBlobGas, gasPrice: gasPrice);

    /// <summary>Top-level frame sets an empty slot, restores it to zero and sets it again.</summary>
    protected static byte[] SetClearSetSlotCode() => Prepare.EvmCode
        .PersistData("0x1", "0x1")
        .PersistData("0x1", HexZero)
        .PersistData("0x1", "0x1")
        .Op(Instruction.STOP)
        .Done;

    /// <summary>Prepares an Amsterdam transaction that runs <see cref="SetClearSetSlotCode"/>.</summary>
    /// <param name="reservoirFunded">
    /// When set, the state gas reservoir pays all but 20 gas of the first SSTORE's state gas, so the restoring SSTORE
    /// gives back to the gas left less than its execution gas cost.
    /// </param>
    protected (Block block, Transaction transaction) PrepareSetClearSetSlotTx(bool reservoirFunded) => PrepareTx(
        MainnetSpecProvider.AmsterdamActivation,
        reservoirFunded ? Eip7825Constants.DefaultTxGasLimitCap + (ulong)GasCostOf.SSetState - 20 : 500_000,
        SetClearSetSlotCode(),
        blockGasLimit: 2 * Eip7825Constants.DefaultTxGasLimitCap);

    protected (Block block, Transaction transaction) PrepareTx(
        ForkActivation activation,
        ulong gasLimit,
        byte[]? code = null,
        SenderRecipientAndMiner? senderRecipientAndMiner = null,
        int value = 1,
        ulong blockGasLimit = DefaultBlockGasLimit,
        byte[][]? blobVersionedHashes = null,
        ulong excessBlobGas = 0,
        ulong slotNumber = 0,
        Transaction? transaction = null,
        ulong gasPrice = 1)
    {
        senderRecipientAndMiner ??= SenderRecipientAndMiner.Default;

        // checking if account exists - because creating new accounts overwrites already existing accounts,
        // thus overwriting storage roots - essentially clearing the storage slots
        // earlier it used to work - because the cache mapping address:storageTree was never cleared on account of
        // TestState.CommitTrees() not being called. But now the WorldState.CommitTrees which also calls TestState.CommitTrees, clearing the cache.
        if (!TestState.AccountExists(senderRecipientAndMiner.Sender))
            TestState.CreateAccount(senderRecipientAndMiner.Sender, 100.Ether);
        else
            TestState.AddToBalance(senderRecipientAndMiner.Sender, 100.Ether, SpecProvider.GenesisSpec);

        if (!TestState.AccountExists(senderRecipientAndMiner.Recipient))
            TestState.CreateAccount(senderRecipientAndMiner.Recipient, 100.Ether);
        else
            TestState.AddToBalance(senderRecipientAndMiner.Recipient, 100.Ether, SpecProvider.GenesisSpec);

        if (code is not null)
        {
            TestState.InsertCode(senderRecipientAndMiner.Recipient, code, SpecProvider.GenesisSpec);
        }

        GetLogManager().GetClassLogger<VirtualMachineTestsBase>().Debug("Committing initial state");
        TestState.Commit(SpecProvider.GenesisSpec);
        GetLogManager().GetClassLogger<VirtualMachineTestsBase>().Debug("Committed initial state");
        GetLogManager().GetClassLogger<VirtualMachineTestsBase>().Debug("Committing initial tree");
        TestState.CommitTree(0);
        GetLogManager().GetClassLogger<VirtualMachineTestsBase>().Debug("Committed initial tree");

        transaction ??= Build.A.Transaction
            .WithGasLimit(gasLimit)
            .WithGasPrice(gasPrice)
            .WithValue(value)
            .WithBlobVersionedHashes(blobVersionedHashes)
            .WithNonce(TestState.GetNonce(senderRecipientAndMiner.Sender))
            .To(senderRecipientAndMiner.Recipient)
            .SignedAndResolved(_ethereumEcdsa, senderRecipientAndMiner.SenderKey, SignWithEip155)
            .TestObject;

        Block block = BuildBlock(activation, senderRecipientAndMiner, transaction, blockGasLimit, excessBlobGas, slotNumber);
        return (block, transaction);
    }

    /// <summary>
    /// deprecated. Please use activation instead of blockNumber.
    /// </summary>
    protected (Block block, Transaction transaction) PrepareTx(ulong blockNumber, ulong gasLimit, byte[] code,
        byte[] input, UInt256 value, SenderRecipientAndMiner? senderRecipientAndMiner = null, ulong gasPrice = 1) => PrepareTx((blockNumber, Timestamp), gasLimit, code, input, value, senderRecipientAndMiner);

    protected (Block block, Transaction transaction) PrepareTx(ForkActivation activation, ulong gasLimit, byte[]? code,
        byte[] input, UInt256 value, SenderRecipientAndMiner? senderRecipientAndMiner = null)
    {
        senderRecipientAndMiner ??= SenderRecipientAndMiner.Default;

        // checking if account exists - because creating new accounts overwrites already existing accounts,
        // thus overwriting storage roots - essentially clearing the storage slots
        // earlier it used to work - because the cache mapping address:storageTree was never cleared on account of
        // TestState.CommitTrees() not being called. But now the WorldState.CommitTrees which also calls TestState.CommitTrees, clearing the cache.
        if (!TestState.AccountExists(senderRecipientAndMiner.Sender))
            TestState.CreateAccount(senderRecipientAndMiner.Sender, 100.Ether);
        else
            TestState.AddToBalance(senderRecipientAndMiner.Sender, 100.Ether, SpecProvider.GenesisSpec);

        if (!TestState.AccountExists(senderRecipientAndMiner.Recipient))
            TestState.CreateAccount(senderRecipientAndMiner.Recipient, 100.Ether);
        else
            TestState.AddToBalance(senderRecipientAndMiner.Recipient, 100.Ether, SpecProvider.GenesisSpec);
        TestState.InsertCode(senderRecipientAndMiner.Recipient, code, SpecProvider.GenesisSpec);

        TestState.Commit(SpecProvider.GenesisSpec);

        Transaction transaction = Build.A.Transaction
            .WithGasLimit(gasLimit)
            .WithGasPrice(1UL)
            .WithNonce(TestState.GetNonce(senderRecipientAndMiner.Sender))
            .WithData(input)
            .WithValue(value)
            .To(senderRecipientAndMiner.Recipient)
            .SignedAndResolved(_ethereumEcdsa, senderRecipientAndMiner.SenderKey, SignWithEip155)
            .TestObject;

        Block block = BuildBlock(activation, senderRecipientAndMiner);
        return (block, transaction);
    }

    protected (Block block, Transaction transaction) PrepareInitTx(ForkActivation activation, ulong gasLimit, byte[] code,
        SenderRecipientAndMiner? senderRecipientAndMiner = null)
    {
        senderRecipientAndMiner ??= SenderRecipientAndMiner.Default;
        TestState.CreateAccount(senderRecipientAndMiner.Sender, 100.Ether);
        TestState.Commit(SpecProvider.GenesisSpec);

        Transaction transaction = Build.A.Transaction
            .WithTo(null)
            .WithGasLimit(gasLimit)
            .WithGasPrice(1UL)
            .WithCode(code)
            .SignedAndResolved(_ethereumEcdsa, senderRecipientAndMiner.SenderKey, SignWithEip155)
            .TestObject;

        Block block = BuildBlock(activation, senderRecipientAndMiner);
        return (block, transaction);
    }

    protected Block BuildBlock(ForkActivation activation, SenderRecipientAndMiner senderRecipientAndMiner) => BuildBlock(activation, senderRecipientAndMiner, null);

    protected virtual Block BuildBlock(ForkActivation activation, SenderRecipientAndMiner senderRecipientAndMiner,
        Transaction? tx, ulong blockGasLimit = DefaultBlockGasLimit, ulong excessBlobGas = 0, ulong slotNumber = 0)
    {
        senderRecipientAndMiner ??= SenderRecipientAndMiner.Default;
        return Build.A.Block.WithNumber(activation.BlockNumber)
            .WithTimestamp(activation.Timestamp ?? 0)
            .WithTransactions(tx is null ? [] : new[] { tx })
            .WithGasLimit(blockGasLimit)
            .WithBeneficiary(senderRecipientAndMiner.Miner)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithParentBeaconBlockRoot(TestItem.KeccakG)
            .WithExcessBlobGas(excessBlobGas)
            .WithSlotNumber(slotNumber)
            .TestObject;
    }

    protected void AssertGas(TestAllTracerWithOutput receipt, ulong gas) => Assert.That(receipt.GasSpent, Is.EqualTo(gas), "gas");

    protected void AssertStorage(UInt256 address, Address value) => AssertStorage(address, value.Bytes);

    protected void AssertStorage(UInt256 address, Hash256 value) => AssertStorage(address, value.Bytes);

    protected void AssertStorage(UInt256 address, ReadOnlySpan<byte> value)
    {
        TestState.Get(new StorageCell(Recipient, address), out UInt256 actual);
        Assert.That(actual.ToBigEndian(), Is.EqualTo(value.PadLeft(32)), "storage");
    }

    protected void AssertStorage(UInt256 address, BigInteger expectedValue)
    {
        TestState.Get(new StorageCell(Recipient, address), out UInt256 storageValue1);
        byte[] actualValue = storageValue1.ToMinimalBigEndian();
        byte[] expected = expectedValue < 0 ? expectedValue.ToBigEndianByteArray(32) : expectedValue.ToBigEndianByteArray();
        Assert.That(actualValue, Is.EqualTo(expected), "storage");
    }

    protected void AssertStorage(UInt256 address, UInt256 expectedValue)
    {
        byte[] bytes = ((BigInteger)expectedValue).ToBigEndianByteArray();

        TestState.Get(new StorageCell(Recipient, address), out UInt256 storageValue2);
        byte[] actualValue = storageValue2.ToMinimalBigEndian();
        Assert.That(actualValue, Is.EqualTo(bytes), "storage");
    }

    private static int _callIndex = -1;

    protected void AssertStorage(StorageCell storageCell, UInt256 expectedValue)
    {
        _callIndex++;
        if (!TestState.AccountExists(storageCell.Address))
        {
            Assert.That(new byte[] { 0 }, Is.EqualTo(expectedValue.ToBigEndian().WithoutLeadingZeros().ToArray()), $"storage {storageCell}, call {_callIndex}");
        }
        else
        {
            TestState.Get(storageCell, out UInt256 storageValue3);
            byte[] actualValue = storageValue3.ToMinimalBigEndian();
            Assert.That(actualValue, Is.EqualTo(expectedValue.ToBigEndian().WithoutLeadingZeros().ToArray()), $"storage {storageCell}, call {_callIndex}");
        }
    }

    /// <summary>Executes <paramref name="tx"/> with the production transaction processor, recording a block access list over <see cref="VirtualMachineTestsBase.TestState"/>.</summary>
    protected BlockAccessListAtIndex ExecuteRecordingBlockAccessList(Block block, Transaction tx, bool parallel)
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ISpecProvider>(SpecProvider)
            .Build();
        using ILifetimeScope scope = container.BeginLifetimeScope(builder => builder
            .AddSingleton<IWorldState>(TestState)
            .AddDecorator<IWorldState>((_, inner) => new TracedAccessWorldState(inner, parallel)));
        TracedAccessWorldState tracedState = (TracedAccessWorldState)scope.Resolve<IWorldState>();
        tracedState.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());

        scope.Resolve<ITransactionProcessor>().Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        return tracedState.GetGeneratingBlockAccessList()!;
    }

    protected void AssertCodeHash(Address address, Hash256 codeHash) => Assert.That(TestState.GetCodeHash(address), Is.EqualTo(codeHash), "code hash");
}
