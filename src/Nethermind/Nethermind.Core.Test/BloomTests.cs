// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Intrinsics.X86;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Serialization.Ssz.Merkleization;
using NUnit.Framework;

namespace Nethermind.Core.Test
{
    [TestFixture]
    public class BloomTests
    {
        [Test]
        public void Test()
        {
            Bloom bloom = new();
            bloom.Set(Keccak.OfAnEmptyString.Bytes);
            ReadOnlySpan<byte> bytes = bloom.Bytes;
            Bloom bloom2 = new(bytes);
            Assert.That(bloom2.ToString(), Is.EqualTo(bloom.ToString()));
        }

        [Test]
        public void Batched_receipt_blooms_match_independent_receipts([Values(1, 2, 7, 8, 9, 17)] int count)
        {
            TxReceipt[] receipts = new TxReceipt[count];
            for (int i = 0; i < count; i++)
            {
                receipts[i] = new TxReceipt { Logs = (i % 5) switch
                {
                    1 => [],
                    2 => null,
                    _ => GetLogEntries(i % 3 + 1, 3, start: i * 7)
                } };
            }

            Bloom[] expected = receipts.Select(r => r.CalculateBloom()).ToArray();
            foreach (TxReceipt receipt in receipts)
                receipt.Bloom = Bloom.ZeroLength;

            TxReceipt.CalculateBlooms(receipts);
            using (Assert.EnterMultipleScope())
            {
                for (int i = 0; i < count; i++)
                {
                    Assert.That(receipts[i].Bloom, Is.EqualTo(expected[i]));
                    Assert.That(ReferenceEquals(receipts[i].Bloom, Bloom.Empty), Is.EqualTo(receipts[i].Logs?.Length == 0));
                }
            }
        }

        [TestCase(1, 1)]
        [TestCase(1, 10)]
        [TestCase(10, 1)]
        [TestCase(10, 10)]
        [TestCase(100, 1)]
        public void matches_previously_added_item(int count, int topicMax) => MatchingTest(() => GetLogEntries(count, topicMax), addedEntries => addedEntries, true);

        [TestCase(1, 1)]
        [TestCase(1, 10)]
        [TestCase(10, 1)]
        [TestCase(10, 10)]
        [TestCase(100, 1)]
        public void does_not_match_not_added_item(int count, int topicMax) => MatchingTest(() => GetLogEntries(count, topicMax),
                addedEntries => GetLogEntries(count, topicMax,
                addedEntries.Sum(a => a.Topics.Length)), false);

        [Test]
        public void ZeroLength_matches_any_item()
        {
            LogEntry[] entries = GetLogEntries(10, 3);
            Assert.That(entries.Select(static e => Bloom.ZeroLength.Matches(e)), Is.All.True);
        }

