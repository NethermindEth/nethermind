// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;

namespace Nethermind.Network.Rlpx
{
    public class EncryptionSecrets
    {
        public required KeccakHash EgressMac { get; set; }
        public required KeccakHash IngressMac { get; set; }
        public required byte[] AesSecret { get; set; }
        public required byte[] MacSecret { get; set; }
        //        public byte[] Token { get; set; }
    }
}
