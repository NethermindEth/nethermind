// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Lms;

/// <summary>One LMS signature to verify, parsed from the public key and the signature buffers.</summary>
internal struct LmsVerifyJob
{
    internal LmsParameters Lms;
    internal LmotsParameters Ots;
    /// <summary>The leaf number q.</summary>
    internal uint Q;
    /// <summary>Where the LMS signature starts in the signature buffer.</summary>
    internal int SignatureOffset;
    /// <summary>Where the public key of this level starts: in the signature buffer or in the key buffer.</summary>
    internal int PublicKeyOffset;
    internal bool PublicKeyInSignature;
    /// <summary>The message: the next level's public key in the signature, or the caller's message.</summary>
    internal int MessageOffset, MessageLength;
    internal bool MessageInSignature;
    /// <summary>Where the digits of this job start in the digit buffer.</summary>
    internal int DigitsOffset;
    /// <summary>Where the message of the one-time public key hash starts in the shared buffer.</summary>
    internal int BufferOffset;

    internal readonly int PathOffset => SignatureOffset + 8 + Ots.N + Ots.P * Ots.N + 4;
}

/// <summary>Verification of LMS signatures and of the chain of LMS signatures of an HSS signature.</summary>
internal static class LmsVerification
{
    private const int MaxLevels = 8;

    [InlineArray(MaxLevels)]
    private struct Jobs8 { private LmsVerifyJob _element; }

    /// <summary>Reads the parameter types at the start of an LMS public key; false if they are unknown or inconsistent.</summary>
    internal static bool TryReadPublicKey(ReadOnlySpan<byte> key, out LmsParameters lms, out LmotsParameters ots)
    {
        lms = null!; ots = null!;
        if (key.Length < 8) return false;
        if (!LmsParameters.TryGet(BinaryPrimitives.ReadUInt32BigEndian(key), out LmsParameters? l)) return false;
        if (!LmotsParameters.TryGet(BinaryPrimitives.ReadUInt32BigEndian(key[4..]), out LmotsParameters? o)) return false;
        if (l.M != o.N) return false;
        lms = l; ots = o;
        return true;
    }

