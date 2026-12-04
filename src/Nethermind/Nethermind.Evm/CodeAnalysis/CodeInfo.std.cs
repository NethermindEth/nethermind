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

    // Until first execution, the caller's code: its array when that holds exactly the code, otherwise its
    // memory boxed. After it, the padded copy. One reference, so replacing it cannot tear a reader's view.
    private object _code = Array.Empty<byte>();
    private int _codeLength;

    /// <summary>The attached frame code runner's opaque state for this code, shared by every machine that runs it; core never reads it.</summary>
    internal object? FrameCodeRunnerState;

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

    internal static partial CodeInfo ForInitCode(ReadOnlyMemory<byte> initCode, int callDepth)
    {
        if (initCode.IsEmpty) return new CodeInfo(initCode);

        // A creation frame is about to execute this code. Own the padded bytes before publishing the frame.
        byte[] executionBuffer = ExecutableCodeMemory.TryGetExecutionBuffer(initCode, out byte[]? padded)
            ? padded
            : CreatePaddedCode(initCode.Span);
        return new CodeInfo(executionBuffer, initCode.Length);
    }

    // Keep the memory load and inline-copy setup out of each fork's CREATE handler.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static partial bool TryLoadInitCode(ref EvmPooledMemory memory, in UInt256 location, in UInt256 length, int callDepth, out ReadOnlyMemory<byte> initCode) =>
        memory.TryLoadOwned(in location, in length, out initCode, forExecution: true);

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
    /// The padded copy is built on first execution and replaces the caller's code, so the code is held once;
    /// a view of <see cref="Code"/> taken earlier stays valid.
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
