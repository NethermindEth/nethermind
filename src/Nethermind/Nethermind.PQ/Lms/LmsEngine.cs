// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Lms;

/// <summary>The domain separation constants of RFC 8554.</summary>
internal static class LmsConstants
{
    internal const ushort DPblc = 0x8080;
    internal const ushort DMesg = 0x8181;
    internal const ushort DLeaf = 0x8282;
    internal const ushort DIntr = 0x8383;
    /// <summary>The "i" value that derives the randomiser C (RFC 8554 test case 2, hash-sigs).</summary>
    internal const ushort DerivC = 0xFFFD;
    /// <summary>The "i" value that derives the seed of a child tree.</summary>
    internal const ushort DerivChildSeed = 0xFFFE;
    /// <summary>The "i" value that derives the identifier of a child tree.</summary>
    internal const ushort DerivChildId = 0xFFFF;
}

/// <summary>The secret and public values that define one LMS tree.</summary>
internal readonly struct LmsKeyMaterial
{
    internal LmsKeyMaterial(LmsParameters lms, LmotsParameters ots, byte[] identifier, byte[] seed)
    {
        Lms = lms; Ots = ots; Identifier = identifier; Seed = seed;
    }

    internal readonly LmsParameters Lms;
    internal readonly LmotsParameters Ots;
    internal readonly byte[] Identifier;
    internal readonly byte[] Seed;

    internal int N => Ots.N;
}

/// <summary>The batched computations of LMS and LM-OTS on sixteen SHA-256 states at once.</summary>
internal static class LmsEngine
{
    private const int Width = Sha256.Width;

    /// <summary>The number of padded bytes of the message that is hashed to the one-time public key.</summary>
    internal static int PublicKeyMessageStride(LmotsParameters ots)
    {
        int length = 22 + ots.P * ots.N;
        return (length + 9 + 63) / 64 * 64;
    }

    /// <summary>Digest of a message with a short prefix, streamed through the compression function.</summary>
    [SkipLocalsInit]
    internal static void HashPrefixed(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> message, Span<byte> digest)
    {
        Span<uint> state = stackalloc uint[Sha256.StateWords];
        Sha256.InitialState.CopyTo(state);
        Span<byte> block = stackalloc byte[2 * Sha256.BlockSize];
        block.Clear();
        prefix.CopyTo(block);
        int take = Math.Min(Sha256.BlockSize - prefix.Length, message.Length);
        message[..take].CopyTo(block[prefix.Length..]);
        ReadOnlySpan<byte> rest;
        int tail;
        if (prefix.Length + take == Sha256.BlockSize)
        {
            Sha256.Compress(ref state[0], ref block[0], 1);
            rest = message[take..];
            int whole = rest.Length / Sha256.BlockSize;
            if (whole > 0) Sha256.Compress(ref state[0], ref MemoryMarshal.GetReference(rest), whole);
            rest = rest[(whole * Sha256.BlockSize)..];
            block.Clear();
            rest.CopyTo(block);
            tail = rest.Length;
        }
        else
        {
            tail = prefix.Length + take;
        }
        block[tail] = 0x80;
        int blocks = tail + 9 <= Sha256.BlockSize ? 1 : 2;
        BinaryPrimitives.WriteUInt64BigEndian(block[(blocks * Sha256.BlockSize - 8)..], ((ulong)prefix.Length + (ulong)message.Length) * 8);
        Sha256.Compress(ref state[0], ref block[0], blocks);
        Span<byte> full = stackalloc byte[32];
        for (int i = 0; i < Sha256.StateWords; i++) BinaryPrimitives.WriteUInt32BigEndian(full[(4 * i)..], state[i]);
        full[..digest.Length].CopyTo(digest);
    }

    /// <summary>H(I || u32str(q) || u16str(i) || u8str(j) || data), cut to n bytes.</summary>
    [SkipLocalsInit]
    internal static void HashSmall(ReadOnlySpan<byte> identifier, uint q, ushort i, byte j, bool withJ, ReadOnlySpan<byte> data, Span<byte> digest)
    {
        Span<byte> input = stackalloc byte[16 + 4 + 2 + 1 + 32];
        identifier.CopyTo(input);
        BinaryPrimitives.WriteUInt32BigEndian(input[16..], q);
        BinaryPrimitives.WriteUInt16BigEndian(input[20..], i);
        int length = 22;
        if (withJ) input[length++] = j;
        data.CopyTo(input[length..]);
        length += data.Length;
        Sha256.HashFrom(Sha256.InitialState, 0, input[..length], digest);
    }

