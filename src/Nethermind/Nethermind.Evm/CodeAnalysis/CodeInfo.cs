// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.Precompiles;
using Nethermind.Int256;

namespace Nethermind.Evm.CodeAnalysis;

public sealed partial class CodeInfo : IEquatable<CodeInfo>
{
    // Empty
    private CodeInfo() { }
    private CodeInfo(JumpDestinationAnalyzer analyzer) => _analyzer = analyzer;

    // Regular contract
    public CodeInfo(ReadOnlyMemory<byte> code)
    {
        InitializeCode(code);
        if (code.Length == 0)
        {
            _analyzer = _emptyAnalyzer;
        }
        else
        {
            _analyzer = new JumpDestinationAnalyzer(this);
        }
    }

    // Precompile
    public CodeInfo(IPrecompile? precompile)
    {
        Precompile = precompile;
        _analyzer = null;
    }

    /// <summary>Creates a precompile descriptor that also exposes its stored bytecode to code inspection operations.</summary>
    /// <param name="precompile">The implementation used when the descriptor is dispatched as a precompile.</param>
    /// <param name="code">The stored bytecode exposed by code inspection operations.</param>
    /// <remarks>The bytecode is not analyzed for regular EVM execution because precompile dispatch handles it.</remarks>
    public CodeInfo(IPrecompile precompile, ReadOnlyMemory<byte> code)
    {
        Precompile = precompile;
        InitializeCode(code);
        _analyzer = null;
    }

    public partial ReadOnlyMemory<byte> Code { get; }
    public partial ReadOnlySpan<byte> CodeSpan { get; }

    /// <summary>The length of <see cref="Code"/>.</summary>
    internal partial int CodeLength { get; }

    partial void InitializeCode(ReadOnlyMemory<byte> code);

    /// <summary>Creates the code info that a creation frame at <paramref name="callDepth"/> runs <paramref name="initCode"/> with.</summary>
    /// <param name="initCode">The init code, from <see cref="LoadInitCode"/> or owned by the caller.</param>
    /// <param name="callDepth">The call depth of the creation frame.</param>
    /// <param name="executionBuffer">The owned padded array returned for these bytes by <see cref="LoadInitCode"/>, if available.</param>
    internal static partial CodeInfo ForInitCode(ReadOnlyMemory<byte> initCode, int callDepth, byte[]? executionBuffer = null);

    /// <summary>
    /// Loads the <paramref name="length"/> bytes of <paramref name="memory"/> at <paramref name="location"/> as the init code
    /// of a creation frame at <paramref name="callDepth"/>, for <see cref="ForInitCode"/>.
    /// </summary>
    /// <param name="memory">The memory of the creating frame, whose expansion over the range has been charged.</param>
    /// <param name="location">The start of the init code in <paramref name="memory"/>.</param>
    /// <param name="length">The length of the init code.</param>
    /// <param name="callDepth">The call depth of the creation frame.</param>
    /// <param name="executionBuffer">Receives the owned padded array when the load prepares one for the child.</param>
    /// <returns>The init code in natural byte order.</returns>
    internal static partial ReadOnlyMemory<byte> LoadInitCode(ref EvmPooledMemory memory, in UInt256 location, in UInt256 length, int callDepth, out byte[]? executionBuffer);

    /// <summary>The number of zero bytes that follow <see cref="ExecutionCodeSpan"/> in its backing array.</summary>
    /// <remarks>
    /// A PUSH32 in the last byte reads 32 immediate bytes, and the next opcode read then lands on the
    /// next-to-last padding byte, which is STOP; the guest reads that opcode together with the byte after it.
    /// </remarks>
    internal const int ExecutionPadding = 34;

    /// <summary>The code that dispatch runs, followed in memory by <see cref="ExecutionPadding"/> zero bytes.</summary>
    /// <remarks>
    /// Untraced dispatch reads into the padding instead of checking the program counter against the code
    /// length. The padding is never JUMPDEST, and jump destinations are bounded by the code length anyway.
    /// </remarks>
    internal partial ReadOnlySpan<byte> ExecutionCodeSpan { get; }

    internal static byte[] CreatePaddedCode(ReadOnlySpan<byte> code)
    {
        byte[] padded = CreateExecutionBuffer(code.Length);
        code.CopyTo(padded);
        return padded;
    }

    /// <summary>Allocates a buffer for <paramref name="codeLength"/> code bytes followed by <see cref="ExecutionPadding"/> zero bytes.</summary>
    internal static byte[] CreateExecutionBuffer(int codeLength)
    {
        byte[] buffer = GC.AllocateUninitializedArray<byte>(codeLength + ExecutionPadding);
        buffer.AsSpan(codeLength).Clear();
        return buffer;
    }
    private Address? _delegatedAddress;

