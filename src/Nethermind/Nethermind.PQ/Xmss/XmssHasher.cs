// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Xmss;

/// <summary>
/// The hash functions of XMSS (RFC 8391 section 5.1, n = 32, padding length 32) for one key: the PRF and PRF_keygen
/// start with a block that depends only on the key (toByte(3, 32) || PUB_SEED, toByte(4, 32) || SK_SEED), so their
/// state after that block is kept (for the sixteen-wide hash: copied into all sixteen lanes, ready to be copied into
/// a state buffer) and every PRF is one compression and every PRF_keygen two.
/// </summary>
internal sealed class XmssHasher : IDisposable
{
    /// <summary>The state after the block toByte(3, 32) || PUB_SEED, as eight words.</summary>
    private readonly uint[] _prfState = new uint[8];
    /// <summary>The same in sixteen lanes (128 elements, word-major).</summary>
    private readonly uint[] _prfRows = new uint[128];
    /// <summary>The state after the block toByte(4, 32) || SK_SEED in sixteen lanes (secret).</summary>
    private readonly uint[] _keygenRows = new uint[128];
    private readonly uint[] _initialRows = new uint[128];
    private readonly uint[] _publicSeedWords = new uint[8];

    /// <summary>A hasher for verification: only the public seed is known.</summary>
    internal XmssHasher(ReadOnlySpan<byte> publicSeed) : this(default, publicSeed, false) { }

    internal XmssHasher(ReadOnlySpan<byte> skSeed, ReadOnlySpan<byte> publicSeed) : this(skSeed, publicSeed, true) { }

    private XmssHasher(ReadOnlySpan<byte> skSeed, ReadOnlySpan<byte> publicSeed, bool withSecret)
    {
        Span<byte> block = stackalloc byte[Sha256.BlockSize];
        block.Clear();
        publicSeed.CopyTo(block[32..]);
        block[31] = 3;
        Sha256.InitialState.CopyTo(_prfState);
        Sha256.Compress(ref _prfState[0], ref block[0], 1);
        for (int i = 0; i < 8; i++) _publicSeedWords[i] = BinaryPrimitives.ReadUInt32BigEndian(publicSeed[(4 * i)..]);
        for (int w = 0; w < 8; w++)
        {
            _prfRows.AsSpan(w * 16, 16).Fill(_prfState[w]);
            _initialRows.AsSpan(w * 16, 16).Fill(Sha256.InitialState[w]);
        }
        if (!withSecret) return;
        block.Clear();
        skSeed.CopyTo(block[32..]);
        block[31] = 4;
        Span<uint> state = stackalloc uint[8];
        Sha256.InitialState.CopyTo(state);
        Sha256.Compress(ref state[0], ref block[0], 1);
        for (int w = 0; w < 8; w++) _keygenRows.AsSpan(w * 16, 16).Fill(state[w]);
        CryptographicOperations.ZeroMemory(block);
        state.Clear();
    }

    public void Dispose() => Array.Clear(_keygenRows);

    internal ReadOnlySpan<uint> PrfState => _prfState;
    internal ReadOnlySpan<uint> PrfRows => _prfRows;
    internal ReadOnlySpan<uint> KeygenRows => _keygenRows;
    internal ReadOnlySpan<uint> InitialRows => _initialRows;
    internal ReadOnlySpan<uint> PublicSeedWords => _publicSeedWords;

    /// <summary>Converts a word to the byte order in which the byte-wise engine holds it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Be(uint value) => BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;

    // ---- single hashes -------------------------------------------------------------------------------------

    /// <summary>PRF(key, toByte(index, 32)) with a secret key (SK_PRF): the randomisation R of a signature.</summary>
    internal static void PrfIndex(ReadOnlySpan<byte> key, ulong index, Span<byte> output)
    {
        Span<byte> input = stackalloc byte[96];
        input.Clear();
        input[31] = 3;
        key.CopyTo(input[32..]);
        BinaryPrimitives.WriteUInt64BigEndian(input[88..], index);
        Sha256.HashFrom(Sha256.InitialState, 0, input, output);
        CryptographicOperations.ZeroMemory(input);
    }