    /// <summary>The randomiser C of signature number q, derived as in the test vectors of RFC 8554.</summary>
    internal static void DeriveRandomiser(in LmsKeyMaterial key, uint q, Span<byte> c) =>
        HashSmall(key.Identifier, q, LmsConstants.DerivC, 0xFF, true, key.Seed, c[..key.N]);

    /// <summary>The seed and identifier of the child tree below leaf q of this tree (RFC 8554 appendix A, hash-sigs).</summary>
    internal static void DeriveChild(in LmsKeyMaterial key, uint q, int childN, Span<byte> childSeed, Span<byte> childIdentifier)
    {
        Span<byte> digest = stackalloc byte[32];
        HashSmall(key.Identifier, q, LmsConstants.DerivChildSeed, 0xFF, true, key.Seed, digest[..key.N]);
        digest[..childN].CopyTo(childSeed);
        HashSmall(key.Identifier, q, LmsConstants.DerivChildId, 0xFF, true, key.Seed, digest[..key.N]);
        digest[..LmsLayout.IdentifierLength].CopyTo(childIdentifier);
        CryptographicOperations.ZeroMemory(digest);
    }

    // ---- digits of the message hash with the checksum -------------------------------------------------------

    /// <summary>The p base-2^w digits of Q || Cksm(Q) (RFC 8554 algorithm 2 and coef).</summary>
    internal static void Digits(LmotsParameters ots, ReadOnlySpan<byte> q, Span<byte> digits)
    {
        int w = ots.W, mask = (1 << w) - 1, u = ots.Digits;
        int checksum = 0;
        for (int i = 0; i < u; i++)
        {
            int bit = i * w;
            int digit = (q[bit >> 3] >> (8 - w - (bit & 7))) & mask;
            digits[i] = (byte)digit;
            checksum += mask - digit;
        }
        checksum <<= ots.Ls;
        for (int i = u; i < ots.P; i++)
        {
            int bit = (i - u) * w;
            int b = bit >> 3 == 0 ? checksum >> 8 : checksum & 0xFF;
            digits[i] = (byte)((b >> (8 - w - (bit & 7))) & mask);
        }
    }

    // ---- chain sources -------------------------------------------------------------------------------------

    /// <summary>The chains of one signature, from the derived private elements to a_i steps, longest first.</summary>
    private ref struct SignChains : ILmsChainSource
    {
        internal ReadOnlySpan<byte> Seed, Identifier;
        internal uint Leaf;
        internal int P, N;
        internal ReadOnlySpan<byte> Digits;
        internal ReadOnlySpan<int> Order;
        internal Span<byte> Output;
        internal int Next_;

        public bool Next(out LmsChainJob job)
        {
            if (Next_ >= P) { job = default; return false; }
            int chain = Order[Next_++];
            job = new LmsChainJob(Identifier, N, Leaf, chain, -1, Digits[chain], Seed, chain);
            return true;
        }

        public void Done(int tag, scoped ReadOnlySpan<uint> result)
        {
            ref byte target = ref MemoryMarshal.GetReference(Output.Slice(tag * N, N));
            for (int w = 0; w < result.Length; w++) LmsRows.WriteBe(ref target, 4 * w, result[w]);
        }
    }

    // ---- hashing of sixteen messages -------------------------------------------------------------------------

    [SkipLocalsInit]
    private static void FillIv(Span<uint> states)
    {
        for (int w = 0; w < Sha256.StateWords; w++) states.Slice(w * Width, Width).Fill(Sha256.InitialState[w]);
    }

    /// <summary>Compresses <paramref name="blocks"/> blocks of each of sixteen padded messages that lie <paramref name="stride"/> apart.</summary>
    private static void HashMessages16(Span<uint> states, ref byte messages, int blocks, int stride)
    {
        FillIv(states);
        for (int b = 0; b < blocks; b++)
            Sha256.CompressX16(ref MemoryMarshal.GetReference(states), ref Unsafe.Add(ref messages, b * Sha256.BlockSize), stride);
    }

