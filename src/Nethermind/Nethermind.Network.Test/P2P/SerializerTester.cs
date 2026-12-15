// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using Nethermind.Core.Extensions;
using Nethermind.Network.P2P.Messages;
using Nethermind.Serialization.FluentRlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P
{
    public static class SerializerTester
    {
        public static void Test<T>(IMessageSerializer<T> serializer, T message, string? expectedData = null) where T : P2PMessage
        {
            try
            {
                string serialized = serializer.SerializeToArray(message).ToHexString();
                using T deserialized = serializer.Deserialize(Bytes.FromHexString(serialized));

                Assert.That(serializer.SerializeToArray(deserialized).ToHexString(), Is.EqualTo(serialized), "round trip");

                if (expectedData is not null)
                {
                    Assert.That(serialized, Is.EqualTo(expectedData));
                }
            }
            finally
            {
                message.TryDispose();
            }
        }

        /// <summary>
        /// Asserts that <paramref name="serializer"/> rejects <paramref name="hex"/> and returns the
        /// <typeparamref name="TPooled"/> array that it rented for a one-item list before the failure.
        /// </summary>
        /// <remarks>
        /// The next <see cref="ArrayPool{T}.Rent"/> of <see cref="ArrayPool{T}.Shared"/> on the same thread returns the
        /// array that was returned last, so getting the probe array back proves that the rental was returned.
        /// </remarks>
        public static void TestReturnsPooledListOnThrow<T, TPooled>(IMessageSerializer<T> serializer, string hex) where T : P2PMessage
        {
            byte[] data = Bytes.FromHexString(hex);
            TPooled[] probe = ArrayPool<TPooled>.Shared.Rent(1);
            ArrayPool<TPooled>.Shared.Return(probe);

            Assert.That(() => serializer.Deserialize(data), Throws.InstanceOf<RlpReaderException>());

            TPooled[] rented = ArrayPool<TPooled>.Shared.Rent(1);
            ArrayPool<TPooled>.Shared.Return(rented);
            Assert.That(rented, Is.SameAs(probe));
        }
    }
}
