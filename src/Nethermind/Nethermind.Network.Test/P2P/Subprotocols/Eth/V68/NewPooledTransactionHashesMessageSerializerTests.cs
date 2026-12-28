// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading.Tasks;
using DotNetty.Buffers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Network.P2P.Subprotocols.Eth.V68.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Stats.SyncLimits;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V68;

[TestFixture, Parallelizable(ParallelScope.All)]
public class NewPooledTransactionHashesMessageSerializerTests
{
    private static void Test(TxType[] types, int[] sizes, ValueHash256[] hashes, string? expected = null)
    {
        using NewPooledTransactionHashesMessage68 message = new(types.Select(static t => (byte)t).ToPooledList(types.Length), sizes.ToPooledList(), hashes.ToPooledList());
        NewPooledTransactionHashesMessageSerializer serializer = new();

        SerializerTester.Test(serializer, message, expected);
    }

    [Test]
    public void Roundtrip()
    {
        TxType[] types = { TxType.Legacy, TxType.AccessList, TxType.EIP1559 };
        int[] sizes = { 5, 10, 1500 };
        ValueHash256[] hashes = { TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC };
        Test(types, sizes, hashes);
    }

    [Test]
    public void Empty_serialization()
    {
        TxType[] types = [];
        int[] sizes = [];
        ValueHash256[] hashes = [];
        Test(types, sizes, hashes, "c380c0c0");
    }

    [Test]
    public void Non_empty_serialization()
    {
        TxType[] types = { TxType.AccessList };
        int[] sizes = { 2 };
        ValueHash256[] hashes = { TestItem.KeccakA };
        Test(types, sizes, hashes,
            "e5" + "01" + "c102" + "e1a0" + TestItem.KeccakA.ToString(false));
    }

    [Test]
    public void Deserialize_throws_on_null_hash()
    {
        NewPooledTransactionHashesMessageSerializer serializer = new();
        byte[] bytes = Convert.FromHexString("c502c10ac180");

        Assert.That(() => serializer.Deserialize(bytes), Throws.InstanceOf<RlpReaderException>());
    }

    [TestCase("c301c0c0", TestName = "Deserialize_rejects_a_type_without_size_and_hash")]
    [TestCase("c402c10ac0", TestName = "Deserialize_rejects_a_type_and_size_without_hash")]
    [TestCase("e901c584ffffffffe1a00000000000000000000000000000000000000000000000000000000000000000", TestName = "Deserialize_rejects_a_size_above_int_max")]
    public void Deserialize_rejects_malformed_announcement(string hex)
    {
        NewPooledTransactionHashesMessageSerializer serializer = new();

        Assert.That(() => serializer.Deserialize(Convert.FromHexString(hex)), Throws.InstanceOf<RlpReaderException>());
    }

    [TestCase("c580c2c0c0c0")]
    [TestCase("c580c0c2c0c0")]
    public void Deserialize_rejects_mismatched_counts_before_decoding_entries(string hex)
    {
        NewPooledTransactionHashesMessageSerializer serializer = new();

        Assert.That(() => serializer.Deserialize(Convert.FromHexString(hex)),
            Throws.InstanceOf<RlpReaderException>().With.Message.Contains("Mismatched field counts"));
    }

    // One method per case: these read message lists back from the process-wide MessageLists pool, and a
    // [NonParallelizable] on a parameterized method does not keep other fixtures' decoders away (nunit/nunit#3371).
    [Test, NonParallelizable]
    public void Reused_empty_message_clears_fields_and_lists() => AssertReusedMessageClearsFieldsAndLists(0);

    [Test, NonParallelizable]
    public void Reused_message_clears_fields_and_lists() => AssertReusedMessageClearsFieldsAndLists(3);

    [Test, NonParallelizable]
    public void Reused_message_over_retained_capacity_clears_fields_and_lists() => AssertReusedMessageClearsFieldsAndLists(129);

    [Test, NonParallelizable]
    public void Large_announcement_roundtrips_after_message_reuse() => AssertReusedMessageClearsFieldsAndLists(4097);

