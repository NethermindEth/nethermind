// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Ethereum.Test.Base
{
    public class TestBlockHeaderJson
    {
        public string Bloom { get; set; } = null!;
        public string Coinbase { get; set; } = null!;
        public string Difficulty { get; set; } = null!;
        public string ExtraData { get; set; } = null!;
        public string GasLimit { get; set; } = null!;
        public string GasUsed { get; set; } = null!;
        public string Hash { get; set; } = null!;
        public string MixHash { get; set; } = null!;
        public string Nonce { get; set; } = null!;
        public string Number { get; set; } = null!;
        public string ParentHash { get; set; } = null!;
        public string ReceiptTrie { get; set; } = null!;
        public string StateRoot { get; set; } = null!;
        public string Timestamp { get; set; } = null!;
        public string TransactionsTrie { get; set; } = null!;
        public string UncleHash { get; set; } = null!;
        public string? BaseFeePerGas { get; set; }
        public string? WithdrawalsRoot { get; set; }
        public string? ParentBeaconBlockRoot { get; set; }
        public string? RequestsHash { get; set; }
        public string? BlockAccessListHash { get; set; }
        public string? BlobGasUsed { get; set; }
        public string? ExcessBlobGas { get; set; }
        public string? SlotNumber { get; set; }
    }
}
