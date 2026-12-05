// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using BenchmarkDotNet.Attributes;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;

namespace Nethermind.Evm.Benchmark;

/// <summary>A contract that calls a leaf contract, one that makes no call or create of its own, in a loop until out of gas.</summary>
[MemoryDiagnoser]
public class LeafCallBenchmarks
{
    private const ulong GasLimit = 10_000_000;

    private static readonly Address Caller = new("0x00000000000000000000000000000000000000c0");
    private static readonly Address Leaf = new("0x00000000000000000000000000000000000000c1");

    public enum LeafKind
    {
        /// <summary>Returns one word.</summary>
        Return,

        /// <summary>Reads a balance as an ERC-20 <c>balanceOf</c> does: hashes the calldata address into a slot and returns its value.</summary>
        BalanceOf,
    }

    [Params(Instruction.STATICCALL, Instruction.CALL)]
    public Instruction Call { get; set; }

    [Params(LeafKind.Return, LeafKind.BalanceOf)]
    public LeafKind Kind { get; set; }

    private readonly IReleaseSpec _spec = Osaka.Instance;
    private IWorldState _stateProvider = null!;
    private IDisposable _stateScope = null!;
    private EthereumVirtualMachine _virtualMachine = null!;
    private CodeInfo _callerCode = null!;
    private byte[] _input = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _stateProvider = TestWorldStateFactory.CreateForTest(logManager: NullLogManager.Instance);
        _stateScope = _stateProvider.BeginScope(IWorldState.PreGenesis);
        _stateProvider.CreateAccount(Caller, 1000.Ether);
        _stateProvider.CreateAccount(Leaf, UInt256.Zero);
        _stateProvider.InsertCode(Leaf, BuildLeafCode(Kind), _spec);
        _stateProvider.Commit(_spec);

        // balanceOf(address): selector then the address word.
        _input = new byte[36];
        Caller.Bytes.CopyTo(_input.AsSpan(16));

        _callerCode = new CodeInfo(BuildCallerCode(Call, _input.Length));
        _virtualMachine = new EthereumVirtualMachine(new TestBlockhashProvider(), MainnetSpecProvider.Instance, NullLogManager.Instance);
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit((long)GasLimit).TestObject;
        _virtualMachine.SetBlockExecutionContext(new BlockExecutionContext(header, _spec));
        _virtualMachine.SetTxExecutionContext(new TxExecutionContext(Caller, new EthereumCodeInfoRepository(_stateProvider), null, 0));
    }

    [GlobalCleanup]
    public void GlobalCleanup() => _stateScope.Dispose();

    [Benchmark]
    public void CallLeafUntilOutOfGas()
    {
        ExecutionEnvironment env = ExecutionEnvironment.Rent(
            codeInfo: _callerCode,
            executingAccount: Caller,
            caller: Caller,
            codeSource: Caller,
            callDepth: 0,
            value: UInt256.Zero,
            inputData: _input);
        using StackAccessTracker accessTracker = new();
        using VmState<EthereumGasPolicy> state = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(GasLimit), ExecutionType.TRANSACTION, env, in accessTracker, _stateProvider.TakeSnapshot());
        _virtualMachine.ExecuteTransaction<OffFlag>(state, _stateProvider, NullTxTracer.Instance);
        _stateProvider.Reset();
    }

    private static byte[] BuildLeafCode(LeafKind kind) => kind switch
    {
        LeafKind.Return => Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done,
        LeafKind.BalanceOf => Prepare.EvmCode
            .PushData(4).Op(Instruction.CALLDATALOAD).PushData(0).Op(Instruction.MSTORE)
            .PushData(0).PushData(32).Op(Instruction.MSTORE)
            .PushData(64).PushData(0).Op(Instruction.KECCAK256)
            .Op(Instruction.SLOAD).PushData(0).Op(Instruction.MSTORE)
            .RETURN(0, 32)
            .Done,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>Copies the frame's calldata to memory once, then calls the leaf with it until the gas runs out.</summary>
    private static byte[] BuildCallerCode(Instruction call, int inputLength)
    {
        Prepare code = Prepare.EvmCode
            .PushData(inputLength).PushData(0).PushData(0).Op(Instruction.CALLDATACOPY);
        int loop = code.Done.Length;
        code = code.Op(Instruction.JUMPDEST)
            .PushData(32).PushData(64).PushData(inputLength).PushData(0);
        if (call == Instruction.CALL) code = code.PushData(0);
        return code
            .PushData(Leaf).Op(Instruction.GAS).Op(call).Op(Instruction.POP)
            .PushData(loop).Op(Instruction.JUMP)
            .Done;
    }
}
