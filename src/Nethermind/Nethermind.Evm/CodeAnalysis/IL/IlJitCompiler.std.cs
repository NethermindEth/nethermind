// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;

namespace Nethermind.Evm.CodeAnalysis.IL;

/// <summary>How the IL JIT compiles an opcode.</summary>
internal enum IlJitOp : byte
{
    /// <summary>The frame is handed back to the interpreter before it.</summary>
    Unsupported,
    Push,
    Dup,
    Swap,
    Pop,
    JumpDest,
    Jump,
    JumpI,
    Pc,
    /// <summary>A checked body that reads the remaining gas, so it ends its block.</summary>
    Gas,
    /// <summary>A checked body, called once its block's gas and stack checks passed.</summary>
    Checked,
    /// <summary>MLOAD, MSTORE and MSTORE8: run inline where they need no expansion, else through the body within the region.</summary>
    MLoad,
    MStore,
    MStore8,
    /// <summary>A body that checks and charges for itself, called as the dispatch loop calls it.</summary>
    Unchecked,
    /// <summary>STOP, RETURN or REVERT.</summary>
    Terminator,
}

/// <summary>An operation the IL JIT computes in IL, on words it may hold in locals, instead of calling its checked body.</summary>
internal enum IlJitInline : byte
{
    None,
    Add,
    Sub,
    Lt,
    Gt,
    SLt,
    SGt,
    Eq,
    IsZero,
    And,
    Or,
    Xor,
    Not,
    /// <summary>Inline, by a constant shift or a run-time one.</summary>
    Shl,
    Shr,
    Sar,
    /// <summary>Inline only at a constant index; at a run-time one, the body runs.</summary>
    Byte,
    /// <summary>As <see cref="Byte"/>.</summary>
    SignExtend,
    /// <summary>Read in place where the input holds all 32 bytes; within a word of its end, through a call.</summary>
    CallDataLoad,
    /// <summary>The frame's own address, its caller's, or the value it was sent, read where the frame keeps it.</summary>
    Address,
    Caller,
    CallValue,
    // The opcode's own routine, called on copies of its operands.
    Mul,
    Div,
    SDiv,
    Mod,
    SMod,
    /// <summary>The routine runs only for a nonzero modulus; a zero one yields zero, as the body does.</summary>
    AddMod,
    MulMod,
}

/// <summary>The frame a compiled region runs on, and its registers that outlive one region.</summary>
/// <remarks>
/// A region takes it as its one argument besides the code: each argument holds a register for the whole region, which
/// its words then spill around, while a field costs a load where a fast path or an exit needs it.
/// </remarks>
internal unsafe ref struct IlJitFrame
{
    public VirtualMachine<EthereumGasPolicy> Vm;
    /// <summary>The frame's <see cref="EvmStack"/>, which a ref field cannot refer to.</summary>
    /// <remarks>
    /// The stack is a local of the dispatch loop, which calls <see cref="IlJitCode.Run"/> with it; regions only run within
    /// that call, so the address stays valid, and the GC never moves the thread's stack.
    /// </remarks>
    public void* Stack;
    /// <summary>The first byte of the stack's slots, as <see cref="EvmStack.StackBase"/>.</summary>
    public ref byte StackBase;
    public ref EthereumGasPolicy Gas;
    public ref nint ProgramCounter;
    /// <summary>Opcodes run since the offer.</summary>
    public nint Ops;
    /// <summary>The <see cref="Ops"/> at which the next jump polls for cancellation.</summary>
    public nint PollAt;
    /// <summary>The label a region starts at: its region in the upper half, its index in the lower.</summary>
    public int Entry;
}

/// <summary>One compiled region of a code.</summary>
internal delegate EvmExceptionType IlJitRegion(scoped ref IlJitFrame frame);

/// <summary>A code compiled for one body set: regions of IL, each a method, and the labels frames enter them at.</summary>
internal sealed class IlJitCode
{
    /// <summary>A region left for another; <see cref="IlJitFrame.Entry"/> holds the label.</summary>
    internal const EvmExceptionType CrossRegion = (EvmExceptionType)(int.MinValue + 16);

    /// <summary>A jump to the JUMPDEST that ends the code.</summary>
    internal const int End = -2;

    /// <summary>No label: the frame is handed back.</summary>
    internal const int NoLabel = -1;

    internal readonly OpcodeBodySet Bodies;

    /// <summary>The label of each program counter a frame can be offered at, or <see cref="NoLabel"/>.</summary>
    internal readonly int[] Entries;

    /// <summary>For each valid jump destination, the label after its JUMPDEST or <see cref="End"/>; <see cref="NoLabel"/> otherwise.</summary>
    internal readonly int[] JumpTargets;

    internal IlJitRegion[] Regions = [];

    /// <summary>The program counter of each label, by region and then by index in it.</summary>
    internal int[][] LabelPcs = [];

    /// <summary>Per region, 1 once the runtime compiled its method; frames only enter regions that are ready.</summary>
    /// <remarks>Read by regions too, which only continue into another region directly once it is ready.</remarks>
    internal int[] Ready = [];

    /// <summary>Per region, 1 once a frame wanted to enter it before it was ready; those are compiled first.</summary>
    private int[] _wanted = [];

    private int _readyCount;
    private int _next;

    /// <summary>Whether regions are left for <see cref="Prepare"/>; frames entering the code then keep it queued.</summary>
    internal volatile bool IsPartial = true;

    /// <summary>
    /// The opcodes frames of block processing ran in the code, aged as <see cref="IlJitState.Heat"/> is from
    /// <see cref="HeatEpoch"/>, with the state's heat when kept: making room for code hotter than this code per byte
    /// may evict it, and its regions are prepared in the order of it.
    /// </summary>
    /// <remarks>Counted without synchronization; a lost update only ages it sooner.</remarks>
    internal int Heat;
    internal int HeatEpoch;

    /// <summary>Whether <see cref="IlJitCache"/> no longer keeps the code; frames still running it finish.</summary>
    internal volatile bool IsEvicted;

    /// <summary>The state of the code this was compiled for, once kept by <see cref="IlJitCache"/>.</summary>
    internal IlJitState? Owner;

    internal IlJitCode(OpcodeBodySet bodies, int[] entries, int[] jumpTargets)
    {
        Bodies = bodies;
        Entries = entries;
        JumpTargets = jumpTargets;
    }

    internal void SetRegions(IlJitRegion[] regions, int[][] labelPcs)
    {
        Regions = regions;
        LabelPcs = labelPcs;
        Ready = new int[regions.Length];
        _wanted = new int[regions.Length];
        IsPartial = regions.Length > 0;
    }

    /// <summary>The heat as of <paramref name="epoch"/>.</summary>
    internal int HeatAt(int epoch) => IlJitHeat.Age(Heat, epoch - HeatEpoch);

    /// <summary>
    /// Has the runtime compile each region not ready yet, those frames wanted first, until all are ready, the code is
    /// evicted, the clock passes <paramref name="deadline"/>, a <see cref="Stopwatch"/> timestamp, or, if it
    /// <paramref name="yields"/>, a code hotter than it waits for the background compiler; a later call goes on from
    /// there. One thread at a time.
    /// </summary>
    /// <returns>Whether nothing is left to prepare: every region is ready or the code was evicted.</returns>
    internal bool Prepare(long deadline, bool yields)
    {
        IlJitFrame probe = new() { Entry = NoLabel };
        while (_readyCount < Regions.Length && !IsEvicted && Stopwatch.GetTimestamp() <= deadline)
        {
            if (yields && IlJitFrameCodeRunner.HasHotterJob(this))
                return false;

            int region = Array.IndexOf(_wanted, 1);
            if (region < 0 || Ready[region] != 0)
            {
                // A frame may want a region just as it becomes ready.
                if (region >= 0)
                    _wanted[region] = 0;
                while (Ready[_next] != 0)
                    _next++;
                region = _next;
            }

            // A label that is no label only compiles the method.
            Regions[region](ref probe);
            _wanted[region] = 0;
            Volatile.Write(ref Ready[region], 1);
            _readyCount++;
        }

        if (_readyCount == Regions.Length)
            IsPartial = false;
        return !IsPartial || IsEvicted;
    }

    /// <summary>
    /// Estimated memory held once every region is compiled, counted against <see cref="IlJitLimits.MaxLiveBytes"/>:
    /// per region its dynamic method, IL, resolver and machine code, plus lookup tables. This is not a measured
    /// allocation size or a bound on process working set.
    /// </summary>
    /// <remarks>
    /// Fitted to the working set compiled codes add, all regions compiled, measured on x64 over random programs of
    /// 100 B to 20 KB and 24 KB codes of single shapes (run-time shifts, arithmetic, jumps, memory, random bytes):
    /// the estimate is within 0.77x to 1.15x of what they added, and five times what straight-line pushes add.
    /// <c>IlJitDifferentialFuzzTests.Compiled_code_memory</c> repeats the measurement.
    /// </remarks>
    internal long Size;

    /// <summary>The IL emitted for the regions.</summary>
    internal long IlBytes;

    private const long BytesPerRegion = 16 * 1024;
    private const long BytesPerIlByte = 8;
    // Per byte of EVM code: the entry and jump tables (two ints) and what grows with the code rather than its IL.
    private const long BytesPerCodeByte = 64;

    internal static long EstimateSize(int regions, long ilBytes, int codeLength) =>
        BytesPerRegion * regions + BytesPerIlByte * ilBytes + BytesPerCodeByte * codeLength;

    /// <summary>What a code of <paramref name="codeLength"/> bytes typically holds compiled, before its IL is emitted.</summary>
    /// <remarks>Random programs emit about 24 bytes of IL per byte and a region per 400 bytes.</remarks>
    internal static long EstimateSize(int codeLength) => EstimateSize(1 + codeLength / 400, 24L * codeLength, codeLength);

    /// <summary>Runs a frame on the code; frames of block processing (<paramref name="heats"/>) heat it with the opcodes they run.</summary>
    internal unsafe EvmExceptionType Run(
        VirtualMachine<EthereumGasPolicy> vm,
        scoped ref EvmStack stack,
        scoped ref EthereumGasPolicy gas,
        ref nint programCounter,
        ref int opCodesSincePoll,
        bool cancelable,
        bool heats)
    {
        int entry = Entries[programCounter];
        if (entry < 0 || !IsReady(entry >> 16))
            return FrameCodeRunner<EthereumGasPolicy>.Declined;

        int interval = IlJitFrameCodeRunner.PollInterval;
        IlJitFrame frame = new()
        {
            Vm = vm,
            Stack = Unsafe.AsPointer(ref stack),
            StackBase = ref stack.StackBase,
            Gas = ref gas,
            ProgramCounter = ref programCounter,
            PollAt = cancelable ? interval : nint.MaxValue,
            Entry = entry,
        };
        IlJitRegion[] regions = Regions;
        EvmExceptionType result;
        while (true)
        {
            result = regions[frame.Entry >> 16](ref frame);
            if (result != CrossRegion)
                break;

            int region = frame.Entry >> 16;
            if (!IsReady(region))
            {
                // A region leaves for another with the frame written back whole, as the interpreter holds it at the label.
                programCounter = LabelPcs[region][frame.Entry & 0xFFFF];
                result = FrameCodeRunner<EthereumGasPolicy>.Declined;
                break;
            }
        }

        vm.OpCodeCount += (int)frame.Ops;
        if (heats)
            IlJitHeat.Count(this, frame.Ops);
        if (cancelable && result == FrameCodeRunner<EthereumGasPolicy>.Declined)
            opCodesSincePoll = (int)(frame.Ops - (frame.PollAt - interval));
        return result;
    }

    private bool IsReady(int region)
    {
        if (Volatile.Read(ref Ready[region]) != 0)
            return true;
        _wanted[region] = 1;
        return false;
    }

    /// <summary>The label a jump to the word at <paramref name="slot"/> lands on, <see cref="End"/>, or <see cref="NoLabel"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ResolveJump(int[] jumpTargets, ref byte slot) =>
        ResolveJumpWord(jumpTargets,
            Unsafe.ReadUnaligned<ulong>(ref slot),
            Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref slot, 8))
            | Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref slot, 16))
            | Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref slot, 24)));

    /// <summary>The label a jump lands on for a word with low limb <paramref name="low"/> and the others ORed into <paramref name="high"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ResolveJumpWord(int[] jumpTargets, ulong low, ulong high) =>
        high != 0 || low >= (ulong)jumpTargets.Length ? NoLabel : jumpTargets[(int)low];
}

/// <summary>Compiles EVM code to IL.</summary>
/// <remarks>
/// <para>
/// The code is cut into pieces: blocks of opcodes that need only a fixed gas charge and a stack bound (pushes, DUP,
/// SWAP, POP, PC, checked bodies, ending at most at one JUMP, JUMPI or GAS), a JUMPDEST, a call to an unchecked body,
/// a terminator, or a hand-back. A block checks once, at its start, that every opcode in it will find the stack and
/// the gas it needs, then charges all of it; if any check would fail, the frame is handed back at the block's start
/// and the interpreter faults where it would. Jumps branch within a region or leave it for the region of their target.
/// </para>
/// <para>
/// Regions keep each method small enough that the JIT optimizes it fully.
/// </para>
/// </remarks>
internal static class IlJitCompiler
{
    /// <summary>The opcodes at most in one region, one compiled method; the JIT optimizes larger methods worse and slower.</summary>
    internal const int MaxRegionInstructions = 128;

    /// <summary>The opcodes at most in one block.</summary>
    private const int MaxBlockInstructions = 128;

    private static readonly Type[] _regionParameters = [typeof(IlJitCode), typeof(IlJitFrame).MakeByRefType()];

    private static readonly Type[] _bodyParameters =
    [
        typeof(EvmStack).MakeByRefType(),
        typeof(EthereumGasPolicy).MakeByRefType(),
        typeof(VirtualMachine<EthereumGasPolicy>),
        typeof(nint).MakeByRefType(),
    ];

