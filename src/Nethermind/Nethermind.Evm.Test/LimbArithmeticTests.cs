// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using Nethermind.Core;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// MUL, DIV, SDIV, MOD and SMOD as the opcode body computes them, against the <see cref="UInt256"/> and
/// <see cref="Int256"/> routine behind each opcode, on operands biased to limb and sign boundaries.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class LimbArithmeticTests
{
    public enum Op { Mul, Div, SDiv, Mod, SMod }

    private static readonly UInt256 Min = new(0, 0, 0, 1UL << 63);

    [Test]
    public void Edge_operand_pairs_match_the_routines([Values] Op op)
    {
        UInt256[] edges = EdgeOperands();
        long fast = 0;
        foreach (UInt256 a in edges)
        {
            foreach (UInt256 b in edges)
                fast += Check(op, a, b);
        }

        Assert.That(fast, Is.GreaterThan(0));
    }

    [Test]
    public void Random_operand_pairs_match_the_routines([Values] Op op) => RunRandom(op, 200_000, seed: 0x5eed + (int)op);

    [Test]
    [Explicit("Long differential run")]
    public void Random_operand_pairs_match_the_routines_long([Values] Op op) => RunRandom(op, 20_000_000, seed: 0x1a2b3c + (int)op);

    private static void RunRandom(Op op, int pairs, int seed)
    {
        Random random = new(seed);
        long fast = 0;
        for (int i = 0; i < pairs; i++)
        {
            UInt256 a = Operand(random);
            UInt256 b = random.Next(4) == 0 ? Near(random, a) : Operand(random);
            fast += Check(op, a, b);
        }

        // Without the 128-by-64-bit hardware division, DIV, SDIV, MOD and SMOD take the limb path only for
        // one-limb magnitudes, too few of the generated pairs for the coverage bound; every pair is still checked.
        if (op == Op.Mul || X86Base.X64.IsSupported)
            Assert.That(fast, Is.GreaterThan(pairs / 8), "too few pairs took the limb path for the run to cover it");
    }

    /// <returns>1 when the pair took the limb path.</returns>
    private static int Check(Op op, in UInt256 a, in UInt256 b) => op switch
    {
        Op.Mul => Check<EvmInstructions.OpMul>(a, b),
        Op.Div => Check<EvmInstructions.OpDiv>(a, b),
        Op.SDiv => Check<EvmInstructions.OpSDiv>(a, b),
        Op.Mod => Check<EvmInstructions.OpMod>(a, b),
        _ => Check<EvmInstructions.OpSMod>(a, b),
    };

    private static int Check<TOp>(in UInt256 a, in UInt256 b)
        where TOp : struct, EvmInstructions.IOpMath2Param
    {
        TOp.Operation(in a, in b, out UInt256 expected);

        // The opcode body, as dispatch runs it.
        Span<byte> buffer = stackalloc byte[2 * EvmStack.WordSize];
        EvmStack stack = new(0, ref buffer[0], ReadOnlySpan<byte>.Empty, null);
        stack.PushUInt256<OffFlag>(in b);
        stack.PushUInt256<OffFlag>(in a);
        EvmExceptionType status = EvmInstructions.Math2ParamCore<TOp, OffFlag, OnFlag>(ref stack);
        stack.PopUInt256(out UInt256 actual);
        if (status != EvmExceptionType.None || actual != expected || stack.Head != 0)
            Assert.Fail($"{typeof(TOp).Name}({a}, {b}): {status} {actual}, expected {expected}");

        // The limb path alone, and that it leaves both slots as they were when it declines.
        Span<byte> slots = stackalloc byte[2 * EvmStack.WordSize];
        Unsafe.WriteUnaligned(ref slots[0], b);
        Unsafe.WriteUnaligned(ref slots[EvmStack.WordSize], a);
        if (EvmInstructions.TryLimbArithmetic<TOp>(ref slots[0]))
        {
            UInt256 limbs = Unsafe.ReadUnaligned<UInt256>(ref slots[0]);
            if (limbs != expected)
                Assert.Fail($"{typeof(TOp).Name}({a}, {b}) on limbs: {limbs}, expected {expected}");
            return 1;
        }

        if (Unsafe.ReadUnaligned<UInt256>(ref slots[0]) != b || Unsafe.ReadUnaligned<UInt256>(ref slots[EvmStack.WordSize]) != a)
            Assert.Fail($"{typeof(TOp).Name}({a}, {b}) declined but changed a slot");
        return 0;
    }

    private static UInt256[] EdgeOperands()
    {
        List<UInt256> magnitudes =
        [
            UInt256.Zero, UInt256.One, 2, 3, 7, 10, 1_000_000, 1_000_000_000_000_000_000,
            (UInt256)BigInteger.Pow(10, 36),
        ];
        for (int bit = 31; bit < 256; bit++)
        {
            if (bit % 64 is not (31 or 32 or 62 or 63 or 0 or 1))
                continue;

            UInt256 power = UInt256.One << bit;
            magnitudes.Add(power - 1);
            magnitudes.Add(power);
            magnitudes.Add(power + 1);
        }

        magnitudes.Add(new UInt256(ulong.MaxValue, ulong.MaxValue, 0, 0) - 2);
        magnitudes.Add(new UInt256(0x8000_0000_0000_0001, 0x7fff_ffff_ffff_ffff, 0, 0));
        magnitudes.Add(new UInt256(0x1234_5678_9abc_def0, 1, 0, 0));
        magnitudes.Add(Min - 1);

        HashSet<UInt256> values = [Min, UInt256.MaxValue];
        foreach (UInt256 magnitude in magnitudes)
        {
            values.Add(magnitude);
            values.Add(Negate(magnitude));
        }

        return [.. values];
    }

    /// <summary>A word of random shape: one to four limbs, a sign, a power of two or a value next to a limb boundary.</summary>
    private static UInt256 Operand(Random random)
    {
        UInt256 value;
        switch (random.Next(8))
        {
            case 0:
                value = Limbs(random, 1);
                break;
            case 1:
            case 2:
                value = Limbs(random, 2);
                break;
            case 3:
                value = Limbs(random, random.Next(3, 5));
                break;
            case 4:
                // Next to 2^(64k), or 2^256 itself, which wraps to a small negative.
                value = (UInt256.One << (64 * random.Next(1, 4))) + (ulong)random.Next(8);
                value = Subtract(value, 4);
                if (random.Next(4) == 0)
                    value = Subtract((ulong)random.Next(8), 4);
                break;
            case 5:
                value = (UInt256.One << random.Next(256)) + (ulong)random.Next(3);
                value = Subtract(value, 1);
                break;
            case 6:
                value = Min + (ulong)random.Next(3);
                value = Subtract(value, 1);
                break;
            default:
                value = (UInt256.One << random.Next(1, 256)) - 1;
                break;
        }

        return random.Next(3) == 0 ? Negate(value) : value;
    }

    /// <summary>A divisor near <paramref name="a"/> shifted down, which stresses the quotient estimate.</summary>
    private static UInt256 Near(Random random, in UInt256 a)
    {
        UInt256 magnitude = (long)a.u3 < 0 ? Negate(a) : a;
        UInt256 value = Subtract((magnitude >> random.Next(0, 72)) + (ulong)random.Next(5), 2);
        return random.Next(2) == 0 ? Negate(value) : value;
    }

    /// <summary>A random value of <paramref name="limbs"/> limbs, its top limb cut to a random width.</summary>
    private static UInt256 Limbs(Random random, int limbs)
    {
        Span<ulong> parts = stackalloc ulong[4];
        for (int i = 0; i < limbs; i++)
            parts[i] = (ulong)random.NextInt64() ^ ((ulong)random.Next(2) << 63);

        parts[limbs - 1] >>= random.Next(64);
        return new UInt256(parts[0], parts[1], parts[2], parts[3]);
    }

    private static UInt256 Negate(in UInt256 value) => Subtract(UInt256.Zero, value);

    /// <summary><paramref name="a"/> - <paramref name="b"/> modulo 2^256.</summary>
    private static UInt256 Subtract(in UInt256 a, in UInt256 b)
    {
        UInt256.Subtract(in a, in b, out UInt256 difference);
        return difference;
    }
}
