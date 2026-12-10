// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Nethermind.PQ.Hashing;
using NUnit.Framework;

namespace Nethermind.Core.Test.Crypto;

/// <summary>Every Keccak-f[1600] path of the vendored leanSPHINCS engine that this CPU can run, against
/// <see cref="KeccakF1600.PermutePlain"/>.</summary>
/// <remarks>The verifier only reaches the path its CPU picks, so a path is otherwise untested on runners that pick another.</remarks>
public class KeccakF1600PathTests
{
    private const int Lanes = KeccakF1600.Lanes;
    private const int States = KeccakF1600.Width;
    private const int Trials = 200;

    public delegate void Permutation(ref ulong state);

    [TestCaseSource(nameof(OneStatePaths))]
    public void OneState_MatchesPlain(Permutation permute)
    {
        Random random = new(0x4b53);
        ulong[] expected = new ulong[Lanes];
        ulong[] actual = new ulong[Lanes];
        for (int trial = 0; trial < Trials; trial++)
        {
            RandomState(random, expected, trial);
            expected.CopyTo(actual, 0);
            KeccakF1600.PermutePlain(ref expected[0]);
            permute(ref actual[0]);
            Assert.That(actual, Is.EqualTo(expected), $"trial {trial}");
        }
    }

    /// <summary>The paths of <see cref="KeccakF1600Single.PermuteFirst4"/>, which ends every Keccak-256 of the verifier:
    /// lanes 0 to 3 are permuted and lanes 4 to 24 keep their values.</summary>
    [TestCaseSource(nameof(FirstFourPaths))]
    public void FirstFour_MatchesPlain(Permutation permute)
    {
        Random random = new(0x4b34);
        ulong[] input = new ulong[Lanes];
        ulong[] expected = new ulong[Lanes];
        ulong[] actual = new ulong[Lanes];
        for (int trial = 0; trial < Trials; trial++)
        {
            RandomState(random, input, trial);
            input.CopyTo(expected, 0);
            input.CopyTo(actual, 0);
            KeccakF1600.PermutePlain(ref expected[0]);
            input.AsSpan(4).CopyTo(expected.AsSpan(4));
            permute(ref actual[0]);
            Assert.That(actual, Is.EqualTo(expected), $"trial {trial}");
        }
    }

    [TestCaseSource(nameof(EightStatePaths))]
    public void EightStates_MatchPlain(Permutation permute)
    {
        Random random = new(0x4b38);
        ulong[] lanes = new ulong[Lanes * States];
        ulong[][] expected = new ulong[States][];
        for (int trial = 0; trial < Trials; trial++)
        {
            for (int s = 0; s < States; s++)
            {
                expected[s] = new ulong[Lanes];
                RandomState(random, expected[s], trial + s);
                for (int i = 0; i < Lanes; i++) lanes[States * i + s] = expected[s][i];
                KeccakF1600.PermutePlain(ref expected[s][0]);
            }

            permute(ref lanes[0]);
            for (int s = 0; s < States; s++)
            {
                for (int i = 0; i < Lanes; i++)
                {
                    if (lanes[States * i + s] != expected[s][i]) Assert.Fail($"trial {trial}, state {s}, lane {i}");
                }
            }
        }
    }

    private static IEnumerable<TestCaseData> OneStatePaths()
    {
        yield return Path("Permute", KeccakF1600Single.Permute, true);
        yield return Path("Fallback", KeccakF1600Single.PermuteFallback, true);
        yield return Path("ScalarMemory", KeccakF1600Single.PermuteScalarMemory, true);
        yield return Path("ScalarTwoRound", KeccakF1600Single.PermuteScalarTwoRound, true);
        yield return Path("Avx512FusedLateRho", KeccakF1600Single.PermuteAvx512FusedLateRho, Avx512F.IsSupported);
#if NET11_0_OR_GREATER
        yield return Path("LanesSha3", KeccakF1600Single.PermuteLanesSha3, Sha3.IsSupported);
#endif
    }

    private static IEnumerable<TestCaseData> FirstFourPaths()
    {
        yield return Path("PermuteFirst4", KeccakF1600Single.PermuteFirst4, true);
        yield return Path("Fallback", KeccakF1600Single.PermuteFirst4Fallback, true);
        yield return Path("Avx512", KeccakF1600Single.PermuteFirst4Avx512, Avx512F.IsSupported);
#if NET11_0_OR_GREATER
        yield return Path("LanesSha3", KeccakF1600Single.PermuteFirst4LanesSha3, Sha3.IsSupported);
#endif
    }

    private static IEnumerable<TestCaseData> EightStatePaths()
    {
        yield return Path("X8", KeccakF1600.PermuteX8, true);
        yield return Path("X8Scalar", KeccakF1600.PermuteX8Scalar, true);
        yield return Path("X8Avx2", KeccakF1600.PermuteX8Avx2, Avx2.IsSupported);
        yield return Path("X8Avx512", KeccakF1600.PermuteX8Avx512, Avx512F.IsSupported);
        yield return Path("X8Neon", KeccakF1600.PermuteX8Neon, AdvSimd.Arm64.IsSupported);
        yield return Path("X8NeonBase", KeccakF1600.PermuteX8NeonBase, AdvSimd.Arm64.IsSupported);
    }

    private static TestCaseData Path(string name, Permutation permute, bool supported)
    {
        TestCaseData data = new TestCaseData(permute).SetArgDisplayNames(name);
        return supported ? data : data.Ignore("not supported by this CPU");
    }

    private static void RandomState(Random random, ulong[] state, int trial)
    {
        for (int i = 0; i < state.Length; i++) state[i] = (ulong)random.NextInt64() ^ ((ulong)random.Next() << 63);
        if (trial % 7 == 1) state[random.Next(state.Length)] = ulong.MaxValue;
        if (trial % 11 == 2) Array.Fill(state, ulong.MaxValue);
    }
}
