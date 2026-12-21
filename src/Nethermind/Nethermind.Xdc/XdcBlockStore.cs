// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Historical;
using Nethermind.Db;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Xdc;

internal class XdcBlockStore(
    [KeyFilter(DbNames.Blocks)] IDb blockDb,
    [KeyFilter(DbNames.Blocks)] IHistoricalBlobStore historicalBlocks,
    IHeaderDecoder headerDecoder) : BlockStore(blockDb, historicalBlocks, headerDecoder)
{
}
