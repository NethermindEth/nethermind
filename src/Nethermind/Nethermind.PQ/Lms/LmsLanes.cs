// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Lms;

/// <summary>One chain to run: steps jFrom to jTo - 1 of the chain with index <see cref="Chain"/> of leaf <see cref="Leaf"/>.</summary>
internal readonly ref struct LmsChainJob
{
    internal LmsChainJob(ReadOnlySpan<byte> identifier, int n, uint leaf, int chain, int from, int to, ReadOnlySpan<byte> input, int tag)
    {
        Identifier = identifier; N = n; Leaf = leaf; Chain = chain; From = from; To = to; Input = input; Tag = tag;
    }

    /// <summary>The key pair identifier I (16 bytes).</summary>
    internal readonly ReadOnlySpan<byte> Identifier;
    /// <summary>The hash output length n, 24 or 32.</summary>
    internal readonly int N;
    /// <summary>The leaf number q.</summary>
    internal readonly uint Leaf;
    /// <summary>The chain index i.</summary>
    internal readonly int Chain;
    /// <summary>The first step j; -1 stands for the derivation of the private element, whose step byte is 0xff.</summary>
    internal readonly int From;
    /// <summary>One more than the last step.</summary>
    internal readonly int To;
    /// <summary>The n bytes that go into the first step.</summary>
    internal readonly ReadOnlySpan<byte> Input;
    /// <summary>Passed back to the source when the chain is done.</summary>
    internal readonly int Tag;
}

/// <summary>Supplies chains to the sixteen lanes and takes their results.</summary>
internal interface ILmsChainSource
{
    /// <summary>Gives the next chain, or returns false when there are no more.</summary>
    bool Next(out LmsChainJob job);

    /// <summary>The chain with this tag has ended; <paramref name="result"/> is its last value as n / 4 words (the big-endian reading of its bytes).</summary>
    void Done(int tag, scoped ReadOnlySpan<uint> result);
}

/// <summary>
/// Sixteen hash chains of LM-OTS in lockstep. A chain step is SHA-256(I || q || i || j || tmp), which is
/// 23 + n bytes and so exactly one padded block. The sixteen blocks live as one word-major buffer (element
/// 16 * word + lane), the form that <see cref="Sha256.CompressX16(ref uint, ref uint)"/> reads, and a step only
/// rewrites the words that hold the previous output and the step byte: no byte buffers, no transposition. When a chain
/// ends its lane takes the next chain from the source, so that all lanes stay busy even if the chains have different
/// lengths (signing and verification).
/// </summary>
internal static class LmsChains
{
    // Layout of the working memory, in elements.
    private const int BlocksAt = 0, StatesAt = 256, InitialAt = 384, ChainAt = 512, StepAt = 528, RemainingAt = 544, TagAt = 560, ResultAt = 576, Total = 592;

