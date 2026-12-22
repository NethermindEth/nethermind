// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;

namespace Nethermind.PQ.Test;

/// <summary>
/// A deliberately simple second implementation of leanSig, written straight from the Python text of the lean
/// specification (src/lean_spec/spec/crypto/xmss/*.py and src/lean_spec/spec/crypto/poseidon.py): canonical field
/// elements in ulong with %, the textbook Poseidon permutation with the dense circulant matrix, lists instead of
/// buffers, SHAKE128 from BouncyCastle, and no batching. It shares nothing with the library except the
/// constant tables, which are the specification's own.
/// </summary>
internal static partial class LeanSigReference
{
    internal const ulong P = 2147483649UL - 16777216UL; // 2^31 - 2^24 + 1

    // ---- Field and permutation (koalabear.py, poseidon.py) ----

    private static ulong[,] Circulant(uint[] firstRow)
    {
        int n = firstRow.Length;
        ulong[,] m = new ulong[n, n];
        // np.roll(first_row, i): row i is the first row rolled right by i positions.
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                m[i, (j + i) % n] = firstRow[j] % P;
        return m;
    }

    private static readonly ulong[,] Mds16 = Circulant(Nethermind.PQ.Ethereum.LeanSig.LeanSigPoseidonConstants.MdsFirstRow16);
    private static readonly ulong[,] Mds24 = Circulant(Nethermind.PQ.Ethereum.LeanSig.LeanSigPoseidonConstants.MdsFirstRow24);

    /// <summary>The permutation exactly as _permute_jit: constants, S-box, dense MDS in every round.</summary>
    internal static ulong[] Permute(ulong[] input)
    {
        int width = input.Length;
        uint[] constants = width == 16
            ? Nethermind.PQ.Ethereum.LeanSig.LeanSigPoseidonConstants.RoundConstants16
            : Nethermind.PQ.Ethereum.LeanSig.LeanSigPoseidonConstants.RoundConstants24;
        ulong[,] mds = width == 16 ? Mds16 : Mds24;
        int halfFull = 4, partial = width == 16 ? 20 : 23;
        ulong[] state = (ulong[])input.Clone();
        int index = 0;
        for (int round = 0; round < 2 * halfFull + partial; round++)
        {
            for (int i = 0; i < width; i++) state[i] = (state[i] + constants[index++]) % P;
            bool isFull = round < halfFull || round >= halfFull + partial;
            for (int i = 0; i < (isFull ? width : 1); i++) state[i] = state[i] * state[i] % P * state[i] % P;
            ulong[] next = new ulong[width];
            for (int i = 0; i < width; i++)
            {
                ulong sum = 0;
                for (int j = 0; j < width; j++) sum += mds[i, j] * state[j] % P;
                next[i] = sum % P;
            }
            state = next;
        }
        return state;
    }

    /// <summary>The same permutation with BigInteger arithmetic and modular reduction after every operation.</summary>
    internal static ulong[] PermuteBig(ulong[] input)
    {
        int width = input.Length;
        uint[] constants = width == 16
            ? Nethermind.PQ.Ethereum.LeanSig.LeanSigPoseidonConstants.RoundConstants16
            : Nethermind.PQ.Ethereum.LeanSig.LeanSigPoseidonConstants.RoundConstants24;
        uint[] firstRow = width == 16
            ? Nethermind.PQ.Ethereum.LeanSig.LeanSigPoseidonConstants.MdsFirstRow16
            : Nethermind.PQ.Ethereum.LeanSig.LeanSigPoseidonConstants.MdsFirstRow24;
        BigInteger p = P;
        BigInteger[] state = input.Select(x => new BigInteger(x)).ToArray();
        int halfFull = 4, partial = width == 16 ? 20 : 23, index = 0;
        for (int round = 0; round < 2 * halfFull + partial; round++)
        {
            for (int i = 0; i < width; i++) state[i] = (state[i] + constants[index++]) % p;
            bool isFull = round < halfFull || round >= halfFull + partial;
            for (int i = 0; i < (isFull ? width : 1); i++) state[i] = BigInteger.ModPow(state[i], 3, p);
            BigInteger[] next = new BigInteger[width];
            for (int i = 0; i < width; i++)
            {
                BigInteger sum = 0;
                for (int j = 0; j < width; j++) sum += firstRow[((j - i) % width + width) % width] * state[j];
                next[i] = sum % p;
            }
            state = next;
        }
        return state.Select(x => (ulong)x).ToArray();
    }
}