    /// <summary>H_msg(r || root || toByte(index, 32), M) = SHA-256(toByte(2, 32) || r || root || toByte(index, 32) || M), streamed.</summary>
    [SkipLocalsInit]
    internal static void MessageHash(ReadOnlySpan<byte> r, ReadOnlySpan<byte> root, ulong index, ReadOnlySpan<byte> message, Span<byte> output)
    {
        Span<byte> head = stackalloc byte[128];
        head.Clear();
        head[31] = 2;
        r.CopyTo(head[32..]);
        root.CopyTo(head[64..]);
        BinaryPrimitives.WriteUInt64BigEndian(head[120..], index);
        Span<uint> state = stackalloc uint[8];
        Sha256.InitialState.CopyTo(state);
        Sha256.Compress(ref state[0], ref head[0], 2);
        int whole = message.Length / 64;
        if (whole > 0) Sha256.Compress(ref state[0], ref MemoryMarshal.GetReference(message), whole);
        ReadOnlySpan<byte> rest = message[(whole * 64)..];
        Span<byte> last = stackalloc byte[128];
        last.Clear();
        rest.CopyTo(last);
        last[rest.Length] = 0x80;
        int blocks = rest.Length + 9 <= 64 ? 1 : 2;
        BinaryPrimitives.WriteUInt64BigEndian(last[(blocks * 64 - 8)..], (128UL + (ulong)message.Length) * 8);
        Sha256.Compress(ref state[0], ref last[0], blocks);
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32BigEndian(output[(4 * i)..], state[i]);
    }

    internal static void ToWords(ReadOnlySpan<byte> bytes, Span<uint> words)
    {
        for (int i = 0; i < 8; i++) words[i] = BinaryPrimitives.ReadUInt32BigEndian(bytes[(4 * i)..]);
    }

    internal static void ToBytes(ReadOnlySpan<uint> words, Span<byte> bytes)
    {
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32BigEndian(bytes[(4 * i)..], words[i]);
    }
}

