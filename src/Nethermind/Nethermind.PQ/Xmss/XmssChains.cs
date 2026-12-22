// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nethermind.PQ.Xmss;

/// <summary>One WOTS+ chain to run: steps From to To - 1 of chain Chain of the one-time key Ots in the given tree.</summary>
internal readonly ref struct XmssChainJob
{
    internal XmssChainJob(uint layer, ulong tree, uint ots, int chain, int from, int to, ReadOnlySpan<uint> input, int tag)
    {
        Layer = layer; Tree = tree; Ots = ots; Chain = chain; From = from; To = to; Input = input; Tag = tag;
    }

    internal readonly uint Layer;
    internal readonly ulong Tree;
    internal readonly uint Ots;
    internal readonly int Chain;
    internal readonly int From;
    internal readonly int To;
    /// <summary>The eight words of the chain value at step From.</summary>
    internal readonly ReadOnlySpan<uint> Input;
    internal readonly int Tag;
}

/// <summary>Supplies WOTS+ chains to the sixteen lanes and takes their ends.</summary>
internal interface IXmssChainSource
{
    bool Next(out XmssChainJob job);

    /// <summary>The chain with this tag has ended; <paramref name="result"/> holds its eight words.</summary>
    void Done(int tag, scoped ReadOnlySpan<uint> result);
}

/// <summary>
/// Sixteen WOTS+ chains in lockstep (RFC 8391 algorithm 2): every step is the hash F with a key and a mask from the
/// PRF, 4 compressions on each of the sixteen lanes, all of them on word-major buffers (see <see cref="XmssWork"/>). A
/// lane whose chain ended takes the next chain from the source, so that chains of different lengths (signing and
/// verification) keep all lanes busy; the sources hand out the longest chains first.
/// </summary>
internal static class XmssChains
{
    private const int ExtraAt = XmssWork.Size, Total = ExtraAt + 16 * 3 + 8;

    internal static void Run<TSource>(XmssHasher hasher, ref TSource source) where TSource : IXmssChainSource, allows ref struct
    {
        Span<uint> memory = stackalloc uint[Total];
        XmssWork work = new(memory, hasher);
        Span<uint> step = memory.Slice(ExtraAt, 16), result = memory.Slice(ExtraAt + 48, 8);
        Span<int> remaining = MemoryMarshal.Cast<uint, int>(memory.Slice(ExtraAt + 16, 16)), tag = MemoryMarshal.Cast<uint, int>(memory.Slice(ExtraAt + 32, 16));
        remaining.Fill(-1);
        uint active = 0;
        bool more = true;
        try
        {
            while (true)
            {
                if (more && active != 0xFFFF)
                {
                    for (uint free = ~active & 0xFFFF; free != 0 && more; free &= free - 1)
                    {
                        int lane = XmssRows.Lowest(free);
                        while (true)
                        {
                            if (!source.Next(out XmssChainJob job)) { more = false; break; }
                            if (Start(lane, job, work, step, remaining, tag)) { active |= 1u << lane; break; }
                            source.Done(job.Tag, job.Input[..8]);
                        }
                    }
                }
                if (active == 0) break;
                XmssRows.Copy16(ref XmssRows.At(ref work.P0[0], 6), ref step[0]);
                XmssRows.Copy16(ref XmssRows.At(ref work.P1[0], 6), ref step[0]);
                work.F(hasher);
                XmssRows.Increment(ref step[0]);
                for (uint finished = XmssRows.CountDown(ref remaining[0]) & active; finished != 0; finished &= finished - 1)
                {
                    int lane = XmssRows.Lowest(finished);
                    for (int w = 0; w < 8; w++) result[w] = work.S[XmssRows.Lanes * w + lane];
                    active &= ~(1u << lane);
                    source.Done(tag[lane], result);
                }
            }
        }
        finally
        {
            memory.Clear();
        }
    }

    /// <summary>Loads a chain into a lane; returns false if it has no steps (its input is then its result).</summary>
    private static bool Start(int lane, in XmssChainJob job, in XmssWork work, Span<uint> step, Span<int> remaining, Span<int> tag)
    {
        int steps = job.To - job.From;
        remaining[lane] = steps > 0 ? steps : -1;
        if (steps <= 0) return false;
        ReadOnlySpan<uint> input = job.Input;
        if (input.Length < 8) throw new ArgumentException("A chain input has eight words.");
        ref uint p0 = ref MemoryMarshal.GetReference(work.P0), p1 = ref MemoryMarshal.GetReference(work.P1), s = ref MemoryMarshal.GetReference(work.S);
        uint tree = (uint)job.Tree, treeHigh = (uint)(job.Tree >> 32), ots = job.Ots, chain = (uint)job.Chain;
        Unsafe.Add(ref p0, lane) = job.Layer; Unsafe.Add(ref p1, lane) = job.Layer;
        Unsafe.Add(ref p0, 16 + lane) = treeHigh; Unsafe.Add(ref p1, 16 + lane) = treeHigh;
        Unsafe.Add(ref p0, 32 + lane) = tree; Unsafe.Add(ref p1, 32 + lane) = tree;
        Unsafe.Add(ref p0, 64 + lane) = ots; Unsafe.Add(ref p1, 64 + lane) = ots;
        Unsafe.Add(ref p0, 80 + lane) = chain; Unsafe.Add(ref p1, 80 + lane) = chain;
        for (int w = 0; w < 8; w++) Unsafe.Add(ref s, 16 * w + lane) = input[w];
        step[lane] = (uint)job.From;
        tag[lane] = job.Tag;
        return true;
    }
}