    private static void ReadDigest(ReadOnlySpan<uint> states, int lane, Span<byte> output)
    {
        for (int w = 0; w < output.Length / 4; w++) BinaryPrimitives.WriteUInt32BigEndian(output[(4 * w)..], states[Width * w + lane]);
    }

    /// <summary>The number of words that <see cref="ComputeLeafNodes"/> needs for the messages of the one-time public keys of sixteen leaves.</summary>
    internal static int PublicKeyMessageWords(LmotsParameters ots) => PublicKeyMessageStride(ots) / Sha256.BlockSize * (Width * Sha256.BlockWords);

    /// <summary>
    /// The leaf nodes T[2^h + q] of leaves <paramref name="firstLeaf"/> up to <paramref name="count"/> (at most sixteen):
    /// the sixteen leaves are the sixteen lanes, and each of the p chains runs in lockstep from the derivation of its
    /// private element to its end. The chain ends are shifted into the words of the message of the one-time public key
    /// (which starts 22 bytes in, two bytes into a word), that message is hashed, and then the leaf.
    /// </summary>
    /// <param name="messages">Room for <see cref="PublicKeyMessageWords"/> words.</param>
    [SkipLocalsInit]
    internal static void ComputeLeafNodes(in LmsKeyMaterial key, uint firstLeaf, int count, Span<uint> messages, Span<byte> output)
    {
        LmotsParameters ots = key.Ots;
        int n = key.N, nw = n / 4, p = ots.P, steps = (1 << ots.W) - 1;
        int length = 22 + p * n, blockCount = PublicKeyMessageStride(ots) / Sha256.BlockSize;
        Span<uint> message = messages[..(blockCount * 256)];
        message.Clear();
        Span<uint> memory = stackalloc uint[256 + 128 + 128 + 16 * 6];
        memory.Clear();
        Span<uint> blocks = memory[..256], states = memory.Slice(256, 128), initial = memory.Slice(384, 128);
        Span<uint> chainIndex = memory.Slice(512, 16), step = memory.Slice(528, 16);
        Span<uint> previous = memory.Slice(544, 16), constHigh = memory.Slice(560, 16), constLow = memory.Slice(576, 16), constLeaf = memory.Slice(592, 16);
        for (int w = 0; w < Sha256.StateWords; w++) initial.Slice(w * Width, Width).Fill(Sha256.InitialState[w]);
        constHigh.Fill(LmsConstants.DPblc);
        constLow.Fill(0x80000000u);
        constLeaf.Fill(LmsConstants.DLeaf);

        Span<uint> seed = stackalloc uint[8], identifier = stackalloc uint[4];
        for (int w = 0; w < nw; w++) seed[w] = BinaryPrimitives.ReadUInt32BigEndian(key.Seed.AsSpan(4 * w));
        for (int w = 0; w < 4; w++) identifier[w] = BinaryPrimitives.ReadUInt32BigEndian(key.Identifier.AsSpan(4 * w));
        // Words 0 to 4 of the chain blocks and of the message: I and q; word 15 of a chain block: the length.
        for (int w = 0; w < 4; w++)
        {
            blocks.Slice(w * Width, Width).Fill(identifier[w]);
            message.Slice(w * Width, Width).Fill(identifier[w]);
        }
        for (int l = 0; l < Width; l++)
        {
            uint q = firstLeaf + (uint)Math.Min(l, count - 1);
            blocks[4 * Width + l] = q;
            message[4 * Width + l] = q;
        }
        blocks.Slice(15 * Width, Width).Fill((uint)(23 + n) * 8);
        message.Slice((blockCount * 16 - 1) * Width, Width).Fill((uint)length * 8);
        constHigh.CopyTo(previous);

        try
        {
            for (int chain = 0; chain < p; chain++)
            {
                // The derivation step: I, q, i, 0xff, SEED.
                uint i = (uint)chain << 16;
                chainIndex.Fill(i);
                step.Fill(0xFF);
                blocks.Slice(5 * Width, Width).Fill(i | 0xFF00u | seed[0] >> 24);
                for (int w = 1; w < nw; w++) blocks.Slice((5 + w) * Width, Width).Fill(seed[w - 1] << 8 | seed[w] >> 24);
                blocks.Slice((5 + nw) * Width, Width).Fill(seed[nw - 1] << 8 | 0x80);
                for (int s = 0; ; s++)
                {
                    LmsRows.Copy128(ref states[0], ref initial[0]);
                    Sha256.CompressX16(ref states[0], ref blocks[0]);
                    if (s == steps) break;
                    LmsRows.NextBlocks(ref blocks[0], ref states[0], ref chainIndex[0], ref step[0], nw);
                }
                // Message word 5 + nw * chain + t holds the last two bytes of the word before it and the first two of this one.
                int first = 5 + nw * chain;
                LmsRows.Funnel(ref message[RowOf(first)], ref previous[0], ref states[0], 16);
                for (int t = 1; t < nw; t++)
                    LmsRows.Funnel(ref message[RowOf(first + t)], ref LmsRows.At(ref states[0], t - 1), ref LmsRows.At(ref states[0], t), 16);
                states.Slice((nw - 1) * Width, Width).CopyTo(previous);
            }
            LmsRows.Funnel(ref message[RowOf(5 + nw * p)], ref previous[0], ref constLow[0], 16);
        }
        finally
        {
            // The chain values before the last are secret; the ends are copied out (previous) or in the message.
            blocks.Clear();
            states.Clear();
        }
        // The hash of the message is K, the one-time public key.
        LmsRows.Copy128(ref states[0], ref initial[0]);
        for (int b = 0; b < blockCount; b++) Sha256.CompressX16(ref states[0], ref message[b * 256]);

        // Leaf: H(I || u32str(r) || D_LEAF || K) with r = 2^h + q, again two bytes into a word.
        for (int w = 0; w < 4; w++) blocks.Slice(w * Width, Width).Fill(identifier[w]);
        uint baseNode = (1u << key.Lms.Height) + firstLeaf;
        for (int l = 0; l < Width; l++) blocks[4 * Width + l] = baseNode + (uint)Math.Min(l, count - 1);
        LmsRows.Funnel(ref blocks[5 * Width], ref constLeaf[0], ref states[0], 16);
        for (int t = 1; t < nw; t++)
            LmsRows.Funnel(ref blocks[(5 + t) * Width], ref LmsRows.At(ref states[0], t - 1), ref LmsRows.At(ref states[0], t), 16);
        LmsRows.Funnel(ref blocks[(5 + nw) * Width], ref LmsRows.At(ref states[0], nw - 1), ref constLow[0], 16);
        blocks.Slice(15 * Width, Width).Fill((uint)(22 + n) * 8);
        LmsRows.Copy128(ref states[0], ref initial[0]);
        Sha256.CompressX16(ref states[0], ref blocks[0]);
        for (int l = 0; l < count; l++)
            for (int w = 0; w < nw; w++) BinaryPrimitives.WriteUInt32BigEndian(output.Slice(l * n + 4 * w), states[w * Width + l]);
        memory.Clear();
    }

