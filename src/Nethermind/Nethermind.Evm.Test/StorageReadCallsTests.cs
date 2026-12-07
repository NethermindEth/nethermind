// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.State;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>A registered storage-read function served without a frame answers, charges and changes state as its frame does.</summary>
public class StorageReadCallsTests : VirtualMachineTestsBase
{
    private const uint Selector = 0x1e2eaeaf;
    private StorageReadCallRegistry _storageReadCalls = null!;

    public enum InvalidRegistration
    {
        WrongCode,
        WrongSelector,
        WrongSpec,
        OverflowedBaseGas,
    }

    // Returns its own storage at the word after the selector. Its frame uses 21 gas besides the SLOAD: PUSH1 4 and
    // CALLDATALOAD (6), PUSH1 0 and MSTORE with a one-word expansion (9), and the two pushes before RETURN (6).
    private static readonly byte[] ReaderCode = Prepare.EvmCode
        .PushData(4)
        .Op(Instruction.CALLDATALOAD)
        .Op(Instruction.SLOAD)
        .DataOnStackToMemory(0)
        .Return(32, 0)
        .Done;

    private const ulong ReaderBaseGas = 21;

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.CancunBlockTimestamp;

    protected override StorageReadCallRegistry? CreateStorageReadCallRegistry() => _storageReadCalls = new();

