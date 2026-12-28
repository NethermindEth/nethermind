// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Ethereum.Test.Base
{
    public class TestBlock
    {
        public TestBlockHeader BlockHeader { get; set; } = null!;
        public TestBlockHeader[] UncleHeaders { get; set; } = null!;
        public string Rlp { get; set; } = null!;
        public IncomingTransaction[] Transactions { get; set; } = null!;
        public string? ExpectedException { get; set; }
    }
}
