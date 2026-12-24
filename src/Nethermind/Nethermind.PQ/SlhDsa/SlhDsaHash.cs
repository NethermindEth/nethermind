// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.SlhDsa;

/// <summary>The address types of FIPS 205, Section 4.2.</summary>
internal static class SlhDsaAddressType
{
    internal const uint WotsHash = 0;
    internal const uint WotsPk = 1;
    internal const uint Tree = 2;
    internal const uint ForsTree = 3;
    internal const uint ForsRoots = 4;
    internal const uint WotsPrf = 5;
    internal const uint ForsPrf = 6;
}

[InlineArray(128)]
internal struct SlhDsaBytes128
{
    private byte _element;
}

[InlineArray(8)]
internal struct SlhDsaUInt8
{
    private uint _element;
}

[InlineArray(8)]
internal struct SlhDsaULong8
{
    private ulong _element;
}

/// <summary>
/// The key material of one operation and what is derived from PK.seed once: the lanes of PK.seed for the SHAKE
/// sets, and the SHA-256 and SHA-512 states that have absorbed the padded PK.seed block for the SHA2 sets.
/// </summary>
internal struct SlhDsaContext
{
    internal SlhDsaParameters P;

    /// <summary>SK.seed, SK.prf, PK.seed, PK.root: the private key encoding (only PK.seed and PK.root for verifying).</summary>
    internal SlhDsaBytes128 Key;

    internal SlhDsaULong8 SeedLanes;
    internal SlhDsaUInt8 Seeded256;
    internal SlhDsaULong8 Seeded512;

    [UnscopedRef] internal readonly ReadOnlySpan<byte> SkSeed => ((ReadOnlySpan<byte>)Key).Slice(0, P.N);
    [UnscopedRef] internal readonly ReadOnlySpan<byte> SkPrf => ((ReadOnlySpan<byte>)Key).Slice(P.N, P.N);
    [UnscopedRef] internal readonly ReadOnlySpan<byte> PkSeed => ((ReadOnlySpan<byte>)Key).Slice(2 * P.N, P.N);
    [UnscopedRef] internal readonly ReadOnlySpan<byte> PkRoot => ((ReadOnlySpan<byte>)Key).Slice(3 * P.N, P.N);
    [UnscopedRef] internal readonly ReadOnlySpan<byte> PublicKey => ((ReadOnlySpan<byte>)Key).Slice(2 * P.N, 2 * P.N);
    [UnscopedRef] internal readonly ReadOnlySpan<byte> PrivateKey => ((ReadOnlySpan<byte>)Key).Slice(0, 4 * P.N);

    /// <summary>Sets the parameters and the key bytes from offset <paramref name="offset"/> on, then derives what depends on PK.seed.</summary>
    [SkipLocalsInit]
    internal void Init(SlhDsaParameters p, ReadOnlySpan<byte> keyBytes, int offset)
    {
        P = p;
        ((Span<byte>)Key).Clear();
        keyBytes.CopyTo(((Span<byte>)Key)[offset..]);
        int n = p.N;
        ReadOnlySpan<byte> seed = PkSeed;
        ((Span<ulong>)SeedLanes).Clear();
        for (int i = 0; i < n / 8; i++) SeedLanes[i] = BinaryPrimitives.ReadUInt64LittleEndian(seed[(8 * i)..]);
        ((Span<uint>)Seeded256).Clear();
        ((Span<ulong>)Seeded512).Clear();
        if (p.HashFamily == SlhDsaHashFamily.Shake) return;
        // Only what the family uses: the SHA-512 state only for H and T_l of the category 3 and 5 sets.
        Span<byte> block = stackalloc byte[Sha512.BlockSize];
        block.Clear();
        seed.CopyTo(block);
        Sha256.InitialState.CopyTo(Seeded256);
        Sha256.Compress(ref Seeded256[0], ref block[0], 1);
        if (!p.UsesSha512) return;
        Sha512.InitialState.CopyTo(Seeded512);
        Sha512.Compress(ref Seeded512[0], ref block[0], 1);
    }

    internal void Clear() => CryptographicOperations.ZeroMemory(Key);
}