    /// <summary>The address a delegation indicator of either form, EIP-7702 <c>0xef0100</c> or EIP-7851 <c>0xef0101</c>, names.</summary>
    /// <remarks>Fork-independent, as the instance is cached by code hash: callers gate the <c>0xef0101</c> form with
    /// <see cref="IsEcdsaDisabledDelegation"/>.</remarks>
    internal Address? DelegatedAddress
    {
        get
        {
            if (CodeLength != Eip7702Constants.DelegationHeaderLength + Address.Size)
            {
                return null;
            }

            Address? delegatedAddress = Volatile.Read(ref _delegatedAddress);
            if (delegatedAddress is not null)
            {
                return delegatedAddress;
            }

            ReadOnlySpan<byte> code = CodeSpan;
            if (!Eip7851Constants.IsAnyDelegatedCode(code))
            {
                return null;
            }

            Address parsedAddress = new(code[Eip7702Constants.DelegationHeaderLength..]);
            return Interlocked.CompareExchange(ref _delegatedAddress, parsedAddress, null) ?? parsedAddress;
        }
    }

    /// <summary>Whether the code is an EIP-7851 ECDSA-disabled delegation indicator, <c>0xef0101 || delegate_address</c>.</summary>
    internal bool IsEcdsaDisabledDelegation => Eip7851Constants.IsEcdsaDisabledDelegatedCode(CodeSpan);

    /// <summary>The delegate this code executes under <paramref name="spec"/>, or <see langword="null"/> when it is not a delegation there.</summary>
    /// <remarks>A parsed indicator is 23 bytes starting <c>0xef01</c>, so its third byte alone tells the two forms apart.</remarks>
    internal Address? GetDelegatedAddress(IReleaseSpec spec) =>
        DelegatedAddress is { } delegated && spec.IsEip7702Enabled
        && (CodeSpan[Eip7702Constants.DelegationHeaderLength - 1] == 0x00 || spec.IsEip7851Enabled) ? delegated : null;

    public IPrecompile? Precompile { get; }

    private readonly JumpDestinationAnalyzer? _analyzer;
    /// <summary>The keccak of the code, stamped when a cache stores this instance.</summary>
    /// <remarks>An instance that never passed through <c>ICodeCache.Set</c> — a precompile,
    /// <see cref="Empty"/>, or anything resolved under <c>NoopCodeCache</c> — reports <c>default</c>
    /// rather than its own hash. See <see cref="StampCodeHash"/> for why it cannot be re-pointed.</remarks>
    public ValueHash256 CodeHash { get; private set; }

    /// <summary>Stamps the keccak of this instance's code, as an <c>ICodeCache</c> does on insert.</summary>
    /// <remarks><c>CacheCodeInfoRepository</c>'s last-resolved memo decides which bytecode executes from
    /// this value alone, so a stamp that is not the keccak of <see cref="CodeSpan"/> would silently serve
    /// the wrong contract. Re-stamping the same hash is allowed — two threads may race to cache the same
    /// code — but re-pointing an instance at a different one is not.</remarks>
    /// <exception cref="InvalidOperationException">The instance already carries a different hash.</exception>
    internal void StampCodeHash(in ValueHash256 codeHash)
    {
        if (CodeHash != default && CodeHash != codeHash) ThrowRestamped(in codeHash);
        CodeHash = codeHash;

        [DoesNotReturn, StackTraceHidden]
        void ThrowRestamped(in ValueHash256 attempted)
            => throw new InvalidOperationException($"{nameof(CodeInfo)} carrying {CodeHash} cannot be re-stamped as {attempted}");
    }

    /// <summary>
    /// Returns <c>true</c> when this instance represents non-executable empty bytecode.
    /// </summary>
    /// <remarks>
    /// Empty code is represented by the shared analyzer sentinel so fast paths can test this without inspecting bytecode.
    /// Constructors that create zero-length executable bytecode must assign the sentinel to preserve that invariant.
    /// </remarks>
    public bool IsEmpty => ReferenceEquals(_analyzer, _emptyAnalyzer);
    public bool IsPrecompile => Precompile is not null;

    public bool ValidateJump(int destination)
        => _analyzer?.ValidateJump(destination) ?? false;

    /// <summary>The jump-destination bitmap of this code, built on first use.</summary>
    internal long[] JumpDestinationBitmap
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _analyzer?.JumpDestinationBitmap ?? JumpDestinationAnalyzer.EmptyBitmap;
    }

    /// <summary>The EIP-7979 bitmap of <c>JUMPDEST</c> and <c>CALLDEST</c> positions in this code, built on first use.</summary>
    internal long[] JumpAndCallDestinationBitmap
        => _analyzer?.JumpAndCallDestinationBitmap ?? JumpDestinationAnalyzer.EmptyBitmap;

    public override bool Equals(object? obj)
        => Equals(obj as CodeInfo);

    public override int GetHashCode()
    {
        if (IsPrecompile)
            return Precompile?.GetType().GetHashCode() ?? 0;
        return CodeSpan.FastHash();
    }

    public bool Equals(CodeInfo? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;
        if (IsPrecompile || other.IsPrecompile)
            return Precompile?.GetType() == other.Precompile?.GetType();
        return CodeSpan.SequenceEqual(other.CodeSpan);
    }
}