    private static void AssertReusedMessageClearsFieldsAndLists(int count)
    {
        NewPooledTransactionHashesMessageSerializer serializer = new();
        using NewPooledTransactionHashesMessage68 source = new(
            Enumerable.Repeat((byte)2, count).ToPooledList(count),
            Enumerable.Repeat(100, count).ToPooledList(count),
            Enumerable.Repeat(TestItem.KeccakA.ValueHash256, count).ToPooledList(count));
        byte[] bytes = serializer.SerializeToArray(source);
        NewPooledTransactionHashesMessage68 first = serializer.Deserialize(bytes);
        Assert.That(first.Hashes, Is.EqualTo(source.Hashes));
        first.AdaptivePacketType = 123;
        first.Dispose();
        first.Dispose();

        using NewPooledTransactionHashesMessage68 empty = serializer.Deserialize(Convert.FromHexString("c380c0c0"));
        using NewPooledTransactionHashesMessage68 next = serializer.Deserialize(bytes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(empty.Hashes, Is.Empty);
            Assert.That(empty.Types, Is.Empty);
            Assert.That(empty.Sizes, Is.Empty);
            Assert.That(empty.AdaptivePacketType, Is.Zero);
            Assert.That(next.Hashes, Is.EqualTo(source.Hashes));
            Assert.That(next.Types, Is.EqualTo(source.Types));
            Assert.That(next.Sizes, Is.EqualTo(source.Sizes));
            Assert.That(next, Is.Not.SameAs(empty));
            Assert.That(empty, Is.Not.SameAs(first));
            Assert.That(empty.Types, count <= 128 ? Is.SameAs(first.Types) : Is.Not.SameAs(first.Types));
        }
    }

