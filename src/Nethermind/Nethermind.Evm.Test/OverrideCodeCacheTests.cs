// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public class OverrideCodeCacheTests
{
    [Test]
    public void Same_bytes_in_another_array_reuse_the_hash_and_the_code_info()
    {
        // Distinct bytes per run: the cache is process-wide and other fixtures run in parallel, so a lookup can
        // occasionally land in a slot another test just replaced; a few tries rule that out.
        byte[] first = [0x60, 0x01, 0x60, 0x02, 0x01, 0x5b, .. Guid.NewGuid().ToByteArray()];
        byte[] second = (byte[])first.Clone();

        bool reused = false;
        for (int attempt = 0; attempt < 5 && !reused; attempt++)
        {
            OverrideCodeCache.Resolve(first, out ValueHash256 firstHash, out CodeInfo firstInfo);
            OverrideCodeCache.Resolve(second, out ValueHash256 secondHash, out CodeInfo secondInfo);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstHash, Is.EqualTo(ValueKeccak.Compute(first)));
                Assert.That(secondHash, Is.EqualTo(firstHash));
            }
            reused = ReferenceEquals(secondInfo, firstInfo);
        }

        Assert.That(reused, Is.True);
    }

    [Test, NonParallelizable]
    public void Json_overrides_share_the_snapshot_until_the_request_edits_its_code()
    {
        EthereumJsonSerializer serializer = new();
        string hex = Guid.NewGuid().ToString("N");
        AccountOverride first = Read(hex);
        AccountOverride second = Read(hex.ToUpperInvariant());
        byte[] original = first.CodeSnapshot!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.CodeSnapshot, Is.SameAs(original));
            Assert.That(first.HasStateChanges, Is.True);
            Assert.That(first.Code, Is.Not.SameAs(original));
            Assert.That(first.CodeSnapshot, Is.SameAs(original));

            first.Code![0] ^= 0xff;
            byte[] edited = first.CodeSnapshot!;
            Assert.That(edited, Is.EqualTo(first.Code));
            Assert.That(edited, Is.Not.SameAs(first.Code));
            Assert.That(first.CodeSnapshot, Is.SameAs(edited));
            Assert.That(second.CodeSnapshot, Is.EqualTo(Convert.FromHexString(hex)));

            first.Code = null;
            Assert.That(first.HasStateChanges, Is.False);
            Assert.That(first.CodeSnapshot, Is.Null);
        }

        AccountOverride Read(string digits) => serializer.Deserialize<AccountOverride>($"{{\"code\":\"0x{digits}\"}}")!;
    }

    [Test, NonParallelizable]
    public void Caller_owned_code_can_reuse_a_verified_snapshot_but_cannot_modify_it()
    {
        byte[] installed = Guid.NewGuid().ToByteArray();
        OverrideCodeCache.Resolve(installed, out _, out CodeInfo info);
        byte[] supplied = (byte[])installed.Clone();
        AccountOverride account = new() { Code = supplied };
        byte[] snapshot = account.CodeSnapshot!;
        supplied[0] ^= 0xff;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot, Is.SameAs(installed));
            Assert.That(info.CodeSpan.SequenceEqual(snapshot), Is.True);
            Assert.That(account.CodeSnapshot, Is.EqualTo(supplied));
            Assert.That(account.CodeSnapshot, Is.Not.SameAs(supplied));
        }
    }

    [Test]
    public void Overrides_with_the_same_hex_sample_keep_distinct_code_and_hashes()
    {
        EthereumJsonSerializer serializer = new();
        byte[] first = new byte[32];
        byte[] second = (byte[])first.Clone();
        second[6] = 1; // Hex digits 12 and 13 fall between the first two samples.

        foreach (byte[] expected in new[] { first, second, first })
        {
            string json = $"{{\"code\":\"0x{Convert.ToHexStringLower(expected)}\"}}";
            byte[] decoded = serializer.Deserialize<AccountOverride>(json)?.CodeSnapshot
                ?? throw new AssertionException("Missing override code.");
            OverrideCodeCache.Resolve(decoded, out ValueHash256 hash, out CodeInfo info);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded, Is.EqualTo(expected));
                Assert.That(hash, Is.EqualTo(ValueKeccak.Compute(expected)));
                Assert.That(info.ExecutionCodeSpan.SequenceEqual(expected), Is.True);
            }
        }
    }

    [Test, NonParallelizable]
    public void Concurrent_json_overrides_verify_shared_prefixes_after_cache_replacement()
    {
        const int Keys = 513;
        byte[][] codes = new byte[Keys][];
        ValueHash256[] hashes = new ValueHash256[Keys];
        string[] documents = new string[Keys];
        for (int i = 0; i < Keys; i++)
        {
            // The last four bytes participate in the sample. Vary the two bytes just before them
            // so all keys share one hex slot, even when their content and identity slots churn.
            byte[] code = codes[i] = new byte[64];
            code[58] = (byte)(i >> 8);
            code[59] = (byte)i;
            hashes[i] = ValueKeccak.Compute(code);
            documents[i] = $"{{\"code\":\"0x{Convert.ToHexStringLower(code)}\"}}";
        }

        Parallel.For(0, 4, worker =>
        {
            EthereumJsonSerializer serializer = new();
            for (int visit = 0; visit < 2 * Keys; visit++)
            {
                int key = (visit + worker * 127) % Keys;
                byte[] decoded = serializer.Deserialize<AccountOverride>(documents[key])?.CodeSnapshot
                    ?? throw new AssertionException("Missing override code.");
                OverrideCodeCache.Resolve(decoded, out ValueHash256 hash, out CodeInfo info);
                if (hash != hashes[key] || !decoded.AsSpan().SequenceEqual(codes[key])
                    || !info.ExecutionCodeSpan.SequenceEqual(codes[key]))
                    throw new InvalidOperationException($"Wrong bytes or hash for override {key}.");
            }
        });
    }

    [Test]
    public void Different_bytes_never_share_an_entry()
    {
        for (int i = 0; i < 2000; i++)
        {
            byte[] code = [0x60, (byte)i, 0x60, (byte)(i >> 8), 0x01];
            OverrideCodeCache.Resolve(code, out ValueHash256 hash, out CodeInfo info);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hash, Is.EqualTo(ValueKeccak.Compute(code)), $"code {i}");
                Assert.That(info.CodeSpan.SequenceEqual(code), Is.True, $"code {i}");
            }
        }
    }

    [Test]
    public void A_miss_keeps_the_callers_array_rather_than_a_copy()
    {
        byte[] code = [0x60, 0x2a, 0x60, 0x00, 0x52, 0x5b, .. Guid.NewGuid().ToByteArray()];
        OverrideCodeCache.Resolve(code, out _, out CodeInfo info);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MemoryMarshal.TryGetArray(info.Code, out ArraySegment<byte> segment), Is.True);
            Assert.That(segment.Array, Is.SameAs(code));
        }
    }

    [Test]
    public void Concurrent_lookups_always_get_the_hash_of_their_own_bytes()
    {
        byte[][] codes = new byte[64][];
        for (int i = 0; i < codes.Length; i++) codes[i] = [0x60, (byte)i, 0x60, (byte)(i * 7), 0x02, 0x5b];

        Parallel.For(0, 20_000, i =>
        {
            byte[] code = codes[i % codes.Length];
            OverrideCodeCache.Resolve(code, out ValueHash256 hash, out CodeInfo info);
            if (hash != ValueKeccak.Compute(code) || !info.CodeSpan.SequenceEqual(code))
                throw new InvalidOperationException($"wrong entry for code {i % codes.Length}");
        });
    }

    [TestCase(1, true)]
    [TestCase(65536, true)]
    [TestCase(65537, false)]
    [NonParallelizable]
    public void Only_override_code_within_the_size_limit_is_cached(int length, bool cacheable)
    {
        byte[] code = new byte[length];
        code[^1] = 0x5b;

        OverrideCodeCache.Resolve(code, out ValueHash256 firstHash, out CodeInfo first);
        OverrideCodeCache.Resolve(code, out ValueHash256 secondHash, out CodeInfo second);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstHash, Is.EqualTo(ValueKeccak.Compute(code)));
            Assert.That(secondHash, Is.EqualTo(firstHash));
            Assert.That(second.CodeSpan.SequenceEqual(code), Is.True);
            Assert.That(ReferenceEquals(first, second), Is.EqualTo(cacheable));
        }
    }

    [Test]
    public void Empty_code_has_the_empty_hash()
    {
        OverrideCodeCache.Resolve([], out ValueHash256 hash, out CodeInfo info);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hash, Is.EqualTo(ValueKeccak.OfAnEmptyString));
            Assert.That(info.IsEmpty, Is.True);
        }
    }

    [Test]
    public void Same_array_reference_resolves_directly_to_the_same_code_info()
    {
        byte[] code = [0x60, 0x80, 0x60, 0x40, 0x52, .. Guid.NewGuid().ToByteArray()];
        OverrideCodeCache.Resolve(code, out ValueHash256 firstHash, out CodeInfo firstInfo);
        OverrideCodeCache.Resolve(code, out ValueHash256 secondHash, out CodeInfo secondInfo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondHash, Is.EqualTo(firstHash));
            Assert.That(secondInfo, Is.SameAs(firstInfo));
        }
    }

    [Test, NonParallelizable]
    public void A_displaced_reference_keeps_the_other_array_and_rechecks_stale_hints([Values] bool evictOriginal)
    {
        EthereumJsonSerializer serializer = new();
        string json = $"{{\"code\":\"0x{Guid.NewGuid():N}\"}}";
        byte[] original = ReadCode();
        byte[] rival = FindCollision(original, byReference: true);
        byte[] replacement = FindCollision(evictOriginal ? original : rival, byReference: false);

        OverrideCodeCache.Resolve(original, out _, out CodeInfo first);
        OverrideCodeCache.Resolve(rival, out _, out CodeInfo second);
        OverrideCodeCache.Resolve(original, out _, out CodeInfo recovered);
        OverrideCodeCache.Resolve(original, out _, out CodeInfo repeated);
        OverrideCodeCache.Resolve(replacement, out _, out _);
        OverrideCodeCache.Resolve(rival, out _, out CodeInfo occupant);
        byte[] decoded = ReadCode();
        OverrideCodeCache.Resolve(decoded, out ValueHash256 hash, out CodeInfo info);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered, Is.SameAs(first));
            Assert.That(repeated, Is.SameAs(first));
            Assert.That(occupant, Is.SameAs(second));
            Assert.That(decoded, Is.SameAs(original));
            Assert.That(ReferenceEquals(info, first), Is.EqualTo(!evictOriginal));
            Assert.That(hash, Is.EqualTo(ValueKeccak.Compute(original)));
            Assert.That(info.CodeSpan.SequenceEqual(original), Is.True);
        }

        byte[] ReadCode() => serializer.Deserialize<AccountOverride>(json)?.CodeSnapshot
            ?? throw new AssertionException("Missing override code.");
    }

    private static byte[] FindCollision(byte[] code, bool byReference)
    {
        const int SlotMask = 255;
        int reference = RuntimeHelpers.GetHashCode(code) & SlotMask;
        int content = ((ReadOnlySpan<byte>)code).FastHash() & SlotMask;

        for (int i = 0; i <= ushort.MaxValue; i++)
        {
            byte[] other = [.. code, (byte)(i >> 8), (byte)i];
            bool sameReferenceSlot = (RuntimeHelpers.GetHashCode(other) & SlotMask) == reference;
            bool sameContentSlot = (((ReadOnlySpan<byte>)other).FastHash() & SlotMask) == content;
            if (sameReferenceSlot == byReference && sameContentSlot != byReference)
            {
                return other;
            }
        }

        throw new AssertionException("Could not isolate a single cache slot collision.");
    }

    [Test]
    public void Matches_utf8_hex_case_insensitively_and_rejects_any_invalid_byte(
        [Values(1, 2, 15, 16, 17, 31, 32, 33, 64, 513)] int length)
    {
        byte[] code = new byte[length];
        for (int i = 0; i < length; i++)
            code[i] = (byte)((i * 73 + 0x5a) & 0xFF);

        byte[] lower = System.Text.Encoding.ASCII.GetBytes(Convert.ToHexStringLower(code));
        byte[] upper = System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(code));
        byte[] mixed = (byte[])lower.Clone();
        for (int i = 0; i < mixed.Length; i += 3)
            mixed[i] = upper[i];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(OverrideCodeCache.MatchesUtf8Hex(lower, code), Is.True);
            Assert.That(OverrideCodeCache.MatchesUtf8Hex(upper, code), Is.True);
            Assert.That(OverrideCodeCache.MatchesUtf8Hex(mixed, code), Is.True);
            Assert.That(OverrideCodeCache.MatchesUtf8Hex(lower[..^1], code), Is.False);
        }

        // Verify control characters (e.g. 0x10 vs '0' = 0x30) and non-hex ASCII are rejected at every position.
        foreach (int pos in new[] { 0, lower.Length / 2, lower.Length - 1 })
        {
            byte saved = lower[pos];
            foreach (byte bad in new byte[] { (byte)(saved ^ 0x20), (byte)'g', (byte)'G', (byte)'/', (byte)':', 0x10 })
            {
                if ((bad | 0x20) == (saved | 0x20) && (saved | 0x20) is >= (byte)'a' and <= (byte)'f')
                    continue;
                if (bad == saved)
                    continue;
                lower[pos] = bad;
                Assert.That(OverrideCodeCache.MatchesUtf8Hex(lower, code), Is.False, $"len={length} pos={pos} bad=0x{bad:x2}");
            }
            lower[pos] = saved;
        }
    }
}
