// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Facade.Proxy.Models
{
    public class BlockModel<T>
    {
        public UInt256 Difficulty { get; set; }
        public required byte[] ExtraData { get; set; }
        public ulong GasLimit { get; set; }
        public ulong GasUsed { get; set; }
        public required Hash256 Hash { get; set; }
        public required Address Miner { get; set; }
        public required Hash256 MixHash { get; set; }
        public ulong Nonce { get; set; }
        public ulong Number { get; set; }
        public required Hash256 ParentHash { get; set; }
        public required Hash256 ReceiptsRoot { get; set; }
        public required Hash256 Sha3Uncles { get; set; }
        public UInt256 Size { get; set; }
        public required Hash256 StateRoot { get; set; }
        public ulong Timestamp { get; set; }
        public UInt256 BaseFeePerGas { get; set; }
        public UInt256 TotalDifficulty { get; set; }
        public required List<T> Transactions { get; set; }
        public required Hash256 TransactionsRoot { get; set; }
        public ulong? BlobGasUsed { get; set; }
        public ulong? ExcessBlobGas { get; set; }
    }
}
