// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Evm.Precompiles;

/// <summary>
///     https://github.com/ethereum/EIPs/blob/vbuterin-patch-2/EIPS/bigint_modexp.md
/// </summary>
[Obsolete("Pre-eip2565 implementation")]
public partial class ModExpPrecompilePreEip2565 : IPrecompile<ModExpPrecompilePreEip2565>
{
    public static ModExpPrecompilePreEip2565 Instance { get; } = new();
    private static readonly UInt256 Eight = 8;

    private ModExpPrecompilePreEip2565()
    {
    }

    public string Name => "MODEXP";

    public ulong BaseGasCost(IReleaseSpec releaseSpec) => 0UL;

    public ReadOnlyMemory<byte> NormalizeInput(ReadOnlyMemory<byte> inputData)
    {
        const int headerLen = 96;
        if (inputData.Length <= headerLen) return inputData;

        ReadOnlySpan<byte> span = inputData.Span;
        int baseLen = ReadCappedLength32(span[..32]);
        int expLen = ReadCappedLength32(span.Slice(32, 32));
        int modLen = ReadCappedLength32(span.Slice(64, 32));

        // Header alone determines the output when any length saturated or base/mod short-circuit to empty.
        if (baseLen == int.MaxValue || expLen == int.MaxValue || modLen == int.MaxValue || (baseLen == 0 && modLen == 0))
            return inputData[..headerLen];

        long end = headerLen + (long)baseLen + expLen + modLen;
        return end < inputData.Length ? inputData[..(int)end] : inputData;
    }

    // Reads a 32-byte big-endian length field, saturating to int.MaxValue if the value exceeds it.
    private static int ReadCappedLength32(ReadOnlySpan<byte> span)
    {
        // If any of the upper 28 bytes are set the value cannot fit in a non-negative int.
        if (span[..28].IndexOfAnyExcept((byte)0) >= 0) return int.MaxValue;
        uint low = BinaryPrimitives.ReadUInt32BigEndian(span[28..]);
        return low > int.MaxValue ? int.MaxValue : (int)low;
    }

    public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
    {
        try
        {
            return inputData.Length >= 96
                ? DataGasCostInternal(inputData.Span.Slice(0, 96), inputData)
                : DataGasCostInternal(inputData, releaseSpec);
        }
        catch (OverflowException)
        {
            return ulong.MaxValue;
        }
    }

    private static ulong DataGasCostInternal(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
    {
        Span<byte> extendedInput = stackalloc byte[96];
        inputData[..Math.Min(96, inputData.Length)].Span
            .CopyTo(extendedInput[..Math.Min(96, inputData.Length)]);

        return DataGasCostInternal(extendedInput, inputData);
    }

    private static ulong DataGasCostInternal(ReadOnlySpan<byte> extendedInput, ReadOnlyMemory<byte> inputData)
    {
        UInt256 baseLength = new(extendedInput[..32], true);
        UInt256 expLength = new(extendedInput.Slice(32, 32), true);
        UInt256 modulusLength = new(extendedInput.Slice(64, 32), true);

        if (!TryGetOperandComplexity(UInt256.Max(baseLength, modulusLength), out UInt256 complexity))
            return ulong.MaxValue;

        // An exponent that starts at or past the end of the input, including past int.MaxValue, reads as zero.
        ReadOnlySpan<byte> expSignificantBytes = inputData.Length > 96 && baseLength < (uint)(inputData.Length - 96)
            ? inputData.Span.SliceWithZeroPaddingEmptyOnError(96 + (int)baseLength, (int)UInt256.Min(expLength, 32))
            : default;

        UInt256 lengthOver32 = expLength <= 32 ? 0 : expLength - 32;
        UInt256 adjusted = AdjustedExponentLength(lengthOver32, expSignificantBytes);
        // A product that does not fit in 256 bits is far above any gas limit: saturate instead of wrapping.
        if (UInt256.MultiplyOverflow(complexity, UInt256.Max(adjusted, UInt256.One), out UInt256 product))
        {
            return ulong.MaxValue;
        }

        UInt256 gas = product / 20;
        return gas > ulong.MaxValue ? ulong.MaxValue : (ulong)gas;
    }

    internal static bool TryGetOperandComplexity(in UInt256 operandLength, out UInt256 complexity)
    {
        if (operandLength > ulong.MaxValue)
        {
            complexity = default;
            return false;
        }

        complexity = MultComplexity(operandLength);
        return true;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Split by build: the body is the only BigInteger user in the EVM, and EIP-2565 has been active
    /// since Berlin, so a guest built for later forks can never reach it.
    /// </remarks>
    public partial Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec);

    private static UInt256 MultComplexity(in UInt256 adjustedExponentLength)
    {
        if (adjustedExponentLength <= 64)
        {
            return adjustedExponentLength * adjustedExponentLength;
        }

        if (adjustedExponentLength <= 1024)
        {
            return adjustedExponentLength * adjustedExponentLength / 4 + 96 * adjustedExponentLength - 3072;
        }

        // The square can exceed 256 bits; when it fits, the length is below 2^128 and the sum cannot overflow.
        if (UInt256.MultiplyOverflow(adjustedExponentLength, adjustedExponentLength, out UInt256 square))
        {
            return UInt256.MaxValue;
        }

        return square / 16 + 480 * adjustedExponentLength - 199680;
    }

    private static UInt256 AdjustedExponentLength(in UInt256 lengthOver32, ReadOnlySpan<byte> exponent)
    {
        bool overflow = false;
        bool underflow = false;
        UInt256 result;

        int leadingZeros = exponent.LeadingZerosCount();
        if (leadingZeros == exponent.Length)
        {
            overflow |= UInt256.MultiplyOverflow(lengthOver32, Eight, out result);
            return overflow ? UInt256.MaxValue : result;
        }

        overflow |= UInt256.AddOverflow(lengthOver32, (UInt256)exponent.Length, out result);
        underflow |= UInt256.SubtractUnderflow(result, (UInt256)leadingZeros, out result);
        underflow |= UInt256.SubtractUnderflow(result, UInt256.One, out result);
        overflow |= UInt256.MultiplyOverflow(result, Eight, out result);
        overflow |= UInt256.AddOverflow(result, (UInt256)exponent[leadingZeros].GetHighestSetBitIndex(), out result);
        underflow |= UInt256.SubtractUnderflow(result, UInt256.One, out result);

        return overflow ? UInt256.MaxValue : underflow ? UInt256.MinValue : result;
    }
}
