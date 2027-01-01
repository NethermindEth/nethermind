// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;

namespace Nethermind.Network.Rlpx.Handshake
{
    public class AckMessage : MessageBase
    {
        public required PublicKey EphemeralPublicKey { get; set; }
        public required byte[] Nonce { get; set; }
        public bool IsTokenUsed { get; set; }
    }
}