    private void DeployReader(UInt256? value = null)
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, ReaderCode, Spec);
        if (value is { } storageValue)
            TestState.Set(new StorageCell(TestItem.AddressC, 7), storageValue);
        TestState.Commit(Spec);
    }

    [Test]
    public void Warm_static_leaf_that_calls_a_child_on_its_next_input_matches_the_framed_path([Values] bool nestedReverts)
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.CreateAccount(TestItem.AddressD, 1.Ether);
        byte[] nested = Prepare.EvmCode.PushData(42).Op(Instruction.PUSH0).Op(Instruction.MSTORE)
            .PushData(32).Op(Instruction.PUSH0).Op(nestedReverts ? Instruction.REVERT : Instruction.RETURN).Done;
        TestState.InsertCode(TestItem.AddressD, nested, Spec);
        // The first input reads slot zero; the second reaches JUMPDEST at offset 17 and makes a call.
        byte[] reader = [.. Bytes.FromHexString("6004356009146011575f545f5260205ff35b"),
            .. Prepare.EvmCode.PushData(32).Op(Instruction.PUSH0).Op(Instruction.PUSH0).Op(Instruction.PUSH0)
                .PushData(TestItem.AddressD).Op(Instruction.GAS).Op(Instruction.STATICCALL).Op(Instruction.POP).Return(32, 0).Done];
        TestState.InsertCode(TestItem.AddressC, reader, Spec);
        TestState.Set(new StorageCell(TestItem.AddressC, UInt256.Zero), (UInt256)7);
        TestState.Commit(Spec);
        byte[] code = ReadInto(ReadInto(Prepare.EvmCode, 7, 0x100), 9, 0x120).Return(64, 0x100).Done;
        OutputTracer framed = Execute(new OutputTracer(TraceMode.Actions), code);
        OutputTracer sampled = Execute(new OutputTracer(), code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sampled.Success, Is.True);
            Assert.That(sampled.Output, Is.EqualTo(framed.Output));
            Assert.That(sampled.GasSpent, Is.EqualTo(framed.GasSpent));
            Assert.That(new UInt256(sampled.Output.AsSpan(32, 32), isBigEndian: true), Is.EqualTo((UInt256)42));
        }
    }

    [Test]
    public void Registered_read_answers_and_charges_as_its_frame()
    {
        DeployReader(new UInt256(0x1234));

        // Reads slot 7 twice, cold then warm, and an unset slot once, returning the three words.
        byte[] code = ReadInto(ReadInto(ReadInto(Prepare.EvmCode, 7, 0x100), 7, 0x120), 9, 0x140)
            .Return(96, 0x100)
            .Done;

        OutputTracer framed = Execute(new OutputTracer(), code);
        _storageReadCalls.Register(new StorageReadCall(ValueKeccak.Compute(ReaderCode), Selector, ReaderBaseGas, Spec));
        OutputTracer served = Execute(new OutputTracer(), code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(framed.Success, Is.True);
            Assert.That(served.Success, Is.True);
            Assert.That(served.Output, Is.EqualTo(framed.Output));
            Assert.That(served.GasSpent, Is.EqualTo(framed.GasSpent));
            Assert.That(new UInt256(served.Output.AsSpan(0, 32), isBigEndian: true), Is.EqualTo(new UInt256(0x1234)));
        }
    }

    [Test]
    public void Registered_read_is_served_without_its_frame()
    {
        DeployReader();
        byte[] code = ReadInto(ReadInto(Prepare.EvmCode, 7, 0x100), 8, 0x120).Return(64, 0x100).Done;

        OutputTracer framed = Execute(new OutputTracer(), code);
        // A base gas one below the frame's: served, each of the two calls charges one gas less than its frame would.
        _storageReadCalls.Register(new StorageReadCall(ValueKeccak.Compute(ReaderCode), Selector, ReaderBaseGas - 1, Spec));
        OutputTracer served = Execute(new OutputTracer(), code);

        Assert.That(served.GasSpent, Is.EqualTo(framed.GasSpent - 2));
    }

    [Test]
    public void Invalid_registrations_run_their_frame(
        [Values(InvalidRegistration.WrongCode, InvalidRegistration.WrongSelector, InvalidRegistration.WrongSpec, InvalidRegistration.OverflowedBaseGas)]
        InvalidRegistration invalidRegistration)
    {
        DeployReader(new UInt256(0x1234));
        byte[] code = ReadInto(Prepare.EvmCode, 7, 0x100).Return(32, 0x100).Done;

        OutputTracer framed = Execute(new OutputTracer(), code);
        IReleaseSpec otherSpec = MainnetSpecProvider.Instance.GetSpec((MainnetSpecProvider.LondonBlockNumber, 0));
        StorageReadCall invalidCall = invalidRegistration switch
        {
            InvalidRegistration.WrongCode => new(ValueKeccak.Compute([0x00]), Selector, ReaderBaseGas - 1, Spec),
            InvalidRegistration.WrongSelector => new(ValueKeccak.Compute(ReaderCode), Selector + 1, ReaderBaseGas - 1, Spec),
            InvalidRegistration.WrongSpec => new(ValueKeccak.Compute(ReaderCode), Selector, ReaderBaseGas - 1, otherSpec),
            InvalidRegistration.OverflowedBaseGas => new(ValueKeccak.Compute(ReaderCode), Selector, ulong.MaxValue, Spec),
            _ => throw new ArgumentOutOfRangeException(nameof(invalidRegistration), invalidRegistration, null),
        };
        _storageReadCalls.Register(invalidCall);
        OutputTracer other = Execute(new OutputTracer(), code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(other.Output, Is.EqualTo(framed.Output));
            Assert.That(other.GasSpent, Is.EqualTo(framed.GasSpent));
        }
    }

    [TestCase(ReaderBaseGas + 2_099UL)]
    [TestCase(ReaderBaseGas + 2_100UL)]
    public void Registered_read_matches_its_frame_at_the_cold_gas_boundary(ulong callGas)
    {
        DeployReader(new UInt256(0x1234));
        byte[] code = ReadInto(Prepare.EvmCode, 7, 0x100, callGas: callGas, leaveResult: true)
            .PushData(0x140)
            .Op(Instruction.MSTORE)
            .Op(Instruction.RETURNDATASIZE)
            .MSTORE(0x120)
            .Return(96, 0x100)
            .Done;

        OutputTracer framed = Execute(new OutputTracer(), code);
        _storageReadCalls.Register(new StorageReadCall(ValueKeccak.Compute(ReaderCode), Selector, ReaderBaseGas, Spec));
        OutputTracer served = Execute(new OutputTracer(), code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(served.Success, Is.EqualTo(framed.Success));
            Assert.That(served.Output, Is.EqualTo(framed.Output));
            Assert.That(served.GasSpent, Is.EqualTo(framed.GasSpent));
            Assert.That(new UInt256(served.Output.AsSpan(0, 32), isBigEndian: true),
                Is.EqualTo(callGas >= ReaderBaseGas + 2_100 ? new UInt256(0x1234) : UInt256.Zero));
            Assert.That(new UInt256(served.Output.AsSpan(32, 32), isBigEndian: true),
                Is.EqualTo(callGas >= ReaderBaseGas + 2_100 ? new UInt256(32) : UInt256.Zero));
            Assert.That(new UInt256(served.Output.AsSpan(64, 32), isBigEndian: true),
                Is.EqualTo(callGas >= ReaderBaseGas + 2_100 ? UInt256.One : UInt256.Zero));
        }
    }

    [TestCase(0)]
    [TestCase(4)]
    public void Registered_read_matches_its_frame_for_a_short_output_window(int outputLength)
    {
        DeployReader(new UInt256(0x1234));
        byte[] initialOutput = new byte[32];
        Array.Fill(initialOutput, byte.MaxValue);
        byte[] code = ReadInto(Prepare.EvmCode, 7, 0x100, outputLength: outputLength, initialOutput: initialOutput)
            .Return(32, 0x100)
            .Done;

        OutputTracer framed = Execute(new OutputTracer(), code);
        _storageReadCalls.Register(new StorageReadCall(ValueKeccak.Compute(ReaderCode), Selector, ReaderBaseGas, Spec));
        OutputTracer served = Execute(new OutputTracer(), code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(served.Success, Is.True);
            Assert.That(served.Output, Is.EqualTo(framed.Output));
            Assert.That(served.GasSpent, Is.EqualTo(framed.GasSpent));
        }
    }

    [Test]
    public void Registered_read_preserves_return_data_after_caller_memory_is_overwritten()
    {
        DeployReader(new UInt256(0x1234));
        byte[] overwritten = new byte[64];
        Array.Fill(overwritten, byte.MaxValue);
        byte[] code = ReadInto(Prepare.EvmCode, 7, 0x100, outputLength: 4)
            .StoreDataInMemory(0, overwritten)
            .StoreDataInMemory(0x100, overwritten)
            .Op(Instruction.RETURNDATASIZE)
            .MSTORE(0x100)
            .RETURNDATACOPY(0x120, 0, 32)
            .Return(64, 0x100)
            .Done;

        OutputTracer framed = Execute(new OutputTracer(), code);
        _storageReadCalls.Register(new StorageReadCall(ValueKeccak.Compute(ReaderCode), Selector, ReaderBaseGas, Spec));
        OutputTracer served = Execute(new OutputTracer(), code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(served.Success, Is.True);
            Assert.That(served.Output, Is.EqualTo(framed.Output));
            Assert.That(served.GasSpent, Is.EqualTo(framed.GasSpent));
            Assert.That(new UInt256(served.Output.AsSpan(0, 32), isBigEndian: true), Is.EqualTo(new UInt256(32)));
            Assert.That(new UInt256(served.Output.AsSpan(32, 32), isBigEndian: true), Is.EqualTo(new UInt256(0x1234)));
        }
    }

    [TestCase(TraceMode.Actions)]
    [TestCase(TraceMode.Access)]
    [TestCase(TraceMode.OpLevelStorage)]
    [TestCase(TraceMode.Instructions)]
    public void Registered_read_runs_its_frame_when_traced(TraceMode traceMode)
    {
        DeployReader(new UInt256(0x1234));
        byte[] code = ReadInto(Prepare.EvmCode, 7, 0x100).Return(32, 0x100).Done;

        OutputTracer framed = Execute(new OutputTracer(traceMode), code);
        _storageReadCalls.Register(new StorageReadCall(ValueKeccak.Compute(ReaderCode), Selector, ReaderBaseGas - 1, Spec));
        OutputTracer registered = Execute(new OutputTracer(traceMode), code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registered.Output, Is.EqualTo(framed.Output));
            Assert.That(registered.GasSpent, Is.EqualTo(framed.GasSpent));
            Assert.That(registered.TraceEvents, Is.EqualTo(framed.TraceEvents));
        }
    }

    [Test]
    public void Registered_read_is_offered_to_an_attached_frame_runner()
    {
        DeployReader(new UInt256(0x1234));
        byte[] code = ReadInto(Prepare.EvmCode, 7, 0x100).Return(32, 0x100).Done;
        OutputTracer framed = Execute(new OutputTracer(), code);
        _storageReadCalls.Register(new StorageReadCall(ValueKeccak.Compute(ReaderCode), Selector, ReaderBaseGas, Spec));

        (Block block, Transaction transaction) = PrepareTx(Activation, 100_000, code);
        DecliningRunner runner = new();
        using EthereumVirtualMachine runnerMachine = new(
            new TestBlockhashProvider(SpecProvider), SpecProvider, GetLogManager(), runner, _storageReadCalls);
        EthereumTransactionProcessor processor = new(BlobBaseFeeCalculator.Instance, SpecProvider, TestState, runnerMachine, CodeInfoRepository, GetLogManager());
        OutputTracer withRunner = new();
        processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), withRunner);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withRunner.Output, Is.EqualTo(framed.Output));
            Assert.That(withRunner.GasSpent, Is.EqualTo(framed.GasSpent));
            Assert.That(runner.Offers, Is.GreaterThanOrEqualTo(3));
        }
    }

    [Test]
    public void Registrations_are_isolated_and_match_the_exact_release_spec_instance()
    {
        StorageReadCallRegistry otherRegistry = new();
        ValueHash256 codeHash = ValueKeccak.Compute(ReaderCode);
        IReleaseSpec otherSpec = MainnetSpecProvider.Instance.GetSpec((MainnetSpecProvider.LondonBlockNumber, 0));
        _storageReadCalls.Register(new StorageReadCall(codeHash, Selector, ReaderBaseGas, Spec));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StorageReadCallRegistry.TryGet(_storageReadCalls.GetCalls(codeHash, Spec), Selector, out _), Is.True);
            Assert.That(_storageReadCalls.GetCalls(codeHash, otherSpec).IsEmpty, Is.True);
            Assert.That(otherRegistry.GetCalls(codeHash, Spec).IsEmpty, Is.True);
        }
    }

    [Test]
    public void Calls_of_one_code_are_found_together_whatever_the_registration_order()
    {
        ValueHash256 codeHash = ValueKeccak.Compute(ReaderCode);
        StorageReadCall first = new(codeHash, Selector, ReaderBaseGas, Spec);
        StorageReadCall other = new(ValueKeccak.Compute([0x00]), Selector, ReaderBaseGas, Spec);
        StorageReadCall second = new(codeHash, Selector + 1, ReaderBaseGas, Spec);
        _storageReadCalls.Register(first);
        _storageReadCalls.Register(other);
        _storageReadCalls.Register(second);
        _storageReadCalls.Register(first with { BaseGas = 0 });

        Assert.That(_storageReadCalls.GetCalls(codeHash, Spec).ToArray(), Is.EqualTo(new[] { first, second }));
    }

    [Test]
    public void Explicit_registry_is_injected_only_into_its_DI_scope()
    {
        using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();
        IWorldStateScopeProvider worldStateScope = container.Resolve<IWorldStateManager>().GlobalWorldState;
        using ILifetimeScope firstScope = container.BeginLifetimeScope(builder => builder
            .AddSingleton<IWorldStateScopeProvider>(worldStateScope)
            .AddScoped<StorageReadCallRegistry>());
        using ILifetimeScope secondScope = container.BeginLifetimeScope(builder => builder
            .AddSingleton<IWorldStateScopeProvider>(worldStateScope));
        StorageReadCallRegistry first = firstScope.Resolve<StorageReadCallRegistry>();
        EthereumVirtualMachine firstMachine = (EthereumVirtualMachine)firstScope.Resolve<IVirtualMachine>();
        EthereumVirtualMachine secondMachine = (EthereumVirtualMachine)secondScope.Resolve<IVirtualMachine>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstMachine.StorageReadCalls, Is.SameAs(first));
            Assert.That(secondMachine.StorageReadCalls, Is.Null);
        }
    }

    /// <summary>STATICCALLs the reader with the selector and <paramref name="slot"/>, copying its output to <paramref name="outputOffset"/>.</summary>
    private static Prepare ReadInto(Prepare code, int slot, int outputOffset, int outputLength = 32,
        ulong callGas = 50_000, byte[]? initialOutput = null, bool leaveResult = false)
    {
        byte[] input = new byte[36];
        Bytes.FromHexString(Selector.ToString("x8")).CopyTo(input, 0);
        new UInt256((ulong)slot).ToBigEndian(input.AsSpan(4, 32));
        code = code.StoreDataInMemory(0, input);
        if (initialOutput is not null)
            code = code.StoreDataInMemory(outputOffset, initialOutput);
        Prepare call = code
            .PushData(outputLength)
            .PushData(outputOffset)
            .PushData(36)
            .PushData(0)
            .PushData(TestItem.AddressC)
            .PushData(callGas)
            .Op(Instruction.STATICCALL);
        return leaveResult ? call : call.Op(Instruction.POP);
    }

    public enum TraceMode
    {
        Actions,
        Access,
        OpLevelStorage,
        Instructions,
    }

    /// <summary>Captures receipt output and optionally one trace signal for the framed-path parity cases.</summary>
    private sealed class OutputTracer : TxTracer
    {
        public OutputTracer(TraceMode? traceMode = null)
        {
            switch (traceMode)
            {
                case TraceMode.Actions:
                    IsTracingActions = true;
                    break;
                case TraceMode.Access:
                    IsTracingAccess = true;
                    break;
                case TraceMode.OpLevelStorage:
                    IsTracingOpLevelStorage = true;
                    break;
                case TraceMode.Instructions:
                    IsTracingInstructions = true;
                    break;
            }
        }

        public override bool IsTracingReceipt => true;
        public bool Success { get; private set; }
        public byte[] Output { get; private set; } = [];
        public ulong GasSpent { get; private set; }
        public int TraceEvents { get; private set; }

        public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input,
            ExecutionType callType, bool isPrecompileCall = false) => TraceEvents++;

        public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env) => TraceEvents++;

        public override void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value) => TraceEvents++;

        public override void ReportAccess(System.Collections.Generic.IEnumerable<Address> accessedAddresses,
            System.Collections.Generic.IEnumerable<StorageCell> accessedStorageCells) => TraceEvents++;

        public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
        {
            Success = true;
            Output = output;
            GasSpent = gasSpent.SpentGas;
        }

        public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
        {
            Output = output ?? [];
            GasSpent = gasSpent.SpentGas;
        }
    }
}
