// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Blockchain.Tracing;

internal static class FrameTxTraceInput
{
    /// <summary>The input evaluated by a frame, resolving a proof claim's zero message to the signature hash.</summary>
    internal static ReadOnlyMemory<byte> Resolve(TxFrame frame, Transaction tx)
    {
        if (!frame.IsProof || !frame.ProvesSigHash) return frame.Data;

        return frame.ResolveClaimInput(FrameTxSigHash.ComputeValue(tx));
    }
}
