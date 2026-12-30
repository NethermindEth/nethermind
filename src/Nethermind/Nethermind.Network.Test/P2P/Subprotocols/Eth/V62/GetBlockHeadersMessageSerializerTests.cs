// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Serialization.FluentRlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V62;

[Parallelizable(ParallelScope.All)]
public class GetBlockHeadersMessageSerializerTests
{
    [Test]
    public void Roundtrip_hash()
    {
        using GetBlockHeadersMessage message = new();
        message.MaxHeaders = 1;
        message.Skip = 2;
        message.Reverse = 1;
        message.StartBlockHash = Keccak.OfAnEmptyString;
        GetBlockHeadersMessageSerializer serializer = new();
        byte[] bytes = serializer.SerializeToArray(message);
        byte[] expectedBytes = Bytes.FromHexString("e4a0c5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470010201");

        Assert.That(Bytes.AreEqual(bytes, expectedBytes), Is.True, "bytes");

        using GetBlockHeadersMessage deserialized = serializer.Deserialize(bytes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deserialized.StartBlockHash, Is.EqualTo(message.StartBlockHash), $"{nameof(message.StartBlockHash)}");
            Assert.That(deserialized.MaxHeaders, Is.EqualTo(message.MaxHeaders), $"{nameof(message.MaxHeaders)}");
            Assert.That(deserialized.Reverse, Is.EqualTo(message.Reverse), $"{nameof(message.Reverse)}");
            Assert.That(deserialized.Skip, Is.EqualTo(message.Skip), $"{nameof(message.Skip)}");
        }

