// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using BenchmarkDotNet.Attributes;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Specs.Forks;

namespace Nethermind.Evm.Benchmark;

[MemoryDiagnoser]
public class CreateInitCodeBenchmarks
{
    private const int CreatesPerTransaction = 32;
    private const int InitCodeLength = 512;
    private IContainer _container = null!;
    private ILifetimeScope _scope = null!;
    private IDisposable _stateScope = null!;
    private IWorldState _state = null!;
    private IVirtualMachine _vm = null!;
    private CodeInfo _factory = null!;

    [Params(0, EvmPooledMemory.InlineCapacity)]
    public int InitCodeOffset { get; set; }

    public enum CreateOutcome { Success, InsufficientBalance, NonceOverflow }

    [ParamsAllValues]
    public CreateOutcome Outcome { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _container = new ContainerBuilder().AddModule(new TestNethermindModule(Osaka.Instance)).Build();
        _scope = BlockProcessingBenchmarkSetup.BeginProcessingScope(_container, out _);
        _state = _scope.Resolve<IWorldState>();
        _stateScope = _state.BeginScope(IWorldState.PreGenesis);
        _state.CreateAccount(TestItem.AddressA, 1, Outcome == CreateOutcome.NonceOverflow ? ulong.MaxValue : 0);
        _state.Commit(Osaka.Instance);
        _vm = _scope.Resolve<IVirtualMachine>();
        BlockHeader header = Build.A.BlockHeader.TestObject;
        _vm.SetBlockExecutionContext(new BlockExecutionContext(header, Osaka.Instance));
        _vm.SetTxExecutionContext(new TxExecutionContext(TestItem.AddressA, _scope.Resolve<ICodeInfoRepository>(), null, 0));

        // The initcode returns one zero byte. Memory expansion supplies the rest of its 512-byte input.
        Prepare factory = Prepare.EvmCode.StoreDataInMemory(InitCodeOffset, [0x60, 0x01, 0x5f, 0xf3]).PushData(0);
        for (int i = 0; i < CreatesPerTransaction; i++)
        {
            factory.PushData(InitCodeLength).PushData(InitCodeOffset).PushData(Outcome == CreateOutcome.InsufficientBalance ? 2 : 0)
                .Op(Instruction.CREATE).Op(Instruction.ISZERO).Op(Instruction.ADD);
        }

        _factory = new CodeInfo(factory.DataOnStackToMemory(0).PushData(1).PushData(31).Op(Instruction.RETURN).Done);
    }

    [Benchmark(OperationsPerInvoke = CreatesPerTransaction)]
    public void Create()
    {
        Snapshot snapshot = _state.TakeSnapshot();
        using ExecutionEnvironment environment = ExecutionEnvironment.Rent(
            codeInfo: _factory, executingAccount: TestItem.AddressA, caller: TestItem.AddressA,
            codeSource: TestItem.AddressA, callDepth: 0, value: 0, inputData: default);
        using StackAccessTracker access = new();
        using VmState<EthereumGasPolicy> frame = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(5_000_000), ExecutionType.TRANSACTION, environment, access, snapshot);
        TransactionSubstate result = _vm.ExecuteTransaction<OffFlag>(frame, _state, NullTxTracer.Instance);
        int expectedFailures = Outcome == CreateOutcome.Success ? 0 : CreatesPerTransaction;
        if (result.Output.Length != 1 || result.Output.Span[0] != expectedFailures || result.ShouldRevert || result.IsError)
            throw new InvalidOperationException("Unexpected number of failed CREATEs.");
        _state.Restore(snapshot);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stateScope.Dispose();
        _scope.Dispose();
        _container.Dispose();
    }
}