    /// <summary>Runs chains from the source (all of hash length <paramref name="n"/>) until it has no more and all lanes are idle.</summary>
    internal static void Run<TSource>(ref TSource source, int n) where TSource : ILmsChainSource, allows ref struct
    {
        int nw = n / 4;
        Span<uint> memory = stackalloc uint[Total];
        memory.Clear();
        Span<uint> blocks = memory.Slice(BlocksAt, 256), states = memory.Slice(StatesAt, 128), initial = memory.Slice(InitialAt, 128);
        Span<uint> chainIndex = memory.Slice(ChainAt, 16), step = memory.Slice(StepAt, 16), result = memory.Slice(ResultAt, 8);
        Span<int> remaining = MemoryMarshal.Cast<uint, int>(memory.Slice(RemainingAt, 16)), tag = MemoryMarshal.Cast<uint, int>(memory.Slice(TagAt, 16));
        Span<ulong> header = stackalloc ulong[3 * LmsRows.Lanes];
        header.Clear();
        for (int w = 0; w < Sha256.StateWords; w++) initial.Slice(LmsRows.Lanes * w, LmsRows.Lanes).Fill(Sha256.InitialState[w]);
        remaining.Fill(-1);
        blocks.Slice(LmsRows.Lanes * 15, LmsRows.Lanes).Fill((uint)(23 + n) * 8);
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
                        int lane = LmsRows.Lowest(free);
                        while (true)
                        {
                            if (!source.Next(out LmsChainJob job)) { more = false; break; }
                            if (job.N != n) throw new InvalidOperationException("All chains of one run must have the same hash length.");
                            if (Start(lane, job, blocks, chainIndex, step, remaining, tag, result, header, nw)) { active |= 1u << lane; break; }
                            source.Done(job.Tag, result[..nw]);
                        }
                    }
                }
                if (active == 0) break;
                LmsRows.Copy128(ref states[0], ref initial[0]);
                Sha256.CompressX16(ref states[0], ref blocks[0]);
                uint finished = LmsRows.CountDown(ref remaining[0]) & active;
                LmsRows.NextBlocks(ref blocks[0], ref states[0], ref chainIndex[0], ref step[0], nw);
                for (; finished != 0; finished &= finished - 1)
                {
                    int lane = LmsRows.Lowest(finished);
                    for (int w = 0; w < nw; w++) result[w] = states[LmsRows.Lanes * w + lane];
                    active &= ~(1u << lane);
                    source.Done(tag[lane], result[..nw]);
                }
            }
        }
        finally
        {
            memory.Clear();
        }
    }

    /// <summary>
    /// Loads a chain into a lane; returns false (with the input words in <paramref name="result"/>) if it has no steps.
    /// The words of I and q are only rewritten when the lane held another key or leaf.
    /// </summary>
    private static bool Start(int lane, in LmsChainJob job, Span<uint> blocks, Span<uint> chainIndex, Span<uint> step, Span<int> remaining, Span<int> tag, Span<uint> result, Span<ulong> header, int nw)
    {
        ReadOnlySpan<byte> identifier = job.Identifier, input = job.Input;
        if (identifier.Length < LmsLayout.IdentifierLength || input.Length < 4 * nw) throw new ArgumentException("A chain job is too short.");
        ref byte id = ref MemoryMarshal.GetReference(identifier), source = ref MemoryMarshal.GetReference(input);
        ref uint b = ref MemoryMarshal.GetReference(blocks);
        ulong id0 = Unsafe.ReadUnaligned<ulong>(ref id), id1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref id, 8));
        ref ulong h = ref header[3 * lane];
        if (h != id0 || Unsafe.Add(ref h, 1) != id1 || Unsafe.Add(ref h, 2) != job.Leaf + 1)
        {
            h = id0; Unsafe.Add(ref h, 1) = id1; Unsafe.Add(ref h, 2) = job.Leaf + 1;
            for (int w = 0; w < 4; w++) Unsafe.Add(ref b, LmsRows.Lanes * w + lane) = LmsRows.ReadBe(ref id, 4 * w);
            Unsafe.Add(ref b, LmsRows.Lanes * 4 + lane) = job.Leaf;
        }
        uint i = (uint)job.Chain << 16, j = (byte)job.From;
        chainIndex[lane] = i;
        step[lane] = j;
        uint previous = LmsRows.ReadBe(ref source, 0);
        Unsafe.Add(ref b, LmsRows.Lanes * 5 + lane) = i | j << 8 | previous >> 24;
        for (int w = 1; w < nw; w++)
        {
            uint current = LmsRows.ReadBe(ref source, 4 * w);
            Unsafe.Add(ref b, LmsRows.Lanes * (5 + w) + lane) = previous << 8 | current >> 24;
            previous = current;
        }
        Unsafe.Add(ref b, LmsRows.Lanes * (5 + nw) + lane) = previous << 8 | 0x80;
        int steps = job.To - job.From;
        remaining[lane] = steps > 0 ? steps : -1;
        tag[lane] = job.Tag;
        if (steps > 0) return true;
        for (int w = 0; w < nw; w++) result[w] = LmsRows.ReadBe(ref source, 4 * w);
        return false;
    }
}