    private static readonly FieldInfo _head = typeof(EvmStack).GetField(nameof(EvmStack.Head))!;
    private static readonly FieldInfo _inputData = typeof(EvmStack).GetField(nameof(EvmStack.InputData), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo _inputDataLength = typeof(EvmStack).GetField(nameof(EvmStack.InputDataLength), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo _frameVm = typeof(IlJitFrame).GetField(nameof(IlJitFrame.Vm))!;
    private static readonly FieldInfo _frameStack = typeof(IlJitFrame).GetField(nameof(IlJitFrame.Stack))!;
    private static readonly FieldInfo _frameStackBase = typeof(IlJitFrame).GetField(nameof(IlJitFrame.StackBase))!;
    private static readonly FieldInfo _frameGas = typeof(IlJitFrame).GetField(nameof(IlJitFrame.Gas))!;
    private static readonly FieldInfo _frameProgramCounter = typeof(IlJitFrame).GetField(nameof(IlJitFrame.ProgramCounter))!;
    private static readonly MethodInfo _isSlotZero = typeof(EvmStack).GetMethod(nameof(EvmStack.IsSlotZero), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo _gasValue = typeof(EthereumGasPolicy).GetField(nameof(EthereumGasPolicy.Value))!;
    private static readonly FieldInfo _ops = typeof(IlJitFrame).GetField(nameof(IlJitFrame.Ops))!;
    private static readonly FieldInfo _pollAt = typeof(IlJitFrame).GetField(nameof(IlJitFrame.PollAt))!;
    private static readonly FieldInfo _entry = typeof(IlJitFrame).GetField(nameof(IlJitFrame.Entry))!;
    private static readonly FieldInfo _jumpTargets = typeof(IlJitCode).GetField(nameof(IlJitCode.JumpTargets), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo _readyRegions = typeof(IlJitCode).GetField(nameof(IlJitCode.Ready), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo _regionDelegates = typeof(IlJitCode).GetField(nameof(IlJitCode.Regions), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _invokeRegion = typeof(IlJitRegion).GetMethod(nameof(IlJitRegion.Invoke))!;
    private static readonly MethodInfo _resolveJump = typeof(IlJitCode).GetMethod(nameof(IlJitCode.ResolveJump), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _resolveJumpWord = typeof(IlJitCode).GetMethod(nameof(IlJitCode.ResolveJumpWord), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _poll = typeof(IlJitFrameCodeRunner).GetMethod(nameof(IlJitFrameCodeRunner.Poll), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _createWord = typeof(Vector256).GetMethod(nameof(Vector256.Create), [typeof(ulong), typeof(ulong), typeof(ulong), typeof(ulong)])!;
    private static readonly MethodInfo _createScalarWord = typeof(Vector256).GetMethod(nameof(Vector256.CreateScalar), [typeof(ulong)])!;
    private static readonly MethodInfo _reverseEndianness = typeof(BinaryPrimitives).GetMethod(nameof(BinaryPrimitives.ReverseEndianness), [typeof(ulong)])!;
    private static readonly MethodInfo _reverseEndianness32 = typeof(BinaryPrimitives).GetMethod(nameof(BinaryPrimitives.ReverseEndianness), [typeof(uint)])!;
    private static readonly FieldInfo[] _wordLimbs =
    [
        typeof(UInt256).GetField(nameof(UInt256.u0))!,
        typeof(UInt256).GetField(nameof(UInt256.u1))!,
        typeof(UInt256).GetField(nameof(UInt256.u2))!,
        typeof(UInt256).GetField(nameof(UInt256.u3))!,
    ];
    private static readonly MethodInfo _mul = typeof(EvmInstructions.OpMul).GetMethod(nameof(EvmInstructions.OpMul.Operation))!;
    private static readonly MethodInfo _div = typeof(EvmInstructions.OpDiv).GetMethod(nameof(EvmInstructions.OpDiv.Operation))!;
    private static readonly MethodInfo _sdiv = typeof(EvmInstructions.OpSDiv).GetMethod(nameof(EvmInstructions.OpSDiv.Operation))!;
    private static readonly MethodInfo _mod = typeof(EvmInstructions.OpMod).GetMethod(nameof(EvmInstructions.OpMod.Operation))!;
    private static readonly MethodInfo _smod = typeof(EvmInstructions.OpSMod).GetMethod(nameof(EvmInstructions.OpSMod.Operation))!;
    private static readonly MethodInfo _callDataTail = new CallDataRead(CallDataTail).Method;
    private static readonly MethodInfo _addMod = typeof(EvmInstructions.OpAddMod).GetMethod(nameof(EvmInstructions.OpAddMod.Operation))!;
    private static readonly MethodInfo _mulMod = typeof(EvmInstructions.OpMulMod).GetMethod(nameof(EvmInstructions.OpMulMod.Operation))!;
    private static readonly MethodInfo _activeWord = typeof(VirtualMachine<EthereumGasPolicy>).GetMethod(nameof(VirtualMachine<EthereumGasPolicy>.IlJitActiveWord), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _activeByte = typeof(VirtualMachine<EthereumGasPolicy>).GetMethod(nameof(VirtualMachine<EthereumGasPolicy>.IlJitActiveByte), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _wordOverwriteCost = typeof(VirtualMachine<EthereumGasPolicy>).GetMethod(nameof(VirtualMachine<EthereumGasPolicy>.IlJitWordOverwriteCost), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _commitWordOverwrite = typeof(VirtualMachine<EthereumGasPolicy>).GetMethod(nameof(VirtualMachine<EthereumGasPolicy>.IlJitCommitWordOverwrite), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _executingAccount = typeof(VirtualMachine<EthereumGasPolicy>).GetMethod(nameof(VirtualMachine<EthereumGasPolicy>.IlJitExecutingAccount), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _caller = typeof(VirtualMachine<EthereumGasPolicy>).GetMethod(nameof(VirtualMachine<EthereumGasPolicy>.IlJitCaller), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo _callValue = typeof(VirtualMachine<EthereumGasPolicy>).GetMethod(nameof(VirtualMachine<EthereumGasPolicy>.IlJitCallValue), BindingFlags.Static | BindingFlags.NonPublic)!;

    private static int _regionId;

    private readonly struct Decoded(int pc, byte opcode, IlJitOp op, int next)
    {
        public readonly int Pc = pc;
        public readonly byte Opcode = opcode;
        public readonly IlJitOp Op = op;
        /// <summary>The program counter after the opcode and its immediate, which may lie past the code.</summary>
        public readonly int Next = next;
    }

    private enum PieceKind : byte
    {
        Block,
        JumpDest,
        Call,
        Terminator,
        HandBack,
    }

    private struct Piece
    {
        public PieceKind Kind;
        public int First;
        public int End;
        public bool Labeled;
        public int Region;
        public int Label;
    }

    /// <summary>
    /// Emits the IL for <paramref name="codeInfo"/> and <paramref name="bodies"/>; <see langword="null"/> when there is
    /// nothing worth running compiled or emitting is still running at <paramref name="deadline"/>, a <see cref="Stopwatch"/>
    /// timestamp. No region runs until <see cref="IlJitCode.Prepare"/> has the runtime compile it.
    /// </summary>
    [RequiresDynamicCode("Emits IL.")]
    internal static IlJitCode? Compile(CodeInfo codeInfo, OpcodeBodySet bodies, long deadline)
    {
        ReadOnlySpan<byte> code = codeInfo.CodeSpan;
        if (code.Length == 0 || code.Length > IlJitLimits.MaxCodeSize)
            return null;

        IlJitOp[] ops = new IlJitOp[256];
        IlJitInline[] inline = new IlJitInline[256];
        for (int opcode = 0; opcode < ops.Length; opcode++)
        {
            ops[opcode] = Classify(bodies.Bodies[opcode], (byte)opcode);
            if (ops[opcode] == IlJitOp.Checked)
                inline[opcode] = ClassifyInline(bodies.Bodies[opcode], (byte)opcode);
        }

        List<Decoded> instructions = Decode(code, ops);
        List<Piece> pieces = Cut(instructions);
        int regionCount = AssignRegions(instructions, pieces);

        int[] entries = new int[code.Length];
        entries.AsSpan().Fill(IlJitCode.NoLabel);
        int[] labelsPerRegion = new int[regionCount];
        for (int i = 0; i < pieces.Count; i++)
        {
            Piece piece = pieces[i];
            if (!piece.Labeled)
                continue;
            piece.Label = (piece.Region << 16) | labelsPerRegion[piece.Region]++;
            pieces[i] = piece;
            entries[instructions[piece.First].Pc] = piece.Label;
        }

        int[][] labelPcs = new int[regionCount][];
        for (int region = 0; region < regionCount; region++)
            labelPcs[region] = new int[labelsPerRegion[region]];
        foreach (Piece piece in pieces)
        {
            if (piece.Labeled)
                labelPcs[piece.Region][piece.Label & 0xFFFF] = instructions[piece.First].Pc;
        }

        long[] bitmap = codeInfo.JumpDestinationBitmap;
        int[] jumpTargets = new int[code.Length];
        for (int destination = 0; destination < jumpTargets.Length; destination++)
        {
            jumpTargets[destination] = !JumpDestinationAnalyzer.IsJumpDestination(bitmap, destination) ? IlJitCode.NoLabel
                : destination + 1 == code.Length ? IlJitCode.End
                : entries[destination + 1];
        }

        IlJitCode compiled = new(bodies, entries, jumpTargets);
        byte[] bytes = code.ToArray();
        IlJitRegion[] regions = new IlJitRegion[regionCount];
        // Every method exists before any is emitted, so that a region can call the next directly.
        DynamicMethod[] methods = new DynamicMethod[regionCount];
        for (int region = 0; region < regionCount; region++)
        {
            methods[region] = new DynamicMethod($"evm_jit_{Interlocked.Increment(ref _regionId)}", typeof(EvmExceptionType), _regionParameters, typeof(IlJitCompiler).Module, skipVisibility: true)
            {
                InitLocals = false,
            };
        }

        long ilBytes = 0;
        int firstPiece = 0;
        for (int region = 0; region < regionCount; region++)
        {
            int endPiece = firstPiece;
            while (endPiece < pieces.Count && pieces[endPiece].Region == region)
                endPiece++;

            RegionEmitter emitter = new(compiled, bytes, bodies, inline, instructions, pieces, methods, region, labelsPerRegion[region]);
            regions[region] = emitter.Emit(firstPiece, endPiece, out int regionBytes);
            ilBytes += regionBytes;
            firstPiece = endPiece;
            if (Stopwatch.GetTimestamp() > deadline)
                return null;
        }

        compiled.SetRegions(regions, labelPcs);
        compiled.IlBytes = ilBytes;
        compiled.Size = IlJitCode.EstimateSize(regionCount, ilBytes, code.Length);

        return compiled;
    }

    private static IlJitOp Classify(OpcodeBody body, byte opcode)
    {
        IlJitOp op = VirtualMachine<EthereumGasPolicy>.ClassifyForIlJit(body);
        Instruction instruction = (Instruction)opcode;
        // The table maps each byte to its own body; anything else is not the opcode the JIT reimplements.
        bool consistent = op switch
        {
            IlJitOp.Push => instruction is >= Instruction.PUSH0 and <= Instruction.PUSH32,
            IlJitOp.Dup => instruction is >= Instruction.DUP1 and <= Instruction.DUP16 && body.StackInputs == instruction - Instruction.DUP1 + 1,
            IlJitOp.Swap => instruction is >= Instruction.SWAP1 and <= Instruction.SWAP16 && body.StackInputs == instruction - Instruction.SWAP1 + 2,
            IlJitOp.Pop => instruction == Instruction.POP,
            IlJitOp.JumpDest => instruction == Instruction.JUMPDEST,
            IlJitOp.Jump => instruction == Instruction.JUMP,
            IlJitOp.JumpI => instruction == Instruction.JUMPI,
            IlJitOp.Pc => instruction == Instruction.PC,
            IlJitOp.Gas => instruction == Instruction.GAS,
            IlJitOp.MLoad => instruction == Instruction.MLOAD,
            IlJitOp.MStore => instruction == Instruction.MSTORE,
            IlJitOp.MStore8 => instruction == Instruction.MSTORE8,
            _ => true,
        };
        return consistent ? op : IlJitOp.Unsupported;
    }

    private static IlJitInline ClassifyInline(OpcodeBody body, byte opcode)
    {
        IlJitInline op = VirtualMachine<EthereumGasPolicy>.InlineForIlJit(body);
        Instruction? expected = op switch
        {
            IlJitInline.Add => Instruction.ADD,
            IlJitInline.Sub => Instruction.SUB,
            IlJitInline.Lt => Instruction.LT,
            IlJitInline.Gt => Instruction.GT,
            IlJitInline.SLt => Instruction.SLT,
            IlJitInline.SGt => Instruction.SGT,
            IlJitInline.Eq => Instruction.EQ,
            IlJitInline.IsZero => Instruction.ISZERO,
            IlJitInline.And => Instruction.AND,
            IlJitInline.Or => Instruction.OR,
            IlJitInline.Xor => Instruction.XOR,
            IlJitInline.Not => Instruction.NOT,
            IlJitInline.Shl => Instruction.SHL,
            IlJitInline.Shr => Instruction.SHR,
            IlJitInline.Sar => Instruction.SAR,
            IlJitInline.Byte => Instruction.BYTE,
            IlJitInline.SignExtend => Instruction.SIGNEXTEND,
            IlJitInline.CallDataLoad => Instruction.CALLDATALOAD,
            IlJitInline.Address => Instruction.ADDRESS,
            IlJitInline.Caller => Instruction.CALLER,
            IlJitInline.CallValue => Instruction.CALLVALUE,
            IlJitInline.Mul => Instruction.MUL,
            IlJitInline.Div => Instruction.DIV,
            IlJitInline.SDiv => Instruction.SDIV,
            IlJitInline.Mod => Instruction.MOD,
            IlJitInline.SMod => Instruction.SMOD,
            IlJitInline.AddMod => Instruction.ADDMOD,
            IlJitInline.MulMod => Instruction.MULMOD,
            _ => null,
        };
        int inputs = op is IlJitInline.Address or IlJitInline.Caller or IlJitInline.CallValue ? 0
            : op is IlJitInline.IsZero or IlJitInline.Not or IlJitInline.CallDataLoad ? 1
            : op is IlJitInline.AddMod or IlJitInline.MulMod ? 3
            : 2;
        // As in Classify: only the opcode's own body, with the shape the inline code assumes.
        return expected is { } instruction && opcode == (byte)instruction && body.StackInputs == inputs && body.StackGrowth == 1 - inputs
            ? op
            : IlJitInline.None;
    }

    private static List<Decoded> Decode(ReadOnlySpan<byte> code, IlJitOp[] ops)
    {
        List<Decoded> instructions = [with(code.Length)];
        int pc = 0;
        while (pc < code.Length)
        {
            byte opcode = code[pc];
            int next = pc + 1;
            if (opcode is >= (byte)Instruction.PUSH1 and <= (byte)Instruction.PUSH32)
                next += opcode - (byte)Instruction.PUSH1 + 1;
            instructions.Add(new Decoded(pc, opcode, ops[opcode], next));
            pc = next;
        }

        return instructions;
    }

    private static bool IsBlockOp(IlJitOp op) =>
        op is IlJitOp.Push or IlJitOp.Dup or IlJitOp.Swap or IlJitOp.Pop or IlJitOp.Pc or IlJitOp.Checked or IlJitOp.Gas or IlJitOp.Jump or IlJitOp.JumpI
            or IlJitOp.MLoad or IlJitOp.MStore or IlJitOp.MStore8;

    private static List<Piece> Cut(List<Decoded> instructions)
    {
        List<Piece> pieces = [];
        // The frame starts at 0; it resumes after a call that suspended it, or after the interpreter ran an opcode
        // and suspended at a later one; and a jump lands after a JUMPDEST.
        bool labelNext = true;
        int i = 0;
        while (i < instructions.Count)
        {
            IlJitOp op = instructions[i].Op;
            int end = i + 1;
            PieceKind kind;
            bool labelAfter;
            switch (op)
            {
                case IlJitOp.Unsupported:
                    kind = PieceKind.HandBack;
                    labelAfter = true;
                    break;
                case IlJitOp.Unchecked:
                    kind = PieceKind.Call;
                    labelAfter = true;
                    break;
                case IlJitOp.Terminator:
                    kind = PieceKind.Terminator;
                    labelAfter = false;
                    break;
                case IlJitOp.JumpDest:
                    kind = PieceKind.JumpDest;
                    labelAfter = true;
                    break;
                default:
                    kind = PieceKind.Block;
                    labelAfter = false;
                    while (instructions[end - 1].Op is not (IlJitOp.Jump or IlJitOp.JumpI or IlJitOp.Gas) && end < instructions.Count)
                    {
                        IlJitOp next = instructions[end].Op;
                        if (!IsBlockOp(next) || (end - i >= MaxBlockInstructions && next is not (IlJitOp.Jump or IlJitOp.JumpI)))
                            break;
                        end++;
                    }

                    break;
            }

            pieces.Add(new Piece { Kind = kind, First = i, End = end, Labeled = labelNext, Label = IlJitCode.NoLabel });
            labelNext = labelAfter;
            i = end;
        }

        return pieces;
    }

    private static int AssignRegions(List<Decoded> instructions, List<Piece> pieces)
    {
        int region = 0;
        int count = 0;
        for (int i = 0; i < pieces.Count; i++)
        {
            Piece piece = pieces[i];
            int length = piece.End - piece.First;
            if (count > 0 && count + length > MaxRegionInstructions)
            {
                region++;
                count = 0;
            }

            // A region is entered at its first piece, by fall-through from the previous one.
            if (count == 0)
                piece.Labeled = true;
            piece.Region = region;
            count += length;
            pieces[i] = piece;
        }

        return region + 1;
    }

    /// <summary>Emits one region.</summary>
    /// <remarks>
    /// Locals hold the stack head, the gas and the opcode count; they are written back on every exit and around every
    /// body call. Within a block, pushes and pops move a compile-time offset from the head instead of the head.
    /// </remarks>
    [RequiresDynamicCode("Emits IL.")]
    private sealed class RegionEmitter
    {
        private readonly IlJitCode _code;
        private readonly byte[] _bytes;
        private readonly OpcodeBodySet _bodies;
        private readonly IlJitInline[] _inline;
        private readonly List<Decoded> _instructions;
        private readonly List<Piece> _pieces;
        private readonly int _region;
        private readonly DynamicMethod _method;
        private readonly DynamicMethod[] _methods;
        /// <summary>The stub that continues at each label of another region, by label.</summary>
        private readonly Dictionary<int, Label> _crossings = [];
        private readonly ILGenerator _il;
        /// <summary>The address of the slot at the stack head, as the block last synced it.</summary>
        private readonly LocalBuilder _topLocal;
        private readonly LocalBuilder _gasLocal;
        private readonly LocalBuilder _opsLocal;
        private readonly LocalBuilder _labelLocal;
        private readonly LocalBuilder _resultLocal;
        private readonly LocalBuilder _exitPcLocal;
        private readonly LocalBuilder _nextLocal;
        /// <summary>Scratch for the inline arithmetic: a partial sum and a carry, or the sign of a shifted word.</summary>
        private readonly LocalBuilder _sumLocal;
        private readonly LocalBuilder _carryLocal;
        /// <summary>Scratch for a shift by a run-time amount: the bits left once whole limbs are shifted.</summary>
        private LocalBuilder? _shiftLocal;
        private readonly Label _exit;
        private readonly Label _crossExit;
        /// <summary>The exit that hands back to the dispatch loop at the counter in the exit local.</summary>
        private readonly Label _handBackExit;
        private readonly Label[] _pieceLabels;
        private readonly Label[] _switchTable;
        private readonly int[] _labelPieces;
        private readonly Dictionary<int, Label> _handBacks = [];
        private Label? _leaveAtNext;
        private Label? _handBackAtNext;
        private readonly List<(Label Label, Action Emit)> _stubs = [];
        /// <summary>The block's head, in words above the top local.</summary>
        private int _headOffset;
        private int _pendingOps;
        /// <summary>The gas the block charged up front for the instruction being emitted and every one after it.</summary>
        private ulong _chargeRemaining;
        /// <summary>The JUMPDEST gas a block that ends in a jump keeps in hand beyond its charge.</summary>
        private ulong _jumpReserve;
        /// <summary>The memory a fast path reads or writes, once it has been found active and initialized.</summary>
        private LocalBuilder? _memoryLocal;
        /// <summary>UInt256 operands and result for an opcode's own routine.</summary>
        private readonly LocalBuilder?[] _wordLocals = new LocalBuilder?[4];

        /// <summary>The most words a block holds in locals before it writes them all back to the stack.</summary>
        /// <remarks>Keeps a region well within the JIT's limit on tracked locals.</remarks>
        private const int MaxLiveQuads = 40;
        /// <summary>Indexes <see cref="_values"/> by head offset, which the block's stack checks keep within the stack's size.</summary>
        private const int ValueBias = EvmStack.MaxStackSize + 1;
        /// <summary>
        /// Where the word at each head offset is, while a block runs; offsets outside [<see cref="_low"/>, <see cref="_high"/>]
        /// hold their own word in their own slot.
        /// </summary>
        private readonly Value[] _values = new Value[2 * ValueBias + 1];
        /// <summary>Four ulong locals each, least significant limb first; the first <see cref="_quadsUsed"/> are taken.</summary>
        private readonly List<LocalBuilder[]> _quads = [];
        private int _quadsUsed;
        private int _low;
        private int _high = -1;

        public RegionEmitter(IlJitCode code, byte[] bytes, OpcodeBodySet bodies, IlJitInline[] inline, List<Decoded> instructions, List<Piece> pieces, DynamicMethod[] methods, int region, int labels)
        {
            _code = code;
            _bytes = bytes;
            _bodies = bodies;
            _inline = inline;
            _instructions = instructions;
            _pieces = pieces;
            _region = region;
            _methods = methods;
            _method = methods[region];
            _il = _method.GetILGenerator();
            _topLocal = _il.DeclareLocal(typeof(byte).MakeByRefType());
            _gasLocal = _il.DeclareLocal(typeof(ulong));
            _opsLocal = _il.DeclareLocal(typeof(nint));
            _labelLocal = _il.DeclareLocal(typeof(int));
            _resultLocal = _il.DeclareLocal(typeof(int));
            _exitPcLocal = _il.DeclareLocal(typeof(nint));
            _nextLocal = _il.DeclareLocal(typeof(nint));
            _sumLocal = _il.DeclareLocal(typeof(ulong));
            _carryLocal = _il.DeclareLocal(typeof(ulong));
            _exit = _il.DefineLabel();
            _crossExit = _il.DefineLabel();
            _handBackExit = _il.DefineLabel();
            _pieceLabels = new Label[pieces.Count];
            _switchTable = new Label[labels];
            _labelPieces = new int[labels];
        }

        public IlJitRegion Emit(int firstPiece, int endPiece, out int ilBytes)
        {
            for (int i = firstPiece; i < endPiece; i++)
            {
                _pieceLabels[i] = _il.DefineLabel();
                if (_pieces[i].Labeled)
                {
                    _switchTable[_pieces[i].Label & 0xFFFF] = _pieceLabels[i];
                    _labelPieces[_pieces[i].Label & 0xFFFF] = i;
                }
            }

            EmitPrologue();
            for (int i = firstPiece; i < endPiece; i++)
            {
                _il.MarkLabel(_pieceLabels[i]);
                EmitPiece(i, endPiece);
            }

            // A stub may add stubs of its own.
            for (int i = 0; i < _stubs.Count; i++)
            {
                _il.MarkLabel(_stubs[i].Label);
                _stubs[i].Emit();
            }

            EmitEpilogue();
            ilBytes = _il.ILOffset;
            return _method.CreateDelegate<IlJitRegion>(_code);
        }

        private void EmitPrologue()
        {
            Label start = _il.DefineLabel();
            Label hub = _il.DefineLabel();
            Label unknown = _il.DefineLabel();

            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, _entry);
            _il.Emit(OpCodes.Stloc, _labelLocal);
            _il.Emit(OpCodes.Ldloc, _labelLocal);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Bge, start);
            // A probe that only compiles the method.
            _il.Emit(OpCodes.Ldc_I4, (int)FrameCodeRunner<EthereumGasPolicy>.Declined);
            _il.Emit(OpCodes.Ret);

            _il.MarkLabel(start);
            LoadTop();
            LoadGasPolicy();
            _il.Emit(OpCodes.Ldfld, _gasValue);
            _il.Emit(OpCodes.Stloc, _gasLocal);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, _ops);
            _il.Emit(OpCodes.Stloc, _opsLocal);

            // The hub: every entry and every jump whose target is only known at run time dispatches through it.
            _il.MarkLabel(hub);
            _hub = hub;
            _il.Emit(OpCodes.Ldloc, _labelLocal);
            _il.Emit(OpCodes.Ldc_I4_S, (byte)16);
            _il.Emit(OpCodes.Shr);
            _il.Emit(OpCodes.Ldc_I4, _region);
            _il.Emit(OpCodes.Bne_Un, _crossExit);
            _il.Emit(OpCodes.Ldloc, _labelLocal);
            _il.Emit(OpCodes.Ldc_I4, 0xFFFF);
            _il.Emit(OpCodes.And);
            _il.Emit(OpCodes.Switch, _switchTable);
            _il.MarkLabel(unknown);
            _il.Emit(OpCodes.Newobj, typeof(InvalidOperationException).GetConstructor(Type.EmptyTypes)!);
            _il.Emit(OpCodes.Throw);
        }

        private Label _hub;

        private void EmitEpilogue()
        {
            _il.MarkLabel(_handBackExit);
            LoadInt32((int)FrameCodeRunner<EthereumGasPolicy>.Declined);
            _il.Emit(OpCodes.Stloc, _resultLocal);
            _il.Emit(OpCodes.Br, _exit);

            // A jump to a label of another region known only at run time continues there as a static one does,
            // through the region's delegate.
            _il.MarkLabel(_crossExit);
            EmitCrossing(() => _il.Emit(OpCodes.Ldloc, _labelLocal), LoadLabelRegion, () =>
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldfld, _regionDelegates);
                LoadLabelRegion();
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Tailcall);
                _il.Emit(OpCodes.Callvirt, _invokeRegion);
                _il.Emit(OpCodes.Ret);
            });

            _il.MarkLabel(_exit);
            StoreHead(0);
            LoadGasPolicy();
            _il.Emit(OpCodes.Ldloc, _gasLocal);
            _il.Emit(OpCodes.Stfld, _gasValue);
            LoadProgramCounterRef();
            _il.Emit(OpCodes.Ldloc, _exitPcLocal);
            _il.Emit(OpCodes.Stind_I);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldloc, _opsLocal);
            _il.Emit(OpCodes.Stfld, _ops);
            _il.Emit(OpCodes.Ldloc, _resultLocal);
            _il.Emit(OpCodes.Ret);
        }

        private void EmitPiece(int index, int endPiece)
        {
            Piece piece = _pieces[index];
            Decoded first = _instructions[piece.First];
            switch (piece.Kind)
            {
                case PieceKind.HandBack:
                    EmitExit(FrameCodeRunner<EthereumGasPolicy>.Declined, first.Pc);
                    return;
                case PieceKind.Terminator:
                    EmitBodyCall(first, terminates: true);
                    return;
                case PieceKind.Call:
                    EmitBodyCall(first, terminates: false);
                    break;
                case PieceKind.JumpDest:
                    _il.Emit(OpCodes.Ldloc, _gasLocal);
                    LoadUInt64(_bodies.Bodies[first.Opcode].FixedGas);
                    _il.Emit(OpCodes.Blt_Un, HandBackAt(first.Pc));
                    SubtractGas(_bodies.Bodies[first.Opcode].FixedGas);
                    _pendingOps++;
                    FlushOps();
                    break;
                default:
                    if (!EmitBlock(piece))
                        return;
                    break;
            }

            EmitFallThrough(index, endPiece);
        }

        /// <summary>Continues at the piece after <paramref name="index"/>, in this region or another, or at the end of the code.</summary>
        private void EmitFallThrough(int index, int endPiece)
        {
            if (index + 1 < endPiece)
                return;

            if (index + 1 < _pieces.Count)
            {
                _il.Emit(OpCodes.Br, CrossTo(_pieces[index + 1].Label));
                return;
            }

            // Past the code the padding holds STOP, which the interpreter does not count as an opcode.
            Piece last = _pieces[index];
            EmitExit(EvmExceptionType.Stop, _instructions[last.End - 1].Next + 1);
        }

        /// <returns>Whether control falls through past the block.</returns>
        private bool EmitBlock(Piece piece)
        {
            int growth = 0;
            int lowest = 0;
            int highest = int.MaxValue;
            ulong charge = 0;
            bool endsInJump = false;
            for (int i = piece.First; i < piece.End; i++)
            {
                Decoded instruction = _instructions[i];
                (int inputs, int stackGrowth, ulong gas) = Shape(instruction);
                lowest = Math.Max(lowest, inputs - growth);
                if (stackGrowth > 0)
                    highest = Math.Min(highest, EvmStack.MaxStackSize - 1 - stackGrowth - growth);
                growth += stackGrowth;
                charge += gas;
                endsInJump |= instruction.Op is IlJitOp.Jump or IlJitOp.JumpI;
            }

            Label handBack = HandBackAt(_instructions[piece.First].Pc);
            if (lowest > 0)
            {
                LoadStackBound(lowest);
                _il.Emit(OpCodes.Blt_Un, handBack);
            }

            if (highest != int.MaxValue)
            {
                LoadStackBound(highest);
                _il.Emit(OpCodes.Bgt_Un, handBack);
            }

            // A jump's target JUMPDEST is charged with it, so its gas must be there too.
            ulong required = charge + (endsInJump ? GasCostOf.JumpDest : 0);
            if (required > 0)
            {
                _il.Emit(OpCodes.Ldloc, _gasLocal);
                LoadUInt64(required);
                _il.Emit(OpCodes.Blt_Un, handBack);
                SubtractGas(charge);
            }

            _chargeRemaining = charge;
            _jumpReserve = endsInJump ? GasCostOf.JumpDest : 0;
            for (int i = piece.First; i < piece.End; i++)
            {
                Decoded instruction = _instructions[i];
                bool beforeJump = i + 1 < piece.End && _instructions[i + 1].Op is IlJitOp.Jump or IlJitOp.JumpI;
                ulong own = Shape(instruction).Gas;
                // Bounds the locals a region holds words in; writing them all back is always allowed.
                if (_quadsUsed > MaxLiveQuads)
                    SpillAll();

                switch (instruction.Op)
                {
                    case IlJitOp.Push:
                        PushValue(Value.Constant(ReadImmediate(instruction)));
                        _pendingOps++;
                        // Untraced PUSH2 polls after itself, or after the JUMP or JUMPI it runs fused with.
                        if (instruction.Opcode == (byte)Instruction.PUSH2 && !beforeJump)
                        {
                            // A poll past the code leaves the region there, with the frame as the interpreter holds it.
                            if (instruction.Next >= _bytes.Length)
                                Sync();
                            else
                                FlushOps();
                            EmitPoll(instruction.Next);
                        }

                        break;
                    case IlJitOp.Dup:
                        PushValue(Get(_headOffset - (instruction.Opcode - (byte)Instruction.DUP1 + 1)));
                        _pendingOps++;
                        break;
                    case IlJitOp.Swap:
                        {
                            int top = _headOffset - 1;
                            int other = top - (instruction.Opcode - (byte)Instruction.SWAP1 + 1);
                            Value topValue = Get(top);
                            Set(top, Get(other));
                            Set(other, topValue);
                            _pendingOps++;
                            break;
                        }
                    case IlJitOp.Pop:
                        _headOffset--;
                        _pendingOps++;
                        break;
                    case IlJitOp.Pc:
                        PushValue(Value.Constant(new UInt256Limbs((ulong)instruction.Pc, 0, 0, 0)));
                        _pendingOps++;
                        break;
                    case IlJitOp.Checked:
                        if (!TryEmitInline(_inline[instruction.Opcode]))
                            EmitCheckedCall(instruction);
                        _pendingOps++;
                        break;
                    case IlJitOp.Gas:
                        EmitCheckedCall(instruction);
                        _pendingOps++;
                        break;
                    case IlJitOp.MLoad:
                        EmitMLoad(instruction);
                        _pendingOps++;
                        break;
                    case IlJitOp.MStore:
                    case IlJitOp.MStore8:
                        EmitMStore(instruction);
                        _pendingOps++;
                        break;
                    case IlJitOp.Jump:
                        FlushOps();
                        EmitJump(instruction, pops: 1, fused: false);
                        return false;
                    case IlJitOp.JumpI:
                        FlushOps();
                        EmitJump(instruction, pops: 2, fused: i > piece.First && _instructions[i - 1].Opcode == (byte)Instruction.PUSH2);
                        break;
                }

                _chargeRemaining -= own;
            }

            Sync();
            return true;
        }

        /// <summary>Calls a checked body, its gas and stack checked with its block, on the stack it reads and writes.</summary>
        private void EmitCheckedCall(Decoded instruction)
        {
            OpcodeBody body = _bodies.Bodies[instruction.Opcode];
            SpillAll();
            // The body reads the head from the stack; the block's own copy stays where it is.
            StoreHead(_headOffset);
            if (instruction.Op == IlJitOp.Gas)
            {
                LoadGasPolicy();
                _il.Emit(OpCodes.Ldloc, _gasLocal);
                _il.Emit(OpCodes.Stfld, _gasValue);
            }

            EmitCall(body, instruction.Pc);
            _il.Emit(OpCodes.Pop);
            _headOffset += body.StackGrowth;
            ResetValues();
        }

        private (int Inputs, int Growth, ulong Gas) Shape(Decoded instruction)
        {
            OpcodeBody body = _bodies.Bodies[instruction.Opcode];
            return instruction.Op switch
            {
                IlJitOp.Push => (0, 1, instruction.Opcode == (byte)Instruction.PUSH2 ? GasCostOf.VeryLow : body.FixedGas),
                IlJitOp.Jump => (1, -1, GasCostOf.Jump),
                IlJitOp.JumpI => (2, -2, GasCostOf.JumpI),
                IlJitOp.MLoad => (1, 0, GasCostOf.VeryLow),
                IlJitOp.MStore or IlJitOp.MStore8 => (2, -2, GasCostOf.VeryLow),
                _ => (body.StackInputs, body.StackGrowth, body.FixedGas),
            };
        }

        /// <summary>MLOAD where the word is active and initialized memory, which needs nothing but its static gas.</summary>
        private void EmitMLoad(Decoded instruction)
        {
            int top = _headOffset - 1;
            Value offset = Operand(top);
            BlockView before = BeginSlowPath(out Label slow);
            BranchIfNotOffset(offset, slow);
            LocalBuilder memory = MemoryLocal();
            LoadVm();
            LoadLimb(offset, 0);
            _il.Emit(OpCodes.Call, _activeWord);
            _il.Emit(OpCodes.Stloc, memory);
            BranchIfNull(memory, slow);

            // Memory holds the word big-endian: the most significant limb first.
            int quad = NewQuad();
            for (int limb = 0; limb < 4; limb++)
            {
                LoadMemoryAddress(memory, (3 - limb) * sizeof(ulong));
                _il.Emit(OpCodes.Unaligned, (byte)1);
                _il.Emit(OpCodes.Ldind_I8);
                _il.Emit(OpCodes.Call, _reverseEndianness);
                StoreLimb(quad, limb);
            }

            Set(top, Value.Word(quad, NoSlot));
            EndSlowPath(slow, before, instruction, result: quad);
        }

        /// <summary>
        /// CALLDATALOAD: the input's 32 bytes at the offset where it holds them all, the bytes left zero-padded where it
        /// ends within the word, and zero at or past its end.
        /// </summary>
        private Value EmitCallDataLoad(Value offset)
        {
            int quad = NewQuad();
            Label zero = _il.DefineLabel();
            Label tail = _il.DefineLabel();
            Label done = _il.DefineLabel();
            // The input is shorter than int.MaxValue bytes, so any wider offset is past its end, and one that fits a
            // uint plus a word cannot wrap.
            BranchIfNotOffset(offset, zero);
            LoadLimb(offset, 0);
            LoadInputLength();
            _il.Emit(OpCodes.Bge_Un, zero);
            LoadLimb(offset, 0);
            LoadUInt64(EvmStack.WordSize);
            _il.Emit(OpCodes.Add);
            LoadInputLength();
            _il.Emit(OpCodes.Bgt_Un, tail);

            LocalBuilder input = MemoryLocal();
            LoadStack();
            _il.Emit(OpCodes.Ldfld, _inputData);
            LoadLimb(offset, 0);
            _il.Emit(OpCodes.Conv_U);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, input);
            // The input holds the word big-endian, as memory does: the most significant limb first.
            for (int limb = 0; limb < 4; limb++)
            {
                LoadMemoryAddress(input, (3 - limb) * sizeof(ulong));
                _il.Emit(OpCodes.Unaligned, (byte)1);
                _il.Emit(OpCodes.Ldind_I8);
                _il.Emit(OpCodes.Call, _reverseEndianness);
                StoreLimb(quad, limb);
            }

            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(tail);
            LocalBuilder word = WordLocal(0);
            LoadStack();
            LoadLimb(offset, 0);
            _il.Emit(OpCodes.Ldloca, word);
            _il.Emit(OpCodes.Call, _callDataTail);
            for (int limb = 0; limb < 4; limb++)
            {
                _il.Emit(OpCodes.Ldloca, word);
                _il.Emit(OpCodes.Ldfld, _wordLimbs[limb]);
                StoreLimb(quad, limb);
            }

            _il.Emit(OpCodes.Br, done);

            _il.MarkLabel(zero);
            for (int limb = 0; limb < 4; limb++)
            {
                LoadUInt64(0);
                StoreLimb(quad, limb);
            }

            _il.MarkLabel(done);
            return Value.Word(quad, NoSlot);
        }

        /// <summary>ADDRESS or CALLER: the address's 20 bytes, big-endian, in the low limbs of a word.</summary>
        private Value EmitAddress(MethodInfo address)
        {
            int quad = NewQuad();
            LocalBuilder bytes = MemoryLocal();
            LoadVm();
            _il.Emit(OpCodes.Call, address);
            _il.Emit(OpCodes.Stloc, bytes);
            // Bytes 12 to 19 are the least significant limb, 4 to 11 the next, 0 to 3 the low half of the one after.
            for (int limb = 0; limb < 2; limb++)
            {
                LoadMemoryAddress(bytes, 12 - limb * sizeof(ulong));
                _il.Emit(OpCodes.Unaligned, (byte)1);
                _il.Emit(OpCodes.Ldind_I8);
                _il.Emit(OpCodes.Call, _reverseEndianness);
                StoreLimb(quad, limb);
            }

            LoadMemoryAddress(bytes, 0);
            _il.Emit(OpCodes.Unaligned, (byte)1);
            _il.Emit(OpCodes.Ldind_U4);
            _il.Emit(OpCodes.Call, _reverseEndianness32);
            _il.Emit(OpCodes.Conv_U8);
            StoreLimb(quad, 2);
            LoadUInt64(0);
            StoreLimb(quad, 3);
            return Value.Word(quad, NoSlot);
        }

        /// <summary>CALLVALUE: the value the frame was sent.</summary>
        private Value EmitCallValue()
        {
            int quad = NewQuad();
            LocalBuilder word = WordLocal(0);
            LoadVm();
            _il.Emit(OpCodes.Call, _callValue);
            _il.Emit(OpCodes.Ldobj, typeof(UInt256));
            _il.Emit(OpCodes.Stloc, word);
            for (int limb = 0; limb < 4; limb++)
            {
                _il.Emit(OpCodes.Ldloca, word);
                _il.Emit(OpCodes.Ldfld, _wordLimbs[limb]);
                StoreLimb(quad, limb);
            }

            return Value.Word(quad, NoSlot);
        }

        /// <summary>Loads the length of the frame's input as an unsigned 64-bit value.</summary>
        private void LoadInputLength()
        {
            LoadStack();
            _il.Emit(OpCodes.Ldfld, _inputDataLength);
            _il.Emit(OpCodes.Conv_U8);
        }

        /// <summary>
        /// MSTORE where the word needs no clearing and no new backing, and its expansion gas leaves the static gas of the
        /// rest of the block; or MSTORE8 where the byte is active and initialized memory. Anywhere else the body runs.
        /// </summary>
        private void EmitMStore(Decoded instruction)
        {
            int top = _headOffset - 1;
            Value offset = Operand(top);
            Value value = Operand(top - 1);
            BlockView before = BeginSlowPath(out Label slow);
            BranchIfNotOffset(offset, slow);
            LocalBuilder memory = MemoryLocal();
            if (instruction.Op == IlJitOp.MStore8)
            {
                LoadVm();
                LoadLimb(offset, 0);
                _il.Emit(OpCodes.Call, _activeByte);
                _il.Emit(OpCodes.Stloc, memory);
                BranchIfNull(memory, slow);
                _il.Emit(OpCodes.Ldloc, memory);
                LoadLimb(value, 0);
                _il.Emit(OpCodes.Conv_U1);
                _il.Emit(OpCodes.Stind_I1);
            }
            else
            {
                // The gas local is already short of the static gas of this opcode and the rest of the block, so an
                // expansion it covers, beyond the JUMPDEST gas a block that ends in a jump keeps in hand, leaves them all
                // paid for, as the dispatch loop would charge them in turn; a cost of ulong.MaxValue, memory that needs
                // clearing or new backing, is never covered. The gas local holds at least the reserve throughout the
                // block: its check required it, and every fast and slow path that charges within the block leaves it.
                LoadVm();
                LoadLimb(offset, 0);
                _il.Emit(OpCodes.Call, _wordOverwriteCost);
                _il.Emit(OpCodes.Stloc, _sumLocal);
                _il.Emit(OpCodes.Ldloc, _gasLocal);
                if (_jumpReserve != 0)
                {
                    LoadUInt64(_jumpReserve);
                    _il.Emit(OpCodes.Sub);
                }

                _il.Emit(OpCodes.Ldloc, _sumLocal);
                _il.Emit(OpCodes.Blt_Un, slow);
                _il.Emit(OpCodes.Ldloc, _gasLocal);
                _il.Emit(OpCodes.Ldloc, _sumLocal);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Stloc, _gasLocal);
                LoadVm();
                LoadLimb(offset, 0);
                _il.Emit(OpCodes.Call, _commitWordOverwrite);
                _il.Emit(OpCodes.Stloc, memory);
                for (int limb = 0; limb < 4; limb++)
                {
                    LoadMemoryAddress(memory, (3 - limb) * sizeof(ulong));
                    LoadLimb(value, limb);
                    _il.Emit(OpCodes.Call, _reverseEndianness);
                    _il.Emit(OpCodes.Unaligned, (byte)1);
                    _il.Emit(OpCodes.Stind_I8);
                }
            }

            _headOffset -= 2;
            EndSlowPath(slow, before, instruction, result: -1);
        }

        /// <summary>Branches to <paramref name="target"/> unless <paramref name="offset"/> is at most <see cref="uint.MaxValue"/>.</summary>
        private void BranchIfNotOffset(Value offset, Label target)
        {
            if (offset.Kind == ValueKind.Constant)
            {
                if (!offset.IsSmall || offset.Bits.U0 > uint.MaxValue)
                    _il.Emit(OpCodes.Br, target);
                return;
            }

            LoadLimb(offset, 0);
            LoadInt32(32);
            _il.Emit(OpCodes.Shr_Un);
            if (offset.Kind != ValueKind.Small)
            {
                LoadOrOfLimbs(offset, 1);
                _il.Emit(OpCodes.Or);
            }

            _il.Emit(OpCodes.Brtrue, target);
        }

        private void BranchIfNull(LocalBuilder reference, Label target)
        {
            _il.Emit(OpCodes.Ldloc, reference);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Conv_U);
            _il.Emit(OpCodes.Beq, target);
        }

        private void LoadMemoryAddress(LocalBuilder memory, int bytes)
        {
            _il.Emit(OpCodes.Ldloc, memory);
            if (bytes != 0)
            {
                LoadNint(bytes);
                _il.Emit(OpCodes.Add);
            }
        }

        private LocalBuilder MemoryLocal() => _memoryLocal ??= _il.DeclareLocal(typeof(byte).MakeByRefType());

        /// <summary>Where a block holds its words, as <see cref="_values"/> and its bounds record them, with its counters.</summary>
        private readonly record struct BlockView(Value[] Values, int Low, int High, int HeadOffset, int QuadsUsed, int PendingOps, ulong Charge);

        private BlockView CaptureView() => new(
            _high >= _low ? _values.AsSpan(_low + ValueBias, _high - _low + 1).ToArray() : [],
            _low, _high, _headOffset, _quadsUsed, _pendingOps, _chargeRemaining);

        /// <remarks>Only stubs, which come after every block, put a view back.</remarks>
        private void RestoreView(BlockView view)
        {
            ResetValues();
            view.Values.CopyTo(_values.AsSpan(view.Low + ValueBias));
            _low = view.Low;
            _high = view.High;
            _headOffset = view.HeadOffset;
            _quadsUsed = view.QuadsUsed;
        }

        /// <summary>
        /// Starts an opcode with an inline fast path, whose operands are in locals or constants; <paramref name="slow"/>
        /// leads to its body.
        /// </summary>
        /// <remarks>
        /// The slow path writes every word to its own slot, so every offset still reading its word from another slot
        /// loads it first, on both paths.
        /// </remarks>
        private BlockView BeginSlowPath(out Label slow)
        {
            for (int offset = _low; offset < _headOffset; offset++)
            {
                if (_values[offset + ValueBias].Kind == ValueKind.Slot)
                    Load(_values[offset + ValueBias].Slot);
            }

            slow = _il.DefineLabel();
            return CaptureView();
        }

        /// <summary>
        /// Ends the fast path of <paramref name="instruction"/>, which left the block's view as it is now, and emits its
        /// slow path: every word of the block written to its slot, then the region's shared tail for the opcode, which
        /// calls the body with the gas the block charged for it and the rest of the block given back, charges the rest
        /// again and comes back here, where the word the body left on top, if it has a <paramref name="result"/> quad, is
        /// read into it.
        /// </summary>
        /// <remarks>
        /// A memory body reads and writes no slot but its operands', and <see cref="BeginSlowPath"/> loaded each word
        /// any other offset read from those slots, so every other offset's word is where the fast path left it.
        /// </remarks>
        private void EndSlowPath(Label slow, BlockView before, Decoded instruction, int result)
        {
            Label join = _il.DefineLabel();
            _il.MarkLabel(join);
            // The slow path wrote every slot below the head, so a word in locals can only still be in its own.
            for (int offset = _low; offset <= _high; offset++)
            {
                Value value = _values[offset + ValueBias];
                if (value.Kind == ValueKind.Word && value.Slot != offset && value.Slot != NoSlot)
                    _values[offset + ValueBias] = Value.Word(value.Quad, NoSlot);
            }

            Label back = result >= 0 ? _il.DefineLabel() : join;
            int index = SlowTailJoins(instruction, out List<Label> joins);
            int site = joins.Count;
            joins.Add(back);
            AddStub(slow, () =>
            {
                RestoreView(before);
                int top = _headOffset - 1;
                // With every word in its slot, the stack after the body is the frame as the dispatch loop holds it.
                Spill(_headOffset);
                StoreHead(_headOffset);
                LoadUInt64(before.Charge);
                _il.Emit(OpCodes.Stloc, _slowChargeLocal!);
                LoadNint(before.PendingOps + 1);
                _il.Emit(OpCodes.Stloc, _slowOpsLocal!);
                LoadInt32(site);
                _il.Emit(OpCodes.Stloc, _slowJoinLocal!);
                LoadNint(instruction.Pc + 1);
                _il.Emit(OpCodes.Stloc, _nextLocal);
                _il.Emit(OpCodes.Br, _slowTails[index].Label);
                if (result >= 0)
                {
                    _il.MarkLabel(back);
                    for (int limb = 0; limb < 4; limb++)
                    {
                        LoadSlotAddress(top, limb * sizeof(ulong));
                        _il.Emit(OpCodes.Ldind_I8);
                        StoreLimb(result, limb);
                    }

                    _il.Emit(OpCodes.Br, join);
                }

                _headOffset = 0;
                ResetValues();
            });
        }

        /// <summary>The shared slow path tails of this region, one per opcode and jump reserve.</summary>
        private readonly List<(byte Opcode, ulong JumpReserve, Label Label, List<Label> Joins)> _slowTails = [];
        private LocalBuilder? _slowChargeLocal;
        private LocalBuilder? _slowOpsLocal;
        private LocalBuilder? _slowJoinLocal;

        /// <summary>The index of the shared tail for <paramref name="instruction"/> in this block, with the labels it returns to.</summary>
        /// <remarks>
        /// A site enters it with every word in its slot and the head stored, the gas its block charged in the charge local,
        /// the opcodes its block ran with this one in the opcode local, the counter past it in the next local, and the
        /// index of its label in <paramref name="joins"/> in the join local.
        /// </remarks>
        private int SlowTailJoins(Decoded instruction, out List<Label> joins)
        {
            for (int i = 0; i < _slowTails.Count; i++)
            {
                if (_slowTails[i].Opcode == instruction.Opcode && _slowTails[i].JumpReserve == _jumpReserve)
                {
                    joins = _slowTails[i].Joins;
                    return i;
                }
            }

            _slowChargeLocal ??= _il.DeclareLocal(typeof(ulong));
            _slowOpsLocal ??= _il.DeclareLocal(typeof(nint));
            _slowJoinLocal ??= _il.DeclareLocal(typeof(int));
            Label label = _il.DefineLabel();
            List<Label> labels = [];
            ulong own = Shape(instruction).Gas;
            ulong jumpReserve = _jumpReserve;
            OpcodeBody body = _bodies.Bodies[instruction.Opcode];
            _slowTails.Add((instruction.Opcode, jumpReserve, label, labels));
            AddStub(label, () =>
            {
                _il.Emit(OpCodes.Ldloc, _gasLocal);
                _il.Emit(OpCodes.Ldloc, _slowChargeLocal!);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _gasLocal);
                LoadGasPolicy();
                _il.Emit(OpCodes.Ldloc, _gasLocal);
                _il.Emit(OpCodes.Stfld, _gasValue);
                EmitCallAtNext(body);
                _il.Emit(OpCodes.Stloc, _resultLocal);
                LoadGasPolicy();
                _il.Emit(OpCodes.Ldfld, _gasValue);
                _il.Emit(OpCodes.Stloc, _gasLocal);
                Label failed = _il.DefineLabel();
                Label starved = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _resultLocal);
                _il.Emit(OpCodes.Brtrue, failed);
                // The rest of the block, and the target JUMPDEST of a jump that ends it, must still be paid for.
                _il.Emit(OpCodes.Ldloc, _gasLocal);
                _il.Emit(OpCodes.Ldloc, _slowChargeLocal!);
                LoadUInt64(own - jumpReserve);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Blt_Un, starved);
                _il.Emit(OpCodes.Ldloc, _gasLocal);
                _il.Emit(OpCodes.Ldloc, _slowChargeLocal!);
                LoadUInt64(own);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Stloc, _gasLocal);
                _il.Emit(OpCodes.Ldloc, _slowJoinLocal!);
                _il.Emit(OpCodes.Switch, labels.ToArray());

                // The body failed, which ends the frame; or it left too little gas for the rest of the block, which the
                // dispatch loop then runs, on the stack the body left.
                _il.MarkLabel(failed);
                LoadTop();
                AddSlowOps();
                _il.Emit(OpCodes.Br, LeaveAtNext());
                _il.MarkLabel(starved);
                LoadTop();
                AddSlowOps();
                _il.Emit(OpCodes.Br, HandBackAtNext());
            });
            joins = labels;
            return _slowTails.Count - 1;
        }

        private void AddSlowOps()
        {
            _il.Emit(OpCodes.Ldloc, _opsLocal);
            _il.Emit(OpCodes.Ldloc, _slowOpsLocal!);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _opsLocal);
        }

        /// <summary>
        /// Calls <paramref name="operation"/>, the opcode's own routine, on <paramref name="operands"/>, the top word
        /// first, into the four locals of <paramref name="quad"/>.
        /// </summary>
        /// <remarks>
        /// The routines take their operands by <see langword="in"/> and only read them, so a word still in a slot is
        /// passed in place. Any other is copied to a word local with one store, which the routine's wide loads can
        /// forward from where four limb stores could not.
        /// </remarks>
        private void EmitOperation(MethodInfo operation, int quad, ReadOnlySpan<Value> operands)
        {
            for (int i = 0; i < operands.Length; i++)
            {
                Value operand = operands[i];
                if (operand.Slot != NoSlot)
                    continue;
                _il.Emit(OpCodes.Ldloca, WordLocal(i));
                if (operand.Kind == ValueKind.Small)
                {
                    LoadLimb(operand, 0);
                    _il.Emit(OpCodes.Call, _createScalarWord);
                }
                else
                {
                    for (int limb = 0; limb < 4; limb++)
                        LoadLimb(operand, limb);
                    _il.Emit(OpCodes.Call, _createWord);
                }

                _il.Emit(OpCodes.Stobj, typeof(Vector256<ulong>));
            }

            for (int i = 0; i < operands.Length; i++)
            {
                if (operands[i].Slot != NoSlot)
                    LoadSlotAddress(operands[i].Slot, 0);
                else
                    _il.Emit(OpCodes.Ldloca, WordLocal(i));
            }

            LocalBuilder result = WordLocal(operands.Length);
            _il.Emit(OpCodes.Ldloca, result);
            _il.Emit(OpCodes.Call, operation);
            for (int limb = 0; limb < 4; limb++)
            {
                _il.Emit(OpCodes.Ldloca, result);
                _il.Emit(OpCodes.Ldfld, _wordLimbs[limb]);
                StoreLimb(quad, limb);
            }
        }

        private LocalBuilder WordLocal(int index) => _wordLocals[index] ??= _il.DeclareLocal(typeof(UInt256));

        /// <summary>ADDMOD or MULMOD, which leave zero for a zero modulus without running the routine, as their body does.</summary>
        private Value EmitModular(MethodInfo operation, Value a, Value b, Value modulus)
        {
            if (modulus.Kind == ValueKind.Constant && modulus.Bits.IsZero)
                return Value.Constant(default);

            int quad = NewQuad();
            if (modulus.Kind == ValueKind.Constant)
            {
                EmitOperation(operation, quad, [a, b, modulus]);
                return Value.Word(quad, NoSlot);
            }

            Label nonzero = _il.DefineLabel();
            Label done = _il.DefineLabel();
            LoadOrOfLimbs(modulus, 0);
            _il.Emit(OpCodes.Brtrue, nonzero);
            for (int limb = 0; limb < 4; limb++)
            {
                LoadUInt64(0);
                StoreLimb(quad, limb);
            }

            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(nonzero);
            EmitOperation(operation, quad, [a, b, modulus]);
            _il.MarkLabel(done);
            return Value.Word(quad, NoSlot);
        }

        /// <summary>
        /// A JUMP or JUMPI, popping <paramref name="pops"/> words, that ends its block. A constant destination is resolved
        /// here; one only known at run time dispatches through the hub.
        /// </summary>
        private void EmitJump(Decoded jump, int pops, bool fused)
        {
            ulong jumpGas = pops == 1 ? GasCostOf.Jump : GasCostOf.JumpI;
            int height = _headOffset;
            int kept = height - pops;
            // The words under the jump's go to the stack; its own stay where they are, written only where it hands back.
            Spill(kept);
            Value destination = Get(height - 1);
            Value condition = pops == 2 ? Get(height - 2) : default;
            Label notTaken = default;
            if (pops == 2)
            {
                notTaken = _il.DefineLabel();
                BranchIfZero(condition, notTaken);
            }

            if (destination.Kind == ValueKind.Constant)
            {
                if (destination.Bits.TryGetDestination(_bytes.Length, out int target) && _code.JumpTargets[target] != IlJitCode.NoLabel)
                {
                    AdjustHead(kept);
                    SubtractGas(GasCostOf.JumpDest);
                    AddOps(2);
                    EmitPoll(target + 1);
                    EmitTransfer(_code.JumpTargets[target]);
                }
                else
                {
                    // The interpreter fails the jump itself, on the frame as it holds it before the jump.
                    StoreJumpWords(height, pops, destination, condition);
                    AdjustHead(height);
                    RefundAndHandBack(jumpGas, jump.Pc);
                }
            }
            else
            {
                Label noLabel = _il.DefineLabel();
                ResolveJump(destination);
                _il.Emit(OpCodes.Blt, noLabel);
                AdjustHead(kept);
                SubtractGas(GasCostOf.JumpDest);
                AddOps(2);
                EmitPoll(int.MaxValue);
                _il.Emit(OpCodes.Br, _hub);
                AddStub(noLabel, () =>
                {
                    StoreJumpWords(height, pops, destination, condition);
                    AdjustHead(height);
                    EmitUnresolvedJump(jumpGas, jump.Pc, pops);
                });
            }

            if (pops == 2)
            {
                _il.MarkLabel(notTaken);
                AdjustHead(kept);
                AddOps(1);
                if (fused)
                    EmitPoll(jump.Next);
            }

            _headOffset = 0;
            ResetValues();
        }

        /// <summary>Writes a jump's destination and condition to the stack, where they are not there already.</summary>
        private void StoreJumpWords(int height, int pops, Value destination, Value condition)
        {
            StoreIfNeeded(height - 1, destination);
            if (pops == 2)
                StoreIfNeeded(height - 2, condition);
        }

        /// <summary>Branches to <paramref name="target"/> when <paramref name="condition"/> is zero.</summary>
        private void BranchIfZero(Value condition, Label target)
        {
            switch (condition.Kind)
            {
                case ValueKind.Constant:
                    if (condition.Bits.IsZero)
                        _il.Emit(OpCodes.Br, target);
                    break;
                case ValueKind.Slot:
                    LoadSlotAddress(condition.Slot, 0);
                    _il.Emit(OpCodes.Call, _isSlotZero);
                    _il.Emit(OpCodes.Brtrue, target);
                    break;
                default:
                    LoadOrOfLimbs(condition, 0);
                    _il.Emit(OpCodes.Brfalse, target);
                    break;
            }
        }

        /// <summary>Loads the label <paramref name="destination"/> lands on into the label local, then compares it with zero.</summary>
        private void ResolveJump(Value destination)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldfld, _jumpTargets);
            if (destination.Kind == ValueKind.Slot)
            {
                LoadSlotAddress(destination.Slot, 0);
                _il.Emit(OpCodes.Call, _resolveJump);
            }
            else
            {
                LoadLimb(destination, 0);
                LoadOrOfLimbs(destination, 1);
                _il.Emit(OpCodes.Call, _resolveJumpWord);
            }

            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, _labelLocal);
            _il.Emit(OpCodes.Ldc_I4_0);
        }

        /// <summary>Loads the OR of the limbs of <paramref name="value"/> from limb <paramref name="first"/> up.</summary>
        private void LoadOrOfLimbs(Value value, int first)
        {
            LoadLimb(value, first);
            for (int limb = first + 1; limb < 4; limb++)
            {
                LoadLimb(value, limb);
                _il.Emit(OpCodes.Or);
            }
        }

        // The block's view of the stack. Each head offset holds its own word in its own slot until an opcode moves or
        // computes one: a DUP or SWAP then records the slot the word is in, a PUSH its constant, an inline operation the
        // locals it wrote. A slot's word is loaded into locals the first time an operation reads it. Anything that reads
        // the stack itself, a body or a hand-back, first has every word written to its own slot.

        private Value Get(int offset)
        {
            Value value = _values[offset + ValueBias];
            return value.Kind == ValueKind.InPlace ? Value.InSlot(offset) : value;
        }

        private void Set(int offset, Value value)
        {
            _values[offset + ValueBias] = value.Kind == ValueKind.Slot && value.Slot == offset ? default : value;
            _low = Math.Min(_low, offset);
            _high = Math.Max(_high, offset);
        }

        private void PushValue(Value value)
        {
            Set(_headOffset, value);
            _headOffset++;
        }

        /// <summary>The word at <paramref name="offset"/>, in locals or a constant.</summary>
        private Value Operand(int offset)
        {
            Value value = Get(offset);
            return value.Kind == ValueKind.Slot ? Load(value.Slot) : value;
        }

        /// <summary>Loads the word in <paramref name="slot"/> into locals, which every offset holding it then refers to.</summary>
        private Value Load(int slot)
        {
            int quad = NewQuad();
            LocalBuilder[] limbs = _quads[quad];
            for (int limb = 0; limb < 4; limb++)
            {
                LoadSlotAddress(slot, limb * sizeof(ulong));
                _il.Emit(OpCodes.Ldind_I8);
                _il.Emit(OpCodes.Stloc, limbs[limb]);
            }

            Value word = Value.Word(quad, slot);
            for (int offset = Math.Min(_low, slot); offset < _headOffset; offset++)
            {
                Value value = Get(offset);
                if (value.Kind == ValueKind.Slot && value.Slot == slot)
                    Set(offset, word);
            }

            return word;
        }

        /// <summary>Writes every word below head offset <paramref name="end"/> to its own slot.</summary>
        /// <remarks>
        /// Words read from slots are loaded first, as the writes may overwrite those slots; the words from
        /// <paramref name="end"/> up stay where they are, so none of their slots is written.
        /// </remarks>
        private void Spill(int end)
        {
            for (int offset = _low; offset < _headOffset; offset++)
            {
                Value value = _values[offset + ValueBias];
                if (value.Kind == ValueKind.Slot)
                    Load(value.Slot);
            }

            for (int offset = _low; offset < end; offset++)
            {
                StoreIfNeeded(offset, Get(offset));
                _values[offset + ValueBias] = default;
            }
        }

        /// <summary>Writes every word to its own slot, leaving the block's head where it is.</summary>
        private void SpillAll()
        {
            Spill(_headOffset);
            ResetValues();
        }

        /// <summary>Marks every offset as holding its own word in its own slot, which frees every local.</summary>
        private void ResetValues()
        {
            for (int offset = _low; offset <= _high; offset++)
                _values[offset + ValueBias] = default;
            _low = _headOffset;
            _high = _headOffset - 1;
            _quadsUsed = 0;
        }

        /// <summary>Writes <paramref name="value"/> to the slot at <paramref name="offset"/> unless the slot already holds it.</summary>
        /// <remarks>
        /// A word loaded from its own slot is still there: a slot is only written when the word at its offset is
        /// written, and every body call or hand-back writes them all first.
        /// </remarks>
        private void StoreIfNeeded(int offset, Value value)
        {
            switch (value.Kind)
            {
                case ValueKind.Slot:
                    Debug.Assert(value.Slot == offset, "A word read from another slot is loaded before any write.");
                    return;
                case ValueKind.Word when value.Slot == offset:
                    return;
                case ValueKind.Word:
                    for (int limb = 0; limb < 4; limb++)
                    {
                        LoadSlotAddress(offset, limb * sizeof(ulong));
                        LoadLimb(value, limb);
                        _il.Emit(OpCodes.Stind_I8);
                    }

                    return;
                case ValueKind.Small:
                    LoadSlotAddress(offset, 0);
                    LoadLimb(value, 0);
                    _il.Emit(OpCodes.Call, _createScalarWord);
                    _il.Emit(OpCodes.Stobj, typeof(Vector256<ulong>));
                    return;
                default:
                    LoadSlotAddress(offset, 0);
                    UInt256Limbs bits = value.Bits;
                    if ((bits.U1 | bits.U2 | bits.U3) == 0)
                    {
                        LoadUInt64(bits.U0);
                        _il.Emit(OpCodes.Call, _createScalarWord);
                    }
                    else
                    {
                        LoadUInt64(bits.U0);
                        LoadUInt64(bits.U1);
                        LoadUInt64(bits.U2);
                        LoadUInt64(bits.U3);
                        _il.Emit(OpCodes.Call, _createWord);
                    }

                    _il.Emit(OpCodes.Stobj, typeof(Vector256<ulong>));
                    return;
            }
        }

        private int NewQuad()
        {
            if (_quadsUsed == _quads.Count)
            {
                _quads.Add([
                    _il.DeclareLocal(typeof(ulong)),
                    _il.DeclareLocal(typeof(ulong)),
                    _il.DeclareLocal(typeof(ulong)),
                    _il.DeclareLocal(typeof(ulong)),
                ]);
            }

            return _quadsUsed++;
        }

        /// <summary>Loads limb <paramref name="limb"/> of a word in locals or a constant.</summary>
        private void LoadLimb(Value value, int limb)
        {
            switch (value.Kind)
            {
                case ValueKind.Constant:
                    LoadUInt64(value.Bits[limb]);
                    break;
                case ValueKind.Small when limb != 0:
                    LoadUInt64(0);
                    break;
                default:
                    Debug.Assert(value.Kind is ValueKind.Word or ValueKind.Small, "A word in a slot is loaded before it is read.");
                    _il.Emit(OpCodes.Ldloc, _quads[value.Quad][limb]);
                    break;
            }
        }

        private void StoreLimb(int quad, int limb) => _il.Emit(OpCodes.Stloc, _quads[quad][limb]);

        /// <summary>Loads the address of the slot at head offset <paramref name="offset"/>, plus <paramref name="bytes"/>.</summary>
        private void LoadSlotAddress(int offset, int bytes)
        {
            _il.Emit(OpCodes.Ldloc, _topLocal);
            int total = offset * EvmStack.WordSize + bytes;
            if (total != 0)
            {
                LoadNint(total);
                _il.Emit(OpCodes.Add);
            }
        }

        /// <summary>Computes <paramref name="op"/> on the top words, unless it is left to its body.</summary>
        /// <remarks>Gas and stack bounds are checked for the whole block; the results are exactly the body's.</remarks>
        private bool TryEmitInline(IlJitInline op)
        {
            if (op == IlJitInline.None)
                return false;
            int top = _headOffset - 1;
            Value result;
            if (op is IlJitInline.IsZero or IlJitInline.Not)
            {
                Value a = Operand(top);
                result = a.Kind == ValueKind.Constant ? Value.Constant(Fold(op, a.Bits, default))
                    : op == IlJitInline.IsZero ? EmitIsZero(a)
                    : EmitNot(a);
                _headOffset--;
            }
            else if (op is IlJitInline.AddMod or IlJitInline.MulMod)
            {
                // Only the modulus is read here; the routine reads the other two where they are.
                result = EmitModular(op == IlJitInline.AddMod ? _addMod : _mulMod, Get(top), Get(top - 1), Operand(top - 2));
                _headOffset -= 3;
            }
            else if (op is IlJitInline.Address or IlJitInline.Caller)
            {
                result = EmitAddress(op == IlJitInline.Address ? _executingAccount : _caller);
            }
            else if (op == IlJitInline.CallValue)
            {
                result = EmitCallValue();
            }
            else if (op == IlJitInline.CallDataLoad)
            {
                result = EmitCallDataLoad(Operand(top));
                _headOffset--;
            }
            else if (op >= IlJitInline.Mul)
            {
                MethodInfo operation = op switch
                {
                    IlJitInline.Mul => _mul,
                    IlJitInline.Div => _div,
                    IlJitInline.SDiv => _sdiv,
                    IlJitInline.Mod => _mod,
                    _ => _smod,
                };
                Value a = Get(top);
                Value b = Get(top - 1);
                int quad = NewQuad();
                EmitOperation(operation, quad, [a, b]);
                result = Value.Word(quad, NoSlot);
                _headOffset -= 2;
            }
            else
            {
                if (op is IlJitInline.Byte or IlJitInline.SignExtend && Get(top).Kind != ValueKind.Constant)
                    return false;
                Value a = Operand(top);
                Value b = Operand(top - 1);
                result = a.Kind == ValueKind.Constant && b.Kind == ValueKind.Constant ? Value.Constant(Fold(op, a.Bits, b.Bits))
                    : op switch
                    {
                        IlJitInline.Add => EmitAdd(a, b),
                        IlJitInline.Sub => EmitSub(a, b),
                        IlJitInline.Lt => EmitLess(a, b, signed: false),
                        IlJitInline.Gt => EmitLess(b, a, signed: false),
                        IlJitInline.SLt => EmitLess(a, b, signed: true),
                        IlJitInline.SGt => EmitLess(b, a, signed: true),
                        IlJitInline.Eq => EmitEq(a, b),
                        IlJitInline.Byte => EmitByte(a.Bits, b),
                        IlJitInline.SignExtend => EmitSignExtend(a.Bits, b),
                        IlJitInline.Shl or IlJitInline.Shr or IlJitInline.Sar => a.Kind == ValueKind.Constant
                            ? EmitShift(op, a.Bits, b)
                            : EmitDynamicShift(op, a, b),
                        _ => EmitBitwise(op, a, b),
                    };
                _headOffset -= 2;
            }

            PushValue(result);
            return true;
        }

        private Value EmitAdd(Value a, Value b)
        {
            if (a.IsSmall && !b.IsSmall)
                (a, b) = (b, a);

            int quad = NewQuad();
            LoadLimb(a, 0);
            LoadLimb(b, 0);
            _il.Emit(OpCodes.Add);
            StoreLimb(quad, 0);
            if (b.IsSmall)
            {
                // The high limbs of b are zero, so each limb carries out when adding the carry in wrapped it.
                _il.Emit(OpCodes.Ldloc, _quads[quad][0]);
                LoadLimb(b, 0);
                _il.Emit(OpCodes.Clt_Un);
                _il.Emit(OpCodes.Conv_U8);
                if (a.IsSmall)
                {
                    StoreLimb(quad, 1);
                    for (int limb = 2; limb < 4; limb++)
                    {
                        _il.Emit(OpCodes.Ldc_I4_0);
                        _il.Emit(OpCodes.Conv_U8);
                        StoreLimb(quad, limb);
                    }

                    return Value.Word(quad, NoSlot);
                }

                _il.Emit(OpCodes.Stloc, _carryLocal);
                for (int limb = 1; limb < 3; limb++)
                {
                    LoadLimb(a, limb);
                    _il.Emit(OpCodes.Ldloc, _carryLocal);
                    _il.Emit(OpCodes.Add);
                    StoreLimb(quad, limb);
                    _il.Emit(OpCodes.Ldloc, _quads[quad][limb]);
                    _il.Emit(OpCodes.Ldloc, _carryLocal);
                    _il.Emit(OpCodes.Clt_Un);
                    _il.Emit(OpCodes.Conv_U8);
                    _il.Emit(OpCodes.Stloc, _carryLocal);
                }

                LoadLimb(a, 3);
                _il.Emit(OpCodes.Ldloc, _carryLocal);
                _il.Emit(OpCodes.Add);
                StoreLimb(quad, 3);
                return Value.Word(quad, NoSlot);
            }

            _il.Emit(OpCodes.Ldloc, _quads[quad][0]);
            LoadLimb(a, 0);
            _il.Emit(OpCodes.Clt_Un);
            _il.Emit(OpCodes.Conv_U8);
            _il.Emit(OpCodes.Stloc, _carryLocal);
            for (int limb = 1; limb < 3; limb++)
            {
                LoadLimb(a, limb);
                LoadLimb(b, limb);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _sumLocal);
                _il.Emit(OpCodes.Ldloc, _sumLocal);
                _il.Emit(OpCodes.Ldloc, _carryLocal);
                _il.Emit(OpCodes.Add);
                StoreLimb(quad, limb);
                // a + b wrapped, or adding the carry did; never both.
                _il.Emit(OpCodes.Ldloc, _sumLocal);
                LoadLimb(a, limb);
                _il.Emit(OpCodes.Clt_Un);
                _il.Emit(OpCodes.Ldloc, _quads[quad][limb]);
                _il.Emit(OpCodes.Ldloc, _sumLocal);
                _il.Emit(OpCodes.Clt_Un);
                _il.Emit(OpCodes.Or);
                _il.Emit(OpCodes.Conv_U8);
                _il.Emit(OpCodes.Stloc, _carryLocal);
            }

            LoadLimb(a, 3);
            LoadLimb(b, 3);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldloc, _carryLocal);
            _il.Emit(OpCodes.Add);
            StoreLimb(quad, 3);
            return Value.Word(quad, NoSlot);
        }

        /// <summary><paramref name="a"/> - <paramref name="b"/>, as SUB pops them.</summary>
        private Value EmitSub(Value a, Value b)
        {
            int quad = NewQuad();
            LoadLimb(a, 0);
            LoadLimb(b, 0);
            _il.Emit(OpCodes.Sub);
            StoreLimb(quad, 0);
            LoadLimb(a, 0);
            LoadLimb(b, 0);
            _il.Emit(OpCodes.Clt_Un);
            _il.Emit(OpCodes.Conv_U8);
            _il.Emit(OpCodes.Stloc, _carryLocal);
            if (b.IsSmall)
            {
                // The high limbs of b are zero, so each limb borrows when the borrow in exceeds it.
                for (int limb = 1; limb < 3; limb++)
                {
                    LoadLimb(a, limb);
                    _il.Emit(OpCodes.Ldloc, _carryLocal);
                    _il.Emit(OpCodes.Sub);
                    StoreLimb(quad, limb);
                    LoadLimb(a, limb);
                    _il.Emit(OpCodes.Ldloc, _carryLocal);
                    _il.Emit(OpCodes.Clt_Un);
                    _il.Emit(OpCodes.Conv_U8);
                    _il.Emit(OpCodes.Stloc, _carryLocal);
                }

                LoadLimb(a, 3);
                _il.Emit(OpCodes.Ldloc, _carryLocal);
                _il.Emit(OpCodes.Sub);
                StoreLimb(quad, 3);
                return Value.Word(quad, NoSlot);
            }

            for (int limb = 1; limb < 3; limb++)
            {
                LoadLimb(a, limb);
                LoadLimb(b, limb);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Stloc, _sumLocal);
                _il.Emit(OpCodes.Ldloc, _sumLocal);
                _il.Emit(OpCodes.Ldloc, _carryLocal);
                _il.Emit(OpCodes.Sub);
                StoreLimb(quad, limb);
                // a - b wrapped, or taking the borrow did; never both.
                LoadLimb(a, limb);
                LoadLimb(b, limb);
                _il.Emit(OpCodes.Clt_Un);
                _il.Emit(OpCodes.Ldloc, _sumLocal);
                _il.Emit(OpCodes.Ldloc, _carryLocal);
                _il.Emit(OpCodes.Clt_Un);
                _il.Emit(OpCodes.Or);
                _il.Emit(OpCodes.Conv_U8);
                _il.Emit(OpCodes.Stloc, _carryLocal);
            }

            LoadLimb(a, 3);
            LoadLimb(b, 3);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldloc, _carryLocal);
            _il.Emit(OpCodes.Sub);
            StoreLimb(quad, 3);
            return Value.Word(quad, NoSlot);
        }

        /// <summary>1 when <paramref name="x"/> &lt; <paramref name="y"/>, as unsigned or two's complement words; else 0.</summary>
        private Value EmitLess(Value x, Value y, bool signed)
        {
            int quad = NewQuad();
            LoadLimb(x, 0);
            LoadLimb(y, 0);
            _il.Emit(OpCodes.Clt_Un);
            for (int limb = 1; limb < 4; limb++)
            {
                // less = x[limb] < y[limb] | (x[limb] == y[limb] & less)
                LoadLimb(x, limb);
                LoadLimb(y, limb);
                _il.Emit(OpCodes.Ceq);
                _il.Emit(OpCodes.And);
                LoadLimb(x, limb);
                LoadLimb(y, limb);
                _il.Emit(signed && limb == 3 ? OpCodes.Clt : OpCodes.Clt_Un);
                _il.Emit(OpCodes.Or);
            }

            _il.Emit(OpCodes.Conv_U8);
            StoreLimb(quad, 0);
            return Value.Small(quad);
        }

        private Value EmitEq(Value a, Value b)
        {
            int quad = NewQuad();
            for (int limb = 0; limb < 4; limb++)
            {
                LoadLimb(a, limb);
                LoadLimb(b, limb);
                _il.Emit(OpCodes.Xor);
                if (limb > 0)
                    _il.Emit(OpCodes.Or);
            }

            LoadUInt64(0);
            _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Conv_U8);
            StoreLimb(quad, 0);
            return Value.Small(quad);
        }

        private Value EmitIsZero(Value a)
        {
            int quad = NewQuad();
            LoadOrOfLimbs(a, 0);
            LoadUInt64(0);
            _il.Emit(OpCodes.Ceq);
            _il.Emit(OpCodes.Conv_U8);
            StoreLimb(quad, 0);
            return Value.Small(quad);
        }

        private Value EmitNot(Value a)
        {
            int quad = NewQuad();
            for (int limb = 0; limb < 4; limb++)
            {
                LoadLimb(a, limb);
                _il.Emit(OpCodes.Not);
                StoreLimb(quad, limb);
            }

            return Value.Word(quad, NoSlot);
        }

        private Value EmitBitwise(IlJitInline op, Value a, Value b)
        {
            OpCode code = op switch
            {
                IlJitInline.And => OpCodes.And,
                IlJitInline.Or => OpCodes.Or,
                _ => OpCodes.Xor,
            };
            // Zero upper limbs stay zero: under AND with either side's, under OR and XOR with both sides'.
            bool small = op == IlJitInline.And ? a.IsSmall || b.IsSmall : a.IsSmall && b.IsSmall;
            int quad = NewQuad();
            for (int limb = 0; limb < (small ? 1 : 4); limb++)
            {
                LoadLimb(a, limb);
                LoadLimb(b, limb);
                _il.Emit(code);
                StoreLimb(quad, limb);
            }

            return small ? Value.Small(quad) : Value.Word(quad, NoSlot);
        }

        /// <summary>SHL, SHR or SAR of <paramref name="value"/> by the constant <paramref name="shift"/>.</summary>
        private Value EmitShift(IlJitInline op, UInt256Limbs shift, Value value)
        {
            bool beyond = (shift.U1 | shift.U2 | shift.U3) != 0 || shift.U0 >= 256;
            if (beyond && op != IlJitInline.Sar)
                return Value.Constant(default);

            int quad = NewQuad();
            if (op == IlJitInline.Sar)
            {
                // Every limb past the top one is the sign.
                LoadLimb(value, 3);
                LoadInt32(63);
                _il.Emit(OpCodes.Shr);
                _il.Emit(OpCodes.Stloc, _sumLocal);
            }

            int bits = beyond ? 256 : (int)shift.U0;
            int words = bits >> 6;
            int rest = bits & 63;
            for (int limb = 0; limb < 4; limb++)
            {
                if (op == IlJitInline.Shl)
                {
                    // result[limb] = value[limb - words] << rest | value[limb - words - 1] >> (64 - rest)
                    bool any = false;
                    if (limb - words >= 0)
                    {
                        LoadLimb(value, limb - words);
                        EmitShiftBy(OpCodes.Shl, rest);
                        any = true;
                    }

                    if (rest != 0 && limb - words - 1 >= 0)
                    {
                        LoadLimb(value, limb - words - 1);
                        EmitShiftBy(OpCodes.Shr_Un, 64 - rest);
                        if (any)
                            _il.Emit(OpCodes.Or);
                        any = true;
                    }

                    if (!any)
                        LoadUInt64(0);
                }
                else
                {
                    // result[limb] = value[limb + words] >> rest | value[limb + words + 1] << (64 - rest), with the
                    // limbs past the top zero for SHR and the sign for SAR.
                    bool any = LoadExtendedLimb(op, value, limb + words);
                    if (any)
                        EmitShiftBy(OpCodes.Shr_Un, rest);
                    if (rest != 0 && LoadExtendedLimb(op, value, limb + words + 1))
                    {
                        EmitShiftBy(OpCodes.Shl, 64 - rest);
                        if (any)
                            _il.Emit(OpCodes.Or);
                        any = true;
                    }

                    if (!any)
                        LoadUInt64(0);
                }

                StoreLimb(quad, limb);
            }

            return Value.Word(quad, NoSlot);
        }

        /// <summary>SHL, SHR or SAR of <paramref name="value"/> by <paramref name="shift"/>, known only at run time.</summary>
        /// <remarks>
        /// The whole limbs shifted, 0 to 3, pick one of four copies of the limb shifts; the bits left shift every limb
        /// with no branch. A limb's carry from its neighbour is taken as <c>(x &lt;&lt; 1) &lt;&lt; (63 - rest)</c> rather than
        /// <c>x &lt;&lt; (64 - rest)</c>, which is zero, as it must be, when no bits are left, where a shift by 64 would
        /// leave <c>x</c> unchanged.
        /// </remarks>
        private Value EmitDynamicShift(IlJitInline op, Value shift, Value value)
        {
            int quad = NewQuad();
            LocalBuilder rest = _shiftLocal ??= _il.DeclareLocal(typeof(int));
            Label beyond = _il.DefineLabel();
            Label done = _il.DefineLabel();
            if (op == IlJitInline.Sar)
            {
                // Every limb past the top one is the sign.
                LoadLimb(value, 3);
                LoadInt32(63);
                _il.Emit(OpCodes.Shr);
                _il.Emit(OpCodes.Stloc, _sumLocal);
            }

            if (!shift.IsSmall)
            {
                LoadOrOfLimbs(shift, 1);
                _il.Emit(OpCodes.Brtrue, beyond);
            }

            LoadLimb(shift, 0);
            LoadUInt64(256);
            _il.Emit(OpCodes.Bge_Un, beyond);

            // The whole limbs stay on the stack for the switch; the bits left go to their local.
            LoadLimb(shift, 0);
            _il.Emit(OpCodes.Conv_I4);
            _il.Emit(OpCodes.Dup);
            LoadInt32(63);
            _il.Emit(OpCodes.And);
            _il.Emit(OpCodes.Stloc, rest);
            LoadInt32(6);
            _il.Emit(OpCodes.Shr_Un);
            Label[] byWords = [_il.DefineLabel(), _il.DefineLabel(), _il.DefineLabel(), _il.DefineLabel()];
            _il.Emit(OpCodes.Switch, byWords);
            // The shift is below 256, so the switch always takes one of its cases.
            _il.Emit(OpCodes.Br, beyond);

            for (int words = 0; words < 4; words++)
            {
                _il.MarkLabel(byWords[words]);
                for (int limb = 0; limb < 4; limb++)
                {
                    if (op == IlJitInline.Shl)
                    {
                        // result[limb] = value[limb - words] << rest | (value[limb - words - 1] >> 1) >> (63 - rest)
                        if (limb - words < 0)
                        {
                            LoadUInt64(0);
                        }
                        else
                        {
                            LoadLimb(value, limb - words);
                            _il.Emit(OpCodes.Ldloc, rest);
                            _il.Emit(OpCodes.Shl);
                            if (limb - words - 1 >= 0)
                            {
                                LoadLimb(value, limb - words - 1);
                                EmitCarryShift(OpCodes.Shr_Un, rest);
                                _il.Emit(OpCodes.Or);
                            }
                        }
                    }
                    else
                    {
                        // result[limb] = value[limb + words] >> rest | (value[limb + words + 1] << 1) << (63 - rest), with
                        // the limbs past the top zero for SHR and the sign for SAR.
                        bool any = LoadExtendedLimb(op, value, limb + words);
                        if (any)
                        {
                            _il.Emit(OpCodes.Ldloc, rest);
                            _il.Emit(OpCodes.Shr_Un);
                        }

                        if (LoadExtendedLimb(op, value, limb + words + 1))
                        {
                            EmitCarryShift(OpCodes.Shl, rest);
                            if (any)
                                _il.Emit(OpCodes.Or);
                            any = true;
                        }

                        if (!any)
                            LoadUInt64(0);
                    }

                    StoreLimb(quad, limb);
                }

                _il.Emit(OpCodes.Br, done);
            }

            _il.MarkLabel(beyond);
            for (int limb = 0; limb < 4; limb++)
            {
                if (op == IlJitInline.Sar)
                    _il.Emit(OpCodes.Ldloc, _sumLocal);
                else
                    LoadUInt64(0);
                StoreLimb(quad, limb);
            }

            _il.MarkLabel(done);
            return Value.Word(quad, NoSlot);
        }

        /// <summary>Shifts the limb on the stack by one, then by <c>63 - rest</c>: the neighbour's carry for a shift by <paramref name="rest"/>.</summary>
        private void EmitCarryShift(OpCode code, LocalBuilder rest)
        {
            LoadInt32(1);
            _il.Emit(code);
            LoadInt32(63);
            _il.Emit(OpCodes.Ldloc, rest);
            _il.Emit(OpCodes.Sub);
            _il.Emit(code);
        }

        /// <summary>Loads limb <paramref name="limb"/> of <paramref name="value"/> extended past its top; false when that is a SHR's zero, loading nothing.</summary>
        private bool LoadExtendedLimb(IlJitInline op, Value value, int limb)
        {
            if (limb < 4)
                LoadLimb(value, limb);
            else if (op == IlJitInline.Sar)
                _il.Emit(OpCodes.Ldloc, _sumLocal);
            else
                return false;
            return true;
        }

        private void EmitShiftBy(OpCode code, int bits)
        {
            if (bits == 0)
                return;
            LoadInt32(bits);
            _il.Emit(code);
        }

        /// <summary>
        /// SIGNEXTEND of <paramref name="value"/> from the constant byte <paramref name="index"/>, byte 0 the least
        /// significant: the limbs below the sign byte's kept, its limb extended with a shift up and an arithmetic shift
        /// down, the limbs above filled with its sign.
        /// </summary>
        private Value EmitSignExtend(UInt256Limbs index, Value value)
        {
            // Past the word, or from its last byte, nothing is extended.
            bool whole = (index.U1 | index.U2 | index.U3) != 0 || index.U0 >= 31;
            int signLimb = whole ? 4 : (int)index.U0 >> 3;
            int quad = NewQuad();
            for (int limb = 0; limb < signLimb; limb++)
            {
                LoadLimb(value, limb);
                StoreLimb(quad, limb);
            }

            if (whole)
                return Value.Word(quad, NoSlot);

            int unkept = 56 - ((int)index.U0 & 7) * 8;
            LoadLimb(value, signLimb);
            EmitShiftBy(OpCodes.Shl, unkept);
            EmitShiftBy(OpCodes.Shr, unkept);
            StoreLimb(quad, signLimb);
            if (signLimb < 3)
            {
                _il.Emit(OpCodes.Ldloc, _quads[quad][signLimb]);
                LoadInt32(63);
                _il.Emit(OpCodes.Shr);
                StoreLimb(quad, signLimb + 1);
                for (int limb = signLimb + 2; limb < 4; limb++)
                {
                    _il.Emit(OpCodes.Ldloc, _quads[quad][signLimb + 1]);
                    StoreLimb(quad, limb);
                }
            }

            return Value.Word(quad, NoSlot);
        }

        /// <summary>BYTE <paramref name="index"/> of <paramref name="value"/>, byte 0 the most significant.</summary>
        private Value EmitByte(UInt256Limbs index, Value value)
        {
            if ((index.U1 | index.U2 | index.U3) != 0 || index.U0 >= 32)
                return Value.Constant(default);
            int bit = (31 - (int)index.U0) * 8;
            int quad = NewQuad();
            LoadLimb(value, bit >> 6);
            EmitShiftBy(OpCodes.Shr_Un, bit & 63);
            LoadUInt64(0xFF);
            _il.Emit(OpCodes.And);
            StoreLimb(quad, 0);
            return Value.Small(quad);
        }

        /// <summary>A run-time destination without a label: the end of the code, or a hand-back at the jump.</summary>
        private void EmitUnresolvedJump(ulong jumpGas, int pc, int pops)
        {
            Label handBack = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _labelLocal);
            LoadInt32(IlJitCode.End);
            _il.Emit(OpCodes.Bne_Un, handBack);
            AdjustHead(-pops);
            SubtractGas(GasCostOf.JumpDest);
            AddOps(2);
            EmitPoll(_bytes.Length);
            EmitExit(EvmExceptionType.Stop, _bytes.Length + 1);
            _il.MarkLabel(handBack);
            RefundAndHandBack(jumpGas, pc);
        }

        private void RefundAndHandBack(ulong jumpGas, int pc)
        {
            _il.Emit(OpCodes.Ldloc, _gasLocal);
            LoadUInt64(jumpGas);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _gasLocal);
            EmitExit(FrameCodeRunner<EthereumGasPolicy>.Declined, pc);
        }

        /// <summary>Continues at a label known at compile time.</summary>
        private void EmitTransfer(int target)
        {
            if (target == IlJitCode.End)
            {
                EmitExit(EvmExceptionType.Stop, _bytes.Length + 1);
                return;
            }

            if (target >> 16 == _region)
            {
                _il.Emit(OpCodes.Br, _pieceLabels[_labelPieces[target & 0xFFFF]]);
                return;
            }

            _il.Emit(OpCodes.Br, CrossTo(target));
        }

        /// <summary>The stub that continues at <paramref name="label"/>, a label of another region.</summary>
        /// <remarks>
        /// With the frame written back as the epilogue writes it, the stub calls the label's region in place of this
        /// one, a tail call that its frame returns from as from this one. A region not compiled yet is left to
        /// <see cref="IlJitCode.Run"/>, as for a label only known at run time, which then hands the frame back.
        /// </remarks>
        private Label CrossTo(int label)
        {
            if (_crossings.TryGetValue(label, out Label stub))
                return stub;

            stub = _il.DefineLabel();
            _crossings.Add(label, stub);
            AddStub(stub, () => EmitCrossing(() => LoadInt32(label), () => LoadInt32(label >> 16), () =>
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Tailcall);
                _il.Emit(OpCodes.Call, _methods[label >> 16]);
                _il.Emit(OpCodes.Ret);
            }));
            return stub;
        }

        /// <summary>
        /// Writes the frame back as the epilogue does, with the label <paramref name="loadLabel"/> loads as its entry,
        /// then continues in the label's region, which <paramref name="loadRegion"/> loads, with the tail call
        /// <paramref name="tailCall"/> emits; while that region is not compiled, returns to <see cref="IlJitCode.Run"/>.
        /// </summary>
        private void EmitCrossing(Action loadLabel, Action loadRegion, Action tailCall)
        {
            Label notReady = _il.DefineLabel();
            StoreHead(0);
            LoadGasPolicy();
            _il.Emit(OpCodes.Ldloc, _gasLocal);
            _il.Emit(OpCodes.Stfld, _gasValue);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldloc, _opsLocal);
            _il.Emit(OpCodes.Stfld, _ops);
            _il.Emit(OpCodes.Ldarg_1);
            loadLabel();
            _il.Emit(OpCodes.Stfld, _entry);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldfld, _readyRegions);
            loadRegion();
            _il.Emit(OpCodes.Ldelema, typeof(int));
            _il.Emit(OpCodes.Volatile);
            _il.Emit(OpCodes.Ldind_I4);
            _il.Emit(OpCodes.Brfalse, notReady);
            tailCall();
            _il.MarkLabel(notReady);
            LoadInt32((int)IlJitCode.CrossRegion);
            _il.Emit(OpCodes.Ret);
        }

        private void LoadLabelRegion()
        {
            _il.Emit(OpCodes.Ldloc, _labelLocal);
            _il.Emit(OpCodes.Ldc_I4_S, (byte)16);
            _il.Emit(OpCodes.Shr);
        }

        /// <summary>Polls where the dispatch loop would, after an opcode that may jump and continues at <paramref name="next"/>.</summary>
        /// <remarks>
        /// The loop leaves for its poll; one that has run past the code then returns <c>None</c> there without polling.
        /// <see cref="int.MaxValue"/> stands for a run-time target, which is always inside the code.
        /// </remarks>
        private void EmitPoll(int next)
        {
            Label due = _il.DefineLabel();
            Label resume = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _opsLocal);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, _pollAt);
            _il.Emit(OpCodes.Bge, due);
            _il.MarkLabel(resume);
            AddStub(due, () =>
            {
                if (next != int.MaxValue && next >= _bytes.Length)
                {
                    EmitExit(EvmExceptionType.None, next);
                    return;
                }

                LoadVm();
                _il.Emit(OpCodes.Call, _poll);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Ldloc, _opsLocal);
                LoadNint(IlJitFrameCodeRunner.PollInterval);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stfld, _pollAt);
                _il.Emit(OpCodes.Br, resume);
            });
        }

        private void EmitBodyCall(Decoded instruction, bool terminates)
        {
            StoreHead(0);
            LoadGasPolicy();
            _il.Emit(OpCodes.Ldloc, _gasLocal);
            _il.Emit(OpCodes.Stfld, _gasValue);
            AddOps(1);
            EmitCall(_bodies.Bodies[instruction.Opcode], instruction.Pc);
            _il.Emit(OpCodes.Stloc, _resultLocal);
            LoadTop();
            LoadGasPolicy();
            _il.Emit(OpCodes.Ldfld, _gasValue);
            _il.Emit(OpCodes.Stloc, _gasLocal);
            Label leave = LeaveAtNext();
            if (terminates)
            {
                _il.Emit(OpCodes.Br, leave);
                return;
            }

            _il.Emit(OpCodes.Ldloc, _resultLocal);
            _il.Emit(OpCodes.Brtrue, leave);
            // A body that moved the counter elsewhere ran in full; the interpreter continues from there.
            _il.Emit(OpCodes.Ldloc, _nextLocal);
            LoadNint(instruction.Pc + 1);
            _il.Emit(OpCodes.Bne_Un, HandBackAtNext());
        }

        /// <summary>A shared exit with the result local at the counter a body left.</summary>
        private Label LeaveAtNext()
        {
            if (_leaveAtNext is { } label)
                return label;
            label = _il.DefineLabel();
            _leaveAtNext = label;
            AddStub(label, () =>
            {
                _il.Emit(OpCodes.Ldloc, _nextLocal);
                _il.Emit(OpCodes.Stloc, _exitPcLocal);
                _il.Emit(OpCodes.Br, _exit);
            });
            return label;
        }

        /// <summary>A shared hand-back at the counter a body left.</summary>
        private Label HandBackAtNext()
        {
            if (_handBackAtNext is { } label)
                return label;
            label = _il.DefineLabel();
            _handBackAtNext = label;
            AddStub(label, () =>
            {
                _il.Emit(OpCodes.Ldloc, _nextLocal);
                _il.Emit(OpCodes.Stloc, _exitPcLocal);
                _il.Emit(OpCodes.Br, _handBackExit);
            });
            return label;
        }

        /// <summary>Writes the head, <paramref name="offset"/> words above the synced one, to the stack.</summary>
        private void StoreHead(int offset)
        {
            LoadStack();
            _il.Emit(OpCodes.Ldloc, _topLocal);
            LoadBase();
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldc_I4_5);
            _il.Emit(OpCodes.Shr);
            if (offset != 0)
            {
                LoadNint(offset);
                _il.Emit(OpCodes.Add);
            }

            _il.Emit(OpCodes.Stfld, _head);
        }

        /// <summary>Points the top local at the head the stack holds.</summary>
        private void LoadTop()
        {
            LoadBase();
            LoadStack();
            _il.Emit(OpCodes.Ldfld, _head);
            _il.Emit(OpCodes.Ldc_I4_5);
            _il.Emit(OpCodes.Shl);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _topLocal);
        }

        /// <summary>Loads the top local, then the address of the slot at head <paramref name="head"/>, to compare them.</summary>
        private void LoadStackBound(int head)
        {
            _il.Emit(OpCodes.Ldloc, _topLocal);
            LoadBase();
            LoadNint(head * EvmStack.WordSize);
            _il.Emit(OpCodes.Add);
        }

        /// <summary>Loads the address of the stack's first slot.</summary>
        private void LoadBase()
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, _frameStackBase);
        }

        private void LoadVm()
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, _frameVm);
        }

        private void LoadStack()
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, _frameStack);
        }

        private void LoadGasPolicy()
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, _frameGas);
        }

        private void LoadProgramCounterRef()
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldfld, _frameProgramCounter);
        }

        /// <summary>Calls <paramref name="body"/> with the counter past its opcode, leaving its result on the evaluation stack.</summary>
        /// <remarks>
        /// Through the body's entry point rather than a direct call, which the JIT would inline: inlined bodies at every
        /// call site and slow path made regions larger, slower to compile and slower to run.
        /// </remarks>
        private void EmitCall(OpcodeBody body, int pc)
        {
            LoadNint(pc + 1);
            _il.Emit(OpCodes.Stloc, _nextLocal);
            EmitCallAtNext(body);
        }

        /// <summary>Calls <paramref name="body"/> as <see cref="EmitCall"/> does, with the counter past its opcode already in the next local.</summary>
        private void EmitCallAtNext(OpcodeBody body)
        {
            LoadStack();
            LoadGasPolicy();
            LoadVm();
            _il.Emit(OpCodes.Ldloca, _nextLocal);
            _il.Emit(OpCodes.Ldc_I8, (long)body.Execute);
            _il.Emit(OpCodes.Conv_I);
            _il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, typeof(EvmExceptionType), _bodyParameters, null);
        }

        private UInt256Limbs ReadImmediate(Decoded instruction)
        {
            int size = instruction.Next - instruction.Pc - 1;
            Span<byte> word = stackalloc byte[32];
            word.Clear();
            for (int i = 0; i < size; i++)
            {
                int at = instruction.Pc + 1 + i;
                // Past the end the immediate reads the zero padding.
                word[32 - size + i] = at < _bytes.Length ? _bytes[at] : (byte)0;
            }

            return new UInt256Limbs(
                BinaryPrimitives.ReadUInt64BigEndian(word[24..]),
                BinaryPrimitives.ReadUInt64BigEndian(word[16..]),
                BinaryPrimitives.ReadUInt64BigEndian(word[8..]),
                BinaryPrimitives.ReadUInt64BigEndian(word));
        }

        /// <summary>Writes the block's words, head offset and opcode count back to the stack and their locals.</summary>
        private void Sync()
        {
            Spill(_headOffset);
            if (_headOffset != 0)
            {
                AdjustHead(_headOffset);
                _headOffset = 0;
            }

            ResetValues();
            FlushOps();
        }

        private void FlushOps()
        {
            if (_pendingOps == 0)
                return;
            int pending = _pendingOps;
            _pendingOps = 0;
            AddOps(pending);
        }

        private void AddOps(int count)
        {
            _il.Emit(OpCodes.Ldloc, _opsLocal);
            LoadNint(count);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _opsLocal);
        }

        private void AdjustHead(int delta)
        {
            _il.Emit(OpCodes.Ldloc, _topLocal);
            LoadNint(delta * EvmStack.WordSize);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _topLocal);
        }

        private void SubtractGas(ulong gas)
        {
            if (gas == 0)
                return;
            _il.Emit(OpCodes.Ldloc, _gasLocal);
            LoadUInt64(gas);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Stloc, _gasLocal);
        }

        private void LoadNint(int value)
        {
            LoadInt32(value);
            _il.Emit(OpCodes.Conv_I);
        }

        private void LoadUInt64(ulong value)
        {
            if (value <= int.MaxValue)
            {
                LoadInt32((int)value);
                _il.Emit(OpCodes.Conv_U8);
            }
            else
            {
                _il.Emit(OpCodes.Ldc_I8, (long)value);
            }
        }

        private void LoadInt32(int value)
        {
            if (value is >= -1 and <= 8)
                _il.Emit(value switch
                {
                    -1 => OpCodes.Ldc_I4_M1,
                    0 => OpCodes.Ldc_I4_0,
                    1 => OpCodes.Ldc_I4_1,
                    2 => OpCodes.Ldc_I4_2,
                    3 => OpCodes.Ldc_I4_3,
                    4 => OpCodes.Ldc_I4_4,
                    5 => OpCodes.Ldc_I4_5,
                    6 => OpCodes.Ldc_I4_6,
                    7 => OpCodes.Ldc_I4_7,
                    _ => OpCodes.Ldc_I4_8,
                });
            else if (value is >= sbyte.MinValue and <= sbyte.MaxValue)
                _il.Emit(OpCodes.Ldc_I4_S, (sbyte)value);
            else
                _il.Emit(OpCodes.Ldc_I4, value);
        }

        /// <summary>Leaves the region with <paramref name="result"/> at <paramref name="pc"/>; the block must be synced.</summary>
        private void EmitExit(EvmExceptionType result, int pc)
        {
            LoadInt32((int)result);
            _il.Emit(OpCodes.Stloc, _resultLocal);
            LoadNint(pc);
            _il.Emit(OpCodes.Stloc, _exitPcLocal);
            _il.Emit(OpCodes.Br, _exit);
        }

        /// <summary>A shared hand-back at <paramref name="pc"/>, for checks that fail before anything ran.</summary>
        private Label HandBackAt(int pc)
        {
            if (_handBacks.TryGetValue(pc, out Label label))
                return label;
            label = _il.DefineLabel();
            _handBacks[pc] = label;
            AddStub(label, () =>
            {
                LoadNint(pc);
                _il.Emit(OpCodes.Stloc, _exitPcLocal);
                _il.Emit(OpCodes.Br, _handBackExit);
            });
            return label;
        }

        private void AddStub(Label label, Action emit) => _stubs.Add((label, emit));
    }

    /// <summary>A 256-bit word as the stack stores it, least significant limb first.</summary>
    private readonly struct UInt256Limbs(ulong u0, ulong u1, ulong u2, ulong u3)
    {
        public readonly ulong U0 = u0;
        public readonly ulong U1 = u1;
        public readonly ulong U2 = u2;
        public readonly ulong U3 = u3;

        public bool TryGetDestination(int codeLength, out int destination)
        {
            destination = (int)U0;
            return (U1 | U2 | U3) == 0 && U0 < (ulong)codeLength;
        }

        public ulong this[int limb] => limb switch
        {
            0 => U0,
            1 => U1,
            2 => U2,
            _ => U3,
        };

        public bool IsZero => (U0 | U1 | U2 | U3) == 0;

        public BigInteger ToBigInteger() =>
            new BigInteger(U0) | (new BigInteger(U1) << 64) | (new BigInteger(U2) << 128) | (new BigInteger(U3) << 192);

        /// <summary>The word holding <paramref name="value"/> modulo 2^256.</summary>
        public static UInt256Limbs FromBigInteger(BigInteger value)
        {
            value %= Modulus;
            if (value.Sign < 0)
                value += Modulus;
            return new UInt256Limbs(
                (ulong)(value & ulong.MaxValue),
                (ulong)((value >> 64) & ulong.MaxValue),
                (ulong)((value >> 128) & ulong.MaxValue),
                (ulong)(value >> 192));
        }
    }

    private static readonly BigInteger Modulus = BigInteger.One << 256;

    /// <summary>A slot index no word refers to.</summary>
    private const int NoSlot = int.MinValue;

    /// <summary>Where a block holds the word at a head offset.</summary>
    private enum ValueKind : byte
    {
        /// <summary>In its own slot.</summary>
        InPlace,
        /// <summary>In <see cref="Value.Slot"/>, which may be its own.</summary>
        Slot,
        Constant,
        /// <summary>In the four locals of <see cref="Value.Quad"/>.</summary>
        Word,
        /// <summary>In the first local of <see cref="Value.Quad"/>, every other limb zero.</summary>
        Small,
    }

    private readonly struct Value
    {
        public readonly ValueKind Kind;
        /// <summary>For <see cref="ValueKind.Slot"/>, the slot; for <see cref="ValueKind.Word"/>, the slot it was loaded from, which still holds it, or <see cref="NoSlot"/>.</summary>
        public readonly int Slot;
        public readonly int Quad;
        public readonly UInt256Limbs Bits;

        private Value(ValueKind kind, int slot, int quad, UInt256Limbs bits)
        {
            Kind = kind;
            Slot = slot;
            Quad = quad;
            Bits = bits;
        }

        public bool IsSmall => Kind == ValueKind.Small || Kind == ValueKind.Constant && (Bits.U1 | Bits.U2 | Bits.U3) == 0;

        public static Value InSlot(int slot) => new(ValueKind.Slot, slot, 0, default);
        public static Value Constant(UInt256Limbs bits) => new(ValueKind.Constant, NoSlot, 0, bits);
        public static Value Word(int quad, int slot) => new(ValueKind.Word, slot, quad, default);
        public static Value Small(int quad) => new(ValueKind.Small, NoSlot, quad, default);
    }

    /// <summary><paramref name="op"/> on constants, <paramref name="a"/> the top word, as the opcode computes it.</summary>
    private static UInt256Limbs Fold(IlJitInline op, UInt256Limbs a, UInt256Limbs b)
    {
        BigInteger x = a.ToBigInteger();
        BigInteger y = b.ToBigInteger();
        BigInteger half = Modulus >> 1;
        BigInteger sx = x >= half ? x - Modulus : x;
        BigInteger sy = y >= half ? y - Modulus : y;
        BigInteger result = op switch
        {
            IlJitInline.Add => x + y,
            IlJitInline.Sub => x - y,
            IlJitInline.Lt => x < y ? 1 : 0,
            IlJitInline.Gt => x > y ? 1 : 0,
            IlJitInline.SLt => sx < sy ? 1 : 0,
            IlJitInline.SGt => sx > sy ? 1 : 0,
            IlJitInline.Eq => x == y ? 1 : 0,
            IlJitInline.IsZero => x.IsZero ? 1 : 0,
            IlJitInline.And => x & y,
            IlJitInline.Or => x | y,
            IlJitInline.Xor => x ^ y,
            IlJitInline.Not => Modulus - 1 - x,
            IlJitInline.Shl => x >= 256 ? 0 : y << (int)x,
            IlJitInline.Shr => x >= 256 ? 0 : y >> (int)x,
            // BigInteger shifts are arithmetic: a negative word fills with ones.
            IlJitInline.Sar => x >= 256 ? (sy.Sign < 0 ? -1 : 0) : sy >> (int)x,
            IlJitInline.Byte => x >= 32 ? 0 : (y >> (8 * (31 - (int)x))) & 0xFF,
            // The word wraps modulo 2^256 when it is converted back, so a negative result fills with ones.
            IlJitInline.SignExtend => x >= 31 ? y : SignExtend(y, 8 * ((int)x + 1)),
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
        return UInt256Limbs.FromBigInteger(result);
    }

    /// <summary>The low <paramref name="bits"/> of <paramref name="value"/> as a two's complement number.</summary>
    private static BigInteger SignExtend(BigInteger value, int bits)
    {
        BigInteger low = value & ((BigInteger.One << bits) - 1);
        return low >= BigInteger.One << (bits - 1) ? low - (BigInteger.One << bits) : low;
    }

    private delegate void CallDataRead(ref EvmStack stack, ulong offset, out UInt256 result);

    /// <summary>
    /// The word CALLDATALOAD reads at <paramref name="offset"/>, where the input ends within the word: the bytes left,
    /// zero-padded on the right.
    /// </summary>
    /// <remarks>Regions call it only for an offset below the input's length, so the bytes left are 1 to 31.</remarks>
    [SkipLocalsInit]
    private static void CallDataTail(ref EvmStack stack, ulong offset, out UInt256 result)
    {
        Span<byte> word = stackalloc byte[EvmStack.WordSize];
        word.Clear();
        MemoryMarshal.CreateReadOnlySpan(in stack.InputData, (int)stack.InputDataLength)[(int)offset..].CopyTo(word);
        result = new UInt256(word, isBigEndian: true);
    }
}
