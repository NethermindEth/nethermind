// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.P2P.Subprotocols.Snap.Messages
{
    public abstract class SnapSerializerBase<T> : IMessageSerializer<T> where T : SnapMessageBase, new()
    {
        public int Serialize(Span<byte> destination, T message)
        {
            RlpWriter writer = RlpWriter.ContentWriter(destination);
            RlpSequence sequence = writer.StartSequence(GetContentLength(message));
            Serialize(ref writer, message);
            writer.EndSequence(sequence);
            return writer.Length;
        }

        public T Deserialize(ReadOnlySpan<byte> data)
        {
            RlpReader ctx = new(data);
            T message = new();
            try
            {
                Deserialize(ref ctx, message);
                ctx.CheckEnd();
                return message;
            }
            catch
            {
                message.Dispose();
                throw;
            }
        }

        public int GetLength(T message) => Rlp.LengthOfSequence(GetContentLength(message));

        /// <summary>Writes the fields of <paramref name="message"/>, after the list prefix.</summary>
        protected abstract void Serialize(ref RlpWriter writer, T message);

        /// <summary>Reads the fields of <paramref name="message"/>, including the list prefix.</summary>
        /// <remarks>On a throw, the caller disposes <paramref name="message"/>, so anything already assigned to it is released.</remarks>
        protected abstract void Deserialize(ref RlpReader ctx, T message);

        /// <summary>Returns the length of the fields of <paramref name="message"/>, without the list prefix.</summary>
        protected abstract int GetContentLength(T message);
    }
}