    /// <summary>
    /// Verifies <paramref name="levels"/> LMS signatures that start at <paramref name="signatureStart"/> in
    /// <paramref name="signature"/> (one for LMS, an HSS signature without its header otherwise) against the LMS public key.
    /// </summary>
    [SkipLocalsInit]
    internal static bool Verify(ReadOnlySpan<byte> publicKey, int levels, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, int signatureStart)
    {
        if (levels < 1 || levels > MaxLevels) return false;
        Jobs8 storage = default;
        Span<LmsVerifyJob> jobs = ((Span<LmsVerifyJob>)storage)[..levels];
        int offset = signatureStart, digitsTotal = 0, bufferTotal = 0;
        int keyOffset = 0;
        bool keyInSignature = false;
        for (int level = 0; level < levels; level++)
        {
            ReadOnlySpan<byte> pub = keyInSignature ? signature[keyOffset..] : publicKey[keyOffset..];
            if (!TryReadPublicKey(pub, out LmsParameters? lms, out LmotsParameters? ots)) return false;
            int pubLength = lms.PublicKeyLength;
            if (pub.Length < pubLength || (!keyInSignature && pub.Length != pubLength)) return false;
            int n = ots.N;
            int length = 4 + ots.SignatureLength + 4 + lms.Height * n;
            if (offset > signature.Length || signature.Length - offset < length) return false;
            ReadOnlySpan<byte> s = signature.Slice(offset, length);
            uint q = BinaryPrimitives.ReadUInt32BigEndian(s);
            if (q >= 1u << lms.Height) return false;
            if (BinaryPrimitives.ReadUInt32BigEndian(s[4..]) != ots.TypeCode) return false;
            if (BinaryPrimitives.ReadUInt32BigEndian(s[(8 + n + ots.P * n)..]) != lms.TypeCode) return false;
            ref LmsVerifyJob job = ref jobs[level];
            job.Lms = lms; job.Ots = ots; job.Q = q;
            job.SignatureOffset = offset;
            job.PublicKeyOffset = keyOffset; job.PublicKeyInSignature = keyInSignature;
            job.DigitsOffset = digitsTotal; digitsTotal += ots.P;
            job.BufferOffset = bufferTotal; bufferTotal += 22 + ots.P * n;
            offset += length;
            if (level < levels - 1)
            {
                // The next public key follows the signature; its length depends on its own types.
                if (signature.Length - offset < 8 || !TryReadPublicKey(signature[offset..], out LmsParameters? next, out _)) return false;
                job.MessageInSignature = true;
                job.MessageOffset = offset;
                job.MessageLength = next.PublicKeyLength;
                keyOffset = offset; keyInSignature = true;
                offset += job.MessageLength;
            }
            else
            {
                job.MessageInSignature = false;
                job.MessageOffset = 0;
                job.MessageLength = message.Length;
            }
        }
        if (offset != signature.Length) return false;

        byte[] rented = ArrayPool<byte>.Shared.Rent(bufferTotal);
        try
        {
            Span<byte> buffer = rented.AsSpan(0, bufferTotal);
            Span<byte> digits = stackalloc byte[digitsTotal];
            Span<byte> hash = stackalloc byte[32];
            Span<byte> prefix = stackalloc byte[22 + 32];
            for (int level = 0; level < levels; level++)
            {
                ref LmsVerifyJob job = ref jobs[level];
                int n = job.Ots.N;
                ReadOnlySpan<byte> pub = job.PublicKeyInSignature ? signature[job.PublicKeyOffset..] : publicKey[job.PublicKeyOffset..];
                ReadOnlySpan<byte> identifier = pub.Slice(8, LmsLayout.IdentifierLength);
                ReadOnlySpan<byte> msg = job.MessageInSignature ? signature.Slice(job.MessageOffset, job.MessageLength) : message;
                ReadOnlySpan<byte> s = signature[job.SignatureOffset..];
                // Q = H(I || u32str(q) || D_MESG || C || message)
                identifier.CopyTo(prefix);
                BinaryPrimitives.WriteUInt32BigEndian(prefix[16..], job.Q);
                BinaryPrimitives.WriteUInt16BigEndian(prefix[20..], LmsConstants.DMesg);
                s.Slice(8, n).CopyTo(prefix[22..]);
                LmsEngine.HashPrefixed(prefix[..(22 + n)], msg, hash[..n]);
                LmsEngine.Digits(job.Ots, hash[..n], digits[job.DigitsOffset..]);
                // The message of K_c: I || u32str(q) || D_PBLC || z[0] || ... || z[p-1]
                Span<byte> k = buffer.Slice(job.BufferOffset, 22 + job.Ots.P * n);
                identifier.CopyTo(k);
                BinaryPrimitives.WriteUInt32BigEndian(k[16..], job.Q);
                BinaryPrimitives.WriteUInt16BigEndian(k[20..], LmsConstants.DPblc);
            }

            // The longest chains first, so that the lanes run dry together. A run has one hash length; a mixed HSS needs two.
            Span<int> lengths = stackalloc int[digitsTotal], order = stackalloc int[digitsTotal];
            Span<byte> owner = stackalloc byte[digitsTotal];
            bool has24 = false, has32 = false;
            for (int level = 0; level < levels; level++)
            {
                ref LmsVerifyJob job = ref jobs[level];
                int last = (1 << job.Ots.W) - 1;
                for (int chain = 0; chain < job.Ots.P; chain++)
                {
                    lengths[job.DigitsOffset + chain] = last - digits[job.DigitsOffset + chain];
                    owner[job.DigitsOffset + chain] = (byte)level;
                }
                if (job.Ots.N == 24) has24 = true; else has32 = true;
            }
            LmsRows.OrderDescending(lengths, order);
            for (int n = 32; n >= 24; n -= 8)
            {
                if (n == 24 ? !has24 : !has32) continue;
                VerifyChains source = new() { Jobs = jobs, Signature = signature, PublicKey = publicKey, Digits = digits, Buffer = buffer, Order = order, Owner = owner, N = n };
                LmsChains.Run(ref source, n);
            }

            bool ok = true;
            Span<byte> root = stackalloc byte[32];
            for (int level = 0; level < levels; level++)
            {
                ref LmsVerifyJob job = ref jobs[level];
                int n = job.Ots.N;
                ReadOnlySpan<byte> pub = job.PublicKeyInSignature ? signature[job.PublicKeyOffset..] : publicKey[job.PublicKeyOffset..];
                RecomputeRoot(job, signature, pub.Slice(8, LmsLayout.IdentifierLength), buffer.Slice(job.BufferOffset, 22 + job.Ots.P * n), root[..n]);
                ok &= CryptographicOperations.FixedTimeEquals(root[..n], pub.Slice(8 + LmsLayout.IdentifierLength, n));
            }
            return ok;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>The chains of all jobs with hash length <see cref="N"/>, from a_i to the end of each chain.</summary>
    private ref struct VerifyChains : ILmsChainSource
    {
        internal required Span<LmsVerifyJob> Jobs;
        internal required ReadOnlySpan<byte> Signature;
        internal required ReadOnlySpan<byte> PublicKey;
        internal required ReadOnlySpan<byte> Digits;
        internal required Span<byte> Buffer;
        /// <summary>The digit positions (job digit offset plus chain), longest chain first.</summary>
        internal required ReadOnlySpan<int> Order;
        /// <summary>The job of each digit position.</summary>
        internal required ReadOnlySpan<byte> Owner;
        internal required int N;
        private int _next;

        public bool Next(out LmsChainJob job)
        {
            while (_next < Order.Length)
            {
                int position = Order[_next++];
                ref LmsVerifyJob j = ref Jobs[Owner[position]];
                int n = j.Ots.N;
                if (n != N) continue;
                int chain = position - j.DigitsOffset;
                ReadOnlySpan<byte> pub = j.PublicKeyInSignature ? Signature[j.PublicKeyOffset..] : PublicKey[j.PublicKeyOffset..];
                job = new LmsChainJob(pub.Slice(8, LmsLayout.IdentifierLength), n, j.Q, chain, Digits[position], (1 << j.Ots.W) - 1,
                    Signature.Slice(j.SignatureOffset + 8 + n + chain * n, n), position);
                return true;
            }
            job = default;
            return false;
        }

        public void Done(int tag, scoped ReadOnlySpan<uint> result)
        {
            ref LmsVerifyJob j = ref Jobs[Owner[tag]];
            ref byte target = ref MemoryMarshal.GetReference(Buffer.Slice(j.BufferOffset + 22 + (tag - j.DigitsOffset) * j.Ots.N, j.Ots.N));
            for (int w = 0; w < result.Length; w++) LmsRows.WriteBe(ref target, 4 * w, result[w]);
        }
    }

    /// <summary>K_c, the leaf hash and the Merkle path (RFC 8554 algorithm 6a, steps 2b to 2g): the root that the signature claims.</summary>
    [SkipLocalsInit]
    private static void RecomputeRoot(in LmsVerifyJob job, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> identifier, ReadOnlySpan<byte> publicKeyMessage, Span<byte> root)
    {
        int n = job.Ots.N, h = job.Lms.Height, nw = n / 4;
        Span<byte> k = stackalloc byte[32];
        Sha256.HashFrom(Sha256.InitialState, 0, publicKeyMessage, k[..n]);
        uint r = (1u << h) + job.Q;
        Span<uint> state = stackalloc uint[8];
        // The leaf: one block, I || u32str(r) || D_LEAF || K, then the padding.
        Span<byte> leaf = stackalloc byte[Sha256.BlockSize];
        leaf.Clear();
        identifier.CopyTo(leaf);
        BinaryPrimitives.WriteUInt32BigEndian(leaf[16..], r);
        BinaryPrimitives.WriteUInt16BigEndian(leaf[20..], LmsConstants.DLeaf);
        k[..n].CopyTo(leaf[22..]);
        leaf[22 + n] = 0x80;
        BinaryPrimitives.WriteUInt64BigEndian(leaf[56..], (ulong)(22 + n) * 8);
        Sha256.InitialState.CopyTo(state);
        Sha256.Compress(ref state[0], ref leaf[0], 1);
        // The path: two blocks per level, I || u32str(r) || D_INTR || left || right, then the padding.
        Span<byte> input = stackalloc byte[2 * Sha256.BlockSize];
        input.Clear();
        identifier.CopyTo(input);
        BinaryPrimitives.WriteUInt16BigEndian(input[20..], LmsConstants.DIntr);
        input[22 + 2 * n] = 0x80;
        BinaryPrimitives.WriteUInt64BigEndian(input[(2 * Sha256.BlockSize - 8)..], (ulong)(22 + 2 * n) * 8);
        ReadOnlySpan<byte> path = signature.Slice(job.PathOffset, h * n);
        for (int i = 0; i < h; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(input[16..], r >> 1);
            int mine = (r & 1) != 0 ? 22 + n : 22, theirs = (r & 1) != 0 ? 22 : 22 + n;
            for (int w = 0; w < nw; w++) BinaryPrimitives.WriteUInt32BigEndian(input[(mine + 4 * w)..], state[w]);
            path.Slice(i * n, n).CopyTo(input[theirs..]);
            Sha256.InitialState.CopyTo(state);
            Sha256.Compress(ref state[0], ref input[0], 2);
            r >>= 1;
        }
        for (int w = 0; w < nw; w++) BinaryPrimitives.WriteUInt32BigEndian(root[(4 * w)..], state[w]);
    }
}

/// <summary>Verification of LMS signatures (RFC 8554 section 5.4).</summary>
public static class LmsVerifier
{
    /// <summary>
    /// Verifies an LMS signature. Returns false for any wrong or malformed input: unknown parameter types, wrong
    /// lengths, a changed message or signature, another key.
    /// </summary>
    /// <param name="publicKey">The LMS public key: lms type, ots type, I, T[1].</param>
    /// <param name="message">The signed message.</param>
    /// <param name="signature">The LMS signature: q, the LM-OTS signature, lms type, the Merkle path.</param>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        LmsVerification.Verify(publicKey, 1, message, signature, 0);
}

/// <summary>Verification of HSS signatures (RFC 8554 section 6.3).</summary>
public static class HssVerifier
{
    /// <summary>
    /// Verifies an HSS signature. Returns false for any wrong or malformed input. The one-time signatures of all
    /// levels are checked together, their hash chains sharing the sixteen lanes.
    /// </summary>
    /// <param name="publicKey">The HSS public key: the number of levels, then the LMS public key of the top tree.</param>
    /// <param name="message">The signed message.</param>
    /// <param name="signature">The HSS signature: Nspk, then the signed public keys, then the LMS signature of the message.</param>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length < 4 || signature.Length < 4) return false;
        uint levels = BinaryPrimitives.ReadUInt32BigEndian(publicKey);
        if (levels < 1 || levels > 8) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(signature) != levels - 1) return false;
        return LmsVerification.Verify(publicKey[4..], (int)levels, message, signature, 4);
    }
}
