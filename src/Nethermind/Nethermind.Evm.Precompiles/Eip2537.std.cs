// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Threading;

namespace Nethermind.Evm.Precompiles;

internal static partial class Eip2537
{
    /// <summary>Decodes and validates one input item into its destination buffer.</summary>
    internal interface IItemDecoder
    {
        Result Decode(int index);
    }

    /// <summary>
    /// Runs <paramref name="decoder"/> for every index in [0, <paramref name="count"/>), stopping early once one fails.
    /// </summary>
    /// <returns>The failure of the lowest index that failed to decode, otherwise <see cref="Result.Success"/>.</returns>
    /// <remarks>
    /// Items are decoded within a worker budget: the caller decodes too and never waits for a helper that has not
    /// started, so a call cannot stall when the thread pool is saturated (for example by block prewarming).
    /// The failure reported is the one decoding the items in order meets first, whatever order they run in.
    /// </remarks>
    internal static Result DecodeAll<TDecoder>(int count, TDecoder decoder) where TDecoder : struct, IItemDecoder
    {
#pragma warning disable CS0162 // Unreachable code detected
        if (DisableConcurrency)
        {
            Result result = Result.Success;
            for (int i = 0; i < count && result; i++)
            {
                result = decoder.Decode(i);
            }

            return result;
        }
        else
        {
            using ParallelUnbalancedWork.WorkerScope workerScope = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
            DecodeAllState<TDecoder> state = new(decoder);
            ParallelUnbalancedWork.For(0, count, state, static (index, s) =>
            {
                s.Decode(index);
                return s;
            });

            return state.Result;
        }
#pragma warning restore CS0162 // Unreachable code detected
    }

    private sealed class DecodeAllState<TDecoder>(TDecoder decoder) where TDecoder : struct, IItemDecoder
    {
        private readonly Lock _lock = new();
        private int _failedIndex = int.MaxValue;

        public Result Result { get; private set; } = Result.Success;

        public void Decode(int index)
        {
            // an item after a known failure cannot change which failure is reported
            if (index > Volatile.Read(ref _failedIndex)) return;
            Result local = decoder.Decode(index);
            if (local) return;

            lock (_lock)
            {
                if (index < _failedIndex)
                {
                    Result = local;
                    Volatile.Write(ref _failedIndex, index);
                }
            }
        }
    }

    /// <summary>Adds the two raw points of a G1ADD or G2ADD input and encodes the sum.</summary>
    /// <typeparam name="TField">Fp for G1, Fp2 for G2.</typeparam>
    /// <remarks>
    /// Adds in affine coordinates, so the sum needs one field inversion and no conversion out of projective
    /// coordinates. Both points must be on the curve; EIP-2537 does not require them to be in the subgroup.
    /// </remarks>
    internal static Result<byte[]> AddAffine<TField>(ReadOnlySpan<byte> input) where TField : struct, IBls12381Field<TField>
    {
        int pointLength = 2 * TField.FpCount * LenFp;
        ReadOnlySpan<byte> rawP = input[..pointLength];
        ReadOnlySpan<byte> rawQ = input[pointLength..];

        Result result = TryDecodeAffine(rawP, out TField x1, out TField y1, out bool pIsInfinity);
        if (!result)
            return result.Error!;

        result = TryDecodeAffine(rawQ, out TField x2, out TField y2, out bool qIsInfinity);
        if (!result)
            return result.Error!;

        // adding to infinity point has no effect
        if (pIsInfinity)
            return rawQ.ToArray();

        if (qIsInfinity)
            return rawP.ToArray();

        byte[] output = new byte[pointLength];
        TField numerator, denominator;
        if (TField.AreEqual(x1, x2))
        {
            // Q = -P, which includes P = Q with y = 0
            if (!TField.AreEqual(y1, y2) || TField.IsZero(y1))
                return output;

            // tangent slope 3x^2 / 2y
            TField.Square(x1, out TField xSquared);
            TField.Add(xSquared, xSquared, out numerator);
            TField.Add(numerator, xSquared, out numerator);
            TField.Add(y1, y1, out denominator);
        }
        else
        {
            TField.Sub(y2, y1, out numerator);
            TField.Sub(x2, x1, out denominator);
        }

        TField.Inverse(denominator, out TField slope);
        TField.Mul(numerator, slope, out slope);

        TField.Square(slope, out TField x3);
        TField.Sub(x3, x1, out x3);
        TField.Sub(x3, x2, out x3);

        TField.Sub(x1, x3, out TField y3);
        TField.Mul(y3, slope, out y3);
        TField.Sub(y3, y1, out y3);

        TField.Write(x3, output.AsSpan(0, pointLength / 2));
        TField.Write(y3, output.AsSpan(pointLength / 2));
        return output;
    }

    private static Result TryDecodeAffine<TField>(ReadOnlySpan<byte> raw, out TField x, out TField y, out bool isInfinity)
        where TField : struct, IBls12381Field<TField>
    {
        x = default;
        y = default;
        Result result = ValidateRawPoint(raw, 2 * TField.FpCount, out isInfinity);
        if (!result || isInfinity)
            return result;

        TField.Read(raw[..(raw.Length / 2)], out x);
        TField.Read(raw[(raw.Length / 2)..], out y);

        // y^2 = x^3 + B
        TField.Square(y, out TField left);
        TField.Square(x, out TField right);
        TField.Mul(right, x, out right);
        TField.Add(right, TField.B, out right);
        return TField.AreEqual(left, right) ? Result.Success : Errors.NotOnCurve;
    }
}
