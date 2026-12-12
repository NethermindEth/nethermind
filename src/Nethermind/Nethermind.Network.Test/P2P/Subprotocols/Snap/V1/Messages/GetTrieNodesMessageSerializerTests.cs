// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using DotNetty.Buffers;
using System.Linq;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Subprotocols.Snap;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.State.Snap;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Snap.V1.Messages
{
    [TestFixture, Parallelizable(ParallelScope.All)]
    public class GetTrieNodesMessageSerializerTests
    {
        [Test]
        public void Roundtrip_NoPaths()
        {
            GetTrieNodesMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                RootHash = TestItem.KeccakA,
                Paths = PathGroup.EncodeToRlpPathGroupList([]),
                Bytes = 10
            };
            GetTrieNodesMessageSerializer serializer = new();

            AssertByteRoundtrip(serializer, msg);
        }

        [Test]
        public void Roundtrip_OneAccountPath()
        {
            GetTrieNodesMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                RootHash = TestItem.KeccakA,
                Paths = PathGroup.EncodeToRlpPathGroupList([
                    new() { Group = [TestItem.RandomDataA] }
                ]),
                Bytes = 10
            };
            GetTrieNodesMessageSerializer serializer = new();

            AssertByteRoundtrip(serializer, msg);
        }

        [Test]
        public void Roundtrip_MultiplePaths()
        {
            GetTrieNodesMessage msg = new()
            {
                RequestId = 1,
                RootHash = TestItem.KeccakA,
                Paths = PathGroup.EncodeToRlpPathGroupList([
                    new() { Group = [TestItem.RandomDataA, TestItem.RandomDataB] },
                    new() { Group = [TestItem.RandomDataC] }
                ]),
                Bytes = 10
            };
            GetTrieNodesMessageSerializer serializer = new();

            AssertByteRoundtrip(serializer, msg, "f501a003783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760d1c9830102038404050607c685010208090a0a");
        }

        [Test]
        public void Roundtrip_MultiplePaths02()
        {
            GetTrieNodesMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                RootHash = TestItem.KeccakA,
                Paths = PathGroup.EncodeToRlpPathGroupList([
                    new() { Group = [TestItem.RandomDataA, TestItem.RandomDataB, TestItem.RandomDataD] },
                    new() { Group = [TestItem.RandomDataC] },
                    new() { Group = [TestItem.RandomDataC, TestItem.RandomDataA, TestItem.RandomDataB, TestItem.RandomDataD] }
                ]),
                Bytes = 10
            };
            GetTrieNodesMessageSerializer serializer = new();

            AssertByteRoundtrip(serializer, msg);
        }

        [Test]
        public void NullPathGroup()
        {
            byte[] data =
            {
                241, 136, 39, 223, 247, 171, 36, 79, 205, 54, 160, 107, 55, 36, 164, 27, 140, 56, 180, 109, 77, 2,
                251, 162, 187, 32, 116, 196, 122, 80, 126, 177, 106, 154, 75, 151, 143, 145, 211, 46, 64, 111, 175,
                195, 192, 193, 0, 130, 19, 136
            };

            GetTrieNodesMessageSerializer serializer = new();

            using GetTrieNodesMessage? msg = serializer.Deserialize(data);
            byte[] recode = serializer.SerializeToArray(msg);

            Assert.That(recode, Is.EqualTo(data));
        }

        [Test]
        public void Deserialize_throws_on_null_root_hash()
        {
            using GetTrieNodesMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                RootHash = null!,
                Paths = PathGroup.EncodeToRlpPathGroupList([]),
                Bytes = 10
            };
            GetTrieNodesMessageSerializer serializer = new();
            using DisposableByteBuffer buffer = PooledByteBufferAllocator.Default.Buffer(1024).AsDisposable();
            serializer.Serialize(buffer, msg);

            Assert.That(() => serializer.Deserialize(buffer), Throws.InstanceOf<RlpReaderException>());
        }

        [Test]
        public void Deserialize_Throws_On_TooMany_Path_Groups()
        {
            PathGroup[] groups = Enumerable.Range(0, SnapMessageLimits.MaxRequestPathGroups + 1).Select(static _ => new PathGroup { Group = [TestItem.RandomDataA] }).ToArray();
            AssertDeserializeThrows(PathGroup.EncodeToRlpPathGroupList(groups));
        }

        [Test]
        public void Deserialize_Throws_On_TooMany_Paths_Per_Group()
        {
            byte[][] paths = Enumerable.Range(0, SnapMessageLimits.MaxRequestPathsPerGroup + 1).Select(static _ => TestItem.RandomDataA).ToArray();
            AssertDeserializeThrows(PathGroup.EncodeToRlpPathGroupList([new() { Group = paths }]));
        }

        private static void AssertDeserializeThrows(RlpPathGroupList paths)
        {
            GetTrieNodesMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                RootHash = TestItem.KeccakA,
                Paths = paths,
                Bytes = 10
            };

            GetTrieNodesMessageSerializer serializer = new();
            IByteBuffer buffer = PooledByteBufferAllocator.Default.Buffer(1024 * 64);
            try
            {
                serializer.Serialize(buffer, msg);
                Assert.Throws<RlpLimitException>(() => serializer.Deserialize(buffer));
            }
            finally
            {
                buffer.Release();
                msg.Dispose();
            }
        }

        /// <summary>
        /// RlpItemList has a ReadOnlySpan indexer that structural assertions cannot reflect over,
        /// so we verify roundtrip via byte equality.
        /// </summary>
        private static void AssertByteRoundtrip(GetTrieNodesMessageSerializer serializer, GetTrieNodesMessage msg, string? expectedData = null)
        {
            using GetTrieNodesMessage _ = msg;
            using DisposableByteBuffer buffer = PooledByteBufferAllocator.Default.Buffer(1024 * 16).AsDisposable();
            using DisposableByteBuffer buffer2 = PooledByteBufferAllocator.Default.Buffer(1024 * 16).AsDisposable();

            serializer.Serialize(buffer, msg);
            byte[] firstBytes = new byte[buffer.ReadableBytes];
            buffer.GetBytes(buffer.ReaderIndex, firstBytes);

            using GetTrieNodesMessage deserialized = serializer.Deserialize(buffer);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(deserialized.RequestId, Is.EqualTo(msg.RequestId));
                Assert.That(deserialized.RootHash, Is.EqualTo(msg.RootHash));
                Assert.That(deserialized.Bytes, Is.EqualTo(msg.Bytes));
                Assert.That(deserialized.Paths.Count, Is.EqualTo(msg.Paths.Count));
            }

            serializer.Serialize(buffer2, deserialized);
            byte[] secondBytes = new byte[buffer2.ReadableBytes];
            buffer2.GetBytes(buffer2.ReaderIndex, secondBytes);

            Assert.That(secondBytes, Is.EqualTo(firstBytes));
            if (expectedData is not null)
            {
                Assert.That(firstBytes.ToHexString(), Is.EqualTo(expectedData));
            }
        }

        [TestCase("e701a00000000000000000000000000000000000000000000000000000000000000000c3c2c1010a", TestName = "Deserialize_rejects_a_list_as_trie_path")]
        public void Deserialize_rejects_a_nested_list_entry(string hex)
        {
            GetTrieNodesMessageSerializer serializer = new();

            Assert.That(() => serializer.Deserialize(Bytes.FromHexString(hex)), Throws.InstanceOf<RlpReaderException>());
        }
    }
}
