// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Specs;
using NSubstitute;

namespace Nethermind.Core.Test;

public static class TestPersistentReceiptStorage
{
    /// <summary>A receipt storage over its own in-memory database.</summary>
    public static PersistentReceiptStorage Create() => Create(new TestMemColumnsDb<ReceiptsColumns>());

    /// <summary>A receipt storage over <paramref name="receiptsDb"/>.</summary>
    /// <remarks>
    /// Follows no block tree, so a test can create it before the tree. It cannot find a block by hash, so read receipts
    /// with <see cref="PersistentReceiptStorage.Get(Block, bool, bool)"/>. The transaction index stores block hashes for the same reason.
    /// </remarks>
    public static PersistentReceiptStorage Create(IColumnsDb<ReceiptsColumns> receiptsDb) =>
        new(
            receiptsDb,
            TestTieredBlockDataStore.DatabaseOnly(receiptsDb.GetColumnDb(ReceiptsColumns.Blocks)),
            MainnetSpecProvider.Instance,
            new ReceiptsRecovery(new EthereumEcdsa(MainnetSpecProvider.Instance.ChainId), MainnetSpecProvider.Instance),
            Substitute.For<IBlockTree>(),
            Substitute.For<IBlockStore>(),
            new ReceiptConfig { CompactTxIndex = false })
        { MigratedBlockNumber = 0 };
}
