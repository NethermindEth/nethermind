// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Toolchains.CsProj;
using BenchmarkDotNet.Toolchains.DotNetCli;
using Perfolizer.Mathematics.OutlierDetection;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using DispatchState = Nethermind.Evm.VirtualMachine<Nethermind.Evm.GasPolicy.EthereumGasPolicy>.DispatchState;

namespace Nethermind.Evm.Benchmark;

/// <summary>
/// Benchmarks EVM instructions through the production tail-dispatch handlers.
/// Stack values are prepared per benchmark case based on <see cref="Opcode"/>.
/// Run: dotnet run -c Release --filter "*EvmOpcodesBenchmark*"
/// </summary>
/// <remarks>
/// Includes a harness call, gas reset and cleanup check per opcode. Use <see cref="OpcodeChainBenchmarks"/>
/// to measure sustained interpreter dispatch without those per-opcode harness costs.
/// </remarks>
[Config(typeof(EvmOpcodesBenchmarkConfig))]
public unsafe class EvmOpcodesBenchmark
{
    private const int InnerCount = 8192;
    private const int KeccakWordSize = EvmStack.WordSize;
    private const int DynamicStorageKeyCount = InnerCount * 8;
    private const int DynamicCallTargetCount = InnerCount;
    private const int ExtendedStackDepth = 20;
    /// <summary>The entries of a table that dispatch; an untraced table may carry plain handlers past them.</summary>
    private const int DispatchEntries = byte.MaxValue + 1;
    // VirtualMachine.IsDefined uses this never-assigned slot as the undefined-opcode sentinel.
    private const byte NeverDefinedOpcode = 0x0c;
    private const byte ExtendedStackImmediate = 0x80;
    private const string OpcodeFilterEnvironmentVariable = "NETHERMIND_EVM_BENCHMARK_OPCODES";
    private const string InvocationCountEnvironmentVariable = "NETHERMIND_EVM_BENCHMARK_INVOCATION_COUNT";

