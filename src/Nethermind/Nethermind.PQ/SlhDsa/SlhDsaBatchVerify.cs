// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.SlhDsa;

/// <summary>The keys of one group of signatures that are verified together.</summary>
[InlineArray(16)]
internal struct SlhDsaContexts16
{
    private SlhDsaContext _element;
}

/// <summary>
/// Verification of many signatures together (FIPS 205 Algorithm 20 for each): one group of signatures per call,
/// as many as the F batch has slots (sixteen for SHA2, eight for SHAKE), each with its own key. Every step that
/// a single verification does for one signature is done for the whole group at once, so that the slots are
/// filled with independent work: the FORS leaves and the levels of the FORS paths of all signatures, the WOTS+
/// chains of all signatures of a layer (with a refill scheduler, as the chains differ in length), T_l of all
/// signatures, and each level of the XMSS paths of all signatures. Slots take the PK.seed of the signature they
/// work for (<see cref="ISlhDsaBatch.SetSeed"/>). H_msg is computed one signature at a time.
/// </summary>
internal static class SlhDsaBatchVerify
{

    /// <summary>The number of signatures that one group holds.</summary>
    internal static int GroupSize(SlhDsaParameters p) => p.HashFamily == SlhDsaHashFamily.Shake ? 8 : 16;

    /// <summary>The bytes of scratch space that <see cref="VerifyGroup"/> needs: the T_l inputs of a whole group.</summary>
    internal static int ScratchBytes(SlhDsaParameters p) => 16 * (SlhDsaHash.TlPrefix(p) + Math.Max(p.K, p.Len) * p.N);

    /// <summary>The smallest group when the signatures are divided among threads.</summary>
    internal static int MinimumGroup = 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mask(int active) => active >= 32 ? uint.MaxValue : (1U << active) - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Seed<T>(ref T batch, Span<int> owner, int slot, int signature, ref readonly SlhDsaContext key)
        where T : struct, ISlhDsaBatch
    {
        if (owner[slot] == signature) return;
        batch.SetSeed(slot, in key);
        owner[slot] = signature;
    }

