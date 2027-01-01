// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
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
using NUnit.Framework;
using Operation = Nethermind.Evm.CodeAnalysis.BasicBlockProgram.Operation;

namespace Nethermind.Evm.Test;

/// <summary>The frame code runner contract: when frames are offered, and that a runner's hand-back leaves the interpreter's exact state.</summary>
[TestFixture]
[Parallelizable(ParallelScope.Self)]
public partial class FrameCodeRunnerTests : VirtualMachineTestsBase
{
    private readonly SwitchingRunner _runner = new();

    /// <summary>A machine constructed without a runner, for the baselines that must match master's behaviour.</summary>
    private EthereumVirtualMachine _bare = null!;

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.OsakaBlockTimestamp;
    protected override FrameCodeRunner<EthereumGasPolicy> CreateFrameCodeRunner() => _runner;

    public override void Setup()
    {
        _runner.Inner = null;
        base.Setup();
        _bare = new EthereumVirtualMachine(new TestBlockhashProvider(SpecProvider), SpecProvider, LimboLogs.Instance);
    }

    public override void TearDown()
    {
        _bare?.Dispose();
        base.TearDown();
    }

    /// <summary>Results and receipts without instruction tracing; optionally cancelable, counting the machine's polls.</summary>
    private sealed class UntracedTracer(bool cancelable = false, int cancelAtPoll = int.MaxValue,
        bool traceActions = false, bool traceStorage = false) : TestAllTracerWithOutput, ITxTracer
    {
        public int PollCount { get; private set; }

        public override bool IsTracingActions => traceActions;
        public override bool IsTracingInstructions => false;
        public override bool IsTracingStack => false;
        public override bool IsTracingMemory => false;
        public override bool IsTracingOpLevelStorage => traceStorage;
        public int StorageLoads { get; private set; }
        public override void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value) => StorageLoads++;