    private delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] _opcodeHandlers = null!;
    private delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>* _continuationHandlers;
    private GCHandle _continuationHandlersHandle;
    private BenchmarkVm _vm = null!;
    private byte[] _opcodeCode = null!;
    private CodeInfo _opcodeCodeInfo = null!;
    private byte[] _stackBuffer = null!;
    private int _stackOffset;
    private int _stackLength;
    private EthereumGasPolicy _gas;
    private ExecutionEnvironment _env = null!;
    private VmState<EthereumGasPolicy> _vmState = null!;
    private IWorldState _stateProvider = null!;
    private IDisposable _stateScope = null!;
    private int _stackDepth;
    private int _runsPerBatch;
    private int _iterationId;
    private UInt256[] _dynamicStorageKeys = null!;
    private UInt256[] _dynamicKeccakOffsets = null!;
    private UInt256[] _dynamicCallTargets = null!;
    private EthereumCodeInfoRepository _codeInfoRepository = null!;
    private EvmExceptionType _expectedResult;
    private EvmExceptionType _alternateExpectedResult;
    private bool _hasAlternateExpectedResult;

    // Full-width 256-bit test values for 2-param ops (a is popped first from slot[1], b from slot[0]).
    private static readonly UInt256 ValueA = UInt256.Parse("0x6F1D2C3B4A59687766554433221100FFEEDDCCBBAA99887766554433221100FF");
    private static readonly UInt256 ValueB = UInt256.Parse("0x5A0F9E8D7C6B5A4938271605F4E3D2C1B0A99887766554433221100FFEDCBA98");
    private static readonly UInt256 StarkFieldModulus = UInt256.Parse("0x0800000000000011000000000000000000000000000000000000000000000001");
    private static readonly UInt256 TernaryOperandA = UInt256.MaxValue - new UInt256(0x12345UL);
    private static readonly UInt256 TernaryOperandB = UInt256.MaxValue - new UInt256(0xABCDEUL);
    private static readonly UInt256 MulOperandA = UInt256.Parse("0xF91D2C3B4A59687766554433221100FFEEDDCCBBAA99887766554433221100F1");
    private static readonly UInt256 MulOperandB = UInt256.Parse("0xD50F9E8D7C6B5A4938271605F4E3D2C1B0A99887766554433221100FFEDCBAE3");
    private static readonly UInt256 DivisorOperand = UInt256.Parse("0x2B7D4E1943A6C1E28F30517294B6D8FA1C3E507294B6D8FA1C3E507294B6D8F9");
    private static readonly UInt256 DividendOperand = UInt256.Parse("0xE4A39F6C2D18B57A93C4E1F6287D3A5CB7E9D1F30496A8BCD2E4F6A8C1D3E5F7");
    private static readonly UInt256 ShiftAmount = new(64);
    private static readonly UInt256 BytePosition = new(15);
    private static readonly UInt256 SignExtendPosition = new(15);
    private static readonly UInt256 JumpDestination = UInt256.One;
    private static readonly UInt256 One = UInt256.One;
    private static readonly UInt256 CallTarget = new(0x1000UL);
    private static readonly UInt256 CallGasLimit = new(100_000UL);
    private const ulong DynamicCallTargetBase = 0x2000UL;
    private static readonly UInt256 DynamicStorageBase = new(1_000_000UL);
    private static readonly UInt256 KeccakLength = new((ulong)KeccakWordSize);
    private static readonly UInt256 CopyLength = new((ulong)EvmPooledMemory.WordSize);
    private static readonly UInt256 CopySourceOffset = UInt256.Zero;
    private static readonly UInt256 CopyDestinationOffset = new((ulong)EvmPooledMemory.WordSize);
    // A word inside the active, initialized memory, where Solidity's allocations start.
    private static readonly UInt256 MemoryWordOffset = new(0x80UL);
    private static readonly Address CallTargetAddress = Address.FromNumber(0x1000);
    private static readonly byte[] CopySource = CreateCopySource();
    private static readonly bool[] LatestOpcodeSupport = CreateOpcodeSupport(Fork.GetLatest());
    private static readonly bool[] ExtendedStackOpcodeSupport = CreateOpcodeSupport(Amsterdam.Instance);
    private static readonly Instruction[] AllSupportedOpcodes = Enum
        .GetValues<Instruction>()
        .Where(IsSupportedOpcode)
        .ToArray();
    private static readonly Instruction[] PerRunRefreshedOpcodes =
    [
        Instruction.KECCAK256,
        Instruction.SLOAD,
        Instruction.SSTORE,
        Instruction.TLOAD,
        Instruction.TSTORE,
        Instruction.CALL,
        Instruction.CALLCODE,
        Instruction.DELEGATECALL,
        Instruction.STATICCALL,
    ];

    // Regression detection thresholds per opcode category.
    // Comparison uses Median (robust to outliers), so thresholds can be tighter than Mean-based.
    // Call opcodes involve nested frames and GC pressure.
    // State opcodes touch storage tries and caches with cold-access variance.
    // Log opcodes allocate variable-size log entries.
    private const double DefaultThresholdPercent = 5.0;
    private const double CallThresholdPercent = 15.0;
    private const double StateThresholdPercent = 20.0;
    private const double LogThresholdPercent = 15.0;

    internal static double GetThresholdPercent(Instruction opcode) => opcode switch
    {
        Instruction.CALL or Instruction.CALLCODE or Instruction.DELEGATECALL or Instruction.STATICCALL
            => CallThresholdPercent,
        Instruction.SLOAD or Instruction.SSTORE or Instruction.TLOAD or Instruction.TSTORE or Instruction.KECCAK256
            => StateThresholdPercent,
        Instruction.LOG0 or Instruction.LOG1 or Instruction.LOG2 or Instruction.LOG3 or Instruction.LOG4
            => LogThresholdPercent,
        _ => DefaultThresholdPercent,
    };
    public IEnumerable<Instruction> Opcodes
    {
        get
        {
            string filter = Environment.GetEnvironmentVariable(OpcodeFilterEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(filter))
            {
                foreach (Instruction opcode in AllSupportedOpcodes)
                {
                    yield return opcode;
                }

                yield break;
            }

            foreach (string name in filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Enum.TryParse(name, ignoreCase: true, out Instruction opcode) ||
                    !Enum.IsDefined(opcode) || opcode == Instruction.INVALID)
                {
                    throw new ArgumentException($"Unknown EVM opcode '{name}'.", OpcodeFilterEnvironmentVariable);
                }

                if (!IsSupportedOpcode(opcode))
                {
                    throw new ArgumentException($"EVM opcode '{name}' is not enabled by the selected benchmark fork.", OpcodeFilterEnvironmentVariable);
                }

                yield return opcode;
            }
        }
    }

    [ParamsSource(nameof(Opcodes))]
    public Instruction Opcode { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        (_stackBuffer, _stackOffset, _stackLength) = CreateStackBuffer();
        _gas = EthereumGasPolicy.FromULong((ulong)long.MaxValue);
        ConfigureExpectedOpcodeResults();

        // Pre-fill stack slots with unique values for DUP/SWAP tests
        for (int i = 0; i < ExtendedStackDepth; i++)
        {
            WriteStackSlot(i, new UInt256((ulong)(i + 1) * 0x0102030405060708UL));
        }

        // Create VM with opcode table - mirrors VirtualMachine.Warmup pattern
        IReleaseSpec spec = GetSpecForOpcode(Opcode);
        _vm = new BenchmarkVm(new NoOpBlockhashProvider(), MainnetSpecProvider.Instance, NullLogManager.Instance);
        _stateProvider = TestWorldStateFactory.CreateForTest(logManager: NullLogManager.Instance);
        _stateScope = _stateProvider.BeginScope(IWorldState.PreGenesis);

        Address address = Address.SystemUser;
        _stateProvider.CreateAccount(address, UInt256.One);
        _stateProvider.CreateAccount(CallTargetAddress, UInt256.Zero);
        _stateProvider.InsertCode(CallTargetAddress, CopySource, spec);
        if (Opcode is Instruction.SSTORE or Instruction.SLOAD or Instruction.TSTORE or Instruction.TLOAD)
        {
            InitializeDynamicStorageLocations(address);
        }
        if (IsCallOpcode(Opcode))
        {
            InitializeDynamicCallTargets(spec);
        }
        _stateProvider.Commit(spec);

        EthereumCodeInfoRepository codeInfoRepository = new(_stateProvider);
        _codeInfoRepository = codeInfoRepository;

        BlockHeader header = new(
            Keccak.Zero,
            Keccak.Zero,
            address,
            UInt256.One,
            MainnetSpecProvider.PragueActivation.BlockNumber,
            long.MaxValue,
            1UL,
            [],
            0,
            0);
        _vm.SetBlockExecutionContext(new BlockExecutionContext(header, spec, UInt256.Zero));
        _vm.SetTxExecutionContext(new TxExecutionContext(address, codeInfoRepository, null, 0));
        _vm.SetExecutionDependencies(_stateProvider, codeInfoRepository);

        // Create bytecode buffer for PUSH instructions (64 bytes of data after the opcode)
        byte[] bytecode = new byte[64];
        bytecode[0] = (byte)Instruction.JUMPDEST;
        for (int i = 0; i < bytecode.Length; i++)
        {
            if (i > 0)
            {
                bytecode[i] = (byte)(i + 1);
            }
        }

        _opcodeCode = (byte[])bytecode.Clone();
        _opcodeCode[0] = (byte)Opcode;
        if (Opcode is Instruction.DUPN or Instruction.SWAPN or Instruction.EXCHANGE)
        {
            _opcodeCode[1] = ExtendedStackImmediate;
        }
        else if (Opcode is Instruction.JUMP or Instruction.JUMPI)
        {
            // Keep the taken destination separate from the opcode under test.
            _opcodeCode[(int)JumpDestination] = (byte)Instruction.JUMPDEST;
        }
        _opcodeCodeInfo = new CodeInfo(_opcodeCode);

        ReadOnlyMemory<byte> inputData = Opcode == Instruction.CALLDATACOPY ? CopySource : default;
        _env = ExecutionEnvironment.Rent(
            codeInfo: _opcodeCodeInfo,
            executingAccount: address,
            caller: address,
            codeSource: address,
            callDepth: 0,
            value: 0,
            inputData: inputData);

        _vmState = VmState<EthereumGasPolicy>.RentTopLevel(
            _gas,
            ExecutionType.TRANSACTION,
            _env,
            new StackAccessTracker(),
            Snapshot.Empty);
        _vmState.InitializeStacks(_opcodeCodeInfo.ExecutionCodeSpan, out _);
        InitializeKeccakMemoryLocations();

        _vm.SetVmState(_vmState);
        _vm.SetTracer(NullTxTracer.Instance);
        if (Opcode == Instruction.RETURNDATACOPY)
        {
            _vm.ReturnDataBuffer = CopySource;
        }

        _opcodeHandlers = _vm.GetOpcodeHandlers<OffFlag, OffFlag>();
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] continuationHandlers =
            new delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[_opcodeHandlers.Length];
        for (int i = 0; i < DispatchEntries; i++)
            continuationHandlers[i] = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>)(
                delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)&CompleteOpcode;
        // A fast path that falls back runs the plain handler past the dispatch entries, which then completes.
        for (int i = DispatchEntries; i < continuationHandlers.Length; i++)
            continuationHandlers[i] = _opcodeHandlers[i];

        _continuationHandlersHandle = GCHandle.Alloc(continuationHandlers, GCHandleType.Pinned);
        // Safety: the handle pins the complete table until GlobalCleanup, and every entry has the
        // exact managed function-pointer signature expected by the production tail dispatcher.
        _continuationHandlers = (delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>*)
            _continuationHandlersHandle.AddrOfPinnedObject();

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_continuationHandlersHandle.IsAllocated)
            _continuationHandlersHandle.Free();
        _vmState?.Dispose();
        _env?.Dispose();
        _stateScope?.Dispose();
    }

    [Benchmark(OperationsPerInvoke = InnerCount)]
    public EvmExceptionType ExecuteOpcode()
    {
        if (RequiresPerRunLocationSetup(Opcode))
        {
            return ExecuteOpcodeWithPerRunRefresh();
        }

        if (RequiresIndependentBinaryInputs(Opcode))
        {
            return ExecuteOpcodeWithIndependentBinaryInputs();
        }

        return ExecuteOpcodeWithStackWalk();
    }

    private EvmExceptionType ExecuteOpcodeWithStackWalk()
    {
        EvmStack stack = new(_stackDepth, NullTxTracer.Instance, ref MemoryMarshal.GetReference(GetAlignedStackSpan()), _opcodeCodeInfo.ExecutionCodeSpan, _opcodeCodeInfo);
        stack.HoistInputData(_env.InputData.Span);
        EvmExceptionType result = EvmExceptionType.None;
        EthereumGasPolicy gas = _gas;
        DispatchState state = CreateDispatchState(ref gas);
        int remaining = InnerCount;
        while (remaining > 0)
        {
            int runs = Math.Min(remaining, _runsPerBatch);
            stack.Head = _stackDepth;

            for (int i = 0; i < runs; i++)
            {
                gas = _gas;
                result = ExecuteOpcodeHandler(ref stack, ref gas, ref state);
                DisposeNestedReturnFrame();
            }

            remaining -= runs;
        }

        return result;
    }

    private EvmExceptionType ExecuteOpcodeWithPerRunRefresh()
    {
        EvmStack stack = new(_stackDepth, NullTxTracer.Instance, ref MemoryMarshal.GetReference(GetAlignedStackSpan()), _opcodeCodeInfo.ExecutionCodeSpan, _opcodeCodeInfo);
        stack.HoistInputData(_env.InputData.Span);
        EvmExceptionType result = EvmExceptionType.None;
        EthereumGasPolicy gas = _gas;
        DispatchState state = CreateDispatchState(ref gas);
        for (int runIndex = 0; runIndex < InnerCount; runIndex++)
        {
            stack.Head = _stackDepth;
            PreparePerRunLocationSetup(runIndex);

            gas = _gas;
            result = ExecuteOpcodeHandler(ref stack, ref gas, ref state);
            DisposeNestedReturnFrame();
        }

        return result;
    }

    private EvmExceptionType ExecuteOpcodeWithIndependentBinaryInputs()
    {
        EvmStack stack = new(_stackDepth, NullTxTracer.Instance, ref MemoryMarshal.GetReference(GetAlignedStackSpan()), _opcodeCodeInfo.ExecutionCodeSpan, _opcodeCodeInfo);
        stack.HoistInputData(_env.InputData.Span);
        EvmExceptionType result = EvmExceptionType.None;
        EthereumGasPolicy gas = _gas;
        DispatchState state = CreateDispatchState(ref gas);
        int remaining = InnerCount;
        while (remaining > 0)
        {
            int runs = Math.Min(remaining, _runsPerBatch);
            int depth = SetupStackForIndependentBinaryRuns(Opcode, runs);
            for (int i = 0; i < runs; i++)
            {
                stack.Head = depth - (i * 2);

                gas = _gas;
                result = ExecuteOpcodeHandler(ref stack, ref gas, ref state);
                DisposeNestedReturnFrame();
            }

            remaining -= runs;
        }

        return result;
    }

    [IterationCleanup]
    public void CleanupStack()
    {
        _stateProvider.Reset(resetBlockChanges: true);
        StaticCodeCache.Instance.Clear();
    }

    [IterationSetup]
    public void SetupStackForOpcode()
    {
        _iterationId++;
        bool requiresPerRunRefresh = RequiresPerRunLocationSetup(Opcode);
        if (requiresPerRunRefresh)
        {
            _stackDepth = SetupStackForOpcode(Opcode, runs: 1);
            _runsPerBatch = InnerCount;

            // Pre-seed transient storage so internal collections are pre-sized,
            // eliminating hash map resize events during measurement.
            // TLOAD: keeps populated slots to measure real lookups.
            // TSTORE: resets after sizing so writes go to empty slots (first-write cost).
            if (Opcode is Instruction.TLOAD or Instruction.TSTORE)
            {
                PreSeedTransientStorageForIteration();
                if (Opcode is Instruction.TSTORE)
                {
                    _stateProvider.ResetTransient();
                }
            }

            return;
        }

        if (RequiresIndependentBinaryInputs(Opcode))
        {
            _runsPerBatch = Math.Min(InnerCount, EvmStack.MaxStackSize / 2);
            _stackDepth = _runsPerBatch * 2;
            return;
        }

        _stackDepth = SetupStackForOpcode(Opcode, InnerCount);
        _runsPerBatch = CalculateRunsPerBatch(Opcode, _stackDepth, InnerCount);
    }

    internal static bool TryEstimateOpcodeGas(Instruction opcode, out long gas)
    {
        EvmOpcodesBenchmark probe = new() { Opcode = opcode };
        try
        {
            probe.Setup();
            probe.SetupStackForOpcode();
            gas = probe.ExecuteOpcodeOnceForGas();
            return true;
        }
        catch
        {
            gas = 0;
            return false;
        }
        finally
        {
            probe.Cleanup();
        }
    }

    private static int CalculateRunsPerBatch(Instruction opcode, int depth, int requestedRuns)
    {
        if (requestedRuns <= 1)
        {
            return 1;
        }

        (int inputCount, int outputCount) = GetStackIo(opcode);
        int netChange = outputCount - inputCount;
        int maxRuns;

        if (netChange < 0)
        {
            int consumptionPerRun = -netChange;
            if (depth < inputCount)
            {
                return 1;
            }

            maxRuns = ((depth - inputCount) / consumptionPerRun) + 1;
        }
        else if (netChange > 0)
        {
            int maxHead = EvmStack.MaxStackSize - 1;
            int availableGrowth = maxHead - depth;
            if (availableGrowth < 0)
            {
                return 1;
            }

            maxRuns = availableGrowth / netChange;
        }
        else
        {
            maxRuns = requestedRuns;
        }

        return Math.Clamp(maxRuns, 1, requestedRuns);
    }

    private static (ushort InputCount, ushort OutputCount, ushort immediates) StackRequirements(Instruction instruction) => instruction switch
    {
        Instruction.STOP or Instruction.INVALID or Instruction.JUMPDEST => (0, 0, 0),
        Instruction.POP or Instruction.SELFDESTRUCT or Instruction.JUMP => (1, 0, 0),
        Instruction.ISZERO or Instruction.NOT or Instruction.CLZ or Instruction.BALANCE or Instruction.CALLDATALOAD
            or Instruction.EXTCODESIZE or Instruction.EXTCODEHASH or Instruction.BLOCKHASH or Instruction.MLOAD
            or Instruction.SLOAD or Instruction.BLOBHASH or Instruction.TLOAD => (1, 1, 0),
        Instruction.MSTORE or Instruction.MSTORE8 or Instruction.SSTORE or Instruction.LOG0 or Instruction.REVERT
            or Instruction.TSTORE or Instruction.RETURN or Instruction.JUMPI => (2, 0, 0),
        Instruction.CALLDATACOPY or Instruction.CODECOPY or Instruction.RETURNDATACOPY or Instruction.LOG1
            or Instruction.MCOPY => (3, 0, 0),
        Instruction.EXTCODECOPY or Instruction.LOG2 => (4, 0, 0),
        Instruction.LOG3 => (5, 0, 0),
        Instruction.LOG4 => (6, 0, 0),
        Instruction.ADDMOD or Instruction.MULMOD or Instruction.CREATE => (3, 1, 0),
        Instruction.CREATE2 => (4, 1, 0),
        Instruction.ADDRESS or Instruction.ORIGIN or Instruction.CALLER or Instruction.CALLVALUE
            or Instruction.CALLDATASIZE or Instruction.CODESIZE or Instruction.GASPRICE or Instruction.RETURNDATASIZE
            or Instruction.COINBASE or Instruction.TIMESTAMP or Instruction.NUMBER or Instruction.PREVRANDAO
            or Instruction.GASLIMIT or Instruction.CHAINID or Instruction.SELFBALANCE or Instruction.BASEFEE
            or Instruction.MSIZE or Instruction.GAS or Instruction.PC or Instruction.BLOBBASEFEE
            or Instruction.SLOTNUM => (0, 1, 0),
        Instruction.CALL or Instruction.DELEGATECALL or Instruction.STATICCALL or Instruction.CALLCODE => (6, 1, 0),
        >= Instruction.PUSH0 and <= Instruction.PUSH32 => (0, 1, (ushort)(instruction - Instruction.PUSH0)),
        >= Instruction.DUP1 and <= Instruction.DUP16 => ((ushort)(instruction - Instruction.DUP1 + 1), (ushort)(instruction - Instruction.DUP1 + 2), 0),
        >= Instruction.SWAP1 and <= Instruction.SWAP16 => ((ushort)(instruction - Instruction.SWAP1 + 2), (ushort)(instruction - Instruction.SWAP1 + 2), 0),
        // EIP-8024: the fixed 0x80 immediate decodes to a DUPN depth of 17.
        Instruction.DUPN => (17, 18, 1),
        Instruction.SWAPN or Instruction.EXCHANGE => (0, 0, 1),
        _ => Enum.IsDefined(instruction) ? ((ushort)2, (ushort)1, (ushort)0) : throw new NotImplementedException($"opcode {instruction} not implemented yet"),
    };

    private static (int InputCount, int OutputCount) GetStackIo(Instruction opcode) => opcode switch
    {
        Instruction.CALL or Instruction.CALLCODE => (7, 1),
        Instruction.DELEGATECALL or Instruction.STATICCALL => (6, 1),
        _ => (StackRequirements(opcode).InputCount, StackRequirements(opcode).OutputCount),
    };

    private int SetupStackForOpcode(Instruction opcode, int runs = 1)
    {
        switch (opcode)
        {
            case Instruction.ADDMOD:
            case Instruction.MULMOD:
                return SetupStackForTernaryRuns(runs, in TernaryOperandA, in TernaryOperandB, in StarkFieldModulus);

            case Instruction.SIGNEXTEND:
                return SetupStackForBinaryRuns(runs, in SignExtendPosition, in ValueA);

            case Instruction.BYTE:
                return SetupStackForBinaryRuns(runs, in BytePosition, in ValueA);

            case Instruction.SHL:
            case Instruction.SHR:
            case Instruction.SAR:
                return SetupStackForBinaryRuns(runs, in ShiftAmount, in ValueA);

            case Instruction.JUMP:
                WriteStackSlot(0, in JumpDestination);
                return 1;

            case Instruction.JUMPI:
                SetupStack2(in JumpDestination, in One);
                return 2;

            case Instruction.MLOAD:
                // The word holds its own offset, so every run in the chain loads the same word of active memory.
                _vmState.Memory.TrySave(in MemoryWordOffset, MemoryWordOffset.ToBigEndian());
                WriteStackSlot(0, in MemoryWordOffset);
                return 1;

            case Instruction.MSTORE:
                SetupStack2(in MemoryWordOffset, in ValueA);
                return 2;

            case Instruction.CALL:
            case Instruction.CALLCODE:
                SetupCallStack(hasValue: true);
                return 7;

            case Instruction.DELEGATECALL:
            case Instruction.STATICCALL:
                SetupCallStack(hasValue: false);
                return 6;

            case Instruction.DUPN:
            case Instruction.SWAPN:
            case Instruction.EXCHANGE:
                return ExtendedStackDepth;

            case Instruction.EXTCODECOPY:
                return SetupExtCodeCopyStack(runs);

            case Instruction.CALLDATACOPY:
            case Instruction.CODECOPY:
            case Instruction.RETURNDATACOPY:
            case Instruction.MCOPY:
                SetupStack3(in CopyDestinationOffset, in CopySourceOffset, in CopyLength);
                return 3;

            case Instruction.ADD:
            case Instruction.SUB:
            case Instruction.EXP:
            case Instruction.LT:
            case Instruction.GT:
            case Instruction.SLT:
            case Instruction.SGT:
            case Instruction.EQ:
            case Instruction.AND:
            case Instruction.OR:
            case Instruction.XOR:
                return SetupStackForBinaryRuns(runs);

            case Instruction.MUL:
                return SetupStackForBinaryRuns(runs, in MulOperandA, in MulOperandB);

            case Instruction.DIV:
            case Instruction.SDIV:
            case Instruction.MOD:
            case Instruction.SMOD:
                return SetupStackForBinaryRuns(runs, in DividendOperand, in DivisorOperand);

            default:
                return SetupGenericStack(opcode);
        }
    }

    private int SetupStackForBinaryRuns(int runs, in UInt256 first, in UInt256 second)
    {
        int effectiveRuns = Math.Clamp(runs, 1, EvmStack.MaxStackSize - 1);
        int depth = Math.Max(2, effectiveRuns + 1);
        for (int i = 0; i < depth; i++)
        {
            UInt256 value = (i & 1) == 0 ? second : first;
            WriteStackSlot(i, in value);
        }

        int top = depth - 1;
        WriteStackSlot(top - 1, in second);
        WriteStackSlot(top, in first);
        return depth;
    }

    private int SetupStackForBinaryRuns(int runs) => SetupStackForBinaryRuns(runs, in ValueA, in ValueB);

    private int SetupStackForTernaryRuns(int runs, in UInt256 first, in UInt256 second, in UInt256 modulus)
    {
        int effectiveRuns = Math.Clamp(runs, 1, (EvmStack.MaxStackSize - 1) / 2);
        int depth = Math.Max(3, (effectiveRuns * 2) + 1);
        int top = depth - 1;
        WriteStackSlot(top, in first);

        // For each chained ternary op run:
        // a = previous result (or initial first), b = constant second, m = constant modulus.
        for (int offset = 1; offset < depth; offset++)
        {
            int slot = top - offset;
            if ((offset & 1) == 1)
            {
                WriteStackSlot(slot, in second);
            }
            else
            {
                WriteStackSlot(slot, in modulus);
            }
        }

        return depth;
    }

    private int SetupExtCodeCopyStack(int runs)
    {
        int availableSlots = _stackLength / EvmStack.WordSize;
        int effectiveRuns = Math.Clamp(runs, 1, availableSlots / 4);
        int depth = Math.Max(4, effectiveRuns * 4);
        for (int run = 0; run < effectiveRuns; run++)
        {
            int slot = run * 4;
            WriteStackSlot(slot + 0, in CopyLength); // length
            WriteStackSlot(slot + 1, in CopySourceOffset); // sourceOffset
            WriteStackSlot(slot + 2, in CopyDestinationOffset); // memoryOffset
            WriteStackSlot(slot + 3, in CallTarget); // address (popped first)
        }

        return depth;
    }

    private static byte[] CreateCopySource()
    {
        byte[] source = EvmPooledMemoryBenchmarkHelper.CreatePayload(EvmPooledMemory.WordSize);
        source[0] = (byte)Instruction.STOP;
        return source;
    }

    private int SetupGenericStack(Instruction opcode)
    {
        int inputCount = StackRequirements(opcode).InputCount;
        for (int i = 0; i < inputCount; i++)
        {
            UInt256 value = new((ulong)(i + 1));
            WriteStackSlot(i, in value);
        }

        return inputCount;
    }

    private void SetupCallStack(bool hasValue) => SetupCallStack(hasValue, in CallTarget);

    private void SetupCallStack(bool hasValue, in UInt256 target)
    {
        // Stack order from top to bottom:
        // CALL/CALLCODE: gas, addr, value, inOffset, inLength, outOffset, outLength
        // DELEGATECALL/STATICCALL: gas, addr, inOffset, inLength, outOffset, outLength
        WriteStackSlot(0, UInt256.Zero); // outLength
        WriteStackSlot(1, UInt256.Zero); // outOffset
        WriteStackSlot(2, UInt256.Zero); // inLength
        WriteStackSlot(3, UInt256.Zero); // inOffset

        if (hasValue)
        {
            WriteStackSlot(4, UInt256.Zero); // value
            WriteStackSlot(5, in target); // addr
            WriteStackSlot(6, in CallGasLimit); // gas
        }
        else
        {
            WriteStackSlot(4, in target); // addr
            WriteStackSlot(5, in CallGasLimit); // gas
        }
    }

    private void SetupStack2(in UInt256 a, in UInt256 b)
    {
        WriteStackSlot(0, in b);
        WriteStackSlot(1, in a);
    }

    private long ExecuteOpcodeOnceForGas()
    {
        EvmStack stack = new(_stackDepth, NullTxTracer.Instance, ref MemoryMarshal.GetReference(GetAlignedStackSpan()), _opcodeCodeInfo.ExecutionCodeSpan, _opcodeCodeInfo);
        stack.HoistInputData(_env.InputData.Span);
        if (RequiresPerRunLocationSetup(Opcode))
        {
            stack.Head = _stackDepth;
            PreparePerRunLocationSetup(0);
        }
        else if (RequiresIndependentBinaryInputs(Opcode))
        {
            int depth = SetupStackForIndependentBinaryRuns(Opcode, runs: 1);
            stack.Head = depth;
        }
        else
        {
            stack.Head = _stackDepth;
        }

        EthereumGasPolicy gas = _gas;
        DispatchState state = CreateDispatchState(ref gas);
        _ = ExecuteOpcodeHandler(ref stack, ref gas, ref state);
        DisposeNestedReturnFrame();

        return (long)(_gas.Value - gas.Value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private DispatchState CreateDispatchState(scoped ref EthereumGasPolicy gas) => new()
    {
        // Safety: the dispatch chain is fully contained in each benchmark invocation, so the reference cannot outlive gas.
        Gas = ref Unsafe.AsRef(in gas),
        OpcodeHandlers = _continuationHandlers,
        Vm = _vm,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EvmExceptionType ExecuteOpcodeHandler(
        ref EvmStack stack,
        ref EthereumGasPolicy gas,
        scoped ref DispatchState state)
    {
        EvmExceptionType result = ((delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType>)(nint)_opcodeHandlers[(int)Opcode])(
            ref stack, gas.Value, ref state, 0, 0);
        if (result == _expectedResult || _hasAlternateExpectedResult && result == _alternateExpectedResult)
        {
            return result;
        }

        DisposeNestedReturnFrame();
        return ThrowUnexpectedOpcodeResult(Opcode, result);
    }

    private void ConfigureExpectedOpcodeResults()
    {
        _expectedResult = Opcode switch
        {
            Instruction.STOP or Instruction.RETURN or Instruction.SELFDESTRUCT => EvmExceptionType.Stop,
            Instruction.REVERT => EvmExceptionType.Revert,
            _ => EvmExceptionType.None,
        };
        _hasAlternateExpectedResult = IsChildFrameOpcode(Opcode);
        _alternateExpectedResult = EvmExceptionType.Suspend;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EvmExceptionType ThrowUnexpectedOpcodeResult(Instruction opcode, EvmExceptionType result) =>
        throw new InvalidOperationException($"Opcode {opcode} returned unexpected result {result}.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EvmExceptionType CompleteOpcode(
        ref EvmStack stack,
        ulong gas,
        ref DispatchState state,
        nint programCounter,
        nint opCodeCount)
    {
        state.Gas.Value = gas;
        return EvmExceptionType.None;
    }

    private void DisposeNestedReturnFrame()
    {
        if (_vm.ReturnData is VmState<EthereumGasPolicy> nestedFrame)
        {
            nestedFrame.Dispose();
            _vm.ReturnData = null;
        }
    }

    private void SetupStack3(in UInt256 a, in UInt256 b, in UInt256 c)
    {
        WriteStackSlot(0, in c);
        WriteStackSlot(1, in b);
        WriteStackSlot(2, in a);
    }

    private void InitializeDynamicStorageLocations(Address executingAddress)
    {
        _dynamicStorageKeys = new UInt256[DynamicStorageKeyCount];
        for (int i = 0; i < DynamicStorageKeyCount; i++)
        {
            UInt256 key = DynamicStorageBase + (UInt256)(ulong)i;
            _dynamicStorageKeys[i] = key;

            // Seed a larger storage keyspace so SLOAD/SSTORE do not benchmark an empty trie
            // or repeatedly hit the same small hot subset across benchmark iterations.
            UInt256 initialValue = (i & 1) == 0 ? ValueA : ValueB;
            _stateProvider.Set(new StorageCell(executingAddress, key), initialValue);
        }
    }

    private static ulong s_keccak;
    private void InitializeKeccakMemoryLocations()
    {
        _dynamicKeccakOffsets = new UInt256[InnerCount];
        Span<byte> word = stackalloc byte[KeccakWordSize];
        for (int i = 0; i < InnerCount; i++)
        {
            s_keccak++;
            UInt256 offset = (UInt256)(ulong)(i * KeccakWordSize);
            _dynamicKeccakOffsets[i] = offset;

            for (int b = 0; b < word.Length; b++)
            {
                word[b] = (byte)((i * 131 + b * 17 + 11) & 0xFF);
            }

            ulong adjust = s_keccak;
            ValueHash256 hash = ValueKeccak.Compute(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref adjust, 1)));

            word.Xor(hash.Bytes);

            _vmState.Memory.TrySave(in offset, word);
        }
    }

    /// <summary>
    /// Pre-populates transient storage with the keys that will be accessed in this iteration.
    /// For TLOAD, entries remain so reads hit populated slots.
    /// For TSTORE, the caller resets after this call so writes go to empty slots,
    /// but the internal collections retain their capacity (no resize events during measurement).
    /// </summary>
    private void PreSeedTransientStorageForIteration()
    {
        Address address = _env.ExecutingAccount;
        for (int i = 0; i < InnerCount; i++)
        {
            long sequence = ((long)_iterationId * InnerCount) + i;
            int index = (int)(sequence % _dynamicStorageKeys.Length);
            UInt256 key = _dynamicStorageKeys[index];
            StorageCell cell = new(address, key);
            _stateProvider.SetTransientState(in cell, ValueA);
        }
    }

    private static bool RequiresPerRunLocationSetup(Instruction opcode) => PerRunRefreshedOpcodes.Contains(opcode);

    private static bool[] CreateOpcodeSupport(IReleaseSpec spec)
    {
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers =
            VirtualMachine<EthereumGasPolicy>.GenerateOpcodeHandlers<OffFlag, OffFlag>(spec);
        bool[] supported = new bool[DispatchEntries];
        delegate*<ref EvmStack, ref EthereumGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> undefinedHandler =
            handlers[NeverDefinedOpcode];
        for (int i = 0; i < supported.Length; i++)
        {
            supported[i] = (nint)handlers[i] != (nint)undefinedHandler;
        }

        return supported;
    }

    private static bool IsSupportedOpcode(Instruction opcode)
    {
        if (opcode == Instruction.INVALID || !Enum.IsDefined(opcode))
        {
            return false;
        }

        bool[] support = IsExtendedStackOpcode(opcode) ? ExtendedStackOpcodeSupport : LatestOpcodeSupport;
        return support[(byte)opcode];
    }

    private static IReleaseSpec GetSpecForOpcode(Instruction opcode) =>
        IsExtendedStackOpcode(opcode) ? Amsterdam.Instance : Fork.GetLatest();

    private static bool IsCallOpcode(Instruction opcode) => opcode is Instruction.CALL
            or Instruction.CALLCODE
            or Instruction.DELEGATECALL
            or Instruction.STATICCALL;

    private static bool IsChildFrameOpcode(Instruction opcode) => IsCallOpcode(opcode)
        || opcode is Instruction.CREATE or Instruction.CREATE2;

    private static bool IsExtendedStackOpcode(Instruction opcode) =>
        opcode is Instruction.DUPN or Instruction.SWAPN or Instruction.EXCHANGE;

    private static bool RequiresIndependentBinaryInputs(Instruction opcode) => opcode is Instruction.MUL
            or Instruction.DIV
            or Instruction.SDIV
            or Instruction.MOD
            or Instruction.SMOD;

    private int SetupStackForIndependentBinaryRuns(Instruction opcode, int runs)
    {
        int effectiveRuns = Math.Clamp(runs, 1, EvmStack.MaxStackSize / 2);
        int depth = effectiveRuns * 2;
        GetIndependentBinaryOperands(opcode, out UInt256 first, out UInt256 second);
        for (int run = 0; run < effectiveRuns; run++)
        {
            int head = depth - (run * 2);
            WriteStackSlot(head - 1, in first);
            WriteStackSlot(head - 2, in second);
        }

        return depth;
    }

    private static void GetIndependentBinaryOperands(Instruction opcode, out UInt256 first, out UInt256 second)
    {
        if (opcode == Instruction.MUL)
        {
            first = MulOperandA;
            second = MulOperandB;
            return;
        }

        first = DividendOperand;
        second = DivisorOperand;
    }

    private void InitializeDynamicCallTargets(IReleaseSpec spec)
    {
        _dynamicCallTargets = new UInt256[DynamicCallTargetCount];
        for (int i = 0; i < DynamicCallTargetCount; i++)
        {
            ulong addressNumber = DynamicCallTargetBase + (ulong)i;
            UInt256 target = new(addressNumber);
            _dynamicCallTargets[i] = target;

            Address targetAddress = Address.FromNumber(addressNumber);
            _stateProvider.CreateAccount(targetAddress, UInt256.Zero);
            _stateProvider.InsertCode(targetAddress, CreateDynamicCallCode(i), spec);
        }
    }

    private static byte[] CreateDynamicCallCode(int index) =>
        // STOP halts immediately; trailing bytes make each code hash distinct.
        [
            (byte)Instruction.STOP,
            (byte)(index & 0xFF),
            (byte)((index >> 8) & 0xFF),
            (byte)((index * 31 + 17) & 0xFF),
            (byte)((index * 73 + 41) & 0xFF),
            (byte)Instruction.ADD,
            (byte)Instruction.POP,
        ];

    private void PreparePerRunLocationSetup(int runIndex)
    {
        long sequence = ((long)_iterationId * InnerCount) + runIndex;

        switch (Opcode)
        {
            case Instruction.KECCAK256:
                int keccakIndex = (int)(sequence % _dynamicKeccakOffsets.Length);
                UInt256 offset = _dynamicKeccakOffsets[keccakIndex];
                WriteStackSlot(0, in KeccakLength); // length
                WriteStackSlot(1, in offset); // offset (popped first)
                break;

            case Instruction.SLOAD:
            case Instruction.TLOAD:
                int loadStorageIndex = (int)(sequence % _dynamicStorageKeys.Length);
                UInt256 loadKey = _dynamicStorageKeys[loadStorageIndex];
                WriteStackSlot(0, in loadKey);
                break;

            case Instruction.SSTORE:
            case Instruction.TSTORE:
                int storeStorageIndex = (int)(sequence % _dynamicStorageKeys.Length);
                UInt256 storeKey = _dynamicStorageKeys[storeStorageIndex];
                UInt256 value = ((runIndex + _iterationId) & 1) == 0 ? ValueA : ValueB;
                WriteStackSlot(0, in value); // value (popped second)
                WriteStackSlot(1, in storeKey); // key (popped first)
                break;

            case Instruction.CALL:
            case Instruction.CALLCODE:
                int callStoreIndex = (int)(sequence % _dynamicCallTargets.Length);
                UInt256 callTarget = _dynamicCallTargets[callStoreIndex];
                SetupCallStack(hasValue: true, in callTarget);
                break;

            case Instruction.DELEGATECALL:
            case Instruction.STATICCALL:
                int delegateCallIndex = (int)(sequence % _dynamicCallTargets.Length);
                UInt256 delegateCallTarget = _dynamicCallTargets[delegateCallIndex];
                SetupCallStack(hasValue: false, in delegateCallTarget);
                break;
        }
    }

    /// <summary>
    /// Creates a pinned stack buffer and returns an aligned stack window matching VM execution.
    /// </summary>
    public static (byte[] Buffer, int Offset, int Size) CreateStackBuffer()
    {
        // EXTCODECOPY pops 4 values and pushes none; reserve enough slots for InnerCount runs.
        int slots = InnerCount * 4;
        if (slots < EvmStack.MaxStackSize)
        {
            slots = EvmStack.MaxStackSize;
        }

        int stackSize = slots * EvmStack.WordSize;
        byte[] buffer = GC.AllocateUninitializedArray<byte>(stackSize + EvmStack.WordSize, pinned: true);
        int offset = GetAlignmentOffset(buffer, EvmStack.WordSize);
        return (buffer, offset, stackSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> GetAlignedStackSpan()
        => _stackBuffer.AsSpan(_stackOffset, _stackLength);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteStackSlot(int slotIndex, in UInt256 value)
        => WriteStackSlot(GetAlignedStackSpan(), slotIndex, in value);

    /// <summary>
    /// Writes a UInt256 value to a stack slot in the layout the stack stores words in.
    /// </summary>
    private static void WriteStackSlot(Span<byte> buffer, int slotIndex, in UInt256 value)
    {
        Span<byte> slot = buffer.Slice(slotIndex * EvmStack.WordSize, EvmStack.WordSize);
        EvmStack.WriteUInt256ToSlot(ref MemoryMarshal.GetReference(slot), in value);
    }

    private unsafe static int GetAlignmentOffset(byte[] array, uint alignment)
    {
        nuint address = (nuint)(byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));
        uint mask = alignment - 1;
        return (int)((-(nint)address) & mask);
    }

    /// <summary>
    /// Subclass to access protected VirtualMachine members for benchmark setup.
    /// </summary>
    private class BenchmarkVm(IBlockhashProvider bhp, ISpecProvider sp, ILogManager lm)
        : VirtualMachine<EthereumGasPolicy>(bhp, sp, lm)
    {
        private static readonly FieldInfo CodeInfoRepositoryField =
            typeof(VirtualMachine<EthereumGasPolicy>)
                .GetField("_codeInfoRepository", BindingFlags.Instance | BindingFlags.NonPublic)!;

        public void SetVmState(VmState<EthereumGasPolicy> state) => VmState = state;
        public void SetTracer(ITxTracer tracer) => _txTracer = tracer;

        public void SetExecutionDependencies(IWorldState state, ICodeInfoRepository codeInfoRepository)
        {
            _worldState = state;
            CodeInfoRepositoryField.SetValue(this, codeInfoRepository);
        }
    }

    private class NoOpBlockhashProvider : IBlockhashProvider
    {
        public Hash256 GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec) => Keccak.Zero;
        public Task Prefetch(BlockHeader currentBlock, CancellationToken token) => Task.CompletedTask;
    }

    public class EvmOpcodesBenchmarkConfig : ManualConfig
    {
        public EvmOpcodesBenchmarkConfig()
        {
            int invocationCount = int.TryParse(Environment.GetEnvironmentVariable(InvocationCountEnvironmentVariable), out int configuredInvocationCount)
                && configuredInvocationCount > 0
                ? configuredInvocationCount
                : 1;

            // 2 process launches x 15 measurement iterations = 30 data points.
            // GcForce ensures a GC collection between iterations to reduce allocation noise.
            AddJob(Job.Default
                // BenchmarkDotNet 0.15.8 doesn't recognize .NET 11 and fails validating such a job, so it claims .NET 10
                // and the toolchain builds for net11.0. TODO: use the host runtime once BenchmarkDotNet 0.16.0 is released.
                .WithRuntime(CoreRuntime.Core10_0)
                .WithToolchain(CsProjCoreToolchain.From(new NetCoreAppSettings("net11.0", null, ".NET 11.0")))
                .WithGcForce(true)
                .WithEnvironmentVariable("DOTNET_GCServer", "1")
                .WithEnvironmentVariable("DOTNET_gcConcurrent", "0")
                .WithInvocationCount(invocationCount)
                .WithUnrollFactor(1)
                .WithLaunchCount(2)
                .WithWarmupCount(15)
                .WithIterationCount(15)
                // Drop both sides of the distribution; stabilises the median/P90 against
                // CI runner cold-start stalls and background-task interference.
                .WithOutlierMode(OutlierMode.RemoveAll));
            HideColumns(Column.Method);
            AddColumn(StatisticColumn.Min);
            AddColumn(StatisticColumn.Max);
            AddColumn(StatisticColumn.Median);
            AddColumn(StatisticColumn.P90);
            AddColumn(StatisticColumn.P95);
            AddColumnProvider(new EvmOpcodeGasColumnProvider());
        }
    }
}
