// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;

namespace Nethermind.Network.Rlpx
{
    /// <summary>
    /// A received message, as the transport hands it to the session and its protocol handlers.
    /// </summary>
    public abstract class ZeroPacket
    {
        public string? Protocol { get; set; }
        public byte PacketType { get; set; }
        internal long ReceiptSequence { get; set; }
        internal DateTimeOffset? ReceivedAt { get; set; }

        /// <summary>The message bytes, after the packet type.</summary>
        /// <remarks>
        /// Valid only while the packet is being handled: the transport may reuse the memory afterwards. A consumer
        /// that keeps the bytes takes <see cref="LeaseContent"/>.
        /// </remarks>
        public abstract ReadOnlySpan<byte> Content { get; }

        /// <summary>Returns an owner whose memory is <see cref="Content"/>, kept valid until the owner is disposed.</summary>
        public abstract IMemoryOwner<byte> LeaseContent();
    }
}
