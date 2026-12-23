// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Ethereum.Test.Base
{
    public class TestBlockHeader
    {
        public Bloom Bloom { get; set; } = null!;
        public Address Coinbase { get; set; } = null!;
        public BigInteger Difficulty { get; set; }
        public byte[] ExtraData { get; set; } = null!;
        public BigInteger GasLimit { get; set; }
        public BigInteger GasUsed { get; set; }
        public Hash256 Hash { get; set; } = null!;
        public Hash256 MixHash { get; set; } = null!;
        public BigInteger Nonce { get; set; }
        public BigInteger Number { get; set; }
        public Hash256 ParentHash { get; set; } = null!;
        public Hash256 ReceiptTrie { get; set; } = null!;
        public Hash256 StateRoot { get; set; } = null!;
        public BigInteger Timestamp { get; set; }
        public Hash256 TransactionsTrie { get; set; } = null!;
        public Hash256 UncleHash { get; set; } = null!;
    }
}