    [Test, NonParallelizable]
    public void Copied_hashes_survive_message_reuse()
    {
        NewPooledTransactionHashesMessageSerializer serializer = new();
        byte[] firstBytes = Convert.FromHexString("e501c102e1a0" + TestItem.KeccakA.ToString(false));
        byte[] nextBytes = Convert.FromHexString("e501c102e1a0" + TestItem.KeccakB.ToString(false));
        NewPooledTransactionHashesMessage68 first = serializer.Deserialize(firstBytes);
        ValueHash256 hash = first.Hashes[0];
        Assert.That(first.Hashes.AsSpan()[0], Is.EqualTo(hash));
        first.Dispose();

        using NewPooledTransactionHashesMessage68 next = serializer.Deserialize(nextBytes);
        Assert.That(next.Hashes, Is.SameAs(first.Hashes), "Exercise a new lease over the same backing storage.");
        first.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hash, Is.EqualTo(TestItem.KeccakA.ValueHash256));
            Assert.That(next.Hashes[0], Is.EqualTo(TestItem.KeccakB.ValueHash256));
            Assert.That(serializer.SerializeToArray(next), Is.EqualTo(nextBytes));
        }
    }

    [Test]
    [NonParallelizable]
    public void Decoding_and_reading_hashes_has_bounded_allocations()
    {
        const int count = 128;
        NewPooledTransactionHashesMessageSerializer serializer = new();
        using NewPooledTransactionHashesMessage68 source = new(
            Enumerable.Repeat((byte)2, count).ToPooledList(count),
            Enumerable.Repeat(100, count).ToPooledList(count),
            Enumerable.Repeat(TestItem.KeccakA.ValueHash256, count).ToPooledList(count));
        using DisposableByteBuffer buffer = Unpooled.WrappedBuffer(serializer.SerializeToArray(source)).AsDisposable();
        for (int i = 0; i < 100; i++)
        {
            buffer.SetReaderIndex(0);
            using NewPooledTransactionHashesMessage68 message = serializer.Deserialize(buffer);
            foreach (ref readonly ValueHash256 hash in message.Hashes.AsSpan())
                if (hash != TestItem.KeccakA.ValueHash256) throw new InvalidOperationException();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            buffer.SetReaderIndex(0);
            using NewPooledTransactionHashesMessage68 message = serializer.Deserialize(buffer);
            foreach (ref readonly ValueHash256 hash in message.Hashes.AsSpan())
                if (hash != TestItem.KeccakA.ValueHash256) throw new InvalidOperationException();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        TestContext.Out.WriteLine($"Allocated bytes per announcement: {allocated / 100.0}");
        Assert.That(allocated / 100, Is.LessThan(count * 16), "Decoding must not allocate an object per hash.");
    }

    [Test]
    [NonParallelizable]
    public void Partial_decode_failure_does_not_contaminate_next_message(
        [Values("c502c164c180", "c502c164c1c0", "c402c1c0c0", "c502c164c181",
            "c802c164fb7fffffff", "c802c164fbffffffff", "c702fb7fffffffc0", "c702fbffffffffc0")] string malformed)
    {
        NewPooledTransactionHashesMessageSerializer serializer = new();
        Assert.That(() => serializer.Deserialize(Convert.FromHexString(malformed)), Throws.InstanceOf<RlpReaderException>());
        using NewPooledTransactionHashesMessage68 next = serializer.Deserialize(Convert.FromHexString("c380c0c0"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.Types, Is.Empty);
            Assert.That(next.Sizes, Is.Empty);
            Assert.That(next.Hashes, Is.Empty);
        }
    }

    [Test, NonParallelizable]
    public void Trailing_bytes_return_the_pooled_lists()
    {
        NewPooledTransactionHashesMessageSerializer serializer = new();
        byte[] bytes = Convert.FromHexString("c380c0c0");
        NewPooledTransactionHashesMessage68 first = serializer.Deserialize(bytes);
        first.Dispose();

        Assert.That(() => serializer.Deserialize([.. bytes, 0]), Throws.InstanceOf<RlpReaderException>());
        using NewPooledTransactionHashesMessage68 next = serializer.Deserialize(bytes);
        Assert.That(next.Types, Is.SameAs(first.Types));
    }

    [Test]
    public void Concurrent_batches_keep_independent_message_leases()
    {
        NewPooledTransactionHashesMessageSerializer serializer = new();
        byte[] bytes = Convert.FromHexString("e502c164e1a0" + TestItem.KeccakA.ToString(false));
        Parallel.For(0, 8, _ =>
        {
            NewPooledTransactionHashesMessage68[] messages = new NewPooledTransactionHashesMessage68[64];
            try
            {
                for (int i = 0; i < messages.Length; i++) messages[i] = serializer.Deserialize(bytes);
                Assert.That(messages.Distinct().Count(), Is.EqualTo(messages.Length));
                foreach (NewPooledTransactionHashesMessage68 message in messages)
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(message.Types, Is.EqualTo(new byte[] { 2 }));
                        Assert.That(message.Sizes, Is.EqualTo(new[] { 100 }));
                        Assert.That(message.Hashes, Is.EqualTo(new[] { TestItem.KeccakA.ValueHash256 }));
                    }
                }
            }
            finally
            {
                foreach (NewPooledTransactionHashesMessage68 message in messages) message?.Dispose();
            }
        });
    }

    [Test, NonParallelizable]
    public void Every_truncation_is_rejected_without_contaminating_the_next_lease()
    {
        NewPooledTransactionHashesMessageSerializer serializer = new();
        using NewPooledTransactionHashesMessage68 source = new(
            new byte[] { 0, 1, 2 }.ToPooledList(),
            new[] { 1, 128, 65536 }.ToPooledList(),
            new[] { TestItem.KeccakA.ValueHash256, TestItem.KeccakB.ValueHash256, TestItem.KeccakC.ValueHash256 }.ToPooledList());
        byte[] bytes = serializer.SerializeToArray(source);
        using DisposableByteBuffer buffer = Unpooled.Buffer(bytes.Length + 7).WriteZero(7).WriteBytes(bytes).AsDisposable();
        for (int length = 0; length < bytes.Length; length++)
        {
            buffer.SetIndex(7, 7 + length);
            // NUnit 5.0.0 Assert.Catch(Action, string) only matches exactly System.Exception, so pass the type explicitly
            Exception error = Assert.Catch(typeof(Exception), () => serializer.Deserialize(buffer), $"cut {length}")!;
            Assert.That(error, Is.InstanceOf<RlpReaderException>().Or.InstanceOf<IndexOutOfRangeException>()
                .Or.InstanceOf<ArgumentOutOfRangeException>(), $"cut {length}");
            using NewPooledTransactionHashesMessage68 next = serializer.Deserialize(bytes);
            Assert.That(serializer.SerializeToArray(next), Is.EqualTo(bytes), $"lease after cut {length}");
        }
    }

    [Test, NonParallelizable]
    public void Announcement_list_limits_are_enforced_independently(
        [Values("types", "sizes", "hashes")] string field, [Range(-1, 1)] int delta)
    {
        int count = NethermindSyncLimits.MaxHashesFetch + delta;
        int otherCount = Math.Min(count, NethermindSyncLimits.MaxHashesFetch);
        NewPooledTransactionHashesMessageSerializer serializer = new();
        using NewPooledTransactionHashesMessage68 source = new(
            Enumerable.Repeat((byte)2, field == "types" ? count : otherCount).ToPooledList(count),
            Enumerable.Repeat(100, field == "sizes" ? count : otherCount).ToPooledList(count),
            Enumerable.Repeat(TestItem.KeccakA.ValueHash256, field == "hashes" ? count : otherCount).ToPooledList(count));
        byte[] bytes = serializer.SerializeToArray(source);
        if (delta > 0)
        {
            Assert.That(() => serializer.Deserialize(bytes), Throws.TypeOf<RlpLimitException>());
        }
        else
        {
            using NewPooledTransactionHashesMessage68 decoded = serializer.Deserialize(bytes);
            Assert.That(serializer.SerializeToArray(decoded), Is.EqualTo(bytes));
        }
        using NewPooledTransactionHashesMessage68 next = serializer.Deserialize(Convert.FromHexString("c380c0c0"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next.Types, Is.Empty);
            Assert.That(next.Sizes, Is.Empty);
            Assert.That(next.Hashes, Is.Empty);
        }
    }

}
