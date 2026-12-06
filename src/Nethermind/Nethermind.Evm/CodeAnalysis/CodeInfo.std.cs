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

    /// <summary>The gas below which the headroom dispatch table cannot run this code; see <see cref="JumpDestinationAnalyzer.HeadroomGas"/>.</summary>
    /// <remarks>A precompile's stored bytecode has no analyzer to cache it in, and is worked out on each call.</remarks>
    internal ulong HeadroomGas => _analyzer?.HeadroomGas ?? JumpDestinationAnalyzer.ComputeHeadroomGas(CodeSpan);

    /// <summary>The stack fits of this code's stretches over <paramref name="bitmap"/>, the jump destinations a frame validates against, or null while none is built; see <see cref="StackEntryMap"/>.</summary>
    /// <remarks>A precompile's stored bytecode has no analyzer and no jump destination, so it starts nowhere unchecked.</remarks>
    internal StackEntryMap? FindStackEntryMap(long[] bitmap) => _analyzer is null ? StackEntryMap.None : _analyzer.FindStackEntryMap(bitmap);

    /// <summary>Builds and publishes the map over <paramref name="bitmap"/>, unless a thread already claimed it.</summary>
    /// <returns>Whether this call built it.</returns>
    internal bool TryBuildStackEntryMap(long[] bitmap) => _analyzer?.TryBuildStackEntryMap(bitmap) ?? false;

    /// <summary>
    /// The opcodes untraced dispatch has run in this code while it had no stack map, which decide when one is built: by
    /// the frame that brings the count to <see cref="StackMapOpcodesPerByte"/> opcodes per byte of code, as it ends.
    /// </summary>
    /// <remarks>
    /// The map costs time linear in the code, up to tens of nanoseconds a byte, so code pays for it only once it has run
    /// enough opcodes to cover it: initcode, which runs once, and code run rarely or briefly seldom do. Every table
    /// gives the same results, so the count only picks a speed. It is a plain field: frames of the code on other threads
    /// may lose counts, which only delays the build.
    /// </remarks>
    internal long DispatchedOpcodes;

    /// <summary>The opcodes per byte of code dispatch runs in it before a frame of it builds its stack map.</summary>
    /// <remarks>Mutable for tests; at zero a frame builds the map as it starts, so every frame runs with it.</remarks>
    internal static long StackMapOpcodesPerByte = 1024;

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
