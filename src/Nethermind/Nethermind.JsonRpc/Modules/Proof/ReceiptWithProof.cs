// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.JsonRpc.Data;

namespace Nethermind.JsonRpc.Modules.Proof
{
    public class ReceiptWithProof
    {
        public ReceiptForRpc Receipt { get; set; } = null!;

        public byte[][] TxProof { get; set; } = null!;

        public byte[][] ReceiptProof { get; set; } = null!;

        public byte[]? BlockHeader { get; set; }
    }
}