        SerializerTester.Test(serializer, message);
    }

    [TestCase(0UL, "c480010201", TestName = "Roundtrip_number_zero")]
    [TestCase(100UL, "c464010201", TestName = "Roundtrip_number_single_byte")]
    [TestCase(0x01020304UL, "c88401020304010201", TestName = "Roundtrip_number_multiple_bytes")]
    [TestCase(ulong.MaxValue, "cc88ffffffffffffffff010201", TestName = "Roundtrip_number_maximum")]
    public void Roundtrip_number(ulong blockNumber, string expectedHex)
    {
        using GetBlockHeadersMessage message = new();
        message.MaxHeaders = 1;
        message.Skip = 2;
        message.Reverse = 1;
        message.StartBlockNumber = blockNumber;
        GetBlockHeadersMessageSerializer serializer = new();
        byte[] bytes = serializer.SerializeToArray(message);
        byte[] expectedBytes = Bytes.FromHexString(expectedHex);

        Assert.That(Bytes.AreEqual(bytes, expectedBytes), Is.True, "bytes");

        using GetBlockHeadersMessage deserialized = serializer.Deserialize(bytes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deserialized.StartBlockNumber, Is.EqualTo(message.StartBlockNumber), $"{nameof(message.StartBlockNumber)}");
            Assert.That(deserialized.MaxHeaders, Is.EqualTo(message.MaxHeaders), $"{nameof(message.MaxHeaders)}");
            Assert.That(deserialized.Reverse, Is.EqualTo(message.Reverse), $"{nameof(message.Reverse)}");
            Assert.That(deserialized.Skip, Is.EqualTo(message.Skip), $"{nameof(message.Skip)}");
        }

        SerializerTester.Test(serializer, message);
    }

    [Test]
    public void Roundtrip_zero()
    {
        using GetBlockHeadersMessage message = new();
        message.MaxHeaders = 1;
        message.Skip = 2;
        message.Reverse = 0;
        message.StartBlockNumber = 100;
        GetBlockHeadersMessageSerializer serializer = new();

        byte[] bytes = serializer.SerializeToArray(message);
        byte[] expectedBytes = Bytes.FromHexString("c464010280");

        Assert.That(bytes, Is.EqualTo(expectedBytes), "bytes");

        using GetBlockHeadersMessage deserialized = serializer.Deserialize(bytes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deserialized.StartBlockNumber, Is.EqualTo(message.StartBlockNumber), $"{nameof(message.StartBlockNumber)}");
            Assert.That(deserialized.MaxHeaders, Is.EqualTo(message.MaxHeaders), $"{nameof(message.MaxHeaders)}");
            Assert.That(deserialized.Reverse, Is.EqualTo(message.Reverse), $"{nameof(message.Reverse)}");
            Assert.That(deserialized.Skip, Is.EqualTo(message.Skip), $"{nameof(message.Skip)}");
        }

        SerializerTester.Test(serializer, message);
    }

    [Test]
    public void To_string()
    {
        using GetBlockHeadersMessage newBlockMessage = new();
        Assert.That(newBlockMessage.ToString(), Does.StartWith(nameof(GetBlockHeadersMessage)));
    }

    [Test]
    public void Deserialize_allows_32_byte_start_block_selector([Values] bool mutateInput)
    {
        byte[] bytes = BuildSerializedMessageWithStartBlockSelector(Hash256.Size);
        RlpReader reader = new(bytes);

        using GetBlockHeadersMessage deserialized = GetBlockHeadersMessageSerializer.Deserialize(ref reader);
        if (mutateInput)
        {
            Array.Clear(bytes);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deserialized.StartBlockHash,
                Is.EqualTo(new Hash256("0x0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20")));
            Assert.That(deserialized.MaxHeaders, Is.EqualTo(1));
            Assert.That(deserialized.Skip, Is.EqualTo(2));
            Assert.That(deserialized.Reverse, Is.EqualTo(1));
            Assert.That(reader.BytesRead, Is.EqualTo(bytes.Length));
        }
    }

    [Test]
    public void Deserialize_throws_on_start_block_selector_above_32_bytes()
    {
        GetBlockHeadersMessageSerializer serializer = new();
        byte[] bytes = BuildSerializedMessageWithStartBlockSelector(Hash256.Size + 1);

        Assert.Throws<RlpLimitException>(() => serializer.Deserialize(bytes));
    }

    [TestCase("cd89010000000000000000018080", TestName = "Deserialize_rejects_start_block_above_ulong")]
    [TestCase("cd89000000000000000005018080", TestName = "Deserialize_rejects_start_block_with_leading_zeros")]
    [TestCase("c6820005018080", TestName = "Deserialize_rejects_short_start_block_with_leading_zero")]
    [TestCase("c400010201", TestName = "Deserialize_rejects_start_block_zero_byte")]
    public void Deserialize_rejects_non_canonical_start_block(string hex)
    {
        GetBlockHeadersMessageSerializer serializer = new();

        Assert.Throws(Is.InstanceOf<RlpReaderException>(), () => serializer.Deserialize(Bytes.FromHexString(hex)));
    }

    private static byte[] BuildSerializedMessageWithStartBlockSelector(int startBlockLength)
    {
        byte[] startBlockSelector = new byte[startBlockLength];
        for (int i = 0; i < startBlockSelector.Length; i++)
        {
            startBlockSelector[i] = (byte)(i + 1);
        }

        byte[] encodedStartBlockSelector = new byte[startBlockSelector.Length + 1];
        encodedStartBlockSelector[0] = (byte)(0x80 + startBlockSelector.Length);
        Buffer.BlockCopy(startBlockSelector, 0, encodedStartBlockSelector, 1, startBlockSelector.Length);

        byte[] serialized = new byte[1 + encodedStartBlockSelector.Length + 3];
        serialized[0] = (byte)(0xc0 + encodedStartBlockSelector.Length + 3);
        Buffer.BlockCopy(encodedStartBlockSelector, 0, serialized, 1, encodedStartBlockSelector.Length);
        serialized[^3] = 0x01;
        serialized[^2] = 0x02;
        serialized[^1] = 0x01;

        return serialized;
    }
}