/// <summary>
/// The buffers of the sixteen-wide hashes of one thread, in the layout of <see cref="Sha256.CompressX16(ref uint, ref uint)"/>:
/// word-major, element 16 * word + lane, so that every step copies the words that the previous hash produced to where
/// the next one reads them. The constant words (padding, lengths, the key-and-mask words) are set once here. A value of
/// 32 bytes is 128 elements (eight rows); a block is 256 elements.
/// </summary>
internal ref struct XmssWork
{
    /// <summary>The number of elements of the memory that <see cref="XmssWork"/> needs.</summary>
    internal const int Size = 2304;

    private const uint PrfBits = 96 * 8, HashBits = 128 * 8;

    /// <summary>The second blocks of PRF with the key-and-mask words 0, 1 and 2: the address (rows 0 to 7), then the padding.</summary>
    internal Span<uint> P0, P1, P2;
    /// <summary>The first block of F and H (toByte(x, 32) || KEY, the key in rows 8 to 15 where the PRF output lands), the second block of F, the second block of H.</summary>
    internal Span<uint> B1, B2F, B2H;
    /// <summary>The third block of H and of PRF_keygen: only padding.</summary>
    internal Span<uint> B3;
    /// <summary>The two bitmasks, the working state (a chain value or a hash under way) and the initial state.</summary>
    internal Span<uint> M0, M1, S, Initial;

    internal XmssWork(Span<uint> memory, XmssHasher hasher)
    {
        memory = memory[..Size];
        memory.Clear();
        P0 = memory[..256]; P1 = memory.Slice(256, 256); P2 = memory.Slice(512, 256);
        B1 = memory.Slice(768, 256); B2F = memory.Slice(1024, 256); B2H = memory.Slice(1280, 256); B3 = memory.Slice(1536, 256);
        M0 = memory.Slice(1792, 128); M1 = memory.Slice(1920, 128); S = memory.Slice(2048, 128); Initial = memory.Slice(2176, 128);
        hasher.InitialRows.CopyTo(Initial);
        for (int i = 0; i < 3; i++)
        {
            ref uint p = ref (i == 0 ? ref P0[0] : ref i == 1 ? ref P1[0] : ref P2[0]);
            XmssRows.Broadcast(ref XmssRows.At(ref p, 7), (uint)i);
            XmssRows.Broadcast(ref XmssRows.At(ref p, 8), 0x80000000u);
            XmssRows.Broadcast(ref XmssRows.At(ref p, 15), PrfBits);
        }
        XmssRows.Broadcast(ref XmssRows.At(ref B2F[0], 8), 0x80000000u);
        XmssRows.Broadcast(ref XmssRows.At(ref B2F[0], 15), PrfBits);
        XmssRows.Broadcast(ref XmssRows.At(ref B3[0], 0), 0x80000000u);
        XmssRows.Broadcast(ref XmssRows.At(ref B3[0], 15), HashBits);
    }

    /// <summary>Sets rows 0 to 5 of the three PRF blocks: layer, tree address (two words), type, and the two words that follow (the others are the lanes' own).</summary>
    internal readonly void SetAddress(uint layer, ulong tree, uint type)
    {
        for (int i = 0; i < 3; i++)
        {
            Span<uint> p = i == 0 ? P0 : i == 1 ? P1 : P2;
            XmssRows.Broadcast(ref XmssRows.At(ref p[0], 0), layer);
            XmssRows.Broadcast(ref XmssRows.At(ref p[0], 1), (uint)(tree >> 32));
            XmssRows.Broadcast(ref XmssRows.At(ref p[0], 2), (uint)tree);
            XmssRows.Broadcast(ref XmssRows.At(ref p[0], 3), type);
        }
    }

    /// <summary>
    /// F of sixteen chain steps: <see cref="S"/> holds the sixteen values M and receives F(KEY, M), where KEY and the
    /// bitmask come from the PRF blocks <see cref="P0"/> and <see cref="P1"/> (rows 0 to 6 set by the caller):
    /// two PRFs, then the hash of toByte(0, 32) || KEY || (M xor BM), four compressions.
    /// </summary>
    internal readonly void F(XmssHasher hasher)
    {
        XmssRows.Broadcast(ref XmssRows.At(ref B1[0], 7), 0);
        XmssRows.Copy128(ref B1[128], ref MemoryMarshal.GetReference(hasher.PrfRows));
        Sha256.CompressX16(ref B1[128], ref P0[0]);
        XmssRows.Copy128(ref M0[0], ref MemoryMarshal.GetReference(hasher.PrfRows));
        Sha256.CompressX16(ref M0[0], ref P1[0]);
        XmssRows.Xor128(ref B2F[0], ref S[0], ref M0[0]);
        XmssRows.Copy128(ref S[0], ref Initial[0]);
        Sha256.CompressX16(ref S[0], ref B1[0]);
        Sha256.CompressX16(ref S[0], ref B2F[0]);
    }

    /// <summary>
    /// The part of H that does not depend on the nodes: the three PRFs (blocks <see cref="P0"/> to <see cref="P2"/>, rows 0 to 6
    /// set by the caller) and the first block of the hash of toByte(1, 32) || KEY || (L xor BM0) || (R xor BM1). Leaves
    /// <see cref="S"/> as the state after that block and <see cref="M0"/>, <see cref="M1"/> as the bitmasks. Four compressions.
    /// </summary>
    internal readonly void HPrepare(XmssHasher hasher)
    {
        XmssRows.Broadcast(ref XmssRows.At(ref B1[0], 7), 1);
        XmssRows.Copy128(ref B1[128], ref MemoryMarshal.GetReference(hasher.PrfRows));
        Sha256.CompressX16(ref B1[128], ref P0[0]);
        XmssRows.Copy128(ref M0[0], ref MemoryMarshal.GetReference(hasher.PrfRows));
        Sha256.CompressX16(ref M0[0], ref P1[0]);
        XmssRows.Copy128(ref M1[0], ref MemoryMarshal.GetReference(hasher.PrfRows));
        Sha256.CompressX16(ref M1[0], ref P2[0]);
        XmssRows.Copy128(ref S[0], ref Initial[0]);
        Sha256.CompressX16(ref S[0], ref B1[0]);
    }

    /// <summary>
    /// The rest of H after <see cref="HPrepare"/>: <see cref="S"/> receives H(KEY, L || R) for the sixteen pairs of
    /// 128-element values at <paramref name="left"/> and <paramref name="right"/>. Two compressions.
    /// </summary>
    internal readonly void HFinish(ref uint left, ref uint right)
    {
        XmssRows.Xor128(ref B2H[0], ref left, ref M0[0]);
        XmssRows.Xor128(ref B2H[128], ref right, ref M1[0]);
        Sha256.CompressX16(ref S[0], ref B2H[0]);
        Sha256.CompressX16(ref S[0], ref B3[0]);
    }

    /// <summary>H of sixteen nodes (six compressions): <see cref="HPrepare"/>, then <see cref="HFinish"/>.</summary>
    internal readonly void H(XmssHasher hasher, ref uint left, ref uint right)
    {
        HPrepare(hasher);
        HFinish(ref left, ref right);
    }

    /// <summary>
    /// PRF_keygen(SK_SEED, PUB_SEED || ADRS) of sixteen addresses into <see cref="S"/>: the second block holds PUB_SEED
    /// (rows 0 to 7) and the address (rows 8 to 15), the third is padding. The caller sets the address words in rows
    /// 8 to 13 of <see cref="B2H"/> (layer, tree, tree, type 0, one-time key, chain); this sets the rest.
    /// </summary>
    internal readonly void Secrets(XmssHasher hasher)
    {
        ReadOnlySpan<uint> seed = hasher.PublicSeedWords;
        for (int w = 0; w < 8; w++) XmssRows.Broadcast(ref XmssRows.At(ref B2H[0], w), seed[w]);
        XmssRows.Broadcast(ref XmssRows.At(ref B2H[0], 14), 0);
        XmssRows.Broadcast(ref XmssRows.At(ref B2H[0], 15), 0);
        XmssRows.Copy128(ref S[0], ref MemoryMarshal.GetReference(hasher.KeygenRows));
        Sha256.CompressX16(ref S[0], ref B2H[0]);
        Sha256.CompressX16(ref S[0], ref B3[0]);
    }
}