        [Test]
        public void ZeroLength_is_zero_length_and_distinct_from_empty()
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Bloom.ZeroLength.ReadOnlyBytes.Length, Is.Zero);
                Assert.That(Bloom.ZeroLength, Is.Not.EqualTo(Bloom.Empty));
                Assert.That(Bloom.ZeroLength.Clone(), Is.SameAs(Bloom.ZeroLength));
            }
        }

        [Test]
        public void ZeroLength_ssz_encodes_and_merkleizes_as_zero_bloom()
        {
            byte[] buffer = new byte[Bloom.ByteLength];
            Array.Fill(buffer, byte.MaxValue);
            BloomSszVectorTypeConverter.ToSpan(buffer, Bloom.ZeroLength);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(buffer, Is.All.Zero);
                Assert.That(Root(Bloom.ZeroLength), Is.EqualTo(Root(Bloom.Empty)));
            }

            static UInt256 Root(Bloom bloom)
            {
                Span<UInt256> chunks = stackalloc UInt256[2];
                Merkleizer merkleizer = new(chunks);
                BloomSszVectorTypeConverter.Feed(ref merkleizer, bloom);
                merkleizer.CalculateRoot(out UInt256 root);
                return root;
            }
        }

        [Test]
        public void empty_does_not_match_any_item() => MatchingTest(Array.Empty<LogEntry>, static addedEntries => GetLogEntries(100, 10), false);

        public void MatchingTest(Func<LogEntry[]> addedEntries, Func<LogEntry[], LogEntry[]> testedEntries, bool isMatchExpectation)
        {
            Bloom bloom = new();
            LogEntry[] entries = addedEntries();
            bloom.Add(entries);

            LogEntry[] testEntries = testedEntries(entries);
            IEnumerable<bool> results = testEntries.Select(e => bloom.Matches(e));
            Assert.That(results, Is.All.EqualTo(isMatchExpectation));
        }

        [TestCase(1, 1, "00000000000000000000000000000000000000000000000000000000000000000000000000000000000000080000000000000000000000000000000000000000000002000000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000200000400000000000000000000000000000000000000000000000000000400000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000")]
        [TestCase(1, 10, "00000000000000000000000000000000000000000000000000000000000000000000000000000000000000080000000000000000000000000000000000000000000002000000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000200000400000000000000000000000000000000000000000000000000000400000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000")]
        [TestCase(10, 1, "80000000000000000001020000000004000000800000020000000000000000000000000000000002000000080100000000000000206000000000000000040000000002000000400000000000088080000000000000000000200000000200000800000040000000000000004000000000000000002002001000080200000000000000100000000000000020000004000000000000000000000200000400000040000000000020000000000020000000000000000040000420000000000000000000000000000000000000000300008022040408000000100800000100000000000801080000000000020004000000000044000000000200000000000000000180")]
        [TestCase(10, 10, "80000000000000000001020000000004000000800000020000001020004002000800000000000002000000080100000000000000206000000000000000040000000002000000400000000080088080002000000000000000200400000200004840000040000000000200004000040000000000002002001040080200000000000000102004000000002020000044000020000000000000000200000400000040000000000020000000080020000008000400000040000420004000000000000000000000000000000400000300008022040408000000100800000100000000000801080000000000020004080000000044000000000200000000180000000580")]
        [TestCase(10, 100, "80000000000000000001020000000004000000800000020000001020004002000800000000000002000000080100000000000000206000000000000000040000000002000000400000000080088080002000000000000000200400000200004840000040000000000200004000040000000000002002001040080200000000000000102004000000002020000044000020000000000000000200000400000040000000000020000000080020000008000400000040000420004000000000000000000000000000000400000300008022040408000000100800000100000000000801080000000000020004080000000044000000000200000000180000000580")]
        [TestCase(100, 1, "80390020254dcc0401935a020004808510401a82110282925040142005c502502870c22001000043111400580f2418500071020ca46840228038841080864500011002a1112cc8000849048d4e9081312148008c09c99214200c10000f001848e1483cc070a018300360a040082e8080212880562492201042880304005046826214d0a4566a5229052c648400d6001e30530050640a800c022202841c8041c19c4010090221a48c331c503001401c0306d80060410567a6066040140b0c527050e0008c100803840c804d3b60008022650c8c1021809608002021409048030209010c80851400d202a08498110c4d40e402481020cb090420a49c51000117a7")]
        public void Produces_expected_value(int count, int topicMax, string expectedValue)
        {
            Bloom bloom = new();
            bloom.Add(GetLogEntries(count, topicMax));

            Assert.That(bloom.ToString(), Is.EqualTo(expectedValue));
        }

        [Test]
        [SuppressMessage("ReSharper", "SuspiciousTypeConversion.Global")]
        public void Equals_object_returns_true_for_equal_bloom()
        {
            Bloom bloom = new();
            bloom.Set(Keccak.OfAnEmptyString.Bytes);
            BloomStructRef bloomStructRef = new(bloom.Bytes);

            Assert.That(bloomStructRef.Equals((object)bloom), Is.True);
        }

        private static IEnumerable<int> SupportedBatchWidths()
        {
            yield return 0;
            if (KeccakHash.ArmSha3BatchSupported) yield return 2;
            if (Avx2.IsSupported) yield return 4;
            if (Avx512F.IsSupported) yield return 8;
        }

        [Test]
        public void Batcher_matches_scalar_Set_across_widths_and_partial_flushes(
            [ValueSource(nameof(SupportedBatchWidths))] int width,
            [Values(1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 25)] int itemCount,
            [Values] bool withMasterBloom)
        {
            Bloom expectedBloom = new();
            Bloom expectedMaster = new();
            Bloom actualBloom = new();
            Bloom actualMaster = new();
            if (withMasterBloom)
            {
                expectedMaster.Set(TestItem.KeccakH.Bytes);
                actualMaster.Set(TestItem.KeccakH.Bytes);
            }

            Bloom.Batcher.Init(out Bloom.Batcher batcher);
            Span<byte> scratch = stackalloc byte[Bloom.ByteLength];
            // Pre-fill every lane with non-zero 32-byte topics so subsequent 20-byte addresses must clear lanes 3-4.
            for (int lane = 0; lane < KeccakHash.ShortBatchLaneStride; lane++)
            {
                byte[] topic = new byte[Hash256.Size];
                Array.Fill(topic, (byte)(0xA5 + lane));
                batcher.AddWithForcedWidth(topic, width, scratch);
            }

            batcher.FlushWithForcedWidth(width, scratch);

            Span<byte> masterSpan = withMasterBloom ? actualMaster.Bytes : default;
            for (int i = 0; i < itemCount; i++)
            {
                // Alternate topic->address, address->topic, and consecutive addresses across lane boundaries.
                bool isAddress = ((i * 3 + (i >> 2)) & 1) == 0;
                byte[] input = new byte[isAddress ? Address.Size : Hash256.Size];
                for (int b = 0; b < input.Length; b++)
                {
                    input[b] = (byte)((i * 37 + b * 13 + 0x5D) ^ (width * 19));
                }

                expectedBloom.Set(input);
                if (withMasterBloom) expectedMaster.Set(input);
                batcher.AddWithForcedWidth(input, width, actualBloom.Bytes, masterSpan);
            }

            batcher.FlushWithForcedWidth(width, actualBloom.Bytes, masterSpan);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(actualBloom, Is.EqualTo(expectedBloom), "receipt bloom");
                if (withMasterBloom)
                {
                    Assert.That(actualMaster, Is.EqualTo(expectedMaster), "master bloom");
                }
            }
        }

        [Test]
        public void Add_with_block_bloom_matches_scalar_Set([Values(0, 1, 3, 5, 8, 17)] int logCount)
        {
            LogEntry[] entries = new LogEntry[logCount];
            Bloom expectedReceiptA = new();
            Bloom expectedReceiptB = new();
            Bloom expectedBlock = new();

            for (int i = 0; i < logCount; i++)
            {
                int topicCount = i % 5; // 0..4 topics per log
                Hash256[] topics = new Hash256[topicCount];
                for (int t = 0; t < topicCount; t++)
                {
                    topics[t] = TestItem.Keccaks[(i * 4 + t) % TestItem.Keccaks.Length];
                }

                Address address = TestItem.Addresses[i % TestItem.Addresses.Length];
                entries[i] = new LogEntry(address, [], topics);

                expectedReceiptA.Set(address.Bytes);
                expectedBlock.Set(address.Bytes);
                for (int t = 0; t < topicCount; t++)
                {
                    expectedReceiptA.Set(topics[t].Bytes);
                    expectedBlock.Set(topics[t].Bytes);
                }
            }

            LogEntry[] secondReceiptEntries = GetLogEntries(3, 4, start: 19);
            foreach (LogEntry entry in secondReceiptEntries)
            {
                expectedReceiptB.Set(entry.Address.Bytes);
                expectedBlock.Set(entry.Address.Bytes);
                foreach (Hash256 topic in entry.Topics)
                {
                    expectedReceiptB.Set(topic.Bytes);
                    expectedBlock.Set(topic.Bytes);
                }
            }

            Bloom actualBlock = new();
            Bloom actualReceiptA = new(entries, actualBlock);
            Bloom actualReceiptB = new(secondReceiptEntries, actualBlock);
            Bloom singleReceiptA = new(entries);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(singleReceiptA, Is.EqualTo(expectedReceiptA), "single receipt bloom");
                Assert.That(actualReceiptA, Is.EqualTo(expectedReceiptA), "paired receipt A bloom");
                Assert.That(actualReceiptB, Is.EqualTo(expectedReceiptB), "paired receipt B bloom");
                Assert.That(actualBlock, Is.EqualTo(expectedBlock), "accumulated block bloom");
            }
        }

        [Test]
        public void Batcher_offset_staging_and_non_standard_lengths_match_scalar_Set()
        {
            const int bloomCount = 4;
            byte[] targetBuffer = new byte[bloomCount * Bloom.ByteLength];
            Bloom[] expected = [new(), new(), new(), new()];

            Bloom.Batcher.Init(out Bloom.Batcher batcher);
            ReadOnlySpan<int> nonStandardLengths = [0, 1, 19, 21, 31, 33, 64];

            for (int i = 0; i < 19; i++)
            {
                int slot = i % bloomCount;
                int offset = slot * Bloom.ByteLength;
                Address address = TestItem.Addresses[i];
                Hash256 topic = TestItem.Keccaks[i];

                batcher.AddAddressAtOffset(address.Bytes, offset, targetBuffer);
                expected[slot].Set(address.Bytes);

                batcher.AddTopicAtOffset(topic.Bytes, offset, targetBuffer);
                expected[slot].Set(topic.Bytes);
            }

            for (int i = 0; i < nonStandardLengths.Length; i++)
            {
                // Exact-length arrays ensure an unguarded ReadUnaligned would read past the array end.
                byte[] nonStandard = new byte[nonStandardLengths[i]];
                for (int b = 0; b < nonStandard.Length; b++)
                {
                    nonStandard[b] = (byte)(i * 29 + b + 1);
                }

                int slot = i % bloomCount;
                int offset = slot * Bloom.ByteLength;
                if ((i & 1) == 0)
                {
                    batcher.AddAddressAtOffset(nonStandard, offset, targetBuffer);
                }
                else
                {
                    batcher.AddTopicAtOffset(nonStandard, offset, targetBuffer);
                }

                expected[slot].Set(nonStandard);
            }

            batcher.FlushAtOffsets(targetBuffer);

            Bloom expectedDirect = new();
            Bloom actualDirect = new();
            Bloom expectedMaster = new();
            Bloom actualMaster = new();
            Bloom.Batcher.Init(out Bloom.Batcher directBatcher);
            for (int i = 0; i < nonStandardLengths.Length; i++)
            {
                byte[] nonStandard = new byte[nonStandardLengths[i]];
                Array.Fill(nonStandard, (byte)(0x33 + i));
                if ((i & 1) == 0)
                {
                    directBatcher.AddAddress(nonStandard, actualDirect.Bytes, actualMaster.Bytes);
                }
                else
                {
                    directBatcher.AddTopic(nonStandard, actualDirect.Bytes, actualMaster.Bytes);
                }

                expectedDirect.Set(nonStandard);
                expectedMaster.Set(nonStandard);
            }

            directBatcher.Flush(actualDirect.Bytes, actualMaster.Bytes);

            using (Assert.EnterMultipleScope())
            {
                for (int slot = 0; slot < bloomCount; slot++)
                {
                    Bloom actualAtSlot = new(targetBuffer.AsSpan(slot * Bloom.ByteLength, Bloom.ByteLength));
                    Assert.That(actualAtSlot, Is.EqualTo(expected[slot]), $"offset slot {slot}");
                }

                Assert.That(actualDirect, Is.EqualTo(expectedDirect), "direct non-standard bloom");
                Assert.That(actualMaster, Is.EqualTo(expectedMaster), "master non-standard bloom");
            }
        }

        private static LogEntry[] GetLogEntries(int count, int topicsMax, int start = 0)
        {
            Hash256[] keccakGenerator = TestItem.Keccaks;
            LogEntry[] entries = new LogEntry[count];
            for (int i = start; i < count + start; i++)
            {
                int topicsCount = i % topicsMax + 1;
                Hash256[] topics = new Hash256[topicsCount];
                for (int j = 0; j < topicsCount; j++)
                {
                    topics[j] = keccakGenerator[i + j];
                }

                entries[i - start] = new LogEntry(TestItem.Addresses[i], [], topics);
            }

            return entries;
        }
    }
}
