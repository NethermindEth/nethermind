// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.SlhDsa;

/// <summary>
/// The hash function or XOF of HashSLH-DSA (FIPS 205, Section 10.2.2): the content is hashed, and the digest is
/// signed together with the OID of the function. SHAKE128 gives 256 bits and SHAKE256 512 bits (Algorithm 23).
/// FIPS 205 considers SHA-256 and SHAKE128 appropriate only for the category 1 sets.
/// </summary>
public enum SlhDsaPreHash
{
    /// <summary>SHA-224.</summary>
    Sha224,

    /// <summary>SHA-256.</summary>
    Sha256,

    /// <summary>SHA-384.</summary>
    Sha384,

    /// <summary>SHA-512.</summary>
    Sha512,

    /// <summary>SHA-512/224.</summary>
    Sha512_224,

    /// <summary>SHA-512/256.</summary>
    Sha512_256,

    /// <summary>SHA3-224.</summary>
    Sha3_224,

    /// <summary>SHA3-256.</summary>
    Sha3_256,

    /// <summary>SHA3-384.</summary>
    Sha3_384,

    /// <summary>SHA3-512.</summary>
    Sha3_512,

    /// <summary>SHAKE128 with 256 bits of output.</summary>
    Shake128,

    /// <summary>SHAKE256 with 512 bits of output.</summary>
    Shake256,
}

/// <summary>The digests and OIDs of <see cref="SlhDsaPreHash"/>, on the hash engines of this library.</summary>
internal static class SlhDsaPreHashes
{
    private static ReadOnlySpan<uint> Sha224Iv => [0xC1059ED8, 0x367CD507, 0x3070DD17, 0xF70E5939, 0xFFC00B31, 0x68581511, 0x64F98FA7, 0xBEFA4FA4];

    private static ReadOnlySpan<ulong> Sha384Iv =>
    [
        0xCBBB9D5DC1059ED8, 0x629A292A367CD507, 0x9159015A3070DD17, 0x152FECD8F70E5939,
        0x67332667FFC00B31, 0x8EB44A8768581511, 0xDB0C2E0D64F98FA7, 0x47B5481DBEFA4FA4,
    ];

    private static ReadOnlySpan<ulong> Sha512_224Iv =>
    [
        0x8C3D37C819544DA2, 0x73E1996689DCD4D6, 0x1DFAB7AE32FF9C82, 0x679DD514582F9FCF,
        0x0F6D2B697BD44DA8, 0x77E36F7304C48942, 0x3F9D85A86A1D36C8, 0x1112E6AD91D692A1,
    ];

    private static ReadOnlySpan<ulong> Sha512_256Iv =>
    [
        0x22312194FC2BF72C, 0x9F555FA3C84C64C2, 0x2393B86B6F53B151, 0x963877195940EABD,
        0x96283EE2A88EFFE3, 0xBE5E1E2553863992, 0x2B0199FC2C85B8AA, 0x0EB72DDC81C52CA2,
    ];

    /// <summary>The length of the DER encoding of each OID (tag, length and value).</summary>
    internal const int OidLength = 11;

    /// <summary>The DER encoding of the OID: 2.16.840.1.101.3.4.2.x (NIST hash algorithms).</summary>
    internal static void WriteOid(SlhDsaPreHash hash, Span<byte> destination)
    {
        ReadOnlySpan<byte> prefix = [0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02];
        prefix.CopyTo(destination);
        destination[10] = hash switch
        {
            SlhDsaPreHash.Sha256 => 0x01,
            SlhDsaPreHash.Sha384 => 0x02,
            SlhDsaPreHash.Sha512 => 0x03,
            SlhDsaPreHash.Sha224 => 0x04,
            SlhDsaPreHash.Sha512_224 => 0x05,
            SlhDsaPreHash.Sha512_256 => 0x06,
            SlhDsaPreHash.Sha3_224 => 0x07,
            SlhDsaPreHash.Sha3_256 => 0x08,
            SlhDsaPreHash.Sha3_384 => 0x09,
            SlhDsaPreHash.Sha3_512 => 0x0A,
            SlhDsaPreHash.Shake128 => 0x0B,
            SlhDsaPreHash.Shake256 => 0x0C,
            _ => throw new ArgumentOutOfRangeException(nameof(hash)),
        };
    }

    /// <summary>The digest length in bytes.</summary>
    internal static int DigestLength(SlhDsaPreHash hash) => hash switch
    {
        SlhDsaPreHash.Sha224 or SlhDsaPreHash.Sha512_224 or SlhDsaPreHash.Sha3_224 => 28,
        SlhDsaPreHash.Sha256 or SlhDsaPreHash.Sha512_256 or SlhDsaPreHash.Sha3_256 or SlhDsaPreHash.Shake128 => 32,
        SlhDsaPreHash.Sha384 or SlhDsaPreHash.Sha3_384 => 48,
        SlhDsaPreHash.Sha512 or SlhDsaPreHash.Sha3_512 or SlhDsaPreHash.Shake256 => 64,
        _ => throw new ArgumentOutOfRangeException(nameof(hash)),
    };

    /// <summary>Hashes the content; writes <see cref="DigestLength"/> bytes.</summary>
    internal static void Hash(SlhDsaPreHash hash, ReadOnlySpan<byte> content, Span<byte> digest)
    {
        int length = DigestLength(hash);
        digest = digest[..length];
        switch (hash)
        {
            case SlhDsaPreHash.Sha224: Sha256.HashFrom(Sha224Iv, 0, content, digest); break;
            case SlhDsaPreHash.Sha256: Sha256.Hash(content, digest); break;
            case SlhDsaPreHash.Sha384: Sha512.HashFrom(Sha384Iv, 0, content, digest); break;
            case SlhDsaPreHash.Sha512: Sha512.Hash(content, digest); break;
            case SlhDsaPreHash.Sha512_224: Sha512.HashFrom(Sha512_224Iv, 0, content, digest); break;
            case SlhDsaPreHash.Sha512_256: Sha512.HashFrom(Sha512_256Iv, 0, content, digest); break;
            case SlhDsaPreHash.Sha3_224: Keccak.Hash(144, Keccak.Sha3Suffix, content, digest); break;
            case SlhDsaPreHash.Sha3_256: Keccak.Hash(136, Keccak.Sha3Suffix, content, digest); break;
            case SlhDsaPreHash.Sha3_384: Keccak.Hash(104, Keccak.Sha3Suffix, content, digest); break;
            case SlhDsaPreHash.Sha3_512: Keccak.Hash(72, Keccak.Sha3Suffix, content, digest); break;
            case SlhDsaPreHash.Shake128: Keccak.Shake128(content, digest); break;
            case SlhDsaPreHash.Shake256: Keccak.Shake256(content, digest); break;
            default: throw new ArgumentOutOfRangeException(nameof(hash));
        }
    }
}