/// <summary>A message given in up to three pieces, so that M' = 0 ‖ |ctx| ‖ ctx ‖ M needs no copy.</summary>
internal readonly ref struct SlhDsaMessage
{
    internal readonly ReadOnlySpan<byte> A, B, C;

    internal SlhDsaMessage(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        A = a;
        B = b;
        C = c;
    }

    internal bool Overlaps(ReadOnlySpan<byte> other) => A.Overlaps(other) || B.Overlaps(other) || C.Overlaps(other);
}

/// <summary>SHA-256 over pieces of a message, on the compression function of <see cref="Sha256"/>.</summary>
[SkipLocalsInit]
internal ref struct SlhDsaSha256Stream
{
    private SlhDsaUInt8 _state;
    private SlhDsaBytes128 _buffer;
    private int _buffered;
    private ulong _compressed;

    internal SlhDsaSha256Stream(int unused)
    {
        _ = unused;
        Sha256.InitialState.CopyTo(_state);
        _buffered = 0;
        _compressed = 0;
    }

    internal void Append(scoped ReadOnlySpan<byte> data)
    {
        Span<byte> buffer = _buffer;
        if (_buffered > 0)
        {
            int take = Math.Min(Sha256.BlockSize - _buffered, data.Length);
            data[..take].CopyTo(buffer[_buffered..]);
            _buffered += take;
            data = data[take..];
            if (_buffered < Sha256.BlockSize) return;
            Sha256.Compress(ref _state[0], ref buffer[0], 1);
            _compressed += Sha256.BlockSize;
            _buffered = 0;
        }
        int whole = data.Length / Sha256.BlockSize;
        if (whole > 0)
        {
            Sha256.Compress(ref _state[0], ref MemoryMarshal.GetReference(data), whole);
            _compressed += (ulong)whole * Sha256.BlockSize;
            data = data[(whole * Sha256.BlockSize)..];
        }
        data.CopyTo(buffer);
        _buffered = data.Length;
    }

    internal readonly void Finish(Span<byte> output) =>
        Sha256.HashFrom(_state, _compressed, ((ReadOnlySpan<byte>)_buffer)[.._buffered], output);
}

/// <summary>SHA-512 over pieces of a message, on the compression function of <see cref="Sha512"/>.</summary>
[SkipLocalsInit]
internal ref struct SlhDsaSha512Stream
{
    private SlhDsaULong8 _state;
    private SlhDsaBytes128 _buffer;
    private int _buffered;
    private ulong _compressed;

    internal SlhDsaSha512Stream(int unused)
    {
        _ = unused;
        Sha512.InitialState.CopyTo(_state);
        _buffered = 0;
        _compressed = 0;
    }

    internal void Append(scoped ReadOnlySpan<byte> data)
    {
        Span<byte> buffer = _buffer;
        if (_buffered > 0)
        {
            int take = Math.Min(Sha512.BlockSize - _buffered, data.Length);
            data[..take].CopyTo(buffer[_buffered..]);
            _buffered += take;
            data = data[take..];
            if (_buffered < Sha512.BlockSize) return;
            Sha512.Compress(ref _state[0], ref buffer[0], 1);
            _compressed += Sha512.BlockSize;
            _buffered = 0;
        }
        int whole = data.Length / Sha512.BlockSize;
        if (whole > 0)
        {
            Sha512.Compress(ref _state[0], ref MemoryMarshal.GetReference(data), whole);
            _compressed += (ulong)whole * Sha512.BlockSize;
            data = data[(whole * Sha512.BlockSize)..];
        }
        data.CopyTo(buffer);
        _buffered = data.Length;
    }

    internal readonly void Finish(Span<byte> output) =>
        Sha512.HashFrom(_state, _compressed, ((ReadOnlySpan<byte>)_buffer)[.._buffered], output);
}

/// <summary>
/// The functions of FIPS 205 that are not on the hot path or that take long inputs: H_msg, PRF_msg and T_l
/// (one message, or a batch of messages of one length), for both families.
/// </summary>
internal static class SlhDsaHash
{
    /// <summary>The bytes in front of the data of a T_l input: PK.seed ‖ ADRS (SHAKE) or ADRSc (SHA2).</summary>
    internal static int TlPrefix(SlhDsaParameters p) => p.HashFamily == SlhDsaHashFamily.Shake ? p.N + 32 : 22;