    /// <summary>The element of word <paramref name="word"/> of a message of sixteen lanes laid out as blocks of sixteen rows.</summary>
    private static int RowOf(int word) => (word >> 4) * (Width * Sha256.BlockWords) + (word & 15) * Width;

    /// <summary>
    /// Hashes pairs of nodes of one level into the next: <paramref name="children"/> holds 2 * count nodes,
    /// <paramref name="parents"/> receives count nodes. The first parent has node number <paramref name="firstParent"/>.
    /// </summary>
    [SkipLocalsInit]
    internal static void ComputeParents(ReadOnlySpan<byte> identifier, int n, uint firstParent, int count, ReadOnlySpan<byte> children, Span<byte> parents)
    {
        const int Stride = 2 * Sha256.BlockSize;
        Span<uint> states = stackalloc uint[Width * Sha256.StateWords];
        Span<byte> messages = stackalloc byte[Width * Stride];
        messages.Clear();
        int length = 22 + 2 * n;
        for (int l = 0; l < Width; l++)
        {
            Span<byte> m = messages.Slice(l * Stride, Stride);
            identifier.CopyTo(m);
            BinaryPrimitives.WriteUInt16BigEndian(m[20..], LmsConstants.DIntr);
            m[length] = 0x80;
            BinaryPrimitives.WriteUInt64BigEndian(m[(Stride - 8)..], (ulong)length * 8);
        }
        for (int first = 0; first < count; first += Width)
        {
            int batch = Math.Min(Width, count - first);
            for (int l = 0; l < batch; l++)
            {
                Span<byte> m = messages.Slice(l * Stride, Stride);
                BinaryPrimitives.WriteUInt32BigEndian(m[16..], firstParent + (uint)(first + l));
                children.Slice(2 * (first + l) * n, 2 * n).CopyTo(m[22..]);
            }
            HashMessages16(states, ref MemoryMarshal.GetReference(messages), 2, Stride);
            for (int l = 0; l < batch; l++) ReadDigest(states, l, parents.Slice((first + l) * n, n));
        }
    }

