// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;

namespace Nethermind.Network.Rlpx.Handshake
{
    /// <summary>The state of an RLPx handshake, filled in as its messages are exchanged.</summary>
    /// <exception cref="InvalidOperationException">A value is read before the handshake has established it.</exception>
    public class EncryptionHandshake
    {
        public EncryptionSecrets Secrets { get => field ?? throw NotEstablished(); set; }
        public byte[] InitiatorNonce { get => field ?? throw NotEstablished(); set; }
        public byte[] RecipientNonce { get => field ?? throw NotEstablished(); set; }
        public PublicKey RemoteNodeId { get => field ?? throw NotEstablished(); set; }
        public PublicKey RemoteEphemeralPublicKey { get => field ?? throw NotEstablished(); set; }
        public PrivateKey EphemeralPrivateKey { get => field ?? throw NotEstablished(); set; }

        public Packet AuthPacket { get => field ?? throw NotEstablished(); set; }
        public Packet AckPacket { get => field ?? throw NotEstablished(); set; }

        private static InvalidOperationException NotEstablished([CallerMemberName] string propertyName = "") =>
            new($"{propertyName} is not established yet at this stage of the handshake.");
    }
}