    /// <summary>The number of T_l messages that <see cref="TlBatch"/> hashes at once.</summary>
    internal static int TlWidth(SlhDsaParameters p) => p.HashFamily == SlhDsaHashFamily.Sha2 && !p.UsesSha512 ? Sha256.Width : 8;

    /// <summary>Writes the T_l prefix with an address of the given type and key pair (other fields zero).</summary>
    internal static void WriteTlPrefix(ref readonly SlhDsaContext c, Span<byte> destination, uint layer, ulong tree, uint type, uint keyPair)
    {
        if (c.P.HashFamily == SlhDsaHashFamily.Shake)
        {
            int n = c.P.N;
            c.PkSeed.CopyTo(destination);
            Span<byte> adrs = destination.Slice(n, 32);
            adrs.Clear();
            BinaryPrimitives.WriteUInt32BigEndian(adrs, layer);
            BinaryPrimitives.WriteUInt64BigEndian(adrs[8..], tree);
            BinaryPrimitives.WriteUInt32BigEndian(adrs[16..], type);
            BinaryPrimitives.WriteUInt32BigEndian(adrs[20..], keyPair);
        }
        else
        {
            Span<byte> adrs = destination[..22];
            adrs.Clear();
            adrs[0] = (byte)layer;
            BinaryPrimitives.WriteUInt64BigEndian(adrs[1..], tree);
            adrs[9] = (byte)type;
            BinaryPrimitives.WriteUInt32BigEndian(adrs[10..], keyPair);
        }
    }

    /// <summary>T_l of one input that starts with its prefix.</summary>
    internal static void TlSingle(ref readonly SlhDsaContext c, ReadOnlySpan<byte> input, Span<byte> output)
    {
        int n = c.P.N;
        if (c.P.HashFamily == SlhDsaHashFamily.Shake) Keccak.Shake256(input, output[..n]);
        else if (c.P.UsesSha512) Sha512.HashFrom(c.Seeded512, Sha512.BlockSize, input, output[..n]);
        else Sha256.HashFrom(c.Seeded256, Sha256.BlockSize, input, output[..n]);
    }

    /// <summary>
    /// T_l of <paramref name="count"/> inputs of <paramref name="inputLength"/> bytes each, one after another in
    /// <paramref name="inputs"/>, which must have room for <see cref="TlWidth"/> of them (the extra ones are
    /// hashed and dropped). <paramref name="outputs"/> must have room for <see cref="TlWidth"/> results.
    /// </summary>
    internal static void TlBatch(ref readonly SlhDsaContext c, ReadOnlySpan<byte> inputs, int inputLength, int count, Span<byte> outputs)
    {
        int n = c.P.N;
        if (count == 1)
        {
            TlSingle(in c, inputs[..inputLength], outputs);
            return;
        }
        if (c.P.HashFamily == SlhDsaHashFamily.Shake) Keccak.HashX8(Keccak.Rate256, Keccak.ShakeSuffix, inputs, inputLength, outputs, n);
        else if (c.P.UsesSha512) Sha512.HashX8(c.Seeded512, Sha512.BlockSize, inputs, inputLength, outputs, n);
        else Sha256.HashX16(c.Seeded256, Sha256.BlockSize, inputs, inputLength, outputs, n);
    }