    /// <summary>The number of bytes that <see cref="ComputeSubtree"/> needs: all levels 0 to k.</summary>
    internal static int SubtreeBytes(int n, int k) => ((2 << k) - 1) * n;

    /// <summary>The offset of level <paramref name="level"/> in a subtree of height <paramref name="k"/> (in nodes).</summary>
    internal static int LevelOffset(int k, int level) => (2 << k) - (2 << (k - level));

    /// <summary>
    /// Computes all nodes of the subtree of height k whose first leaf is <paramref name="firstLeaf"/> (a multiple of 2^k):
    /// level 0 (the leaves) first, up to level k (its root), laid out one level after the other in <paramref name="nodes"/>.
    /// </summary>
    internal static void ComputeSubtree(in LmsKeyMaterial key, uint firstLeaf, int k, Span<byte> nodes, Span<uint> messages)
    {
        int n = key.N, h = key.Lms.Height;
        int leaves = 1 << k;
        for (int g = 0; g < leaves; g += Width)
            ComputeLeafNodes(key, firstLeaf + (uint)g, Math.Min(Width, leaves - g), messages, nodes.Slice(g * n, Math.Min(Width, leaves - g) * n));
        for (int level = 0; level < k; level++)
        {
            int count = leaves >> (level + 1);
            uint firstParent = (1u << (h - level - 1)) + (firstLeaf >> (level + 1));
            ComputeParents(key.Identifier, n, firstParent, count,
                nodes.Slice(LevelOffset(k, level) * n, 2 * count * n), nodes.Slice(LevelOffset(k, level + 1) * n, count * n));
        }
    }

    // ---- one-time signatures ---------------------------------------------------------------------------------

    /// <summary>
    /// The LM-OTS signature (type code, C, y[0..p)) of one message with leaf q of the tree
    /// (RFC 8554 algorithm 3). The leaf is not marked as used here.
    /// </summary>
    [SkipLocalsInit]
    internal static void OtsSign(in LmsKeyMaterial key, uint q, ReadOnlySpan<byte> message, Span<byte> signature)
    {
        LmotsParameters ots = key.Ots;
        int n = key.N;
        BinaryPrimitives.WriteUInt32BigEndian(signature, ots.TypeCode);
        Span<byte> c = signature.Slice(4, n);
        DeriveRandomiser(key, q, c);
        Span<byte> prefix = stackalloc byte[22 + 32];
        key.Identifier.CopyTo(prefix);
        BinaryPrimitives.WriteUInt32BigEndian(prefix[16..], q);
        BinaryPrimitives.WriteUInt16BigEndian(prefix[20..], LmsConstants.DMesg);
        c.CopyTo(prefix[22..]);
        Span<byte> hash = stackalloc byte[32];
        HashPrefixed(prefix[..(22 + n)], message, hash[..n]);
        Span<byte> digits = stackalloc byte[ots.P];
        Digits(ots, hash[..n], digits);
        // The longest chains first, so that the lanes run dry together.
        Span<int> lengths = stackalloc int[ots.P], order = stackalloc int[ots.P];
        for (int i = 0; i < lengths.Length; i++) lengths[i] = digits[i] + 1;
        LmsRows.OrderDescending(lengths, order);
        SignChains source = new() { Seed = key.Seed, Identifier = key.Identifier, Leaf = q, P = ots.P, N = n, Digits = digits, Order = order, Output = signature[(4 + n)..] };
        LmsChains.Run(ref source, n);
    }
}