        bool ITxTracer.IsCancelable => cancelable;
        bool ITxTracer.IsCancelled => ++PollCount >= cancelAtPoll;
    }

    private readonly record struct Outcome(EvmExceptionType Exception, bool Revert, ulong GasLeft, string Output, int OpCodes, int Polls);

    /// <summary>Runs <paramref name="code"/> as a top-level frame on the fixture's machine and undoes its state changes.</summary>
    private Outcome Run(byte[] code, bool cancelable = false, ulong gas = 1_000_000, byte[]? input = null, bool bare = false) =>
        Run(code, new UntracedTracer(cancelable), gas, input, bare);

    /// <summary>Runs <paramref name="code"/> on a tracer that cancels at its <paramref name="cancelAtPoll"/>th poll, returning the polls taken.</summary>
    private int RunCancelled(byte[] code, int cancelAtPoll, bool bare = false)
    {
        UntracedTracer tracer = new(cancelable: true, cancelAtPoll);
        Assert.Throws<OperationCanceledException>(() => Run(code, tracer, 200_000, null, bare));
        return tracer.PollCount;
    }

    private Outcome Run(byte[] code, UntracedTracer tracer, ulong gas, byte[]? input, bool bare) =>
        Run(new CodeInfo(code), Spec, tracer, gas, input, bare);

    private Outcome Run(CodeInfo code, IReleaseSpec spec, UntracedTracer tracer, ulong gas = 1_000_000, byte[]? input = null,
        bool bare = false, FrameTxContext? frameContext = null) =>
        RunOn(bare ? _bare : Machine, code, spec, tracer, gas, input, frameContext);

    private Outcome RunOn(EthereumVirtualMachine machine, CodeInfo code, IReleaseSpec spec, UntracedTracer tracer, ulong gas,
        byte[]? input, FrameTxContext? frameContext)
    {
        if (!TestState.AccountExists(Recipient)) TestState.CreateAccount(Recipient, UInt256.Zero);
        using ExecutionEnvironment environment = ExecutionEnvironment.Rent(code, Recipient, Sender, Recipient, 0, UInt256.Zero, input ?? ReadOnlyMemory<byte>.Empty);
        using StackAccessTracker accessTracker = new();
        Snapshot snapshot = TestState.TakeSnapshot();
        using VmState<EthereumGasPolicy> state = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(gas), ExecutionType.TRANSACTION, environment, in accessTracker, in snapshot);
        machine.SetBlockExecutionContext(new BlockExecutionContext(Build.A.BlockHeader.WithNumber(BlockNumber).WithTimestamp(Timestamp).TestObject, spec));
        machine.SetTxExecutionContext(new TxExecutionContext(frameContext?.Sender ?? Sender, CodeInfoRepository, null, UInt256.Zero, frameContext));
        try
        {
            TransactionSubstate result = machine.ExecuteTransaction<OffFlag>(state, TestState, tracer);
            return new(result.EvmExceptionType, result.ShouldRevert, state.Gas.Value, result.Output.ToArray().ToHexString(), machine.OpCodeCount, tracer.PollCount);
        }
        finally
        {
            TestState.Restore(snapshot);
        }
    }

    [Test]
    public void Suppressing_Amsterdam_logs_preserves_frame_and_empty_code_value_transfers([Values] bool suppressLogs)
    {
        Address child = TestItem.AddressC;
        TestState.CreateAccount(child, UInt256.One);
        if (!TestState.AccountExists(Recipient)) TestState.CreateAccount(Recipient, UInt256.Zero);
        CodeInfo code = new(Prepare.EvmCode.CALL(50_000, child, 1, 0, 0, 0, 0).STOP().Done);
        using ExecutionEnvironment environment = ExecutionEnvironment.Rent(code, Recipient, Sender, Recipient, 0, 2, ReadOnlyMemory<byte>.Empty);
        using StackAccessTracker accessTracker = new();
        Snapshot snapshot = TestState.TakeSnapshot();
        using VmState<EthereumGasPolicy> state = VmState<EthereumGasPolicy>.RentTopLevel(
            EthereumGasPolicy.FromULong(100_000), ExecutionType.TRANSACTION, environment, in accessTracker, in snapshot);
        Machine.SetBlockExecutionContext(new BlockExecutionContext(Build.A.BlockHeader.TestObject, Amsterdam.Instance));
        Machine.SetTxExecutionContext(new TxExecutionContext(Sender, CodeInfoRepository, null, UInt256.Zero) { SuppressLogs = suppressLogs });

        TransactionSubstate result = Machine.ExecuteTransaction<OffFlag>(state, TestState, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.EvmExceptionType, Is.EqualTo(EvmExceptionType.None));
            Assert.That(TestState.GetBalance(child), Is.EqualTo((UInt256)2));
            Assert.That(result.Logs?.Count ?? 0, Is.EqualTo(suppressLogs ? 0 : 2));
        }
    }

    private const string CalleeCode = "60006000f3"; // PUSH1 0 PUSH1 0 RETURN

    /// <summary>Five zero PUSHes, PUSH20 callee, PUSH3 50000, CALL, STOP: the frame resumes at the STOP, offset 36.</summary>
    private static byte[] CallerCode(Address callee) =>
        Bytes.FromHexString("6000600060006000600073" + callee.ToString(false, false) + "62" + "00c350" + "f1" + "00");

    private Address DeployCallee()
    {
        Address callee = TestItem.AddressC;
        TestState.CreateAccount(callee, UInt256.Zero);
        TestState.InsertCode(callee, Bytes.FromHexString(CalleeCode), SpecProvider.GenesisSpec);
        return callee;
    }

    [Test]
    public void Offers_each_untraced_frame_on_entry_and_on_resume_after_a_call()
    {
        CountingRunner counting = new();
        _runner.Inner = counting;
        byte[] code = CallerCode(DeployCallee());

        Outcome outcome = Run(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.None), "precondition: the call succeeds");
            Assert.That(counting.Offers.Select(static o => o.ProgramCounter), Is.EqualTo(new nint[] { 0, 0, code.Length - 1 }),
                "the caller's entry, the callee's entry, and the caller's resume after CALL");
            Assert.That(counting.Offers.Select(static o => o.Flags), Is.All.EqualTo(FrameRunFlags.None), "a run without a cancelable tracer");
        }
    }

    [Test]
    public void Reports_the_opcodes_the_interpreter_ran_after_declining()
    {
        CountingRunner counting = new();
        _runner.Inner = counting;

        Outcome outcome = Run(CallerCode(DeployCallee()));

        Assert.That(counting.Interpreted, Is.EqualTo(outcome.OpCodes), "every opcode ran on the interpreter after an offer");
    }

    [Test]
    public void Offers_cancelable_runs_with_the_cancelable_flag()
    {
        CountingRunner counting = new();
        _runner.Inner = counting;

        Run(CallerCode(DeployCallee()), cancelable: true);

        Assert.That(counting.Offers.Select(static o => o.Flags), Is.All.EqualTo(FrameRunFlags.Cancelable));
    }

    [Test]
    public void Offers_nothing_under_instruction_tracing()
    {
        CountingRunner counting = new();
        _runner.Inner = counting;

        Execute(new TestAllTracerWithOutput(), CallerCode(DeployCallee()));

        Assert.That(counting.Offers, Is.Empty, "an instruction tracer must see every opcode run on the interpreter");
    }

    /// <summary>Reads the frame through the public accessors on every offer, adds opcodes, and declines.</summary>
    private sealed class AccessorRunner(int addedOpCodes) : FrameCodeRunner<EthereumGasPolicy>
    {
        public readonly List<(nint ProgramCounter, nint Head, byte[] BottomWord, byte[] Input, long Request)> Seen = [];

        protected internal override EvmExceptionType Run(VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
            scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas, ref nint programCounter, ref int opCodesSincePoll, FrameRunFlags flags)
        {
            byte[] bottom = stack.Head > 0
                ? MemoryMarshal.CreateReadOnlySpan(ref stack.StackBase, EvmStack.WordSize).ToArray()
                : [];
            byte[] input = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.AsRef(in stack.InputDataStart), (int)stack.InputDataSize).ToArray();
            Seen.Add((programCounter, stack.Head, bottom, input, RequestId));
            vm.AddOpCodes(addedOpCodes);
            return Declined;
        }
    }

    [Test]
    public void A_runner_reads_the_stack_and_input_and_adds_opcodes_through_the_public_accessors()
    {
        byte[] code = CallerCode(DeployCallee());
        byte[] input = [1, 2, 3];
        Outcome interpreted = Run(code, input: input, bare: true);
        AccessorRunner accessor = new(addedOpCodes: 5);
        _runner.Inner = accessor;
        long request = ExternalRequest.NewId();

        Outcome outcome;
        using (ExternalRequest.Enter(request))
            outcome = Run(code, input: input);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameCodeRunner<EthereumGasPolicy>.ContractVersion, Is.EqualTo(2));
            Assert.That(accessor.Seen.Select(static seen => seen.Request), Is.All.EqualTo(request), "every frame of the request reads its id");
            Assert.That(accessor.Seen.Count, Is.EqualTo(3), "the caller's entry, the callee's entry, and the caller's resume");
            Assert.That(accessor.Seen[0].Input, Is.EqualTo(input), "the top-level frame's input is the call data");
            Assert.That(accessor.Seen[1].Input, Is.Empty, "the callee was called with no input");
            Assert.That(accessor.Seen[2].ProgramCounter, Is.EqualTo((nint)(code.Length - 1)));
            Assert.That(accessor.Seen[2].Head, Is.EqualTo((nint)1), "CALL leaves its success flag alone on the stack");
            Assert.That(accessor.Seen[2].BottomWord[0], Is.EqualTo(1), "the success flag is the bottom word, least significant byte first");
            Assert.That(outcome.OpCodes, Is.EqualTo(interpreted.OpCodes + 3 * 5), "each offer added its opcodes");
        }
    }

    private static readonly string[] Programs =
    [
        // Straight-line arithmetic and stack work, then MSTORE and RETURN of the word.
        "6002600301600402800390600a0a5f52602060" + "00f3",
        // A counting loop: 200 rounds of decrement and branch, then STOP.
        "60c8" + "5b" + "600190038060025700",
        // ADD on an empty stack: the interpreter's underflow.
        "01",
        // Ten DUPs past an empty stack after PUSHes: underflow mid-sequence.
        "600160026003" + "88",
        // KECCAK256 over memory, then the hash returned.
        "6020600020" + "5f526020" + "5ff3",
        "608060405260605ff3", // Set the free memory pointer and return all three words.
        "602a60806040525f5260605ff3", // Hand back at the same prefix with a live stack word.
        "602a6080604052348015610011575f80fd5b505f5260605ff3", // Nonpayable guard preserves the live word.
        // REVERT with data.
        "602a5f526020" + "5ffd",
    ];

    [Test]
    public void A_stepping_runner_hands_back_exactly([ValueSource(nameof(Programs))] string program, [Values(1, 3, 17)] int steps)
    {
        byte[] code = Bytes.FromHexString(program);
        Outcome interpreted = Run(code, bare: true);
        CheckedSteppingRunner stepping = new(steps);
        _runner.Inner = stepping;

        Outcome stepped = Run(code);

        Assert.That(stepped, Is.EqualTo(interpreted), "a runner that ran opcodes and handed back must leave the interpreter's state");
    }

    private static BasicBlockProgram PublishedProgram(CodeInfo code) => code.FrameCodeRunnerState as BasicBlockProgram
        ?? throw new AssertionException("Expected a published basic block program.");

    [Test]
    public Task Basic_blocks_resolve_fused_handlers_in_the_live_table() =>
        PrecodeStubResolverTests.RunInFreshProcess<FrameCodeRunnerTests>(nameof(ResolveBlockHandlers));

    internal unsafe void ResolveBlockHandlers()
    {
        PrecodeStubResolverTests.AssumeOptimizedLiveResolution();
        // PUSH1 3, PUSH1 4, ADD, PUSH2 9, JUMP to the store and return.
        CodeInfo code = new(Bytes.FromHexString("6003600401610009565b5f5260205ff3"));
        Outcome expected = Run(code, Spec, new(), bare: true);
        _runner.Inner = new BasicBlockRunner(0);
        // Create the private table without running the PUSH1 pair so its slot still holds the stub.
        Run([0x60, 1, 0]);
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object table = typeof(VirtualMachine<EthereumGasPolicy>).GetField("_cachedOpcodeTable", Flags)?.GetValue(Machine)
            ?? throw new AssertionException("Expected the current opcode table.");
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[] handlers =
            table.GetType().GetField("_blocks", Flags)?.GetValue(table)
            as delegate*<ref EvmStack, ref EthereumGasPolicy, ref VirtualMachine<EthereumGasPolicy>.DispatchState, nint, nint, EvmExceptionType>[]
            ?? throw new AssertionException("Expected the untraced basic block handlers.");
        byte slot = BasicBlockProgram.Slot(Operation.PushPush);
        nint raw = (nint)handlers[slot];
        Assert.That(Run(code, Spec, new()), Is.EqualTo(expected));
        BasicBlockProgram program = PublishedProgram(code);

        // MethodLoadVerbose arrives asynchronously. Each frame refreshes the same shared table.
        bool Resolved()
        {
            Run(code, Spec, new());
            nint entry = (nint)handlers[slot];
            return entry != raw && PrecodeStubResolver.IsVerifiedFinalTier(entry);
        }

        Assert.That(Resolved, Is.True.After(5000, 10));
        using (Assert.EnterMultipleScope())
        {
            Assert.That((nint)handlers[slot], Is.EqualTo(PrecodeStubResolver.ResolveEntry(raw)));
            Assert.That(program.Dispatch[0], Is.EqualTo(slot));
            Assert.That(program.Dispatch[5], Is.EqualTo(BasicBlockProgram.Slot(Operation.Push2Jump)));
            Assert.That(Run(code, Spec, new()), Is.EqualTo(expected));
        }
    }

    [Test]
    public void Basic_blocks_activate_after_2048_opcodes_or_the_code_length_and_reuse_the_program(
        [Values] bool prewarming, [Values(2048, 4096)] int threshold)
    {
        // The longer contract ends with an unreachable STOP so it runs one fewer opcode than its length.
        string tail = threshold == 2048 ? "00" : "0000";
        CodeInfo code = new(Bytes.FromHexString(string.Concat(Enumerable.Repeat("5f50", threshold / 2 - 1)) + tail));
        ValueHash256 hash = ValueKeccak.Compute(code.CodeSpan);
        BlockCodeCache cache = new(prewarming ? new StaticCodeCache(maxCapacity: 64) : NoopCodeCache.Instance);
        cache.Set(in hash, code);
        long charge = cache.Bytes;
        BlockRunnerProbe probe = new(prewarming ? BasicBlockRunner.ForBlockProcessing(prewarming: true) : new BasicBlockRunner());
        _runner.Inner = probe;

        Outcome first = Run(code, Spec, new());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.OpCodes, Is.EqualTo(threshold - 1));
            Assert.That(probe.Result, Is.EqualTo(FrameCodeRunner<EthereumGasPolicy>.DeclinedReportingOpcodes));

            // The first PUSH0 runs out of gas, contributing exactly one more interpreted opcode.
            Assert.That(Run(code, Spec, new(), gas: 1).OpCodes, Is.EqualTo(1));
            Assert.That(probe.Result, Is.EqualTo(FrameCodeRunner<EthereumGasPolicy>.DeclinedReportingOpcodes));
            object? prepared = code.FrameCodeRunnerState;
            Assert.That(prepared is BasicBlockProgram, Is.EqualTo(prewarming));
            if (prewarming)
            {
                probe = new(BasicBlockRunner.ForBlockProcessing(prewarming: false));
                _runner.Inner = probe;
            }

            Assert.That(Run(code, Spec, new()), Is.EqualTo(first));
            Assert.That(probe.Result, Is.EqualTo(EvmExceptionType.Stop));
            BasicBlockProgram program = PublishedProgram(code);
            int length = code.CodeLength;
            Assert.That(charge, Is.EqualTo(length + (length >> 3) + BlockCodeCache.EntryOverheadBytes + program.Dispatch.Length));
            Assert.That(cache.Bytes, Is.EqualTo(charge));
            if (prewarming) Assert.That(program, Is.SameAs(prepared));
            Assert.That(Run(code, Spec, new()), Is.EqualTo(first));
            Assert.That(code.FrameCodeRunnerState, Is.SameAs(program));
        }
    }

    [Test]
    public void Block_workers_do_not_prepare_uncached_code([Values] bool prewarming)
    {
        CodeInfo code = new(Bytes.FromHexString(string.Concat(Enumerable.Repeat("5f50", 1024))));
        _runner.Inner = BasicBlockRunner.ForBlockProcessing(prewarming);

        Outcome expected = Run(code, Spec, new(), bare: true);
        Outcome actual = Run(code, Spec, new());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(code.FrameCodeRunnerState, Is.Null);
        }
    }

    [Test]
    public void A_warm_jump_uses_the_current_forks_call_destinations([Values] bool cancelable)
    {
        // Attach the runner directly so a warm map can bypass BasicBlockRunner.Run.
        using EthereumVirtualMachine machine = new(new TestBlockhashProvider(SpecProvider), SpecProvider, LimboLogs.Instance, new BasicBlockRunner(0));
        byte[] bytes = [(byte)Instruction.PUSH2, 0, 4, (byte)Instruction.JUMP, (byte)Instruction.CALLDEST, (byte)Instruction.STOP];
        CodeInfo code = new(bytes);
        Osaka subroutines = new() { IsEip7979Enabled = true };
        Outcome ExecuteOn(IReleaseSpec spec) => RunOn(machine, code, spec, new(cancelable), 100, null, null);

        Outcome disabled = ExecuteOn(Spec);
        BasicBlockProgram program = PublishedProgram(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(disabled.Exception, Is.EqualTo(EvmExceptionType.InvalidJumpDestination));
            Assert.That(program.Dispatch, Is.Not.Empty);
            Assert.That(ExecuteOn(Spec), Is.EqualTo(disabled));
            Outcome enabled = ExecuteOn(subroutines);
            Assert.That(enabled.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(enabled, Is.EqualTo(Run(code, subroutines, new(cancelable), gas: 100, bare: true)));
            Assert.That(code.FrameCodeRunnerState, Is.SameAs(program));
            Assert.That(ExecuteOn(Spec), Is.EqualTo(disabled));
        }
    }

    [Test]
    public void Basic_blocks_respect_the_current_fork_on_cached_code()
    {
        CodeInfo code = new(Bytes.FromHexString("5f5f0100")); // PUSH0 PUSH0 ADD STOP
        BlockRunnerProbe probe = new();
        _runner.Inner = probe;
        Outcome osaka = Run(code, Spec, new());
        object? program = code.FrameCodeRunnerState;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program, Is.TypeOf<BasicBlockProgram>());
            Assert.That(Run(code, new Osaka { IsEip7979Enabled = true }, new()), Is.EqualTo(osaka));
            Assert.That(probe.Result, Is.EqualTo(FrameCodeRunner<EthereumGasPolicy>.Declined));
            Assert.That(code.FrameCodeRunnerState, Is.SameAs(program));
            Assert.That(Run(code, Paris.Instance, new()).Exception, Is.EqualTo(EvmExceptionType.BadInstruction));
            Assert.That(Run(code, Spec, new()), Is.EqualTo(osaka));
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Only_block_workers_replace_the_dispatch_map_immediately_when_the_fork_changes(bool blockWorker, bool prewarming)
    {
        CodeInfo code = new(Bytes.FromHexString("5f5f0100")); // PUSH0 PUSH0 ADD STOP
        code.StampCodeHash(ValueKeccak.Compute(code.CodeSpan));
        Outcome expected = Run(code, Spec, new(), bare: true);
        _runner.Inner = new BlockRunnerProbe();
        Assert.That(Run(code, Paris.Instance, new()).Exception, Is.EqualTo(EvmExceptionType.BadInstruction));
        BasicBlockProgram previous = PublishedProgram(code);
        BlockRunnerProbe probe = new(blockWorker ? BasicBlockRunner.ForBlockProcessing(prewarming) : new BasicBlockRunner(5));
        _runner.Inner = probe;

        using (Assert.EnterMultipleScope())
        {
            if (!blockWorker)
            {
                // Four interpreted instructions and one faulting PUSH0 reach the five-opcode threshold.
                Assert.That(Run(code, Spec, new()), Is.EqualTo(expected));
                Assert.That(probe.Result, Is.EqualTo(FrameCodeRunner<EthereumGasPolicy>.DeclinedReportingOpcodes));
                Assert.That(Run(code, Spec, new(), gas: 1).OpCodes, Is.EqualTo(1));
                Assert.That(code.FrameCodeRunnerState, Is.SameAs(previous));
            }

            Assert.That(Run(code, Spec, new()), Is.EqualTo(expected));
            Assert.That(probe.Result, Is.EqualTo(EvmExceptionType.Stop));
            Assert.That(PublishedProgram(code), Is.Not.SameAs(previous));
            Assert.That(PublishedProgram(code).BodySetId, Is.EqualTo(VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Spec).Id));
        }
    }

    [Test]
    public void Historical_calls_preserve_the_block_processing_map([Values] bool prewarming)
    {
        CodeInfo code = new(Bytes.FromHexString("5f5f0100")); // PUSH0 is invalid on Paris.
        code.StampCodeHash(ValueKeccak.Compute(code.CodeSpan));
        Outcome current = Run(code, Spec, new(), bare: true);
        Outcome historical = Run(code, Paris.Instance, new(), bare: true);
        BasicBlockRunner worker = BasicBlockRunner.ForBlockProcessing(prewarming);
        worker.ReportInterpreted(code, 2048, VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Spec));
        _runner.Inner = new BlockRunnerProbe(worker);
        Assert.That(Run(code, Spec, new()), Is.EqualTo(current));
        BasicBlockProgram head = PublishedProgram(code);

        BasicBlockRunner rpc = new(4);
        BlockRunnerProbe historicalProbe = new(rpc);
        _runner.Inner = historicalProbe;
        // A historical call that started before the worker published its map can report late.
        rpc.ReportInterpreted(code, 3, VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Paris.Instance));
        using IDisposable assertions = Assert.EnterMultipleScope();
        // One faulting PUSH0 reaches the four-opcode threshold on Paris.
        Assert.That(Run(code, Paris.Instance, new()), Is.EqualTo(historical));
        Assert.That(historicalProbe.Result, Is.EqualTo(FrameCodeRunner<EthereumGasPolicy>.DeclinedReportingOpcodes));
        Assert.That(code.FrameCodeRunnerState, Is.SameAs(head));

        Assert.That(Run(code, Paris.Instance, new()), Is.EqualTo(historical));
        Assert.That(historicalProbe.Result, Is.EqualTo(EvmExceptionType.BadInstruction));
        Assert.That(code.FrameCodeRunnerState, Is.SameAs(head));

        _runner.Inner = new BlockRunnerProbe(worker);
        Assert.That(Run(code, Spec, new()), Is.EqualTo(current));
        Assert.That(code.FrameCodeRunnerState, Is.SameAs(head));
        Assert.That(Run(code, Paris.Instance, new()), Is.EqualTo(historical));
        Assert.That(PublishedProgram(code).BodySetId, Is.EqualTo(VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Paris.Instance).Id));
    }

    [Test]
    public void Basic_blocks_leave_another_runners_code_state_untouched()
    {
        CodeInfo code = new(Bytes.FromHexString("5f5f0100"));
        CodeStateRunner owner = new();
        _runner.Inner = owner;
        Outcome original = Run(code, Spec, new());
        BlockRunnerProbe probe = new();
        _runner.Inner = probe;

        Outcome actual = Run(code, Spec, new());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(original));
            Assert.That(probe.Result, Is.EqualTo(FrameCodeRunner<EthereumGasPolicy>.Declined));
            Assert.That(code.FrameCodeRunnerState, Is.SameAs(owner.Seen.Single().Kept));
        }
    }

    private sealed class BlockRunnerProbe(BasicBlockRunner runner) : FrameCodeRunner<EthereumGasPolicy>
    {
        public BlockRunnerProbe() : this(new BasicBlockRunner(0)) { }
        internal override void ReportInterpreted(CodeInfo codeInfo, int opCodes, OpcodeBodySet bodies) =>
            runner.ReportInterpreted(codeInfo, opCodes, bodies);
        public EvmExceptionType Result { get; private set; }
        public (nint Pc, nint Head) Exit { get; private set; }

        protected internal override EvmExceptionType Run(VirtualMachine<EthereumGasPolicy> vm, CodeInfo codeInfo, OpcodeBodySet bodies,
            scoped ref EvmStack stack, scoped ref EthereumGasPolicy gas, ref nint programCounter, ref int opCodesSincePoll, FrameRunFlags flags)
        {
            Result = runner.Run(vm, codeInfo, bodies, ref stack, ref gas, ref programCounter, ref opCodesSincePoll, flags);
            Exit = (programCounter, stack.Head);
            return Result;
        }
    }

    [Test]
    public void Basic_blocks_finish_eligible_frames_and_decline_action_tracing([Values] bool traceActions)
    {
        byte[] code = Bytes.FromHexString("600260030100"); // PUSH1 2 PUSH1 3 ADD STOP
        BlockRunnerProbe probe = new();
        _runner.Inner = probe;
        Outcome interpreted = Run(code, new UntracedTracer(traceActions: traceActions), 9, null, bare: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Run(code, new UntracedTracer(traceActions: traceActions), 9, null, bare: false), Is.EqualTo(interpreted));
            Assert.That(probe.Result, Is.EqualTo(traceActions ? FrameCodeRunner<EthereumGasPolicy>.Declined : EvmExceptionType.Stop));
        }
    }

    [Test]
    public void Basic_blocks_run_the_active_approve_handler(
        [Values] bool cancelable, [Values(FrameFlags.None, FrameFlags.ApproveExecution)] FrameFlags flags)
    {
        // DUP1 CALLDATALOAD reads zero from empty input. APPROVE returns 64 bytes, expanding memory by one word.
        CodeInfo code = new(Bytes.FromHexString("602a5f52600260408035aafe"));
        TxFrame frame = new(FrameMode.Verify, flags, Recipient, 1_000_000, UInt256.Zero, ReadOnlyMemory<byte>.Empty);
        FrameTxContext Context() => new(Recipient, 0, [frame], new Transaction(), null, UInt256.Zero, UInt256.Zero, UInt256.Zero);
        byte marker = BasicBlockProgram.IsPrivate((byte)Instruction.APPROVE)
            ? BasicBlockProgram.Slot(Operation.Decode) : (byte)Instruction.APPROVE;
        _runner.Inner = new BasicBlockRunner(0);

        foreach (bool enabled in new[] { false, true, false })
        {
            Osaka spec = new() { IsEip8141Enabled = enabled };
            OpcodeBodySet bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(spec);
            Assert.That(VirtualMachine<EthereumGasPolicy>.IsApproveOpcode(bodies[Instruction.APPROVE]), Is.EqualTo(enabled));
            foreach (ulong gas in new[] { 25UL, 26UL })
            {
                FrameTxContext context = Context();
                Outcome expected = Run(code, spec, new(cancelable), gas, bare: true, frameContext: Context());
                Outcome actual = Run(code, spec, new(cancelable), gas, frameContext: context);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(actual, Is.EqualTo(expected));
                    Assert.That(context.SenderApproved, Is.EqualTo(enabled && gas == 26 && flags == FrameFlags.ApproveExecution));
                    BasicBlockProgram program = PublishedProgram(code);
                    Assert.That(program.BodySetId, Is.EqualTo(bodies.Id));
                    Assert.That(program.Dispatch[8], Is.EqualTo(BasicBlockProgram.Slot(Operation.DupLoad)));
                    Assert.That(program.Dispatch[10], Is.EqualTo(marker));
                    if (!enabled || gas < 26)
                        Assert.That(actual.Exception, Is.EqualTo(enabled ? EvmExceptionType.OutOfGas : EvmExceptionType.BadInstruction));
                    else
                        Assert.That(actual.Revert, Is.EqualTo(flags == FrameFlags.None));
                }
            }
        }
    }

    [Test]
    public void Basic_blocks_fold_low_bit_masks([Values(64, 160)] int width, [Values] bool consume)
    {
        string mask = $"6001600160{width:x2}1b03";
        string expression = consume ? "602a19" + mask + "16" : mask; // NOT 42 has bits on both sides of the mask.
        CodeInfo code = new(Bytes.FromHexString(expression + "5f5260205ff3"));
        ulong gas = consume ? 37UL : 28UL;
        Outcome interpreted = Run(code, Spec, new(), gas, bare: true);
        _runner.Inner = new BasicBlockRunner(0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interpreted.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(Run(code, Spec, new(), gas), Is.EqualTo(interpreted));
            Operation maskOp = width == 64
                ? consume ? Operation.And64 : Operation.Mask64
                : consume ? Operation.And160 : Operation.Mask160;
            Assert.That(PublishedProgram(code).Dispatch[consume ? 3 : 0], Is.EqualTo(BasicBlockProgram.Slot(maskOp)));
        }
    }

    [TestCase("60026001101561000b57005b", 25UL)] // LT is true. Fallthrough needs no marker gas.
    [TestCase("60026001101561000b57005b", 26UL)]
    [TestCase("60016001101561000b57005b", 25UL)] // Equal operands take the jump but cannot pay for the marker.
    [TestCase("60016001101561000b57005b", 26UL)]
    [TestCase("600160ff1b6001101561000e57005b", 32UL)] // Compare bit 255 as unsigned.
    [TestCase("6001600160ff1b101561000e57005b", 32UL)]
    [TestCase("5f602a1990505f5260205ff3", 26UL)] // SWAP1 POP returns NOT 42.
    [TestCase("60015f196002909150035f5260205ff3", 35UL)] // SWAP1 SWAP2 POP SUB.
    [TestCase("5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f602a199f508f5f5260205ff3", 59UL)] // SWAP16 POP DUP16.
    [TestCase("60015f909150", 13UL)] // SWAP2 underflows.
    [TestCase("60015f9050", 9UL)] // Out of gas at POP.
    [TestCase("60905058", 7UL)] // The SWAP1 byte is PUSH1 data.
    [TestCase("5f5f5f602a925050505f5260205ff3", 31UL)] // SWAP3 POP followed by two more POPs.
    [TestCase("602a5f5f5f5050505f5260205ff3", 28UL)]
    [TestCase("602a5f5f5f5f5f505050505058015f5260205ff3", 41UL)] // PC after five POPs.
    [TestCase("5f5f505050", 10UL)] // The third POP underflows.
    [TestCase("5f5f5f505050", 11UL)] // Out of gas at the third POP.
    [TestCase("6003600560070201", 16UL)] // The multiply succeeds but the addition lacks gas.
    [TestCase("600560070201", 14UL)] // The accumulator is missing.
    [TestCase("5f8082028215828483041417", 39UL)] // DUP3 underflows.
    [TestCase("6007600380820282158284830414171561001557005b", 59UL)] // Untaken branch.
    [TestCase("5f19600280820281158383830414171561001557005b", 61UL)] // Taken, short of marker gas.
    [TestCase("5f19600280820281158383830414171561001557005b", 62UL)]
    [TestCase("60025f52602a602052602b6040525f60015b81818151811061001d57fe5b6020026020010151", 72UL)] // One short at JUMPDEST.
    [TestCase("60025f52602a602052602b6040525f60015b81818151811061001d57fe5b6020026020010151", 92UL)] // One short at MLOAD.
    [TestCase("60025f52602a602052602b6040525f60015b81818151811061001d57fe5b6020026020010151", 93UL)]
    [TestCase("5f81818151811061000c57fe5b6020026020010151", 100UL)] // The first DUP2 underflows.
    [TestCase("6001600160a01b03", 14UL)] // Out of gas at SUB.
    [TestCase("60051b", 6UL)] // SHL underflows.
    [TestCase("5f60ff1c", 7UL)] // Out of gas at SHR.
    [TestCase("602a196001600160401b0316", 23UL)] // Out of gas at AND.
    [TestCase("6001600160401b0316", 18UL)] // AND underflows after constructing the mask.
    [TestCase("5a6007600201015f5260205ff3", 27UL)] // GAS first, then return GAS + 9.
    [TestCase("600760025a01015f5260205ff3", 7UL)] // Out of gas at GAS.
    [TestCase("600760025a01015f5260205ff3", 8UL)] // Out of gas at the following ADD.
    [TestCase("600760025a01015f5260205ff3", 27UL)] // GAS after two pushes, then return GAS + 9.
    [TestCase("600160020188", 12UL)] // DUP9 underflows after the addition.
    [TestCase("5f5b600181019150", 19UL)] // SWAP2 underflows after ADD.
    [TestCase("5f5b602081019050", 16UL)] // The last POP cannot pay.
    [TestCase("5f5b602081019050", 17UL)]
    [TestCase("60016002017f5b50", 12UL)] // Truncated PUSH32, with a marker in its data.
    [TestCase("615b50610102015f5260205ff3", 22UL)] // Two standalone PUSH2s, ADD and return.
    [TestCase("60026003015f525f516004015f5260205ff3", 38UL)] // Resume arithmetic after MSTORE and MLOAD.
    [TestCase("6001600201610009565b5b", 20UL)] // Cannot pay for the landed marker.
    [TestCase("6001600201610009565b5b", 21UL)] // Cannot pay for the following marker.
    [TestCase("6001600201610009565b5b", 22UL)]
    [TestCase("600160020161000a56605b", 21UL)] // JUMP to PUSH1 data.
    [TestCase("600060ff1b61000a57005b", 21UL)] // Untaken JUMPI, one gas short.
    [TestCase("600060ff1b61000a57005b", 22UL)]
    [TestCase("600060ff1b61000a575b5b", 24UL)] // Fallthrough executes both markers.
    [TestCase("600160ff1b61000a57005b", 22UL)] // Bit 255 takes the jump but the marker needs one more gas.
    [TestCase("600160ff1b61000a57005b", 23UL)]
    [TestCase("600160ff1b61000957005b", 23UL)] // JUMPI to STOP.
    [TestCase("600160ff1b61000a57605b", 23UL)] // JUMPI to PUSH1 data.
    [TestCase("5f805061ffff5700", 20UL)] // Untaken JUMPI ignores its invalid target.
    [TestCase("60ff60", 5UL)] // The second PUSH1 reads a zero from execution padding.
    [TestCase("60ff60", 6UL)]
    [TestCase("611234", 3UL)] // PUSH2 followed by the implicit STOP.
    [TestCase("5f61000657005b", 15UL)] // Untaken JUMPI can pay for both operations but not a marker.
    [TestCase("5f61ffff57", 15UL)] // An untaken jump ignores even an invalid destination.
    [TestCase("60ff81", 6UL)] // DUP2 has no original word to copy.
    [TestCase("5f60ff81", 7UL)] // The PUSH fits but the DUP does not.
    [TestCase("5b5f52", 6UL)] // The PUSH succeeds, but MSTORE needs a value below the offset.
    [TestCase("5f5b8151", 9UL)] // DUP2 lacks its second operand.
    [TestCase("5f5b8051", 11UL)] // One gas short of expanding memory.
    [TestCase("5f5b8051", 12UL)]
    [TestCase("5f5b8035", 8UL)] // The DUP succeeds before CALLDATALOAD fails.
    [TestCase("5f5b8035", 9UL)]
    [TestCase("5f5f525f5b8051", 18UL)]
    [TestCase("5f5f525f5b8051", 19UL)]
    [TestCase("5b5f51", 9UL)] // The pair ends at the last code byte.
    [TestCase("602a5b5f52", 12UL)]
    [TestCase("602a5b600052", 6UL)] // Cannot pay for PUSH1.
    [TestCase("602a5b600052", 9UL)] // Cannot pay for MSTORE.
    [TestCase("602a5b600052", 12UL)] // One gas short of expanding memory.
    [TestCase("602a5b600052", 13UL)]
    [TestCase("602a5b61000052", 13UL)]
    [TestCase("5f5b8152", 9UL)] // DUP2 needs a second word.
    [TestCase("5f60015b8152", 11UL)] // Only DUP2 fits.
    [TestCase("5f60015b8152", 14UL)] // One gas short of expanding memory.
    [TestCase("5f60015b8152", 15UL)]
    [TestCase("61010160015b81526020610101f3", 49UL)]
    [TestCase("61040060015b81526020610400f3", 120UL)] // The store must grow past the inline backing.
    [TestCase("6401000000005b8052", 30UL)] // The offset exceeds 32 bits.
    [TestCase("680100000000000000005b8052", 30UL)] // The low limb is zero.
    public void Basic_blocks_match_the_interpreter_across_exits(string program, ulong gas)
    {
        byte[] code = Bytes.FromHexString(program);
        Outcome interpreted = Run(code, gas: gas, bare: true);
        _runner.Inner = new BasicBlockRunner(0);

        Assert.That(Run(code, gas: gas), Is.EqualTo(interpreted));
    }

    [TestCase("611234", 2UL, 1, 0)] // PUSH2 gas.
    [TestCase("61ffff56", 10UL, 1, 0)] // JUMP gas.
    [TestCase("61ffff56", 11UL, 1, 0)] // Invalid destination.
    [TestCase("600161ffff57", 15UL, 3, 1)] // JUMPI gas, before popping the condition.
    [TestCase("600161ffff57", 16UL, 3, 0)] // Invalid destination, after popping the condition.
    [TestCase("610004575b", 14UL, 1, 0)] // Missing condition.
    [TestCase("605b61000156", 14UL, 3, 1)] // JUMP to a marker inside PUSH1 data.
    [TestCase("610004565b", 10UL, 1, 0)] // Valid destination, but JUMP is unaffordable.
    [TestCase("6001610006575b", 15UL, 3, 1)] // JUMPI gas before popping the condition.
    [TestCase("6001610006575b", 16UL, 7, 0)] // JUMPDEST gas after taking JUMPI.
    [TestCase("610004565b", 11UL, 5, 0)] // JUMPDEST gas.
    public void Basic_blocks_preserve_push2_fault_state(string program, ulong gas, int pc, int head)
    {
        byte[] code = Bytes.FromHexString(program);
        Outcome interpreted = Run(code, gas: gas, bare: true);
        BlockRunnerProbe probe = new();
        _runner.Inner = probe;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Run(code, gas: gas), Is.EqualTo(interpreted));
            Assert.That(probe.Exit, Is.EqualTo(((nint)pc, (nint)head)));
        }
    }

    [Test]
    public void Basic_blocks_preserve_push2_jumpi_at_the_poll_and_stack_limits(
        [Values(1019, 1020, 1023, 1024)] int depth, [Values] bool terminal)
    {
        // NOT leaves a nonzero condition. The landed marker is opcode depth + 4.
        string pushes = string.Concat(Enumerable.Repeat("5f", depth));
        byte[] code = Bytes.FromHexString(pushes + $"1961{depth + 5:x4}575b" + (terminal ? "" : "00"));
        Outcome interpreted = Run(code, cancelable: true, bare: true);
        _runner.Inner = new BasicBlockRunner(0);

        Assert.That(Run(code, cancelable: true), Is.EqualTo(interpreted));
    }

    [Test]
    public void Basic_blocks_preserve_peak_depth_and_poll_at_the_landed_marker(
        [Values(1016, 1017, 1023, 1024)] int depth, [Values] bool conditional)
    {
        // DUP2 ADD SWAP1 POP needs a spare slot despite shrinking the stack. The marker is opcode depth + 7.
        // In the conditional run only the terminal PUSH2 reaches depth + 1.
        string pushes = string.Concat(Enumerable.Repeat("5f", depth));
        string prefix = conditional ? "5b505f15" : "81019050"; // JUMPDEST POP PUSH0 ISZERO or DUP2 ADD SWAP1 POP
        byte[] code = Bytes.FromHexString(pushes + prefix + $"61{depth + 8:x4}" + (conditional ? "57" : "56") + "5b00");
        Outcome interpreted = Run(code, cancelable: true, bare: true);
        _runner.Inner = new BasicBlockRunner(0);

        Assert.That(Run(code, cancelable: true), Is.EqualTo(interpreted));
    }

    [Test]
    public void Basic_blocks_poll_a_warm_jump_after_a_noncancelable_transaction()
    {
        _runner.Inner = new BasicBlockRunner(0);
        CodeInfo code = new(PollBoundaryCode());
        IReleaseSpec spec = Spec;

        Outcome first = Run(code, spec, new());
        BasicBlockProgram program = PublishedProgram(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(first.Polls, Is.Zero);
            Assert.That(program.Dispatch[1023], Is.EqualTo(BasicBlockProgram.Slot(Operation.Push2Jump)));
        }

        // After the entry poll, only the fused jump can poll before STOP.
        UntracedTracer tracer = new(cancelable: true, cancelAtPoll: 2);
        Assert.Throws<OperationCanceledException>(() => Run(code, spec, tracer));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.PollCount, Is.EqualTo(2));
            Assert.That(code.FrameCodeRunnerState, Is.SameAs(program));
        }
    }

    [Test]
    public void Basic_blocks_poll_on_repeated_backward_jumps([Values("5b5f5f015061000056", "5b5b5f15151561000157")] string loop)
    {
        byte[] code = Bytes.FromHexString(loop);
        int interpreted = RunCancelled(code, 3, bare: true);
        _runner.Inner = new BasicBlockRunner(0);

        Assert.That(RunCancelled(code, 3), Is.EqualTo(interpreted));
    }

    [Test]
    public void Basic_blocks_keep_pc_and_gas_after_calldata_load([Values(0, 1, 2, 32, 33, 34)] int length)
    {
        byte[] input = Bytes.FromHexString("ff800102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20")[..length];
        AssertWordPcAndGas("600135", 41, input);
    }

    [Test]
    public void Basic_blocks_keep_pc_and_gas_after_arithmetic(
        [Values(Instruction.MUL, Instruction.DIV, Instruction.MOD)] Instruction op,
        [Values("6000602a", "6005602a", "67fffffffffffffffe67ffffffffffffffff", "68010000000000000000602a", "600368010000000000000000")] string operands) =>
        AssertWordPcAndGas($"{operands}{(byte)op:x2}", 46);

    [TestCase("67ffffffffffffffff67ffffffffffffffff67ffffffffffffffff")] // Each operand fills its low limb.
    [TestCase("68010000000000000000" + "68010000000000000000" + "67ffffffffffffffff")] // Carry into bit 128.
    [TestCase("60026003680100000000000000")]
    [TestCase("7fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff60016001")] // Wrap at bit 256.
    public void Basic_blocks_multiply_into_the_accumulator(string operands) =>
        AssertWordPcAndGas(operands + "0201", 52);

    private void AssertWordPcAndGas(string expression, ulong gas, byte[]? input = null)
    {
        // Return the gas, PC and result in three consecutive slots.
        byte[] code = Bytes.FromHexString(expression + "585a5f5260205260405260605ff3");
        Outcome interpreted = Run(code, gas: gas, input: input, bare: true);
        _runner.Inner = new BasicBlockRunner(0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interpreted.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(Run(code, gas: gas, input: input), Is.EqualTo(interpreted));
        }
    }

    [Test]
    public void Basic_blocks_load_a_right_padded_selector_before_a_chain([Values] bool push0, [Range(0, 5)] int length)
    {
        string load = push0 ? "5f3560e01c" : "60003560e01c";
        int target = load.Length / 2 + 2 * BasicBlockProgram.SelectorBytes;
        string chain = $"8063800000001461{target:x4}57806380ff421a1461{target:x4}57";
        byte[] code = Bytes.FromHexString(load + chain + "5b5f5260205ff3");
        byte[] input = Bytes.FromHexString("80ff421abb")[..length];
        ulong gas = push0 ? 69UL : 70UL;
        Outcome interpreted = Run(code, gas: gas, input: input, bare: true);
        _runner.Inner = new BasicBlockRunner(0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interpreted.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(Run(code, gas: gas, input: input), Is.EqualTo(interpreted));
        }
    }

    [TestCase("6001", "0000000114", 25UL, false, false)] // One gas short of the target marker.
    [TestCase("6001", "0000000114", 26UL, false, false)]
    [TestCase("605b", "0000005b14", 26UL, true, false)] // Taken to PUSH data.
    [TestCase("6001", "0000005b14", 26UL, true, false)] // Untaken to PUSH data.
    [TestCase("6001", "0000000111", 26UL, false, false)] // GT at equality.
    [TestCase("6001", "0000000211", 26UL, false, false)]
    [TestCase("6001", "0000000114", 47UL, false, true)]
    [TestCase("6001", "0000000114", 48UL, false, true)]
    [TestCase("640100000001", "0000000114", 26UL, false, false)]
    public void Ordinary_selector_arms_match_a_zero_extended_push(string seed, string test, ulong gas, bool intoData, bool afterMiss)
    {
        Outcome Execute(string push)
        {
            string miss = afterMiss ? $"80{push}000000001461ffff57" : "";
            string prefix = $"{seed}{miss}80{push}{test}";
            int target = prefix.Length / 2 + (intoData ? -2 : 5);
            byte[] code = Bytes.FromHexString($"{prefix}61{target:x4}57005b00");
            return Run(code, gas: gas, bare: true);
        }

        Assert.That(Execute("63"), Is.EqualTo(Execute("6400")));
    }

    [Test]
    public void A_standalone_push4_consumes_the_first_operand_before_the_next_arm(
        [Values("", "6002", "60016002", "600168010000000000000001")] string seed)
    {
        // With both words present, only reusing the consumed operand or truncating it can take a jump.
        Outcome Execute(string push) => Run(Bytes.FromHexString(
            $"{seed}{push}000000011461ffff5780{push}000000021461ffff575f5260205ff3"), bare: true);

        Assert.That(Execute("63"), Is.EqualTo(Execute("6400")));
    }

    [TestCase(0x805b0000UL, false)]
    [TestCase(0x805b0001UL, false)]
    [TestCase(0x805b0002UL, false)]
    [TestCase(0x100000000UL, false)]
    [TestCase(0UL, true)]
    public void Basic_blocks_take_the_gt_pivot_only_below_the_unsigned_threshold(ulong low, bool highBit)
    {
        byte[] input = new UInt256(low, 0, 0, highBit ? 1UL << 63 : 0).ToBigEndian();
        // Only selectors below 0x805b0001 skip PUSH0 POP before the shared return.
        AssertWordPcAndGas("5f358063805b00011161000f575f505b", 67, input);
    }

    [TestCase(0, false)]
    [TestCase(203, false)]
    [TestCase(204, false)]
    [TestCase(204, true)]
    public void Basic_blocks_preserve_the_full_selector_and_poll_only_on_a_taken_arm(int index, bool highBit)
    {
        // Each DUP1 PUSH4 EQ PUSH2 JUMPI occupies 11 bytes. Only the last match crosses the poll interval.
        const int arms = 205;
        const int target = 2 + 11 * arms + 1;
        const uint first = 0x805b0000;
        string chain = string.Concat(Enumerable.Range(0, arms).Select(i => $"8063{first + (uint)i:x8}1461{target:x4}57"));
        byte[] code = Bytes.FromHexString("5f35" + chain + "005b5f5260205ff3");
        byte[] input = new UInt256(first + (uint)index, 0, 0, highBit ? 1UL << 63 : 0).ToBigEndian();
        Outcome interpreted = Run(code, cancelable: true, input: input, bare: true);
        Assert.That(interpreted.Polls, Is.EqualTo(index == arms - 1 && !highBit ? 2 : 1));
        _runner.Inner = new BasicBlockRunner(0);

        Assert.That(Run(code, cancelable: true, input: input), Is.EqualTo(interpreted));
    }

    [Test]
    public void Keccak_memo_handles_both_widths_in_either_order([Values(32, 64)] int firstLength)
    {
        int secondLength = firstLength == 32 ? 64 : 32;
        byte[] input = Enumerable.Range(1, 64).Select(static i => (byte)i).ToArray();
        ValueHash256 first = ValueKeccak.Compute(input.AsSpan(0, firstLength));
        ValueHash256 second = ValueKeccak.Compute(input.AsSpan(0, secondLength));
        byte[] expected = [.. first.Bytes, .. second.Bytes, .. first.Bytes, .. second.Bytes];

        // Copy both words, hash each width twice, then return all four digests in execution order.
        string pair = $"60{firstLength:x2}5f2060{secondLength:x2}5f20";
        CodeInfo code = new(Bytes.FromHexString($"60405f5f37{pair}{pair}6060526040526020525f5260805ff3"));
        _runner.Inner = new BasicBlockRunner(0);
        Outcome outcome = AssertSameFrame(code, Spec, input: input);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(outcome.Output, Is.EqualTo(expected.ToHexString()));
            Assert.That(_bare._keccakMemo, Is.Not.Null);
            Assert.That(Machine._keccakMemo, Is.Not.Null);
        }
    }

    [TestCase("6080604052", 0, 17UL, EvmExceptionType.OutOfGas, 3)]
    [TestCase("6080604052", 0, 18UL, EvmExceptionType.None, 3)]
    [TestCase("60806040526004361061ffff57", 4, 38UL, EvmExceptionType.OutOfGas, 8)]
    [TestCase("60806040526004361061ffff57", 4, 39UL, EvmExceptionType.None, 8)]
    [TestCase("60806040526004361061ffff57", 3, 39UL, EvmExceptionType.InvalidJumpDestination, 8)]
    [TestCase("608060405234801561001057600080fd5b50", 0, 41UL, EvmExceptionType.OutOfGas, 10)]
    [TestCase("608060405234801561001057600080fd5b50", 0, 42UL, EvmExceptionType.None, 10)]
    [TestCase("608060405234801561000d57615b50", 0, 42UL, EvmExceptionType.InvalidJumpDestination, 8)]
    [TestCase("608060405234801561001057600080fd5b506004361061ffff57", 4, 62UL, EvmExceptionType.OutOfGas, 15)]
    [TestCase("608060405234801561001057600080fd5b506004361061ffff57", 4, 63UL, EvmExceptionType.None, 15)]
    [TestCase("608060405234801561001057600080fd5b506004361061ffff57", 3, 63UL, EvmExceptionType.InvalidJumpDestination, 15)]
    public void Initial_memory_setup_preserves_gas_and_opcode_count(
        string program, int inputLength, ulong gas, EvmExceptionType expected, int opCodes)
    {
        byte[] code = Bytes.FromHexString(program);
        byte[] input = new byte[inputLength];
        Outcome interpreted = Run(code, gas: gas, input: input, bare: true);
        _runner.Inner = new CheckedSteppingRunner(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interpreted.Exception, Is.EqualTo(expected));
            Assert.That(interpreted.OpCodes, Is.EqualTo(opCodes));
            Assert.That(Run(code, gas: gas, input: input), Is.EqualTo(interpreted));
        }
    }

    [TestCase(1014, true, 1, EvmExceptionType.None)]
    [TestCase(1015, true, 2, EvmExceptionType.None)]
    [TestCase(1021, false, 0, EvmExceptionType.None)]
    [TestCase(1022, false, 0, EvmExceptionType.StackOverflow)]
    public void Nonpayable_guard_preserves_poll_and_stack_limits_after_hand_back(
        int steps, bool cancelable, int polls, EvmExceptionType expected)
    {
        string prefix = string.Concat(Enumerable.Repeat("5f", steps));
        byte[] code = Bytes.FromHexString(prefix + $"608060405234801561{steps + 16:x4}57600080fd5b50");
        Outcome interpreted = Run(code, cancelable, bare: true);
        CheckedSteppingRunner runner = new(steps);
        _runner.Inner = runner;
        Outcome stepped = Run(code, cancelable);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runner.Stepped, Is.EqualTo(steps));
            Assert.That(interpreted.Exception, Is.EqualTo(expected));
            Assert.That(interpreted.Polls, Is.EqualTo(polls));
            Assert.That(stepped, Is.EqualTo(interpreted));
        }
    }

    [Test]
    public void A_stepping_runner_also_runs_called_frames_exactly([Values(1, 3, 17)] int steps)
    {
        byte[] code = CallerCode(DeployCallee());
        Outcome interpreted = Run(code, bare: true);
        _runner.Inner = new CheckedSteppingRunner(steps);

        Assert.That(Run(code), Is.EqualTo(interpreted));
    }

    private static readonly string[] Loops =
    [
        "5b600056",         // JUMPDEST PUSH1 0 JUMP
        "5b6001600057",     // JUMPDEST PUSH1 1 PUSH1 0 JUMPI
        "60806040525b600556", // Set the free memory pointer before a jump loop.
        "5b61000056",       // JUMPDEST PUSH2 0 JUMP
    ];

    [Test]
    public void Polls_as_often_with_a_runner_as_without([ValueSource(nameof(Loops))] string loop, [Values(1, 3, 17)] int steps)
    {
        byte[] code = Bytes.FromHexString(loop);
        Outcome interpreted = Run(code, cancelable: true, gas: 200_000, bare: true);
        _runner.Inner = new CheckedSteppingRunner(steps);

        Outcome stepped = Run(code, cancelable: true, gas: 200_000);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interpreted.Polls, Is.GreaterThan(1), "precondition: the loop passes the poll interval");
            Assert.That(stepped, Is.EqualTo(interpreted), "the same polls, gas and opcode count whoever ran the frame");
        }
    }

    /// <summary>
    /// 1023 JUMPDESTs, PUSH2 0x0403, JUMP, JUMPDEST, STOP: the JUMP is taken as the 1025th opcode, past the poll interval,
    /// so the interpreter polls there as well as on entry.
    /// </summary>
    private static byte[] PollBoundaryCode() =>
        Bytes.FromHexString(string.Concat(Enumerable.Repeat("5b", 1023)) + "610403" + "56" + "5b" + "00");

    private static IEnumerable<TestCaseData> HandBackRunners()
    {
        yield return new TestCaseData(null).SetArgDisplayNames("no runner");
        yield return new TestCaseData((Func<FrameCodeRunner<EthereumGasPolicy>>)(static () => new DecliningRunner())).SetArgDisplayNames("declining");
        yield return new TestCaseData((Func<FrameCodeRunner<EthereumGasPolicy>>)(static () => new CountingRunner())).SetArgDisplayNames("declining, reporting opcodes");
        foreach (int steps in new[] { 1, 17, 1000, 1023, 1024, 2000 })
            yield return new TestCaseData((Func<FrameCodeRunner<EthereumGasPolicy>>)(() => new CheckedSteppingRunner(steps))).SetArgDisplayNames($"stepping {steps}");
        yield return new TestCaseData((Func<FrameCodeRunner<EthereumGasPolicy>>)(static () => new FinishingRunner())).SetArgDisplayNames("finishing");
    }

    [TestCaseSource(nameof(HandBackRunners))]
    public void A_hand_back_keeps_the_poll_interval_the_runner_spent(Func<FrameCodeRunner<EthereumGasPolicy>>? runner)
    {
        byte[] code = PollBoundaryCode();
        Outcome interpreted = Run(code, cancelable: true, bare: true);
        _runner.Inner = runner?.Invoke();

        Outcome run = Run(code, cancelable: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interpreted.Exception, Is.EqualTo(EvmExceptionType.None), "precondition: the frame runs to its STOP");
            Assert.That(interpreted.OpCodes, Is.EqualTo(1027), "precondition: the frame's opcodes, its STOP included");
            Assert.That(interpreted.Polls, Is.EqualTo(2), "precondition: the interpreter polls on entry and at the JUMP past the interval");
            Assert.That(run.Polls, Is.EqualTo(interpreted.Polls), "the same number of polls whoever ran the start of the frame");
            Assert.That(run, Is.EqualTo(interpreted), "and the same gas, output and opcode count");
        }
    }

    [TestCaseSource(nameof(HandBackRunners))]
    public void A_hand_back_cancels_at_the_poll_the_interpreter_cancels_at(Func<FrameCodeRunner<EthereumGasPolicy>>? runner)
    {
        byte[] code = PollBoundaryCode();
        int interpreted = RunCancelled(code, cancelAtPoll: 2, bare: true);
        _runner.Inner = runner?.Invoke();

        int run = RunCancelled(code, cancelAtPoll: 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interpreted, Is.EqualTo(2), "precondition: the interpreter stops at the JUMP's poll");
            Assert.That(run, Is.EqualTo(interpreted), "a runner's opcodes before the hand-back cannot let the frame outrun the poll");
        }
    }

    [Test]
    public void A_runner_poll_restarts_the_interval_it_hands_back()
    {
        // The runner polls on the offer and reports none of the interval spent, so the loop polls 1024 opcodes later,
        // at the JUMP again: entry, the runner's own and the JUMP's.
        _runner.Inner = new PollingRunner();

        Outcome run = Run(PollBoundaryCode(), cancelable: true);

        Assert.That(run.Polls, Is.EqualTo(3));
    }

    [Test]
    public void Does_not_offer_a_frame_resumed_at_the_end_of_its_code([Values(false, true)] bool cancelable)
    {
        byte[] withStop = CallerCode(DeployCallee());
        byte[] code = withStop[..^1]; // CALL is the last byte: the caller resumes at the end of its code.
        Outcome interpreted = Run(code, cancelable, bare: true);
        CountingRunner counting = new();
        _runner.Inner = counting;

        Outcome outcome = Run(code, cancelable);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counting.Offers.Select(static o => o.ProgramCounter), Is.EqualTo(new nint[] { 0, 0 }), "the caller's and the callee's entries only");
            Assert.That(outcome, Is.EqualTo(interpreted));
        }
    }

    [Test]
    public void Cancels_as_without_a_runner([ValueSource(nameof(Loops))] string loop, [Values(1, 2, 3)] int cancelAtPoll, [Values(0, 1, 3, 17)] int steps)
    {
        byte[] code = Bytes.FromHexString(loop);
        int interpreted = RunCancelled(code, cancelAtPoll, bare: true);
        if (steps > 0)
            _runner.Inner = new CheckedSteppingRunner(steps);

        int run = RunCancelled(code, cancelAtPoll);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interpreted, Is.EqualTo(cancelAtPoll), "precondition: the run stops at the poll that sees the cancellation");
            Assert.That(run, Is.EqualTo(interpreted), "the same poll stops the run whoever ran the frame");
        }
    }

    [Test]
    public void A_runner_poll_throws_the_loop_exception()
    {
        _runner.Inner = new PollingRunner();

        // Poll 1 is the machine's own before the offer; poll 2 is the runner's.
        int polls = RunCancelled(Bytes.FromHexString(Loops[0]), cancelAtPoll: 2);

        Assert.That(polls, Is.EqualTo(2));
    }

    private static readonly string[] Finishable =
    [
        // Arithmetic, then STOP.
        "600160020100",
        // RETURN of nothing.
        "60006000f3",
        // Arithmetic, then REVERT of nothing.
        "6001600201" + "60006000fd",
        // An undefined opcode after arithmetic: its bad-instruction body ends the frame with a fault, which the runner returns.
        "6001600201" + "0c",
    ];

    [Test]
    public void A_runner_that_finishes_frames_returns_the_interpreter_result([ValueSource(nameof(Finishable))] string program)
    {
        byte[] code = Bytes.FromHexString(program);
        Outcome interpreted = Run(code, bare: true);
        FinishingRunner finishing = new();
        _runner.Inner = finishing;

        Outcome finished = Run(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(finishing.Finished, Is.EqualTo(1), "the runner returned the frame's result itself");
            Assert.That(finished, Is.EqualTo(interpreted));
        }
    }

    [Test]
    public void A_runner_finishes_called_and_resumed_frames_exactly()
    {
        byte[] code = CallerCode(DeployCallee());
        Outcome interpreted = Run(code, bare: true);
        FinishingRunner finishing = new();
        _runner.Inner = finishing;

        Outcome finished = Run(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(finishing.Finished, Is.EqualTo(2), "the callee's RETURN and the caller's STOP after resuming");
            Assert.That(finished, Is.EqualTo(interpreted));
        }
    }

    [Test]
    public void Keeps_runner_state_per_code_across_offers()
    {
        CodeStateRunner codeState = new();
        _runner.Inner = codeState;

        Run(CallerCode(DeployCallee()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(codeState.Seen.Count, Is.EqualTo(3), "the caller's entry, the callee's entry, and the caller's resume");
            Assert.That(codeState.Seen[0].Found, Is.Null, "a new code starts with an empty slot");
            Assert.That(codeState.Seen[2].Code, Is.SameAs(codeState.Seen[0].Code), "precondition: the resume runs the caller's code");
            Assert.That(codeState.Seen[2].Found, Is.SameAs(codeState.Seen[0].Kept), "the caller's resume finds what its entry kept");
            Assert.That(codeState.Seen[1].Kept, Is.Not.SameAs(codeState.Seen[0].Kept), "the callee's code has a slot of its own");
        }
    }
}