    /// <summary>PRF_msg(SK.prf, opt_rand, M) of FIPS 205, Section 11: n bytes.</summary>
    [SkipLocalsInit]
    internal static void PrfMsg(ref readonly SlhDsaContext c, ReadOnlySpan<byte> optRand, scoped in SlhDsaMessage message, Span<byte> output)
    {
        SlhDsaParameters p = c.P;
        int n = p.N;
        if (p.HashFamily == SlhDsaHashFamily.Shake)
        {
            KeccakSponge sponge = new(Keccak.Rate256, Keccak.ShakeSuffix);
            sponge.Absorb(c.SkPrf);
            sponge.Absorb(optRand);
            sponge.Absorb(message.A);
            sponge.Absorb(message.B);
            sponge.Absorb(message.C);
            sponge.Squeeze(output[..n]);
            return;
        }
        // HMAC (FIPS 198-1) with the n-byte key SK.prf, which is shorter than a block.
        Span<byte> pad = stackalloc byte[Sha512.BlockSize];
        Span<byte> inner = stackalloc byte[64];
        int block = p.UsesSha512 ? Sha512.BlockSize : Sha256.BlockSize;
        pad = pad[..block];
        pad.Fill(0x36);
        for (int i = 0; i < n; i++) pad[i] ^= c.SkPrf[i];
        if (p.UsesSha512)
        {
            SlhDsaSha512Stream s = new(0);
            s.Append(pad);
            s.Append(optRand);
            s.Append(message.A);
            s.Append(message.B);
            s.Append(message.C);
            s.Finish(inner);
            for (int i = 0; i < block; i++) pad[i] ^= 0x36 ^ 0x5C;
            SlhDsaSha512Stream o = new(0);
            o.Append(pad);
            o.Append(inner);
            o.Finish(inner);
        }
        else
        {
            SlhDsaSha256Stream s = new(0);
            s.Append(pad);
            s.Append(optRand);
            s.Append(message.A);
            s.Append(message.B);
            s.Append(message.C);
            s.Finish(inner[..32]);
            for (int i = 0; i < block; i++) pad[i] ^= 0x36 ^ 0x5C;
            SlhDsaSha256Stream o = new(0);
            o.Append(pad);
            o.Append(inner[..32]);
            o.Finish(inner[..32]);
        }
        inner[..n].CopyTo(output);
        CryptographicOperations.ZeroMemory(pad);
        CryptographicOperations.ZeroMemory(inner);
    }

    /// <summary>H_msg(R, PK.seed, PK.root, M) of FIPS 205, Section 11: m bytes.</summary>
    [SkipLocalsInit]
    internal static void HMsg(SlhDsaParameters p, ReadOnlySpan<byte> r, ReadOnlySpan<byte> pkSeed, ReadOnlySpan<byte> pkRoot, scoped in SlhDsaMessage message, Span<byte> output)
    {
        int n = p.N, m = p.M;
        if (p.HashFamily == SlhDsaHashFamily.Shake)
        {
            KeccakSponge sponge = new(Keccak.Rate256, Keccak.ShakeSuffix);
            sponge.Absorb(r);
            sponge.Absorb(pkSeed);
            sponge.Absorb(pkRoot);
            sponge.Absorb(message.A);
            sponge.Absorb(message.B);
            sponge.Absorb(message.C);
            sponge.Squeeze(output[..m]);
            return;
        }
        // MGF1-SHA-x(R ‖ PK.seed ‖ SHA-x(R ‖ PK.seed ‖ PK.root ‖ M), m), with x = 256 or 512.
        int hashLength = p.UsesSha512 ? 64 : 32;
        Span<byte> seed = stackalloc byte[2 * 32 + 64 + 4];
        r.CopyTo(seed);
        pkSeed.CopyTo(seed[n..]);
        Span<byte> digest = seed.Slice(2 * n, hashLength);
        if (p.UsesSha512)
        {
            SlhDsaSha512Stream s = new(0);
            s.Append(r);
            s.Append(pkSeed);
            s.Append(pkRoot);
            s.Append(message.A);
            s.Append(message.B);
            s.Append(message.C);
            s.Finish(digest);
        }
        else
        {
            SlhDsaSha256Stream s = new(0);
            s.Append(r);
            s.Append(pkSeed);
            s.Append(pkRoot);
            s.Append(message.A);
            s.Append(message.B);
            s.Append(message.C);
            s.Finish(digest);
        }
        int seedLength = 2 * n + hashLength;
        Span<byte> block = stackalloc byte[64];
        for (int counter = 0, done = 0; done < m; counter++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(seed[seedLength..], (uint)counter);
            if (p.UsesSha512) Sha512.Hash(seed[..(seedLength + 4)], block);
            else Sha256.Hash(seed[..(seedLength + 4)], block);
            int take = Math.Min(hashLength, m - done);
            block[..take].CopyTo(output[done..]);
            done += take;
        }
    }
}