    /// <summary>
    /// Verifies <paramref name="count"/> signatures (at most <see cref="GroupSize"/>) of the messages
    /// <paramref name="header"/> ‖ <paramref name="context"/> ‖ message (pure interface; both empty for the internal
    /// one). Returns a mask with bit g set if signature g is valid.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static uint VerifyGroup<TF, TH>(SlhDsaParameters p, ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, int messageStride, int messageLength,
        ReadOnlySpan<byte> header, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signatures, int count, Span<byte> buffer)
        where TF : struct, ISlhDsaBatch
        where TH : struct, ISlhDsaBatch
    {
        int n = p.N, a = p.A, k = p.K, hp = p.HPrime, len = p.Len, last = p.W - 1, sigSize = p.SignatureSize, pkSize = 2 * n;
        int prefix = SlhDsaHash.TlPrefix(p), forsSkip = (a + 1) * n, htOffset = n * (1 + k * (a + 1));
        SlhDsaContexts16 keys = default;
        Span<ulong> trees = stackalloc ulong[16];
        Span<uint> leaves = stackalloc uint[16];
        Span<uint> targets = stackalloc uint[16 * k];
        Span<byte> roots = stackalloc byte[16 * 32];
        Span<byte> digest = stackalloc byte[64];

        for (int g = 0; g < count; g++)
        {
            keys[g].Init(p, publicKeys.Slice(g * pkSize, pkSize), 2 * n);
            ReadOnlySpan<byte> r = signatures.Slice(g * sigSize, n);
            SlhDsaHash.HMsg(p, r, keys[g].PkSeed, keys[g].PkRoot, new SlhDsaMessage(header, context, messages.Slice(g * messageStride, messageLength)), digest);
            SlhDsaCore.ParseDigest(p, digest, targets.Slice(g * k, k), out trees[g], out leaves[g]);
        }

        TF f = default;
        f.Init(in keys[0], false);
        TH h = default;
        h.Init(in keys[0], true);
        int fw = f.Width, hw = h.Width;
        Span<int> fOwner = stackalloc int[16];
        Span<int> hOwner = stackalloc int[16];
        fOwner.Clear();
        hOwner.Clear();

        // FORS (Algorithm 17): the k trees of all signatures are jobs, a run of F takes the leaves of as many jobs
        // as it has slots, then runs of H take those jobs up their paths, level by level, in the same slots.
        int forsStride = prefix + k * n, jobs = count * k;
        Span<int> nodeAt = stackalloc int[16];
        Span<int> authAt = stackalloc int[16];
        Span<int> keyOf = stackalloc int[16];
        Span<uint> targetOf = stackalloc uint[16];
        int jg = 0, ji = 0;
        for (int j0 = 0; j0 < jobs; j0 += fw)
        {
            int active = Math.Min(fw, jobs - j0);
            for (int s = 0; s < active; s++)
            {
                keyOf[s] = jg;
                targetOf[s] = targets[jg * k + ji];
                nodeAt[s] = jg * forsStride + prefix + ji * n;
                authAt[s] = jg * sigSize + n + ji * forsSkip;
                Seed(ref f, fOwner, s, jg, in keys[jg]);
                f.SetAddress(s, 0, trees[jg], SlhDsaAddressType.ForsTree, leaves[jg], 0, targetOf[s]);
                f.SetInput(s, signatures.Slice(authAt[s], n));
                if (++ji == k)
                {
                    ji = 0;
                    jg++;
                }
            }
            f.Run(Mask(active));
            for (int s = 0; s < active; s++) f.GetOutput(s, buffer.Slice(nodeAt[s], n));
            for (int h0 = 0; h0 < active; h0 += hw)
            {
                int hActive = Math.Min(hw, active - h0);
                for (int s = 0; s < hActive; s++)
                {
                    int e = h0 + s, g = keyOf[e];
                    Seed(ref h, hOwner, s, g, in keys[g]);
                    h.SetAddress(s, 0, trees[g], SlhDsaAddressType.ForsTree, leaves[g], 1, targetOf[e] >> 1);
                }
                for (int z = 1; z <= a; z++)
                {
                    for (int s = 0; s < hActive; s++)
                    {
                        int e = h0 + s;
                        uint target = targetOf[e];
                        if (z > 1) h.SetChain(s, (uint)z, target >> z);
                        ReadOnlySpan<byte> node = buffer.Slice(nodeAt[e], n), auth = signatures.Slice(authAt[e] + z * n, n);
                        if ((target >> (z - 1) & 1) == 0) h.SetInput(s, node, auth);
                        else h.SetInput(s, auth, node);
                    }
                    h.Run(Mask(hActive));
                    for (int s = 0; s < hActive; s++) h.GetOutput(s, buffer.Slice(nodeAt[h0 + s], n));
                }
            }
        }
        for (int g = 0; g < count; g++)
            SlhDsaHash.WriteTlPrefix(in keys[g], buffer[(g * forsStride)..], 0, trees[g], SlhDsaAddressType.ForsRoots, leaves[g]);
        TlKeys(p, keys, count, buffer, forsStride, roots);

        // Hypertree (Algorithms 11 and 13), one layer of all signatures at a time.
        int wotsStride = prefix + len * n;
        Span<int> digits = stackalloc int[16 * len];
        Span<int> order = stackalloc int[16 * len];
        Span<int> start = stackalloc int[17];
        Span<int> queueNext = stackalloc int[16];
        Span<int> queueEnd = stackalloc int[16];
        Span<int> work = stackalloc int[16];
        Span<int> slotJob = stackalloc int[16];
        Span<int> slotLeft = stackalloc int[16];
        slotLeft.Clear();
        Span<int> fAddress = stackalloc int[16];
        fAddress.Fill(-1);
        ulong leafMask = (1UL << hp) - 1;
        for (int layer = 0; layer < p.D; layer++)
        {
            int layerOffset = htOffset + layer * (len + hp) * n;
            for (int g = 0; g < count; g++) SlhDsaCore.WotsDigits(p, roots.Slice(g * n, n), digits.Slice(g * len, len));

            // WOTS+ public keys (Algorithm 8). Each signature has a queue of its chains, longest first; chains that
            // are already complete are copied. Slot s works on the chains of signature s, so that its PK.seed and
            // most of its address stay; a slot whose queue is empty takes the next chain of the queue with the most
            // work left. A slot whose chain ends takes another one at once.
            for (int g = 0; g < count; g++)
            {
                ReadOnlySpan<int> dg = digits.Slice(g * len, len);
                start.Clear();
                for (int i = 0; i < len; i++) start[dg[i] + 1]++;
                for (int d = 1; d <= last; d++) start[d] += start[d - 1];
                int total = 0, pending = 0;
                for (int i = 0; i < len; i++)
                {
                    int d = dg[i];
                    if (d == last) signatures.Slice(g * sigSize + layerOffset + i * n, n).CopyTo(buffer.Slice(g * wotsStride + prefix + i * n, n));
                    else
                    {
                        order[g * len + start[d]++] = i;
                        pending++;
                        total += last - d;
                    }
                }
                queueNext[g] = g * len;
                queueEnd[g] = g * len + pending;
                work[g] = total;
            }
            uint busy = 0, all = Mask(fw);
            while (true)
            {
                for (uint free = all & ~busy; free != 0; free &= free - 1)
                {
                    int s = BitOperations.TrailingZeroCount(free);
                    int g = s < count && queueNext[s] < queueEnd[s] ? s : -1;
                    if (g < 0)
                    {
                        int most = 0;
                        for (int q = 0; q < count; q++)
                        {
                            if (work[q] <= most) continue;
                            most = work[q];
                            g = q;
                        }
                        if (g < 0) break;
                    }
                    int i = order[queueNext[g]++], digit = digits[g * len + i];
                    work[g] -= last - digit;
                    Seed(ref f, fOwner, s, g, in keys[g]);
                    // Within one layer and signature only the chain and hash addresses change.
                    if (fAddress[s] == layer * 16 + g) f.SetChain(s, (uint)i, (uint)digit);
                    else
                    {
                        f.SetAddress(s, (uint)layer, trees[g], SlhDsaAddressType.WotsHash, leaves[g], (uint)i, (uint)digit);
                        fAddress[s] = layer * 16 + g;
                    }
                    f.SetInput(s, signatures.Slice(g * sigSize + layerOffset + i * n, n));
                    slotJob[s] = g * len + i;
                    slotLeft[s] = last - digit;
                    busy |= 1U << s;
                }
                if (busy == 0) break;
                f.Run(busy);
                // Every slot goes on with its output and the next hash address; slots whose chain has ended are
                // given new input above.
                f.ChainAll();
                f.NextHashAll();
                // All counters at once (free slots count down from zero and are never taken for finished).
                uint finished;
                if (Vector512.IsHardwareAccelerated)
                {
                    Vector512<int> left = Vector512.LoadUnsafe(ref slotLeft[0]) - Vector512<int>.One;
                    left.StoreUnsafe(ref slotLeft[0]);
                    finished = (uint)Vector512.Equals(left, Vector512<int>.Zero).ExtractMostSignificantBits() & busy;
                }
                else if (Vector256.IsHardwareAccelerated)
                {
                    Vector256<int> low = Vector256.LoadUnsafe(ref slotLeft[0]) - Vector256<int>.One;
                    Vector256<int> high = Vector256.LoadUnsafe(ref slotLeft[0], 8) - Vector256<int>.One;
                    low.StoreUnsafe(ref slotLeft[0]);
                    high.StoreUnsafe(ref slotLeft[0], 8);
                    finished = (Vector256.Equals(low, Vector256<int>.Zero).ExtractMostSignificantBits()
                        | Vector256.Equals(high, Vector256<int>.Zero).ExtractMostSignificantBits() << 8) & busy;
                }
                else
                {
                    finished = 0;
                    for (uint bits = busy; bits != 0; bits &= bits - 1)
                    {
                        int s = BitOperations.TrailingZeroCount(bits);
                        if (--slotLeft[s] == 0) finished |= 1U << s;
                    }
                }
                for (uint bits = finished; bits != 0; bits &= bits - 1)
                {
                    int s = BitOperations.TrailingZeroCount(bits);
                    int j = slotJob[s], g = j / len, i = j - g * len;
                    f.GetOutput(s, buffer.Slice(g * wotsStride + prefix + i * n, n));
                }
                busy &= ~finished;
            }
            for (int g = 0; g < count; g++)
                SlhDsaHash.WriteTlPrefix(in keys[g], buffer[(g * wotsStride)..], (uint)layer, trees[g], SlhDsaAddressType.WotsPk, leaves[g]);
            TlKeys(p, keys, count, buffer, wotsStride, roots);

            // The XMSS paths, one level of all signatures per run.
            for (int z = 1; z <= hp; z++)
            {
                for (int g0 = 0; g0 < count; g0 += hw)
                {
                    int active = Math.Min(hw, count - g0);
                    for (int s = 0; s < active; s++)
                    {
                        int g = g0 + s;
                        uint leaf = leaves[g];
                        ReadOnlySpan<byte> node = roots.Slice(g * n, n);
                        ReadOnlySpan<byte> auth = signatures.Slice(g * sigSize + layerOffset + (len + z - 1) * n, n);
                        if (z == 1 || hw < count)
                        {
                            Seed(ref h, hOwner, s, g, in keys[g]);
                            h.SetAddress(s, (uint)layer, trees[g], SlhDsaAddressType.Tree, 0, (uint)z, leaf >> z);
                        }
                        else h.SetChain(s, (uint)z, leaf >> z);
                        if ((leaf >> (z - 1) & 1) == 0) h.SetInput(s, node, auth);
                        else h.SetInput(s, auth, node);
                    }
                    h.Run(Mask(active));
                    for (int s = 0; s < active; s++) h.GetOutput(s, roots.Slice((g0 + s) * n, n));
                }
            }
            for (int g = 0; g < count; g++)
            {
                leaves[g] = (uint)(trees[g] & leafMask);
                trees[g] >>= hp;
            }
        }

        uint valid = 0;
        for (int g = 0; g < count; g++)
            if (roots.Slice(g * n, n).SequenceEqual(keys[g].PkRoot)) valid |= 1U << g;
        return valid;
    }

    /// <summary>
    /// T_l of <paramref name="count"/> inputs of <paramref name="inputLength"/> bytes each (prefix included), one
    /// after another in <paramref name="inputs"/>, input g with the PK.seed of key g. The buffers have room for
    /// sixteen inputs and outputs; the unused ones are hashed and dropped.
    /// </summary>
    private static void TlKeys(SlhDsaParameters p, ReadOnlySpan<SlhDsaContext> keys, int count, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs)
    {
        int n = p.N, width = p.HashFamily == SlhDsaHashFamily.Sha2 && !p.UsesSha512 ? 16 : 8;
        for (int g0 = 0; g0 < count; g0 += width)
        {
            int take = Math.Min(width, count - g0);
            ReadOnlySpan<byte> part = inputs[(g0 * inputLength)..];
            Span<byte> results = outputs[(g0 * n)..];
            if (take == 1) SlhDsaHash.TlSingle(in keys[g0], part[..inputLength], results);
            else if (p.HashFamily == SlhDsaHashFamily.Shake) Keccak.HashX8(Keccak.Rate256, Keccak.ShakeSuffix, part, inputLength, results, n);
            else if (p.UsesSha512) Sha512Keys(keys[g0..], take, part, inputLength, results, n);
            else Sha256Keys(keys[g0..], take, part, inputLength, results, n);
        }
    }

    /// <summary>SHA-256 of sixteen inputs, each after the padded PK.seed block of its own key (states per lane).</summary>
    [SkipLocalsInit]
    private static void Sha256Keys(ReadOnlySpan<SlhDsaContext> keys, int count, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int n)
    {
        Span<uint> states = stackalloc uint[8 * 16];
        for (int k = 0; k < 16; k++)
        {
            ref readonly SlhDsaContext key = ref keys[Math.Min(k, count - 1)];
            for (int i = 0; i < 8; i++) states[16 * i + k] = key.Seeded256[i];
        }
        int whole = inputLength / 64, rest = inputLength - 64 * whole;
        ref byte data = ref MemoryMarshal.GetReference(inputs);
        for (int b = 0; b < whole; b++) Sha256.CompressX16(ref states[0], ref Unsafe.Add(ref data, 64 * b), inputLength);
        int tailBlocks = rest + 9 <= 64 ? 1 : 2;
        Span<byte> tail = stackalloc byte[16 * 128];
        tail.Clear();
        ulong bits = (ulong)(64 + inputLength) * 8;
        for (int k = 0; k < 16; k++)
        {
            Span<byte> t = tail.Slice(128 * k, 128);
            if (k < count) inputs.Slice(k * inputLength + 64 * whole, rest).CopyTo(t);
            t[rest] = 0x80;
            BinaryPrimitives.WriteUInt64BigEndian(t[(64 * tailBlocks - 8)..], bits);
        }
        for (int b = 0; b < tailBlocks; b++) Sha256.CompressX16(ref states[0], ref tail[64 * b], 128);
        for (int k = 0; k < count; k++)
            for (int j = 0; j < n / 4; j++) BinaryPrimitives.WriteUInt32BigEndian(outputs[(k * n + 4 * j)..], states[16 * j + k]);
    }

    /// <summary>SHA-512 of eight inputs, each after the padded PK.seed block of its own key (states per lane).</summary>
    [SkipLocalsInit]
    private static void Sha512Keys(ReadOnlySpan<SlhDsaContext> keys, int count, ReadOnlySpan<byte> inputs, int inputLength, Span<byte> outputs, int n)
    {
        Span<ulong> states = stackalloc ulong[8 * 8];
        for (int k = 0; k < 8; k++)
        {
            ref readonly SlhDsaContext key = ref keys[Math.Min(k, count - 1)];
            for (int i = 0; i < 8; i++) states[8 * i + k] = key.Seeded512[i];
        }
        int whole = inputLength / 128, rest = inputLength - 128 * whole;
        ref byte data = ref MemoryMarshal.GetReference(inputs);
        for (int b = 0; b < whole; b++) Sha512.CompressX8(ref states[0], ref Unsafe.Add(ref data, 128 * b), inputLength);
        int tailBlocks = rest + 17 <= 128 ? 1 : 2;
        Span<byte> tail = stackalloc byte[8 * 256];
        tail.Clear();
        ulong bits = (ulong)(128 + inputLength) * 8;
        for (int k = 0; k < 8; k++)
        {
            Span<byte> t = tail.Slice(256 * k, 256);
            if (k < count) inputs.Slice(k * inputLength + 128 * whole, rest).CopyTo(t);
            t[rest] = 0x80;
            BinaryPrimitives.WriteUInt64BigEndian(t[(128 * tailBlocks - 8)..], bits);
        }
        for (int b = 0; b < tailBlocks; b++) Sha512.CompressX8(ref states[0], ref tail[128 * b], 256);
        for (int k = 0; k < count; k++)
            for (int j = 0; j < n / 8; j++) BinaryPrimitives.WriteUInt64BigEndian(outputs[(k * n + 8 * j)..], states[8 * j + k]);
    }

    /// <summary>Verifies all groups, on one thread or divided among several; writes one result per signature.</summary>
    internal static unsafe void Run<TF, TH>(SlhDsaParameters p, ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, int messageStride, int messageLength,
        ReadOnlySpan<byte> header, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signatures, Span<bool> results, int threads)
        where TF : struct, ISlhDsaBatch
        where TH : struct, ISlhDsaBatch
    {
        int count = results.Length, size = GroupSize(p);
        // With more threads than full groups, smaller groups keep all threads busy: the WOTS+ chains, most of the
        // work, still fill the slots (a slot without chains of its own signature takes those of another).
        if (threads > 1) size = Math.Clamp((count + threads - 1) / threads, Math.Min(size, MinimumGroup), size);
        int groups = (count + size - 1) / size;
        int pkSize = p.PublicKeySize, sigSize = p.SignatureSize, scratchBytes = ScratchBytes(p);
        if (threads <= 1 || groups == 1)
        {
            byte[] scratch = ArrayPool<byte>.Shared.Rent(scratchBytes);
            try
            {
                for (int group = 0; group < groups; group++)
                {
                    int first = group * size, take = Math.Min(size, count - first);
                    uint valid = VerifyGroup<TF, TH>(p, publicKeys[(first * pkSize)..], messages[(first * messageStride)..], messageStride, messageLength,
                        header, context, signatures[(first * sigSize)..], take, scratch.AsSpan(0, scratchBytes));
                    for (int g = 0; g < take; g++) results[first + g] = (valid >> g & 1) != 0;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
            return;
        }
        fixed (byte* keys = publicKeys, texts = messages, head = header, ctx = context, all = signatures)
        fixed (bool* answers = results)
        {
            nint k0 = (nint)keys, t0 = (nint)texts, h0 = (nint)head, c0 = (nint)ctx, s0 = (nint)all, r0 = (nint)answers;
            int keyBytes = publicKeys.Length, textBytes = messages.Length, headBytes = header.Length, ctxBytes = context.Length, signatureBytes = signatures.Length;
            Parallel.For(0, groups, new ParallelOptions { MaxDegreeOfParallelism = threads },
                () => ArrayPool<byte>.Shared.Rent(scratchBytes),
                (group, _, scratch) =>
                {
                    int first = group * size, take = Math.Min(size, count - first);
                    uint valid = VerifyGroup<TF, TH>(p,
                        new ReadOnlySpan<byte>((byte*)k0, keyBytes)[(first * pkSize)..],
                        new ReadOnlySpan<byte>((byte*)t0, textBytes)[(first * messageStride)..], messageStride, messageLength,
                        new ReadOnlySpan<byte>((byte*)h0, headBytes), new ReadOnlySpan<byte>((byte*)c0, ctxBytes),
                        new ReadOnlySpan<byte>((byte*)s0, signatureBytes)[(first * sigSize)..], take, scratch.AsSpan(0, scratchBytes));
                    for (int g = 0; g < take; g++) ((bool*)r0)[first + g] = (valid >> g & 1) != 0;
                    return scratch;
                },
                scratch => ArrayPool<byte>.Shared.Return(scratch));
        }
    }
}
