// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using DotNetty.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;
using Nethermind.Serialization.FluentRlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V66
{
    [TestFixture]
    public class GetBlockHeadersMessageSerializerTests
    {
        //test from https://github.com/ethereum/EIPs/blob/master/EIPS/eip-2481.md
        [Test]
        public void RoundTrip_number()
        {
            Network.P2P.Subprotocols.Eth.V62.Messages.GetBlockHeadersMessage ethMessage =
                new()
                {
                    StartBlockHash = null,
                    StartBlockNumber = 9999,
                    MaxHeaders = 5,
                    Skip = 5,
                    Reverse = 0
                };

            GetBlockHeadersMessage message = new(1111, ethMessage);

            GetBlockHeadersMessageSerializer serializer = new();

            SerializerTester.Test(serializer, message, "ca820457c682270f050580");
        }

        //test from https://github.com/ethereum/EIPs/blob/master/EIPS/eip-2481.md
        [Test]
        public void RoundTrip_hash()
        {
            using Network.P2P.Subprotocols.Eth.V62.Messages.GetBlockHeadersMessage ethMessage = new()
            {
                StartBlockHash = new Hash256("0x00000000000000000000000000000000000000000000000000000000deadc0de"),
                StartBlockNumber = 0,
                MaxHeaders = 5,
                Skip = 5,
                Reverse = 0
            };

            GetBlockHeadersMessage message = new(1111, ethMessage);

            GetBlockHeadersMessageSerializer serializer = new();

            SerializerTester.Test(serializer, message, "e8820457e4a000000000000000000000000000000000000000000000000000000000deadc0de050580");

            byte[] bytes = serializer.SerializeToArray(message);
            using DisposableByteBuffer buffer = Unpooled.WrappedBuffer(bytes).AsDisposable();
            using GetBlockHeadersMessage decoded = serializer.Deserialize(buffer);
            Array.Clear(bytes);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded.RequestId, Is.EqualTo(message.RequestId));
                Assert.That(decoded.EthMessage.StartBlockHash, Is.EqualTo(ethMessage.StartBlockHash),
                    "The decoded selector must own its hash after the input buffer changes.");
                Assert.That(decoded.EthMessage.MaxHeaders, Is.EqualTo(ethMessage.MaxHeaders));
                Assert.That(decoded.EthMessage.Skip, Is.EqualTo(ethMessage.Skip));
                Assert.That(decoded.EthMessage.Reverse, Is.EqualTo(ethMessage.Reverse));
                Assert.That(buffer.ReadableBytes, Is.Zero);
            }
        }

        [Test]
        public void Deserialize_rejects_start_block_above_ulong()
        {
            GetBlockHeadersMessageSerializer serializer = new();

            Assert.Throws(Is.InstanceOf<RlpReaderException>(),
                () => serializer.Deserialize(Bytes.FromHexString("cf01cd89010000000000000000018080")));
        }
    }
}
