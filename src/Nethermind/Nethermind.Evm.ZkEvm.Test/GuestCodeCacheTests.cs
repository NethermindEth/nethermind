// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.ZkEvm.Test;

public class GuestCodeCacheTests
{
    [Test]
    public void Read_only_handler_cache_growth_bounds_retained_arrays([Values(0, 12345)] int emptySlot)
    {
        CodeInfo.HandlerCaches caches = new(0, emptySlot);
        nint[] previous = caches.ReadOnly(0);
        long retainedSlots = previous.Length;
        for (int length = 1; length <= 49152; length++)
        {
            nint[] cache = caches.ReadOnly(length);
            Assert.That(cache.Length, Is.GreaterThan(length));
            if (!ReferenceEquals(cache, previous)) retainedSlots += cache.Length;
            previous = cache;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retainedSlots, Is.LessThan(2L * previous.Length));
            Assert.That(previous, Is.All.EqualTo((nint)emptySlot));
        }
    }

    /// <summary>A table switch the budget refuses leaves the previous table's cache to the runs under that table.</summary>
    [Test]
    public void Handler_cache_survives_a_table_switch_past_the_budget()
    {
        // Over half the budget, so a second cache of this code does not fit beside the first.
        CodeInfo codeInfo = new(new byte[4 << 20]);
        nint[] table = new nint[1];
        nint[] otherTable = new nint[1];

        CodeInfo.HandlerCaches caches = new(0, 0);
        nint[]? cache = codeInfo.GetHandlerCache(table, caches, compiled: true);
        Assert.That(cache, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(codeInfo.GetHandlerCache(otherTable, caches, compiled: true), Is.Null);
            Assert.That(codeInfo.GetHandlerCache(table, caches, compiled: true), Is.SameAs(cache));
        }
    }

    /// <summary>Each cache starts filled with its resolver, and a write to one cache reaches no other.</summary>
    [Test]
    public void Handler_caches_start_filled_with_their_resolver()
    {
        const int codeLength = 100;
        CodeInfo.HandlerCaches caches = new(12345, 23456);
        nint[] cache = caches.TryCreate(codeLength)!;
        cache[0] = 6789;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache[^1], Is.EqualTo((nint)12345));
            Assert.That(caches.TryCreate(codeLength), Is.All.EqualTo((nint)12345));
            Assert.That(caches.ReadOnly(codeLength), Is.All.EqualTo((nint)23456));
        }
    }

    /// <summary>
    /// A new handler cache gets its code's compiled segments as the guest installs them: only where the run may use
    /// them and the code carries its hash, once per cache, and the shared read-only cache never.
    /// </summary>
    [Test]
    public unsafe void New_handler_caches_get_the_compiled_segments_of_their_code()
    {
        CompiledSegmentPrograms.Program program = CompiledSegmentPrograms.All[0];
        ValueHash256 hash = new(System.Convert.FromHexString(program.Hash));
        CodeInfo.HandlerCaches caches = new(0, 0) { InstallCompiledSegments = &RecordInstall };
        nint[] table = new nint[1];
        nint[] otherTable = new nint[1];
        s_installs.Clear();

        CodeInfo code = new(program.Code);
        code.StampCodeHash(in hash);
        nint[] cache = code.GetHandlerCache(table, caches, compiled: true)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(s_installs, Is.EqualTo(new[] { (hash, program.Code.Length) }));
            if (!AotSegments.CodeHashes.IsEmpty)
                Assert.That(cache[0], Is.Not.Zero, "The profile's segment for the program is not at position 0");
        }

        // The same table keeps its cache; another table gets a new one, with the segments again.
        nint[]? same = code.GetHandlerCache(table, caches, compiled: true);
        int afterSame = s_installs.Count;
        nint[]? other = code.GetHandlerCache(otherTable, caches, compiled: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(same, Is.SameAs(cache));
            Assert.That(afterSame, Is.EqualTo(1));
            Assert.That(other, Is.Not.SameAs(cache));
            Assert.That(s_installs, Has.Count.EqualTo(2));
        }

        // A traced or cancelable run, and a code without its hash, such as init code, get none.
        CodeInfo uncompiled = new(program.Code);
        uncompiled.StampCodeHash(in hash);
        uncompiled.GetHandlerCache(table, caches, compiled: false);
        new CodeInfo(program.Code).GetHandlerCache(table, caches, compiled: true);
        caches.ReadOnly(program.Code.Length);
        Assert.That(s_installs, Has.Count.EqualTo(2));
    }

    private static readonly List<(ValueHash256 Hash, int Length)> s_installs = [];

    /// <summary>Records the install and makes it as the guest does, under the latest fork.</summary>
    private static void RecordInstall(in ValueHash256 codeHash, int codeLength, nint[] cache)
    {
        s_installs.Add((codeHash, codeLength));
        VirtualMachine<EthereumGasPolicy>.InstallCompiledSegments(Osaka.Instance, in codeHash, codeLength, cache);
    }

    private static readonly ValueHash256 Stored = new("0x1c4a6a8d24f1b3c5e7091b2d4f6a8c0e2a4c6e8f0b2d4f6a8c0e2a4c6e8f0b2d");
    private static readonly ValueHash256 Absent = new("0x2c4a6a8d24f1b3c5e7091b2d4f6a8c0e2a4c6e8f0b2d4f6a8c0e2a4c6e8f0b2d");

    [Test]
    public void The_guest_block_cache_reserves_no_basic_block_map()
    {
        const int length = 1_024;
        BlockCodeCache cache = new(NoopCodeCache.Instance);
        cache.Set(in Stored, new CodeInfo(new byte[length]));

        Assert.That(cache.Bytes, Is.EqualTo(length + (length >> 3) + BlockCodeCache.EntryOverheadBytes));
    }

    [Test]
    public void Serves_what_was_set_under_its_hash_and_stamps_it()
    {
        GuestCodeCache cache = new(4);
        CodeInfo codeInfo = new(new byte[] { (byte)Instruction.STOP });

        cache.Set(in Stored, codeInfo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Get(in Stored), Is.SameAs(codeInfo));
            Assert.That(cache.Get(in Absent), Is.Null);
            Assert.That(codeInfo.CodeHash, Is.EqualTo(Stored));
        }

        cache.Clear();
        Assert.That(cache.Get(in Stored), Is.Null);
    }

    [Test]
    public void Serves_every_code_through_slot_collisions_replacement_and_growth([Values] bool sameSlot)
    {
        GuestCodeCache cache = new(4);
        ValueHash256[] hashes = new ValueHash256[100];
        CodeInfo[] codes = new CodeInfo[hashes.Length];
        for (int i = 0; i < hashes.Length; i++)
        {
            byte[] bytes = new byte[32];
            bytes[sameSlot ? 31 : 0] = (byte)(i + 1);
            hashes[i] = new ValueHash256(bytes);
            codes[i] = new CodeInfo(new byte[] { (byte)Instruction.STOP });
            cache.Set(in hashes[i], codes[i]);
        }

        CodeInfo replacement = new(new byte[] { (byte)Instruction.STOP });
        cache.Set(in hashes[7], replacement);
        codes[7] = replacement;

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < hashes.Length; i++)
            {
                Assert.That(cache.Get(in hashes[i]), Is.SameAs(codes[i]));
            }

            Assert.That(cache.Get(in Absent), Is.Null);
        }
    }

    [Test]
    public void Spreads_hashes_sharing_their_low_word_by_seed()
    {
        ValueHash256[] hashes = new ValueHash256[64];
        for (int i = 0; i < hashes.Length; i++)
        {
            byte[] bytes = new byte[32];
            bytes[4] = (byte)(i + 1);
            hashes[i] = new ValueHash256(bytes);
        }

        int[] slots = SlotsOf(hashes);
        try
        {
            SpanExtensions.SeedHashes(new UInt256(1, 2, 3, 4));
            int[] otherSeedSlots = SlotsOf(hashes);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(slots.Distinct().Count(), Is.GreaterThan(hashes.Length / 2));
                Assert.That(otherSeedSlots, Is.Not.EqualTo(slots));
            }
        }
        finally
        {
            SpanExtensions.SeedHashes(SeedGuestHashes.Seed);
        }

        static int[] SlotsOf(ValueHash256[] hashes)
        {
            GuestCodeCache cache = new(hashes.Length);
            return hashes.Select(h => cache.Slot(in h)).ToArray();
        }
    }
}
