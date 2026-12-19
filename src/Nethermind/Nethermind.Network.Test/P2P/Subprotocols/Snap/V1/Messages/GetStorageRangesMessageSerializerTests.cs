// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Subprotocols.Snap;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Nethermind.State.Snap;

namespace Nethermind.Network.Test.P2P.Subprotocols.Snap.V1.Messages
{
    [TestFixture, Parallelizable(ParallelScope.All)]
    public class GetStorageRangesMessageSerializerTests
    {
        [Test]
        public void Roundtrip_Many()
        {
            GetStorageRangeMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                StorageRange = new()
                {
                    RootHash = TestItem.KeccakA,
                    Accounts = TestItem.Keccaks.Select(static k => new PathWithAccount(k, default)).ToPooledList(TestItem.Keccaks.Length),
                    StartingHash = SnapSerializerGoldens.RangeStart,
                    LimitHash = SnapSerializerGoldens.RangeLimit
                },
                ResponseBytes = 1000
            };

            GetStorageRangesMessageSerializer serializer = new();

            SerializerTester.Test(serializer, msg);
        }

        [Test]
        public void Disposing_deserialized_request_releases_account_owner()
        {
            using GetStorageRangeMessage request = new()
            {
                StorageRange = new()
                {
                    RootHash = TestItem.KeccakC,
                    Accounts = new ArrayPoolList<PathWithAccount>(2)
                    {
                        new(TestItem.KeccakA, default),
                        new(TestItem.KeccakB, default)
                    }
                },
                ResponseBytes = 1000
            };
            GetStorageRangesMessageSerializer serializer = new();
            IOwnedReadOnlyList<PathWithAccount> decodedAccounts;
            using (GetStorageRangeMessage decoded = serializer.Deserialize(serializer.SerializeToArray(request)))
            {
                decodedAccounts = decoded.StorageRange.Accounts;
                Assert.That(decodedAccounts.Select(account => account.Path), Is.EqualTo(new[] { TestItem.KeccakA, TestItem.KeccakB }));
            }

            Assert.That(() => decodedAccounts.AsSpan().Length, Throws.InstanceOf<ObjectDisposedException>());
        }

        [Test]
        public void Roundtrip_Empty_With_Null_LimitHash()
        {
            GetStorageRangeMessage msg = new()
            {
                RequestId = SnapSerializerGoldens.RequestId1111,
                StorageRange = new()
                {
                    RootHash = Keccak.OfAnEmptyString,
                    Accounts = ArrayPoolList<PathWithAccount>.Empty(),
                    StartingHash = SnapSerializerGoldens.RangeStart,
                    LimitHash = null
                },
                ResponseBytes = 1000
            };
            GetStorageRangesMessageSerializer serializer = new();

            // The message encodes as [requestId, rootHash, accountPaths, startingHash, limitHash, responseBytes].
            SerializerTester.Test(serializer, msg,
                "f84a" + SnapSerializerGoldens.RequestId1111Rlp +
                SnapSerializerGoldens.EmptyStringKeccakRlp +
                "c0" +
                SnapSerializerGoldens.RangeStartRlp +
                "80" +
                "8203e8");
        }

        [Test]
        public void Serialize_throws_on_null_root_hash()
        {
            GetStorageRangeMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                StorageRange = new()
                {
                    RootHash = null,
                    Accounts = ArrayPoolList<PathWithAccount>.Empty(),
                    StartingHash = TestItem.KeccakB,
                    LimitHash = TestItem.KeccakC
                },
                ResponseBytes = 1000
            };
            GetStorageRangesMessageSerializer serializer = new();

            Assert.That(() => serializer.SerializeToArray(msg), Throws.InvalidOperationException);
        }

        [Test]
        public void Roundtrip_preserves_null_hash_bounds()
        {
            GetStorageRangeMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                StorageRange = new()
                {
                    RootHash = TestItem.KeccakA,
                    Accounts = ArrayPoolList<PathWithAccount>.Empty()
                },
                ResponseBytes = 1000
            };
            GetStorageRangesMessageSerializer serializer = new();

            GetStorageRangeMessage deserialized = serializer.Deserialize(serializer.SerializeToArray(msg));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(deserialized.StorageRange.StartingHash, Is.Null);
                Assert.That(deserialized.StorageRange.LimitHash, Is.Null);
            }
        }

        [Test]
        public void Deserialize_throws_on_null_required_hash([Values("root", "account", "account-list")] string fieldName)
        {
            byte[] serialized = EncodeMessageWithNullHash(fieldName);
            GetStorageRangesMessageSerializer serializer = new();

            Assert.That(() => serializer.Deserialize(serialized), Throws.InstanceOf<RlpReaderException>());
        }

        [Test]
        public void Deserialize_Throws_On_TooMany_Accounts()
        {
            GetStorageRangeMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                StorageRange = new()
                {
                    RootHash = TestItem.KeccakA,
                    Accounts = Enumerable.Repeat(new PathWithAccount(TestItem.KeccakA, default), SnapMessageLimits.MaxRequestAccounts + 1).ToPooledList(SnapMessageLimits.MaxRequestAccounts + 1),
                    StartingHash = TestItem.KeccakB,
                    LimitHash = TestItem.KeccakC
                },
                ResponseBytes = 1000
            };

            GetStorageRangesMessageSerializer serializer = new();
            byte[] serialized = serializer.SerializeToArray(msg);

            Assert.Throws<RlpLimitException>(() => serializer.Deserialize(serialized));
        }

        [TestCase("f84701a00000000000000000000000000000000000000000000000000000000000000000e1a00000000000000000000000000000000000000000000000000000000000000000c08001", TestName = "Deserialize_returns_pooled_list_when_starting_hash_is_a_list")]
        [TestCase("f84701a00000000000000000000000000000000000000000000000000000000000000000e1a0000000000000000000000000000000000000000000000000000000000000000080800100", TestName = "Deserialize_returns_pooled_list_when_bytes_follow_the_message")]
        public void Deserialize_returns_pooled_list_on_throw(string hex) =>
            SerializerTester.TestReturnsPooledListOnThrow<GetStorageRangeMessage, PathWithAccount>(new GetStorageRangesMessageSerializer(), hex);

        private static byte[] EncodeMessageWithNullHash(string fieldName)
        {
            Hash256? rootHash = fieldName == "root" ? null : TestItem.KeccakB;
            Hash256? accountPath = fieldName == "account" ? null : TestItem.KeccakA;
            ValueHash256 startingHash = ValueKeccak.Zero;
            ValueHash256 limitHash = ValueKeccak.MaxValue;

            int accountsContentLength = fieldName == "account-list"
                ? RlpTestHelper.OfEmptyList.Length
                : Rlp.LengthOf(accountPath);
            int contentLength = Rlp.LengthOf(1L)
                + Rlp.LengthOf(rootHash)
                + Rlp.LengthOfSequence(accountsContentLength)
                + Rlp.LengthOf(startingHash)
                + Rlp.LengthOf(limitHash)
                + Rlp.LengthOf(1000L);
            byte[] bytes = new byte[Rlp.LengthOfSequence(contentLength)];
            RlpWriter writer = RlpWriter.ContentWriter(bytes);
            writer.StartSequence(contentLength);
            writer.Encode(1L);
            writer.Encode(rootHash);
            writer.StartSequence(accountsContentLength);
            if (fieldName == "account-list")
            {
                writer.EncodeNullObject();
            }
            else
            {
                writer.Encode(accountPath);
            }
            writer.Encode(startingHash);
            writer.Encode(limitHash);
            writer.Encode(1000L);
            return bytes;
        }
    }
}
