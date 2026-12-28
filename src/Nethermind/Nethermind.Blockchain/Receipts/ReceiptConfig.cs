// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Blockchain.Receipts;

public class ReceiptConfig : IReceiptConfig
{
    public bool StoreReceipts { get; set; } = true;
    public bool DeriveFromState { get; set; } = false;
    public bool ReceiptsMigration { get; set; } = false;
    public int ReceiptsMigrationDegreeOfParallelism { get; set; } = 0;
    public bool ForceReceiptsMigration { get; set; } = false;
    public bool CompactReceiptStore { get; set; } = true;
    public bool StoreTxHashes { get; set; } = true;
    public bool CompactTxIndex { get; set; } = true;
    public ulong? TxLookupLimit { get; set; } = 2350000ul;
    public int ReceiptsCacheSize { get; set; } = 128;
    public int TxLookupCacheSize { get; set; } = 65536;
    public bool DeferredPersistence { get; set; } = true;
    public int MaxDeferredWrites { get; set; } = 128;
    public int MaxBlockDepth { get; set; } = 10_000;
}
