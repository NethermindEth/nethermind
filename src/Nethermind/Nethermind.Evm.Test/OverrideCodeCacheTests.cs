// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public class OverrideCodeCacheTests
{
    private static readonly EthereumJsonSerializer Serializer = new();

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
            OverrideCodeCache.Entry firstEntry = OverrideCodeCache.Resolve(first);
            OverrideCodeCache.Entry secondEntry = OverrideCodeCache.Resolve(second);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstEntry.Hash, Is.EqualTo(ValueKeccak.Compute(first)));
                Assert.That(secondEntry.Hash, Is.EqualTo(firstEntry.Hash));
            }
            reused = ReferenceEquals(secondEntry.Info, firstEntry.Info);
        }

        Assert.That(reused, Is.True);
    }

    [Test]
    public void Different_bytes_never_share_an_entry()
    {
        for (int i = 0; i < 2000; i++)
        {
            byte[] code = [0x60, (byte)i, 0x60, (byte)(i >> 8), 0x01];
            OverrideCodeCache.Entry entry = OverrideCodeCache.Resolve(code);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(entry.Hash, Is.EqualTo(ValueKeccak.Compute(code)), $"code {i}");
                Assert.That(entry.Info.CodeSpan.SequenceEqual(code), Is.True, $"code {i}");
            }
        }
    }

    [Test]
    public void A_miss_keeps_the_callers_array_rather_than_a_copy()
    {
        byte[] code = [0x60, 0x2a, 0x60, 0x00, 0x52, 0x5b, .. Guid.NewGuid().ToByteArray()];
        OverrideCodeCache.Entry entry = OverrideCodeCache.Resolve(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Code, Is.SameAs(code));
            Assert.That(MemoryMarshal.TryGetArray(entry.Info.Code, out ArraySegment<byte> segment), Is.True);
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
            OverrideCodeCache.Entry entry = OverrideCodeCache.Resolve(code);
            if (entry.Hash != ValueKeccak.Compute(code) || !entry.Info.CodeSpan.SequenceEqual(code))
                throw new InvalidOperationException($"wrong entry for code {i % codes.Length}");
        });
    }

    [Test]
    public void Empty_code_has_the_empty_hash()
    {
        OverrideCodeCache.Entry entry = OverrideCodeCache.Resolve([]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Hash, Is.EqualTo(ValueKeccak.OfAnEmptyString));
            Assert.That(entry.Info.IsEmpty, Is.True);
        }
    }

    [Test]
    public void Repeated_hex_text_reuses_the_code_array_and_the_entry()
    {
        byte[] code = [0x60, 0x01, 0x60, 0x02, 0x01, 0x5b, .. Guid.NewGuid().ToByteArray()];
        string json = CodeJson(code.ToHexString(true));

        bool reused = false;
        for (int attempt = 0; attempt < 5 && !reused; attempt++)
        {
            AccountOverride first = Serializer.Deserialize<AccountOverride>(json);
            bool hexHit = HexKeyHits(code, first.ResolvedCode);
            AccountOverride second = Serializer.Deserialize<AccountOverride>(json);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(second.Code, Is.EqualTo(code));
                Assert.That(second.ResolvedCode?.Hash, Is.EqualTo(ValueKeccak.Compute(code)));
                Assert.That(second.ResolvedCode?.Code, Is.SameAs(second.Code));
            }
            reused = hexHit && ReferenceEquals(second.Code, first.Code) && ReferenceEquals(second.ResolvedCode, first.ResolvedCode);
        }

        Assert.That(reused, Is.True);
    }

    [Test]
    public void Different_hex_texts_never_share_an_entry([Values] bool upperCase)
    {
        for (int i = 0; i < 2000; i++)
        {
            byte[] code = [0x60, (byte)i, 0x60, (byte)(i >> 8), 0x01, 0xab];
            string hex = code.ToHexString(true);
            AccountOverride result = Serializer.Deserialize<AccountOverride>(CodeJson(upperCase ? "0x" + hex[2..].ToUpperInvariant() : hex));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Code, Is.EqualTo(code), $"code {i}");
                Assert.That(result.ResolvedCode?.Hash, Is.EqualTo(ValueKeccak.Compute(code)), $"code {i}");
                Assert.That(result.ResolvedCode?.Info.CodeSpan.SequenceEqual(code), Is.True, $"code {i}");
            }
        }
    }

    /// <remarks>Each value is read twice so that a second read can hit any entry the first one recorded.</remarks>
    [TestCase("0x6001")]
    [TestCase("0x601")]
    [TestCase("6001")]
    [TestCase("0x")]
    [TestCase("")]
    [TestCase("0xzz")]
    [TestCase("0x60 01")]
    [TestCase("0x60\\u00301")]
    [TestCase("\\u0030x6001")]
    public void Code_reads_the_same_as_a_byte_array(string value)
    {
        string json = $"\"{value}\"";
        byte[]? expected = null;
        Type? expectedError = null;
        try
        {
            expected = Serializer.Deserialize<byte[]>(json);
        }
        catch (Exception e)
        {
            expectedError = e.GetType();
        }

        for (int read = 0; read < 2; read++)
        {
            if (expectedError is not null)
            {
                Assert.That(() => Serializer.Deserialize<AccountOverride>(CodeJson(value)), Throws.TypeOf(expectedError));
            }
            else
            {
                Assert.That(Serializer.Deserialize<AccountOverride>(CodeJson(value)).Code, Is.EqualTo(expected));
            }
        }
    }

    [Test]
    public void Codes_of_one_set_used_in_turn_keep_their_entries([Values] bool byHexText)
    {
        // Codes whose keys share the low 8 bits of their fast hash fall into the same set of the table.
        byte[][] codes = new byte[3][];
        int found = 0;
        int targetSlot = -1;
        for (int i = 0; found < codes.Length; i++)
        {
            byte[] code = [0x60, 0x01, 0x5b, .. BitConverter.GetBytes(i), .. Guid.NewGuid().ToByteArray()];
            int slot = (byHexText ? Encoding.UTF8.GetBytes(code.ToHexString(true)) : code).AsSpan().FastHash() & 0xff;
            if (targetSlot < 0) targetSlot = slot;
            if (slot == targetSlot) codes[found++] = code;
        }

        bool kept = false;
        for (int attempt = 0; attempt < 5 && !kept; attempt++)
        {
            OverrideCodeCache.Entry[] first = Array.ConvertAll(codes, c => Resolve(c, byHexText));
            kept = true;
            for (int i = 0; i < codes.Length && byHexText; i++)
            {
                kept &= HexKeyHits(codes[i], first[i]);
            }

            OverrideCodeCache.Entry[] second = Array.ConvertAll(codes, c => Resolve((byte[])c.Clone(), byHexText));
            for (int i = 0; i < codes.Length; i++)
            {
                Assert.That(second[i].Hash, Is.EqualTo(ValueKeccak.Compute(codes[i])));
                kept &= ReferenceEquals(second[i], first[i]);
            }
        }

        Assert.That(kept, Is.True);
    }

    private static OverrideCodeCache.Entry Resolve(byte[] code, bool byHexText) => byHexText
        ? Serializer.Deserialize<AccountOverride>(CodeJson(code.ToHexString(true))).ResolvedCode ?? throw new AssertionException("The override code was not resolved.")
        : OverrideCodeCache.Resolve(code);

    private static bool HexKeyHits(byte[] code, OverrideCodeCache.Entry? expected) =>
        OverrideCodeCache.TryGetByHex(Encoding.UTF8.GetBytes(code.ToHexString(true)), out _, out OverrideCodeCache.Entry? hit) && ReferenceEquals(hit, expected);

    private static string CodeJson(string code) => $"{{\"code\":\"{code}\"}}";
}
