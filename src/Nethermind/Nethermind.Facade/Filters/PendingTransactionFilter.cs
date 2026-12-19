// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Int256;

namespace Nethermind.Facade.Filters
{
    public class PendingTransactionFilter(UInt256 id) : FilterBase(id);
}
