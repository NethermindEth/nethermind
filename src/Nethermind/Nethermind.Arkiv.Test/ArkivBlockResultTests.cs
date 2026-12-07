// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Nethermind.Arkiv.Native;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

public class ArkivBlockResultTests
{
    [Test]
    public void Decodes_the_native_layout()
    {
        ArkivBlockResult result = ArkivBlockResult.Decode(Layout(out _));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StateRoot, Is.EqualTo(TestItem.KeccakA));
            Assert.That(result.GasUsed, Is.EqualTo(52_000));
            Assert.That(result.RequestsEmpty, Is.True);
            Assert.That(result.Receipts, Has.Length.EqualTo(2));
            Assert.That(result.Receipts[0].Logs[0].Topics, Is.EqualTo(new[] { TestItem.KeccakB, TestItem.KeccakC }));
            Assert.That(result.Receipts[0].Logs[0].Data, Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(result.Receipts[1].Success, Is.False);
            Assert.That(result.Accounts, Is.EqualTo(new[] { new ArkivAccount(TestItem.AddressB, 1_000_000, 7) }));
            Assert.That(result.Entities[0].Json, Is.EqualTo("{}"u8.ToArray()));
            Assert.That(result.Entities[1].Json, Is.Null);
        }
    }

    [Test]
    public void Refuses_a_truncated_result()
    {
        byte[] bytes = Layout(out _);
        for (int length = 0; length < bytes.Length; length++)
        {
            Assert.Throws<FormatException>(() => ArkivBlockResult.Decode(bytes.AsSpan(0, length)), $"{length} of {bytes.Length} bytes");
        }
    }

    /// <summary>A count larger than the bytes left can hold is refused before an array of that many is allocated.</summary>
    [Test]
    public void Refuses_a_count_the_rest_cannot_hold(
        [Values("receipts", "logs", "topics", "data", "accounts", "entities")] string field,
        [Values(50_000_000u, uint.MaxValue)] uint count)
    {
        byte[] bytes = Layout(out Dictionary<string, int> counts);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(counts[field]), count);

        long allocated = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<FormatException>(() => ArkivBlockResult.Decode(bytes));
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - allocated, Is.LessThan(64 * 1024));
    }

    /// <summary>
    /// The library's buffer goes back to it once, with the length it gave: after a copy, with a failing status, and
    /// when it is longer than an array holds, which is refused before any byte is read.
    /// </summary>
    [Test]
    public void Releases_a_native_buffer_once_whatever_it_holds()
    {
        byte[] native = "bad"u8.ToArray();
        nuint huge = (nuint)Array.MaxLength + 1;
        List<(IntPtr, nuint)> freed = [];
        void Free(IntPtr ptr, nuint len) => freed.Add((ptr, len));
        GCHandle pin = GCHandle.Alloc(native, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = pin.AddrOfPinnedObject();
            byte[] copy = ArkivNative.Take((int)ArkivStatus.Ok, ptr, 3, Free);
            ArkivNativeException failed = Assert.Throws<ArkivNativeException>(() => ArkivNative.Take((int)ArkivStatus.BadInput, ptr, 3, Free))!;
            Assert.Throws<FormatException>(() => ArkivNative.Take((int)ArkivStatus.Ok, ptr, huge, Free));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(copy, Is.EqualTo(native));
                Assert.That(failed.NativeMessage, Is.EqualTo("bad"));
                Assert.That(freed, Is.EqualTo(new[] { (ptr, (nuint)3), (ptr, (nuint)3), (ptr, huge) }));
            }
        }
        finally
        {
            pin.Free();
        }
    }

    /// <summary>
    /// A result as the library encodes it, with the offset of each count: two receipts (one with a log of two topics and
    /// three data bytes), one account, and two entities, one of them gone.
    /// </summary>
    private static byte[] Layout(out Dictionary<string, int> counts)
    {
        List<byte> bytes = [];
        Dictionary<string, int> at = [];
        void Count(string field, uint value)
        {
            at.TryAdd(field, bytes.Count);
            bytes.AddRange(U32(value));
        }

        bytes.AddRange(TestItem.KeccakA.Bytes.ToArray());
        bytes.AddRange(U64(52_000));
        bytes.Add(1);
        Count("receipts", 2);
        bytes.Add(1); bytes.AddRange(U64(21_830)); Count("logs", 1);
        bytes.AddRange(TestItem.AddressA.Bytes); Count("topics", 2); bytes.AddRange(TestItem.KeccakB.Bytes.ToArray()); bytes.AddRange(TestItem.KeccakC.Bytes.ToArray());
        Count("data", 3); bytes.AddRange(new byte[] { 1, 2, 3 });
        bytes.Add(0); bytes.AddRange(U64(52_000)); bytes.AddRange(U32(0));
        Count("accounts", 1);
        bytes.AddRange(TestItem.AddressB.Bytes); bytes.AddRange(((UInt256)1_000_000).ToBigEndian()); bytes.AddRange(U64(7));
        Count("entities", 2);
        bytes.AddRange(TestItem.KeccakD.Bytes.ToArray()); bytes.AddRange(I32(2)); bytes.AddRange("{}"u8.ToArray());
        bytes.AddRange(TestItem.KeccakE.Bytes.ToArray()); bytes.AddRange(I32(-1));
        counts = at;
        return [.. bytes];
    }

    private static byte[] U64(ulong v) { byte[] b = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); return b; }
    private static byte[] U32(uint v) { byte[] b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] I32(int v) { byte[] b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); return b; }
}
