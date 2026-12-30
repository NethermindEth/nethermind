// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;

namespace Nethermind.Network.Rlpx.Handshake
{
    public class AuthMessageBase : MessageBase
    {
        public required Signature Signature { get; set; }
        public required PublicKey PublicKey { get; set; }
        public required byte[] Nonce { get; set; }
        public int Version { get; set; } = 4;
    }
}
