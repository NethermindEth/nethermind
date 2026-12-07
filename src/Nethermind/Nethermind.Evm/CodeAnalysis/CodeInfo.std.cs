// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Int256;

namespace Nethermind.Evm.CodeAnalysis;

public sealed partial class CodeInfo
{
    public static CodeInfo Empty { get; }
    // Empty code sentinel
    private static readonly JumpDestinationAnalyzer _emptyAnalyzer;

    static CodeInfo()
    {
        CodeInfo stub = new(); // allocate without analyzer
        _emptyAnalyzer = new JumpDestinationAnalyzer(stub, skipAnalysis: true);
        Empty = new CodeInfo(_emptyAnalyzer);
    }

    // Holds the padded execution buffer when available, otherwise the caller's exact array or boxed memory.
    // Publishing a single reference keeps each reader's view consistent.
    private object _code = Array.Empty<byte>();
    private int _codeLength;

    /// <summary>The attached frame code runner's opaque state for this code, shared by every machine that runs it; core never reads it.</summary>
    internal object? FrameCodeRunnerState;

    private byte _leafClassification;
    internal bool WasStaticLeaf;

    internal bool IsStateIndependentLeaf
    {
        get
        {
            byte classification = Volatile.Read(ref _leafClassification);
            return classification == 0 ? ClassifyLeaf() : classification == 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ClassifyLeaf()
    {
        ReadOnlySpan<byte> code = CodeSpan;
        bool leaf = !code.IsEmpty && code.Length <= 4096;
        for (int pc = 0; leaf && pc < code.Length; pc++)
        {
            Instruction op = (Instruction)code[pc];
            if (op is >= Instruction.PUSH1 and <= Instruction.PUSH32)
                pc += op - Instruction.PUSH1 + 1;
            else
                leaf = op is <= Instruction.SIGNEXTEND or >= Instruction.LT and <= Instruction.CLZ
                    or Instruction.KECCAK256 or Instruction.ADDRESS or >= Instruction.ORIGIN and <= Instruction.GASPRICE
                    or Instruction.RETURNDATASIZE or Instruction.RETURNDATACOPY
                    or >= Instruction.POP and <= Instruction.MSTORE8 or >= Instruction.JUMP and <= Instruction.JUMPDEST
                    or Instruction.MCOPY or Instruction.PUSH0 or >= Instruction.DUP1 and <= Instruction.SWAP16
                    or Instruction.RETURN or Instruction.REVERT or Instruction.INVALID;
        }
        Volatile.Write(ref _leafClassification, leaf ? (byte)1 : (byte)2);
        return leaf;
    }

    partial void InitializeCode(ReadOnlyMemory<byte> code)
    {
        _codeLength = code.Length;
        // An execution buffer is already padded, so GetExecutionCode takes it as the execution copy.
        _code = ExecutableCodeMemory.TryGetExecutionBuffer(code, out byte[]? buffer)
            ? buffer
            : MemoryMarshal.TryGetArray(code, out ArraySegment<byte> segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length
                ? (object)segment.Array
                : code;
    }

    private CodeInfo(byte[] executionBuffer, int codeLength)
    {
        _code = executionBuffer;
        _codeLength = codeLength;
        _analyzer = new JumpDestinationAnalyzer(this);
    }

    internal static partial CodeInfo ForInitCode(ReadOnlyMemory<byte> initCode, int callDepth, byte[]? executionBuffer)
    {
        if (initCode.IsEmpty) return new CodeInfo(initCode);

        // A creation frame is about to execute this code. Own the padded bytes before publishing the frame.
        return new CodeInfo(executionBuffer ?? CreatePaddedCode(initCode.Span), initCode.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static partial ReadOnlyMemory<byte> LoadInitCode(ref EvmPooledMemory memory, in UInt256 location, in UInt256 length, int callDepth, out byte[]? executionBuffer) =>
        memory.LoadInitCodeAfterGas(in location, in length, out executionBuffer);

    public partial ReadOnlyMemory<byte> Code => ViewOf(_code);

    public partial ReadOnlySpan<byte> CodeSpan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            object code = Volatile.Read(ref _code);
            return code.GetType() == typeof(byte[]) ? new(Unsafe.As<byte[]>(code), 0, _codeLength) : BoxedSpan(code);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlySpan<byte> BoxedSpan(object code) => Unsafe.Unbox<ReadOnlyMemory<byte>>(code).Span;

    internal partial int CodeLength => _codeLength;

    /// <remarks>
    /// Non-empty creation frames start with a padded buffer. For unpadded code, first execution publishes
    /// the padded copy. A view of <see cref="Code"/> taken earlier stays valid.
    /// </remarks>
    internal partial ReadOnlySpan<byte> ExecutionCodeSpan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(GetExecutionCode(), 0, _codeLength);
    }

    // An exact type test: `is byte[]` also matches sbyte[] through array covariance, so it costs a helper call.
    private ReadOnlyMemory<byte> ViewOf(object code) =>
        code.GetType() == typeof(byte[]) ? new(Unsafe.As<byte[]>(code), 0, _codeLength) : Unsafe.Unbox<ReadOnlyMemory<byte>>(code);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte[] GetExecutionCode()
    {
        object code = Volatile.Read(ref _code);
        return code is byte[] padded && padded.Length != _codeLength ? padded : PublishExecutionCode(code);
    }

    // Threads that execute shared code first at the same time each build a copy; one wins and the copies are identical.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte[] PublishExecutionCode(object code)
    {
        byte[] padded = CreatePaddedCode(ViewOf(code).Span);
        object current = Interlocked.CompareExchange(ref _code, padded, code);
        return ReferenceEquals(current, code) ? padded : (byte[])current;
    }
}
